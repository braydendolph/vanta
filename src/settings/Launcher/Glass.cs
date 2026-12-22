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
    public static WriteableBitmap? Capture(int x, int y, int w, int h, double scale = 1) => Capture(x, y, w, h, scale, 0, null);

    /// <summary>
    /// Captures a screen area, optionally blurred (box blur, three passes, edges clamped so there is
    /// no dark or light halo at the borders). Reuses <paramref name="reuse"/> when it is the right size.
    /// </summary>
    public static WriteableBitmap? Capture(int x, int y, int w, int h, double scale, int blurRadius, WriteableBitmap? reuse)
    {
        var shot = CapturePixels(x, y, w, h, scale);
        if (shot is not { } p) return null;
        if (blurRadius > 0)
        {
            Blur(p.Px, p.W, p.H, blurRadius);
            Saturate(p.Px, 1.35f);   // frosted glass on iOS keeps colours lively
        }
        var wb = reuse is not null && reuse.PixelWidth == p.W && reuse.PixelHeight == p.H ? reuse : new WriteableBitmap(p.W, p.H);
        using (var s = wb.PixelBuffer.AsStream()) s.Write(p.Px, 0, p.Px.Length);
        wb.Invalidate();
        return wb;
    }

    private static (byte[] Px, int W, int H)? CapturePixels(int x, int y, int w, int h, double scale)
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
            return (px, bw, bh);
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

    private static void Saturate(byte[] px, float amount)
    {
        for (int i = 0; i < px.Length; i += 4)
        {
            float b = px[i], g = px[i + 1], r = px[i + 2];
            float y = 0.114f * b + 0.587f * g + 0.299f * r;
            px[i] = (byte)Math.Clamp(y + (b - y) * amount, 0, 255);
            px[i + 1] = (byte)Math.Clamp(y + (g - y) * amount, 0, 255);
            px[i + 2] = (byte)Math.Clamp(y + (r - y) * amount, 0, 255);
        }
    }

    // Three box blurs approximate a gaussian. Separable, running sums, edges clamped.
    private static void Blur(byte[] px, int w, int h, int r)
    {
        var tmp = new byte[px.Length];
        for (int pass = 0; pass < 3; pass++)
        {
            BoxH(px, tmp, w, h, r);
            BoxV(tmp, px, w, h, r);
        }
    }

    private static void BoxH(byte[] src, byte[] dst, int w, int h, int r)
    {
        int n = 2 * r + 1;
        for (int y = 0; y < h; y++)
        {
            int row = y * w * 4;
            for (int ch = 0; ch < 3; ch++)
            {
                int sum = 0;
                for (int k = -r; k <= r; k++) sum += src[row + Math.Clamp(k, 0, w - 1) * 4 + ch];
                for (int x = 0; x < w; x++)
                {
                    dst[row + x * 4 + ch] = (byte)(sum / n);
                    sum += src[row + Math.Min(x + r + 1, w - 1) * 4 + ch] - src[row + Math.Max(x - r, 0) * 4 + ch];
                }
            }
            for (int x = 0; x < w; x++) dst[row + x * 4 + 3] = 255;
        }
    }

    private static void BoxV(byte[] src, byte[] dst, int w, int h, int r)
    {
        int n = 2 * r + 1, stride = w * 4;
        for (int x = 0; x < w; x++)
        {
            for (int ch = 0; ch < 3; ch++)
            {
                int col = x * 4 + ch, sum = 0;
                for (int k = -r; k <= r; k++) sum += src[Math.Clamp(k, 0, h - 1) * stride + col];
                for (int y = 0; y < h; y++)
                {
                    dst[y * stride + col] = (byte)(sum / n);
                    sum += src[Math.Min(y + r + 1, h - 1) * stride + col] - src[Math.Max(y - r, 0) * stride + col];
                }
            }
            for (int y = 0; y < h; y++) dst[y * stride + x * 4 + 3] = 255;
        }
    }

    /// <summary>
    /// Leaves a window out of screen captures, so the area behind it can be captured while it is
    /// open (to keep the glass right while the window is dragged). False on old Windows builds.
    /// </summary>
    public static bool ExcludeFromCapture(IntPtr hwnd, bool exclude) =>
        SetWindowDisplayAffinity(hwnd, exclude ? 0x11u /* WDA_EXCLUDEFROMCAPTURE */ : 0u /* WDA_NONE */);

    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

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

/// <summary>
/// Small composition helpers. Vanta has no animations: these set the final state at once
/// (kept as helpers so callers read the same), plus rounded clips and text shadows.
/// </summary>
internal static class Motion
{
    public static Visual V(UIElement e) => ElementCompositionPreview.GetElementVisual(e);

    /// <summary>Sets scale and opacity at once, then runs <paramref name="done"/>.</summary>
    public static void ScaleFade(UIElement e, float fromScale, float toScale, float fromOpacity, float toOpacity, int ms, Vector2? center = null, Action? done = null)
    {
        var v = V(e);
        v.StopAnimation("Scale");
        v.StopAnimation("Opacity");
        if (center is { } p) v.CenterPoint = new Vector3(p, 0);
        v.Scale = new Vector3(toScale, toScale, 1);
        v.Opacity = toOpacity;
        done?.Invoke();
    }

    public static void Fade(UIElement e, float to, int ms) => SetOpacityNow(e, to);

    public static void SlideX(UIElement e, float to, int ms)
    {
        var v = V(e);
        v.StopAnimation("Translation.X");
        v.Properties.InsertVector3("Translation", new Vector3(to, 0, 0));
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
    /// A soft shadow under a text block (keeps white labels readable on any wallpaper): copies of
    /// the text in translucent black, a pixel down and around it, under the real text. Plain XAML,
    /// so it always lines up exactly with the text.
    /// </summary>
    public static Grid WithTextShadow(TextBlock text, float blur = 5, float opacity = 0.65f)
    {
        var host = new Grid { HorizontalAlignment = text.HorizontalAlignment, VerticalAlignment = text.VerticalAlignment };
        (double X, double Y, double A)[] layers = { (0, 1, 0.55), (0, 1.5, 0.25), (0.6, 1, 0.18), (-0.6, 1, 0.18) };
        foreach (var (x, y, a) in layers)
        {
            var copy = new TextBlock
            {
                FontSize = text.FontSize, FontWeight = text.FontWeight, FontFamily = text.FontFamily,
                TextAlignment = text.TextAlignment, TextWrapping = text.TextWrapping, TextTrimming = text.TextTrimming,
                MaxLines = text.MaxLines, Width = text.Width, HorizontalAlignment = text.HorizontalAlignment,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb((byte)(255 * a * opacity / 0.65f), 0, 0, 0)),
                RenderTransform = new TranslateTransform { X = x, Y = y },
                IsHitTestVisible = false,
            };
            copy.SetBinding(TextBlock.TextProperty, new Microsoft.UI.Xaml.Data.Binding { Source = text, Path = new PropertyPath("Text") });
            host.Children.Add(copy);
        }
        host.Children.Add(text);
        _ = blur;
        return host;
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
