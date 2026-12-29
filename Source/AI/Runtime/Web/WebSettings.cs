using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

internal sealed record WebSettings
{
    public string StateDir { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".heron-ai");
    public string Workspace { get; init; } = "";
    public string? SkillsDir { get; init; }
    public string? McpConfigFile { get; init; }
    public string[] ReservedMcpEndpoints { get; init; } = [];
    public string? ProviderCatalogUrl { get; init; }
    public CodeBuddyConfig? CodeBuddy { get; init; }
    public string? ServerUrl { get; init; }
    public string? IdentityFile { get; init; }
    public string? LocalRoot { get; init; }
    public string? HostEdition { get; init; }
    public string? HostIntegration { get; init; }
    internal string? ConfigurationFile { get; init; }
    public string? ModelGatewayUrl { get; init; }
    public string? ModelGatewayMode { get; init; }
    public bool AllowAgentOrchestration { get; init; } = true;
    public string? ShellToken { get; init; }
    internal Bridge? DesktopTools { get; set; }
    internal Bridge? Desktop { get; set; }
    internal MCPToolPolicies? ToolPolicies { get; init; }
    internal MCPHost.Persistent? PersistentMcp { get; set; }
    public string? ReadyFile { get; init; }
    public string HostTheme { get; init; } = "light";
    internal bool DevelopmentHmr { get; init; }
    public int Port { get; init; }
    private PluginCatalog? _plugins;
    public PluginCatalog Plugins => _plugins ??= new PluginCatalog(StateDir);
    public bool DiscoverLocalAgents { get; init; } = true;
    public ExternalAgent[] ExternalAgents { get; init; } = [];
    public string[] SkillRoots => (SkillsDir == null ? Array.Empty<string>() : [SkillsDir])
        .Concat(Plugins.Files("skills", true)).Distinct().ToArray();
    // Read personal skill directories from the user's home without exposing them to remote or unattended turns.
    internal string[] PersonalSkillRoots
    {
        get
        {
            var home = Environment.GetEnvironmentVariable(OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME")
                ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!Path.IsPathFullyQualified(home)) return [];
            return new[] { ".agents", ".claude", ".codex" }
                .Select(folder => Path.Combine(home, folder, "skills"))
                .Where(Directory.Exists)
                .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();
        }
    }
    internal string[] LocalSkillRoots => [.. PersonalSkillRoots.Union(SkillRoots,
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)];
    public string State => Path.Combine(StateDir, "maf");
    public string WebState => Path.Combine(State, "web");
    public bool GatewayOnly => ModelGatewayUrl != null && ModelGatewayMode != "remote";
    internal bool HasDesktop => ShellToken != null && !GatewayOnly;
    internal WebAccess Access(HttpContext? context) => new(this, context);

    internal static WebSettings Parse(string[] args)
    {
        if (args.Length % 2 != 0) throw new ArgumentException("Missing host argument.");
        var values = new Dictionary<string, string>();
        var reserved = new List<string>();
        for (int i = 0; i < args.Length; i += 2)
        {
            switch (args[i])
            {
                case "--reserved-mcp-endpoint": reserved.Add(args[i + 1]); break;
                case "--state-dir" or "--config" or "--port" or "--workspace" or "--token" or "--ready-file"
                    or "--server-url" or "--skills-dir" or "--mcp-config" or "--host-theme":
                    values.Add(args[i], args[i + 1]); break;
                case "--host-integration" or "--local-root" or "--host-edition" or "--identity-file":
                    values.Add(args[i], args[i + 1]); break;
                case "--development-hmr": values.Add(args[i], args[i + 1]); break;
                case "--credential-root": break;
                default: throw new ArgumentException("Unknown Web host argument.");
            }
        }
        var file = values.GetValueOrDefault("--config");
        var root = file == null ? Environment.CurrentDirectory : Path.GetDirectoryName(Path.GetFullPath(file))!;
        var config = file == null ? new WebSettings() :
            JsonSerializer.Deserialize<WebSettings>(File.ReadAllBytes(file), Bridge.Json) ?? throw new ArgumentException("Invalid configuration.");
        string? Location(string key, string? fallback) => (values.GetValueOrDefault(key) ?? fallback) is { } value
            ? Path.GetFullPath(value, root) : null;
        var state = Location("--state-dir", config.StateDir)!;
        var workspace = Location("--workspace", string.IsNullOrEmpty(config.Workspace) ? null : config.Workspace)
            ?? Directory.CreateDirectory(Path.Combine(state, "workspace")).FullName;
        var skills = Location("--skills-dir", config.SkillsDir ?? Environment.GetEnvironmentVariable("HERON_MAF_SKILLS"));
        var mcp = Location("--mcp-config", config.McpConfigFile ?? Environment.GetEnvironmentVariable("HERON_MAF_MCP_CONFIG"));
        if (!Directory.Exists(workspace) || skills != null && !Directory.Exists(skills) || mcp != null && !File.Exists(mcp))
            throw new ArgumentException("Workspace or configured tool source does not exist.");
        var token = values.GetValueOrDefault("--token") ?? config.ShellToken;
        if (token != null && !Regex.IsMatch(token, @"\A[a-fA-F0-9]{16,128}\z"))
            throw new ArgumentException("Invalid host control token.");
        int port = values.TryGetValue("--port", out var number) ? int.Parse(number) : config.Port;
        if (port is < 0 or > 65535) throw new ArgumentException("Invalid port.");
        var gateway = config.ModelGatewayUrl ?? Environment.GetEnvironmentVariable("HERON_AI_MODEL_GATEWAY_URL");
        if (gateway != null && !ModelProvider.Server(gateway).AbsolutePath.EndsWith("/api/model-gateway/", StringComparison.Ordinal))
            throw new ArgumentException("Invalid model gateway.");
        var catalog = config.ProviderCatalogUrl ?? Environment.GetEnvironmentVariable("HERON_MAF_PROVIDER_CATALOG");
        if (catalog == null && (values.GetValueOrDefault("--server-url") ?? config.ServerUrl) is { } server)
        {
            // DirectoryAsync validates transport. An unsupported directory must not stop
            // the desktop from opening local history or configuring a local model.
            catalog = new UriBuilder(new Uri(new Uri(server), "/api/ai/providers"))
                { Port = 8792, UserName = "", Password = "" }.Uri.AbsoluteUri;
        }
        return config with
        {
            StateDir = state, Workspace = workspace, Port = port, ShellToken = token,
            ToolPolicies = new MCPToolPolicies(Path.Combine(state, "maf", "web", "mcp-tools.json")),
            ConfigurationFile = file == null ? null : Path.GetFullPath(file),
            IdentityFile = Location("--identity-file", config.IdentityFile), LocalRoot = Location("--local-root", config.LocalRoot),
            HostEdition = values.GetValueOrDefault("--host-edition") ?? config.HostEdition,
            HostIntegration = values.GetValueOrDefault("--host-integration") ?? config.HostIntegration,
            ReadyFile = Location("--ready-file", config.ReadyFile), SkillsDir = skills, McpConfigFile = mcp,
            ReservedMcpEndpoints = [.. config.ReservedMcpEndpoints, .. reserved],
            HostTheme = values.GetValueOrDefault("--host-theme", config.HostTheme),
            DevelopmentHmr = values.GetValueOrDefault("--development-hmr") == "true",
            ModelGatewayUrl = gateway, ProviderCatalogUrl = catalog
        };
    }

    public bool IsWorkspace(string path)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!Directory.Exists(path) || Path.GetPathRoot(path) == path) return false;
        static bool Contains(string root, string child)
        {
            var relative = Path.GetRelativePath(root, child);
            return !(Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar));
        }
        return !Contains(path, StateDir) && !Contains(State, path) && !Contains(Path.Combine(StateDir, "dsh"), path);
    }

    public string Scope(ChannelModel model, string workspace, bool readOnly, MCPServer[] servers, string? modelIdOverride = null,
        bool includeLogins = false) =>
        TurnStore.Hash(new { ID = modelIdOverride ?? model.ID, model.Gateway, workspace, readOnly, SkillsDir, ModelGatewayUrl, Plugins.Fingerprint,
            ModelGatewayMode, AllowAgentOrchestration, servers = servers.Where(s => includeLogins || !s.ActivatedByLogin).Select(s =>
                new { s.ServerName, s.Transport, s.Command, s.Args, s.Cwd, s.Url }) });

    public string ChatScope(ChannelModel? model, string workspace) =>
        "chat:" + TurnStore.Hash(new { workspace, Gateway = model?.Gateway ?? false, ModelGatewayUrl, ModelGatewayMode });

    public void ValidateChatScope(ChatDocument chat, ChannelModel model, MCPServer[]? servers = null)
    {
        var expected = ChatScope(model, chat.Workspace);
        if ((chat.MigratedScope ?? chat.Scope) == expected) return;
        // Old hashes also key the turn store. Validate once before pinning the smaller binding.
        if (chat.MigratedScope != null || chat.Scope.StartsWith("chat:", StringComparison.Ordinal) ||
            !MatchesLegacyScope(chat, model, servers ?? Servers(chat.Workspace)))
            throw new InvalidOperationException("工作区或模型网关配置已变更，请新建会话。");
        chat.MigratedScope = expected;
    }

    private bool MatchesLegacyScope(ChatDocument chat, ChannelModel model, MCPServer[] servers)
    {
        bool Matches(MCPServer[] list, bool includeLogins) =>
            Scope(model, chat.Workspace, chat.InitialReadOnly ?? chat.ReadOnly, list,
                chat.InitialModelID, includeLogins) == chat.Scope;
        if (Matches(servers, false)) return true;
        var activated = servers.Where(s => s.ActivatedByLogin).ToArray();
        if (activated.Length == 0) return false;
        if (Matches(servers, true)) return true;
        // A legacy chat may have been started between two connector logins.
        return activated.Length > 1 && activated.Any(added =>
            Matches(servers.Where(s => !ReferenceEquals(s, added)).ToArray(), true));
    }

    public MCPServer[] Servers(string workspace) =>
        Servers(MCPServer.Load(workspace, McpConfigFile), WebCapabilities.CustomServers(this));

    internal MCPServer[] Servers(MCPServer[] configured, MCPServer[] custom)
    {
        static string Listener(Uri url) => $"{url.Scheme}://{(url.IsLoopback ? "localhost" : url.Host)}:{url.Port}";
        var reserved = ReservedMcpEndpoints.Select(value => Listener(new Uri(value))).ToHashSet();
        return configured.Concat(custom).Concat(Plugins.Servers())
            .DistinctBy(s => s.ServerName, StringComparer.OrdinalIgnoreCase)
            .Where(s => s.Url == null || !reserved.Contains(Listener(new Uri(s.Url))))
            .Select(s => s with { ToolPolicies = ToolPolicies }).ToArray();
    }
}
