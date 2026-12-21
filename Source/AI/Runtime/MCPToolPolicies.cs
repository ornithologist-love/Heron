// User preferences live outside provider manifests and OAuth state. A rule stores
// exceptions to its default so that absent tools keep their settings on reconnect.
internal sealed record MCPToolRule(bool AllowNew, string[] Exceptions)
{
    public static readonly MCPToolRule Default = new(true, []);
    public bool Allows(string name) => AllowNew != Exceptions.Contains(name, StringComparer.Ordinal);
}

internal sealed class MCPToolPolicies(string file)
{
    private readonly object _gate = new();
    private volatile Dictionary<string, MCPToolRule> _rules = new(
        TurnStore.Read<Dictionary<string, MCPToolRule>>(file) ?? [], StringComparer.OrdinalIgnoreCase);

    public MCPToolRule Get(string server) => _rules.GetValueOrDefault(server, MCPToolRule.Default);

    public void Set(string server, MCPToolRule rule)
    {
        lock (_gate)
        {
            var next = new Dictionary<string, MCPToolRule>(_rules, StringComparer.OrdinalIgnoreCase);
            if (rule.AllowNew && rule.Exceptions.Length == 0) next.Remove(server);
            else next[server] = rule;
            TurnStore.Write(file, next);
            _rules = next;
        }
    }
}
