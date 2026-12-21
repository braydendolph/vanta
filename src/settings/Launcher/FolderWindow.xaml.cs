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
/// A desktop folder opened the macOS way: full-screen blur, the folder's name floating above a
/// wide, very translucent glass card with its apps (up to 8 per row, 72 px icons). Started by
/// the engine as Vanta.exe --folder "path" --at l,t,r,b. After closing it waits hidden (memory
/// trimmed) for a while; the next folder arrives over WM_COPYDATA and shows instantly.
/// </summary>
public sealed partial class FolderWindow : Window
{
    public const string WindowTitle = "Vanta folder";   // the engine finds us by this title
    public const uint RequestTag = 0x564E5446;           // 'VNTF', same as the engine

    private const int MaxColumns = 8, MaxRows = 4;
    private const double CardPadX = 40, CardPadTop = 34, CardPadBottom = 26;
    private const int IconPixels = 144;      // 2x the 72 px icons: crisp on any screen
    private static readonly TimeSpan IdleExit = TimeSpan.FromMinutes(10);

    private readonly PopupChrome _chrome;
    private readonly DispatcherQueueTimer _idle, _trim;
    private PagedGrid? _grid;
    private string _path = "";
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

        // The screen blur: in-app acrylic over the still snapshot, almost no tint, so the
        // wallpaper's colours come through.
        Blur.Background = new AcrylicBrush
        {
            TintColor = Colors.Black,
            TintOpacity = 0.04,
            TintLuminosityOpacity = 0.06,
            FallbackColor = Windows.UI.Color.FromArgb(0xD0, 0x10, 0x14, 0x1C),
        };
        Motion.SetOpacityNow(Backdrop, 0);
        Motion.SetOpacityNow(Stage, 0);
        PopupChrome.Log("folder popup process ready (full-screen overlay over a still snapshot)");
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
        PopupChrome.Log("folder request: " + path);
        DispatcherQueue.TryEnqueue(() => Open(path, anchor));
        return true;
    }

    /// <summary>Shows a folder on the monitor its desktop icon is on (or the mouse's).</summary>
    public void Open(string path, int[]? anchor)
    {
        _idle.Stop();
        _trim.Stop();
        _dismissing = false;
        _path = path;
        bool light = VantaConfig.Load().FolderGlass == FolderGlass.Light;
        var name = Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } n ? n : path;
        TitleText.Text = TitleShadow.Text = name;

        // Cover the whole monitor (still hidden while we set up).
        GetCursorPos(out var cur);
        int px = anchor is { } a ? (a[0] + a[2]) / 2 : cur.X, py = anchor is { } b ? (b[1] + b[3]) / 2 : cur.Y;
        var display = DisplayArea.GetFromPoint(new Windows.Graphics.PointInt32(px, py), DisplayAreaFallback.Nearest);
        var bounds = display.OuterBounds;
        double scale = PopupChrome.ScaleAt(px, py);
        AppWindow.MoveAndResize(bounds);
        Snapshot.Source = ScreenSnapshot.Capture(bounds.X, bounds.Y, bounds.Width, bounds.Height, bounds.Width > 2560 ? 0.5 : 1) ?? Snapshot.Source;

        // Fixed sizes; up to 8 columns (fewer only if the screen is narrow), up to 4 rows, then pages.
        var items = AppCatalog.FolderItems(path);
        double screenW = bounds.Width / scale, screenH = bounds.Height / scale;
        int cols = Math.Clamp((int)((screenW - 2 * CardPadX - 120) / 124), 3, MaxColumns);
        int rowsFit = Math.Clamp((int)((screenH - 260) / 122), 1, MaxRows);
        int rows = Math.Clamp((items.Count + cols - 1) / cols, 1, rowsFit);
        var m = GridMetrics.Folder(cols, rows);

        // The glass card: a faint white veil over the blurred screen, a fine light rim.
        Face.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(light ? (byte)0x3A : (byte)0x1C, 0xFF, 0xFF, 0xFF));
        var rim = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(0, 1) };
        rim.GradientStops.Add(new GradientStop { Offset = 0, Color = Windows.UI.Color.FromArgb(light ? (byte)0x80 : (byte)0x4A, 0xFF, 0xFF, 0xFF) });
        rim.GradientStops.Add(new GradientStop { Offset = 1, Color = Windows.UI.Color.FromArgb(light ? (byte)0x30 : (byte)0x14, 0xFF, 0xFF, 0xFF) });
        Face.BorderBrush = rim;
        Card.Width = cols * m.CellWidth + 2 * CardPadX;
        TitleArea.MaxWidth = Card.Width - 80;

        GridHost.Children.Clear();
        _grid = new PagedGrid(m, Dots, new SolidColorBrush(Colors.White), lightGlass: false);
        _grid.Invoked += Launch;
        _grid.SetItems(items);
        GridHost.Children.Add(_grid);
        EmptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AppCatalog.LoadIcons(DispatcherQueue, items, IconPixels);

        // In: the screen blurs, the card scales 0.96 -> 1 and fades in.
        Motion.SetOpacityNow(Backdrop, 0);
        Motion.SetOpacityNow(Stage, 0);
        _chrome.BringToFront();
        Motion.Fade(Backdrop, 1, 220);
        Motion.ScaleFade(Stage, 0.96f, 1f, 0f, 1f, 200, new Vector2((float)(screenW / 2), (float)(screenH / 2)));
        PopupChrome.SignalFolderShown();
    }

    /// <summary>Fades out and hides; the process waits a while for the next folder.</summary>
    private void Dismiss()
    {
        if (_dismissing || _chrome.IsHidden) return;
        _dismissing = true;
        Motion.Fade(Backdrop, 0, 160);
        Motion.ScaleFade(Stage, 1f, 0.97f, 1f, 0f, 150, done: () =>
        {
            if (!_dismissing) return;   // reopened meanwhile
            _chrome.Hide();
            GridHost.Children.Clear();
            _grid = null;   // the snapshot stays: a stale one beats an empty frame on the next open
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

    // A click anywhere outside the card and title closes it, like macOS.
    private void Root_Tapped(object sender, TappedRoutedEventArgs e)
    {
        for (var d = e.OriginalSource as DependencyObject; d is not null; d = VisualTreeHelper.GetParent(d))
            if (ReferenceEquals(d, Card) || ReferenceEquals(d, TitleArea)) return;
        Dismiss();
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
