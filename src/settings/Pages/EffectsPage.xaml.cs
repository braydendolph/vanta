using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Vanta.Services;

namespace Vanta.Pages;

public sealed partial class EffectsPage : Page
{
    private bool _loading = true;

    public EffectsPage()
    {
        InitializeComponent();
        Loaded += (_, _) => Load();
    }

    private void Load()
    {
        _loading = true;
        var cfg = VantaConfig.Load();
        SlideSwitch.IsOn = cfg.TaskbarSlide;
        CascadeSwitch.IsOn = cfg.PeekCascade;
        FollowSwitch.IsOn = cfg.EffectsFollowWindows;
        SpeedBox.SelectedIndex = cfg.TaskbarSlideMs <= 190 ? 0 : cfg.TaskbarSlideMs <= 320 ? 1 : 2;
        _loading = false;
        UpdateEnabled();
        UpdateNote();
    }

    /// <summary>Only when Windows' animations are off: say whether Vanta's effects still play.</summary>
    private void UpdateNote()
    {
        bool off = !WindowsAnimationsOn();
        WindowsOffNote.Visibility = off ? Visibility.Visible : Visibility.Collapsed;
        WindowsOffText.Text = FollowSwitch.IsOn
            ? "Animation effects are off in Windows, so these effects are skipped."
            : "Animation effects are off in Windows; Vanta's effects still play.";
    }

    private void FollowSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        UpdateNote();
        bool on = FollowSwitch.IsOn;
        Change(c => c.EffectsFollowWindows = on);
    }

    private void UpdateEnabled() => SpeedCard.Visibility = SlideSwitch.IsOn ? Visibility.Visible : Visibility.Collapsed;

    private void Change(Action<VantaConfig> edit)
    {
        if (_loading) return;
        var cfg = VantaConfig.Load();
        edit(cfg);
        cfg.Save();
    }

    private void SlideSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        UpdateEnabled();
        bool on = SlideSwitch.IsOn;
        Change(c => c.TaskbarSlide = on);
    }

    private void SpeedBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SpeedBox.SelectedItem is not ComboBoxItem { Tag: string tag } || !int.TryParse(tag, out var ms)) return;
        Change(c => c.TaskbarSlideMs = ms);
    }

    private void CascadeSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        bool on = CascadeSwitch.IsOn;
        Change(c => c.PeekCascade = on);
    }

    private void OpenVisualEffects_Click(object sender, RoutedEventArgs e) =>
        WindowsTweaks.OpenSettingsPage("ms-settings:easeofaccess-visualeffects");

    private static bool WindowsAnimationsOn()
    {
        bool on = true;
        try { SystemParametersInfo(0x1042 /* SPI_GETCLIENTAREAANIMATION */, 0, ref on, 0); } catch { }
        return on;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint action, uint param, ref bool value, uint winIni);
}
