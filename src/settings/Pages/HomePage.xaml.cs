using System;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Vanta.Services;

namespace Vanta.Pages;

public sealed partial class HomePage : Page
{
    private VantaConfig _cfg = VantaConfig.Load();
    private bool _loading = true; // until Load() has filled the controls
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };

    public HomePage()
    {
        InitializeComponent();
        Loaded += (_, _) => { Load(); _timer.Start(); };
        Unloaded += (_, _) => _timer.Stop();
        _timer.Tick += (_, _) => RefreshStatus();
    }

    private void Load()
    {
        _loading = true;
        _cfg = VantaConfig.Load();
        TaskbarSwitch.IsOn = _cfg.TaskbarEnabled;
        IconsSwitch.IsOn = _cfg.Icons != IconMode.Show;
        _loading = false;
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        _cfg = VantaConfig.Load();
        var mem = Engine.MemoryMB();
        bool running = mem.HasValue;

        StatusDot.Fill = new SolidColorBrush(!running ? Colors.IndianRed : _cfg.Paused ? Colors.Goldenrod : ColorHelper.FromArgb(255, 0x2F, 0xD3, 0x9A));
        StatusText.Text = !running ? "Not running" : _cfg.Paused ? "Paused" : "Running";
        PauseButton.Content = !running ? "Start" : _cfg.Paused ? "Resume" : "Pause";

        IconsHint.Text = _cfg.Icons switch
        {
            IconMode.Peek => "Peek is on: double-click the desktop or press the hotkey to see them.",
            IconMode.QuickHide => "Hidden. Your files stay right where they are.",
            _ => "Your files stay put. More options on the Desktop page.",
        };

        FooterText.Text = running
            ? $"Background engine is using {mem:0.0} MB of memory. This window uses none once it's closed."
            : "The background engine isn't running. Press Start to turn Vanta on.";
    }

    private void PauseButton_Click(object sender, RoutedEventArgs e)
    {
        if (!Engine.IsRunning)
        {
            Engine.EnsureRunning();
        }
        else
        {
            _cfg = VantaConfig.Load();
            _cfg.Paused = !_cfg.Paused;
            _cfg.Save();
        }
        RefreshStatus();
    }

    private void TaskbarSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _cfg = VantaConfig.Load();
        _cfg.TaskbarEnabled = TaskbarSwitch.IsOn;
        if (TaskbarSwitch.IsOn) _cfg.Paused = false;
        _cfg.Save();
        RefreshStatus();
    }

    private void IconsSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _cfg = VantaConfig.Load();
        if (!IconsSwitch.IsOn) _cfg.Icons = IconMode.Show;
        else if (_cfg.Icons == IconMode.Show) _cfg.Icons = IconMode.QuickHide;
        _cfg.Save();
        RefreshStatus();
    }

    private void Tile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag }) App.Window?.NavigateTo(tag);
    }
}
