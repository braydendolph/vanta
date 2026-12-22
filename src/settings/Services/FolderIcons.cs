using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Vanta.Launcher;

namespace Vanta.Services;

/// <summary>
/// Gives the desktop's folders their Vanta look by pointing each folder's desktop.ini at an icon:
/// B = a frosted glass tile previewing the first four apps inside (rendered here),
/// A = a Mac-style blue folder, C = the Windows folder (Vanta's change undone, earlier values back).
/// Runs headless as "Vanta.exe --folder-icons", started by the engine at start-up, when the
/// setting changes and when something on the desktop changes.
/// </summary>
public static class FolderIcons
{
    public static string IconDir { get; } = Path.Combine(VantaConfig.Folder, "folder-icons");
    private static string ManifestPath => Path.Combine(IconDir, "folders.ini");
    private const string OurMarker = @"\Vanta\folder-icons\";
    private const string Section = ".ShellClassInfo";

    /// <summary>Brings every desktop folder in line with the setting. Safe to run again and again.</summary>
    public static void ApplyAll(bool enabled, FolderStyle style)
    {
        using var mutex = new Mutex(false, @"Local\Vanta.FolderIcons");
        bool owned = false;
        try { owned = mutex.WaitOne(TimeSpan.FromSeconds(20)); } catch (AbandonedMutexException) { owned = true; }
        try
        {
            var effective = enabled ? style : FolderStyle.Windows;
            Directory.CreateDirectory(IconDir);
            var manifest = Ini.Load(ManifestPath);
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool changed = false;

            foreach (var folder in DesktopFolders())
            {
                try
                {
                    if (effective == FolderStyle.Windows) changed |= Restore(folder, manifest);
                    else
                    {
                        var ico = effective == FolderStyle.Mac ? MacIcon() : GlassIcon(folder);
                        if (ico is null) continue;
                        used.Add(Path.GetFileName(ico));
                        changed |= Apply(folder, ico, manifest);
                    }
                }
                catch (Exception ex) { PopupChrome.Log($"folder icon for {folder} failed: {ex.Message}"); }
            }
            try { manifest.Save(ManifestPath); } catch { }

            // Icons nothing points at any more.
            foreach (var f in Directory.EnumerateFiles(IconDir, "*.ico"))
                if (!used.Contains(Path.GetFileName(f))) { try { File.Delete(f); } catch { } }

            if (changed) PopupChrome.Log($"folder icons: {(enabled ? style.ToString() : "off")} applied");
        }
        finally { if (owned) mutex.ReleaseMutex(); }
    }

    private static IEnumerable<string> DesktopFolders()
    {
        var dir = DesktopItems.DesktopDir;
        if (!Directory.Exists(dir)) return Array.Empty<string>();
        return new DirectoryInfo(dir).EnumerateDirectories()
            .Where(d => (d.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0)
            .Select(d => d.FullName)
            .ToList();
    }

    // ---- desktop.ini ----

    private static string Key(string folder) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(folder.ToLowerInvariant())))[..16];

    private static bool Apply(string folder, string icoPath, Ini manifest)
    {
        var ini = Path.Combine(folder, "desktop.ini");
        // %LOCALAPPDATA% keeps the path valid on another PC (OneDrive syncs desktop.ini).
        var value = "%LOCALAPPDATA%" + OurMarker + Path.GetFileName(icoPath) + ",0";
        bool exists = File.Exists(ini);
        var current = exists ? Read(ini, "IconResource") : "";
        if (current == value) return false;

        var k = Key(folder);
        if (!current.Contains(OurMarker, StringComparison.OrdinalIgnoreCase))
        {
            // First time (or the user changed it since): remember what was there.
            manifest.Set(k, "Path", folder);
            manifest.Set(k, "HadIni", exists ? "1" : "0");
            manifest.Set(k, "IconResource", current);
            manifest.Set(k, "IconFile", exists ? Read(ini, "IconFile") : "");
            manifest.Set(k, "IconIndex", exists ? Read(ini, "IconIndex") : "");
        }

        if (!exists)
            File.WriteAllText(ini, "[" + Section + "]\r\n", new UnicodeEncoding(false, true));   // Unicode, so any path works
        else
            File.SetAttributes(ini, FileAttributes.Normal);

        WritePrivateProfileStringW(Section, "IconResource", value, ini);
        WritePrivateProfileStringW(Section, "IconFile", null, ini);
        WritePrivateProfileStringW(Section, "IconIndex", null, ini);
        MakeSystemFolder(folder, ini);
        SHChangeNotify(0x00002000 /* SHCNE_UPDATEITEM */, 0x0005 /* SHCNF_PATHW */, folder, IntPtr.Zero);
        return true;
    }

    private static bool Restore(string folder, Ini manifest)
    {
        var ini = Path.Combine(folder, "desktop.ini");
        if (!File.Exists(ini)) return false;
        var current = Read(ini, "IconResource");
        if (!current.Contains(OurMarker, StringComparison.OrdinalIgnoreCase)) return false;   // not ours

        var k = Key(folder);
        bool hadIni = manifest.Get(k, "HadIni", "1") == "1";
        File.SetAttributes(ini, FileAttributes.Normal);
        WritePrivateProfileStringW(Section, "IconResource", Null(manifest.Get(k, "IconResource", "")), ini);
        WritePrivateProfileStringW(Section, "IconFile", Null(manifest.Get(k, "IconFile", "")), ini);
        WritePrivateProfileStringW(Section, "IconIndex", Null(manifest.Get(k, "IconIndex", "")), ini);

        if (!hadIni && IsEmptyIni(ini))
        {
            File.Delete(ini);
            PathUnmakeSystemFolder(folder);
        }
        else File.SetAttributes(ini, FileAttributes.Hidden | FileAttributes.System);
        manifest.RemoveSection(k);
        SHChangeNotify(0x00002000, 0x0005, folder, IntPtr.Zero);
        return true;
    }

    private static string? Null(string s) => s.Length == 0 ? null : s;

    private static void MakeSystemFolder(string folder, string ini)
    {
        File.SetAttributes(ini, FileAttributes.Hidden | FileAttributes.System);
        PathMakeSystemFolder(folder);   // read-only bit: Explorer then reads desktop.ini
    }

    private static string Read(string ini, string key)
    {
        var sb = new StringBuilder(1024);
        GetPrivateProfileStringW(Section, key, "", sb, sb.Capacity, ini);
        return sb.ToString();
    }

    private static bool IsEmptyIni(string ini)
    {
        try
        {
            foreach (var raw in File.ReadAllLines(ini))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith(';')) continue;
                if (line.Equals("[" + Section + "]", StringComparison.OrdinalIgnoreCase)) continue;
                return false;
            }
            return true;
        }
        catch { return false; }
    }

    // ---- icons ----

    private static string? MacIcon()
    {
        var src = Path.Combine(AppContext.BaseDirectory, "Assets", "MacFolder.ico");
        var dst = Path.Combine(IconDir, "mac-v2.ico");   // new name: Explorer had cached the old one as a plain folder
        if (!File.Exists(src)) return null;
        if (!File.Exists(dst) || new FileInfo(dst).Length != new FileInfo(src).Length) File.Copy(src, dst, true);
        return dst;
    }

    /// <summary>The glass tile for one folder; re-rendered only when its first four apps change.</summary>
    private static string? GlassIcon(string folder)
    {
        var items = AppCatalog.FolderItems(folder).Take(4).ToList();
        var sig = new StringBuilder("v1|");
        foreach (var e in items)
        {
            sig.Append(e.Target).Append('|');
            try { sig.Append(File.GetLastWriteTimeUtc(e.Target).Ticks); } catch { }
            sig.Append('|');
        }
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(sig.ToString())))[..10].ToLowerInvariant();
        var safe = new string(Path.GetFileName(folder).Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray());
        if (safe.Length > 24) safe = safe[..24];
        var path = Path.Combine(IconDir, $"{safe}-{hash}.ico");
        if (File.Exists(path)) return path;

        var minis = new List<(byte[] Px, int W, int H)>();
        foreach (var e in items)
        {
            var item = ShellInterop.ItemFromPath(e.ShellPath);
            if (item is null) continue;
            var icon = ShellInterop.Icon(item, 256);
            Marshal.ReleaseComObject(item);
            if (icon is not { } raw) continue;
            var (px, w, h, _) = AppCatalog.Normalize(raw.Pixels, raw.Width, raw.Height);
            minis.Add((px, w, h));
        }
        var master = TileRenderer.Render(minis);
        IcoWriter.Write(path, master, 256);
        return path;
    }

    // ---- Win32 ----

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool WritePrivateProfileStringW(string section, string key, string? value, string file);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetPrivateProfileStringW(string section, string key, string def, StringBuilder ret, int size, string file);
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] private static extern bool PathMakeSystemFolder(string path);
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] private static extern bool PathUnmakeSystemFolder(string path);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern void SHChangeNotify(int eventId, uint flags, string item1, IntPtr item2);
    [DllImport("shell32.dll")] private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);
}

/// <summary>Draws the B style folder icon: a frosted rounded tile with up to four app icons.</summary>
internal static class TileRenderer
{
    private const int S = 256, Inset = 8, Radius = 62, Pad = 32, Gap = 18;

    /// <summary>Premultiplied BGRA, 256 x 256.</summary>
    public static float[] Render(List<(byte[] Px, int W, int H)> minis)
    {
        var c = new float[S * S * 4];
        float l = Inset, t = Inset, r = S - Inset, b = S - Inset;

        // Soft shadow under the tile.
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                float sum = 0;
                for (int k = 1; k <= 8; k++) sum += Coverage(x + .5f, y + .5f - 5, l - k, t - k, r + k, b + k, Radius + k);
                if (sum > 0) Over(c, x, y, 0, 0, 0, 0.16f * sum / 8);
            }

        // The glass: a light veil, brighter at the top, and a fine light rim.
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                float cov = Coverage(x + .5f, y + .5f, l, t, r, b, Radius);
                if (cov <= 0) continue;
                float g = (float)y / S;
                Over(c, x, y, 1, 1, 1, cov * (0.30f - 0.10f * g));
                float inner = Coverage(x + .5f, y + .5f, l + 2.5f, t + 2.5f, r - 2.5f, b - 2.5f, Radius - 2.5f);
                float rim = Math.Max(0, cov - inner);
                if (rim > 0) Over(c, x, y, 1, 1, 1, rim * (0.50f - 0.22f * g));
            }

        // Up to four apps, 2 x 2.
        int cell = (S - 2 * Inset - 2 * Pad - Gap) / 2;
        for (int i = 0; i < Math.Min(4, minis.Count); i++)
        {
            var (px, w, h) = minis[i];
            var scaled = Resample(px, w, h, cell, cell);
            int ox = Inset + Pad + (i % 2) * (cell + Gap), oy = Inset + Pad + (i / 2) * (cell + Gap);
            for (int y = 0; y < cell; y++)
                for (int x = 0; x < cell; x++)
                {
                    int si = (y * cell + x) * 4;
                    float a = scaled[si + 3];
                    if (a <= 0) continue;
                    int di = ((oy + y) * S + ox + x) * 4;
                    // source is premultiplied: dst = src + dst * (1 - a)
                    for (int ch = 0; ch < 4; ch++) c[di + ch] = scaled[si + ch] + c[di + ch] * (1 - a);
                }
        }
        return c;
    }

    // Anti-aliased coverage of a rounded rectangle at a pixel centre.
    private static float Coverage(float x, float y, float l, float t, float r, float b, float rad)
    {
        float cx = Math.Clamp(x, l + rad, r - rad), cy = Math.Clamp(y, t + rad, b - rad);
        float dx = x - cx, dy = y - cy;
        float d = (dx != 0 || dy != 0) ? MathF.Sqrt(dx * dx + dy * dy) - rad : -Math.Min(Math.Min(x - l, r - x), Math.Min(y - t, b - y));
        return Math.Clamp(0.5f - d, 0, 1);
    }

    private static void Over(float[] c, int x, int y, float r, float g, float b, float a)
    {
        int i = (y * S + x) * 4;
        // BGRA premultiplied
        c[i] = b * a + c[i] * (1 - a);
        c[i + 1] = g * a + c[i + 1] * (1 - a);
        c[i + 2] = r * a + c[i + 2] * (1 - a);
        c[i + 3] = a + c[i + 3] * (1 - a);
    }

    /// <summary>Premultiplied BGRA bytes -> premultiplied float BGRA at a new size (area average down, bilinear up).</summary>
    public static float[] Resample(byte[] src, int sw, int sh, int dw, int dh)
    {
        var dst = new float[dw * dh * 4];
        if (sw >= dw)
        {
            double fx = (double)sw / dw, fy = (double)sh / dh;
            for (int y = 0; y < dh; y++)
            {
                int y0 = (int)(y * fy), y1 = Math.Max(y0 + 1, (int)((y + 1) * fy));
                for (int x = 0; x < dw; x++)
                {
                    int x0 = (int)(x * fx), x1 = Math.Max(x0 + 1, (int)((x + 1) * fx));
                    float b = 0, g = 0, r = 0, a = 0; int n = 0;
                    for (int yy = y0; yy < Math.Min(y1, sh); yy++)
                        for (int xx = x0; xx < Math.Min(x1, sw); xx++)
                        {
                            int i = (yy * sw + xx) * 4;
                            b += src[i]; g += src[i + 1]; r += src[i + 2]; a += src[i + 3]; n++;
                        }
                    int o = (y * dw + x) * 4;
                    if (n == 0) continue;
                    dst[o] = b / n / 255f; dst[o + 1] = g / n / 255f; dst[o + 2] = r / n / 255f; dst[o + 3] = a / n / 255f;
                }
            }
        }
        else
        {
            for (int y = 0; y < dh; y++)
            {
                float sy = Math.Clamp((y + .5f) * sh / dh - .5f, 0, sh - 1);
                int y0 = (int)sy, y1 = Math.Min(sh - 1, y0 + 1); float ty = sy - y0;
                for (int x = 0; x < dw; x++)
                {
                    float sx = Math.Clamp((x + .5f) * sw / dw - .5f, 0, sw - 1);
                    int x0 = (int)sx, x1 = Math.Min(sw - 1, x0 + 1); float tx = sx - x0;
                    int o = (y * dw + x) * 4;
                    for (int ch = 0; ch < 4; ch++)
                    {
                        float v00 = src[(y0 * sw + x0) * 4 + ch], v10 = src[(y0 * sw + x1) * 4 + ch];
                        float v01 = src[(y1 * sw + x0) * 4 + ch], v11 = src[(y1 * sw + x1) * 4 + ch];
                        dst[o + ch] = ((v00 * (1 - tx) + v10 * tx) * (1 - ty) + (v01 * (1 - tx) + v11 * tx) * ty) / 255f;
                    }
                }
            }
        }
        return dst;
    }

    /// <summary>Premultiplied float BGRA -> area-averaged smaller copy.</summary>
    public static float[] Shrink(float[] src, int s, int d)
    {
        var dst = new float[d * d * 4];
        double f = (double)s / d;
        for (int y = 0; y < d; y++)
        {
            int y0 = (int)(y * f), y1 = Math.Max(y0 + 1, (int)((y + 1) * f));
            for (int x = 0; x < d; x++)
            {
                int x0 = (int)(x * f), x1 = Math.Max(x0 + 1, (int)((x + 1) * f));
                int o = (y * d + x) * 4, n = 0;
                for (int yy = y0; yy < y1; yy++)
                    for (int xx = x0; xx < x1; xx++, n++)
                        for (int ch = 0; ch < 4; ch++) dst[o + ch] += src[(yy * s + xx) * 4 + ch];
                for (int ch = 0; ch < 4; ch++) dst[o + ch] /= n;
            }
        }
        return dst;
    }
}

/// <summary>Writes a .ico: 256 px as PNG, 64/48/32/24/16 px as 32-bit bitmaps.</summary>
internal static class IcoWriter
{
    private static readonly int[] Sizes = { 256, 64, 48, 32, 24, 16 };

    public static void Write(string path, float[] master, int size)
    {
        var images = new List<(int Size, byte[] Data)>();
        foreach (var s in Sizes)
        {
            var px = s == size ? master : TileRenderer.Shrink(master, size, s);
            var straight = ToStraightBgra(px, s);
            images.Add((s, s == 256 ? Png(straight, s) : Dib(straight, s)));
        }

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)images.Count);
        int offset = 6 + 16 * images.Count;
        foreach (var (s, data) in images)
        {
            w.Write((byte)(s >= 256 ? 0 : s)); w.Write((byte)(s >= 256 ? 0 : s));
            w.Write((byte)0); w.Write((byte)0);
            w.Write((ushort)1); w.Write((ushort)32);
            w.Write(data.Length); w.Write(offset);
            offset += data.Length;
        }
        foreach (var (_, data) in images) w.Write(data);
        w.Flush();
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, ms.ToArray());
        File.Move(tmp, path, true);
    }

    private static byte[] ToStraightBgra(float[] px, int s)
    {
        var o = new byte[s * s * 4];
        for (int i = 0; i < s * s; i++)
        {
            float a = px[i * 4 + 3];
            byte A = (byte)Math.Clamp(MathF.Round(a * 255), 0, 255);
            for (int ch = 0; ch < 3; ch++)
                o[i * 4 + ch] = a > 0.0001f ? (byte)Math.Clamp(MathF.Round(px[i * 4 + ch] / a * 255), 0, 255) : (byte)0;
            o[i * 4 + 3] = A;
        }
        return o;
    }

    private static byte[] Dib(byte[] bgra, int s)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(40); w.Write(s); w.Write(s * 2); w.Write((ushort)1); w.Write((ushort)32);
        w.Write(0); w.Write(0); w.Write(0); w.Write(0); w.Write(0); w.Write(0);
        for (int y = s - 1; y >= 0; y--) w.Write(bgra, y * s * 4, s * 4);        // bottom-up colour
        int maskRow = ((s + 31) / 32) * 4;
        w.Write(new byte[maskRow * s]);                                           // AND mask: alpha does the work
        w.Flush();
        return ms.ToArray();
    }

    private static byte[] Png(byte[] bgra, int s)
    {
        var raw = new byte[s * (s * 4 + 1)];
        for (int y = 0; y < s; y++)
        {
            int o = y * (s * 4 + 1);
            raw[o] = 0;
            for (int x = 0; x < s; x++)
            {
                int i = (y * s + x) * 4, d = o + 1 + x * 4;
                raw[d] = bgra[i + 2]; raw[d + 1] = bgra[i + 1]; raw[d + 2] = bgra[i]; raw[d + 3] = bgra[i + 3];
            }
        }
        byte[] idat;
        using (var ms = new MemoryStream())
        {
            using (var z = new ZLibStream(ms, CompressionLevel.Optimal, true)) z.Write(raw, 0, raw.Length);
            idat = ms.ToArray();
        }
        using var png = new MemoryStream();
        png.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        var ihdr = new byte[13];
        BE(ihdr, 0, s); BE(ihdr, 4, s); ihdr[8] = 8; ihdr[9] = 6;
        Chunk(png, "IHDR", ihdr);
        Chunk(png, "IDAT", idat);
        Chunk(png, "IEND", Array.Empty<byte>());
        return png.ToArray();
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4]; BE(len, 0, data.Length); s.Write(len);
        var t = Encoding.ASCII.GetBytes(type);
        s.Write(t); s.Write(data);
        var crc = new byte[4]; BE(crc, 0, (int)Crc(t, data)); s.Write(crc);
    }

    private static void BE(byte[] b, int o, int v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }

    private static uint[]? _table;
    private static uint Crc(byte[] a, byte[] b)
    {
        if (_table is null)
        {
            _table = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                _table[n] = c;
            }
        }
        uint crc = 0xFFFFFFFF;
        foreach (var x in a) crc = _table[(crc ^ x) & 0xFF] ^ (crc >> 8);
        foreach (var x in b) crc = _table[(crc ^ x) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFF;
    }
}
