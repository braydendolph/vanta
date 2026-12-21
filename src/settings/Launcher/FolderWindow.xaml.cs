using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Vanta.Services;

namespace Vanta.Launcher;

/// <summary>
/// A desktop folder as a small rounded pop-out window: the folder's name in the title bar (click
/// it to rename), Open in File Explorer and close buttons, and its apps in a 4-column grid.
/// Looks: Clear (default), Glass, Blur. Started by the engine as Vanta.exe --folder "path"; after
/// closing it waits hidden (memory trimmed) and the next folder arrives over WM_COPYDATA.
/// </summary>
public sealed partial class FolderWindow : Window
{
    public const string WindowTitle = "Vanta folder";   // the engine finds us by this title
    public const uint RequestTag = 0x564E5446;           // 'VNTF', same as the engine

    private const double CardWidth = 560, Margin = 1, Radius = 26, HeaderHeight = 52, PadTop = 10, PadBottom = 22, PadX = 26;
    private const int Columns = 4, MaxVisibleRows = 4;
    private const int IconPixels = 128;      // 2x the 64 px icons
    private static readonly GridMetrics Metrics = new(Columns, 1, (CardWidth - 2 * PadX) / Columns, 106, 64, 12);
    private static readonly TimeSpan IdleExit = TimeSpan.FromMinutes(10);

    private readonly PopupChrome _chrome;
    private readonly DispatcherQueueTimer _idle, _trim;
    private bool _dragging;                  // left out of screen captures while dragged, so we can see behind it
    private readonly TextBlock _title = new()
    {
        FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(Colors.White),
        TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1,
    };
    private string _path = "";
    private WindowLook _look = WindowLook.Clear;
    private bool _rename = true, _renaming, _dismissing;
    private double _scale = 1;
    private long _lastCapture;

    public FolderWindow()
    {
        InitializeComponent();
        Title = WindowTitle;
        _chrome = new PopupChrome(this);
        _chrome.Deactivated += Dismiss;
        _chrome.Request = OnRequest;
        // While dragged, the window is left out of screen captures so the glass can follow the
        // desktop behind it. Only then: otherwise screenshots wouldn't show the window at all.
        _chrome.MoveStarted += () => _dragging = ScreenSnapshot.ExcludeFromCapture(_chrome.Hwnd, true);
        _chrome.Moved += () => { if (_dragging) RefreshBehind(throttle: true); };
        _chrome.MoveEnded += () =>
        {
            if (!_dragging) return;
            RefreshBehind(throttle: false);
            ScreenSnapshot.ExcludeFromCapture(_chrome.Hwnd, false);
            _dragging = false;
        };

        _idle = Timer(IdleExit, Exit);
        _trim = Timer(TimeSpan.FromSeconds(2), PopupChrome.TrimMemory);

        TitleHost.Children.Add(Motion.WithTextShadow(_title, 6, 0.55f));
        _title.Tapped += Title_Tapped;
        Motion.RoundClip(Card, (float)Radius);
        Motion.SetOpacityNow(Stage, 0);
        PopupChrome.Log("folder window process ready (pop-out over a desktop snapshot)");
    }

    private DispatcherQueueTimer Timer(TimeSpan interval, Action tick)
    {
        var t = DispatcherQueue.CreateTimer();
        t.Interval = interval;
        t.IsRepeating = false;
        t.Tick += (_, _) => tick();
        return t;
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
        if (!Directory.Exists(path)) return false;
        PopupChrome.Log("folder request: " + path);
        DispatcherQueue.TryEnqueue(() => Open(path, bar < 0 ? null : ParseRect(text[(bar + 1)..])));
        return true;
    }

    /// <summary>Opens a folder, centred on the monitor its desktop icon is on.</summary>
    public void Open(string path, int[]? anchor)
    {
        _idle.Stop();
        _trim.Stop();
        _dismissing = false;
        EndRename(save: false);
        _path = path;
        var cfg = VantaConfig.Load();
        _look = cfg.FolderLook;
        _rename = cfg.FolderRename;
        _title.Text = FolderName(path);
        Problem.Visibility = Visibility.Collapsed;

        var items = AppCatalog.FolderItems(path);
        int rows = Math.Clamp((items.Count + Columns - 1) / Columns, 1, MaxVisibleRows);

        // Size and place (physical pixels) while still hidden.
        GetCursorPos(out var cur);
        int px = anchor is { } a ? (a[0] + a[2]) / 2 : cur.X, py = anchor is { } b ? (b[1] + b[3]) / 2 : cur.Y;
        _scale = PopupChrome.ScaleAt(px, py);
        double cardH = HeaderHeight + PadTop + rows * Metrics.CellHeight + PadBottom;
        int w = (int)Math.Ceiling((CardWidth + 2 * Margin) * _scale), h = (int)Math.Ceiling((cardH + 2 * Margin) * _scale);
        var area = DisplayArea.GetFromPoint(new Windows.Graphics.PointInt32(px, py), DisplayAreaFallback.Nearest).WorkArea;
        int x = area.X + (area.Width - w) / 2, y = area.Y + (area.Height - h) / 2;
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(x, y, w, h));
        // The window is cut to the card's shape, 1 px outside it. The card's own smooth edge sits
        // inside the cut, and the hairline between them shows the desktop image, so the edge is
        // clean and nothing stale can show around the card (animated wallpapers, windows behind).
        _chrome.SetRoundRegion(w, h, (int)Math.Round((Radius + Margin) * _scale));

        Card.Width = CardWidth;
        Card.Height = cardH;
        Card.Margin = new Thickness(Margin);
        Canvas.SetLeft(Frosted, -Margin);
        Canvas.SetTop(Frosted, -Margin);
        Frosted.Width = Behind.Width = w / _scale;
        Frosted.Height = Behind.Height = h / _scale;
        ApplyLook();
        RefreshBehind(throttle: false);

        BuildTiles(items);
        AppCatalog.LoadIcons(DispatcherQueue, items, IconPixels);

        Motion.SetOpacityNow(Stage, 0);
        _chrome.BringToFront();
        Motion.ScaleFade(Stage, 0.96f, 1f, 0f, 1f, 180, new Vector2((float)(w / _scale / 2), (float)(h / _scale / 2)));
        PopupChrome.SignalFolderShown();
    }

    private void BuildTiles(List<AppEntry> items)
    {
        Tiles.Children.Clear();
        Tiles.RowDefinitions.Clear();
        Tiles.ColumnDefinitions.Clear();
        for (int c = 0; c < Columns; c++) Tiles.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Metrics.CellWidth) });
        int rows = Math.Max(1, (items.Count + Columns - 1) / Columns);
        for (int r = 0; r < rows; r++) Tiles.RowDefinitions.Add(new RowDefinition { Height = new GridLength(Metrics.CellHeight) });
        var label = new SolidColorBrush(Colors.White);
        for (int i = 0; i < items.Count; i++)
        {
            var tile = Tile.Create(items[i], Metrics, label, lightGlass: false, Launch, labelShadow: true);
            Grid.SetColumn(tile, i % Columns);
            Grid.SetRow(tile, i / Columns);
            Tiles.Children.Add(tile);
        }
        Scroller.ChangeView(null, 0, null, true);
        EmptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---- looks ----

    private void ApplyLook()
    {
        (byte face, byte rimTop, byte rimBottom) = _look switch
        {
            WindowLook.Glass => ((byte)0x2E, (byte)0x66, (byte)0x30),
            WindowLook.Blur => ((byte)0x00, (byte)0x2A, (byte)0x14),
            _ => ((byte)0x0D, (byte)0x80, (byte)0x4A),
        };
        Face.Background = _look == WindowLook.Blur
            ? new SolidColorBrush(Windows.UI.Color.FromArgb(0x73, 0x14, 0x18, 0x1C))
            : new SolidColorBrush(Windows.UI.Color.FromArgb(face, 0xFF, 0xFF, 0xFF));
        var rim = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(0, 1) };
        rim.GradientStops.Add(new GradientStop { Offset = 0, Color = Windows.UI.Color.FromArgb(rimTop, 0xFF, 0xFF, 0xFF) });
        rim.GradientStops.Add(new GradientStop { Offset = 1, Color = Windows.UI.Color.FromArgb(rimBottom, 0xFF, 0xFF, 0xFF) });
        Rim.BorderBrush = rim;
        Frosted.Visibility = _look == WindowLook.Clear ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Re-reads the desktop behind the window (sharp for the edges, blurred for the glass).</summary>
    private void RefreshBehind(bool throttle)
    {
        long now = Environment.TickCount64;
        if (throttle && now - _lastCapture < 33) return;
        // Once shown, only while it's left out of captures (else we'd capture ourselves).
        if (!_chrome.IsHidden && !_dragging && Motion.V(Stage).Opacity > 0.01f) return;
        _lastCapture = now;
        if (!GetWindowRect(_chrome.Hwnd, out var r)) return;
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        Behind.Source = ScreenSnapshot.Capture(r.Left, r.Top, w, h, 1, 0, Behind.Source as WriteableBitmap) ?? Behind.Source;
        if (_look != WindowLook.Clear)
        {
            // Blur at a fraction of the size: cheap, smooth, and no halo at the edges.
            double s = _look == WindowLook.Blur ? 0.25 : 0.4;
            int radius = _look == WindowLook.Blur ? 7 : 5;
            Frosted.Source = ScreenSnapshot.Capture(r.Left, r.Top, w, h, s, radius, Frosted.Source as WriteableBitmap) ?? Frosted.Source;
        }
    }

    // ---- closing ----

    private void Dismiss()
    {
        if (_dismissing || _chrome.IsHidden) return;
        _dismissing = true;
        EndRename(save: false);
        Motion.ScaleFade(Stage, 1f, 0.97f, 1f, 0f, 120, done: () =>
        {
            if (!_dismissing) return;   // reopened meanwhile
            _chrome.Hide();
            Tiles.Children.Clear();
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

    private void Close_Click(object sender, RoutedEventArgs e) => Dismiss();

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

    // A click in the margin around the card counts as outside.
    private void Root_Tapped(object sender, TappedRoutedEventArgs e)
    {
        for (var d = e.OriginalSource as DependencyObject; d is not null; d = VisualTreeHelper.GetParent(d))
            if (ReferenceEquals(d, Card)) return;
        Dismiss();
    }

    private void Root_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Escape) return;
        e.Handled = true;
        if (_renaming) EndRename(save: false);
        else Dismiss();
    }

    // Drag the window by its title bar (not by the name, which renames, or the buttons).
    private void Header_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_renaming || !e.GetCurrentPoint(Header).Properties.IsLeftButtonPressed) return;
        for (var d = e.OriginalSource as DependencyObject; d is not null && !ReferenceEquals(d, Header); d = VisualTreeHelper.GetParent(d))
            if (d is Button || ReferenceEquals(d, _title)) return;
        _chrome.BeginDrag();
    }

    // ---- rename ----

    private void Title_Tapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (!_rename || _renaming) return;
        _renaming = true;
        Problem.Visibility = Visibility.Collapsed;
        RenameBox.Text = _title.Text;
        TitleHost.Visibility = Visibility.Collapsed;
        RenameBox.Visibility = Visibility.Visible;
        RenameBox.Focus(FocusState.Programmatic);
        RenameBox.SelectAll();
    }

    private void RenameBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            EndRename(save: true);
        }
    }

    private void RenameBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_renaming) EndRename(save: false);
    }

    private void EndRename(bool save)
    {
        if (!_renaming) return;
        if (save)
        {
            var error = FolderRename.Rename(_path, RenameBox.Text, out var newPath);
            if (error is not null)
            {
                Problem.Text = error;
                Problem.Visibility = Visibility.Visible;
                RenameBox.Focus(FocusState.Programmatic);
                RenameBox.SelectAll();
                return;   // stay in rename mode
            }
            if (newPath is not null)
            {
                _path = newPath;
                _title.Text = FolderName(newPath);
            }
        }
        _renaming = false;
        RenameBox.Visibility = Visibility.Collapsed;
        TitleHost.Visibility = Visibility.Visible;
        if (!save) Problem.Visibility = Visibility.Collapsed;
    }

    private static string FolderName(string path) => Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } n ? n : path;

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

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT pt);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
    private struct POINT { public int X, Y; }
    private struct RECT { public int Left, Top, Right, Bottom; }
}

/// <summary>Renames a desktop folder from the folder window.</summary>
internal static class FolderRename
{
    private static readonly string[] Reserved =
        { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
          "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };

    /// <summary>Null when it worked (or nothing changed); otherwise a short reason to show.</summary>
    public static string? Rename(string path, string requested, out string? newPath)
    {
        newPath = null;
        var name = requested.Trim();
        var current = Path.GetFileName(path.TrimEnd('\\'));
        if (name.Length == 0 || name == current) return null;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return "A name can't contain \\ / : * ? \" < > |";
        if (name.EndsWith('.')) return "A name can't end with a dot";
        if (Reserved.Contains(name.Split('.')[0].ToUpperInvariant())) return "Windows reserves that name";
        if (name.Length > 200) return "That name is too long";

        var parent = Path.GetDirectoryName(path.TrimEnd('\\'))!;
        var target = Path.Combine(parent, name);
        bool caseOnly = string.Equals(name, current, StringComparison.OrdinalIgnoreCase);
        if (!caseOnly && (Directory.Exists(target) || File.Exists(target))) return $"There's already something called \"{name}\" here";
        try
        {
            if (caseOnly)
            {
                var temp = Path.Combine(parent, name + ".vanta-rename");
                Directory.Move(path, temp);
                Directory.Move(temp, target);
            }
            else Directory.Move(path, target);
        }
        catch (IOException) { return "It's in use. Close what's using it and try again"; }
        catch (UnauthorizedAccessException) { return "Windows didn't allow renaming it"; }
        catch (Exception ex) { return ex.Message; }
        newPath = target;
        PopupChrome.Log($"renamed {path} -> {target}");
        return null;
    }
}
