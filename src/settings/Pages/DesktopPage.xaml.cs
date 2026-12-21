using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Vanta.Services;

namespace Vanta.Pages;

public sealed partial class DesktopPage : Page
{
    private bool _loading = true; // until Load() has filled the controls
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly DispatcherTimer _folderSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };

    private static readonly (string Name, uint Rgb)[] FolderPalette =
    {
        ("Graphite", 0x101418),
        ("Black", 0x000000),
        ("Navy", 0x0B1A33),
        ("Sea green", 0x0E5A48),
        ("Slate", 0x3A4552),
        ("White", 0xFFFFFF),
    };
    private uint _folderRgb = 0x101418;

    public DesktopPage()
    {
        InitializeComponent();
        for (char k = 'A'; k <= 'Z'; k++) KeyBox.Items.Add(k.ToString());
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); SavePeek(); };
        _folderSaveTimer.Tick += (_, _) => { _folderSaveTimer.Stop(); SaveFolders(); };
        foreach (var (name, rgb) in FolderPalette)
        {
            var b = new Button
            {
                Style = (Style)Application.Current.Resources["Swatch"],
                Background = new SolidColorBrush(ColorHelper.FromArgb(0xFF, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb)),
                Tag = rgb,
            };
            ToolTipService.SetToolTip(b, name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, name);
            b.Click += (_, _) => { _folderRgb = rgb; UpdateFolderPanel(); QueueFolderSave(); };
            FolderSwatches.Children.Add(b);
        }
        Loaded += (_, _) => Load();
        // Leaving the page within the save delay must not lose a change.
        Unloaded += (_, _) => { if (_saveTimer.IsEnabled) { _saveTimer.Stop(); SavePeek(); } };
    }

    private void Load()
    {
        _loading = true;
        var cfg = VantaConfig.Load();
        ModeButtons.SelectedIndex = (int)cfg.Icons;
        KeyBox.SelectedItem = ((char)cfg.PeekKey).ToString();
        if (KeyBox.SelectedIndex < 0) KeyBox.SelectedItem = "Z";
        DoubleClickSwitch.IsOn = cfg.PeekDoubleClick;
        StaySwitch.IsOn = cfg.PeekSeconds == 0;
        SecondsSlider.Value = cfg.PeekSeconds == 0 ? 10 : Math.Clamp(cfg.PeekSeconds, 3, 60);
        FolderGridSwitch.IsOn = cfg.FolderGrids;
        ColumnsSlider.Value = cfg.Folders.Columns;
        IconSizeSlider.Value = cfg.Folders.IconSize;
        BlurBox.SelectedIndex = cfg.Folders.Blur == FolderBlur.Light ? 1 : 0;
        _folderRgb = cfg.Folders.Tint & 0xFFFFFF;
        TintSlider.Value = Math.Round(((cfg.Folders.Tint >> 24) & 0xFF) / 255.0 * 100);
        _loading = false;
        UpdateFolderPanel();
        UpdatePeekPanel();
        LoadItems();
        UpdateStashInfo();
    }

    // ---- modes ----

    private void UpdatePeekPanel()
    {
        PeekPanel.Visibility = ModeButtons.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        SecondsText.Text = $"{SecondsSlider.Value:0} seconds";
        TimerCard.Visibility = StaySwitch.IsOn ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ModeButtons_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdatePeekPanel();
        if (_loading || ModeButtons.SelectedIndex < 0) return;
        var cfg = VantaConfig.Load();
        cfg.Icons = (IconMode)ModeButtons.SelectedIndex;
        cfg.Save();
    }

    private void SavePeek()
    {
        var cfg = VantaConfig.Load();
        if (KeyBox.SelectedItem is string key && key.Length == 1) cfg.PeekKey = key[0];
        cfg.PeekModifiers = 0x0001 | 0x0002; // Alt + Ctrl
        cfg.PeekDoubleClick = DoubleClickSwitch.IsOn;
        cfg.PeekSeconds = StaySwitch.IsOn ? 0 : (int)SecondsSlider.Value;
        cfg.Save();
    }

    private void StaySwitch_Toggled(object sender, RoutedEventArgs e)
    {
        UpdatePeekPanel();
        QueueSave();
    }

    private void QueueSave()
    {
        if (_loading) return;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void KeyBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => QueueSave();
    private void DoubleClickSwitch_Toggled(object sender, RoutedEventArgs e) => QueueSave();

    private void SecondsSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (SecondsText is not null) SecondsText.Text = $"{SecondsSlider.Value:0} seconds";
        TimerCard.Visibility = StaySwitch.IsOn ? Visibility.Collapsed : Visibility.Visible;
        QueueSave();
    }

    // ---- folders as app grids ----

    private void UpdateFolderPanel()
    {
        FolderLookPanel.Visibility = FolderGridSwitch.IsOn ? Visibility.Visible : Visibility.Collapsed;
        ColumnsText.Text = $"{ColumnsSlider.Value:0} icons";
        IconSizeText.Text = $"{IconSizeSlider.Value:0} px";
        TintText.Text = $"{TintSlider.Value:0}%";
        foreach (var child in FolderSwatches.Children)
        {
            if (child is not Button { Tag: uint rgb } b) continue;
            bool on = rgb == _folderRgb;
            b.BorderBrush = on ? new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0x2F, 0xD3, 0x9A))
                               : new SolidColorBrush(ColorHelper.FromArgb(0x55, 0x80, 0x80, 0x80));
            b.BorderThickness = new Thickness(on ? 3 : 1);
        }
    }

    private void QueueFolderSave()
    {
        if (_loading) return;
        _folderSaveTimer.Stop();
        _folderSaveTimer.Start();
    }

    private void SaveFolders()
    {
        var cfg = VantaConfig.Load();
        cfg.FolderGrids = FolderGridSwitch.IsOn;
        cfg.Folders.Columns = (int)ColumnsSlider.Value;
        cfg.Folders.IconSize = (int)IconSizeSlider.Value;
        cfg.Folders.Blur = BlurBox.SelectedIndex == 1 ? FolderBlur.Light : FolderBlur.Frosted;
        uint alpha = (uint)Math.Round(TintSlider.Value / 100.0 * 255);
        cfg.Folders.Tint = (alpha << 24) | (_folderRgb & 0xFFFFFF);
        cfg.Save();
    }

    private void FolderSetting_Changed(object sender, RoutedEventArgs e)
    {
        if (TintText is null) return; // still building the page
        UpdateFolderPanel();
        QueueFolderSave();
    }

    private void FolderSlider_Changed(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e) =>
        FolderSetting_Changed(sender, e);

    private void TryFolder_Click(object sender, RoutedEventArgs e)
    {
        // Save first so the preview shows the current choices.
        _folderSaveTimer.Stop();
        SaveFolders();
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

    // ---- stash ----

    // Desktop scans and file moves run off the UI thread (OneDrive desktops can be slow).
    private async void UpdateStashInfo()
    {
        var (onDesktop, stashed, shared) = await System.Threading.Tasks.Task.Run(() =>
        {
            try { return (DesktopItems.List().Count, DesktopItems.StashCount(), DesktopItems.PublicCount()); }
            catch { return (0, 0, 0); }
        });
        var text = $"{onDesktop} item{(onDesktop == 1 ? "" : "s")} on your desktop · {stashed} in the stash";
        if (DesktopItems.IsInOneDrive) text += " · your Desktop is in OneDrive, so the stash sits beside it and keeps syncing";
        if (shared > 0) text += $" · {shared} shared shortcut{(shared == 1 ? "" : "s")} for all users stay put (Quick hide covers those)";
        StashInfo.Text = text;
        StashButton.IsEnabled = onDesktop > 0;
        RestoreButton.IsEnabled = stashed > 0;
    }

    private async void StashButton_Click(object sender, RoutedEventArgs e)
    {
        StashButton.IsEnabled = false;
        var (moved, failed) = await System.Threading.Tasks.Task.Run(DesktopItems.Stash);
        Report($"Stashed {moved} item{(moved == 1 ? "" : "s")}.", failed);
        LoadItems();
        UpdateStashInfo();
    }

    private async void RestoreButton_Click(object sender, RoutedEventArgs e)
    {
        RestoreButton.IsEnabled = false;
        var (restored, failed) = await System.Threading.Tasks.Task.Run(DesktopItems.Restore);
        Report($"Put back {restored} item{(restored == 1 ? "" : "s")}.", failed);
        LoadItems();
        UpdateStashInfo();
    }

    private void OpenStash_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(DesktopItems.StashDir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{DesktopItems.StashDir}\"") { UseShellExecute = true });
    }

    private void Report(string done, System.Collections.Generic.List<string> failed)
    {
        Notice.Severity = failed.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning;
        Notice.Message = failed.Count == 0 ? done : $"{done} Couldn't move (open in another app?): {string.Join(", ", failed.Take(5))}";
        Notice.IsOpen = true;
    }

    // ---- pick and hide ----

    private async void LoadItems()
    {
        var items = await System.Threading.Tasks.Task.Run(() =>
        {
            try { return DesktopItems.List(); }
            catch { return new System.Collections.Generic.List<DesktopItem>(); }
        });
        ItemsList.Items.Clear();
        ItemsEmpty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var item in items)
        {
            var row = new Grid { Padding = new Thickness(12, 6, 12, 6), ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icon = new FontIcon { Glyph = item.IsFolder ? "\uE8B7" : "\uE8A5", FontSize = 16, VerticalAlignment = VerticalAlignment.Center };
            var name = new TextBlock { Text = item.Name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            var toggle = new ToggleSwitch { IsOn = item.Hidden, OnContent = "Hidden", OffContent = "Shown", Tag = item.FullPath, MinWidth = 0 };
            toggle.Toggled += ItemToggled;

            Grid.SetColumn(name, 1);
            Grid.SetColumn(toggle, 2);
            row.Children.Add(icon);
            row.Children.Add(name);
            row.Children.Add(toggle);
            ItemsList.Items.Add(row);
        }
    }

    private void ItemToggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch { Tag: string path } t) return;
        try { DesktopItems.SetHidden(path, t.IsOn); }
        catch (Exception ex)
        {
            Notice.Severity = InfoBarSeverity.Warning;
            Notice.Message = $"Couldn't change that item: {ex.Message}";
            Notice.IsOpen = true;
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        LoadItems();
        UpdateStashInfo();
    }
}
