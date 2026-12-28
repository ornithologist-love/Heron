using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using FluentIcons.Avalonia;
using FluentIcons.Common;

namespace Heron.ClientControls.Tabs;

public enum WorkspaceTabStatus
{
    None,
    Neutral,
    Success,
    Pending,
    Error,
}

public sealed class WorkspaceTab : Border
{
    private readonly TextBlock caption = new()
    {
        TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center,
        MaxWidth = 200,
        Classes = { "workspaceTabCaption" },
    };
    private readonly TextBlock detail = new()
    {
        TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center,
        MaxWidth = 110,
        IsVisible = false,
        Classes = { "workspaceTabDetail" },
    };
    private readonly Border statusDot = new() { IsVisible = false, Classes = { "workspaceTabStatus" } };
    private WorkspaceTabStatus status;

    public WorkspaceTab(string title)
    {
        Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(new Uri("avares://Heron.ClientControls/"))
        {
            Source = new Uri("avares://Heron.ClientControls/Themes/WorkspaceTabs.axaml"),
        });
        Title = title;
        Classes.Add("workspaceTab");
        var label = new Grid { ColumnDefinitions = new("Auto,Auto,Auto"), Children = { statusDot, caption, detail } };
        Grid.SetColumn(caption, 1);
        Grid.SetColumn(detail, 2);
        SelectButton = new Button
        {
            Content = label,
            Classes = { "contentButton", "buttonQuiet", "buttonSmall", "workspaceTabSelect" },
        };
        SelectButton.Bind(AutomationProperties.NameProperty, caption.GetObservable(TextBlock.TextProperty), BindingPriority.Style);
        CloseButton = new Button
        {
            Content = new FluentIcon { Icon = Icon.Dismiss, IconSize = IconSize.Size16, Width = 16, Height = 16 },
            Classes = { "contentButton", "buttonQuiet", "buttonSmall", "workspaceTabClose" },
        };
        CloseButton.SetValue(AutomationProperties.NameProperty, "Close", BindingPriority.Style);
        var content = new Grid { ColumnDefinitions = new("*,Auto"), Children = { SelectButton, CloseButton } };
        Grid.SetColumn(CloseButton, 1);
        Child = content;
    }

    protected override Type StyleKeyOverride => typeof(Border);

    public string Title
    {
        get => caption.Text ?? string.Empty;
        set => caption.Text = value;
    }

    /// <summary>次要文本：与标题同排但更暗更小，例如提交人。空串时整段不占位。</summary>
    public string Detail
    {
        get => detail.Text ?? string.Empty;
        set
        {
            detail.Text = value;
            detail.IsVisible = !string.IsNullOrEmpty(value);
        }
    }

    public WorkspaceTabStatus Status
    {
        get => status;
        set
        {
            if (status == value) return;
            status = value;
            statusDot.IsVisible = value != WorkspaceTabStatus.None;
            Classes.Set("success", value == WorkspaceTabStatus.Success);
            Classes.Set("pending", value == WorkspaceTabStatus.Pending);
            Classes.Set("error", value == WorkspaceTabStatus.Error);
        }
    }

    public Button SelectButton { get; }
    public Button CloseButton { get; }
}
