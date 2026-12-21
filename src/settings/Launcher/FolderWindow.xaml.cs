using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Vanta.Services;

namespace Vanta.Launcher;

/// <summary>
/// The Apple-style folder popup: a desktop folder's shortcuts as an icon grid, shown next to
/// the folder icon. Started by the engine as Vanta.exe --folder "path" --at l,t,r,b.
/// After closing it stays hidden for 30 s; a new request in that time arrives as WM_COPYDATA
/// ("path|l,t,r,b") and shows almost at once instead of starting a new process.
/// </summary>
public sealed partial class FolderWindow : Window
{
    public const string WindowTitle = "Vanta folder";   // the engine finds us by this title
    private const nint CopyDataTag = 0x564E5446;         // 'VNTF', same as the engine
    private const double TitleRow = 44, ButtonRow = 40, Pad = 24;
    private static readonly TimeSpan IdleExit = TimeSpan.FromSeconds(30);

    private readonly PopupChrome _chrome;
    private readonly DispatcherQueueTimer _idle;
    private readonly SubclassProc _subclass;   // kept alive for as long as the window
    private string _path = "";
    private int[]? _anchor;
    private FolderLook _look = new();
    private double _scale = 1;
    private int _generation;
    private bool _exiting;

    public FolderWindow()
    {
        InitializeComponent();
        Title = WindowTitle;
        _chrome = new PopupChrome(this, rounded: true);
        _chrome.Deactivated += Dismiss;

        _idle = DispatcherQueue.CreateTimer();
        _idle.Interval = IdleExit;
        _idle.IsRepeating = false;
        _idle.Tick += (_, _) => Exit();

        _subclass = WndProc;
        SetWindowSubclass(_chrome.Hwnd, _subclass, 1, 0);
    }

    /// <summary>Shows a folder. Also used when the hidden popup is reused.</summary>
    public void Open(string path, int[]? anchor)
    {
        _idle.Stop();
        _path = path;
        _anchor = anchor;
        _look = VantaConfig.Load().Folders;
        TitleText.Text = Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } n ? n : path;

        var tint = _look.Tint;
        _chrome.SetAcrylic(Windows.UI.Color.FromArgb(255, (byte)(tint >> 16), (byte)(tint >> 8), (byte)tint),
                           ((tint >> 24) & 0xFF) / 255f,
                           _look.Blur == FolderBlur.Frosted ? 0.85f : 0.1f,
                           thin: _look.Blur != FolderBlur.Frosted);

        GetCursorPos(out var cur);
        int ax = anchor is null ? cur.X : (anchor[0] + anchor[2]) / 2, ay = anchor is null ? cur.Y : (anchor[1] + anchor[3]) / 2;
        _scale = PopupChrome.ScaleAt(ax, ay);

        Items.ItemsSource = null;
        EmptyText.Visibility = Visibility.Collapsed;
        Place(0);
        int gen = ++_generation;
        AppCatalog.LoadAsync(DispatcherQueue, () => AppCatalog.FolderItems(path),
                             items => { if (gen == _generation) OnItemsLoaded(items); },
                             (int)Math.Round(_look.IconSize * _scale));
        _chrome.BringToFront();
    }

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

    /// <summary>Hides the popup and keeps the process for <see cref="IdleExit"/> in case another folder is opened.</summary>
    private void Dismiss()
    {
        _chrome.Hide();
        Items.ItemsSource = null;   // let the icons go
        _idle.Start();
    }

    private void Exit()
    {
        _exiting = true;
        Title = "";                 // the engine must not pick us any more
        _chrome.Close();
        Application.Current.Exit();
    }

    private void Items_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is AppEntry a && AppCatalog.Launch(a)) Dismiss();
    }

    private void OpenInExplorer_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_path}\"") { UseShellExecute = true })?.Dispose(); }
        catch { }
        Dismiss();
    }

    private void Root_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape)
        {
            e.Handled = true;
            Dismiss();
        }
    }

    // ---- reuse: "path|l,t,r,b" over WM_COPYDATA ----

    private const uint WM_COPYDATA = 0x004A;

    [StructLayout(LayoutKind.Sequential)]
    private struct COPYDATASTRUCT { public nint dwData; public int cbData; public IntPtr lpData; }

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp, UIntPtr id, UIntPtr data)
    {
        if (msg == WM_COPYDATA && lp != IntPtr.Zero)
        {
            var cds = Marshal.PtrToStructure<COPYDATASTRUCT>(lp);
            if (cds.dwData != CopyDataTag || _exiting) return IntPtr.Zero;
            var text = Marshal.PtrToStringUni(cds.lpData, Math.Max(0, cds.cbData / 2 - 1)) ?? "";
            var (path, anchor) = ParseRequest(text);
            if (!Directory.Exists(path)) return IntPtr.Zero;
            DispatcherQueue.TryEnqueue(() => Open(path, anchor));
            return 1;
        }
        return DefSubclassProc(hwnd, msg, wp, lp);
    }

    private static (string Path, int[]? Anchor) ParseRequest(string text)
    {
        var bar = text.LastIndexOf('|');
        return bar < 0 ? (text, null) : (text[..bar], ParseRect(text[(bar + 1)..]));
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

    /// <summary>If a popup process is already waiting, hands it the request and returns true.</summary>
    public static bool TryHandOff(string path, string? at)
    {
        var hwnd = FindWindowW("WinUIDesktopWin32WindowClass", WindowTitle);
        if (hwnd == IntPtr.Zero) return false;
        GetWindowThreadProcessId(hwnd, out var pid);
        AllowSetForegroundWindow(pid);
        var payload = path + "|" + (at ?? "");
        var mem = Marshal.StringToHGlobalUni(payload);
        try
        {
            var cds = new COPYDATASTRUCT { dwData = CopyDataTag, cbData = (payload.Length + 1) * 2, lpData = mem };
            return SendMessageTimeoutW(hwnd, WM_COPYDATA, IntPtr.Zero, ref cds, 0x0002 /* SMTO_ABORTIFHUNG */, 1000, out var ok) != IntPtr.Zero && ok != IntPtr.Zero;
        }
        finally { Marshal.FreeHGlobal(mem); }
    }

    private delegate IntPtr SubclassProc(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp, UIntPtr id, UIntPtr data);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(IntPtr hwnd, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowW(string? cls, string title);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint pid);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint msg, IntPtr wp, ref COPYDATASTRUCT cds, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT pt);
    private struct POINT { public int X, Y; }
}
