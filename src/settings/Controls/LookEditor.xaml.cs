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
    private static readonly SolidColorBrush SelectedRing = new(ColorHelper.FromArgb(0xFF, 0x2F, 0xD3, 0x9A));
    private static readonly SolidColorBrush IdleRing = new(ColorHelper.FromArgb(0x55, 0x80, 0x80, 0x80));
    private bool _loading;
    private uint _rgb;
    private readonly Button[] _swatches = new Button[Palette.Length];

    public event EventHandler? Changed;

    public LookEditor()
    {
        InitializeComponent();
        for (int i = 0; i < Palette.Length; i++)
        {
            var (name, rgb) = Palette[i];
            var b = new Button
            {
                Style = (Style)Application.Current.Resources["Swatch"],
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
        foreach (var b in _swatches)
        {
            if (b is null) continue;
            bool on = (uint)b.Tag == _rgb;
            b.BorderBrush = on ? SelectedRing : IdleRing;
            b.BorderThickness = new Thickness(on ? 3 : 1);
        }
    }

    private void Raise()
    {
        Refresh();
        if (!_loading) Changed?.Invoke(this, EventArgs.Empty);
    }

    private void ModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => Raise();
    private void StrengthSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e) => Raise();

    private void Swatch_Click(object sender, RoutedEventArgs e)
    {
        _rgb = (uint)((Button)sender).Tag;
        Raise();
    }

    private static Windows.UI.Color ToColor(uint argb) =>
        ColorHelper.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
}
