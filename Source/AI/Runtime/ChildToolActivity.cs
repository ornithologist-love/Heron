using Microsoft.Extensions.AI;

// One tracker per child invocation. Only known resource names are safe to show in a live card.
internal sealed class ChildToolActivity(ITurnChannel channel, string parent, CancellationToken token) : IDisposable
{
    private readonly Dictionary<string, (string Name, string? Detail)> _pending = new(StringComparer.Ordinal);

    public void Start(FunctionCallContent call)
    {
        var key = call.Name switch
        {
            "read" or "read_lines" or "file_access_read" or "file_access_read_lines" or "file_access_write" or
                "file_access_edit" or "file_access_delete" => "fileName",
            "ls" or "grep" or "file_access_ls" or "file_access_grep" => "directory",
            "load_skill" => "skillName",
            "read_skill_resource" => "resourceName",
            _ => null
        };
        var detail = key != null && call.Arguments?.TryGetValue(key, out var value) == true ? value?.ToString() : null;
        if (detail?.Length > 512 || detail?.Any(char.IsControl) == true) detail = null;
        _pending[call.CallId] = (call.Name, detail);
        channel.Activity($"{parent}/{call.CallId}", call.Name, "running", parent, detail);
    }

    public void Observe(ChatMessage[] history)
    {
        if (_pending.Count == 0) return;
        foreach (var result in history.SelectMany(m => m.Contents).OfType<FunctionResultContent>())
            Finish(result.CallId, result.Exception == null ? "completed" : "failed");
    }

    public void Finish(string callId, string status)
    {
        if (_pending.Remove(callId, out var tool))
            channel.Activity($"{parent}/{callId}", tool.Name, status, parent, tool.Detail);
    }

    public void FinishAll(string status)
    {
        foreach (var id in _pending.Keys.ToArray()) Finish(id, status);
    }

    public void Dispose() => FinishAll(token.IsCancellationRequested ? "interrupted" : "failed");
}
