using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Styling;
using Avalonia.Threading;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Heron.ClientControls.Graphs;

namespace Heron.ClientFramework.AI;

internal sealed class AIOrchestrationStages : ScrollViewer
{
    internal sealed record LaneItem(string Key, IReadOnlyList<string> DependsOn) : IGraphItem;
    private sealed record Card(Button Button, TextBlock Title, TextBlock Status, FluentIcon StateIcon, Border Frame);

    private readonly StackPanel _root = new() { Spacing = 12, Margin = new Thickness(10), HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Dictionary<string, Card> _cards = new(StringComparer.Ordinal);
    private string? _selected;
    private int _revision;
    protected override Type StyleKeyOverride => typeof(ScrollViewer);

    internal AIOrchestrationStages()
    {
        this.Bind(BackgroundProperty, new DynamicResourceExtension("BgContentBrush"));
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        Content = _root;
        var graphStyles = new Uri("avares://Heron.ClientControls/Themes/AutomationGraph.axaml");
        Styles.Add(new StyleInclude(graphStyles) { Source = graphStyles });
        var selected = new Style(selector => selector.OfType<Button>().Class("subagentDetails").Class("selected").Template().OfType<ContentPresenter>());
        selected.Setters.Add(new Setter(BackgroundProperty, new DynamicResourceExtension("AccentSubtleBrush")));
        selected.Setters.Add(new Setter(BorderBrushProperty, new DynamicResourceExtension("BorderSelectedBrush")));
        Styles.Add(selected);
        var selectedIcon = new Style(selector => selector.OfType<Button>().Class("subagentDetails").Class("selected").Descendant().OfType<FluentIcon>());
        selectedIcon.Setters.Add(new Setter(FluentIcon.ForegroundProperty, new DynamicResourceExtension("FgLinkBrush")));
        Styles.Add(selectedIcon);
        AutomationProperties.SetName(this, "子任务阶段图");
    }

    // Only rounds in the same recorded run have a known sequential relationship.
    // In particular, empty dependencies keep same-round workers parallel rather
    // than letting DependencyGraphPanel infer a legacy linear chain.
    internal static Dictionary<string, LaneItem> Plan(IReadOnlyList<AIOrchestrationNode> all,
        IReadOnlyList<AIOrchestrationNode> visible)
    {
        var keys = visible.Select(n => n.ID).ToHashSet(StringComparer.Ordinal);
        var priorByRun = new Dictionary<string, string>(StringComparer.Ordinal);
        var results = new Dictionary<string, LaneItem>(StringComparer.Ordinal);
        foreach (var node in all)
        {
            string? prior = null;
            if (node.Kind == "phase" && node.ParentID is { } run)
            {
                priorByRun.TryGetValue(run, out prior);
                priorByRun[run] = node.ID;
            }
            if (keys.Contains(node.ID))
                results.Add(node.ID, new(node.ID, prior != null && keys.Contains(prior) ? [prior] : []));
        }
        return results;
    }

    internal void Rebuild(IReadOnlyList<AIOrchestrationNode> all, IReadOnlyList<AIOrchestrationNode> visible,
        Action<string> pick, bool resetView)
    {
        var offset = resetView ? default : Offset;
        var revision = ++_revision;
        _root.Children.Clear();
        _cards.Clear();
        if (visible.Count == 0) return;
        var items = Plan(all, visible);
        var children = visible.Where(n => n.ParentID != null).ToLookup(n => n.ParentID!, StringComparer.Ordinal);
        var root = visible[0];
        foreach (var run in children[root.ID]) _root.Children.Add(Run(run));
        if (resetView) Offset = default;
        else if (offset != default)
            Dispatcher.UIThread.Post(() => { if (_revision == revision) Offset = offset; }, DispatcherPriority.Loaded);

        Control Run(AIOrchestrationNode run)
        {
            var phases = children[run.ID].Where(child => child.Kind == "phase").ToArray();
            if (phases.Length == 0) return Stage(run);
            // The run label is a section heading, not an extra Stage box around the lane.
            var heading = CreateCard(run, pick, stage: true);
            heading.Frame.Classes.Remove("graphStage");
            heading.Frame.HorizontalAlignment = HorizontalAlignment.Left;
            return new StackPanel { Spacing = 2, Children = { heading.Frame, Lane("automationLane", phases, Stage) } };
        }

        Control Stage(AIOrchestrationNode node)
        {
            var members = children[node.ID].Where(child => child.Kind != "phase").ToArray();
            var card = CreateCard(node, pick, stage: true);
            var body = (StackPanel)card.Frame.Child!;
            if (members.Length > 1)
            {
                var caption = new Border
                {
                    Classes = { "graphChip" }, HorizontalAlignment = HorizontalAlignment.Left,
                    Child = new TextBlock { Text = $"{members.Length} 路并行" },
                };
                body.Children.Add(new WidthNeutralDecorator { Child = caption, Margin = new Thickness(12, 0, 12, 8) });
            }
            if (members.Length > 0)
            {
                var lane = Lane("automationStage", members, member => CreateCard(member, pick, stage: false).Frame);
                lane.Margin = new Thickness(8, 0, 8, 8);
                body.Children.Add(lane);
            }
            return card.Frame;
        }

        DependencyGraphPanel Lane(string style, IEnumerable<AIOrchestrationNode> members, Func<AIOrchestrationNode, Control> render)
        {
            var panel = new DependencyGraphPanel { Classes = { style } };
            foreach (var member in members)
            {
                var child = render(member);
                if (member.Kind == "agent" && children.Contains(member.ID))
                {
                    // Keep the original 52-DIP step intact. Nested dispatches remain
                    // attached to that worker, in a separately scrollable lane.
                    var nested = new StackPanel { Spacing = 8 };
                    foreach (var run in children[member.ID]) nested.Children.Add(Run(run));
                    child = new StackPanel { Spacing = 6, Children = { child, new ScrollViewer
                    {
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                        Content = nested,
                    } } };
                }
                child.DataContext = items[member.ID];
                panel.Children.Add(child);
            }
            return panel;
        }
    }

    // Direct port of AutomationFlowView's GraphStageTemplate / GraphStepTemplate.
    // Pregel commands are intentionally replaced by a read-only details action.
    private Card CreateCard(AIOrchestrationNode node, Action<string> pick, bool stage)
    {
        var title = new TextBlock { Classes = { stage ? "stageTitle" : "stepTitle" } };
        var status = new TextBlock { Classes = { stage ? "stageState" : "stepMeta" } };
        var icon = new FluentIcon { Classes = { "stateIcon" }, IconSize = IconSize.Size16 };
        var line = new Grid { Margin = new Thickness(12, 0, 8, 0), ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = stage ? 8 : 10, Children = { icon } };
        var button = new Button
        {
            Classes = { "graphAction", "iconOnly", "subagentDetails" },
            Content = new FluentIcon { Icon = Icon.DocumentText, IconSize = IconSize.Size16 },
        };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = stage ? 8 : 4, VerticalAlignment = VerticalAlignment.Center };
        if (stage) actions.Children.Add(status);
        actions.Children.Add(button);
        Control caption = stage ? title : new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { title, status } };
        Grid.SetColumn(caption, 1);
        Grid.SetColumn(actions, 2);
        line.Children.Add(caption);
        line.Children.Add(actions);
        if (!stage) line.Classes.Add("stepHeader");
        var frame = new Border { Classes = { stage ? "graphStage" : "graphStep" }, MinWidth = stage ? 236 : 0,
            Child = stage ? new StackPanel { Children = { new WidthNeutralDecorator { Height = 40, Child = line } } } : line };
        // Keep the caption clickable without putting another button or hover background around it.
        caption.PointerPressed += (_, e) => { if (e.GetCurrentPoint(caption).Properties.IsLeftButtonPressed) pick(node.ID); };
        button.Click += (_, _) => pick(node.ID);
        return _cards[node.ID] = new(button, title, status, icon, frame);
    }

    internal static string? PhaseStatus(IEnumerable<AIOrchestrationNode> members)
    {
        var states = members.ToArray();
        if (states.Any(n => n.Status is "running" or "approved")) return "running";
        if (states.Any(n => n.IsBusy)) return "waiting";
        if (states.Any(n => n.Status is "failed" or "rejected" or "denied")) return "failed";
        if (states.Any(n => n.HasIssue)) return "interrupted";
        return states.Length > 0 && states.All(n => n.Status == "completed") ? "completed" : null;
    }

    internal void Update(AIOrchestrationNode node)
    {
        if (!_cards.TryGetValue(node.ID, out var card)) return;
        var (state, icon, label) = node.Status switch
        {
            "running" or "approved" => ("running", Icon.ArrowSync, "进行中"),
            "completed" => ("succeeded", Icon.CheckmarkCircle, "已完成"),
            "failed" => ("failed", Icon.DismissCircle, "失败"),
            "rejected" or "denied" => ("failed", Icon.DismissCircle, "已拒绝"),
            "interrupted" or "cancelled" => ("cancelled", Icon.RecordStop, "已中断"),
            "waiting" => ("pending", Icon.Clock, "等待"),
            _ => ("pending", Icon.Clock, ""),
        };
        var accessibleName = $"查看详情：{node.Title}" + (label.Length == 0 ? "" : $" · {label}");
        if (AutomationProperties.GetName(card.Button) == accessibleName) return;
        card.Title.Text = node.Title;
        card.Status.Text = label;
        card.Status.IsVisible = label.Length > 0;
        card.StateIcon.Icon = icon;
        foreach (var key in new[] { "pending", "running", "succeeded", "failed", "cancelled" })
        {
            card.Frame.Classes.Set(key, key == state);
            card.Status.Classes.Set(key, key == state);
            card.StateIcon.Classes.Set(key, key == state);
        }
        AutomationProperties.SetName(card.Button, accessibleName);
        ToolTip.SetTip(card.Button, accessibleName);
        ToolTip.SetTip(card.Title, node.Title);
    }

    internal void Select(string? id)
    {
        if (_selected != null && _cards.TryGetValue(_selected, out var previous)) previous.Button.Classes.Remove("selected");
        _selected = id;
        if (id != null && _cards.TryGetValue(id, out var next)) next.Button.Classes.Set("selected", true);
    }
}
