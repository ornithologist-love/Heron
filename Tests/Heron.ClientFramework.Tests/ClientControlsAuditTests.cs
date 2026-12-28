using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Heron.ClientControls.Buttons;
using Heron.ClientControls.Chrome;
using Heron.ClientControls.Dialogs;
using Heron.ClientControls.Notifications;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Collection(nameof(ShellWindowTests))]
public sealed class ClientControlsAuditTests
{
    private static readonly Uri ThemeDirectory = new("avares://Heron.ClientControls/Themes/");

    [Fact]
    [Anchor("Docs/client-controls.md")]
    public void LightAndDarkTokensHaveTheSameKeysAndResolveTheirBrushes()
    {
        HeadlessAppSupport.EnsureInitialized();
        var tokens = Assert.IsType<ResourceDictionary>(
            AvaloniaXamlLoader.Load(new Uri(ThemeDirectory, "ColorTokens.axaml")));
        var light = Assert.IsType<ResourceDictionary>(tokens.ThemeDictionaries[ThemeVariant.Light]);
        var dark = Assert.IsType<ResourceDictionary>(tokens.ThemeDictionaries[ThemeVariant.Dark]);

        Assert.NotEmpty(light.Keys);
        Assert.Equal(light.Keys.Cast<string>().Order(), dark.Keys.Cast<string>().Order());
        foreach (var key in light.Keys)
        {
            Assert.True(tokens.TryGetResource(key, ThemeVariant.Light, out var lightValue), $"Light: {key}");
            Assert.True(tokens.TryGetResource(key, ThemeVariant.Dark, out var darkValue), $"Dark: {key}");
            if (key.ToString()!.EndsWith("Brush", StringComparison.Ordinal) ||
                lightValue is IBrush || darkValue is IBrush)
            {
                Assert.IsAssignableFrom<IBrush>(lightValue);
                Assert.IsAssignableFrom<IBrush>(darkValue);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Anchor("Docs/client-controls.md")]
    public void TextRolesStyleBothTextControls(bool dark)
    {
        HeadlessAppSupport.EnsureInitialized();
        var panel = new StackPanel();
        string[] roles = ["textPageTitle", "textSectionTitle", "textBody", "textFieldLabel",
            "textSecondary", "textMeta", "textCode"];
        var pairs = roles.Select(role =>
            (Plain: new TextBlock { Text = "Sample", Classes = { role } },
             Selectable: new SelectableTextBlock { Text = "Sample", Classes = { role } })).ToArray();
        foreach (var (plain, selectable) in pairs)
        {
            panel.Children.Add(plain);
            panel.Children.Add(selectable);
        }

        WithTheme(panel, dark, _ =>
        {
            foreach (var (plain, selectable) in pairs)
            {
                Assert.True(plain.FontSize >= 11 && plain.LineHeight >= plain.FontSize, plain.Classes[0]);
                Assert.True(selectable.FontSize >= 11 && selectable.LineHeight >= selectable.FontSize, selectable.Classes[0]);
                Assert.NotEqual(FontWeight.Light, plain.FontWeight);
                Assert.NotEqual(FontWeight.Light, selectable.FontWeight);
                Assert.Equal(plain.FontSize, selectable.FontSize);
                Assert.Equal(plain.LineHeight, selectable.LineHeight);
                Assert.Equal(plain.FontWeight, selectable.FontWeight);
                Assert.Same(plain.Foreground, selectable.Foreground);
            }
        });
    }

    [Fact]
    [Anchor("Docs/client-controls.md#语义样式与控件契约")]
    public void SemanticRolesFollowThemeChangesOnExistingControls()
    {
        HeadlessAppSupport.EnsureInitialized();
        var label = new TextBlock { Text = "Sample", Classes = { "textSectionTitle" } };
        var button = new Button { Content = "Sample", Classes = { "contentButton", "buttonPrimary" }, Transitions = null };
        var card = new Border { Classes = { "card" }, Child = new StackPanel { Children = { label, button } } };
        WithTheme(card, false, window =>
        {
            foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark, ThemeVariant.Light })
            {
                window.RequestedThemeVariant = variant;
                window.UpdateLayout();
                Assert.Same(Brush(card, "CardBgBrush"), card.Background);
                Assert.Same(Brush(label, "TextPrimaryBrush"), label.Foreground);
                Assert.Same(Brush(button, "ButtonPrimaryBrush"), button.Background);
                Assert.Same(button.Background, button.GetVisualDescendants().OfType<ContentPresenter>().First().Background);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Anchor("Docs/client-controls.md")]
    public void ButtonsResolveSemanticColorsAndKeepDisabledOpacity(bool dark)
    {
        HeadlessAppSupport.EnsureInitialized();
        var panel = new StackPanel();
        (string Role, string Alias, string? Background)[] roles =
        [
            ("buttonPrimary", "primary", "ButtonPrimaryBrush"),
            ("buttonSuccess", "success", "ButtonSuccessBrush"),
            ("buttonSecondary", "secondary", "ButtonNeutralBrush"),
            ("buttonQuiet", "quiet", "ButtonQuietBrush"),
            ("buttonDanger", "danger", "ButtonDangerBrush"),
            ("buttonPause", "pause", "ButtonPauseBrush"),
            ("buttonLink", "link", null)
        ];
        var buttons = roles.SelectMany(role =>
        {
            var longName = new IconButton { Classes = { "contentButton", role.Role, "buttonSmall" } };
            var shortName = new IconButton { Classes = { role.Alias, "buttonSmall" } };
            var pair = new List<(Button Button, string? Background, bool Accent)>
            {
                (longName, role.Background, role.Alias is "primary" or "success"),
                (shortName, role.Background, role.Alias is "primary" or "success"),
            };
            if (role.Alias != "pause")
            {
                var button = new Button { Classes = { "contentButton", role.Role, "buttonSmall" } };
                pair.Add((button, role.Background, role.Alias is "primary" or "success"));
            }

            return pair;
        }).ToList();
        buttons.Add((new IconButton(), "ButtonNeutralBrush", false));
        buttons.Add((new IconButton { Classes = { "flat" } }, null, false));
        foreach (var (button, _, _) in buttons)
        {
            if (button is IconButton icon)
                icon.Text = "Sample";
            button.Transitions = null;
            panel.Children.Add(button);
        }

        WithTheme(panel, dark, _ =>
        {
            foreach (var (button, background, accent) in buttons)
            {
                var label = string.Join(" ", button.Classes);
                Assert.True(button.Opacity == 1, label);
                if (background is null)
                    AssertTransparent(button.Background);
                else
                    Assert.Same(Brush(button, background), button.Background);

                var presenter = button.GetVisualDescendants().OfType<ContentPresenter>()
                    .First(p => button is not IconButton || p.Name == "PART_TextHost");
                if (accent)
                {
                    var foreground = Brush(button, "FgOnAccentBrush");
                    Assert.Same(foreground, button.Foreground);
                    Assert.Same(foreground, presenter.Foreground);
                }

                button.IsEnabled = false;
                var expectedForeground = Brush(button, "TextDisabledBrush");
                Assert.Equal(1, button.Opacity);
                Assert.Equal(1, presenter.Opacity);
                Assert.Equal(StandardCursorType.Arrow.ToString(), button.Cursor?.ToString());
                Assert.Same(expectedForeground, button.Foreground);
                Assert.Same(expectedForeground, presenter.Foreground);
                if (background is null)
                {
                    AssertTransparent(button.Background);
                    AssertTransparent(button.BorderBrush);
                }
                else
                {
                    Assert.Same(Brush(button, "ButtonDisabledBrush"), button.Background);
                    Assert.Same(Brush(button, "BorderDefaultBrush"), button.BorderBrush);
                }
            }
        });
    }

    [Fact]
    [Anchor("Docs/client-controls.md")]
    public void KeyboardFocusUsesAnOutlineOnIconAndChromeButtons()
    {
        HeadlessAppSupport.EnsureInitialized();
        var panel = new StackPanel();
        Button[] buttons = [new IconButton { Text = "Sample" }, new IconButton { Classes = { "link" } },
            new TitleBarButton { Classes = { "iconOnly" } }, new MenuCardItem(), new StatusBadge()];
        foreach (var button in buttons)
        {
            button.Transitions = null;
            panel.Children.Add(button);
        }

        WithTheme(panel, dark: true, _ =>
        {
            foreach (var button in buttons)
            {
                Assert.True(button.Focus(NavigationMethod.Tab));
                var outline = Brush(button, "BorderFocusBrush");
                Assert.Same(outline, button.BorderBrush);
                Assert.Equal(new Thickness(2), button.BorderThickness);
                if (button is IconButton)
                    continue;

                var presenter = button.GetVisualDescendants().OfType<ContentPresenter>().First();
                Assert.Same(outline, presenter.BorderBrush);
                Assert.Equal(new Thickness(2), presenter.BorderThickness);
                button.IsEnabled = false;
                Assert.Equal(1, button.Opacity);
                Assert.Equal(1, presenter.Opacity);
                Assert.Same(Brush(button, "FgDisabledBrush"), presenter.Foreground);
            }
        });
    }

    [Fact]
    [Anchor("Docs/client-controls.md")]
    public void IconButtonLoadingRetainsWidthAndRejectsRepeatedActivation()
    {
        HeadlessAppSupport.EnsureInitialized();
        var command = new CountingCommand();
        var button = new ActivatableIconButton
        {
            Text = "A wide sample action",
            LoadingText = "Busy",
            Command = command,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var clicks = 0;
        button.Click += (_, _) => clicks++;
        WithTheme(button, dark: true, window =>
        {
            var initialWidth = button.Bounds.Width;
            var label = button.GetVisualDescendants().OfType<ContentPresenter>()
                .Single(p => p.Name == "PART_TextHost");
            var indicator = button.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Name == "PART_LoadingIndicator");
            Assert.Equal(button.Text, label.Content);
            Assert.False(indicator.IsVisible);
            button.Activate();

            button.IsLoading = true;
            window.UpdateLayout();
            Assert.True(button.Bounds.Width >= initialWidth);
            Assert.Equal(button.LoadingText, label.Content);
            Assert.False(button.IsEffectivelyEnabled);
            Assert.True(indicator.IsVisible);
            button.Activate();
            button.Activate();
            Assert.Equal(1, clicks);
            Assert.Equal(1, command.ExecutionCount);

            button.LoadingText = "";
            Assert.Equal(button.Text, label.Content);
            button.IsLoading = false;
            Assert.True(button.IsEffectivelyEnabled);
            Assert.Equal(button.Text, label.Content);
            Assert.False(indicator.IsVisible);
            button.Activate();
            Assert.Equal(2, clicks);
            Assert.Equal(2, command.ExecutionCount);
        });
    }

    [Fact]
    [Anchor("Docs/client-controls.md")]
    public void ContentButtonLoadingClassStylesThePresenterAndDisablesActivation()
    {
        HeadlessAppSupport.EnsureInitialized();
        var button = new Button { Content = "Busy", Classes = { "contentButton", "buttonLink", "isLoading" } };
        WithTheme(button, dark: true, _ =>
        {
            Assert.False(button.IsEffectivelyEnabled);
            var presenter = button.GetVisualDescendants().OfType<ContentPresenter>().First();
            Assert.Same(Brush(button, "AccentBrush"), presenter.BorderBrush);
            button.Classes.Remove("isLoading");
            Assert.True(button.IsEffectivelyEnabled);
        });
    }

    [Fact]
    [Anchor("Docs/client-controls.md")]
    public void AutomaticNamesFollowLabelsAndTooltipsAndHonorOverrides()
    {
        HeadlessAppSupport.EnsureInitialized();
        var icon = new IconButton();
        var title = new TitleBarButton();
        var badge = new StatusBadge();
        var menu = new MenuCardItem();
        var avatar = new Avatar();
        var confirmation = new ConfirmDialog();
        try
        {
            AssertNameFallback(icon, value => icon.Text = value);
            AssertNameFallback(title, value => title.Content = value);
            AssertNameFallback(badge, value => badge.Text = value);
            AssertNameFallback(menu, value => menu.Text = value);
            AssertNameFallback(avatar, value => avatar.Initials = value);
            AssertNameFallback(confirmation, value => confirmation.Title = value);
        }
        finally
        {
            confirmation.Close();
        }
    }

    [Fact]
    [Anchor("Docs/client-controls.md")]
    public void ToastTitleAndDismissButtonsExposeTheirAccessibleNames()
    {
        HeadlessAppSupport.EnsureInitialized();
        var toast = new ToastCard { Title = "Sample notification" };
        var modal = new ModalDialog { IsOpen = true };
        var panel = new Grid { Children = { toast, modal } };
        WithTheme(panel, dark: false, _ =>
        {
            Assert.Equal(toast.Title, AutomationProperties.GetName(toast));
            toast.Title = "Updated notification";
            Assert.Equal(toast.Title, AutomationProperties.GetName(toast));
            AutomationProperties.SetName(toast, "Explicit notification");
            toast.Title = "Another notification";
            Assert.Equal("Explicit notification", AutomationProperties.GetName(toast));

            AssertDismissName(toast, "PART_CloseButton", "关闭通知");
            AssertDismissName(modal, "PART_Close", "关闭弹窗");
        });
    }

    private static void AssertNameFallback(Control control, Action<string> setLabel)
    {
        setLabel("");
        ToolTip.SetTip(control, "Sample tooltip");
        Assert.Equal("Sample tooltip", AutomationProperties.GetName(control));
        setLabel("Sample label");
        Assert.Equal("Sample label", AutomationProperties.GetName(control));

        AutomationProperties.SetName(control, "Explicit name");
        setLabel("Changed label");
        ToolTip.SetTip(control, "Changed tooltip");
        Assert.Equal("Explicit name", AutomationProperties.GetName(control));
        control.ClearValue(AutomationProperties.NameProperty);
        Assert.Equal("Changed label", AutomationProperties.GetName(control));

        var source = new TextBlock { Text = "Bound name" };
        using var binding = control.Bind(AutomationProperties.NameProperty, source.GetObservable(TextBlock.TextProperty));
        setLabel("Later label");
        Assert.Equal("Bound name", AutomationProperties.GetName(control));
        source.Text = "Updated binding";
        Assert.Equal("Updated binding", AutomationProperties.GetName(control));
    }

    private static void AssertDismissName(Control owner, string partName, string expected)
    {
        var button = owner.GetVisualDescendants().OfType<Button>().Single(b => b.Name == partName);
        Assert.Equal(expected, AutomationProperties.GetName(button));
        AutomationProperties.SetName(button, "Explicit dismiss action");
        Assert.Equal("Explicit dismiss action", AutomationProperties.GetName(button));
    }

    private static IBrush Brush(Control control, string key)
    {
        Assert.True(control.TryFindResource(key, control.ActualThemeVariant, out var resource), key);
        return Assert.IsAssignableFrom<IBrush>(resource);
    }

    private static void AssertTransparent(IBrush? brush) =>
        Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color);

    private static void WithTheme(Control content, bool dark, Action<Window> verify)
    {
        var window = new Window
        {
            Width = 640,
            Height = 900,
            RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light,
        };
        var controls = Assert.IsType<ResourceDictionary>(
            AvaloniaXamlLoader.Load(new Uri(ThemeDirectory, "Controls.axaml")));
        window.Resources.MergedDictionaries.Add(controls);
        window.Content = content;
        try
        {
            window.Show();
            window.UpdateLayout();
            verify(window);
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class ActivatableIconButton : IconButton
    {
        protected override Type StyleKeyOverride => typeof(IconButton);
        public void Activate() => OnClick();
    }

    private sealed class CountingCommand : ICommand
    {
        public int ExecutionCount { get; private set; }
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => ExecutionCount++;
    }
}
