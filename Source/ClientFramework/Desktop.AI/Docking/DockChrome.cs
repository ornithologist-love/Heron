using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Heron.ClientControls.Tabs;

namespace Heron.ClientFramework.AI;

/// <summary>Shared visual chrome primitives so every native AI dock view speaks one design language.</summary>
internal static class DockChrome
{
    public static Border Toolbar(Control content, Thickness? padding = null)
    {
        var bar = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = padding ?? new Thickness(8, 4),
            Child = content,
        };
        bar.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BgSurfaceSubtleBrush"));
        bar.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("BorderDefaultBrush"));
        return bar;
    }

    public static Border SubTabBar(WorkspaceHeaderTabStrip strip)
    {
        var bar = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(4, 0),
            Child = strip,
        };
        bar.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BgSurfaceSubtleBrush"));
        bar.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("BorderDefaultBrush"));
        return bar;
    }

    public static Border StatusBar(Control content, bool top = false)
    {
        var bar = new Border
        {
            BorderThickness = top ? new Thickness(0, 0, 0, 1) : new Thickness(0, 1, 0, 0),
            Padding = new Thickness(10, 4),
            Child = content,
        };
        bar.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BgSurfaceSubtleBrush"));
        bar.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("BorderDefaultBrush"));
        return bar;
    }

    public static Border VerticalDivider()
    {
        var line = new Border
        {
            Width = 1,
            Height = 16,
            Margin = new Thickness(4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        line.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BorderDefaultBrush"));
        return line;
    }

    public static Control? ProviderIcon(string? provider)
    {
        if (provider == null || HeronAI.Facade.AIQuotaFooter.SessionProviderIcon(provider) is not { } icon)
            return null;
        icon.Width = icon.Height = Heron.ClientControls.Icons.IconMetrics.Inline;
        icon.VerticalAlignment = VerticalAlignment.Center;
        icon.IsHitTestVisible = false;
        return icon;
    }

    public static Icon ShellIcon(string? profile) => profile switch
    {
        "pwsh" => Icon.WindowConsole,
        "windows-powershell" => Icon.WindowDevTools,
        "git-bash" => Icon.BranchFork,
        "cmd" => Icon.WindowText,
        "bash" => Icon.Code,
        "zsh" => Icon.CodeBlock,
        _ => Icon.WindowConsole,
    };

    public static Icon FileIcon(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".uproject" or ".uplugin" or ".csproj" or ".sln" or ".slnx" => Icon.Cube,
        ".bat" or ".cmd" or ".ps1" or ".sh" => Icon.DocumentCode,
        ".json" or ".jsonc" or ".xml" or ".yaml" or ".yml" or ".toml" => Icon.Braces,
        ".ini" or ".config" => Icon.DocumentSettings,
        ".md" or ".markdown" => Icon.DocumentBulletList,
        ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".svg" => Icon.Image,
        ".cs" or ".cpp" or ".c" or ".h" or ".hpp" or ".py" or ".ts" or ".js" or ".rs" or ".go" => Icon.Code,
        _ => Icon.DocumentText,
    };

    public static FluentIcon Glyph(Icon icon, double size = 14) => new()
    {
        Icon = icon,
        IconVariant = IconVariant.Regular,
        IconSize = size == 16 ? WorkspaceHeaderTab.GlyphSize(icon) : IconSize.Resizable,
        Width = size,
        Height = size,
        FontSize = size,
        VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Center,
        IsHitTestVisible = false,
    };

    public static Button ActionButton(string text, Icon? icon = null, string role = "buttonSecondary")
    {
        object content = icon is { } glyph
            ? new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    Glyph(glyph, 14),
                    new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center },
                },
            }
            : text;
        var button = new Button
        {
            Content = content,
            Classes = { "contentButton", role, "buttonSmall" },
            MinWidth = 0,
            MinHeight = 28,
            Padding = new Thickness(10, 4),
        };
        AutomationProperties.SetName(button, text);
        return button;
    }

    public static Button FilterChip(string text)
    {
        var button = new Button
        {
            Content = text,
            Classes = { "filterChip" },
        };
        AutomationProperties.SetName(button, text);
        return button;
    }

    public static void SetFilterSelected(Button button, bool selected, string? label = null)
    {
        button.Classes.Set("selected", selected);
        var caption = label ?? button.Content as string;
        if (caption != null) AutomationProperties.SetName(button, caption);
    }

    public static Button SegmentButton(string title, Icon? icon = null)
    {
        object content = icon is { } glyph
            ? new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    Glyph(glyph, 14),
                    new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center },
                },
            }
            : title;
        var button = new Button
        {
            Classes = { "platformTab" },
            Content = content,
            MinHeight = 26,
            Padding = new Thickness(10, 0),
            FontSize = 12,
        };
        AutomationProperties.SetName(button, title);
        return button;
    }

    public static Border SegmentSwitch(params Button[] buttons)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        foreach (var button in buttons) panel.Children.Add(button);
        return new Border
        {
            Classes = { "platformSwitch", "compact" },
            VerticalAlignment = VerticalAlignment.Center,
            Child = panel,
        };
    }

    public static Window Dialog(string title, Control body, double width = 360)
    {
        var dialog = new Window
        {
            Title = title,
            Width = width,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = body,
        };
        dialog.Bind(Window.BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
        return dialog;
    }
}
