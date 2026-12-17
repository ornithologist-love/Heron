using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
#pragma warning disable MAAI001

// Workers without shell authority still need scoped reads. Reuse the SDK's path checks.
internal sealed class ReadOnlyWorkspace(AgentFileStore files) : AIContextProvider, IDisposable
{
    private sealed class Named(AIFunction tool, string name) : DelegatingAIFunction(tool)
    {
        public override string Name => name;
    }

    public static ValueTask<bool> ApproveRead(ToolAutoApprovalRuleContext context) =>
        new(context.FunctionCallContent.Name is "read" or "read_lines" or "ls" or "grep");

    private readonly FileAccessProvider _reader = new(files, new() { DisableWriteTools = true });

    protected override async ValueTask<AIContext> ProvideAIContextAsync(InvokingContext context, CancellationToken token)
    {
        var source = await _reader.InvokingAsync(context, token);
        var tools = new List<AITool>();
        foreach (var tool in source.Tools?.OfType<AIFunction>() ?? [])
        {
            var name = tool.Name switch
            {
                "file_access_read" => "read",
                "file_access_read_lines" => "read_lines",
                "file_access_ls" => "ls",
                "file_access_grep" => "grep",
                _ => null
            };
            if (name != null) tools.Add(new Named(tool, name));
        }
        return new AIContext { Tools = tools };
    }

    public void Dispose() => _reader.Dispose();
}
