using System.Text;
using System.Text.Json;
using Heron.AI.MAF;
using Microsoft.Extensions.AI;

// One MAF turn may need several AG-UI runs. Only the adapter's wire names can request
// local execution. A server tool with the same public name must stay remote.
internal sealed class AGUIClientTools
{
    private sealed record Call(string ID, string WireName, string LocalName, string? Parent)
    {
        public StringBuilder Arguments { get; } = new();
        public bool Ended { get; set; }
    }

    private static readonly JsonSerializerOptions ArgumentsJson = new() { AllowDuplicateProperties = false };
    private readonly string _thread = Guid.NewGuid().ToString("D");
    private readonly string _prefix = "local_" + Guid.NewGuid().ToString("N")[..12] + "_";
    private readonly Dictionary<string, string> _aliases = new(StringComparer.Ordinal);
    private readonly List<JsonElement> _messages = [];
    private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Call> _calls = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private AGUITool[] _tools = [];
    private bool _finished;

    public string Begin(ChatMessage[] history, AIFunctionDeclaration[] tools, string instructions, bool newThread)
    {
        var start = Array.FindLastIndex(history, m => m.Role == ChatRole.Assistant) + 1;
        if (_messages.Count == 0)
        {
            if (instructions.Length != 0) Add("system", instructions);
            if (newThread)
                foreach (var item in history.Take(start))
                    if ((item.Role == ChatRole.User || item.Role == ChatRole.Assistant) && item.Text.Length != 0)
                        Add(item.Role.Value, item.Text);
        }
        if (_calls.Count != 0)
        {
            var results = history.Skip(start).SelectMany(m => m.Contents).OfType<FunctionResultContent>()
                .ToDictionary(r => r.CallId, StringComparer.Ordinal);
            foreach (var call in _calls.Values)
            {
                if (!results.TryGetValue(call.ID, out var result))
                    throw new ExternalAgentException("未收到本轮本地工具结果。");
                var content = result.Exception != null ? "Tool execution failed." :
                    result.Result as string ?? JsonSerializer.Serialize(result.Result, Bridge.Json);
                _messages.Add(JsonSerializer.SerializeToElement(new {
                    id = Guid.NewGuid().ToString("D"), role = "tool", toolCallId = call.ID, content
                }));
            }
            _calls.Clear();
        }
        var message = string.Join("\n", history.Skip(start).Where(m => m.Role == ChatRole.User).Select(m => m.Text));
        if (message.Length != 0) Add("user", message);
        _finished = false;
        _names.Clear();
        _tools = tools.Select(t =>
        {
            if (!_aliases.TryGetValue(t.Name, out var name))
            {
                name = _prefix + _aliases.Count + "_" + t.Name;
                if (name.Length > 64) name = name[..64];
                _aliases.Add(t.Name, name);
            }
            _names.Add(name, t.Name);
            return new AGUITool(name, t.Description ?? "", t.JsonSchema);
        }).ToArray();
        return message;
    }

    private void Add(string role, string content) =>
        _messages.Add(JsonSerializer.SerializeToElement(new { id = Guid.NewGuid().ToString("D"), role, content }));

    public AGUIRunInput Input(string? threadId, string runId, string model) =>
        new(threadId ?? _thread, runId, [.. _messages], _tools) { ForwardedProps = new { model } };

    public bool Receive(string type, string id, string? name, string? parent, string? delta)
    {
        if (type == "TOOL_CALL_START" && name != null && _names.TryGetValue(name, out var local))
        {
            if (_finished || id.Length > 256 || id.Any(char.IsControl) || parent is { Length: > 256 } || !_seen.Add(id))
                throw InvalidCall();
            _calls.Add(id, new(id, name, local, parent));
            return true;
        }
        if (!_calls.TryGetValue(id, out var call))
        {
            _seen.Add(id);
            return false;
        }
        if (_finished || call.Ended || name != null && name != call.WireName) throw InvalidCall();
        switch (type)
        {
            case "TOOL_CALL_ARGS" when delta != null && call.Arguments.Length + delta.Length <= 65536:
                call.Arguments.Append(delta);
                return true;
            case "TOOL_CALL_END":
                call.Ended = true;
                return true;
            default:
                // A server-supplied result would make the owner of this call ambiguous.
                throw InvalidCall();
        }
    }

    public void Finish() => _finished = true;

    // Validate the entire batch before handing any call to the MAF approval and execution loop.
    public FunctionCallContent[] Calls()
    {
        if (_calls.Count == 0) return [];
        if (!_finished || _calls.Values.Any(c => !c.Ended)) throw InvalidCall();
        var calls = new List<FunctionCallContent>();
        foreach (var group in _calls.Values.GroupBy(c => c.Parent))
        {
            var toolCalls = new List<object>();
            foreach (var call in group)
            {
                var arguments = call.Arguments.Length == 0 ? "{}" : call.Arguments.ToString();
                try
                {
                    var args = JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments, ArgumentsJson) ?? throw InvalidCall();
                    calls.Add(new(call.ID, call.LocalName, args));
                }
                catch (JsonException) { throw InvalidCall(); }
                toolCalls.Add(new { id = call.ID, type = "function", function = new { name = call.WireName, arguments } });
            }
            _messages.Add(JsonSerializer.SerializeToElement(new {
                id = group.Key ?? Guid.NewGuid().ToString("D"), role = "assistant", toolCalls
            }));
        }
        return [.. calls];
    }

    private static ExternalAgentException InvalidCall() => new("AG-UI 本地工具调用不完整、重复或与远端结果冲突，已停止执行。");
}
