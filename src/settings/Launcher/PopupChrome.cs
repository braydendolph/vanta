using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using WinRT;

namespace Vanta.Launcher;

/// <summary>
/// Shared plumbing for the launcher and the folder popup: borderless, per-pixel transparent
/// (the glass shape is drawn by the window itself), always on top, out of Alt+Tab, reports
/// when it loses focus, and takes requests from other Vanta.exe launches over WM_COPYDATA.
/// </summary>
internal sealed class PopupChrome
{
    private readonly Window _window;
    private readonly SubclassProc _subclass;   // kept alive as long as the window
    private bool _closing;
    private bool _hidden;
    private bool _wasActive;
    private long _shownAt = Environment.TickCount64;

    public IntPtr Hwnd { get; }

    /// <summary>Raised when the popup loses focus (a click elsewhere). The owner closes or hides it.</summary>
    public event Action? Deactivated;

    /// <summary>The window moved (dragged by its title bar), and the drag starting / ending.</summary>
    public event Action? Moved, MoveStarted, MoveEnded;

    /// <summary>A request from another launch (tag, text). Return true to accept it.</summary>
    public Func<uint, string, bool>? Request { get; set; }

    public bool IsHidden => _hidden;

    /// <param name="nativeFrame">
    /// True: a real Windows 11 window frame (DWM's rounded corners, thin border and shadow, like
    /// any app window), with the content filling it. False: borderless and per-pixel transparent,
    /// the content draws its own shape (the full-screen launcher).
    /// </param>
    public PopupChrome(Window window, bool nativeFrame = false)
    {
        _window = window;
        Hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);

        var aw = window.AppWindow;
        if (aw.Presenter is OverlappedPresenter p)
        {
            p.IsResizable = false;
            p.IsMaximizable = false;
            p.IsMinimizable = false;
            p.IsAlwaysOnTop = true;
            p.SetBorderAndTitleBar(nativeFrame, false);
        }
        aw.IsShownInSwitchers = false;

        if (nativeFrame)
        {
            int round = 2; // DWMWCP_ROUND: the same corners as every Windows 11 app window
            DwmSetWindowAttribute(Hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref round, sizeof(int));
            int dark = 1;  // dark border, matching the frosted content
            DwmSetWindowAttribute(Hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref dark, sizeof(int));
        }
        else
        {
            // No DWM corners, border or backdrop: the content draws its own shape.
            int noRound = 1; // DWMWCP_DONOTROUND
            DwmSetWindowAttribute(Hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref noRound, sizeof(int));
            int noBorder = unchecked((int)0xFFFFFFFE); // DWMWA_COLOR_NONE
            DwmSetWindowAttribute(Hwnd, 34 /* DWMWA_BORDER_COLOR */, ref noBorder, sizeof(int));
            window.SystemBackdrop = new TransparentBackdrop();
        }

        _subclass = WndProc;
        SetWindowSubclass(Hwnd, _subclass, 1, 0);

        window.Activated += (_, e) =>
        {
            if (e.WindowActivationState != WindowActivationState.Deactivated)
            {
                _wasActive = true;
                return;
            }
            // Only a real loss of focus counts, not the shuffle while the popup first appears.
            if (_wasActive && !_closing && !_hidden && Environment.TickCount64 - _shownAt > 250)
                Deactivated?.Invoke();
        };
        window.Closed += (_, _) => _closing = true;
    }

    public void Close()
    {
        if (_closing) return;
        _closing = true;
        _window.Close();
    }

    /// <summary>Hides without closing, so the process can be reused for the next popup.</summary>
    public void Hide()
    {
        if (_hidden || _closing) return;
        _hidden = true;
        _window.AppWindow.Hide();
    }

    /// <summary>Makes sure the popup really is in front and focused, even when started by the engine.</summary>
    public void BringToFront()
    {
        _hidden = false;
        _wasActive = false;
        _shownAt = Environment.TickCount64;
        _window.AppWindow.Show(true);
        _window.Activate();
        // The engine hands us foreground rights (AllowSetForegroundWindow) when it starts or
        // wakes us, so this normally succeeds.
        if (GetForegroundWindow() == Hwnd || (SetForegroundWindow(Hwnd) && GetForegroundWindow() == Hwnd)) return;
        // Last resort: a tap of Alt lets this process take the foreground.
        keybd_event(0x12, 0, 0, UIntPtr.Zero);
        keybd_event(0x12, 0, 2 /* KEYEVENTF_KEYUP */, UIntPtr.Zero);
        SetForegroundWindow(Hwnd);
        Log($"shown with the Alt fallback; in front: {GetForegroundWindow() == Hwnd}");
    }

    public static double ScaleAt(int x, int y)
    {
        var mon = MonitorFromPoint(new POINT { X = x, Y = y }, 2 /* MONITOR_DEFAULTTONEAREST */);
        return GetDpiForMonitor(mon, 0, out var dx, out _) == 0 && dx > 0 ? dx / 96.0 : 1.0;
    }

    // ---- Windows.System.DispatcherQueue, which the backdrop controllers need ----

    private static object? _dqController;

    /// <summary>
    /// Shapes the window itself to a rounded rectangle. Whatever happens with transparency on a
    /// given Windows build, nothing outside the card can show (no black corners or edges).
    /// </summary>
    public void SetRoundRegion(int width, int height, int radius)
    {
        var rgn = CreateRoundRectRgn(0, 0, width + 1, height + 1, radius * 2, radius * 2);
        if (rgn != IntPtr.Zero && SetWindowRgn(Hwnd, rgn, true) == 0) DeleteObject(rgn);   // on success Windows owns it
    }

    /// <summary>Tells the engine the folder popup is on screen (it opens File Explorer if this never comes).</summary>
    public static void SignalFolderShown()
    {
        try
        {
            using var ev = System.Threading.EventWaitHandle.OpenExisting(@"Local\Vanta.Folder.Shown");
            Log(ev.Set() ? "on screen; told the engine" : "on screen; couldn't signal the engine");
        }
        catch (System.Threading.WaitHandleCannotBeOpenedException)
        {
            Log("on screen (nobody waiting: opened from settings or the engine isn't running)");
        }
        catch (Exception ex)
        {
            Log("on screen; signalling the engine failed: " + ex.Message);
        }
    }

    /// <summary>A few lines in %LOCALAPPDATA%\Vanta\popup.log, kept small.</summary>
    public static void Log(string text)
    {
        try
        {
            var path = System.IO.Path.Combine(Vanta.Services.VantaConfig.Folder, "popup.log");
            var info = new System.IO.FileInfo(path);
            if (info.Exists && info.Length > 64 * 1024) info.Delete();
            System.IO.File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{Environment.ProcessId}] {text}\r\n");
        }
        catch { }
    }

    /// <summary>Gives the idle, hidden process's memory back to Windows (it pages back in on use).</summary>
    public static void TrimMemory()
    {
        try
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            SetProcessWorkingSetSize(System.Diagnostics.Process.GetCurrentProcess().Handle, -1, -1);
        }
        catch { }
    }

    // ---- requests from other launches ----

    private const uint WM_COPYDATA = 0x004A;

    [StructLayout(LayoutKind.Sequential)]
    internal struct COPYDATASTRUCT { public nint dwData; public int cbData; public IntPtr lpData; }

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp, UIntPtr id, UIntPtr data)
    {
        if (msg == WM_COPYDATA && lp != IntPtr.Zero && !_closing && Request is { } handler)
        {
            var cds = Marshal.PtrToStructure<COPYDATASTRUCT>(lp);
            var text = cds.lpData == IntPtr.Zero ? "" : Marshal.PtrToStringUni(cds.lpData, Math.Max(0, cds.cbData / 2 - 1)) ?? "";
            return handler((uint)cds.dwData, text) ? 1 : IntPtr.Zero;
        }
        if (msg == 0x0231 /* WM_ENTERSIZEMOVE */) MoveStarted?.Invoke();
        else if (msg == 0x0232 /* WM_EXITSIZEMOVE */) MoveEnded?.Invoke();
        else if (msg == 0x0003 /* WM_MOVE */ && !_hidden) Moved?.Invoke();
        return DefSubclassProc(hwnd, msg, wp, lp);
    }

    /// <summary>Starts dragging the window, as if its (custom) title bar were a real one.</summary>
    public void BeginDrag()
    {
        ReleaseCapture();
        SendMessageW(Hwnd, 0x00A1 /* WM_NCLBUTTONDOWN */, (IntPtr)2 /* HTCAPTION */, IntPtr.Zero);
    }

    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessageW(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp);

    /// <summary>Sends a request to a running popup window. Used before the UI framework even starts.</summary>
    public static bool Send(IntPtr hwnd, uint tag, string text)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        AllowSetForegroundWindow(pid);
        var mem = Marshal.StringToHGlobalUni(text);
        try
        {
            var cds = new COPYDATASTRUCT { dwData = (nint)tag, cbData = (text.Length + 1) * 2, lpData = mem };
            return SendMessageTimeoutW(hwnd, WM_COPYDATA, IntPtr.Zero, ref cds, 0x0002 /* SMTO_ABORTIFHUNG */, 1500, out var ok) != IntPtr.Zero && ok != IntPtr.Zero;
        }
        finally { Marshal.FreeHGlobal(mem); }
    }

    public static IntPtr Find(string title) => FindWindowW("WinUIDesktopWin32WindowClass", title);

    private delegate IntPtr SubclassProc(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp, UIntPtr id, UIntPtr data);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(IntPtr hwnd, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowW(string? cls, string title);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint pid);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint msg, IntPtr wp, ref COPYDATASTRUCT cds, uint flags, uint timeout, out IntPtr result);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRoundRectRgn(int l, int t, int r, int b, int w, int h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr hwnd, IntPtr rgn, bool redraw);
    [DllImport("kernel32.dll")] private static extern bool SetProcessWorkingSetSize(IntPtr process, nint min, nint max);

    internal static void EnsureDispatcherQueue()
    {
        if (Windows.System.DispatcherQueue.GetForCurrentThread() != null || _dqController != null) return;
        var options = new DispatcherQueueOptions { dwSize = Marshal.SizeOf<DispatcherQueueOptions>(), threadType = 2, apartmentType = 2 };
        object? controller = null;
        CreateDispatcherQueueController(options, ref controller);
        _dqController = controller;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DispatcherQueueOptions { public int dwSize, threadType, apartmentType; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController([In] DispatcherQueueOptions options,
        [In, Out, MarshalAs(UnmanagedType.IUnknown)] ref object? dispatcherQueueController);

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr mon, int type, out uint dpiX, out uint dpiY);
}
