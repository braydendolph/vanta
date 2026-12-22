using System;
using System.Globalization;
using System.IO;

namespace Vanta.Services;

public enum LookMode { Clear, Blur, Tint, Glass }
public enum IconMode { Show = 0, QuickHide = 1, Peek = 2 }
/// <summary>The desktop folder popup's glass: dark (default) or light, like macOS.</summary>
/// <summary>Desktop folder icon: B glass tile with app previews (default), A Mac folder, C Windows folder.</summary>
public enum FolderStyle { Glass, Mac, Windows }

/// <summary>How the folder window (and Vanta Apps) looks: Clear (default), Glass or Blur.</summary>
public enum WindowLook { Clear, Glass, Blur }

/// <summary>How the taskbar looks in one situation.</summary>
public sealed class Look
{
    public LookMode Mode { get; set; }
    /// <summary>0xAARRGGBB</summary>
    public uint Argb { get; set; }

    public Look(LookMode mode, uint argb) { Mode = mode; Argb = argb; }
}

/// <summary>
/// Typed view of %LOCALAPPDATA%\Vanta\config.ini, shared with VantaEngine.exe.
/// Every change is written straight away and the engine is told to reload.
/// </summary>
public sealed class VantaConfig
{
    public static string Folder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vanta");
    public static string FilePath { get; } = Path.Combine(Folder, "config.ini");

    // [General]
    public bool Paused { get; set; }
    public bool StartWithWindows { get; set; } = true;
    public bool TrayIcon { get; set; } = true;

    // [Taskbar]
    public bool TaskbarEnabled { get; set; } = true;
    public Look Desktop { get; set; } = new(LookMode.Clear, 0x00000000);
    // Fresh installs: Clear everywhere except behind maximized apps, where a soft blur keeps icons readable.
    // Keep in step with src/engine/Config.h.
    public Look Maximized { get; set; } = new(LookMode.Blur, 0x26101418);
    public bool StartState { get; set; } = true;
    public bool Border { get; set; }
    public Look Start { get; set; } = new(LookMode.Clear, 0x00000000);
    /// <summary>Dock-style hover: taskbar app icons grow under the pointer.</summary>
    public bool DockHover { get; set; }
    /// <summary>Size of the hovered icon in percent (110..140).</summary>
    public int DockScale { get; set; } = 125;

    // [Desktop]
    public IconMode Icons { get; set; } = IconMode.Show;
    public uint PeekModifiers { get; set; } = 0x0001 | 0x0002; // Alt + Ctrl
    public uint PeekKey { get; set; } = 'Z';
    public bool PeekDoubleClick { get; set; } = true;
    public int PeekSeconds { get; set; } = 10;
    public bool FolderGrids { get; set; } = true;      // "Vanta folders"
    public FolderStyle FolderStyle { get; set; } = FolderStyle.Glass;
    public WindowLook FolderLook { get; set; } = WindowLook.Clear;
    public bool FolderRename { get; set; } = true;

    // [Launcher]
    public bool LauncherShortcut { get; set; } = true;

    // [Effects] - each on by default; they play even when Windows' "Animation effects" is off unless FollowWindows is on. Keep in step with engine Config.h.
    public bool TaskbarSlide { get; set; } = true;
    /// <summary>Slide-up duration in ms (80..600).</summary>
    public int TaskbarSlideMs { get; set; } = 150;
    public bool PeekCascade { get; set; } = true;
    /// <summary>Skip the effects while Windows' "Animation effects" is off. Off by default: Vanta's effects always play.</summary>
    public bool EffectsFollowWindows { get; set; }

    // ---- writing off the UI thread ------------------------------------------------
    // Saves hand the finished file contents to a background writer, so clicking a switch never waits on
    // the disk or the engine. Until it's written, reads see that pending copy, so quick changes never undo each other.

    private static readonly object Gate = new();
    private static Ini? _pending;
    private static bool _pendingReload, _flushing;

    /// <summary>The settings as they stand: the not-yet-written copy if there is one, else the file.</summary>
    public static Ini ReadIni()
    {
        lock (Gate)
            if (_pending is not null) return _pending.Clone();
        return Ini.Load(FilePath);
    }

    /// <summary>Queues the file to be written (latest wins) and, if asked, the engine to reload after.</summary>
    public static void WriteIni(Ini ini, bool reloadEngine = true)
    {
        lock (Gate)
        {
            _pending = ini;
            _pendingReload |= reloadEngine;
            if (_flushing) return;
            _flushing = true;
        }
        System.Threading.Tasks.Task.Run(Flush);
    }

    private static void Flush()
    {
        while (true)
        {
            Ini snapshot;
            bool reload;
            lock (Gate)
            {
                if (_pending is null) { _flushing = false; return; }
                snapshot = _pending;
                reload = _pendingReload;
                _pendingReload = false;
            }
            try { snapshot.Save(FilePath); } catch { }
            lock (Gate)
                if (ReferenceEquals(_pending, snapshot)) _pending = null;
            if (reload) Engine.Reload();
        }
    }

    /// <summary>Waits (briefly) until queued writes are on disk; used before exit and reset.</summary>
    public static void WaitForWrites(int timeoutMs = 3000)
    {
        var until = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < until)
        {
            lock (Gate)
                if (!_flushing) return;
            System.Threading.Thread.Sleep(10);
        }
    }

    public static VantaConfig Load()
    {
        var ini = ReadIni();
        var c = new VantaConfig();
        c.Paused = Bool(ini, "General", "Paused", c.Paused);
        c.StartWithWindows = Bool(ini, "General", "StartWithWindows", c.StartWithWindows);
        c.TrayIcon = Bool(ini, "General", "TrayIcon", c.TrayIcon);

        c.TaskbarEnabled = Bool(ini, "Taskbar", "Enabled", c.TaskbarEnabled);
        c.Desktop = ReadLook(ini, "Desktop", c.Desktop);
        c.Maximized = ReadLook(ini, "Maximized", c.Maximized);
        c.StartState = Bool(ini, "Taskbar", "StartState", c.StartState);
        c.Border = Bool(ini, "Taskbar", "Border", c.Border);
        c.Start = ReadLook(ini, "Start", c.Start);
        c.DockHover = Bool(ini, "Taskbar", "DockHover", c.DockHover);
        c.DockScale = Math.Clamp(Int(ini, "Taskbar", "DockScale", c.DockScale), 110, 140);

        c.Icons = (IconMode)Math.Clamp(Int(ini, "Desktop", "Icons", (int)c.Icons), 0, 2);
        c.PeekModifiers = (uint)Int(ini, "Desktop", "PeekModifiers", (int)c.PeekModifiers);
        c.PeekKey = (uint)Int(ini, "Desktop", "PeekKey", (int)c.PeekKey);
        c.PeekDoubleClick = Bool(ini, "Desktop", "PeekDoubleClick", c.PeekDoubleClick);
        var ps = Int(ini, "Desktop", "PeekSeconds", c.PeekSeconds);
        c.PeekSeconds = ps <= 0 ? 0 : Math.Clamp(ps, 2, 600);
        c.FolderGrids = Bool(ini, "Desktop", "FolderGrids", c.FolderGrids);
        c.FolderStyle = ini.Get("Folders", "Style", "b").Trim().ToLowerInvariant() switch
        {
            "a" => FolderStyle.Mac,
            "c" => FolderStyle.Windows,
            _ => FolderStyle.Glass,
        };
        c.FolderLook = ini.Get("Folders", "Look", "").Trim().ToLowerInvariant() switch
        {
            "glass" => WindowLook.Glass,
            "blur" => WindowLook.Blur,
            "clear" => WindowLook.Clear,
            // From 0.4.x: Glass=light|dark (both were frosted).
            _ => ini.Get("Folders", "Glass", "").Length > 0 ? WindowLook.Glass : WindowLook.Clear,
        };
        c.FolderRename = Bool(ini, "Folders", "Rename", c.FolderRename);

        c.LauncherShortcut = Bool(ini, "Launcher", "StartMenuShortcut", c.LauncherShortcut);

        c.TaskbarSlide = Bool(ini, "Effects", "TaskbarSlide", c.TaskbarSlide);
        c.TaskbarSlideMs = Math.Clamp(Int(ini, "Effects", "TaskbarSlideMs", c.TaskbarSlideMs), 80, 600);
        c.PeekCascade = Bool(ini, "Effects", "PeekCascade", c.PeekCascade);
        c.EffectsFollowWindows = Bool(ini, "Effects", "FollowWindows", c.EffectsFollowWindows);
        return c;
    }

    /// <summary>Saves (keeping keys this app doesn't know about) and pokes the engine. Returns at once; the write happens in the background.</summary>
    public void Save()
    {
        var ini = ReadIni();
        ini.Set("General", "Paused", B(Paused));
        ini.Set("General", "StartWithWindows", B(StartWithWindows));
        ini.Set("General", "TrayIcon", B(TrayIcon));

        ini.Set("Taskbar", "Enabled", B(TaskbarEnabled));
        WriteLook(ini, "Desktop", Desktop);
        WriteLook(ini, "Maximized", Maximized);
        ini.Set("Taskbar", "StartState", B(StartState));
        ini.Set("Taskbar", "Border", B(Border));
        WriteLook(ini, "Start", Start);
        ini.Set("Taskbar", "DockHover", B(DockHover));
        ini.Set("Taskbar", "DockScale", Math.Clamp(DockScale, 110, 140).ToString(CultureInfo.InvariantCulture));

        ini.Set("Desktop", "Icons", ((int)Icons).ToString(CultureInfo.InvariantCulture));
        ini.Set("Desktop", "PeekModifiers", PeekModifiers.ToString(CultureInfo.InvariantCulture));
        ini.Set("Desktop", "PeekKey", PeekKey.ToString(CultureInfo.InvariantCulture));
        ini.Set("Desktop", "PeekDoubleClick", B(PeekDoubleClick));
        ini.Set("Desktop", "PeekSeconds", PeekSeconds.ToString(CultureInfo.InvariantCulture));
        ini.Set("Desktop", "FolderGrids", B(FolderGrids));

        ini.Set("Folders", "Style", FolderStyle switch { FolderStyle.Mac => "a", FolderStyle.Windows => "c", _ => "b" });
        ini.Set("Folders", "Look", FolderLook.ToString().ToLowerInvariant());
        ini.Set("Folders", "Rename", B(FolderRename));
        // Older keys (fixed sizes since 0.4, Glass replaced by Look in 0.5).
        foreach (var old in new[] { "Columns", "MaxRows", "IconSize", "Blur", "Tint", "Glass" }) ini.Remove("Folders", old);

        ini.Set("Launcher", "StartMenuShortcut", B(LauncherShortcut));

        ini.Set("Effects", "TaskbarSlide", B(TaskbarSlide));
        ini.Set("Effects", "TaskbarSlideMs", Math.Clamp(TaskbarSlideMs, 80, 600).ToString(CultureInfo.InvariantCulture));
        ini.Set("Effects", "PeekCascade", B(PeekCascade));
        ini.Set("Effects", "FollowWindows", B(EffectsFollowWindows));

        WriteIni(ini);
    }

    private static string B(bool v) => v ? "1" : "0";

    private static bool Bool(Ini ini, string s, string k, bool def)
    {
        var v = ini.Get(s, k, def ? "1" : "0");
        return !(v == "0" || v.Equals("false", StringComparison.OrdinalIgnoreCase) || v.Equals("off", StringComparison.OrdinalIgnoreCase));
    }

    private static int Int(Ini ini, string s, string k, int def) =>
        int.TryParse(ini.Get(s, k, ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : def;

    private static uint Color(Ini ini, string s, string k, uint def)
    {
        var t = ini.Get(s, k, "").TrimStart('#');
        if (t.Length is 6 or 8 && uint.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v))
            return t.Length == 6 ? v | 0xFF000000 : v;
        return def;
    }

    private static Look ReadLook(Ini ini, string prefix, Look def)
    {
        var modeText = ini.Get("Taskbar", prefix + "Mode", "");
        var mode = modeText.ToLowerInvariant() switch
        {
            "clear" => LookMode.Clear,
            "blur" => LookMode.Blur,
            "tint" => LookMode.Tint,
            "glass" => LookMode.Glass,
            _ => def.Mode,
        };
        var colorText = ini.Get("Taskbar", prefix + "Color", "").TrimStart('#');
        uint argb = def.Argb;
        if (colorText.Length is 6 or 8 && uint.TryParse(colorText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed))
            argb = colorText.Length == 6 ? parsed | 0xFF000000 : parsed;
        return new Look(mode, argb);
    }

    private static void WriteLook(Ini ini, string prefix, Look look)
    {
        ini.Set("Taskbar", prefix + "Mode", look.Mode.ToString().ToLowerInvariant());
        ini.Set("Taskbar", prefix + "Color", "#" + look.Argb.ToString("X8", CultureInfo.InvariantCulture));
    }

    public static void ResetToDefaults()
    {
        WaitForWrites();
        var keepHidden = Ini.Load(FilePath).Get("State", "VantaHidIcons", "0");
        if (File.Exists(FilePath)) File.Delete(FilePath);
        new VantaConfig().Save();
        var ini = ReadIni();
        ini.Set("State", "VantaHidIcons", keepHidden);
        WriteIni(ini);
    }
}
