using System;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Vanta.Services;

namespace Vanta.Controls;

/// <summary>Picks how the taskbar looks in one situation: clear, blur or tint, plus colour and strength.</summary>
public sealed partial class LookEditor : UserControl
{
    private static readonly (string Name, uint Rgb)[] Palette =
    {
        ("Black", 0x000000),
        ("Graphite", 0x101418),
        ("Navy", 0x0B1A33),
        ("Sea green", 0x0E5A48),
        ("Slate", 0x3A4552),
        ("White", 0xFFFFFF),
    };

    private const double MaxAlpha = 204; // 80 %
    private static readonly SolidColorBrush NoRing = new(Colors.Transparent);
    private bool _loading;
    private uint _rgb;
    private readonly Button[] _swatches = new Button[Palette.Length];

    public event EventHandler? Changed;

    public LookEditor()
    {
        InitializeComponent();
        ActualThemeChanged += (_, _) => Refresh();
        for (int i = 0; i < Palette.Length; i++)
        {
            var (name, rgb) = Palette[i];
            var b = new Button
            {
                Style = (Style)Application.Current.Resources["ColorSwatch"],
                Background = new SolidColorBrush(ToColor(0xFF000000 | rgb)),
                Tag = rgb,
            };
            ToolTipService.SetToolTip(b, name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, name);
            b.Click += Swatch_Click;
            _swatches[i] = b;
            Swatches.Children.Add(b);
        }
    }

    public string Header { get => HeaderView.Text; set => HeaderView.Text = value; }
    public string Description { get => DescriptionView.Text; set => DescriptionView.Text = value; }
    public string Glyph { get => IconView.Glyph; set => IconView.Glyph = value; }

    public Look Value
    {
        get
        {
            var tag = (ModeBox.SelectedItem as ComboBoxItem)?.Tag as string;
            var mode = tag switch
            {
                "Blur" => LookMode.Blur,
                "Tint" => LookMode.Tint,
                "Glass" => LookMode.Glass,
                _ => LookMode.Clear,
            };
            uint alpha = (uint)Math.Round(StrengthSlider.Value / 100.0 * MaxAlpha);
            return new Look(mode, (alpha << 24) | (_rgb & 0xFFFFFF));
        }
        set
        {
            _loading = true;
            ModeBox.SelectedIndex = value.Mode switch { LookMode.Glass => 1, LookMode.Blur => 2, LookMode.Tint => 3, _ => 0 };
            _rgb = value.Argb & 0xFFFFFF;
            StrengthSlider.Value = Math.Round(((value.Argb >> 24) & 0xFF) / MaxAlpha * 100.0);
            _loading = false;
            Refresh();
        }
    }

    private void Refresh()
    {
        bool clear = ModeBox.SelectedIndex <= 1; // Clear and Glass have no colour options
        TintRow.Visibility = clear ? Visibility.Collapsed : Visibility.Visible;
        StrengthText.Text = $"{StrengthSlider.Value:0}%";
        var ring = new SolidColorBrush(ActualTheme == ElementTheme.Light ? ColorHelper.FromArgb(0xE6, 0, 0, 0) : Colors.White);
        foreach (var b in _swatches)
        {
            if (b is null) continue;
            bool on = (uint)b.Tag == _rgb;
            b.BorderBrush = on ? ring : NoRing;
        }
    }

    private void Raise()
    {
        Refresh();
        if (!_loading) Changed?.Invoke(this, EventArgs.Empty);
    }

    private void ModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Switching to Blur or Tint with no tint yet would look like nothing changed: start from a
        // visible default (Blur 20 %, Tint 50 %) the user can then adjust.
        if (!_loading && ModeBox.SelectedIndex >= 2 && StrengthSlider.Value < 1)
        {
            _loading = true;
            if (_rgb == 0 && ModeBox.SelectedIndex == 3) _rgb = 0x101418;
            StrengthSlider.Value = ModeBox.SelectedIndex == 2 ? 20 : 50;
            _loading = false;
        }
        Raise();
    }
    private void StrengthSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e) => Raise();

    private void Swatch_Click(object sender, RoutedEventArgs e)
    {
        _rgb = (uint)((Button)sender).Tag;
        Raise();
    }

    private static Windows.UI.Color ToColor(uint argb) =>
        ColorHelper.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
}
