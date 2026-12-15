using System.IO.Pipes;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Server;

// One private stdio bridge per manager turn. No user MCP configuration or listening TCP port.
internal sealed class WorkflowMCP : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop;
    private readonly Task _server;
    private readonly string _name = "heron-" + Guid.NewGuid().ToString("N");
    private static string Command => Environment.ProcessPath!;
    private string[] Args => Path.GetFileNameWithoutExtension(Command).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
        ? [typeof(WorkflowMCP).Assembly.Location, "--workflow-mcp", _name] : ["--workflow-mcp", _name];
    public object ACP => new { name = "heron", command = Command, args = Args, env = Array.Empty<object>() };
    public object Codex => new { mcp_servers = new { heron = new { command = Command, args = Args, required = true, tool_timeout_sec = 1800 } } };

    public WorkflowMCP(AIFunction[] functions, CancellationToken token)
    {
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        _server = ServeAsync(functions, _stop.Token);
    }

    private async Task ServeAsync(AIFunction[] functions, CancellationToken token)
    {
        var options = new McpServerOptions { ToolCollection = new() };
        foreach (var function in functions)
            options.ToolCollection.Add(McpServerTool.Create(function));
        await using var pipe = new NamedPipeServerStream(_name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.WaitForConnectionAsync(token);
        await using var server = McpServer.Create(new StreamServerTransport(pipe, pipe, "heron"), options);
        await server.RunAsync(token);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try { await _server; }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        finally { _stop.Dispose(); }
    }

    public static async Task RelayAsync(string name)
    {
        if (!name.StartsWith("heron-", StringComparison.Ordinal) || !Guid.TryParseExact(name[6..], "N", out _)) return;
        await using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(10000);
        var input = Console.OpenStandardInput().CopyToAsync(pipe);
        var output = pipe.CopyToAsync(Console.OpenStandardOutput());
        await await Task.WhenAny(input, output);
    }
}
