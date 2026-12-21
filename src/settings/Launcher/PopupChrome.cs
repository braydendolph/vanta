using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using WinRT;

namespace Vanta.Launcher;

/// <summary>
/// Shared plumbing for the launcher and the folder popup: borderless, always on top, out of
/// Alt+Tab, rounded, acrylic with a chosen tint, and closes itself when it loses focus.
/// </summary>
internal sealed class PopupChrome
{
    private readonly Window _window;
    private DesktopAcrylicController? _acrylic;
    private SystemBackdropConfiguration? _config;
    private bool _closing;
    private bool _wasActive;
    private readonly long _shownAt = Environment.TickCount64;

    public IntPtr Hwnd { get; }

    /// <summary>Raised once, just before the window closes because it lost focus.</summary>
    public event Action? ClosingFromDeactivate;

    public PopupChrome(Window window, bool rounded)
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
            p.SetBorderAndTitleBar(false, false);
        }
        aw.IsShownInSwitchers = false;

        int round = rounded ? 2 : 1; // DWMWCP_ROUND : DWMWCP_DONOTROUND
        DwmSetWindowAttribute(Hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref round, sizeof(int));

        window.Activated += (_, e) =>
        {
            if (e.WindowActivationState != WindowActivationState.Deactivated)
            {
                _wasActive = true;
                return;
            }
            // Only a real loss of focus counts, not the shuffle while the popup first appears.
            if (_wasActive && !_closing && Environment.TickCount64 - _shownAt > 250)
            {
                ClosingFromDeactivate?.Invoke();
                Close();
            }
        };
        window.Closed += (_, _) =>
        {
            _closing = true;
            _acrylic?.Dispose();
            _acrylic = null;
        };
    }

    public void Close()
    {
        if (_closing) return;
        _closing = true;
        _window.Close();
    }

    /// <summary>
    /// Acrylic behind the whole window. Thin is the lighter, see-through variant Windows offers;
    /// the blur radius itself is fixed by Windows.
    /// </summary>
    public void SetAcrylic(Windows.UI.Color tint, float tintOpacity, float luminosity, bool thin)
    {
        if (!DesktopAcrylicController.IsSupported()) return;
        EnsureDispatcherQueue();
        _config = new SystemBackdropConfiguration { IsInputActive = true, Theme = SystemBackdropTheme.Dark };
        _acrylic = new DesktopAcrylicController
        {
            Kind = thin ? DesktopAcrylicKind.Thin : DesktopAcrylicKind.Base,
            TintColor = tint,
            TintOpacity = tintOpacity,
            LuminosityOpacity = luminosity,
            FallbackColor = Windows.UI.Color.FromArgb(0xF0, tint.R, tint.G, tint.B),
        };
        _acrylic.AddSystemBackdropTarget(_window.As<Microsoft.UI.Composition.ICompositionSupportsSystemBackdrop>());
        _acrylic.SetSystemBackdropConfiguration(_config);
    }

    /// <summary>Makes sure the popup really is in front and focused, even when started by the engine.</summary>
    public void BringToFront()
    {
        _window.Activate();
        if (GetForegroundWindow() == Hwnd) return;
        // A tap of Alt lets this process take the foreground (the standard workaround).
        keybd_event(0x12, 0, 0, UIntPtr.Zero);
        keybd_event(0x12, 0, 2 /* KEYEVENTF_KEYUP */, UIntPtr.Zero);
        SetForegroundWindow(Hwnd);
    }

    public static double ScaleAt(int x, int y)
    {
        var mon = MonitorFromPoint(new POINT { X = x, Y = y }, 2 /* MONITOR_DEFAULTTONEAREST */);
        return GetDpiForMonitor(mon, 0, out var dx, out _) == 0 && dx > 0 ? dx / 96.0 : 1.0;
    }

    // ---- Windows.System.DispatcherQueue, which the backdrop controllers need ----

    private static object? _dqController;

    private static void EnsureDispatcherQueue()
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
