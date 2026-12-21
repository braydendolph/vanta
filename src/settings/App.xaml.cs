using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.UI.Xaml;
using Vanta.Services;

namespace Vanta;

public partial class App : Application
{
    private static Mutex? _single;

    public static MainWindow? Window { get; private set; }

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Only one settings window: if Vanta is already open, bring it forward instead.
        _single = new Mutex(true, @"Local\Vanta.Settings", out bool first);
        if (!first)
        {
            FocusExisting();
            Exit();
            return;
        }

        Engine.EnsureRunning();
        Installer.EnsureStartMenuShortcut();

        AppTheme.Load();
        Window = new MainWindow();
        AppTheme.Apply();
        Window.Activate();
    }

    private static void FocusExisting()
    {
        var me = Environment.ProcessId;
        var other = Process.GetProcessesByName("Vanta").FirstOrDefault(p => p.Id != me && p.MainWindowHandle != IntPtr.Zero);
        if (other is null) return;
        ShowWindow(other.MainWindowHandle, 9 /* SW_RESTORE */);
        SetForegroundWindow(other.MainWindowHandle);
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int cmd);
}
