using System.Text.Json;
using System.Text.RegularExpressions;
using Heron.AI.Workflow;
using Microsoft.Extensions.AI;

// One catalog per agent run. The SDK retains the original functions and approval wrappers.
internal sealed class ToolExposure
{
    private readonly HashSet<string> _visible = new(StringComparer.Ordinal);
    private volatile AITool[] _catalog = [];
    public readonly AIFunction SearchTool;

    public ToolExposure() => SearchTool = AIFunctionFactory.Create(Search, name: "tool_search",
        description: "Find deferred tools by name or keywords (sidebar, automation, desktop plugins, MCP connectors). Matches become callable next step. Use web_search for the public web if available.");

    public void Show(IEnumerable<string> names) => _visible.UnionWith(names);

    public bool Visible(AITool tool)
    {
        lock (_visible) return _visible.Contains(tool.Name);
    }

    // A fixed role has no search step. Seed names only, so the live MCP catalog
    // still supplies the function, refresh generation and approval wrapper.
    public void BindFixedTools(AgentDefinition role)
    {
        if (role.AllowedTools is { } names && !role.Allows(SearchTool.Name))
            _visible.UnionWith(names);
    }

    public bool Scheduled { get; init; }
    private bool Direct(AITool tool) =>
        (Scheduled && tool.Name is "cancel_schedule" or "list_schedules") ||
        tool.Name.StartsWith("file_access_", StringComparison.Ordinal) ||
        tool.Name is "exec_command" or "write_stdin" or "apply_patch" or "view_image" or SessionPlan.ToolName or
            "read" or "read_lines" or "ls" or "grep" or "run_shell" or "web_search" or "web_fetch" or
            "load_skill" or "read_skill_resource" or "run_skill_script" or
            "Spawn" or "Wait" or "Fanout" or "ContinueAgent" or "Handoff" or "GroupChat" or "ListAgentTargets" or
            "ListSessions" or "ReadSession" or "FindFleetSession" or "SendFleetMessage" or "ForwardFleetMessage";

    public IList<AITool> Select(IList<AITool> tools, IEnumerable<AITool> external, AgentDefinition role)
    {
        // Explicit lists without discovery already define a small fixed interface.
        if (!tools.Any(t => t.Name == SearchTool.Name)) return tools;
        var deferred = tools.Where(t => t.Name != SearchTool.Name && !Direct(t))
            .Concat(external.Where(t => role.Allows(t.Name) && !tools.Any(visible => visible.Name == t.Name && Direct(visible))))
            .DistinctBy(t => t.Name).ToArray();
        _catalog = deferred;
        return tools.Where(t => t.Name == SearchTool.Name ? deferred.Length != 0 : Direct(t) || Visible(t)).ToList();
    }

    private static IEnumerable<string> Terms(string text) =>
        Regex.Matches(text.ToLowerInvariant(), @"[a-z0-9]+|[\u4e00-\u9fff]")
            .Select(m => m.Value);

    private static string Keywords(string name) => name switch
    {
        _ when name.StartsWith("todos_") => "todo plan 待办 计划",
        _ when name.Contains("_skill_") => "技能",
        _ when name.Contains("automation") => "automation schedule 自动化 定时",
        "sidebar_open" => "侧栏",
        _ => ""
    };

    private string Search(string query)
    {
        var terms = Terms(query).Distinct().ToArray();
        if (terms.Length == 0) return "Enter tool keywords.";
        var docs = _catalog.Select(t => (Tool: t, Words: Terms(
            $"{t.Name} {t.Name} {Keywords(t.Name)} {t.Description}").ToArray())).ToArray();
        if (docs.Length == 0) return "[]";
        // BM25, with extra weight for names and exact lookup for known functions.
        var average = docs.Average(d => d.Words.Length);
        var scores = new double[docs.Length];
        foreach (var term in terms)
        {
            var counts = docs.Select(d => d.Words.Count(w => w == term)).ToArray();
            var frequency = counts.Count(n => n > 0);
            var idf = Math.Log(1 + (docs.Length - frequency + .5) / (frequency + .5));
            for (var i = 0; i < docs.Length; i++)
                if (counts[i] > 0)
                    scores[i] += idf * counts[i] * 2.2 / (counts[i] + 1.2 * (.25 + .75 * docs[i].Words.Length / average));
        }
        var exact = docs.FirstOrDefault(d => d.Tool.Name.Equals(query.Trim(), StringComparison.OrdinalIgnoreCase)).Tool;
        AITool[] matches = exact != null ? [exact] : docs.Select((d, i) => (d.Tool, Score: scores[i]))
            .Where(d => d.Score > 0).OrderByDescending(d => d.Score).ThenBy(d => d.Tool.Name, StringComparer.Ordinal)
            .Take(6).Select(d => d.Tool).ToArray();
        lock (_visible) _visible.UnionWith(matches.Select(t => t.Name));
        return JsonSerializer.Serialize(matches.Select(t => new { t.Name, t.Description }), Bridge.Json);
    }
}
