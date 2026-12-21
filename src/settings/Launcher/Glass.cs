using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Vanta.Launcher;

/// <summary>
/// Makes the whole window per-pixel transparent, so the popup can draw its own big rounded
/// glass shape (DWM only rounds windows by ~8 px). Same technique as WinUIEx's TransparentTintBackdrop.
/// </summary>
internal sealed class TransparentBackdrop : SystemBackdrop
{
    private static Windows.UI.Composition.Compositor? _compositor;
    private Windows.UI.Composition.CompositionColorBrush? _brush;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target, XamlRoot root)
    {
        base.OnTargetConnected(target, root);
        PopupChrome.EnsureDispatcherQueue();
        _compositor ??= new Windows.UI.Composition.Compositor();
        _brush ??= _compositor.CreateColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
        target.SystemBackdrop = _brush;
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
    {
        base.OnTargetDisconnected(target);
        target.SystemBackdrop = null;
    }
}

/// <summary>
/// A snapshot of what is on screen behind the popup, taken just before it appears. Shown inside
/// the glass shape under an in-app acrylic brush it gives real frosted glass with smooth,
/// anti-aliased corners of any size.
/// </summary>
internal static class ScreenSnapshot
{
    /// <param name="scale">1 for full resolution; 0.5 halves it (plenty under heavy blur, 4x less memory).</param>
    public static WriteableBitmap? Capture(int x, int y, int w, int h, double scale = 1)
    {
        if (w <= 0 || h <= 0) return null;
        int bw = Math.Max(1, (int)(w * scale)), bh = Math.Max(1, (int)(h * scale));
        IntPtr screen = GetDC(IntPtr.Zero), mem = IntPtr.Zero, dib = IntPtr.Zero, old = IntPtr.Zero;
        try
        {
            mem = CreateCompatibleDC(screen);
            var bmi = new BITMAPINFOHEADER { biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = bw, biHeight = -bh, biPlanes = 1, biBitCount = 32 };
            dib = CreateDIBSection(screen, ref bmi, 0, out var bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero) return null;
            old = SelectObject(mem, dib);
            bool ok;
            if (bw == w && bh == h) ok = BitBlt(mem, 0, 0, w, h, screen, x, y, 0x00CC0020 /* SRCCOPY */);
            else
            {
                SetStretchBltMode(mem, 4 /* HALFTONE */);
                ok = StretchBlt(mem, 0, 0, bw, bh, screen, x, y, w, h, 0x00CC0020);
            }
            if (!ok) return null;

            var px = new byte[bw * bh * 4];
            Marshal.Copy(bits, px, 0, px.Length);
            var span = MemoryMarshal.Cast<byte, uint>(px.AsSpan());
            for (int i = 0; i < span.Length; i++) span[i] |= 0xFF000000; // GDI leaves alpha at 0

            var wb = new WriteableBitmap(bw, bh);
            using (var s = wb.PixelBuffer.AsStream()) s.Write(px, 0, px.Length);
            wb.Invalidate();
            return wb;
        }
        catch { return null; }
        finally
        {
            if (old != IntPtr.Zero) SelectObject(mem, old);
            if (dib != IntPtr.Zero) DeleteObject(dib);
            if (mem != IntPtr.Zero) DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] private static extern bool StretchBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, uint rop);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr dc, int mode);
}

/// <summary>Small composition helpers: Apple-like easing, fades, scales, rounded clips, soft shadow.</summary>
internal static class Motion
{
    public static Visual V(UIElement e) => ElementCompositionPreview.GetElementVisual(e);

    private static CompositionEasingFunction Ease(Compositor c) =>
        c.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0.8f), new Vector2(0.2f, 1f));   // quick out, soft landing

    /// <summary>Scale + fade, e.g. 0.92 -> 1 and 0 -> 1 when opening.</summary>
    public static void ScaleFade(UIElement e, float fromScale, float toScale, float fromOpacity, float toOpacity, int ms, Vector2? center = null, Action? done = null)
    {
        var v = V(e);
        var c = v.Compositor;
        if (center is { } p) v.CenterPoint = new Vector3(p, 0);
        var batch = done is null ? null : c.CreateScopedBatch(CompositionBatchTypes.Animation);

        var s = c.CreateVector3KeyFrameAnimation();
        s.InsertKeyFrame(0, new Vector3(fromScale, fromScale, 1));
        s.InsertKeyFrame(1, new Vector3(toScale, toScale, 1), Ease(c));
        s.Duration = TimeSpan.FromMilliseconds(ms);
        var o = c.CreateScalarKeyFrameAnimation();
        o.InsertKeyFrame(0, fromOpacity);
        o.InsertKeyFrame(1, toOpacity, Ease(c));
        o.Duration = TimeSpan.FromMilliseconds(ms);
        v.StartAnimation("Scale", s);
        v.StartAnimation("Opacity", o);

        if (batch is not null)
        {
            batch.End();
            batch.Completed += (_, _) => done!();
        }
    }

    /// <summary>Animates scale and lift (translation Y) to a target, from wherever they are now.</summary>
    public static void Lift(UIElement e, float scale, float liftY, int ms)
    {
        var v = V(e);
        var c = v.Compositor;
        var s = c.CreateVector3KeyFrameAnimation();
        s.InsertKeyFrame(1, new Vector3(scale, scale, 1), Ease(c));
        s.Duration = TimeSpan.FromMilliseconds(ms);
        var t = c.CreateScalarKeyFrameAnimation();
        t.InsertKeyFrame(1, liftY, Ease(c));
        t.Duration = TimeSpan.FromMilliseconds(ms);
        v.StartAnimation("Scale", s);
        v.StartAnimation("Translation.Y", t);
    }

    public static void Fade(UIElement e, float to, int ms)
    {
        var v = V(e);
        var o = v.Compositor.CreateScalarKeyFrameAnimation();
        o.InsertKeyFrame(1, to, Ease(v.Compositor));
        o.Duration = TimeSpan.FromMilliseconds(ms);
        v.StartAnimation("Opacity", o);
    }

    public static void SlideX(UIElement e, float to, int ms)
    {
        var v = V(e);
        var a = v.Compositor.CreateScalarKeyFrameAnimation();
        a.InsertKeyFrame(1, to, Ease(v.Compositor));
        a.Duration = TimeSpan.FromMilliseconds(ms);
        v.StartAnimation("Translation.X", a);
    }

    public static void SetOpacityNow(UIElement e, float value)
    {
        var v = V(e);
        v.StopAnimation("Opacity");
        v.Opacity = value;
    }

    /// <summary>Clips an element to a rounded rectangle (anti-aliased), following its size.</summary>
    public static void RoundClip(FrameworkElement e, float radius)
    {
        var v = V(e);
        var geo = v.Compositor.CreateRoundedRectangleGeometry();
        geo.CornerRadius = new Vector2(radius);
        v.Clip = v.Compositor.CreateGeometricClip(geo);
        void Size() => geo.Size = new Vector2((float)e.ActualWidth, (float)e.ActualHeight);
        e.SizeChanged += (_, _) => Size();
        Size();
    }

    /// <summary>
    /// A soft drop shadow for a rounded shape: stacked hairline rings with fading alpha, drawn
    /// around (not under) the shape so translucent glass stays clean.
    /// </summary>
    /// <param name="inset">How far the shape sits inside <paramref name="host"/> on every side.</param>
    public static void BuildShadow(Grid host, double radius, double inset, int spread = 18, double strength = 0.16, double offsetY = 6)
    {
        host.Children.Clear();
        for (int i = spread; i >= 1; i--)
        {
            double t = 1 - (double)i / (spread + 1);
            byte a = (byte)Math.Round(255 * strength * t * t / 3.2);
            host.Children.Add(new Border
            {
                Margin = new Thickness(inset - i, inset - i + offsetY, inset - i, Math.Max(0, inset - i - offsetY)),
                CornerRadius = new CornerRadius(radius + i),
                BorderThickness = new Thickness(1.6),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(a, 0, 0, 0)),
                IsHitTestVisible = false,
            });
        }
    }
}
