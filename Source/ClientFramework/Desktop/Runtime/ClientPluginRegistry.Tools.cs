using System.Text.Json;
using System.Text.RegularExpressions;
using Heron.ClientFramework.Abstractions;

namespace Heron.ClientFramework.Runtime;

public sealed partial class ClientPluginRegistry
{
    private sealed record Entry(string Owner, ClientAgentTool Tool, Guid ID, CancellationTokenSource Lifetime);
    private readonly Dictionary<string, Entry> _tools = new(StringComparer.OrdinalIgnoreCase);

    public IDisposable RegisterTool(string owner, ClientAgentTool tool)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tool.Description);
        if (!Regex.IsMatch(tool.Name, @"\A[a-z][a-z0-9_]{0,63}\z") ||
            tool.Name.StartsWith("mcp_", StringComparison.Ordinal) ||
            tool.Name.StartsWith("file_access_", StringComparison.Ordinal) ||
            tool.Parameters.ValueKind != JsonValueKind.Object ||
            !tool.Parameters.TryGetProperty("type", out var type) || type.GetString() != "object")
            throw new ArgumentException("Invalid tool name or JSON schema.");
        var lifetime = new CancellationTokenSource();
        lock (_tools)
        {
            if (!_tools.TryAdd(tool.Name, new(owner, tool with { Parameters = tool.Parameters.Clone() }, Guid.NewGuid(), lifetime)))
            {
                lifetime.Dispose();
                throw new InvalidOperationException($"Duplicate tool '{tool.Name}'.");
            }
        }
        return new Registration(() =>
        {
            lock (_tools) _tools.Remove(tool.Name);
            lifetime.Cancel();
            lifetime.Dispose();
        });
    }

    async Task<JsonElement> IClientToolCatalog.DispatchAsync(JsonElement request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Entry entry;
        CancellationTokenSource linked;
        var remote = request.TryGetProperty("remote", out var flag) && flag.GetBoolean();
        var workspace = request.GetProperty("workspace").GetString()!;
        if (!Path.IsPathFullyQualified(workspace)) throw new UnauthorizedAccessException();
        lock (_tools)
        {
            if (request.GetProperty("action").GetString() == "list")
                return JsonSerializer.SerializeToElement(_tools.Values.Where(e => IsOwnerVisible(e.Owner) && (!remote || e.Tool.AllowRemote))
                    .Select(e => new { id = e.ID, name = e.Tool.Name, description = e.Tool.Description,
                        parameters = e.Tool.Parameters, readOnly = e.Tool.ReadOnly, alwaysVisible = e.Tool.AlwaysVisible, allowRemote = e.Tool.AllowRemote }));
            if (request.GetProperty("action").GetString() != "invoke" ||
                !_tools.TryGetValue(request.GetProperty("name").GetString()!, out entry!) ||
                (remote && !entry.Tool.AllowRemote) || !IsOwnerVisible(entry.Owner) || entry.ID != request.GetProperty("id").GetGuid())
                throw new UnauthorizedAccessException();
            linked = CancellationTokenSource.CreateLinkedTokenSource(token, entry.Lifetime.Token);
        }
        using (linked)
        {
            var result = await entry.Tool.InvokeAsync(workspace, request.GetProperty("arguments"), linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            if (!IsOwnerVisible(entry.Owner)) throw new UnauthorizedAccessException();
            return result;
        }
    }
}
