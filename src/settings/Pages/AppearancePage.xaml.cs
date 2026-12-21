using System;
using System.Collections.Generic;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Vanta.Services;
using Windows.UI;

namespace Vanta.Pages;

public sealed partial class AppearancePage : Page
{
    private bool _loading = true;
    private readonly List<(string Id, Button Button)> _presets = new();
    private static readonly SolidColorBrush NoRing = new(Colors.Transparent);

    public AppearancePage()
    {
        InitializeComponent();

        int at = 0;
        foreach (var p in AppTheme.Presets)
        {
            var b = new Button { Style = (Style)Application.Current.Resources["ColorSwatch"], Tag = p.Id };
            ToolTipService.SetToolTip(b, p.Name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, p.Name);
            b.Click += Preset_Click;
            Swatches.Children.Insert(at++, b);
            _presets.Add((p.Id, b));
        }

        Loaded += (_, _) => { AppTheme.Changed += Refresh; Load(); };
        Unloaded += (_, _) => AppTheme.Changed -= Refresh;
        ActualThemeChanged += (_, _) => Refresh();
    }

    private void Load()
    {
        _loading = true;
        ThemeBox.SelectedIndex = (int)AppTheme.Mode;
        BackdropBox.SelectedIndex = (int)AppTheme.Backdrop;
        _loading = false;
        Refresh();
    }

    private void Refresh()
    {
        var theme = ActualTheme;
        var ring = new SolidColorBrush(theme == ElementTheme.Light ? Color.FromArgb(0xE6, 0, 0, 0) : Colors.White);

        string name = "Custom";
        foreach (var (id, button) in _presets)
        {
            button.Background = new SolidColorBrush(AppTheme.PreviewFor(id, theme));
            bool on = AppTheme.Accent == id;
            button.BorderBrush = on ? ring : NoRing;
            if (on) name = Array.Find(AppTheme.Presets, p => p.Id == id).Name;
        }

        bool custom = AppTheme.IsHex(AppTheme.Accent);
        CustomSwatch.BorderBrush = custom ? ring : NoRing;
        if (custom)
        {
            var c = AppTheme.PreviewFor(AppTheme.Accent, theme);
            CustomSwatch.Background = new SolidColorBrush(c);
            CustomGlyph.Glyph = "\uE70F"; // edit
            CustomGlyph.Foreground = new SolidColorBrush(TextOn(c));
            name = $"Custom · {AppTheme.Accent}";
        }
        else
        {
            CustomSwatch.Background = Rainbow();
            CustomGlyph.Glyph = "\uE710"; // add
            CustomGlyph.Foreground = new SolidColorBrush(Colors.White);
        }
        AccentName.Text = name;

        Picker.Color = custom && TryParse(AppTheme.Accent, out var picked) ? picked : AppTheme.AccentFor(theme);
    }

    private static Brush Rainbow()
    {
        var g = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(1, 1) };
        g.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xFF, 0xFF, 0x5C, 0x8A), Offset = 0 });
        g.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xFF, 0xFF, 0xB4, 0x54), Offset = 0.35 });
        g.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xFF, 0x2F, 0xD3, 0x9A), Offset = 0.65 });
        g.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xFF, 0x60, 0x9D, 0xFF), Offset = 1 });
        return g;
    }

    private static bool TryParse(string hex, out Color c)
    {
        c = default;
        if (!AppTheme.IsHex(hex)) return false;
        c = AppTheme.FromRgb(Convert.ToUInt32(hex[1..], 16));
        return true;
    }

    private static Color TextOn(Color c)
    {
        double l = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
        return l > 0.6 ? Colors.Black : Colors.White;
    }

    private void ThemeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ThemeBox.SelectedIndex < 0) return;
        AppTheme.Set(mode: (AppThemeMode)ThemeBox.SelectedIndex);
    }

    private void BackdropBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || BackdropBox.SelectedIndex < 0) return;
        AppTheme.Set(backdrop: (BackdropStyle)BackdropBox.SelectedIndex);
    }

    private void Preset_Click(object sender, RoutedEventArgs e) => AppTheme.Set(accent: (string)((Button)sender).Tag);

    private void CustomApply_Click(object sender, RoutedEventArgs e)
    {
        CustomFlyout.Hide();
        AppTheme.Set(accent: AppTheme.ToHex(Picker.Color));
    }

    private void CustomCancel_Click(object sender, RoutedEventArgs e) => CustomFlyout.Hide();

    private void Defaults_Click(object sender, RoutedEventArgs e)
    {
        AppTheme.Set(AppThemeMode.System, "vanta", BackdropStyle.Mica);
        Load();
    }
}
