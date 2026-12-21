using System.ComponentModel;
using Microsoft.UI.Xaml.Media;

namespace Vanta.Launcher;

/// <summary>One tile in the Apps launcher or a folder popup.</summary>
public sealed class AppEntry : INotifyPropertyChanged
{
    public AppEntry(string name, string target, bool viaAppsFolder)
    {
        Name = name;
        Target = target;
        ViaAppsFolder = viaAppsFolder;
    }

    public string Name { get; }

    /// <summary>A file path, or a shell:AppsFolder parsing name when <see cref="ViaAppsFolder"/>.</summary>
    public string Target { get; }
    public bool ViaAppsFolder { get; }

    public string ShellPath => ViaAppsFolder ? @"shell:AppsFolder\" + Target : Target;

    private ImageSource? _icon;
    public ImageSource? Icon
    {
        get => _icon;
        set { _icon = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon))); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
