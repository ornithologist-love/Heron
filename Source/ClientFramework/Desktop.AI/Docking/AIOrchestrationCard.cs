using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Heron.ClientControls.Graphs;

namespace Heron.ClientFramework.AI;

// Both orchestration views use the same graphStage / graphStep styles as AutomationFlowView.
internal sealed class AIOrchestrationCard
{
    private readonly TextBlock _title;
    private readonly TextBlock _status;
    private readonly FluentIcon _icon = new() { Classes = { "stateIcon" }, IconSize = IconSize.Size16 };

    internal Border Frame { get; }
    internal Button Button { get; }
    internal Control Caption { get; }

    internal AIOrchestrationCard(string id, Action<string> pick, bool stage = false)
    {
        _title = new TextBlock { Classes = { stage ? "stageTitle" : "stepTitle" } };
        _status = new TextBlock { Classes = { stage ? "stageState" : "stepMeta" } };
        var line = new Grid { Margin = new Thickness(12, 0, 8, 0), ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = stage ? 8 : 10, Children = { _icon } };
        Button = new Button
        {
            Classes = { "graphAction", "iconOnly", "subagentDetails" },
            Content = new FluentIcon { Icon = Icon.DocumentText, IconSize = IconSize.Size16 },
        };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = stage ? 8 : 4, VerticalAlignment = VerticalAlignment.Center };
        if (stage) actions.Children.Add(_status);
        actions.Children.Add(Button);
        Caption = stage ? _title : new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { _title, _status } };
        Grid.SetColumn(Caption, 1);
        Grid.SetColumn(actions, 2);
        line.Children.Add(Caption);
        line.Children.Add(actions);
        if (!stage) line.Classes.Add("stepHeader");
        Frame = new Border { Classes = { stage ? "graphStage" : "graphStep" }, MinWidth = stage ? 236 : 0,
            Child = stage ? new StackPanel { Children = { new WidthNeutralDecorator { Height = 40, Child = line } } } : line };
        Button.Click += (_, _) => pick(id);
    }

    internal void Update(AIOrchestrationNode node, string? kind = null)
    {
        var (state, icon, label) = node.Status switch
        {
            "running" or "approved" => ("running", Icon.ArrowSync, "进行中"),
            "completed" => ("succeeded", Icon.CheckmarkCircle, "已完成"),
            "failed" => ("failed", Icon.DismissCircle, "失败"),
            "rejected" or "denied" => ("failed", Icon.DismissCircle, "已拒绝"),
            "interrupted" or "cancelled" => ("cancelled", Icon.RecordStop, "已中断"),
            "waiting" => ("pending", Icon.Clock, "等待"),
            _ when kind != null => ("pending", node.Kind == "main" ? Icon.Chat : Icon.Flowchart, ""),
            _ => ("pending", Icon.Clock, ""),
        };
        if (kind != null) label = label.Length == 0 ? kind : $"{kind} · {label}";
        var accessibleName = $"查看详情：{node.Title}" + (label.Length == 0 ? "" : $" · {label}");
        if (AutomationProperties.GetName(Button) == accessibleName) return;
        _title.Text = node.Title;
        _status.Text = label;
        _status.IsVisible = label.Length > 0;
        _icon.Icon = icon;
        foreach (var key in new[] { "pending", "running", "succeeded", "failed", "cancelled" })
        {
            Frame.Classes.Set(key, key == state);
            _status.Classes.Set(key, key == state);
            _icon.Classes.Set(key, key == state);
        }
        AutomationProperties.SetName(Button, accessibleName);
        ToolTip.SetTip(Button, accessibleName);
        ToolTip.SetTip(_title, node.Title);
    }
}
