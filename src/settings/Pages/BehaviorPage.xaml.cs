using System.Diagnostics;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Vanta.Services;

namespace Vanta.Pages;

public sealed partial class BehaviorPage : Page
{
    private bool _loading = true; // until Load() has filled the controls

    public BehaviorPage()
    {
        InitializeComponent();
        Loaded += (_, _) => Load();
    }

    private void Load()
    {
        _loading = true;
        var cfg = VantaConfig.Load();
        StartupSwitch.IsOn = cfg.StartWithWindows;
        TraySwitch.IsOn = cfg.TrayIcon;
        PauseSwitch.IsOn = cfg.Paused;
        _loading = false;
        UpdateEngine();
    }

    private void UpdateEngine()
    {
        var mem = Engine.MemoryMB();
        EngineCard.Description = mem.HasValue ? $"Running, using {mem:0.0} MB of memory." : "Not running.";
        QuitButton.IsEnabled = mem.HasValue;
    }

    private void Change(System.Action<VantaConfig> edit)
    {
        if (_loading) return;
        var cfg = VantaConfig.Load();
        edit(cfg);
        cfg.Save();
    }

    private void StartupSwitch_Toggled(object sender, RoutedEventArgs e) => Change(c => c.StartWithWindows = StartupSwitch.IsOn);
    private void TraySwitch_Toggled(object sender, RoutedEventArgs e) => Change(c => c.TrayIcon = TraySwitch.IsOn);
    private void PauseSwitch_Toggled(object sender, RoutedEventArgs e) => Change(c => c.Paused = PauseSwitch.IsOn);

    private void Restart_Click(object sender, RoutedEventArgs e)
    {
        Engine.Restart();
        UpdateEngine();
        Say(InfoBarSeverity.Success, "Engine restarted.");
    }

    private void Quit_Click(object sender, RoutedEventArgs e)
    {
        Engine.Quit();
        UpdateEngine();
        Say(InfoBarSeverity.Informational, "Engine stopped. The taskbar and desktop are back to normal. Restart it any time from here.");
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(VantaConfig.Folder);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{VantaConfig.Folder}\"") { UseShellExecute = true });
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        VantaConfig.ResetToDefaults();
        AppTheme.Load();
        AppTheme.Apply();
        Load();
        Say(InfoBarSeverity.Success, "All settings are back to their defaults.");
    }

    private void Say(InfoBarSeverity severity, string message)
    {
        Notice.Severity = severity;
        Notice.Message = message;
        Notice.IsOpen = true;
    }
}
