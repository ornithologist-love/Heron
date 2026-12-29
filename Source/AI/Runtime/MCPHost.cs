using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

// Foreground turns own ordinary connections and borrow the Web host's keep-alive connections.
// Only the model-facing names and approvals belong to Heron. RPC and schema binding stay in the SDK.
internal sealed class MCPHost : AIContextProvider, IAsyncDisposable
{
    internal sealed class Connection(MCPServer server, bool managed = false)
    {
        public readonly MCPServer Server = server;
        public readonly bool Managed = managed;
        public volatile McpClient? Client;
        public string? Issue;
        public IAsyncDisposable? Subscription;
        public int Generation;
        private readonly SemaphoreSlim _refresh = new(1, 1);
        public volatile int Published = -1;
        public volatile AITool[] Tools = [];

        public async Task ConnectAsync(CancellationToken token, bool quiet = false)
        {
            try
            {
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
                startup.CancelAfter(TimeSpan.FromSeconds(30));
                Client = await McpClient.CreateAsync(Server.TransportFor(false), Managed ? new McpClientOptions
                {
                    InitializationTimeout = TimeSpan.FromSeconds(3),
                    DiscoverProbeTimeout = TimeSpan.FromSeconds(1)
                } : null, cancellationToken: startup.Token);
                Subscription = Client.RegisterNotificationHandler(NotificationMethods.ToolListChangedNotification, (_, _) =>
                {
                    Interlocked.Increment(ref Generation);
                    return ValueTask.CompletedTask;
                });
                await RefreshAsync(startup.Token);
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                await CloseAsync();
                Issue = MCPServer.ConnectionIssue(error);
                var hint = Server.AuthType == "oauth" || Server.OAuth != null ? $" Try --mcp-login {Server.ServerName}." : "";
                var message = $"MCP {Server.ServerName} unavailable ({error.GetType().Name}).{hint}";
                if (Issue != null) message = $"MCP {Server.ServerName}：{Issue}";
                if (Server.FailOnStartupError) throw new InvalidOperationException(message, error);
                if (!quiet) Console.Error.WriteLine(message);
            }
        }

        public async Task RefreshAsync(CancellationToken token)
        {
            await _refresh.WaitAsync(token);
            try { await ListAsync(token); }
            finally { _refresh.Release(); }
        }

        private async Task ListAsync(CancellationToken token)
        {
            var revision = Volatile.Read(ref Generation);
            if (Client == null || Published == revision) return;
            var listed = await Client.ListToolsAsync(cancellationToken: token);
            var prefix = Server.Prefix;
            if (listed.Select(tool => tool.Name).Distinct(StringComparer.Ordinal).Count() != listed.Count)
                throw new InvalidOperationException("Duplicate tool name.");
            Tools = listed.Select(tool => (AITool)new ApprovalRequiredAIFunction(
                new ScopedTool(tool.WithName(prefix + tool.Name), this, revision))).ToArray();
            Published = revision;
        }

        public async ValueTask CloseAsync()
        {
            Tools = [];
            Interlocked.Increment(ref Generation);
            await _refresh.WaitAsync();
            try
            {
                Tools = [];
                var client = Client;
                Client = null;
                var subscription = Subscription;
                Subscription = null;
                try { if (subscription != null) await subscription.DisposeAsync(); }
                finally { if (client != null) await client.DisposeAsync(); }
            }
            finally { _refresh.Release(); }
        }
    }

    private sealed class ScopedTool(AIFunction tool, Connection connection, int revision) : DelegatingAIFunction(tool)
    {
        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            if (!connection.Server.Allows(Name))
                throw new InvalidOperationException("MCP tool disabled.");
            if (revision != Volatile.Read(ref connection.Generation) || connection.Client == null)
                throw new InvalidOperationException("MCP connection or tool list changed. Request approval again.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(connection.Server.ToolCallTimeoutMs);
            return await base.InvokeCoreAsync(arguments, timeout.Token);
        }
    }

    private Connection[] _connections = [];
    private Connection[] _owned = [];
    private bool _borrowed;
    private AITool[] _published = [];

    // The root owns transports until all Pregel workers drain. Each Harness has its own
    // dispatcher, search results and snapshot, even when siblings refresh the same catalog.
    public MCPHost ForAgent() => new() { _connections = _connections, _borrowed = true };
    public string? Issue(string name) => _connections.FirstOrDefault(c => c.Server.ServerName == name)?.Issue;
    public string[] Available => _connections.Where(c => c.Client != null && c.Tools.Length != 0)
        .Select(c => c.Server.ServerName).ToArray();
    public IEnumerable<AITool> Catalog => _connections.SelectMany(c => c.Tools.Where(t => c.Server.Allows(t.Name)));
    public string[] ToolNames() => _connections.SelectMany(c => c.Tools).Select(t => t.Name).Order().ToArray();
    private FunctionInvokingChatClient? _dispatcher;
    private AITool[] _otherTools = [];

    private AIFunction[] _discovered = [];
    private readonly HashSet<string> _searches = [];

    public ToolExposure? Exposure { get; set; }
    public HashSet<string> DirectDesktop { get; } = new(StringComparer.Ordinal);
    public AIFunction[] DesktopTools { get; set; } = [];
    public IEnumerable<AITool> Searchable => DesktopTools.Concat(Catalog);
    private AITool[] PublishedTools() => Exposure == null ? Catalog.ToArray() : Searchable.Where(Exposure.Visible).ToArray();

    public void Bind(AIAgent agent, bool discovery)
    {
        if (_connections.Length == 0 && DesktopTools.Length == 0 && !discovery) return;
        _dispatcher = agent.GetService<FunctionInvokingChatClient>()
            ?? throw new InvalidOperationException("MAF tool dispatcher unavailable.");
        _otherTools = [.. _dispatcher.AdditionalTools ?? []];
    }

    public async Task ConnectAsync(MCPServer[] servers, CancellationToken token, Persistent? persistent = null,
        string? localWorkspace = null)
    {
        // Bind trusted local-only processes before the first probe. Never let a tool argument select the root.
        if (servers.Any(s => s.LocalWorkspaceOnly))
        {
            servers = servers.Where(s => !s.LocalWorkspaceOnly || !string.IsNullOrEmpty(localWorkspace))
                .Select(s => !s.LocalWorkspaceOnly ? s : s with
                {
                    Env = new Dictionary<string, string>(s.Env ?? [], StringComparer.OrdinalIgnoreCase)
                        { ["HERON_MCP_WORKSPACE"] = Path.GetFullPath(localWorkspace!) }
                }).ToArray();
        }
        _owned = servers.Where(s => persistent == null || !s.KeepAlive).Select(server => new Connection(server)).ToArray();
        _connections = persistent == null ? _owned : [.. _owned, .. persistent.Borrow(servers)];
        await Task.WhenAll(_owned.Select(c => c.ConnectAsync(token)));
    }

    protected override ValueTask<AIContext> ProvideAIContextAsync(InvokingContext context, CancellationToken cancellationToken) =>
        new(new AIContext { Tools = _published = PublishedTools() });

    // Notifications only mark generations dirty. Refresh between model calls, never in the SDK's receive loop.
    public async Task RefreshAsync(ChatOptions? options, ChatMessage[] history, Bridge? bridge, TurnStore store, string scope,
        CancellationToken token)
    {
        if (options?.Tools == null || _dispatcher == null) return;
        var old = _discovered.Cast<AITool>().ToHashSet();
        var refresh = false;
        foreach (var call in history.SelectMany(m => m.Contents).OfType<FunctionCallContent>())
            if (call.Name == "search_mcp_tools") refresh |= _searches.Add(call.CallId);
        if (bridge != null && refresh)
        {
            await foreach (var reply in bridge.RequestAsync("tools", new { }, token))
            {
                var occupied = _connections.SelectMany(c => c.Tools).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
                _discovered = reply.GetProperty("tools").EnumerateArray().Select(schema => new HostTool(bridge, schema))
                    .Where(tool => !occupied.Contains(tool.Name)).Select(tool => store.Bind(scope, tool)).ToArray();
            }
        }
        // Persistent entries are refreshed by their host worker; a local editor
        // disappearing during a turn must not fail an unrelated model call.
        var stale = _connections.Where(c => !c.Managed && c.Client != null && c.Published != Volatile.Read(ref c.Generation)).ToArray();
        old.UnionWith(_published);
        await Task.WhenAll(stale.Select(c => c.RefreshAsync(token)));
        // The Harness clones ChatOptions for the provider. Keep the SDK dispatcher's lookup
        // in sync too, so newly listed functions go through the same approval gate this step.
        var published = _published = PublishedTools();
        _dispatcher.AdditionalTools = [.. _otherTools, .. published, .. _discovered];
        options.Tools = [.. options.Tools.Where(tool => !old.Contains(tool)), .. published, .. _discovered];
    }

    public async ValueTask DisposeAsync()
    {
        if (!_borrowed) await Task.WhenAll(_owned.Select(c => c.CloseAsync().AsTask()));
    }

    /// <summary>Owns opt-in connections for one Web host, independently of model turns.</summary>
    internal sealed class Persistent : IAsyncDisposable
    {
        private sealed record Entry(MCPServer Server)
        {
            public volatile Connection? Live;
            public int Failures;
            public DateTimeOffset Next;
        }

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
        private readonly CancellationTokenSource _stop;
        private readonly Task _loop;

        public Persistent(Func<MCPServer[]> inventory, CancellationToken stopping)
        {
            _stop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            _loop = Task.Run(() => RunAsync(inventory, _stop.Token));
        }

        private static bool Matches(MCPServer requested, MCPServer current) =>
            requested.Url == current.Url && requested.ToolCallTimeoutMs == current.ToolCallTimeoutMs;

        private Connection? Find(MCPServer server) => _entries.TryGetValue(server.ServerName, out var entry) &&
            Matches(server, entry.Server) ? entry.Live : null;

        internal IEnumerable<Connection> Borrow(MCPServer[] servers) => servers.Where(s => s.KeepAlive)
            .Select(Find).OfType<Connection>();

        public string[]? ToolNames(MCPServer server) => Find(server) is { Client: not null } connection
            ? connection.Tools.Select(t => t.Name).Order().ToArray() : null;

        private async Task RunAsync(Func<MCPServer[]> inventory, CancellationToken token)
        {
            try
            {
                using var tick = new PeriodicTimer(TimeSpan.FromSeconds(1));
                do
                {
                    MCPServer[] desired;
                    try { desired = inventory().Where(s => s.KeepAlive).ToArray(); }
                    catch (Exception e) when (e is IOException or ArgumentException or System.Text.Json.JsonException or UnauthorizedAccessException)
                    { desired = []; }
                    var current = desired.ToDictionary(s => s.ServerName, StringComparer.OrdinalIgnoreCase);
                    foreach (var (name, entry) in _entries)
                        if ((!current.TryGetValue(name, out var server) || !Matches(server, entry.Server)) &&
                            _entries.TryRemove(name, out _) && entry.Live is { } connection)
                            await CloseQuietly(connection);
                    await Task.WhenAll(desired.Select(server => MaintainAsync(_entries.GetOrAdd(server.ServerName, _ => new(server)), token)));
                } while (await tick.WaitForNextTickAsync(token));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        private static async Task MaintainAsync(Entry entry, CancellationToken token)
        {
            if (entry.Next > DateTimeOffset.UtcNow) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            var connection = entry.Live ?? new Connection(entry.Server, managed: true);
            var healthy = false;
            try
            {
                if (entry.Live == null)
                {
                    await connection.ConnectAsync(timeout.Token, quiet: true);
                    if (connection.Client == null) return;
                    entry.Live = connection;
                }
                else
                {
                    await connection.Client!.PingAsync(cancellationToken: timeout.Token);
                    await connection.RefreshAsync(timeout.Token);
                }
                entry.Failures = 0;
                entry.Next = DateTimeOffset.UtcNow.AddSeconds(5);
                healthy = true;
            }
            catch (Exception e) when (e is not OutOfMemoryException) { }
            finally
            {
                if (!healthy)
                {
                    entry.Live = null;
                    await CloseQuietly(connection);
                    entry.Failures = Math.Min(5, entry.Failures + 1);
                    entry.Next = DateTimeOffset.UtcNow.AddSeconds(Math.Min(30, 1 << entry.Failures));
                }
            }
        }

        private static async Task CloseQuietly(Connection connection)
        {
            try { await connection.CloseAsync(); }
            catch (Exception e) when (e is not OutOfMemoryException) { }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            try { await _loop; }
            finally
            {
                await Task.WhenAll(_entries.Values.Select(entry => entry.Live is { } connection ? CloseQuietly(connection) : Task.CompletedTask));
                _stop.Dispose();
            }
        }
    }
}
