using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Vanta.Services;

namespace Vanta.Pages;

public sealed partial class StartMenuPage : Page
{
    private bool _loading = true; // until Load() has filled the controls

    public StartMenuPage()
    {
        InitializeComponent();
        Loaded += (_, _) => Load();
    }

    private void Load()
    {
        _loading = true;
        // The redesigned Start menu (Windows 11 builds 26200 and newer) has no layout choice any more:
        // the value is ignored there, so don't offer it.
        bool newStart = Environment.OSVersion.Version.Build >= 26200;
        LayoutHeader.Visibility = LayoutCard.Visibility = newStart ? Visibility.Collapsed : Visibility.Visible;
        LayoutBox.SelectedIndex = Math.Clamp(Safe(() => WindowsTweaks.StartLayout), 0, 2);
        MostUsedSwitch.IsOn = Safe(() => WindowsTweaks.StartMostUsed);
        RecentSwitch.IsOn = Safe(() => WindowsTweaks.StartRecentFiles);
        TipsSwitch.IsOn = Safe(() => WindowsTweaks.StartTips);
        AccountSwitch.IsOn = Safe(() => WindowsTweaks.StartAccountNotices);
        TransparencySwitch.IsOn = Safe(() => WindowsTweaks.TransparencyEffects);
        AccentSwitch.IsOn = Safe(() => WindowsTweaks.AccentOnStartAndTaskbar);
        LauncherSwitch.IsOn = VantaConfig.Load().LauncherShortcut;
        _loading = false;
    }

    private static T Safe<T>(Func<T> read)
    {
        try { return read(); } catch { return default!; }
    }

    private void Apply(Action change, string what)
    {
        if (_loading) return;
        try
        {
            change();
            Notice.Severity = InfoBarSeverity.Informational;
            Notice.Message = "Saved. Press Restart below if Start doesn't show it yet.";
            Notice.IsOpen = true;
        }
        catch (Exception ex)
        {
            Notice.Severity = InfoBarSeverity.Warning;
            Notice.Message = ex is UnauthorizedAccessException
                ? $"Windows doesn't let apps change \"{what}\" on this version."
                : $"Couldn't change \"{what}\": {ex.Message}";
            Notice.IsOpen = true;
        }
    }

    private void LayoutBox_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        Apply(() => WindowsTweaks.StartLayout = LayoutBox.SelectedIndex, "Layout");

    private void MostUsedSwitch_Toggled(object sender, RoutedEventArgs e) =>
        Apply(() => WindowsTweaks.StartMostUsed = MostUsedSwitch.IsOn, "Most used apps");

    private void RecentSwitch_Toggled(object sender, RoutedEventArgs e) =>
        Apply(() => WindowsTweaks.StartRecentFiles = RecentSwitch.IsOn, "Recommended files");

    private void TipsSwitch_Toggled(object sender, RoutedEventArgs e) =>
        Apply(() => WindowsTweaks.StartTips = TipsSwitch.IsOn, "Tips, shortcuts and new apps");

    private void AccountSwitch_Toggled(object sender, RoutedEventArgs e) =>
        Apply(() => WindowsTweaks.StartAccountNotices = AccountSwitch.IsOn, "Account notifications");

    private void TransparencySwitch_Toggled(object sender, RoutedEventArgs e) =>
        Apply(() => WindowsTweaks.TransparencyEffects = TransparencySwitch.IsOn, "Transparency effects");

    private void AccentSwitch_Toggled(object sender, RoutedEventArgs e) =>
        Apply(() => WindowsTweaks.AccentOnStartAndTaskbar = AccentSwitch.IsOn, "Accent color");

    private void Folders_Click(object sender, RoutedEventArgs e) =>
        WindowsTweaks.OpenSettingsPage("ms-settings:personalization-start-folders");

    private void LauncherSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var cfg = VantaConfig.Load();
        cfg.LauncherShortcut = LauncherSwitch.IsOn;
        cfg.Save();
        bool on = cfg.LauncherShortcut;
        System.Threading.Tasks.Task.Run(() => Shortcuts.SyncLauncher(on));
        Notice.Severity = InfoBarSeverity.Informational;
        Notice.Message = on ? "Vanta Apps is in the Start menu. Right-click it there and pick Pin to taskbar."
                            : "Vanta Apps was removed from the Start menu.";
        Notice.IsOpen = true;
    }

    private void OpenLauncher_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                System.IO.Path.Combine(AppContext.BaseDirectory, "Vanta.exe"), "--launcher")
            { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory })?.Dispose();
        }
        catch { }
    }

    private void GoTaskbar_Click(object sender, RoutedEventArgs e) => App.Window?.NavigateTo("taskbar");

    private void RestartStart_Click(object sender, RoutedEventArgs e)
    {
        WindowsTweaks.RestartStart();
        Notice.Severity = InfoBarSeverity.Success;
        Notice.Message = "Start restarted.";
        Notice.IsOpen = true;
    }
}
