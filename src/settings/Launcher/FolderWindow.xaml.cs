using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Vanta.Services;

namespace Vanta.Launcher;

/// <summary>
/// The Apple-style folder popup: a desktop folder's shortcuts as an icon grid, shown next to
/// the folder icon. Started by the engine as Vanta.exe --folder "path" --at l,t,r,b.
/// </summary>
public sealed partial class FolderWindow : Window
{
    private const double TitleRow = 44, ButtonRow = 40, Pad = 24;

    private readonly PopupChrome _chrome;
    private readonly string _path;
    private readonly FolderLook _look;
    private readonly int[]? _anchor;
    private readonly double _scale;

    public FolderWindow(string path, int[]? anchor)
    {
        InitializeComponent();
        _path = path;
        _anchor = anchor;
        _look = VantaConfig.Load().Folders;
        TitleText.Text = Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } n ? n : path;
        Title = "Vanta folder - " + TitleText.Text;

        _chrome = new PopupChrome(this, rounded: true);
        var tint = _look.Tint;
        _chrome.SetAcrylic(Windows.UI.Color.FromArgb(255, (byte)(tint >> 16), (byte)(tint >> 8), (byte)tint),
                           ((tint >> 24) & 0xFF) / 255f,
                           _look.Blur == FolderBlur.Frosted ? 0.85f : 0.1f,
                           thin: _look.Blur != FolderBlur.Frosted);

        GetCursorPos(out var cur);
        int ax = anchor is null ? cur.X : (anchor[0] + anchor[2]) / 2, ay = anchor is null ? cur.Y : (anchor[1] + anchor[3]) / 2;
        _scale = PopupChrome.ScaleAt(ax, ay);

        Place(0);
        AppCatalog.LoadAsync(DispatcherQueue, () => AppCatalog.FolderItems(_path), OnItemsLoaded,
                             (int)Math.Round(_look.IconSize * _scale));
    }

    public void Show() => _chrome.BringToFront();

    private double CellWidth => Math.Max(_look.IconSize + 36, 92);
    private double CellHeight => _look.IconSize + 16 + 6 + 32 + 4; // padding, spacing, two text lines, item margin

    private void OnItemsLoaded(List<AppEntry> items)
    {
        foreach (var e in items)
        {
            e.IconSize = _look.IconSize;
            e.CellWidth = CellWidth;
        }
        Items.ItemsSource = items;
        EmptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Place(items.Count);
    }

    /// <summary>Sizes the popup for its items and puts it just below (or above) the folder icon.</summary>
    private void Place(int count)
    {
        int cols = _look.Columns;
        int rows = Math.Clamp((count + cols - 1) / cols, 1, _look.MaxRows);
        double wDip = cols * (CellWidth + 8) + Pad + 16;
        double hDip = TitleRow + rows * CellHeight + ButtonRow + Pad;
        int w = (int)Math.Ceiling(wDip * _scale), h = (int)Math.Ceiling(hDip * _scale);

        GetCursorPos(out var cur);
        int l, t, r, b;
        if (_anchor is { } a) { l = a[0]; t = a[1]; r = a[2]; b = a[3]; }
        else { l = r = cur.X; t = b = cur.Y; }

        var area = DisplayArea.GetFromPoint(new Windows.Graphics.PointInt32((l + r) / 2, (t + b) / 2), DisplayAreaFallback.Nearest).WorkArea;
        w = Math.Min(w, area.Width - 16);
        h = Math.Min(h, area.Height - 16);
        int gap = (int)(8 * _scale);
        int x = (l + r) / 2 - w / 2;
        int y = b + gap;
        if (y + h > area.Y + area.Height) y = t - gap - h;          // no room below: open above
        x = Math.Clamp(x, area.X + 8, area.X + area.Width - w - 8);
        y = Math.Clamp(y, area.Y + 8, area.Y + area.Height - h - 8);
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(x, y, w, h));
    }

    private void Items_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is AppEntry a && AppCatalog.Launch(a)) _chrome.Close();
    }

    private void OpenInExplorer_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_path}\"") { UseShellExecute = true })?.Dispose(); }
        catch { }
        _chrome.Close();
    }

    private void Root_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape)
        {
            e.Handled = true;
            _chrome.Close();
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT pt);
    private struct POINT { public int X, Y; }
}
