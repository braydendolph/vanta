using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Vanta.Services;

public sealed record DesktopItem(string Name, string FullPath, bool IsFolder, bool Hidden);

/// <summary>
/// The two desktop methods that work on files: Stash (move everything into a folder) and
/// Pick and hide (mark chosen items hidden). Uses the real Desktop location, so a Desktop
/// moved into OneDrive keeps syncing: the stash sits right next to it.
/// </summary>
public static class DesktopItems
{
    public static string DesktopDir => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    public static string PublicDesktopDir => Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);

    public static string StashDir
    {
        get
        {
            var parent = Path.GetDirectoryName(DesktopDir.TrimEnd(Path.DirectorySeparatorChar));
            return Path.Combine(parent ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop Stash");
        }
    }

    private static string ManifestPath => Path.Combine(StashDir, ".vanta-stash.json");

    public static bool IsInOneDrive => DesktopDir.Contains("OneDrive", StringComparison.OrdinalIgnoreCase);

    public static List<DesktopItem> List()
    {
        var items = new List<DesktopItem>();
        try
        {
            var dir = new DirectoryInfo(DesktopDir);
            foreach (var e in dir.EnumerateFileSystemInfos())
            {
                if (e.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                if ((e.Attributes & FileAttributes.System) != 0) continue;
                items.Add(new DesktopItem(
                    e is FileInfo f && f.Extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(e.Name) : e.Name,
                    e.FullName,
                    e is DirectoryInfo,
                    (e.Attributes & FileAttributes.Hidden) != 0));
            }
        }
        catch { }
        return items.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public static int PublicCount()
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(PublicDesktopDir)
                .Count(p => !Path.GetFileName(p).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase));
        }
        catch { return 0; }
    }

    public static int StashCount()
    {
        try
        {
            return Directory.Exists(StashDir)
                ? Directory.EnumerateFileSystemEntries(StashDir).Count(p => !Path.GetFileName(p).StartsWith(".vanta", StringComparison.Ordinal))
                : 0;
        }
        catch { return 0; }
    }

    // ---- Pick and hide ----

    public static void SetHidden(string path, bool hidden)
    {
        var attrs = File.GetAttributes(path);
        attrs = hidden ? attrs | FileAttributes.Hidden : attrs & ~FileAttributes.Hidden;
        File.SetAttributes(path, attrs);
        RefreshDesktop();
    }

    // ---- Stash ----

    /// <summary>Moves every desktop item into the stash. Returns how many moved and any it couldn't.</summary>
    public static (int moved, List<string> failed) Stash()
    {
        Directory.CreateDirectory(StashDir);
        var manifest = LoadManifest();
        int moved = 0;
        var failed = new List<string>();

        foreach (var item in List())
        {
            try
            {
                var target = UniquePath(StashDir, Path.GetFileName(item.FullPath));
                if (item.IsFolder) Directory.Move(item.FullPath, target);
                else File.Move(item.FullPath, target);
                manifest[Path.GetFileName(target)] = Path.GetFileName(item.FullPath);
                moved++;
            }
            catch { failed.Add(item.Name); }
        }

        SaveManifest(manifest);
        RefreshDesktop();
        return (moved, failed);
    }

    /// <summary>Puts everything from the stash back on the desktop.</summary>
    public static (int restored, List<string> failed) Restore()
    {
        int restored = 0;
        var failed = new List<string>();
        if (!Directory.Exists(StashDir)) return (0, failed);
        var manifest = LoadManifest();

        foreach (var path in Directory.EnumerateFileSystemEntries(StashDir).ToList())
        {
            var name = Path.GetFileName(path);
            if (name.StartsWith(".vanta", StringComparison.Ordinal)) continue;
            var original = manifest.TryGetValue(name, out var o) ? o : name;
            try
            {
                var target = UniquePath(DesktopDir, original);
                if (Directory.Exists(path)) Directory.Move(path, target);
                else File.Move(path, target);
                manifest.Remove(name);
                restored++;
            }
            catch { failed.Add(name); }
        }

        SaveManifest(manifest);
        RefreshDesktop();
        return (restored, failed);
    }

    private static Dictionary<string, string> LoadManifest()
    {
        try
        {
            if (File.Exists(ManifestPath))
                return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(ManifestPath)) ?? new();
        }
        catch { }
        return new();
    }

    private static void SaveManifest(Dictionary<string, string> manifest)
    {
        try
        {
            if (manifest.Count == 0)
            {
                if (File.Exists(ManifestPath)) File.Delete(ManifestPath);
                return;
            }
            File.WriteAllText(ManifestPath, JsonSerializer.Serialize(manifest));
            File.SetAttributes(ManifestPath, File.GetAttributes(ManifestPath) | FileAttributes.Hidden);
        }
        catch { }
    }

    private static string UniquePath(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (int i = 2; ; i++)
        {
            path = Path.Combine(folder, $"{stem} ({i}){ext}");
            if (!File.Exists(path) && !Directory.Exists(path)) return path;
        }
    }

    public static void RefreshDesktop() =>
        SHChangeNotify(0x00001000 /* SHCNE_UPDATEDIR */, 0x0005 /* SHCNF_PATHW */, DesktopDir, IntPtr.Zero);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int eventId, uint flags, string item1, IntPtr item2);
}
