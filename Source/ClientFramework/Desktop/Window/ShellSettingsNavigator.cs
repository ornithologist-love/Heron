using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;

namespace Heron.ClientFramework.Shell;

/// <summary>Continuous settings with separate viewports for self-scrolling pages.</summary>
public sealed partial class ShellSettingsNavigator : Grid
{
    private readonly StackPanel _menu = new() { Spacing = 4 };
    private readonly StackPanel _sections = new() { Spacing = 24, Margin = new Thickness(0, 0, 16, 0) };
    private readonly ScrollViewer _scroll = new();
    private readonly Grid _pages = new();
    private readonly Border _menuHost = new() { BorderThickness = new Thickness(0, 0, 1, 0), Padding = new Thickness(0, 2, 12, 0) };
    private readonly Dictionary<string, (Button Button, Control Body, bool Separate)> _items = new();
    public string? Selected { get; private set; }
    public event Action<string>? SelectedChanged;

    public ShellSettingsNavigator()
    {
        ColumnDefinitions = new ColumnDefinitions("168,*");
        ColumnSpacing = 16;
        _menuHost.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("BorderSubtleBrush"));
        _menuScroll.Content = _menu;
        _menuHost.Child = _menuScroll;
        Children.Add(_menuHost);
        _scroll.Content = _sections;
        SetColumn(_scroll, 1);
        SetColumn(_pages, 1);
        Children.Add(_scroll);
        Children.Add(_pages);
        _scroll.ScrollChanged += (_, e) => { if (e.OffsetDelta.Y != 0) Track(); };
        _scroll.SizeChanged += (_, _) => PadLast();
    }

    private Button CreateNavButton(string id, string title)
    {
        var button = new Button
        {
            Content = title,
            FontSize = 14,
            FontWeight = FontWeight.Normal,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(14, 10),
            CornerRadius = new CornerRadius(8),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0)
        };
        button.Bind(Button.ForegroundProperty, new DynamicResourceExtension("TextPrimaryBrush"));
        button.Click += (_, _) => Select(id);
        return button;
    }

    public TextBlock Group(string text)
    {
        var label = new TextBlock { Text = text, FontSize = 12, Margin = new Thickness(14, 14, 0, 4) };
        label.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("TextSecondaryBrush"));
        _menu.Children.Add(label);
        _currentGroup = label;
        return label;
    }

    public void Add(string id, string title, Control content, bool separate = false) =>
        Add(id, title, content, separate, null);

    public void Add(string id, string title, Control content, bool separate, Control? headerActions)
    {
        var button = CreateNavButton(id, title);
        _menu.Children.Add(button);
        var section = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 10 };
        var heading = new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center };
        if (headerActions == null) section.Children.Add(heading);
        else
        {
            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
            SetColumn(headerActions, 1);
            header.Children.Add(heading);
            header.Children.Add(headerActions);
            section.Children.Add(header);
        }
        SetRow(content, 1);
        section.Children.Add(content);
        _items.Add(id, (button, section, separate));
        _groups.Add(id, _currentGroup);
        if (separate)
        {
            section.IsVisible = false;
            _pages.Children.Add(section);
        }
        else
        {
            _sections.Children.Add(section);
            section.SizeChanged += (_, _) => PadLast();
        }
    }

    public void SetAvailable(string id, bool visible)
    {
        var item = _items[id];
        if (visible) _unavailable.Remove(id);
        else _unavailable.Add(id);
        FilterMenu();
        item.Body.IsVisible = visible && (!item.Separate || Selected == id);
        if (!visible && Selected == id) SelectFallback();
        PadLast();
    }

    private void PadLast()
    {
        var last = _sections.Children.LastOrDefault(c => c.IsVisible);
        if (last != null) _sections.Margin = new Thickness(0, 0, 16, Math.Max(0, _scroll.Bounds.Height - last.Bounds.Height));
    }

    public void Select(string id)
    {
        if (_pageToSection.TryGetValue(id, out var sectionId))
        {
            Select(sectionId);
            ScrollToSectionPage(sectionId, id);
            return;
        }
        if (!_items.TryGetValue(id, out var item) || _unavailable.Contains(id)) return;
        if (!item.Button.IsVisible && _search != null) _search.Text = "";
        _scroll.IsVisible = !item.Separate;
        _pages.IsVisible = item.Separate;
        foreach (var page in _items.Values.Where(x => x.Separate))
            page.Body.IsVisible = page.Button == item.Button;
        Highlight(id);
        if (!item.Separate)
            Dispatcher.UIThread.Post(() =>
            {
                if (Selected == id) _scroll.Offset = new Vector(0, item.Body.Bounds.Y);
            }, DispatcherPriority.Loaded);
    }

    private void Track()
    {
        if (!_scroll.IsVisible || !_scroll.IsEffectivelyVisible) return;
        foreach (var pair in _items.Reverse())
            if (!pair.Value.Separate && pair.Value.Body.IsVisible && pair.Value.Body.Bounds.Y <= _scroll.Offset.Y + 1)
            {
                Highlight(pair.Key);
                break;
            }
    }

    private IDisposable? _selection;
    private void Highlight(string id)
    {
        if (Selected == id) return;
        _selection?.Dispose();
        if (Selected != null)
        {
            _items[Selected].Button.Background = Brushes.Transparent;
            _items[Selected].Button.FontWeight = FontWeight.Normal;
        }
        Selected = id;
        LoadSelectedPage();
        var selected = _items[id].Button;
        selected.FontWeight = FontWeight.SemiBold;
        _selection = selected.Bind(Button.BackgroundProperty, new DynamicResourceExtension("BgPressedBrush"));
        selected.BringIntoView();
        SelectedChanged?.Invoke(id);
    }
}
