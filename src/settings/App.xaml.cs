using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Vanta.Launcher;
using Vanta.Services;

namespace Vanta;

public partial class App : Application
{
    private static Mutex? _single;

    public static MainWindow? Window { get; private set; }
    private Microsoft.UI.Xaml.Window? _popup;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var cmd = Environment.GetCommandLineArgs();

        // Vanta.exe --launcher: the Apps overlay. Its own short-lived process.
        if (Has(cmd, "--launcher"))
        {
            OpenLauncher();
            return;
        }

        // Vanta.exe --folder "<path>" [--at l,t,r,b]: a desktop folder as an icon grid (started by the engine).
        // (Program.Main already handed it to a waiting popup if there was one.)
        if (Value(cmd, "--folder") is { } folder && System.IO.Directory.Exists(folder))
        {
            var win = new FolderWindow();
            _popup = win;
            win.Open(folder, FolderWindow.ParseRect(Value(cmd, "--at")));
            return;
        }

        // Vanta.exe --folder-warm: start the popup process hidden, ready for the next folder.
        if (Has(cmd, "--folder-warm"))
        {
            var win = new FolderWindow();
            _popup = win;
            win.Warm();
            return;
        }

        // Only one settings window: if Vanta is already open, bring it forward instead.
        _single = new Mutex(true, @"Local\Vanta.Settings", out bool first);
        if (!first)
        {
            FocusExisting();
            Exit();
            return;
        }

        Task.Run(Engine.EnsureRunning); // process lookup + start: keep it off the window's start-up path
        Installer.EnsureStartMenuShortcut();

        var cfg = VantaConfig.Load();
        Task.Run(() => Shortcuts.SyncLauncher(cfg.LauncherShortcut));
        AppTheme.Load();
        Updater.StartBackgroundCheck();
        Window = new MainWindow();
        AppTheme.Apply();
        Window.Activate();
        // Vanta.exe --page folders: open on a given page (used by the tray menu and tests).
        if (Value(cmd, "--page") is { } page) Window.NavigateTo(page.ToLowerInvariant());
    }

    private void OpenLauncher()
    {
        SetCurrentProcessExplicitAppUserModelIDSafe(Shortcuts.LauncherAppId);

        // Program.Main hands a second launch to the running launcher; this guards the start-up race.
        _single = new Mutex(true, @"Local\Vanta.Launcher", out bool first);
        if (!first)
        {
            Exit();
            return;
        }
        var win = new LauncherWindow();
        _popup = win;
        win.Show();
    }

    private static bool Has(string[] args, string flag) =>
        args.Skip(1).Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));

    private static string? Value(string[] args, string flag)
    {
        for (int i = 1; i < args.Length - 1; i++)
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        return null;
    }

    private static void SetCurrentProcessExplicitAppUserModelIDSafe(string id)
    {
        try { ShellInterop.SetCurrentProcessExplicitAppUserModelID(id); } catch { }
    }

    private static void FocusExisting()
    {
        // The settings window is the one titled exactly "Vanta" (popups are other Vanta.exe processes).
        var hwnd = FindWindowW("WinUIDesktopWin32WindowClass", "Vanta");
        if (hwnd == IntPtr.Zero)
        {
            var me = Environment.ProcessId;
            hwnd = Process.GetProcessesByName("Vanta")
                          .Where(p => p.Id != me && p.MainWindowHandle != IntPtr.Zero && p.MainWindowTitle == "Vanta")
                          .Select(p => p.MainWindowHandle).FirstOrDefault();
        }
        if (hwnd == IntPtr.Zero) return;
        ShowWindow(hwnd, 9 /* SW_RESTORE */);
        SetForegroundWindow(hwnd);
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowW(string? cls, string title);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp);
}
