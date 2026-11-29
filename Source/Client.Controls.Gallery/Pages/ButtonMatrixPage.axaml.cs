using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Styling;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Heron.ClientControls.Dialogs;

namespace Heron.ClientControls.Gallery.Pages;

public sealed partial class ButtonMatrixPage : UserControl
{
    private static readonly (string Class, string Label, string Action, Icon Icon)[] Roles =
    [
        ("buttonPrimary", "主操作", "保存", Icon.Save),
        ("buttonSuccess", "执行", "启动", Icon.Play),
        ("buttonSecondary", "普通", "刷新", Icon.ArrowClockwise),
        ("buttonQuiet", "低优先", "复制", Icon.Copy),
        ("buttonDanger", "危险", "删除", Icon.Delete),
        ("buttonLink", "链接", "详情", Icon.ArrowRight)
    ];

    private static readonly (string Class, string Label)[] Sizes =
    [
        ("buttonLarge", "Large"), ("buttonMedium", "Medium"),
        ("buttonSmall", "Small"), ("buttonIcon", "Icon")
    ];

    public ButtonMatrixPage()
    {
        InitializeComponent();
        Matrix.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        AddMatrixCell(Label("语义"), 0, 0);
        for (var column = 0; column < Sizes.Length; column++)
            AddMatrixCell(Label(Sizes[column].Label), 0, column + 1);

        for (var row = 0; row < Roles.Length; row++)
        {
            Matrix.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var role = Roles[row];
            AddMatrixCell(Label(role.Label), row + 1, 0);
            for (var column = 0; column < Sizes.Length; column++)
            {
                var size = Sizes[column].Class;
                var iconOnly = size == "buttonIcon";
                var button = new Button
                {
                    Content = iconOnly ? new FluentIcon { Icon = role.Icon, IconSize = IconSize.Size16 } : role.Action,
                    VerticalAlignment = VerticalAlignment.Center
                };
                button.Classes.AddRange(["contentButton", role.Class, size]);
                if (iconOnly)
                {
                    ToolTip.SetTip(button, role.Action);
                    AutomationProperties.SetName(button, role.Action);
                }
                AddMatrixCell(button, row + 1, column + 1);
            }
        }
    }

    private static TextBlock Label(string text)
    {
        var label = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
        label.Classes.Add("textFieldLabel");
        return label;
    }

    private void AddMatrixCell(Control control, int row, int column)
    {
        if (column > 0) control.HorizontalAlignment = HorizontalAlignment.Center;
        Grid.SetRow(control, row);
        Grid.SetColumn(control, column);
        Matrix.Children.Add(control);
    }

    private void ChangeLoading(object? sender, RoutedEventArgs args)
    {
        if (LoadingButton is null || sender is not ToggleSwitch toggle) return;
        var saving = toggle.IsChecked == true;
        LoadingButton.Content = saving ? "保存中..." : "保存";
        LoadingButton.IsEnabled = !saving;
    }

    private void SaveSample(object? sender, RoutedEventArgs args) => LoadingSwitch.IsChecked = true;

    private async void ConfirmDelete(object? sender, RoutedEventArgs args)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var dialog = new ConfirmDialog("删除日志", "删除后无法恢复这条示例构建日志。", "删除日志", isDanger: true);
        var onDanger = owner.ActualThemeVariant == ThemeVariant.Dark ? "BgContentBrush" : "FgOnAccentBrush";

        // Only the final confirmation uses a solid danger fill, including Semi's presenter.
        dialog.Styles.Add(new Style(x => x.OfType<Button>().Class("buttonDanger").Template().OfType<ContentPresenter>())
        {
            Setters =
            {
                new Setter(ContentPresenter.BackgroundProperty, new DynamicResourceExtension("DangerSolidBrush")),
                new Setter(ContentPresenter.ForegroundProperty, new DynamicResourceExtension(onDanger))
            }
        });
        dialog.Styles.Add(new Style(x => x.OfType<Button>().Class("buttonDanger").Not(y => y.Class(":focus-visible"))
            .Template().OfType<ContentPresenter>())
        {
            Setters = { new Setter(ContentPresenter.BorderBrushProperty, new DynamicResourceExtension("DangerSolidBrush")) }
        });
        await dialog.ShowDialog(owner);
        DeleteFeedback.Text = dialog.Result ? "已确认删除示例日志。" : "已取消删除。";
    }
}
