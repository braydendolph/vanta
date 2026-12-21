using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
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

    /// <summary>
    /// Runs <paramref name="list"/> on a background STA thread, hands the entries to
    /// <paramref name="ready"/> on the UI thread, then fills in icons one at a time.
    /// </summary>
    public static void LoadAsync(DispatcherQueue ui, Func<List<AppEntry>> list, Action<List<AppEntry>> ready, int iconPixels)
    {
        var t = new Thread(() =>
        {
            List<AppEntry> entries;
            try { entries = list(); }
            catch { entries = new(); }
            ui.TryEnqueue(() => ready(entries));

            foreach (var e in entries)
            {
                (byte[] Pixels, int Width, int Height)? px = null;
                try
                {
                    var item = ItemFromPath(e.ShellPath);
                    if (item is not null)
                    {
                        px = Icon(item, iconPixels);
                        Marshal.ReleaseComObject(item);
                    }
                }
                catch { }
                if (px is { } p)
                    ui.TryEnqueue(() => e.Icon = ToBitmap(p.Pixels, p.Width, p.Height));
            }
        })
        { IsBackground = true, Name = "Vanta icons" };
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
        var byName = new Dictionary<string, AppEntry>(StringComparer.CurrentCultureIgnoreCase);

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
                    byName.TryAdd(name, new AppEntry(name, id, viaAppsFolder: true));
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
                byName.TryAdd(name, new AppEntry(name, file, viaAppsFolder: false));
            }
        }

        return byName.Values.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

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
