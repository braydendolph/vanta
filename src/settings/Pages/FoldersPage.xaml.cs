using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Vanta.Services;

namespace Vanta.Pages;

/// <summary>Desktop folders: on/off, the folder icon style (B/A/C), the window look, renaming.</summary>
public sealed partial class FoldersPage : Page
{
    private bool _loading = true;

    public FoldersPage()
    {
        InitializeComponent();
        Loaded += (_, _) => Load();
    }

    private void Load()
    {
        _loading = true;
        var cfg = VantaConfig.Load();
        EnabledSwitch.IsOn = cfg.FolderGrids;
        RenameSwitch.IsOn = cfg.FolderRename;
        ButtonsSwitch.IsOn = cfg.FolderButtons;
        _loading = false;
        Refresh(cfg);
    }

    private void Refresh(VantaConfig cfg)
    {
        Options.Opacity = cfg.FolderGrids ? 1 : 0.45;
        Options.IsHitTestVisible = cfg.FolderGrids;
        Mark(StyleB, cfg.FolderStyle == FolderStyle.Glass);
        Mark(StyleA, cfg.FolderStyle == FolderStyle.Mac);
        Mark(StyleC, cfg.FolderStyle == FolderStyle.Windows);
        Mark(LookClear, cfg.FolderLook == WindowLook.Clear);
        Mark(LookGlass, cfg.FolderLook == WindowLook.Glass);
        Mark(LookBlur, cfg.FolderLook == WindowLook.Blur);
    }

    private static void Mark(Button b, bool on)
    {
        b.BorderThickness = new Thickness(on ? 2 : 1);
        b.BorderBrush = on
            ? Find("VantaAccentBrush", Windows.UI.Color.FromArgb(0xFF, 0x2F, 0xD3, 0x9A))
            : Find("CardStrokeColorDefaultBrush", Windows.UI.Color.FromArgb(0x30, 0x80, 0x80, 0x80));
    }

    private static Brush Find(string key, Windows.UI.Color fallback) =>
        Application.Current.Resources.TryGetValue(key, out var v) && v is Brush b ? b : new SolidColorBrush(fallback);

    // The engine sees the change, and re-styles the desktop folders in the background.
    private void Change(Action<VantaConfig> edit)
    {
        if (_loading) return;
        var cfg = VantaConfig.Load();
        edit(cfg);
        cfg.Save();
        Refresh(cfg);
    }

    private void EnabledSwitch_Toggled(object sender, RoutedEventArgs e) => Change(c => c.FolderGrids = EnabledSwitch.IsOn);
    private void RenameSwitch_Toggled(object sender, RoutedEventArgs e) => Change(c => c.FolderRename = RenameSwitch.IsOn);
    private void ButtonsSwitch_Toggled(object sender, RoutedEventArgs e) => Change(c => c.FolderButtons = ButtonsSwitch.IsOn);

    private void Style_Click(object sender, RoutedEventArgs e) => Change(c => c.FolderStyle = ((Button)sender).Tag switch
    {
        "a" => FolderStyle.Mac,
        "c" => FolderStyle.Windows,
        _ => FolderStyle.Glass,
    });

    private void Look_Click(object sender, RoutedEventArgs e) => Change(c => c.FolderLook = ((Button)sender).Tag switch
    {
        "glass" => WindowLook.Glass,
        "blur" => WindowLook.Blur,
        _ => WindowLook.Clear,
    });

    private void Preview_Click(object sender, RoutedEventArgs e)
    {
        var folder = Directory.Exists(DesktopItems.DesktopDir)
            ? new DirectoryInfo(DesktopItems.DesktopDir).EnumerateDirectories()
                  .FirstOrDefault(d => (d.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0)?.FullName
            : null;
        folder ??= DesktopItems.DesktopDir;
        try
        {
            Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Vanta.exe"))
            {
                UseShellExecute = false,
                ArgumentList = { "--folder", folder },
                WorkingDirectory = AppContext.BaseDirectory,
            })?.Dispose();
        }
        catch { }
    }
}
