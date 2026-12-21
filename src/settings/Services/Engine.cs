using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace Vanta.Services;

/// <summary>Starts, signals and checks on VantaEngine.exe, the tiny background process.</summary>
public static class Engine
{
    private const string ReloadEvent = @"Local\Vanta.Engine.Reload";
    private const string QuitEvent = @"Local\Vanta.Engine.Quit";

    public static string ExePath { get; } = Path.Combine(AppContext.BaseDirectory, "VantaEngine.exe");

    public static bool IsRunning => Process.GetProcessesByName("VantaEngine").Length > 0;

    public static void EnsureRunning()
    {
        if (IsRunning || !File.Exists(ExePath)) return;
        try
        {
            Process.Start(new ProcessStartInfo(ExePath) { UseShellExecute = true, WorkingDirectory = AppContext.BaseDirectory });
        }
        catch { }
    }

    public static void Reload()
    {
        if (!Signal(ReloadEvent)) EnsureRunning();
    }

    /// <summary>Asks the engine to stop, and ends it if it hasn't stopped within a few seconds.</summary>
    public static void Quit()
    {
        Signal(QuitEvent);
        for (int i = 0; i < 30 && IsRunning; i++) Thread.Sleep(100);
        foreach (var p in Process.GetProcessesByName("VantaEngine"))
        {
            try { p.Kill(); p.WaitForExit(2000); } catch { }
            p.Dispose();
        }
    }

    public static void Restart()
    {
        Quit();
        EnsureRunning();
    }

    /// <summary>Private memory of the engine in MB, or null if it isn't running.</summary>
    public static double? MemoryMB()
    {
        var p = Process.GetProcessesByName("VantaEngine").FirstOrDefault();
        if (p is null) return null;
        try
        {
            p.Refresh();
            return p.PrivateMemorySize64 / 1024.0 / 1024.0;
        }
        catch { return null; }
        finally { p.Dispose(); }
    }

    private static bool Signal(string name)
    {
        try
        {
            using var ev = EventWaitHandle.OpenExisting(name);
            ev.Set();
            return true;
        }
        catch { return false; }
    }
}
