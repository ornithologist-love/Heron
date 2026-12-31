using System.IO.Pipes;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Server;

// One private stdio bridge per manager turn. No user MCP configuration or listening TCP port.
internal sealed class WorkflowMCP : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop;
    private readonly Task _server;
    private readonly string _name = "heron-" + Guid.NewGuid().ToString("N");
    private static string Command => Heron.AI.MAF.Hosting.Options is null ? Environment.ProcessPath! :
        Heron.AI.MAF.Hosting.Setting("relay") ?? "dotnet";
    private string[] Args => Path.GetFileNameWithoutExtension(Command).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
        ? [typeof(WorkflowMCP).Assembly.Location, "--workflow-mcp", _name] : ["--workflow-mcp", _name];
    private readonly string _serverName;
    public string ServerName => _serverName;
    public string[] ToolNames { get; }
    public object ACP => new { name = _serverName, command = Command, args = Args, env = Array.Empty<object>() };
    public object Codex => new { mcp_servers = new { heron = new { command = Command, args = Args, required = true, tool_timeout_sec = 1800 } } };

    public WorkflowMCP(AIFunction[] functions, CancellationToken token, string name = "heron")
    {
        _serverName = name;
        ToolNames = functions.Select(f => f.Name).ToArray();
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        _server = ServeAsync(functions, _stop.Token);
    }

    private async Task ServeAsync(AIFunction[] functions, CancellationToken token)
    {
        var active = new List<Task>();
        try
        {
            while (!token.IsCancellationRequested)
            {
                var pipe = new NamedPipeServerStream(_name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try
                {
                    await pipe.WaitForConnectionAsync(token);
                }
                catch
                {
                    await pipe.DisposeAsync();
                    throw;
                }
                active.Add(RunConnectionAsync(pipe, functions, token));
                active.RemoveAll(t => t.IsCompleted);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (IOException) when (token.IsCancellationRequested) { }
        finally
        {
            try { await Task.WhenAll(active); } catch { }
        }
    }

    private static async Task RunConnectionAsync(NamedPipeServerStream pipe, AIFunction[] functions, CancellationToken token)
    {
        await using (pipe)
        {
            var options = new McpServerOptions { ToolCollection = new() };
            foreach (var function in functions)
                options.ToolCollection.Add(McpServerTool.Create(function,
                    function.Name is "FindFleetSession" or "ListSessions" or "ReadSession"
                        ? new McpServerToolCreateOptions { ReadOnly = true, Destructive = false, OpenWorld = false, Idempotent = true }
                        : null));
            try
            {
                await using var server = McpServer.Create(new StreamServerTransport(pipe, pipe, "heron"), options);
                await server.RunAsync(token);
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try { await _server; }
        catch (Exception error) when (error is OperationCanceledException or IOException) { }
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
