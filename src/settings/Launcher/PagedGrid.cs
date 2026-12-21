using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace Vanta.Launcher;

/// <summary>Fixed, Apple-like sizes for an icon grid.</summary>
internal sealed record GridMetrics(int Columns, int Rows, double CellWidth, double CellHeight, double IconSize, double LabelSize)
{
    /// <summary>Desktop folder (macOS Launchpad folder): up to 8 columns, 72 px icons, airy spacing.</summary>
    public static GridMetrics Folder(int columns, int rows) => new(columns, rows, 124, 122, 72, 13);

    /// <summary>Vanta Apps: 7 columns, the same 72 px icons and labels.</summary>
    public static GridMetrics Launcher(int rows) => new(7, rows, 132, 126, 72, 13);

    public int PerPage => Columns * Rows;
}

/// <summary>
/// A paged icon grid, Launchpad style: pages side by side, one shown at a time; the mouse
/// wheel, a two-finger swipe or the dots below switch pages with a slide. No scrollbars.
/// </summary>
internal sealed class PagedGrid : Grid
{
    private readonly StackPanel _strip = new() { Orientation = Orientation.Horizontal };
    private readonly StackPanel _dots;
    private readonly Brush _label;
    private readonly bool _lightGlass;
    private GridMetrics _m;
    private int _page, _pages;
    private double _wheel;
    private long _lastFlip;

    public event Action<AppEntry>? Invoked;

    public bool LabelShadow { get; set; }

    public PagedGrid(GridMetrics metrics, StackPanel dots, Brush label, bool lightGlass)
    {
        _m = metrics;
        _dots = dots;
        _label = label;
        _lightGlass = lightGlass;
        Background = new SolidColorBrush(Colors.Transparent);   // wheel works over gaps too
        // In a Canvas the strip of pages isn't clipped by layout; the grid's own clip shows one page.
        Children.Add(new Canvas { Children = { _strip } });
        ElementCompositionPreview.SetIsTranslationEnabled(_strip, true);
        PointerWheelChanged += OnWheel;
        ApplySize();
    }

    public int PageCount => _pages;

    public void SetMetrics(GridMetrics m)
    {
        _m = m;
        ApplySize();
    }

    private void ApplySize()
    {
        Width = _m.Columns * _m.CellWidth;
        Height = _m.Rows * _m.CellHeight;
        Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, Width, Height) };
    }

    private IReadOnlyList<AppEntry> _items = Array.Empty<AppEntry>();
    private bool[] _built = Array.Empty<bool>();

    public void SetItems(IReadOnlyList<AppEntry> items)
    {
        _items = items;
        _strip.Children.Clear();
        _pages = Math.Max(1, (items.Count + _m.PerPage - 1) / _m.PerPage);
        _built = new bool[_pages];
        for (int p = 0; p < _pages; p++)
        {
            var page = new Grid { Width = Width, Height = Height };
            for (int c = 0; c < _m.Columns; c++) page.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(_m.CellWidth) });
            for (int r = 0; r < _m.Rows; r++) page.RowDefinitions.Add(new RowDefinition { Height = new GridLength(_m.CellHeight) });
            _strip.Children.Add(page);
        }
        _page = 0;
        var v = Motion.V(_strip);
        v.StopAnimation("Translation.X");
        v.Properties.InsertVector3("Translation", Vector3.Zero);
        BuildAround(0);
        BuildDots();
    }

    // Tiles are made only for the page shown and its neighbours, so even hundreds of apps open instantly.
    private void BuildAround(int page)
    {
        for (int p = Math.Max(0, page - 1); p <= Math.Min(_pages - 1, page + 1); p++)
        {
            if (_built[p]) continue;
            _built[p] = true;
            var grid = (Grid)_strip.Children[p];
            for (int i = 0; i < _m.PerPage; i++)
            {
                int index = p * _m.PerPage + i;
                if (index >= _items.Count) break;
                var tile = Tile.Create(_items[index], _m, _label, _lightGlass, e => Invoked?.Invoke(e), LabelShadow);
                SetColumn(tile, i % _m.Columns);
                SetRow(tile, i / _m.Columns);
                grid.Children.Add(tile);
            }
        }
    }

    /// <summary>Keyboard focus to the first tile on the page shown.</summary>
    public void FocusFirst()
    {
        if (_strip.Children.Count > _page && _strip.Children[_page] is Grid g && g.Children.Count > 0 && g.Children[0] is Control c)
            c.Focus(FocusState.Keyboard);
    }

    public void Step(int delta) => GoTo(_page + delta);

    public void GoTo(int page)
    {
        page = Math.Clamp(page, 0, _pages - 1);
        if (page == _page) return;
        _page = page;
        BuildAround(page);
        Motion.SlideX(_strip, (float)(-page * Width), 320);
        BuildDots();
    }

    private void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
        if (_pages < 2) return;
        var pt = e.GetCurrentPoint(this).Properties;
        // Wheel down / swipe left = next page.
        _wheel += pt.IsHorizontalMouseWheel ? pt.MouseWheelDelta : -pt.MouseWheelDelta;
        // One page per gesture: a touchpad swipe sends many small steps.
        if (Math.Abs(_wheel) < 100 || Environment.TickCount64 - _lastFlip < 350) return;
        int dir = _wheel > 0 ? 1 : -1;
        _wheel = 0;
        _lastFlip = Environment.TickCount64;
        GoTo(_page + dir);
    }

    private void BuildDots()
    {
        _dots.Children.Clear();
        _dots.Visibility = _pages > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (_pages < 2) return;
        byte on = 0xE6, off = 0x55;
        var baseColor = _lightGlass ? Colors.Black : Colors.White;
        for (int i = 0; i < _pages; i++)
        {
            int target = i;
            var dot = new Ellipse
            {
                Width = 7, Height = 7,
                Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(i == _page ? on : off, baseColor.R, baseColor.G, baseColor.B)),
            };
            // A bigger invisible hit area around each dot.
            var hit = new Grid { Width = 18, Height = 18, Background = new SolidColorBrush(Colors.Transparent), Children = { dot } };
            hit.Tapped += (_, e) => { e.Handled = true; GoTo(target); };
            _dots.Children.Add(hit);
        }
    }
}

/// <summary>One app tile: icon (crisp 2x bitmap, placeholder until it loads) and a short label.</summary>
internal static class Tile
{
    private static Style? _style;

    // A button with no chrome of its own: hover and press are drawn as a lift / shrink of the icon.
    private static Style ButtonStyle => _style ??= (Style)XamlReader.Load(
        "<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='Button'>" +
        "<Setter Property='Padding' Value='0'/><Setter Property='Background' Value='Transparent'/>" +
        "<Setter Property='UseSystemFocusVisuals' Value='True'/><Setter Property='FocusVisualMargin' Value='4'/>" +
        "<Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Button'>" +
        "<ContentPresenter Background='{TemplateBinding Background}' Content='{TemplateBinding Content}' " +
        "HorizontalContentAlignment='Stretch' VerticalContentAlignment='Stretch' CornerRadius='14'/>" +
        "</ControlTemplate></Setter.Value></Setter></Style>");

    public static Button Create(AppEntry e, GridMetrics m, Brush label, bool lightGlass, Action<AppEntry> invoke, bool labelShadow = false)
    {
        double icon = m.IconSize;
        var placeholder = new Border
        {
            Width = icon, Height = icon,
            CornerRadius = new CornerRadius(icon * 0.225),
            Background = new SolidColorBrush(lightGlass ? Windows.UI.Color.FromArgb(0x18, 0, 0, 0) : Windows.UI.Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF)),
        };
        var image = new Image { Width = icon, Height = icon, Stretch = Stretch.Uniform };
        var iconHost = new Grid { Width = icon, Height = icon, HorizontalAlignment = HorizontalAlignment.Center, Children = { placeholder, image } };
        // Old apps with only a tiny icon: a soft rounded plate, the icon centred on it, like macOS does.
        var plateBrush = new SolidColorBrush(lightGlass ? Windows.UI.Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF) : Windows.UI.Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF));
        ElementCompositionPreview.SetIsTranslationEnabled(iconHost, true);
        Motion.V(iconHost).CenterPoint = new Vector3((float)icon / 2, (float)icon / 2, 0);

        var text = new TextBlock
        {
            Text = e.Name,
            FontSize = m.LabelSize,
            Foreground = label,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,          // one line, like macOS
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            Width = m.CellWidth - 10,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        UIElement labelView = labelShadow ? Motion.WithTextShadow(text) : text;
        var stack = new StackPanel { Spacing = 9, Padding = new Thickness(0, 8, 0, 0), Children = { iconHost, labelView } };

        var button = new Button
        {
            Style = ButtonStyle,
            Content = stack,
            Width = m.CellWidth,
            Height = m.CellHeight,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
        };
        ToolTipService.SetToolTip(button, e.Name);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, e.Name);
        button.Click += (_, _) => invoke(e);

        bool over = false;
        button.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, _) => { over = true; Motion.Lift(iconHost, 1.07f, -3, 160); }), true);
        button.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler((_, _) => { over = false; Motion.Lift(iconHost, 1f, 0, 200); }), true);
        button.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => Motion.Lift(iconHost, 0.93f, 0, 90)), true);
        button.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => Motion.Lift(iconHost, over ? 1.07f : 1f, over ? -3 : 0, 140)), true);
        button.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) => Motion.Lift(iconHost, over ? 1.07f : 1f, over ? -3 : 0, 140)), true);

        // Icon: shown at once if already loaded, otherwise faded in when it arrives.
        void Show(bool animate)
        {
            if (e.Icon is null) return;
            image.Source = e.Icon;
            if (e.SmallIcon)
            {
                placeholder.Background = plateBrush;
                image.Width = image.Height = Math.Round(icon * 0.62);
            }
            else placeholder.Visibility = Visibility.Collapsed;
            if (animate)
            {
                Motion.SetOpacityNow(image, 0);
                Motion.Fade(image, 1, 180);
            }
        }
        if (e.Icon is not null) Show(false);
        else
        {
            PropertyChangedEventHandler? h = null;
            h = (_, a) =>
            {
                if (a.PropertyName != nameof(AppEntry.Icon)) return;
                e.PropertyChanged -= h;
                Show(true);
            };
            e.PropertyChanged += h;
        }
        return button;
    }
}
