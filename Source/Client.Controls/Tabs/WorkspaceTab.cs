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
    private readonly Border statusDot = new() { IsVisible = false, Classes = { "workspaceTabStatus" } };
    private WorkspaceTabStatus status;

    public WorkspaceTab(string title)
    {
        Title = title;
        Classes.Add("workspaceTab");
        var label = new Grid { ColumnDefinitions = new("Auto,*"), Children = { statusDot, caption } };
        Grid.SetColumn(caption, 1);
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
