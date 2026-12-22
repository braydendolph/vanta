using System;
using System.Reflection;
using Microsoft.UI.Xaml.Controls;
using Vanta.Services;

namespace Vanta.Pages;

public sealed partial class AboutPage : Page
{
    public AboutPage()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            VersionText.Text = v is null ? "" : $"Version {v.Major}.{v.Minor}.{v.Build}";

            var os = Environment.OSVersion.Version;
            WindowsText.Text = $"{(os.Build >= 22000 ? "Windows 11" : "Windows 10")} · build {os.Build}";

            ShowUpdate(await Updater.Latest);

            MemoryText.Text = "…";
            var mem = await System.Threading.Tasks.Task.Run(Engine.MemoryMB);
            MemoryText.Text = mem.HasValue ? $"{mem:0.0} MB" : "Not running";
        };
    
    }

    private Updater.Release? _release;

    private void ShowUpdate(Updater.Release? r)
    {
        _release = r;
        if (r is null)
        {
            UpdateCard.Description = $"You're on the latest version ({Updater.Current}).";
            UpdateButton.Content = "Check for updates";
        }
        else
        {
            UpdateCard.Description = $"Version {r.Version} is ready. Vanta closes for a moment and opens again; your settings stay.";
            UpdateButton.Content = $"Install {r.Version}";
        }
    }

    private async void UpdateButton_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        UpdateButton.IsEnabled = false;
        UpdateRing.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
        UpdateRing.IsActive = true;
        try
        {
            if (_release is null)
            {
                UpdateCard.Description = "Checking for updates...";
                ShowUpdate(await Updater.CheckAsync());
            }
            else
            {
                var dq = DispatcherQueue;
                UpdateCard.Description = "Downloading the update...";
                await Updater.InstallAsync(_release, new Progress<double>(p =>
                    dq.TryEnqueue(() => UpdateCard.Description = $"Downloading the update... {p:P0}")));
                UpdateCard.Description = "Installing. Vanta will open again in a moment.";
                return;
            }
        }
        catch (Exception ex)
        {
            UpdateCard.Description = $"Couldn't update: {ex.Message}";
        }
        UpdateRing.IsActive = false;
        UpdateRing.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        UpdateButton.IsEnabled = true;
    }
}
