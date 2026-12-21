using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Vanta.Services;

namespace Vanta.Launcher;

/// <summary>
/// The macOS-style folder popup: a rounded frosted-glass card with the folder's apps in a fixed
/// 4 x 4 grid (more pages if needed), opening from the folder icon. Started by the engine as
/// Vanta.exe --folder "path" --at l,t,r,b. After closing it stays hidden (memory trimmed) for a
/// while, and the next folder arrives over WM_COPYDATA and shows instantly.
/// </summary>
public sealed partial class FolderWindow : Window
{
    public const string WindowTitle = "Vanta folder";   // the engine finds us by this title
    public const uint RequestTag = 0x564E5446;           // 'VNTF', same as the engine

    private const double Margin = 34;        // room around the card for its shadow
    private const double Radius = 26;
    private const double PadX = 22, PadTop = 14, Header = 46, PadBottom = 14, DotsRow = 26;
    private const int IconPixels = 128;      // 2x the 64 px icons: crisp on any screen
    private static readonly TimeSpan IdleExit = TimeSpan.FromMinutes(10);

    private readonly PopupChrome _chrome;
    private readonly DispatcherQueueTimer _idle, _trim;
    private PagedGrid? _grid;
    private string _path = "";
    private bool _light;
    private bool _dismissing;

    public FolderWindow()
    {
        InitializeComponent();
        Title = WindowTitle;
        _chrome = new PopupChrome(this);
        _chrome.Deactivated += Dismiss;
        _chrome.Request = OnRequest;

        _idle = DispatcherQueue.CreateTimer();
        _idle.Interval = IdleExit;
        _idle.IsRepeating = false;
        _idle.Tick += (_, _) => Exit();
        _trim = DispatcherQueue.CreateTimer();
        _trim.Interval = TimeSpan.FromSeconds(2);
        _trim.IsRepeating = false;
        _trim.Tick += (_, _) => PopupChrome.TrimMemory();

        Motion.RoundClip(Bubble, (float)Radius);
        Motion.BuildShadow(Shadow, Radius, Margin);
        Motion.SetOpacityNow(Card, 0);
    }

    /// <summary>Started ahead of time (--folder-warm): stay hidden until a folder is opened.</summary>
    public void Warm()
    {
        _idle.Start();
        _trim.Start();
    }

    private bool OnRequest(uint tag, string text)
    {
        if (tag != RequestTag) return false;
        var bar = text.LastIndexOf('|');
        var path = bar < 0 ? text : text[..bar];
        var anchor = bar < 0 ? null : ParseRect(text[(bar + 1)..]);
        if (!Directory.Exists(path)) return false;
        DispatcherQueue.TryEnqueue(() => Open(path, anchor));
        return true;
    }

    /// <summary>Shows a folder next to its desktop icon (or at the mouse).</summary>
    public void Open(string path, int[]? anchor)
    {
        _idle.Stop();
        _trim.Stop();
        _dismissing = false;
        _path = path;
        _light = VantaConfig.Load().FolderGlass == FolderGlass.Light;
        TitleText.Text = Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } n ? n : path;

        var items = AppCatalog.FolderItems(path);
        int rows = Math.Clamp((items.Count + 3) / 4, 1, 4);
        var m = GridMetrics.Folder(rows);
        bool paged = items.Count > m.PerPage;

        // Size and place (physical pixels), while still hidden.
        GetCursorPos(out var cur);
        int l, t, r, b;
        if (anchor is { } a) { l = a[0]; t = a[1]; r = a[2]; b = a[3]; }
        else { l = r = cur.X; t = b = cur.Y; }
        double scale = PopupChrome.ScaleAt((l + r) / 2, (t + b) / 2);

        double cardW = m.Columns * m.CellWidth + 2 * PadX;
        double cardH = PadTop + Header + rows * m.CellHeight + (paged ? DotsRow : 0) + PadBottom;
        int w = (int)Math.Ceiling((cardW + 2 * Margin) * scale), h = (int)Math.Ceiling((cardH + 2 * Margin) * scale);
        int mg = (int)Math.Round(Margin * scale);

        var area = DisplayArea.GetFromPoint(new Windows.Graphics.PointInt32((l + r) / 2, (t + b) / 2), DisplayAreaFallback.Nearest).WorkArea;
        int gap = (int)(6 * scale);
        int x = (l + r) / 2 - w / 2;
        int y = b + gap - mg;                                              // card just below the icon
        if (y + h - mg > area.Y + area.Height) y = t - gap - h + mg;       // no room: above it
        x = Math.Clamp(x, area.X - mg + 8, Math.Max(area.X - mg + 8, area.X + area.Width - w + mg - 8));
        y = Math.Clamp(y, area.Y - mg + 8, Math.Max(area.Y - mg + 8, area.Y + area.Height - h + mg - 8));
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(x, y, w, h));

        // The glass: a snapshot of what's behind, blurred and tinted.
        Snapshot.Source = ScreenSnapshot.Capture(x, y, w, h);
        Snapshot.Width = w / scale;
        Snapshot.Height = h / scale;
        Canvas_SetOffset(-Margin);
        ApplyLook();

        Bubble.Width = cardW;
        Bubble.Height = cardH;
        Bubble.Margin = new Thickness(Margin);

        // The grid.
        var label = new SolidColorBrush(_light ? Windows.UI.Color.FromArgb(0xFF, 0x1D, 0x1D, 0x1F) : Windows.UI.Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF));
        GridHost.Children.Clear();
        _grid = new PagedGrid(m, Dots, label, _light);
        _grid.Invoked += Launch;
        _grid.SetItems(items);
        GridHost.Children.Add(_grid);
        EmptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Foreground = label;
        AppCatalog.LoadIcons(DispatcherQueue, items, IconPixels);

        // Open from the folder icon: scale 0.92 -> 1 and fade in, centred on the icon.
        var from = new Vector2((float)(((l + r) / 2.0 - x) / scale), (float)(((t + b) / 2.0 - y) / scale));
        Motion.SetOpacityNow(Card, 0);
        _chrome.BringToFront();
        Motion.ScaleFade(Card, 0.92f, 1f, 0f, 1f, 200, from);
    }

    private void Canvas_SetOffset(double offset)
    {
        Microsoft.UI.Xaml.Controls.Canvas.SetLeft(Snapshot, offset);
        Microsoft.UI.Xaml.Controls.Canvas.SetTop(Snapshot, offset);
    }

    private void ApplyLook()
    {
        Glass.Background = _light
            ? new AcrylicBrush { TintColor = Windows.UI.Color.FromArgb(0xFF, 0xF5, 0xF5, 0xF7), TintOpacity = 0.42, TintLuminosityOpacity = 0.62, FallbackColor = Windows.UI.Color.FromArgb(0xF0, 0xF2, 0xF2, 0xF5) }
            : new AcrylicBrush { TintColor = Windows.UI.Color.FromArgb(0xFF, 0x1E, 0x1E, 0x22), TintOpacity = 0.38, TintLuminosityOpacity = 0.5, FallbackColor = Windows.UI.Color.FromArgb(0xF0, 0x26, 0x26, 0x2A) };

        // A fine light rim, brighter at the top, like light catching the edge of glass.
        var rim = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(0, 1) };
        rim.GradientStops.Add(new GradientStop { Offset = 0, Color = Windows.UI.Color.FromArgb(_light ? (byte)0xC0 : (byte)0x5C, 0xFF, 0xFF, 0xFF) });
        rim.GradientStops.Add(new GradientStop { Offset = 1, Color = Windows.UI.Color.FromArgb(_light ? (byte)0x50 : (byte)0x16, 0xFF, 0xFF, 0xFF) });
        Rim.BorderBrush = rim;

        var text = _light ? Windows.UI.Color.FromArgb(0xFF, 0x1D, 0x1D, 0x1F) : Colors.White;
        TitleText.Foreground = new SolidColorBrush(text);
        ExplorerGlyph.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(0xB0, text.R, text.G, text.B));
        ExplorerButton.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(Windows.UI.Color.FromArgb(0x22, text.R, text.G, text.B));
        ExplorerButton.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(Windows.UI.Color.FromArgb(0x12, text.R, text.G, text.B));
    }

    /// <summary>Fades the card out and hides; the process waits a while for the next folder.</summary>
    private void Dismiss()
    {
        if (_dismissing || _chrome.IsHidden) return;
        _dismissing = true;
        Motion.ScaleFade(Card, 1f, 0.96f, 1f, 0f, 130, done: () =>
        {
            if (!_dismissing) return;   // reopened meanwhile
            _chrome.Hide();
            GridHost.Children.Clear();
            _grid = null;
            Snapshot.Source = null;
            _idle.Start();
            _trim.Start();
        });
    }

    private void Exit()
    {
        Title = "";                 // the engine must not pick us any more
        _chrome.Close();
        Application.Current.Exit();
    }

    private void Launch(AppEntry a)
    {
        if (AppCatalog.Launch(a)) Dismiss();
    }

    private void OpenInExplorer_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_path}\"") { UseShellExecute = true })?.Dispose(); }
        catch { }
        Dismiss();
    }

    // A click in the transparent margin around the card counts as outside.
    private void Root_Tapped(object sender, TappedRoutedEventArgs e)
    {
        for (var d = e.OriginalSource as DependencyObject; d is not null; d = VisualTreeHelper.GetParent(d))
            if (ReferenceEquals(d, Bubble)) return;
        Dismiss();
    }

    private void Root_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case Windows.System.VirtualKey.Escape:
                e.Handled = true;
                Dismiss();
                break;
            case Windows.System.VirtualKey.PageDown:
                _grid?.Step(1);
                break;
            case Windows.System.VirtualKey.PageUp:
                _grid?.Step(-1);
                break;
        }
    }

    public static int[]? ParseRect(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var parts = text.Split(',');
        if (parts.Length != 4) return null;
        var r = new int[4];
        for (int i = 0; i < 4; i++)
            if (!int.TryParse(parts[i], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out r[i])) return null;
        return r;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT pt);
    private struct POINT { public int X, Y; }
}
