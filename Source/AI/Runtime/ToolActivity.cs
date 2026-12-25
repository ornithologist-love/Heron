using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using System.Text.Json;
using System.Text.RegularExpressions;

// Root calls share their ID with the approval row. Child IDs are scoped to the worker.
internal sealed class ToolActivity(ITurnChannel channel, string? parent, CancellationToken token) : IDisposable
{
    private readonly Dictionary<string, (string Name, string? Detail)> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AppliedPatch> _patches = new(StringComparer.Ordinal);

    public void Applied(string callId, AppliedPatch patch) => _patches[callId] = patch;

    private string ID(string callId) => parent == null ? callId : $"{parent}/{callId}";

    public AIFunction Interruptible(AIFunction inner) => channel is BrowserRun web ? new InterruptibleTool(inner, this, web, parent) : inner;

    private sealed class InterruptibleTool(AIFunction inner, ToolActivity activity, BrowserRun web, string? parent) : DelegatingAIFunction(inner)
    {
        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            if (FunctionInvokingChatClient.CurrentContext?.CallContent is not { } call)
                return await base.InvokeCoreAsync(arguments, cancellationToken);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var id = activity.ID(call.CallId);
            web.TrackCall(id, stop);
            web.ToolRow(id, Name, "running", parent, null, null, null);
            try { return await base.InvokeCoreAsync(arguments, stop.Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                activity.Finish(call.CallId, "interrupted");
                return "Tool interrupted by the user. Do not retry without a new request.";
            }
            finally
            {
                web.TrackCall(id, null);
                web.DisableInterrupt(id);
            }
        }
    }

    public void Start(FunctionCallContent call)
    {
        var key = call.Name switch
        {
            "read" or "read_lines" or "file_access_read" or "file_access_read_lines" or "file_access_write" or
                "file_access_edit" or "file_access_delete" => "fileName",
            "ls" or "grep" or "file_access_ls" or "file_access_grep" => "directory",
            "load_skill" => "skillName",
            "view_image" => "path",
            "read_skill_resource" => "resourceName",
            _ => null
        };
        var detail = key != null && call.Arguments?.TryGetValue(key, out var value) == true ? value?.ToString() : null;
        if (detail?.Length > 512 || detail?.Any(char.IsControl) == true) detail = null;
        _pending[call.CallId] = (call.Name, detail);
        if (channel is BrowserRun web)
            web.ToolRow(ID(call.CallId), call.Name, "running", parent, detail,
                Preview(call.Arguments ?? new Dictionary<string, object?>(), call.Name == SessionPlan.ToolName ? 32768 : 4096), null);
        else channel.Activity(ID(call.CallId), call.Name, "running", parent, detail);
    }

    public void Observe(ChatMessage[] history)
    {
        if (_pending.Count == 0) return;
        foreach (var result in history.SelectMany(m => m.Contents).OfType<FunctionResultContent>())
            Finish(result.CallId, result.Exception == null ? "completed" : "failed", result);
    }

    public void Finish(string callId, string status, FunctionResultContent? result = null)
    {
        if (!_pending.Remove(callId, out var tool)) return;
        _patches.TryRemove(callId, out var patch);
        if (channel is BrowserRun web && result != null)
            web.ToolRow(ID(callId), tool.Name, status, parent, tool.Detail, null,
                Preview(result.Result ?? (result.Exception == null ? "（无输出）" :
                    result.Exception is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException
                        ? RedactPreview(result.Exception.Message, 512) : "工具执行失败")),
                patch: status == "completed" ? patch : null,
                presentation: status == "completed" ? ToolPresentation.Create(tool.Name, tool.Detail, result.Result) : null);
        else channel.Activity(ID(callId), tool.Name, status, parent, tool.Detail);
    }

    private static readonly JsonSerializerOptions PreviewJson = new(Bridge.Json)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All)
    };

    internal static string Preview(object value, int limit = 4096)
    {
        try
        {
            var text = value switch
            {
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } e => e.GetString()!,
                _ => JsonSerializer.Serialize(value, PreviewJson)
            };
            if (text.Length == 0) return "（无输出）";
            return RedactPreview(text, limit);
        }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
            return "（无法预览）";
        }
    }

    internal static string RedactPreview(string text, int limit)
    {
        if (text.Length > limit)
            text = text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)] + "…（已截断）";
        return Regex.Replace(text,
            """(?i)(["']?[\w-]*(?:password|secret|token|api[_-]?key|authorization|cookie)["']?\s*[:=]\s*)(?:"(?:\\.|[^"\\])*("|$)|[^,\r\n]*)""",
            "$1\"***\"", RegexOptions.NonBacktracking);
    }

    public void FinishAll(string status)
    {
        foreach (var id in _pending.Keys.ToArray()) Finish(id, status);
    }

    public void Dispose() => FinishAll(token.IsCancellationRequested ? "interrupted" : "failed");
}
