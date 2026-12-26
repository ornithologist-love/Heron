using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace Heron.ClientFramework.Shell;

/// <summary>One caption policy per platform. All measurements are in Avalonia DIPs.</summary>
internal sealed class ShellWindowChrome
{
    internal static readonly ShellWindowChrome Windows = new(40, new(8, 0, 150, 0), new(12, 0, 150, 0), 32);
    internal static readonly ShellWindowChrome MacOS = new(28, new(88, 0, 8, 0), new(88, 0, 8, 0), 24);
    internal static readonly ShellWindowChrome Native = new(40, new(8, 0, 8, 0), default, 32);
    internal static ShellWindowChrome Current => OperatingSystem.IsMacOS() ? MacOS :
        OperatingSystem.IsWindows() ? Windows : Native;

    // Detached logs historically used system decorations on Windows.
    internal static ShellWindowChrome DetachedTool => Current == Windows ? Native : Current;

    internal double Height { get; }
    internal Thickness MainMargin { get; }
    internal Thickness ToolMargin { get; }
    internal double SidebarButtonSize { get; }
    internal bool UseNativeTitleBar => this == Native;
    internal const double ToolIconSize = 20;
    internal Thickness ToolDivider => this == Windows ? new Thickness(0, 0, 0, 1) : default;

    private ShellWindowChrome(double height, Thickness mainMargin, Thickness toolMargin, double sidebarButtonSize)
    {
        Height = height;
        MainMargin = mainMargin;
        ToolMargin = toolMargin;
        SidebarButtonSize = sidebarButtonSize;
    }

    internal void ConfigureWindow(Window window)
    {
        window.WindowDecorations = WindowDecorations.Full;
        window.ExtendClientAreaToDecorationsHint = !UseNativeTitleBar;
        if (UseNativeTitleBar) return;
        window.ExtendClientAreaTitleBarHeightHint = Height;
        window.WindowDecorationsTheme = CreateDecorationsTheme();
    }

    internal void Apply(Window window, Control titleBar, Control content, bool secondary = false)
    {
        titleBar.Height = Height;
        content.Margin = secondary ? ToolMargin : MainMargin;
        // Native-title platforms keep the main actions in an ordinary client toolbar.
        if (UseNativeTitleBar) return;
        if (this == Windows)
        {
            Win32Properties.SetNonClientHitTestResult(titleBar, Win32Properties.Win32HitTestValue.Caption);
            return;
        }

        if (content is Panel panel && panel.Background is null) panel.Background = Brushes.Transparent;
        WindowDecorationProperties.SetElementRole(titleBar, WindowDecorationsElementRole.TitleBar);
        WindowDecorationProperties.SetElementRole(content, WindowDecorationsElementRole.TitleBar);
        // AppKit can deliver empty caption presses as client input. Keep double-click
        // and interactive children out of the manual drag path.
        titleBar.PointerPressed += (_, e) =>
        {
            if (e.Handled || e.ClickCount != 1 ||
                e.GetCurrentPoint(window).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed ||
                e.Source is not Visual source || !IsDragSurface(source, titleBar)) return;
            window.BeginMoveDrag(e);
            e.Handled = true;
        };
    }

    internal void ConfigureToolTitle(TextBlock title)
    {
        if (this == MacOS)
        {
            // Match ShellLayout's main caption and its natural line height.
            title.FontSize = 14;
            title.TextTrimming = TextTrimming.CharacterEllipsis;
        }
        else title.Classes.Add("textBody");
    }

    internal void ConfigureActions(Button pin, Button theme, Control actions, Image mainIcon, Image collapsedIcon)
    {
        pin.Width = pin.Height = SidebarButtonSize;
        mainIcon.Width = mainIcon.Height = this == MacOS ? ToolIconSize : 22;
        collapsedIcon.Width = collapsedIcon.Height = this == MacOS ? ToolIconSize : 24;
        if (this != MacOS)
        {
            pin.Classes.Add("iconOnly");
            pin.Margin = new Thickness(6, 0, 0, 0);
            return;
        }

        pin.MinWidth = 0;
        pin.Padding = pin.Margin = default;
        // Mark the slot, not a one-time snapshot of its children. Replacing a host
        // action after the window is shown must not turn it into draggable chrome.
        WindowDecorationProperties.SetElementRole(pin, WindowDecorationsElementRole.User);
        WindowDecorationProperties.SetElementRole(theme, WindowDecorationsElementRole.User);
        WindowDecorationProperties.SetElementRole(actions, WindowDecorationsElementRole.User);
    }

    internal static bool IsDragSurface(Visual source, Control titleBar)
    {
        for (Visual? current = source; current != null; current = current.GetVisualParent())
        {
            if (current == titleBar) return true;
            if (current is Button || WindowDecorationProperties.GetElementRole(current) == WindowDecorationsElementRole.User)
                return false;
        }
        return false;
    }

    /// <summary>The application draws its own title; keep the standard caption buttons and drop full screen.</summary>
    private static ControlTheme CreateDecorationsTheme()
    {
        var theme = new ControlTheme(typeof(WindowDrawnDecorations))
        {
            BasedOn = Application.Current?.TryFindResource(typeof(WindowDrawnDecorations), out var basedOn) == true
                ? basedOn as ControlTheme : null,
        };
        theme.Children.Add(new Style(x => x.Nesting().Class(":has-titlebar").Template().OfType<Panel>().Name("PART_TitleTextPanel"))
        {
            Setters = { new Setter(Visual.IsVisibleProperty, false) },
        });
        theme.Children.Add(new Style(x => x.Nesting().Template().OfType<Button>().Name("PART_FullScreenButton"))
        {
            Setters = { new Setter(Visual.IsVisibleProperty, false) },
        });
        return theme;
    }
}
