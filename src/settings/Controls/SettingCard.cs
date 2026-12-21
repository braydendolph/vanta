using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Vanta.Controls;

/// <summary>One row in a settings list: icon, title, description, and a control on the right.</summary>
/// <remarks>Its look comes from the implicit style in Controls/Styles.xaml.</remarks>
public sealed class SettingCard : ContentControl
{
    public static readonly DependencyProperty HeaderProperty =
        DependencyProperty.Register(nameof(Header), typeof(string), typeof(SettingCard), new PropertyMetadata(""));
    public string Header { get => (string)GetValue(HeaderProperty); set => SetValue(HeaderProperty, value); }

    public static readonly DependencyProperty DescriptionProperty =
        DependencyProperty.Register(nameof(Description), typeof(string), typeof(SettingCard),
            new PropertyMetadata("", (d, _) => ((SettingCard)d).UpdateDescription()));
    public string Description { get => (string)GetValue(DescriptionProperty); set => SetValue(DescriptionProperty, value); }

    public static readonly DependencyProperty GlyphProperty =
        DependencyProperty.Register(nameof(Glyph), typeof(string), typeof(SettingCard), new PropertyMetadata(""));
    public string Glyph { get => (string)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }

    private TextBlock? _description;

    public SettingCard()
    {
        // Hover feedback for the whole row (see the PointerOver state in Styles.xaml).
        PointerEntered += (_, _) => VisualStateManager.GoToState(this, "PointerOver", true);
        PointerExited += (_, _) => VisualStateManager.GoToState(this, "Normal", true);
        PointerCanceled += (_, _) => VisualStateManager.GoToState(this, "Normal", true);
    }

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _description = GetTemplateChild("DescriptionText") as TextBlock;
        UpdateDescription();
    }

    /// <summary>Rows without a description centre their title instead of leaving an empty line.</summary>
    private void UpdateDescription()
    {
        if (_description is not null)
            _description.Visibility = string.IsNullOrEmpty(Description) ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// A card whose control is a ToggleSwitch toggles when you click anywhere on the row,
    /// not only on the small switch itself (a click that drifted a few pixels on the switch
    /// counted as a drag and did nothing).
    /// </summary>
    private long _lastToggled;

    protected override void OnContentChanged(object oldContent, object newContent)
    {
        base.OnContentChanged(oldContent, newContent);
        if (oldContent is ToggleSwitch o) o.Toggled -= OnSwitchToggled;
        if (newContent is ToggleSwitch n) n.Toggled += OnSwitchToggled;
    }

    private void OnSwitchToggled(object sender, RoutedEventArgs e) => _lastToggled = Environment.TickCount64;

    protected override void OnTapped(TappedRoutedEventArgs e)
    {
        base.OnTapped(e);
        if (e.Handled || Content is not ToggleSwitch toggle || !toggle.IsEnabled || !IsEnabled) return;
        if (IsInside(e.OriginalSource as DependencyObject, toggle)) return; // the switch handles its own clicks
        // The switch's hit area is wider than what it draws, and it flips itself on release, which
        // comes before this tap: if it just toggled, or the tap is on/near it, leave it alone.
        if (Environment.TickCount64 - _lastToggled < 400) return;
        try
        {
            var p = e.GetPosition(toggle);
            if (p.X >= -12 && p.Y >= -12 && p.X <= toggle.ActualWidth + 12 && p.Y <= toggle.ActualHeight + 12) return;
        }
        catch { }
        toggle.IsOn = !toggle.IsOn;
        e.Handled = true;
    }

    private static bool IsInside(DependencyObject? node, DependencyObject container)
    {
        for (; node is not null; node = VisualTreeHelper.GetParent(node))
            if (ReferenceEquals(node, container)) return true;
        return false;
    }
}
