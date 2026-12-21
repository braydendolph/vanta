using System;
using System.IO;
using System.Linq;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Vanta.Pages;

namespace Vanta;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        // Window material, accent and light/dark come from AppTheme (Appearance page); Mica until then.
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        if (Content is FrameworkElement root) root.ActualThemeChanged += (_, _) => Vanta.Services.AppTheme.UpdateForActualTheme();
        SetTitleBar(AppTitleBar);

        var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "Vanta.ico");
        if (File.Exists(icon)) AppWindow.SetIcon(icon);

        // A comfortable size, centered on the screen the window opens on.
        double scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        if (scale <= 0) scale = 1.0;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int w = Math.Min((int)(1080 * scale), area.Width - 40), h = Math.Min((int)(760 * scale), area.Height - 40);
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));

        // Settings are written in the background; make sure the last one lands before the process ends.
        Closed += (_, _) => Vanta.Services.VantaConfig.WaitForWrites();

        Nav.SelectedItem = Nav.MenuItems[0];
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    /// <summary>Used by the home page tiles.</summary>
    public void NavigateTo(string tag)
    {
        var item = Nav.MenuItems.Concat(Nav.FooterMenuItems).OfType<NavigationViewItem>()
                      .FirstOrDefault(i => (string)i.Tag == tag);
        if (item is not null) Nav.SelectedItem = item;
    }

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem item) return;
        Type page = (string)item.Tag switch
        {
            "taskbar" => typeof(TaskbarPage),
            "desktop" => typeof(DesktopPage),
            "folders" => typeof(FoldersPage),
            "start" => typeof(StartMenuPage),
            "effects" => typeof(EffectsPage),
            "appearance" => typeof(AppearancePage),
            "behavior" => typeof(BehaviorPage),
            "about" => typeof(AboutPage),
            _ => typeof(HomePage),
        };
        if (ContentFrame.CurrentSourcePageType != page)
            ContentFrame.Navigate(page, null, new EntranceNavigationTransitionInfo());
    }
}
