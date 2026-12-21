using System;
using System.Collections.Generic;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Vanta.Services;

namespace Vanta.Pages;

public sealed partial class AppearancePage : Page
{
    private bool _loading = true;
    private readonly List<(string Id, Button Button, Ellipse Fill, FontIcon Check)> _presets = new();

    public AppearancePage()
    {
        InitializeComponent();

        int at = 0;
        foreach (var p in AppTheme.Presets)
        {
            var fill = new Ellipse { Margin = new Thickness(2) };
            var check = new FontIcon { Glyph = "\uE73E", FontSize = 13, Visibility = Visibility.Collapsed };
            var grid = new Grid();
            grid.Children.Add(fill);
            grid.Children.Add(check);
            var b = new Button
            {
                Style = (Style)Application.Current.Resources["Swatch"],
                Width = 34, Height = 34, CornerRadius = new CornerRadius(17),
                Content = grid,
                Tag = p.Id,
            };
            ToolTipService.SetToolTip(b, p.Name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, p.Name);
            b.Click += Preset_Click;
            Swatches.Children.Insert(at++, b);
            _presets.Add((p.Id, b, fill, check));
        }

        Loaded += (_, _) => Load();
        ActualThemeChanged += (_, _) => Refresh();
        AppTheme.Changed += OnThemeChanged;
        Unloaded += (_, _) => AppTheme.Changed -= OnThemeChanged;
    }

    private void OnThemeChanged() => Refresh();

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
        var ringOn = new SolidColorBrush(theme == ElementTheme.Light ? Colors.Black : Colors.White);
        var ringOff = new SolidColorBrush(Windows.UI.Color.FromArgb(0x40, 0x80, 0x80, 0x80));

        string name = "Custom";
        foreach (var (id, button, fill, check) in _presets)
        {
            var color = AppTheme.PreviewFor(id, theme);
            fill.Fill = new SolidColorBrush(color);
            bool on = AppTheme.Accent == id;
            check.Foreground = new SolidColorBrush(TextOn(color));
            check.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            button.BorderBrush = on ? ringOn : ringOff;
            if (on) name = Array.Find(AppTheme.Presets, p => p.Id == id).Name;
        }

        bool custom = AppTheme.IsHex(AppTheme.Accent);
        CustomSwatch.BorderBrush = custom ? ringOn : ringOff;
        if (custom)
        {
            var c = AppTheme.PreviewFor(AppTheme.Accent, theme);
            CustomFill.Fill = new SolidColorBrush(c);
            CustomGlyph.Glyph = "\uE73E";
            CustomGlyph.Foreground = new SolidColorBrush(TextOn(c));
            name = $"Custom ({AppTheme.Accent})";
        }
        else
        {
            CustomFill.Fill = Rainbow();
            CustomGlyph.Glyph = "\uE70F";
            CustomGlyph.Foreground = new SolidColorBrush(Colors.White);
        }
        AccentName.Text = name;

        // Start the picker from the current colour.
        Picker.Color = custom && TryParse(AppTheme.Accent, out var picked) ? picked : AppTheme.AccentFor(theme);
    }

    private static Brush Rainbow()
    {
        var g = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(1, 1) };
        g.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0xFF, 0xFF, 0x5C, 0x8A), Offset = 0 });
        g.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xC6, 0x5C), Offset = 0.3 });
        g.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0xFF, 0x5C, 0xE6, 0xA0), Offset = 0.6 });
        g.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0xFF, 0x5C, 0x9D, 0xFF), Offset = 1 });
        return g;
    }

    private static bool TryParse(string hex, out Windows.UI.Color c)
    {
        c = default;
        if (!AppTheme.IsHex(hex)) return false;
        var v = Convert.ToUInt32(hex[1..], 16);
        c = AppTheme.FromRgb(v);
        return true;
    }

    private static Windows.UI.Color TextOn(Windows.UI.Color c)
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
