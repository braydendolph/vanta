using System;
using System.Globalization;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Vanta.Services;

public enum AppThemeMode { System, Dark, Light }
public enum BackdropStyle { Mica, MicaAlt, Acrylic, Solid }

/// <summary>
/// How the Vanta window itself looks: light/dark, accent colour and window material.
/// Stored in [Appearance] of config.ini (the engine ignores that section) and applied live.
/// </summary>
public static class AppTheme
{
    /// <summary>Accent presets: id, label, colour on dark, colour on light. The first is the default (the logo's teal).</summary>
    public static readonly (string Id, string Name, uint Dark, uint Light)[] Presets =
    {
        ("vanta",  "Vanta teal", 0x2FD39A, 0x0F8C63),
        ("blue",   "Blue",       0x60CDFF, 0x005FB8),
        ("cyan",   "Cyan",       0x4FE3F0, 0x00838F),
        ("purple", "Purple",     0xB9A0FF, 0x6B3FD4),
        ("pink",   "Pink",       0xFF7AD9, 0xC2187A),
        ("coral",  "Coral",      0xFF8A7A, 0xC42B1C),
        ("amber",  "Amber",      0xFFB454, 0xB35C00),
        ("silver", "Silver",     0xD4D8DD, 0x4A5560),
    };

    public static AppThemeMode Mode { get; private set; } = AppThemeMode.System;
    /// <summary>A preset id, or "#RRGGBB".</summary>
    public static string Accent { get; private set; } = "vanta";
    public static BackdropStyle Backdrop { get; private set; } = BackdropStyle.Mica;

    public static event Action? Changed;

    public static void Load()
    {
        var ini = Ini.Load(VantaConfig.FilePath);
        Mode = ini.Get("Appearance", "Theme", "system").ToLowerInvariant() switch
        {
            "dark" => AppThemeMode.Dark,
            "light" => AppThemeMode.Light,
            _ => AppThemeMode.System,
        };
        var a = ini.Get("Appearance", "Accent", "vanta").Trim();
        Accent = IsHex(a) ? a.ToUpperInvariant()
               : Array.Exists(Presets, p => p.Id == a.ToLowerInvariant()) ? a.ToLowerInvariant()
               : "vanta";
        Backdrop = ini.Get("Appearance", "Backdrop", "mica").ToLowerInvariant() switch
        {
            "micaalt" => BackdropStyle.MicaAlt,
            "acrylic" => BackdropStyle.Acrylic,
            "solid" => BackdropStyle.Solid,
            _ => BackdropStyle.Mica,
        };
    }

    public static void Set(AppThemeMode? mode = null, string? accent = null, BackdropStyle? backdrop = null)
    {
        if (mode is { } m) Mode = m;
        if (accent is not null) Accent = IsHex(accent) ? accent.ToUpperInvariant() : accent.ToLowerInvariant();
        if (backdrop is { } b) Backdrop = b;

        var ini = Ini.Load(VantaConfig.FilePath);
        ini.Set("Appearance", "Theme", Mode.ToString().ToLowerInvariant());
        ini.Set("Appearance", "Accent", Accent);
        ini.Set("Appearance", "Backdrop", Backdrop.ToString().ToLowerInvariant());
        try { ini.Save(VantaConfig.FilePath); } catch { }

        Apply();
    }

    /// <summary>Applies the stored look to the app resources and the main window.</summary>
    public static void Apply()
    {
        var (dark, light) = Palette(Accent);
        try { ApplyAccent(dark, light); } catch { }

        var window = App.Window;
        if (window?.Content is FrameworkElement root)
        {
            var requested = Mode switch
            {
                AppThemeMode.Dark => ElementTheme.Dark,
                AppThemeMode.Light => ElementTheme.Light,
                _ => ElementTheme.Default,
            };
            // Flipping the theme makes every {ThemeResource} look itself up again, so the new accent shows everywhere.
            root.RequestedTheme = root.ActualTheme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
            root.RequestedTheme = requested;

            try { ApplyBackdrop(window); } catch { }
            UpdateForActualTheme();
        }
        Changed?.Invoke();
    }

    /// <summary>The accent as it shows in the given theme.</summary>
    public static Color AccentFor(ElementTheme theme)
    {
        var (dark, light) = Palette(Accent);
        return theme == ElementTheme.Light ? light : dark;
    }

    /// <summary>Colour for a preset swatch or the custom swatch, as the user picked it.</summary>
    public static Color PreviewFor(string accent, ElementTheme theme)
    {
        var (dark, light) = Palette(accent);
        return theme == ElementTheme.Light ? light : dark;
    }

    public static bool IsHex(string s) =>
        s.Length == 7 && s[0] == '#' && uint.TryParse(s.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _);

    public static Color FromRgb(uint rgb) => Color.FromArgb(0xFF, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    public static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    /// <summary>The accent for dark and for light backgrounds. A custom colour is lightened or darkened until it reads well.</summary>
    private static (Color Dark, Color Light) Palette(string accent)
    {
        if (IsHex(accent))
        {
            var c = FromRgb(uint.Parse(accent.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            Color d = c, l = c;
            for (int i = 1; i <= 10 && Contrast(d, Gray(0x20)) < 4.5; i++) d = Blend(c, Colors.White, i * 0.08);
            for (int i = 1; i <= 10 && Contrast(l, Gray(0xF3)) < 3.5; i++) l = Blend(c, Colors.Black, i * 0.08);
            return (d, l);
        }
        foreach (var p in Presets)
            if (p.Id == accent) return (FromRgb(p.Dark), FromRgb(p.Light));
        return (FromRgb(Presets[0].Dark), FromRgb(Presets[0].Light));
    }

    // ---- resources -------------------------------------------------------

    private static void ApplyAccent(Color dark, Color light)
    {
        var res = Application.Current.Resources;

        // The Windows accent ramp; anything created from here on picks these up.
        res["SystemAccentColor"] = Blend(light, dark, 0.5);
        res["SystemAccentColorLight1"] = Blend(dark, Colors.Black, 0.15);
        res["SystemAccentColorLight2"] = dark;
        res["SystemAccentColorLight3"] = Blend(dark, Colors.White, 0.3);
        res["SystemAccentColorDark1"] = light;
        res["SystemAccentColorDark2"] = Blend(light, Colors.Black, 0.2);
        res["SystemAccentColorDark3"] = Blend(light, Colors.Black, 0.35);

        // The brushes controls already hold: change their colour in place so they update immediately.
        Walk(res, null, dark, light, 0);
    }

    private static readonly string[] ThemeKeys = { "Default", "Dark", "Light" };

    private static void Walk(ResourceDictionary d, string? theme, Color dark, Color light, int depth)
    {
        if (depth > 6) return;
        if (theme is not null) Paint(d, theme == "Light", dark, light);
        foreach (var key in ThemeKeys)
            if (d.ThemeDictionaries.TryGetValue(key, out var td) && td is ResourceDictionary rd)
                Walk(rd, key, dark, light, depth + 1);
        foreach (var m in d.MergedDictionaries)
            Walk(m, theme, dark, light, depth + 1);
    }

    private static void Paint(ResourceDictionary d, bool isLight, Color dark, Color light)
    {
        var c = isLight ? light : dark;
        SetBrush(d, "AccentFillColorDefaultBrush", c);
        SetBrush(d, "AccentFillColorSecondaryBrush", c);
        SetBrush(d, "AccentFillColorTertiaryBrush", c);
        SetBrush(d, "AccentFillColorSelectedTextBackgroundBrush", Blend(light, dark, 0.5));
        SetBrush(d, "AccentTextFillColorPrimaryBrush", isLight ? Blend(light, Colors.Black, 0.2) : Blend(dark, Colors.White, 0.3));
        SetBrush(d, "AccentTextFillColorSecondaryBrush", isLight ? Blend(light, Colors.Black, 0.35) : Blend(dark, Colors.White, 0.3));
        SetBrush(d, "AccentTextFillColorTertiaryBrush", c);
        SetBrush(d, "SystemFillColorAttentionBrush", c);
        SetBrush(d, "TextOnAccentFillColorPrimaryBrush", TextOn(c));
        SetBrush(d, "TextOnAccentFillColorSecondaryBrush", TextOn(c));

        // Vanta's own brushes (Controls/Styles.xaml).
        if (d.ContainsKey("VantaAccent")) d["VantaAccent"] = c;
        SetBrush(d, "VantaAccentBrush", c);
        SetBrush(d, "VantaSoftBrush", Color.FromArgb(isLight ? (byte)0x14 : (byte)0x1A, c.R, c.G, c.B));
    }

    private static void SetBrush(ResourceDictionary d, string key, Color c)
    {
        if (!d.ContainsKey(key)) return;
        if (d[key] is SolidColorBrush b) b.Color = c;
    }

    // ---- window ----------------------------------------------------------

    private static void ApplyBackdrop(Window window)
    {
        var want = Backdrop;
        switch (want)
        {
            case BackdropStyle.Mica when MicaController.IsSupported():
                if (window.SystemBackdrop is not MicaBackdrop { Kind: MicaKind.Base })
                    window.SystemBackdrop = new MicaBackdrop { Kind = MicaKind.Base };
                break;
            case BackdropStyle.MicaAlt when MicaController.IsSupported():
                if (window.SystemBackdrop is not MicaBackdrop { Kind: MicaKind.BaseAlt })
                    window.SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
                break;
            case BackdropStyle.Solid:
                window.SystemBackdrop = null;
                break;
            default:
                if (window.SystemBackdrop is not DesktopAcrylicBackdrop)
                    window.SystemBackdrop = new DesktopAcrylicBackdrop();
                break;
        }
    }

    /// <summary>
    /// Things that follow the window's actual light/dark theme but aren't theme resources:
    /// the caption button glyphs and the Solid background. Also called when Windows switches theme.
    /// </summary>
    public static void UpdateForActualTheme()
    {
        try
        {
            if (App.Window?.Content is not Panel root) return;
            var theme = root.ActualTheme;
            CaptionButtons(App.Window, theme);
            if (Backdrop == BackdropStyle.Solid)
                root.Background = new SolidColorBrush(theme == ElementTheme.Light ? Gray(0xF3) : Gray(0x20));
            else
                root.ClearValue(Panel.BackgroundProperty);
        }
        catch { }
    }

    private static void CaptionButtons(Window window, ElementTheme theme)
    {
        var tb = window.AppWindow.TitleBar;
        bool light = theme == ElementTheme.Light;
        var fg = light ? Colors.Black : Colors.White;
        tb.ButtonBackgroundColor = Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = Colors.Transparent;
        tb.ButtonForegroundColor = fg;
        tb.ButtonHoverForegroundColor = fg;
        tb.ButtonPressedForegroundColor = fg;
        tb.ButtonInactiveForegroundColor = light ? Gray(0x90) : Gray(0x80);
        tb.ButtonHoverBackgroundColor = light ? Color.FromArgb(0x10, 0, 0, 0) : Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF);
        tb.ButtonPressedBackgroundColor = light ? Color.FromArgb(0x0A, 0, 0, 0) : Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF);
    }

    // ---- colour maths ----------------------------------------------------

    private static Color Gray(byte v) => Color.FromArgb(0xFF, v, v, v);

    private static Color Blend(Color a, Color b, double t) => Color.FromArgb(0xFF,
        (byte)Math.Round(a.R + (b.R - a.R) * t),
        (byte)Math.Round(a.G + (b.G - a.G) * t),
        (byte)Math.Round(a.B + (b.B - a.B) * t));

    private static double Lum(Color c)
    {
        static double Ch(byte v)
        {
            var x = v / 255.0;
            return x <= 0.03928 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Ch(c.R) + 0.7152 * Ch(c.G) + 0.0722 * Ch(c.B);
    }

    private static double Contrast(Color a, Color b)
    {
        double x = Lum(a), y = Lum(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    /// <summary>Black or white, whichever reads better on this colour.</summary>
    private static Color TextOn(Color c) => Contrast(c, Colors.White) >= Contrast(c, Gray(0x11)) ? Colors.White : Colors.Black;
}
