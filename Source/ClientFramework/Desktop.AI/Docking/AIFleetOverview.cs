using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using FluentIcons.Common;
using Heron.ClientControls.Files;
using Heron.ClientControls.Graphs;
using Heron.ClientControls.Tabs;
using HeronAI.Sidebar;

namespace Heron.ClientFramework.AI;

internal sealed class AIFleetOverview : ScrollViewer
{
    internal sealed record Lane(string ID, string Name, string? Color, string? Icon, Session[] Sessions);
    internal sealed record Session(string ID, string Title, bool Leader, string? Status, AIOrchestrationNode[] Tasks)
    {
        internal AIOrchestrationNode Card => new(ID, null, "session", Title, Status, null, ID);
        internal bool Active => Card.IsBusy || Tasks.Any(n => n.IsBusy);
        internal bool Issue => Card.HasIssue || Tasks.Any(n => n.HasIssue);
    }

    private readonly StackPanel _root = new() { Spacing = 10, Margin = new Thickness(8, 2, 8, 12) };
    private readonly HashSet<string> _closed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Button> _actions = new(StringComparer.Ordinal);
    private readonly Action<string> _pick, _open;
    private string? _selected;
    protected override Type StyleKeyOverride => typeof(ScrollViewer);
    internal string State { get; private set; } = "";

    internal AIFleetOverview(Action<string> pick, Action<string> open)
    {
        _pick = pick;
        _open = open;
        this.Bind(BackgroundProperty, new DynamicResourceExtension("BgContentBrush"));
        HorizontalScrollBarVisibility = VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        AutomationProperties.SetName(this, Tr("tasks.lanes"));
        Content = _root;
        AIOrchestrationStages.AddSelectionStyle(Styles);
    }

    // Keep one entry for an in-lane delivery. Neither a shared Fleet nor an @ reference
    // is evidence that a member has been sent anything.
    internal static Session[] Project(Lane lane, string? query, AIOrchestrationFilter filter, AIOrchestrationSource source)
    {
        query = query?.Trim();
        bool Matches(string? value) => string.IsNullOrEmpty(query) || value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
        bool Accept(AIOrchestrationNode n) => filter switch
        {
            AIOrchestrationFilter.Active => n.IsBusy,
            AIOrchestrationFilter.Issues => n.HasIssue,
            _ => true,
        };
        var sent = lane.Sessions.SelectMany(s => s.Tasks.Where(n => n.Operation == "FleetSend" && n.DeliveryID != null)
            .Select(n => (s.ID, n.SessionID, n.DeliveryID))).ToHashSet();
        var result = new List<Session>();
        foreach (var session in lane.Sessions)
        {
            var byName = Matches(lane.Name) || Matches(session.Title);
            var tasks = session.Tasks.Where(n =>
                    (source == AIOrchestrationSource.All || n.IsFleet == (source == AIOrchestrationSource.Fleet)) &&
                    Accept(n) && (byName || Matches(n.Title) || Matches(n.Summary) || Matches(n.Operation)) &&
                    !(n.Operation == "FleetReceive" && sent.Contains((n.SessionID!, session.ID, n.DeliveryID))))
                .Select(n => n with { OwnerID = session.ID, DetailID = n.ID, ID = session.ID + "/" + n.ID }).ToArray();
            if (tasks.Length > 0 || byName && source == AIOrchestrationSource.All && Accept(session.Card))
                result.Add(session with { Tasks = tasks });
        }
        return [.. result];
    }

    internal AIOrchestrationNode[] Render(Lane[] lanes, string? query, AIOrchestrationFilter filter,
        AIOrchestrationSource source, bool reset)
    {
        _root.Children.Clear();
        _actions.Clear();
        if (reset) Offset = default;
        var filtered = !string.IsNullOrWhiteSpace(query) || filter != AIOrchestrationFilter.All || source != AIOrchestrationSource.All;
        var visible = new List<Session>();
        foreach (var lane in lanes)
        {
            var sessions = Project(lane, query, filter, source);
            if (sessions.Length == 0) continue;
            visible.AddRange(sessions);
            _root.Children.Add(BuildLane(lane, sessions, filtered));
        }
        State = lanes.Length == 0 ? Tr("tasks.noFleets") : visible.Count == 0 ? Tr("tasks.noMatch") :
            Tr("tasks.overviewCount", _root.Children.Count, visible.Count, visible.Count(s => s.Active), visible.Count(s => s.Issue));
        Select(_selected);
        return visible.SelectMany(s => s.Tasks).ToArray();
    }

    private Control BuildLane(Lane lane, Session[] sessions, bool filtered)
    {
        var row = new AISidebarRow("fleet", lane.Name, Icon: lane.Icon) { FleetColor = lane.Color };
        var title = GitHistoryLayout.Label(lane.Name, "FgPrimaryBrush", 13, true);
        var metrics = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        metrics.Children.Add(GitHistoryLayout.Label(Tr("tasks.laneCount", sessions.Length), "FgMetaBrush", 11));
        var active = sessions.Count(s => s.Active);
        var issues = sessions.Count(s => s.Issue);
        if (active != 0) metrics.Children.Add(GitHistoryLayout.Label(Tr("tasks.laneActive", active), "InfoFgBrush", 11, true));
        if (issues != 0) metrics.Children.Add(GitHistoryLayout.Label(Tr("tasks.laneIssues", issues), "DangerFgBrush", 11, true));
        var toggle = WorkspaceHeaderTab.Tool(Icon.ChevronDown, lane.Name, 12);
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 8 };
        header.Children.Add(WorkspaceSidebarView.FleetIcon(row));
        Grid.SetColumn(title, 1);
        Grid.SetColumn(metrics, 2);
        Grid.SetColumn(toggle, 3);
        header.Children.Add(title);
        header.Children.Add(metrics);
        header.Children.Add(toggle);
        var box = new StackPanel { Children = { DockChrome.Toolbar(header, new Thickness(10, 4, 5, 4)) } };
        void Expand(bool expanded)
        {
            toggle.Content = DockChrome.Glyph(expanded ? Icon.ChevronDown : Icon.ChevronRight, 12);
            var label = Tr(expanded ? "tasks.collapseLane" : "tasks.expandLane", lane.Name);
            AutomationProperties.SetName(toggle, label);
            ToolTip.SetTip(toggle, label);
            if (expanded && box.Children.Count == 1) box.Children.Add(BuildGraph(sessions));
            if (box.Children.Count > 1) box.Children[1].IsVisible = expanded;
        }
        toggle.Click += (_, _) =>
        {
            var expand = box.Children.Count == 1 || !box.Children[1].IsVisible;
            if (expand) _closed.Remove(lane.ID); else _closed.Add(lane.ID);
            Expand(expand);
        };
        Expand(filtered || !_closed.Contains(lane.ID));
        var frame = new Border { Child = box, CornerRadius = new CornerRadius(6), ClipToBounds = true,
            BorderThickness = new Thickness(1) };
        frame.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("BorderDefaultBrush"));
        return frame;
    }

    private Control BuildGraph(Session[] sessions)
    {
        var panel = new DependencyGraphPanel
        {
            Classes = { "automationLane" }, FitNodeWidths = false, NodeSpacing = 18, ConnectorAnchorY = 26,
            NodeWidth = 214, MaxNodeWidth = 252, Margin = new Thickness(12, 10),
        };
        var leader = sessions.FirstOrDefault(s => s.Leader);
        var links = leader?.Tasks.Where(t => t.Operation == "FleetSend" && sessions.Any(s => !s.Leader && s.ID == t.SessionID))
            .DistinctBy(t => t.SessionID).ToDictionary(t => t.SessionID!) ?? [];
        foreach (var session in sessions)
        {
            var card = CreateCard(session.Card, Tr(session.Leader ? "tasks.leader" : "tasks.member"), _open);
            var linked = links.TryGetValue(session.ID, out var message);
            var group = new StackPanel { Spacing = 3, Children = { card.Frame },
                DataContext = new AIOrchestrationStages.LaneItem(session.ID, linked ? [leader!.ID] : []) };
            if (linked) group.Children.Add(Delivery(message!));
            panel.Children.Add(group);
            foreach (var task in session.Tasks)
            {
                if (session.Leader && task.SessionID != null && links.GetValueOrDefault(task.SessionID) == task) continue;
                var child = CreateCard(task, AIOrchestrationView.KindLabel(task), _pick);
                child.Frame.DataContext = new AIOrchestrationStages.LaneItem(task.ID, [session.ID]);
                panel.Children.Add(child.Frame);
                _actions[task.ID] = child.Button;
            }
        }
        return panel;
    }

    private static AIOrchestrationCard CreateCard(AIOrchestrationNode node, string caption, Action<string> action)
    {
        var card = new AIOrchestrationCard(node.ID, action);
        card.Update(node, caption);
        if (node.Summary is { Length: > 0 }) ToolTip.SetTip(card.Frame, node.Summary);
        card.Caption.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(card.Caption).Properties.IsLeftButtonPressed) action(node.ID);
        };
        return card;
    }

    private Button Delivery(AIOrchestrationNode message)
    {
        var summary = message.Summary ?? AIOrchestrationView.KindLabel(message);
        var text = GitHistoryLayout.Label(summary, "FgSecondaryBrush", 11);
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        var state = GitHistoryLayout.Label(AIOrchestrationView.StatusLabel(message) ?? "", AIOrchestrationView.StatusBrush(message), 11);
        var line = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 5 };
        line.Children.Add(DockChrome.Glyph(Icon.DocumentText, 12));
        Grid.SetColumn(text, 1);
        Grid.SetColumn(state, 2);
        line.Children.Add(text);
        line.Children.Add(state);
        var button = new Button { Classes = { "graphAction", "subagentDetails" }, Content = line,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(button, Tr("tasks.detailNamed", message.Title));
        ToolTip.SetTip(button, summary);
        button.Click += (_, _) => _pick(message.ID);
        return _actions[message.ID] = button;
    }

    internal void Select(string? id)
    {
        if (_selected != null && _actions.TryGetValue(_selected, out var previous)) previous.Classes.Remove("selected");
        _selected = id;
        if (id != null && _actions.TryGetValue(id, out var next)) next.Classes.Set("selected", true);
    }
}
