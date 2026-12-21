using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;

internal sealed record MCPServer
{
    internal MCPToolPolicies? ToolPolicies { get; init; }
    internal string Prefix => ServerName == "" ? "mcp_" : $"mcp__{ServerName}__";
    internal bool Allows(string publishedName) =>
        ToolPolicies == null || ToolPolicies.Get(ServerName).Allows(publishedName[Prefix.Length..]);

    public string ServerName { get; init; } = "";
    public string? Transport { get; init; }
    public string? Url { get; init; }
    public string? Command { get; init; }
    public string[]? Args { get; init; }
    public string? Cwd { get; init; }
    public Dictionary<string, string>? Env { get; init; }
    public Dictionary<string, string>? Headers { get; init; }
    public string? BearerTokenEnv { get; init; }
    public string? BearerToken { get; init; }
    public string? AuthType { get; init; }
    public OAuthConfig? OAuth { get; init; }
    public bool Enabled { get; init; } = true;
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool ActivatedByLogin { get; init; }
    public bool FailOnStartupError { get; init; }
    public bool KeepAlive { get; init; }
    public bool LocalWorkspaceOnly { get; init; }
    public int ToolCallTimeoutMs { get; init; } = 60_000;
    public sealed record OAuthConfig(string? ClientId, string? ClientSecret, string[]? Scopes,
        Uri? RegisteredRedirectUri, SavedTokens? Tokens);
    public sealed record SavedTokens(string AccessToken, long? ExpiresAt, string? TokenType);

    public static MCPServer[] Load(string? workspace, string? configFile = null)
    {
        var file = configFile ?? Environment.GetEnvironmentVariable("HERON_MAF_MCP_CONFIG");
        var endpoint = configFile == null ? Environment.GetEnvironmentVariable("HERON_MAF_MCP_URL") : null;
        if (string.IsNullOrWhiteSpace(file))
            return string.IsNullOrWhiteSpace(endpoint) ? [] :
                [new() { Url = endpoint, Transport = "streamable-http", FailOnStartupError = true }];
        if (!string.IsNullOrWhiteSpace(endpoint))
            throw new ArgumentException("Select one MCP configuration source.");
        file = Path.GetFullPath(file);
        if (workspace != null)
        {
            var relative = Path.GetRelativePath(workspace, file);
            if (!Path.IsPathRooted(relative) && !relative.StartsWith(".." + Path.DirectorySeparatorChar))
                throw new ArgumentException("Keep the trusted MCP configuration outside the agent workspace.");
        }

        // Accept the existing MCP Manager inventory and Heron product manifests, without modifying either.
        using var json = JsonDocument.Parse(File.ReadAllBytes(file));
        var root = json.RootElement;
        var servers = new Dictionary<string, MCPServer>(StringComparer.OrdinalIgnoreCase);
        void Add(MCPServer server)
        {
            if (!server.Enabled) return;
            if (!Regex.IsMatch(server.ServerName, @"\A[a-zA-Z0-9_-]+\z") || server.ServerName.Contains("__") ||
                !servers.TryAdd(server.ServerName, server) || server.ToolCallTimeoutMs <= 0)
                throw new ArgumentException("Invalid or duplicate MCP server name or timeout.");
            if (server.LocalWorkspaceOnly && (server.Transport != "stdio" || string.IsNullOrWhiteSpace(server.Command)))
                throw new ArgumentException("Local workspace binding requires a trusted stdio command.");
            if (server.KeepAlive && (server.Transport != "streamable-http" || server.Command != null ||
                server.FailOnStartupError || server.AuthType != null || server.OAuth != null || server.Headers != null ||
                server.BearerToken != null || server.BearerTokenEnv != null ||
                !Uri.TryCreate(server.Url, UriKind.Absolute, out var endpoint) || !endpoint.IsLoopback ||
                endpoint.Scheme is not ("http" or "https") || endpoint.UserInfo != "" || endpoint.Fragment != "" || endpoint.Query != ""))
                throw new ArgumentException("Keep-alive requires an optional, unauthenticated loopback Streamable HTTP MCP server.");
        }
        if (root.TryGetProperty("servers", out var entries))
            foreach (var item in entries.EnumerateArray()) Add(item.Deserialize<MCPServer>(Bridge.Json)!);
        else if (root.TryGetProperty("mcpServers", out var map))
            foreach (var entry in map.EnumerateObject())
            {
                var item = entry.Value;
                var server = item.Deserialize<MCPServer>(Bridge.Json)!;
                Add(server with
                {
                    ServerName = entry.Name,
                    Enabled = server.Enabled && !(item.TryGetProperty("disabled", out var disabled) && disabled.GetBoolean()),
                    Transport = server.Command != null ? "stdio" :
                        item.TryGetProperty("httpTransport", out var mode) ? mode.GetString() :
                        item.TryGetProperty("type", out var kind) && kind.GetString() == "sse" ? "sse" : "streamable-http",
                    AuthType = item.TryGetProperty("auth", out var auth) ? auth.GetString() : server.AuthType,
                    ToolCallTimeoutMs = item.TryGetProperty("requestTimeoutMs", out var timeout) ? timeout.GetInt32() : server.ToolCallTimeoutMs
                });
            }
        else throw new ArgumentException("Expected servers or mcpServers in MCP configuration.");
        return servers.Values.ToArray();
    }

    public IClientTransport TransportFor(bool login,
        Func<AuthorizationCallbackContext, CancellationToken, Task<AuthorizationResult?>>? callback = null)
    {
        if (Transport == "stdio")
        {
            if (login || string.IsNullOrWhiteSpace(Command) || Url != null)
                throw new ArgumentException("Invalid stdio server configuration.");
            var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in new[] { "PATH", "SystemRoot", "ComSpec", "PATHEXT", "TEMP", "TMP", "LANG" })
                if (Environment.GetEnvironmentVariable(key) is { } value) env[key] = value;
            if (Env != null) foreach (var pair in Env) env[pair.Key] = pair.Value;
            return new StdioClientTransport(new()
            {
                Name = ServerName, Command = Command, Arguments = Args, WorkingDirectory = Cwd,
                InheritEnvironmentVariables = false, EnvironmentVariables = env
            });
        }

        if (Transport is not ("streamable-http" or "sse") || Command != null ||
            !Uri.TryCreate(Url, UriKind.Absolute, out var uri) || uri.UserInfo != "" || uri.Fragment != "" ||
            !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback))
            throw new ArgumentException("Expected an HTTPS or loopback HTTP MCP endpoint.");

        var headers = new Dictionary<string, string>(Headers ?? [], StringComparer.OrdinalIgnoreCase);
        var bearer = BearerTokenEnv == null ? BearerToken : Environment.GetEnvironmentVariable(BearerTokenEnv);
        if (bearer != null) headers.Add("Authorization", "Bearer " + bearer);
        if ((BearerTokenEnv != null || AuthType == "bearer") && string.IsNullOrWhiteSpace(bearer))
            throw new ArgumentException("Missing bearer token.");
        var oauth = AuthType == "oauth" || AuthType == null && OAuth != null;
        if (login && !oauth || oauth && headers.ContainsKey("Authorization"))
            throw new ArgumentException("Expected a single OAuth authentication source.");
        var options = new HttpClientTransportOptions
        {
            Name = ServerName, Endpoint = uri, AdditionalHeaders = headers,
            TransportMode = Transport == "sse" ? HttpTransportMode.Sse : HttpTransportMode.StreamableHttp
        };
        if (KeepAlive)
        {
            options.ConnectionTimeout = TimeSpan.FromSeconds(3);
            options.MaxReconnectionAttempts = 0; // The host owns retries and reloads the enabled inventory between them.
            // Do not let a localhost response or a machine proxy move background traffic off loopback.
            return new HttpClientTransport(options, new HttpClient(new HttpClientHandler
                { AllowAutoRedirect = false, UseProxy = false, UseCookies = false }), ownsHttpClient: true);
        }
        if (oauth)
        {
            var redirect = OAuth?.RegisteredRedirectUri ?? new Uri("http://127.0.0.1:8765/callback");
            if (!redirect.IsAbsoluteUri || !redirect.IsLoopback || redirect.Scheme is not ("http" or "https"))
                throw new ArgumentException("Expected a loopback OAuth redirect.");
            options.OAuth = new ClientOAuthOptions
            {
                ClientId = OAuth?.ClientId, ClientSecret = OAuth?.ClientSecret, Scopes = OAuth?.Scopes,
                RedirectUri = redirect,
                DynamicClientRegistration = new() { ClientName = "Heron AI" },
                TokenCache = new MCPTokenCache(TurnStore.Hash(new { ServerName, uri, OAuth?.ClientId, OAuth?.Scopes, redirect }), login ? null : OAuth?.Tokens),
                // Only explicit login may invoke an interactive OAuth flow.
                AuthorizationCallbackHandler = login ? callback : (_, _) => throw new InvalidOperationException("MCP login required.")
            };
        }
        return new HttpClientTransport(options);
    }

    // Keep OAuth responses, authorization URLs and bearer tokens out of diagnostics.
    internal static string? ConnectionIssue(Exception error)
    {
        for (Exception? ex = error; ex != null; ex = ex.InnerException)
        {
            if (ex is InvalidOperationException { Message: "MCP login required." })
                return "请在设置 → 连接器中点击「连接」完成授权";
            if (ex is System.Security.Authentication.AuthenticationException)
                return "TLS 握手失败，请检查网络访问策略与证书";
            if (ex.Message.Contains("Dynamic client registration failed", StringComparison.OrdinalIgnoreCase))
                return "OAuth 客户端注册失败，请检查服务端注册要求";
        }
        return error is HttpRequestException ? "无法连接到服务，请检查网络" : null;
    }

    public static async Task LoginAsync(string name, CancellationToken token)
    {
        var server = Load(null).SingleOrDefault(s => s.ServerName == name) ?? throw new ArgumentException("Unknown MCP server.");
        await LoginAsync(server, token);
    }

    public static async Task LoginAsync(MCPServer server, CancellationToken token,
        Func<AuthorizationCallbackContext, CancellationToken, Task<AuthorizationResult?>>? callback = null)
    {
        var name = server.ServerName;
        // Browser consent runs inside server/discover. Its five-second probe timeout
        // otherwise cancels the callback and starts a second login on initialize.
        var options = new McpClientOptions
        {
            DiscoverProbeTimeout = Timeout.InfiniteTimeSpan,
            InitializationTimeout = TimeSpan.FromMinutes(3)
        };
        await using var client = await McpClient.CreateAsync(server.TransportFor(true, callback), options, cancellationToken: token);
        await client.ListToolsAsync(cancellationToken: token);
        Console.Error.WriteLine($"[MCP] {name} connected.");
    }
}

// The SDK owns discovery, PKCE, exchange, expiry and refresh. Never rotate a token owned by DSH.
internal sealed class MCPTokenCache(string id, MCPServer.SavedTokens? seed) : ITokenCache
{
    private readonly ProtectedStore _cache = new("MCP", id);

    public ValueTask<TokenContainer?> GetTokensAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_cache.Read<TokenContainer>() ?? FromManager());
    }

    private TokenContainer? FromManager()
    {
        if (seed == null || string.IsNullOrWhiteSpace(seed.AccessToken)) return null;
        var now = DateTimeOffset.UtcNow;
        var expires = (seed.ExpiresAt - now.ToUnixTimeMilliseconds()) / 1000;
        if (expires <= 60) return null;
        return new TokenContainer
        {
            AccessToken = seed.AccessToken, TokenType = seed.TokenType ?? "Bearer",
            ObtainedAt = now, ExpiresIn = (int?)expires
        };
    }

    public ValueTask StoreTokensAsync(TokenContainer tokens, CancellationToken token) =>
        new(_cache.WriteAsync(tokens, token));
}
