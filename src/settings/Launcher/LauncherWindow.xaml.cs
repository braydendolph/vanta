using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Vanta.Services;

namespace Vanta.Launcher;

/// <summary>
/// Vanta Apps: a Launchpad-style overlay with every app on the PC. Its own short-lived
/// process (Vanta.exe --launcher); it closes after launching something, on Esc, or on a
/// click outside the icons.
/// </summary>
public sealed partial class LauncherWindow : Window
{
    private readonly PopupChrome _chrome;
    private List<AppEntry> _all = new();

    public LauncherWindow()
    {
        InitializeComponent();
        _chrome = new PopupChrome(this, rounded: false);
        _chrome.Deactivated += () => { Toggle.MarkClosed(); _chrome.Close(); };
        _chrome.SetAcrylic(Windows.UI.Color.FromArgb(255, 0x0A, 0x10, 0x18), 0.35f, 0.25f, thin: false);

        // Cover the work area of the screen the mouse is on.
        GetCursorPos(out var cur);
        var area = DisplayArea.GetFromPoint(new Windows.Graphics.PointInt32(cur.X, cur.Y), DisplayAreaFallback.Primary).WorkArea;
        AppWindow.MoveAndResize(area);

        double scale = PopupChrome.ScaleAt(cur.X, cur.Y);
        AppCatalog.LoadAsync(DispatcherQueue, AppCatalog.AllApps, OnAppsLoaded, (int)Math.Round(64 * scale));
        Activated += (_, _) => Search.Focus(FocusState.Programmatic);
    }

    public void Show() => _chrome.BringToFront();

    private void OnAppsLoaded(List<AppEntry> apps)
    {
        _all = apps;
        Filter();
    }

    private void Filter()
    {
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
        Apps.ItemsSource = items;
        Status.Text = _all.Count == 0 ? "No apps found." : "No apps match.";
        Status.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e) => Filter();

    private void Search_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter && Apps.Items.FirstOrDefault() is AppEntry first)
        {
            e.Handled = true;
            Launch(first);
        }
        else if (e.Key == Windows.System.VirtualKey.Down && Apps.Items.Count > 0)
        {
            e.Handled = true;
            (Apps.ContainerFromIndex(0) as Control)?.Focus(FocusState.Keyboard);
        }
    }

    private void Root_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape)
        {
            e.Handled = true;
            _chrome.Close();
        }
    }

    private void Apps_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is AppEntry a) Launch(a);
    }

    private void Launch(AppEntry a)
    {
        if (AppCatalog.Launch(a)) _chrome.Close();
    }

    // A click anywhere that isn't an app tile or the search box closes the overlay.
    private void Root_Tapped(object sender, TappedRoutedEventArgs e)
    {
        for (var d = e.OriginalSource as DependencyObject; d is not null; d = VisualTreeHelper.GetParent(d))
            if (d is GridViewItem || d is TextBox || d is Microsoft.UI.Xaml.Controls.Primitives.ScrollBar) return;
        _chrome.Close();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT pt);
    private struct POINT { public int X, Y; }
}

/// <summary>
/// Makes a pinned "Vanta Apps" taskbar icon act as a toggle. Clicking the taskbar first takes
/// focus from the open launcher (so it closes), then starts a new launcher; that new one sees
/// the launcher was closed a moment ago from a taskbar click and quietly exits.
/// </summary>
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
