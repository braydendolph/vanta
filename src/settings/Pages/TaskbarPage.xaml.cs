using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Vanta.Services;

namespace Vanta.Pages;

public sealed partial class TaskbarPage : Page
{
    private bool _loading = true; // until Load() has filled the controls
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly DispatcherTimer _dockTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };

    public TaskbarPage()
    {
        InitializeComponent();
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); SaveLooks(); };
        _dockTimer.Tick += (_, _) => { _dockTimer.Stop(); SaveDock(); };
        DesktopLook.Changed += LookChanged;
        MaximizedLook.Changed += LookChanged;
        StartLook.Changed += LookChanged;
        Loaded += (_, _) => Load();
        // Leaving the page within the save delay must not lose a change.
        Unloaded += (_, _) =>
        {
            if (_saveTimer.IsEnabled) { _saveTimer.Stop(); SaveLooks(); }
            if (_dockTimer.IsEnabled) { _dockTimer.Stop(); SaveDock(); }
        };
    }

    private void Load()
    {
        _loading = true;
        var cfg = VantaConfig.Load();
        EnabledSwitch.IsOn = cfg.TaskbarEnabled;
        DesktopLook.Value = cfg.Desktop;
        MaximizedLook.Value = cfg.Maximized;
        StartLook.Value = cfg.Start;
        StartStateSwitch.IsOn = cfg.StartState;
        BorderSwitch.IsOn = cfg.Border;
        DockSwitch.IsOn = cfg.DockHover;
        DockSizeSlider.Value = Math.Clamp(cfg.DockScale, 110, 140);

        AutoHideSwitch.IsOn = Safe(() => WindowsTweaks.AutoHide);
        AlignBox.SelectedIndex = Math.Clamp(Safe(() => WindowsTweaks.Alignment), 0, 1);
        SearchBox.SelectedIndex = Math.Clamp(Safe(() => WindowsTweaks.SearchMode), 0, 3);
        TaskViewSwitch.IsOn = Safe(() => WindowsTweaks.TaskView);
        WidgetsSwitch.IsOn = Safe(() => WindowsTweaks.Widgets);
        CombineBox.SelectedIndex = Math.Clamp(Safe(() => WindowsTweaks.Combine), 0, 2);
        AllDisplaysSwitch.IsOn = Safe(() => WindowsTweaks.AllDisplays);
        _loading = false;
        UpdateEnabled();
    }

    private void UpdateEnabled()
    {
        LooksPanel.Opacity = EnabledSwitch.IsOn ? 1 : 0.45;
        LooksPanel.IsHitTestVisible = EnabledSwitch.IsOn;
        StartLook.Visibility = StartStateSwitch.IsOn ? Visibility.Visible : Visibility.Collapsed;
        DockSizeCard.Visibility = DockSwitch.IsOn ? Visibility.Visible : Visibility.Collapsed;
        DockSizeText.Text = $"{DockSizeSlider.Value / 100.0:0.00}×";
    }

    private void LookChanged(object? sender, EventArgs e)
    {
        if (_loading) return;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void SaveLooks()
    {
        var cfg = VantaConfig.Load();
        cfg.Desktop = DesktopLook.Value;
        cfg.Maximized = MaximizedLook.Value;
        cfg.Start = StartLook.Value;
        cfg.Save();
    }

    private void EnabledSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        UpdateEnabled();
        if (_loading) return;
        var cfg = VantaConfig.Load();
        cfg.TaskbarEnabled = EnabledSwitch.IsOn;
        if (EnabledSwitch.IsOn) cfg.Paused = false;
        cfg.Save();
    }

    private void StartStateSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        UpdateEnabled();
        if (_loading) return;
        var cfg = VantaConfig.Load();
        cfg.StartState = StartStateSwitch.IsOn;
        cfg.Save();
    }

    private void BorderSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var cfg = VantaConfig.Load();
        cfg.Border = BorderSwitch.IsOn;
        cfg.Save();
    }

    private void DockSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        UpdateEnabled();
        if (_loading) return;
        SaveDock();
    }

    private void DockSizeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (DockSizeText is not null) DockSizeText.Text = $"{DockSizeSlider.Value / 100.0:0.00}×";
        if (_loading) return;
        _dockTimer.Stop();
        _dockTimer.Start();
    }

    private void SaveDock()
    {
        var cfg = VantaConfig.Load();
        cfg.DockHover = DockSwitch.IsOn;
        cfg.DockScale = (int)Math.Round(DockSizeSlider.Value);
        cfg.Save();
    }

    // ---- Windows' own settings ----

    private void Apply(Action change, string what)
    {
        if (_loading) return;
        try
        {
            change();
            Notice.IsOpen = false;
        }
        catch (UnauthorizedAccessException)
        {
            Show($"Windows doesn't let apps change \"{what}\" on this version. Use More in Windows Settings below.");
        }
        catch (Exception ex)
        {
            Show($"Couldn't change \"{what}\": {ex.Message}");
        }
    }

    private void Show(string message)
    {
        Notice.Severity = InfoBarSeverity.Warning;
        Notice.Message = message;
        Notice.IsOpen = true;
    }

    private static T Safe<T>(Func<T> read)
    {
        try { return read(); } catch { return default!; }
    }

    private void AutoHideSwitch_Toggled(object sender, RoutedEventArgs e) =>
        Apply(() => WindowsTweaks.AutoHide = AutoHideSwitch.IsOn, "Automatically hide the taskbar");

    private void AlignBox_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        Apply(() => WindowsTweaks.Alignment = AlignBox.SelectedIndex, "Alignment");

    private void SearchBox_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        Apply(() => WindowsTweaks.SearchMode = SearchBox.SelectedIndex, "Search");

    private void TaskViewSwitch_Toggled(object sender, RoutedEventArgs e) =>
        Apply(() => WindowsTweaks.TaskView = TaskViewSwitch.IsOn, "Task view");

    private void WidgetsSwitch_Toggled(object sender, RoutedEventArgs e) =>
        Apply(() => WindowsTweaks.Widgets = WidgetsSwitch.IsOn, "Widgets");

    private void CombineBox_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        Apply(() => WindowsTweaks.Combine = CombineBox.SelectedIndex, "Combine taskbar buttons");

    private void AllDisplaysSwitch_Toggled(object sender, RoutedEventArgs e) =>
        Apply(() => WindowsTweaks.AllDisplays = AllDisplaysSwitch.IsOn, "Show taskbar on all displays");

    private void MoreSettings_Click(object sender, RoutedEventArgs e) =>
        WindowsTweaks.OpenSettingsPage("ms-settings:taskbar");
}
