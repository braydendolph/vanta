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

            MemoryText.Text = "…";
            var mem = await System.Threading.Tasks.Task.Run(Engine.MemoryMB);
            MemoryText.Text = mem.HasValue ? $"{mem:0.0} MB" : "Not running";
        };
    }
}
