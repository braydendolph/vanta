using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using Vanta.Services;
using static Vanta.Services.ShellInterop;

namespace Vanta.Launcher;

/// <summary>
/// Finds apps (everything in Start's "All apps" plus desktop shortcuts) or a folder's items,
/// and loads their icons on a background STA thread so the window shows up straight away.
/// </summary>
public static class AppCatalog
{
    private static readonly string[] HiddenExtensions = { ".lnk", ".url", ".appref-ms" };

    // Icons already made in this process (it stays warm between popups), by path and pixel size.
    // Only touched on the UI thread.
    private static readonly Dictionary<string, (WriteableBitmap Bitmap, bool Small)> IconCache = new(StringComparer.OrdinalIgnoreCase);

    private static string CacheKey(AppEntry e, int px) => px + "|" + e.ShellPath;

    /// <summary>
    /// Runs <paramref name="list"/> on a background STA thread, hands the entries to
    /// <paramref name="ready"/> on the UI thread (with any cached icons already set), then
    /// fills in the missing icons one at a time.
    /// </summary>
    public static void LoadAsync(DispatcherQueue ui, Func<List<AppEntry>> list, Action<List<AppEntry>> ready, int iconPixels)
    {
        var cached = new HashSet<string>(IconCache.Keys, StringComparer.OrdinalIgnoreCase);
        StartStaThread(() =>
        {
            List<AppEntry> entries;
            try { entries = list(); }
            catch { entries = new(); }
            ui.TryEnqueue(() =>
            {
                ApplyCached(entries, iconPixels);
                ready(entries);
            });
            Extract(ui, entries, iconPixels, cached);
        });
    }

    /// <summary>Sets cached icons right away and loads the rest in the background.</summary>
    public static void LoadIcons(DispatcherQueue ui, List<AppEntry> entries, int iconPixels)
    {
        ApplyCached(entries, iconPixels);
        var missing = entries.FindAll(e => e.Icon is null);
        if (missing.Count == 0) return;
        StartStaThread(() => Extract(ui, missing, iconPixels, null));
    }

    private static void ApplyCached(List<AppEntry> entries, int px)
    {
        foreach (var e in entries)
            if (e.Icon is null && IconCache.TryGetValue(CacheKey(e, px), out var c))
            {
                e.SmallIcon = c.Small;
                e.Icon = c.Bitmap;
            }
    }

    private static void Extract(DispatcherQueue ui, List<AppEntry> entries, int px, HashSet<string>? skip)
    {
        foreach (var e in entries)
        {
            var key = CacheKey(e, px);
            if (skip is not null && skip.Contains(key)) continue;
            (byte[] Pixels, int Width, int Height)? icon = null;
            try
            {
                var item = ItemFromPath(e.ShellPath);
                if (item is not null)
                {
                    icon = Icon(item, px);
                    Marshal.ReleaseComObject(item);
                }
            }
            catch { }
            if (icon is { } raw)
            {
                var (pixels, w, h, small) = Normalize(raw.Pixels, raw.Width, raw.Height);
                ui.TryEnqueue(() =>
                {
                    var bmp = ToBitmap(pixels, w, h);
                    IconCache[key] = (bmp, small);
                    e.SmallIcon = small;
                    e.Icon = bmp;
                });
            }
        }
    }

    /// <summary>
    /// Windows hands back old, small icons centred in a big empty square, so they'd look tiny next
    /// to modern ones. Crop to the visible part, so every icon fills its tile the same way; a very
    /// small one is flagged so the tile can sit it on a plate instead of blowing it up.
    /// </summary>
    internal static (byte[] Pixels, int Width, int Height, bool Small) Normalize(byte[] px, int w, int h)
    {
        int minX = w, minY = h, maxX = -1, maxY = -1;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (px[(y * w + x) * 4 + 3] > 24)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
        if (maxX < 0) return (px, w, h, false);
        int cw = maxX - minX + 1, ch = maxY - minY + 1;
        int side = Math.Max(cw, ch);
        if (side >= w * 0.86) return (px, w, h, false);   // already fills its square

        // Square crop around the visible part, with a hair of padding.
        side = Math.Min(w, side + Math.Max(2, side / 16));
        int cx = (minX + maxX + 1) / 2, cy = (minY + maxY + 1) / 2;
        int sx = Math.Clamp(cx - side / 2, 0, w - side), sy = Math.Clamp(cy - side / 2, 0, h - side);
        var outPx = new byte[side * side * 4];
        for (int y = 0; y < side; y++)
            Buffer.BlockCopy(px, ((sy + y) * w + sx) * 4, outPx, y * side * 4, side * 4);
        return (outPx, side, side, side <= w / 2);
    }

    private static void StartStaThread(Action work)
    {
        var t = new Thread(() => work()) { IsBackground = true, Name = "Vanta icons" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
    }

    private static WriteableBitmap ToBitmap(byte[] px, int w, int h)
    {
        var bmp = new WriteableBitmap(w, h);
        using (var s = bmp.PixelBuffer.AsStream()) s.Write(px, 0, px.Length);
        bmp.Invalidate();
        return bmp;
    }

    // ---- all apps ----

    public static List<AppEntry> AllApps()
    {
        // Entries are told apart by what they open, not by name: two different apps may share
        // a name, and a desktop shortcut to an app Start already lists is the same app.
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<AppEntry>();
        // Start entries known only by an app ID (not a path); a desktop shortcut with the same
        // name is then most likely the same app.
        var idOnlyNames = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);

        // 1. shell:AppsFolder is exactly Start's "All apps": Store apps and classic apps alike.
        var folder = ItemFromPath("shell:AppsFolder");
        if (folder is not null)
        {
            var bhid = BHID_EnumItems;
            var iid = IID_IEnumShellItems;
            if (folder.BindToHandler(IntPtr.Zero, ref bhid, ref iid, out var p) == 0 && p != IntPtr.Zero)
            {
                var en = (IEnumShellItems)Marshal.GetObjectForIUnknown(p);
                Marshal.Release(p);
                while (en.Next(1, out var item, out var got) == 0 && got == 1)
                {
                    var name = DisplayName(item, SIGDN.NORMALDISPLAY);
                    var id = DisplayName(item, SIGDN.PARENTRELATIVEPARSING);
                    Marshal.ReleaseComObject(item);
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(id) || IsClutter(name, id)) continue;
                    var path = ExpandKnownFolder(id);
                    if (path is null) idOnlyNames.Add(name);
                    if (keys.Add(KeyForPath(path) ?? "id:" + id)) list.Add(new AppEntry(name, id, viaAppsFolder: true));
                }
                Marshal.ReleaseComObject(en);
            }
            Marshal.ReleaseComObject(folder);
        }

        // 2. Desktop shortcuts, including ones tucked into desktop folders (Games, Work...).
        foreach (var dir in new[] { DesktopItems.DesktopDir, DesktopItems.PublicDesktopDir })
        {
            foreach (var file in SafeFiles(dir, SearchOption.TopDirectoryOnly).Concat(
                         SafeDirs(dir).SelectMany(d => SafeFiles(d, SearchOption.TopDirectoryOnly))))
            {
                var ext = Path.GetExtension(file);
                if (!HiddenExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase) &&
                    !ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                var name = Path.GetFileNameWithoutExtension(file);
                var key = KeyForPath(file) ?? file;
                if (keys.Contains(key) || (idOnlyNames.Contains(name) && KeyIsAppId(file))) continue;
                keys.Add(key);
                list.Add(new AppEntry(name, file, viaAppsFolder: false));
            }
        }

        return list.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    // "{known-folder-guid}\rest" (how Start names classic apps) -> a real path; null for app IDs.
    private static string? ExpandKnownFolder(string id)
    {
        if (id.Length > 39 && id[0] == '{' && id[37] == '}' && id[38] == '\\' && Guid.TryParse(id[1..37], out var g))
        {
            if (SHGetKnownFolderPath(ref g, 0, IntPtr.Zero, out var p) != 0) return null;
            try { return Path.Combine(Marshal.PtrToStringUni(p) ?? "", id[39..]); }
            finally { Marshal.FreeCoTaskMem(p); }
        }
        return id.Length > 2 && id[1] == ':' ? id : null;
    }

    /// <summary>What a path really opens: a shortcut's target and arguments, a web shortcut's URL, or the file itself.</summary>
    private static string? KeyForPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var ext = Path.GetExtension(path);
        try
        {
            if (ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                var (target, args) = ReadLink(path);
                return string.IsNullOrEmpty(target) ? null : "file:" + Path.GetFullPath(target) + " " + args.Trim();
            }
            if (ext.Equals(".url", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var line in File.ReadLines(path))
                    if (line.StartsWith("URL=", StringComparison.OrdinalIgnoreCase)) return "url:" + line[4..].Trim();
                return null;
            }
        }
        catch { return null; }
        return "file:" + path + " ";
    }

    // A .lnk with no file target points at an app ID or another shell item (e.g. a Store app).
    private static bool KeyIsAppId(string file) =>
        Path.GetExtension(file).Equals(".lnk", StringComparison.OrdinalIgnoreCase) && KeyForPath(file) is null;

    private static (string Target, string Args) ReadLink(string path)
    {
        var sl = (IShellLinkW)new ShellLink();
        try
        {
            ((IPersistFile)sl).Load(path, 0);
            var target = new StringBuilder(1024);
            sl.GetPath(target, target.Capacity, IntPtr.Zero, 0);
            var args = new StringBuilder(2048);
            sl.GetArguments(args, args.Capacity);
            return (Environment.ExpandEnvironmentVariables(target.ToString()), args.ToString());
        }
        finally { Marshal.ReleaseComObject(sl); }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);

    // Start's folder entries also list uninstallers, readmes and help links. Leave those out.
    private static bool IsClutter(string name, string id)
    {
        var n = name.ToLowerInvariant();
        if (n.StartsWith("uninstall") || n.Contains("uninstaller")) return true;
        if (n is "readme" || n.StartsWith("read me") || n.EndsWith(" readme") || n.EndsWith(" website") ||
            n.EndsWith(" help") || n.EndsWith(" documentation") || n.EndsWith(" release notes")) return true;
        var lower = id.ToLowerInvariant();
        return lower.EndsWith(".txt") || lower.EndsWith(".chm") || lower.EndsWith(".pdf") || lower.EndsWith(".html") ||
               lower.EndsWith(".htm") || lower.EndsWith(".url") && n.Contains("website");
    }

    // ---- one folder ----

    public static List<AppEntry> FolderItems(string dir)
    {
        var list = new List<AppEntry>();
        try
        {
            foreach (var e in new DirectoryInfo(dir).EnumerateFileSystemInfos())
            {
                if ((e.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                if (e.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                var name = e is FileInfo && HiddenExtensions.Contains(e.Extension, StringComparer.OrdinalIgnoreCase)
                    ? Path.GetFileNameWithoutExtension(e.Name)
                    : e.Name;
                list.Add(new AppEntry(name, e.FullName, viaAppsFolder: false));
            }
        }
        catch { }
        return list.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    // ---- launching ----

    public static bool Launch(AppEntry e)
    {
        try
        {
            var dir = e.ViaAppsFolder ? null : Path.GetDirectoryName(e.Target);
            Process.Start(new ProcessStartInfo(e.ShellPath) { UseShellExecute = true, WorkingDirectory = dir ?? "" })?.Dispose();
            return true;
        }
        catch { return false; }
    }

    private static IEnumerable<string> SafeFiles(string dir, SearchOption opt)
    {
        try { return Directory.Exists(dir) ? Directory.GetFiles(dir, "*", opt) : Array.Empty<string>(); }
        catch { return Array.Empty<string>(); }
    }

    private static IEnumerable<string> SafeDirs(string dir)
    {
        try
        {
            return Directory.Exists(dir)
                ? new DirectoryInfo(dir).GetDirectories().Where(d => (d.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0).Select(d => d.FullName)
                : Array.Empty<string>();
        }
        catch { return Array.Empty<string>(); }
    }
}
