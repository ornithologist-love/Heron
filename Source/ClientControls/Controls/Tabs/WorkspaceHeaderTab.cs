using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using FluentIcons.Avalonia;
using FluentIcons.Common;

namespace Heron.ClientControls.Tabs;

/// <summary>The bottom-accent workspace header used by Source Control and the desktop AI dock.</summary>
public sealed class WorkspaceHeaderTab : Border
{
    protected override Type StyleKeyOverride => typeof(Border);
    private static readonly Uri StylesUri = new("avares://Heron.ClientControls/Themes/WorkspaceHeaderTab.axaml");
    private readonly TextBlock _name = Caption("workspaceHeaderName");
    private readonly TextBlock _suffix = Caption("workspaceHeaderSuffix");
    private readonly ContentControl? _identity;
    private bool _selected;

    public WorkspaceHeaderTab(string title, Icon icon, string? hint = null, string? closeHint = null,
        TextTrimming? trimming = null, string? fontResource = null, Control? identity = null, double? maxTitleWidth = null,
        bool adaptive = false)
    {
        Styles.Add(new StyleInclude(StylesUri) { Source = StylesUri });
        Classes.Add("workspaceHeaderTab");
        if (fontResource != null)
        {
            _name.Bind(TextBlock.FontSizeProperty, new DynamicResourceExtension(fontResource));
            _suffix.Bind(TextBlock.FontSizeProperty, new DynamicResourceExtension(fontResource));
        }
        _name.TextTrimming = trimming ?? TextTrimming.CharacterEllipsis;
        _maxTitleWidth = maxTitleWidth;
        var glyph = identity ?? Glyph(icon, adaptive ? 16 : 15);
        if (identity == null) glyph.Classes.Add("workspaceHeaderGlyph");
        SelectButton = new Button { Classes = { "workspaceHeaderButton" } };
        Title = title;
        if (hint != null) ToolTip.SetTip(SelectButton, hint);
        if (closeHint != null)
        {
            CloseButton = Tool(Icon.Dismiss, closeHint, 12);
            CloseButton.Classes.Add("workspaceHeaderClose");
        }
        if (adaptive)
        {
            Classes.Add("adaptive");
            _identity = new ContentControl { Width = 16, Height = 16, Content = glyph, IsHitTestVisible = false,
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
            // A star-sized title gets the space left after the icon and close
            // button, instead of a StackPanel measuring all three at full width.
            var caption = new DockPanel { HorizontalAlignment = HorizontalAlignment.Stretch, Children = { _identity, _suffix, _name } };
            DockPanel.SetDock(_identity, Dock.Left);
            DockPanel.SetDock(_suffix, Dock.Right);
            SelectButton.Content = caption;
            SelectButton.HorizontalAlignment = HorizontalAlignment.Stretch;
            SelectButton.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            SelectButton.Padding = new Thickness(7, 0, 2, 0);
            var content = new DockPanel();
            if (CloseButton is { } close)
            {
                close.Margin = new Thickness(0, 0, 2, 0);
                DockPanel.SetDock(close, Dock.Right);
                content.Children.Add(close);
            }
            content.Children.Add(SelectButton);
            Child = content;
            ClipToBounds = true;
        }
        else
        {
            SelectButton.Content = Line(6, glyph, _name, _suffix);
            Child = CloseButton is { } close ? Line(0, SelectButton, close) : Line(0, SelectButton);
        }
    }

    public Button SelectButton { get; }
    public Button? CloseButton { get; }

    public void SetIcon(Icon icon, Control? identity = null)
    {
        if (_identity == null) return;
        if (identity == null)
        {
            identity = Glyph(icon, 16);
            identity.Classes.Add("workspaceHeaderGlyph");
        }
        _identity.Content = identity;
    }

    public string Title
    {
        get => _title;
        set
        {
            if (_title == value) return;
            _title = value;
            var split = value.LastIndexOf(" · ", StringComparison.Ordinal);
            _name.Text = split > 0 ? value[..split] : value;
            _name.MaxWidth = _maxTitleWidth ?? (split > 0 ? 128 : 193);
            _suffix.Text = split > 0 ? value[(split + 1)..] : null;
            _suffix.MaxWidth = 105;
            _suffix.IsVisible = split > 0;
            AutomationProperties.SetName(SelectButton, value);
        }
    }
    private string _title = "";
    private readonly double? _maxTitleWidth;

    internal void SetDensity(double width, bool active)
    {
        _name.IsVisible = width >= 48;
        _suffix.IsVisible = width >= 132 && !string.IsNullOrEmpty(_suffix.Text);
        if (CloseButton != null) CloseButton.IsVisible = width >= (active ? 64 : 98);
        if (_identity != null)
        {
            _identity.Margin = new Thickness(0, 0, width < 48 ? 0 : 6, 0);
            SelectButton.Padding = width < 48 ? new Thickness(0) : new Thickness(width < 64 ? 4 : 7, 0, 2, 0);
            SelectButton.HorizontalContentAlignment = width < 48 ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        }
    }

    public bool IsSelected
    {
        get => _selected;
        set { _selected = value; Classes.Set("selected", value); }
    }

    public static Button Tool(Icon icon, string hint, int size = 16)
    {
        var glyph = Glyph(icon, size);
        var button = new Button
        {
            Classes = { "workspaceHeaderTool" }, Content = glyph,
            Width = size + 11, Height = size + 11, Padding = new Thickness(0),
        };
        // The add button can also live outside a header, on the same row as the strip.
        button.Styles.Add(new StyleInclude(StylesUri) { Source = StylesUri });
        AutomationProperties.SetName(button, hint);
        ToolTip.SetTip(button, hint);
        return button;
    }

    private static TextBlock Caption(string style) => new()
    {
        Classes = { "workspaceHeaderCaption", style },
        TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
    };

    private static StackPanel Line(double spacing, params Control[] controls)
    {
        var row = new StackPanel { Spacing = spacing, Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.AddRange(controls);
        return row;
    }

    // WindowConsole is absent from Fluent's 16 grid. Keep the same 16 DIP slot.
    public static IconSize GlyphSize(Icon icon) =>
        icon == Icon.WindowConsole ? IconSize.Size20 : IconSize.Size16;

    private static FluentIcon Glyph(Icon icon, int size) => new()
    {
        Icon = icon, IconSize = size == 16 ? GlyphSize(icon) : IconSize.Resizable,
        IconVariant = IconVariant.Regular, Width = size, Height = size, FontSize = size,
        VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
        IsHitTestVisible = false,
    };
}
