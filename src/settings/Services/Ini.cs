using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Vanta.Services;

/// <summary>Small INI reader/writer. Keeps section and key order so the file stays readable.</summary>
public sealed class Ini
{
    private readonly List<(string Section, List<(string Key, string Value)> Keys)> _sections = new();

    public static Ini Load(string path)
    {
        var ini = new Ini();
        if (!File.Exists(path)) return ini;

        List<(string, string)>? current = null;
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#')) continue;
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                current = ini.SectionKeys(line[1..^1].Trim(), create: true);
                continue;
            }
            var eq = line.IndexOf('=');
            if (eq <= 0 || current is null) continue;
            current.Add((line[..eq].Trim(), line[(eq + 1)..].Trim()));
        }
        return ini;
    }

    /// <summary>A separate copy that can be edited without touching this one.</summary>
    public Ini Clone()
    {
        var copy = new Ini();
        foreach (var (section, keys) in _sections) copy._sections.Add((section, new List<(string, string)>(keys)));
        return copy;
    }

    private List<(string Key, string Value)>? SectionKeys(string section, bool create)
    {
        foreach (var s in _sections)
            if (string.Equals(s.Section, section, StringComparison.OrdinalIgnoreCase)) return s.Keys;
        if (!create) return null;
        var keys = new List<(string, string)>();
        _sections.Add((section, keys));
        return keys;
    }

    public string Get(string section, string key, string fallback)
    {
        var keys = SectionKeys(section, create: false);
        if (keys is null) return fallback;
        foreach (var (k, v) in keys)
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) return v;
        return fallback;
    }

    public void Set(string section, string key, string value)
    {
        var keys = SectionKeys(section, create: true)!;
        for (int i = 0; i < keys.Count; i++)
        {
            if (string.Equals(keys[i].Key, key, StringComparison.OrdinalIgnoreCase))
            {
                keys[i] = (keys[i].Key, value);
                return;
            }
        }
        keys.Add((key, value));
    }

    public void RemoveSection(string section) =>
        _sections.RemoveAll(s => string.Equals(s.Section, section, StringComparison.OrdinalIgnoreCase));

    public void Remove(string section, string key)
    {
        var keys = SectionKeys(section, create: false);
        keys?.RemoveAll(k => string.Equals(k.Key, key, StringComparison.OrdinalIgnoreCase));
    }

    public void Save(string path)
    {
        var sb = new StringBuilder();
        foreach (var (section, keys) in _sections)
        {
            sb.Append('[').Append(section).Append("]\r\n");
            foreach (var (k, v) in keys) sb.Append(k).Append('=').Append(v).Append("\r\n");
            sb.Append("\r\n");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        // UTF-16 LE with BOM: what the engine's GetPrivateProfileString reads natively.
        File.WriteAllText(tmp, sb.ToString(), new UnicodeEncoding(false, true));
        File.Move(tmp, path, overwrite: true);
    }
}
