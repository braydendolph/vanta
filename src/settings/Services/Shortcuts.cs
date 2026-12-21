using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using static Vanta.Services.ShellInterop;

namespace Vanta.Services;

/// <summary>The "Vanta Apps" Start menu shortcut, which Brayden can pin to the taskbar.</summary>
public static class Shortcuts
{
    /// <summary>Its own taskbar identity, so it can be pinned next to Vanta itself.</summary>
    public const string LauncherAppId = "BraydenDolph.Vanta.Apps";

    public static string LauncherLink =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Vanta Apps.lnk");

    private static string Exe => Path.Combine(AppContext.BaseDirectory, "Vanta.exe");
    private static string IconFile => Path.Combine(AppContext.BaseDirectory, "Assets", "VantaApps.ico");

    /// <summary>Creates, repairs (Vanta moved) or removes the shortcut to match the setting.</summary>
    public static void SyncLauncher(bool wanted)
    {
        try
        {
            var link = LauncherLink;
            if (!wanted)
            {
                if (File.Exists(link)) File.Delete(link);
                return;
            }
            if (File.Exists(link) && PointsHere(link)) return;
            CreateLauncher(link);
        }
        catch { }
    }

    private static bool PointsHere(string link)
    {
        var sl = (IShellLinkW)new ShellLink();
        try
        {
            ((IPersistFile)sl).Load(link, 0);
            var path = new StringBuilder(1024);
            sl.GetPath(path, path.Capacity, IntPtr.Zero, 0);
            var icon = new StringBuilder(1024);
            sl.GetIconLocation(icon, icon.Capacity, out _);
            return string.Equals(path.ToString(), Exe, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(icon.ToString(), IconFile, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
        finally { Marshal.ReleaseComObject(sl); }
    }

    private static void CreateLauncher(string link)
    {
        var sl = (IShellLinkW)new ShellLink();
        try
        {
            sl.SetPath(Exe);
            sl.SetArguments("--launcher");
            sl.SetWorkingDirectory(AppContext.BaseDirectory);
            sl.SetDescription("All your apps in one grid");
            sl.SetIconLocation(IconFile, 0);

            var store = (IPropertyStore)sl;
            var key = new PROPERTYKEY { fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), pid = 5 }; // System.AppUserModel.ID
            var pv = new PROPVARIANT { vt = 31 /* VT_LPWSTR */, pointer = Marshal.StringToCoTaskMemUni(LauncherAppId) };
            try
            {
                store.SetValue(ref key, ref pv);
                store.Commit();
            }
            finally { Marshal.FreeCoTaskMem(pv.pointer); }

            Directory.CreateDirectory(Path.GetDirectoryName(link)!);
            ((IPersistFile)sl).Save(link, true);
        }
        finally { Marshal.ReleaseComObject(sl); }
    }
}
