using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Vanta.Services;

/// <summary>
/// Windows' own taskbar and Start settings (the same ones in Settings > Personalization),
/// so they can be changed from one place.
/// </summary>
public static class WindowsTweaks
{
    private const string Advanced = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    private const string Search = @"Software\Microsoft\Windows\CurrentVersion\Search";
    private const string Personalize = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    // ---- Taskbar ----

    public static bool AutoHide
    {
        get
        {
            var data = AppBarData();
            return ((int)SHAppBarMessage(ABM_GETSTATE, ref data) & ABS_AUTOHIDE) != 0;
        }
        set
        {
            var data = AppBarData();
            data.lParam = value ? ABS_AUTOHIDE : ABS_ALWAYSONTOP;
            SHAppBarMessage(ABM_SETSTATE, ref data);
        }
    }

    /// <summary>0 = left, 1 = center</summary>
    public static int Alignment { get => Get(Advanced, "TaskbarAl", 1); set => Set(Advanced, "TaskbarAl", value); }

    /// <summary>0 = hidden, 1 = icon, 2 = box, 3 = icon and label</summary>
    public static int SearchMode { get => Get(Search, "SearchboxTaskbarMode", 2); set => Set(Search, "SearchboxTaskbarMode", value); }

    public static bool TaskView { get => Get(Advanced, "ShowTaskViewButton", 1) != 0; set => Set(Advanced, "ShowTaskViewButton", value ? 1 : 0); }

    public static bool Widgets { get => Get(Advanced, "TaskbarDa", 1) != 0; set => Set(Advanced, "TaskbarDa", value ? 1 : 0); }

    /// <summary>0 = always combine, 1 = when full, 2 = never</summary>
    public static int Combine { get => Get(Advanced, "TaskbarGlomLevel", 0); set => Set(Advanced, "TaskbarGlomLevel", value); }

    public static bool AllDisplays { get => Get(Advanced, "MMTaskbarEnabled", 0) != 0; set => Set(Advanced, "MMTaskbarEnabled", value ? 1 : 0); }

    // ---- Start ----

    /// <summary>0 = default, 1 = more pins, 2 = more recommendations</summary>
    public static int StartLayout { get => Get(Advanced, "Start_Layout", 0); set => Set(Advanced, "Start_Layout", value); }
    public static bool StartMostUsed { get => Get(Advanced, "Start_TrackProgs", 1) != 0; set => Set(Advanced, "Start_TrackProgs", value ? 1 : 0); }
    public static bool StartRecentFiles { get => Get(Advanced, "Start_TrackDocs", 1) != 0; set => Set(Advanced, "Start_TrackDocs", value ? 1 : 0); }
    public static bool StartTips { get => Get(Advanced, "Start_IrisRecommendations", 1) != 0; set => Set(Advanced, "Start_IrisRecommendations", value ? 1 : 0); }
    public static bool StartAccountNotices { get => Get(Advanced, "Start_AccountNotifications", 1) != 0; set => Set(Advanced, "Start_AccountNotifications", value ? 1 : 0); }

    public static bool TransparencyEffects { get => Get(Personalize, "EnableTransparency", 1) != 0; set => Set(Personalize, "EnableTransparency", value ? 1 : 0); }
    public static bool AccentOnStartAndTaskbar { get => Get(Personalize, "ColorPrevalence", 0) != 0; set => Set(Personalize, "ColorPrevalence", value ? 1 : 0); }

    /// <summary>Start runs in its own process; closing it makes Windows relaunch it with new settings.</summary>
    public static void RestartStart()
    {
        foreach (var p in Process.GetProcessesByName("StartMenuExperienceHost"))
        {
            try { p.Kill(); } catch { }
            p.Dispose();
        }
    }

    public static void OpenSettingsPage(string uri)
    {
        try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); } catch { }
    }

    // ---- helpers ----

    private static int Get(string path, string name, int fallback)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(path);
            return key?.GetValue(name) is int v ? v : fallback;
        }
        catch { return fallback; }
    }

    /// <summary>Throws UnauthorizedAccessException when Windows protects a value (e.g. Widgets on 24H2).</summary>
    private static void Set(string path, string name, int value)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(path, writable: true))
            key.SetValue(name, value, RegistryValueKind.DWord);
        Broadcast();
    }

    private static void Broadcast()
    {
        SendMessageTimeout((IntPtr)0xFFFF, 0x001A /* WM_SETTINGCHANGE */, IntPtr.Zero, "TraySettings", 0x0002, 300, out _);
        SendMessageTimeout((IntPtr)0xFFFF, 0x001A, IntPtr.Zero, "ImmersiveColorSet", 0x0002, 300, out _);
    }

    private const uint ABM_GETSTATE = 0x4, ABM_SETSTATE = 0xA;
    private const int ABS_AUTOHIDE = 0x1, ABS_ALWAYSONTOP = 0x2;

    [StructLayout(LayoutKind.Sequential)]
    private struct APPBARDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public RECT rc;
        public IntPtr lParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private static APPBARDATA AppBarData() => new()
    {
        cbSize = Marshal.SizeOf<APPBARDATA>(),
        hWnd = FindWindow("Shell_TrayWnd", null),
    };

    [DllImport("shell32.dll")]
    private static extern IntPtr SHAppBarMessage(uint msg, ref APPBARDATA data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string cls, string? title);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);
}
