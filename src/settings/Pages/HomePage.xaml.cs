using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Vanta.Services;
using Windows.UI;

namespace Vanta.Pages;

public sealed partial class HomePage : Page
{
    private VantaConfig _cfg = new();
    private bool _loading = true; // until Load() has filled the controls
    private bool _refreshing;
    private int _edits; // bumped by every switch click, so a refresh started earlier doesn't undo it
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private static BitmapImage? _wallpaper;

    public HomePage()
    {
        InitializeComponent();
        Loaded += (_, _) => { Load(); _timer.Start(); LoadWallpaper(); };
        Unloaded += (_, _) => _timer.Stop();
        _timer.Tick += (_, _) => RefreshStatus();
        ActualThemeChanged += (_, _) => RefreshStatus();
    }

    private void Load()
    {
        _loading = true;
        _cfg = VantaConfig.Load();
        TaskbarSwitch.IsOn = _cfg.TaskbarEnabled;
        DockSwitch.IsOn = _cfg.DockHover;
        IconsSwitch.IsOn = _cfg.Icons != IconMode.Show;
        _loading = false;
        UpdateTexts();
        RefreshStatus();
    }

    /// <summary>Engine state is read off the UI thread (process lookups take a few ms), then shown.</summary>
    private async void RefreshStatus()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            int edits = _edits;
            var (mem, cfg) = await Task.Run(() => (Engine.MemoryMB(), VantaConfig.Load()));
            if (edits != _edits) return;
            _cfg = cfg;
            bool running = mem.HasValue;

            var dot = !running ? Color.FromArgb(0xFF, 0xE0, 0x5A, 0x5A)
                    : _cfg.Paused ? Color.FromArgb(0xFF, 0xE8, 0xB3, 0x3A)
                    : AppTheme.AccentFor(ActualTheme);
            StatusDot.Fill = new SolidColorBrush(dot);
            StatusGlow.Fill = new SolidColorBrush(dot);
            StatusText.Text = !running ? "Not running" : _cfg.Paused ? "Paused" : "Running";
            PauseButton.Content = !running ? "Start" : _cfg.Paused ? "Resume" : "Pause";

            if (!_loading)
            {
                _loading = true; // reflect changes made elsewhere (tray, other pages) without re-saving
                TaskbarSwitch.IsOn = _cfg.TaskbarEnabled;
                DockSwitch.IsOn = _cfg.DockHover;
                IconsSwitch.IsOn = _cfg.Icons != IconMode.Show;
                _loading = false;
            }
            UpdateTexts();

            FooterText.Text = running
                ? $"The background engine is using {mem:0.0} MB of memory. This window uses none once it's closed."
                : "The background engine isn't running. Press Start to turn Vanta on.";
        }
        finally { _refreshing = false; }
    }

    private void UpdateTexts()
    {
        TaskbarHint.Text = _cfg.TaskbarEnabled ? LookName(_cfg.Desktop.Mode) + " over the desktop" : "Windows' own look";
        DockHint.Text = _cfg.DockHover ? $"Icons grow to {_cfg.DockScale / 100.0:0.0#}×" : "Icons grow under the pointer";
        IconsHint.Text = _cfg.Icons switch
        {
            IconMode.Peek => "Peek: double-click to see",
            IconMode.QuickHide => "Hidden, files stay put",
            _ => "Shown",
        };
        UpdatePreview();
    }

    private static string LookName(LookMode m) => m switch
    {
        LookMode.Clear => "Clear",
        LookMode.Glass => "Glass",
        LookMode.Blur => "Blur",
        _ => "Tint",
    };

    // ---- live preview -------------------------------------------------------

    private void UpdatePreview()
    {
        var look = _cfg.TaskbarEnabled && !_cfg.Paused ? _cfg.Desktop : null;
        PreviewCaption.Text = look is null
            ? "Taskbar: Windows default"
            : $"Taskbar over the desktop: {LookName(look.Mode)}";

        byte a = (byte)(look?.Argb >> 24 ?? 0), r = (byte)(look?.Argb >> 16 ?? 0), g = (byte)(look?.Argb >> 8 ?? 0), b = (byte)(look?.Argb ?? 0);
        MiniBlur.Visibility = Visibility.Collapsed;
        switch (look?.Mode)
        {
            case null: // Windows' own: dark acrylic
                MiniBlur.Visibility = Visibility.Visible;
                MiniAcrylic.TintColor = Color.FromArgb(0xFF, 0x1C, 0x1C, 0x1C);
                MiniAcrylic.TintOpacity = 0.75;
                MiniTint.Background = null;
                break;
            case LookMode.Clear:
                MiniTint.Background = null;
                break;
            case LookMode.Glass:
                MiniBlur.Visibility = Visibility.Visible;
                MiniAcrylic.TintColor = Colors.White;
                MiniAcrylic.TintOpacity = 0.02;
                MiniTint.Background = new SolidColorBrush(Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF));
                break;
            case LookMode.Blur:
                MiniBlur.Visibility = Visibility.Visible;
                MiniAcrylic.TintColor = Color.FromArgb(0xFF, r, g, b);
                MiniAcrylic.TintOpacity = Math.Max(0.05, a / 255.0);
                MiniTint.Background = null;
                break;
            default: // Tint
                MiniTint.Background = new SolidColorBrush(Color.FromArgb(a, r, g, b));
                break;
        }
        MiniBorder.Visibility = look is null || _cfg.Border ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Shows the current wallpaper behind the preview; decoded small, once, off the UI thread.</summary>
    private async void LoadWallpaper()
    {
        try
        {
            if (_wallpaper is null)
            {
                var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                                        "Microsoft", "Windows", "Themes", "TranscodedWallpaper");
                if (!File.Exists(path)) return;
                var bytes = await Task.Run(() => File.ReadAllBytes(path));
                using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                await stream.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(bytes));
                stream.Seek(0);
                var bmp = new BitmapImage { DecodePixelWidth = 900 };
                await bmp.SetSourceAsync(stream);
                _wallpaper = bmp;
            }
            WallpaperBrush.ImageSource = _wallpaper;
            WallpaperRect.Opacity = 1;
        }
        catch { /* the gradient stays */ }
    }

    // ---- actions ------------------------------------------------------------

    private async void PauseButton_Click(object sender, RoutedEventArgs e)
    {
        PauseButton.IsEnabled = false;
        try
        {
            bool running = await Task.Run(() => Engine.IsRunning);
            if (!running)
            {
                await Task.Run(Engine.EnsureRunning);
            }
            else
            {
                var cfg = VantaConfig.Load();
                cfg.Paused = !cfg.Paused;
                cfg.Save();
            }
            await Task.Delay(250);
        }
        finally { PauseButton.IsEnabled = true; }
        RefreshStatus();
    }

    private void TaskbarSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _edits++;
        var cfg = VantaConfig.Load();
        cfg.TaskbarEnabled = TaskbarSwitch.IsOn;
        if (TaskbarSwitch.IsOn) cfg.Paused = false;
        cfg.Save();
        _cfg = cfg;
        UpdateTexts();
    }

    private void DockSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _edits++;
        var cfg = VantaConfig.Load();
        cfg.DockHover = DockSwitch.IsOn;
        cfg.Save();
        _cfg = cfg;
        UpdateTexts();
    }

    private void IconsSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _edits++;
        var cfg = VantaConfig.Load();
        if (!IconsSwitch.IsOn) cfg.Icons = IconMode.Show;
        else if (cfg.Icons == IconMode.Show) cfg.Icons = IconMode.QuickHide;
        cfg.Save();
        _cfg = cfg;
        UpdateTexts();
    }

    private void Tile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag }) App.Window?.NavigateTo(tag);
    }
}
