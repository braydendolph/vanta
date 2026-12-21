using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Vanta.Services;

namespace Vanta.Launcher;

/// <summary>
/// Vanta Apps: Launchpad for Windows. The screen behind is blurred and dimmed, a search pill sits
/// on top, and every app is laid out in a fixed 7-column paged grid. Launching an app, Esc, or a
/// click on the background closes it. It then waits hidden (memory trimmed) for 10 minutes, so
/// the next open from the taskbar is instant.
/// </summary>
public sealed partial class LauncherWindow : Window
{
    public const string WindowTitle = "Vanta Apps";
    public const uint RequestTag = 0x564E544C;   // 'VNTL'
    private const int IconPixels = 144;          // 2x the 72 px icons
    private static readonly TimeSpan IdleExit = TimeSpan.FromMinutes(10);

    private readonly PopupChrome _chrome;
    private readonly DispatcherQueueTimer _idle, _trim;
    private readonly SolidColorBrush _label = new(Windows.UI.Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF));
    private List<AppEntry> _all = new();
    private PagedGrid? _grid;
    private GridMetrics _metrics = GridMetrics.Launcher(4);
    private bool _dismissing, _loading;

    public LauncherWindow()
    {
        InitializeComponent();
        Title = WindowTitle;
        _chrome = new PopupChrome(this);
        _chrome.Deactivated += () => { Toggle.MarkClosed(); Dismiss(); };
        _chrome.Request = OnRequest;

        _idle = DispatcherQueue.CreateTimer();
        _idle.Interval = IdleExit;
        _idle.IsRepeating = false;
        _idle.Tick += (_, _) => Exit();
        _trim = DispatcherQueue.CreateTimer();
        _trim.Interval = TimeSpan.FromSeconds(2);
        _trim.IsRepeating = false;
        _trim.Tick += (_, _) => PopupChrome.TrimMemory();

        Motion.SetOpacityNow(Backdrop, 0);
        Motion.SetOpacityNow(Stage, 0);
    }

    private bool OnRequest(uint tag, string text)
    {
        if (tag != RequestTag) return false;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (text == "toggle" && !_chrome.IsHidden) Dismiss();
            else Show();
        });
        return true;
    }

    public void Show()
    {
        _idle.Stop();
        _trim.Stop();
        _dismissing = false;

        // Cover the work area of the screen the mouse is on.
        GetCursorPos(out var cur);
        var area = DisplayArea.GetFromPoint(new Windows.Graphics.PointInt32(cur.X, cur.Y), DisplayAreaFallback.Primary).WorkArea;
        double scale = PopupChrome.ScaleAt(cur.X, cur.Y);
        AppWindow.MoveAndResize(area);
        Snapshot.Source = ScreenSnapshot.Capture(area.X, area.Y, area.Width, area.Height, area.Width > 2560 ? 0.5 : 1) ?? Snapshot.Source;

        // Same look setting as the desktop folders: Clear (a light dim), Glass (frosted), Blur (heavy, darker).
        var look = VantaConfig.Load().FolderLook;
        if (look == WindowLook.Clear)
        {
            Frosted.Visibility = Visibility.Collapsed;
            Dim.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x33, 0, 0, 0));
        }
        else
        {
            // Blurred at a small size: smooth, cheap, and no halo along the screen edges.
            bool heavy = look == WindowLook.Blur;
            Frosted.Source = ScreenSnapshot.Capture(area.X, area.Y, area.Width, area.Height, heavy ? 0.125 : 0.2, heavy ? 8 : 6, Frosted.Source as Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap) ?? Frosted.Source;
            Frosted.Visibility = Visibility.Visible;
            Dim.Background = new SolidColorBrush(heavy ? Windows.UI.Color.FromArgb(0x59, 0x10, 0x14, 0x18) : Windows.UI.Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
        }

        // Fixed Apple-like sizes; only the number of rows (and, on narrow screens, columns) follows the screen.
        double wDip = area.Width / scale, hDip = area.Height / scale;
        int cols = Math.Clamp((int)((wDip - 64) / 132), 4, 7);
        int rows = Math.Clamp((int)((hDip - 112 - 64) / 126), 2, 5);
        var m = GridMetrics.Launcher(rows) with { Columns = cols };
        if (_grid is null || m != _metrics)
        {
            _metrics = m;
            GridHost.Children.Clear();
            _grid = new PagedGrid(m, Dots, _label, lightGlass: false) { LabelShadow = true };
            _grid.Invoked += Launch;
            GridHost.Children.Add(_grid);
        }

        Search.Text = "";
        Filter();
        Reload();

        Motion.SetOpacityNow(Backdrop, 0);
        Motion.SetOpacityNow(Stage, 0);
        _chrome.BringToFront();
        Search.Focus(FocusState.Programmatic);
        Motion.Fade(Backdrop, 1, 220);
        Motion.ScaleFade(Stage, 1.06f, 1f, 0f, 1f, 240,
            new System.Numerics.Vector2((float)(wDip / 2), (float)(hDip / 2)));
    }

    // Shows what we have at once; refreshes the list in the background (apps installed since).
    private void Reload()
    {
        if (_loading) return;
        _loading = true;
        AppCatalog.LoadAsync(DispatcherQueue, AppCatalog.AllApps, apps =>
        {
            _loading = false;
            bool changed = apps.Count != _all.Count ||
                           !apps.Select(a => a.ShellPath).SequenceEqual(_all.Select(a => a.ShellPath), StringComparer.OrdinalIgnoreCase);
            if (!changed) return;
            _all = apps;
            Filter();
        }, IconPixels);
    }

    private void Filter()
    {
        if (_grid is null) return;
        var q = Search.Text.Trim();
        IEnumerable<AppEntry> list = _all;
        if (q.Length > 0)
        {
            list = _all.Where(a => a.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase))
                       .OrderBy(a => a.Name.StartsWith(q, StringComparison.CurrentCultureIgnoreCase) ? 0
                                   : a.Name.Contains(" " + q, StringComparison.CurrentCultureIgnoreCase) ? 1 : 2)
                       .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase);
        }
        var items = list.ToList();
        _grid.SetItems(items);
        _shown = items;
        Status.Text = _loading && _all.Count == 0 ? "Loading apps…" : _all.Count == 0 ? "No apps found" : "No results";
        Status.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private List<AppEntry> _shown = new();

    private void Search_TextChanged(object sender, TextChangedEventArgs e) => Filter();

    private void Search_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter && _shown.FirstOrDefault() is { } first)
        {
            e.Handled = true;
            Launch(first);
        }
        else if (e.Key == Windows.System.VirtualKey.Down)
        {
            e.Handled = true;
            _grid?.FocusFirst();
        }
    }

    private void Root_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case Windows.System.VirtualKey.Escape:
                e.Handled = true;
                if (Search.Text.Length > 0) Search.Text = "";
                else Dismiss();
                break;
            case Windows.System.VirtualKey.PageDown:
                e.Handled = true;
                _grid?.Step(1);
                break;
            case Windows.System.VirtualKey.PageUp:
                e.Handled = true;
                _grid?.Step(-1);
                break;
        }
    }

    private void Launch(AppEntry a)
    {
        if (AppCatalog.Launch(a)) Dismiss();
    }

    // A click anywhere that isn't an app, the search pill or a page dot closes it, like Launchpad.
    private void Root_Tapped(object sender, TappedRoutedEventArgs e)
    {
        for (var d = e.OriginalSource as DependencyObject; d is not null; d = VisualTreeHelper.GetParent(d))
            if (d is Button || ReferenceEquals(d, SearchPill) || ReferenceEquals(d, Dots)) return;
        Dismiss();
    }

    private void Dismiss()
    {
        if (_dismissing || _chrome.IsHidden) return;
        _dismissing = true;
        Motion.Fade(Backdrop, 0, 160);
        Motion.ScaleFade(Stage, 1f, 1.04f, 1f, 0f, 160, done: () =>
        {
            if (!_dismissing) return;   // reopened meanwhile
            _chrome.Hide();
            _idle.Start();
            _trim.Start();
        });
    }

    private void Exit()
    {
        Title = "";
        _chrome.Close();
        Application.Current.Exit();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT pt);
    private struct POINT { public int X, Y; }
}

internal static class Toggle
{
    private static string StampPath => Path.Combine(VantaConfig.Folder, "launcher.closed");

    public static void MarkClosed()
    {
        try
        {
            Directory.CreateDirectory(VantaConfig.Folder);
            File.WriteAllText(StampPath, Environment.TickCount64.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch { }
    }

    public static bool JustClosedByTaskbarClick()
    {
        try
        {
            if (!File.Exists(StampPath)) return false;
            var text = File.ReadAllText(StampPath);
            File.Delete(StampPath);
            if (!long.TryParse(text, out var t) || Environment.TickCount64 - t > 1200) return false;
            GetCursorPos(out var pt);
            var root = GetAncestor(WindowFromPoint(pt), 2 /* GA_ROOT */);
            var cls = new System.Text.StringBuilder(64);
            GetClassName(root, cls, cls.Capacity);
            return cls.ToString() is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
        }
        catch { return false; }
    }

    private struct POINT { public int X, Y; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT pt);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT pt);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int max);
}
