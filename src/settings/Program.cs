using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Vanta.Launcher;

namespace Vanta;

/// <summary>
/// Our own entry point (instead of the generated one) so a launch that only has to wake a
/// waiting popup does it before the UI framework starts: the folder popup and Vanta Apps then
/// show in a blink instead of after a cold start.
/// </summary>
public static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        // Vanta.exe --folder-icons [--restore]: re-style the desktop folders and exit (no window).
        if (args.Any(a => a.Equals("--folder-icons", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                var cfg = Vanta.Services.VantaConfig.Load();
                bool restore = args.Any(a => a.Equals("--restore", StringComparison.OrdinalIgnoreCase));
                Vanta.Services.FolderIcons.ApplyAll(!restore && cfg.FolderGrids, cfg.FolderStyle);
            }
            catch (Exception ex) { PopupChrome.Log("folder icons failed: " + ex.Message); }
            return 0;
        }

        try
        {
            if (HandOff(args)) return 0;
        }
        catch { }

        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App();
        });
        return 0;
    }

    private static bool HandOff(string[] args)
    {
        string? Value(string flag)
        {
            for (int i = 0; i < args.Length - 1; i++)
                if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            return null;
        }
        bool Has(string flag) => args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));

        if (Value("--folder") is { } folder)
        {
            var hwnd = PopupChrome.Find(FolderWindow.WindowTitle);
            return hwnd != IntPtr.Zero && PopupChrome.Send(hwnd, FolderWindow.RequestTag, folder + "|" + (Value("--at") ?? ""));
        }
        if (Has("--folder-warm"))
            return PopupChrome.Find(FolderWindow.WindowTitle) != IntPtr.Zero;

        if (Has("--launcher"))
        {
            var hwnd = PopupChrome.Find(LauncherWindow.WindowTitle);
            if (hwnd == IntPtr.Zero) return false;
            // A taskbar click first takes focus from the open launcher (which hides), then launches
            // us: that click meant "close", so do nothing.
            if (!IsWindowVisible(hwnd) && Toggle.JustClosedByTaskbarClick()) return true;
            return PopupChrome.Send(hwnd, LauncherWindow.RequestTag, "toggle");
        }
        return false;
    }

    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
}
