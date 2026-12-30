using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

// Install/update is a local CLI operation. HTTP can only toggle an already admitted package.
internal sealed class PluginCatalog
{
    private sealed record Package(string Name, string Version, string Kind, string[]? Entrypoints);
    private sealed record Manifest(int Version, Package[] Plugins);
    private sealed record Entry(Package Package, string Title, string Root, bool Bundled, bool Enabled);
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _file;
    private readonly Dictionary<string, bool> _enabled;
    private readonly HashSet<string> _connected;
    private readonly string _connectedFile;
    private readonly object _sync = new();
    internal sealed record ServerInfo(string Name, [property: JsonPropertyName("oauth")] bool OAuth, bool Enabled);
    internal sealed record Summary(string Name, string Kind, string Title, string Version, bool Bundled, bool Enabled,
        bool Required, bool Skills, ServerInfo[] Servers);
    internal sealed record Card(string Package, string Title, string[] Servers, string? Icon, string? Zh, string? En);
    private readonly List<Card> _cards = [];
    public IReadOnlyList<Card> Cards => _cards;
    public bool HasServer(string name) => _servers.ContainsKey(name);
    private readonly Dictionary<string, (string Plugin, MCPServer Server)> _servers = new(StringComparer.OrdinalIgnoreCase);

    public PluginCatalog(string state)
    {
        _file = Path.Combine(state, "maf", "plugins.json");
        _connectedFile = Path.Combine(state, "maf", "connectors.json");
        _enabled = TurnStore.Read<Dictionary<string, bool>>(_file) ?? [];
        _connected = TurnStore.Read<HashSet<string>>(_connectedFile) ?? [];
        var old = TurnStore.Read<JsonElementBox>(Path.Combine(state, "dsh", "profiles", "web", "agent-plugins.json"));
        var root = Heron.AI.MAF.Hosting.Root;
        var packages = TurnStore.Read<Manifest>(Path.Combine(root, "plugins.json"));
        if (packages?.Version != 1) throw new InvalidDataException("Missing plugin inventory.");
        var presentations = new List<(Entry Plugin, JsonElement Extension)>();
        foreach (var item in packages.Plugins)
        {
            if (!Valid(item.Name) || item.Kind is not ("agent" or "content")) throw new InvalidDataException("Invalid plugin.");
            var path = Path.Combine(root, "plugins", item.Name);
            if (item.Kind == "agent") AddAgent(path, true, item.Name);
            else Add(new(item, item.Name, path, true, _enabled.GetValueOrDefault(item.Name, true)));
        }
        // A bundled card may describe services supplied by another bundled content package.
        // Resolve these references before admitting user packages, independently of manifest order.
        foreach (var (plugin, extension) in presentations) AddCards(plugin, extension);
        foreach (var directory in new[] { Path.Combine(state, "maf", "agent-plugins"), Path.Combine(state, "dsh", "agent-plugins") })
        {
            if (!Directory.Exists(directory)) continue;
            foreach (var path in Directory.EnumerateDirectories(directory))
                if (File.Exists(Path.Combine(path, "plugin.json"))) AddAgent(path, false, null);
        }

        void AddAgent(string path, bool bundled, string? expected)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(path, bundled ? "agent-plugin.json" : "plugin.json")));
            var data = doc.RootElement;
            var name = data.GetProperty("name").GetString()!;
            if (!Valid(name) || expected != null && expected != name) throw new InvalidDataException("Plugin identity mismatch.");
            if (_entries.ContainsKey(name) && !bundled) return;
            var enabled = bundled;
            if (old?.Plugins?.TryGetValue(name, out var prior) == true)
            {
                if (!bundled && prior.Removed && !_enabled.ContainsKey(name)) return;
                enabled = prior.Enabled ?? enabled;
            }
            var extension = data.TryGetProperty("extensions", out var ext) && ext.TryGetProperty("io.heron-ai", out var info)
                ? info : default;
            var title = extension.ValueKind == JsonValueKind.Object && extension.TryGetProperty("title", out var label)
                && label.ValueKind == JsonValueKind.String ? label.GetString() : name;
            var version = data.TryGetProperty("version", out var v) ? v.GetString() : null;
            var entry = new Entry(new(name, version ?? "", "agent", null), title ?? name, path, bundled,
                _enabled.GetValueOrDefault(name, enabled));
            Add(entry, extension);
            if (bundled && extension.ValueKind == JsonValueKind.Object) presentations.Add((entry, extension.Clone()));
        }
    }

    private sealed record Previous(bool? Enabled, bool Removed);
    private sealed record JsonElementBox(Dictionary<string, Previous>? Plugins);
    private static bool Valid(string name) => Regex.IsMatch(name, @"\A[a-z0-9][a-z0-9._-]{0,63}\z");

    private void Add(Entry item, JsonElement extension = default)
    {
        _entries.Add(item.Package.Name, item);
        var config = Path.Combine(item.Root, "mcp.json");
        if (!File.Exists(config)) return;
        foreach (var raw in MCPServer.Load(null, config))
        {
            var server = raw;
            // Imported plugins cannot turn a manifest into a process launcher or read host secrets.
            if (!item.Bundled && (server.KeepAlive || server.Command != null || server.Env != null || server.BearerTokenEnv != null ||
                server.OAuth?.ClientSecret != null || server.OAuth?.Tokens != null)) continue;
            if (extension.ValueKind == JsonValueKind.Object && extension.TryGetProperty("servers", out var servers)
                && servers.TryGetProperty(raw.ServerName, out var meta))
            {
                var auth = meta.TryGetProperty("authType", out var a) ? a.GetString() : server.AuthType;
                var oauth = auth == "oauth" && meta.TryGetProperty("scopes", out var scopes)
                    ? new MCPServer.OAuthConfig(null, null, scopes.Deserialize<string[]>(), null, null) : server.OAuth;
                server = server with { AuthType = auth, OAuth = oauth, Enabled = meta.TryGetProperty("enabled", out var e)
                    ? e.GetBoolean() : auth != "oauth" };
            }
            if (server.KeepAlive && (server.AuthType != null || server.OAuth != null))
                throw new InvalidDataException("Keep-alive cannot use MCP authentication metadata.");
            if (!_servers.TryAdd(server.ServerName, (item.Package.Name, server)))
                throw new InvalidDataException("Duplicate MCP plugin endpoint.");
        }
    }

    private void AddCards(Entry item, JsonElement extension)
    {
        var included = _servers.Values.Where(s => s.Plugin == item.Package.Name)
            .Select(s => s.Server.ServerName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (extension.TryGetProperty("servers", out var declared) && declared.ValueKind == JsonValueKind.Object)
            included.UnionWith(declared.EnumerateObject().Select(s => s.Name).Where(_servers.ContainsKey));
        if (extension.TryGetProperty("cards", out var cards) && cards.ValueKind == JsonValueKind.Array)
            foreach (var card in cards.EnumerateArray())
            {
                var members = card.GetProperty("servers").EnumerateArray().Select(s => s.GetString()!).Where(included.Remove).ToArray();
                if (members.Length > 0) AddCard(card, members);
            }
        if (included.Count > 0) AddCard(extension, included.ToArray());

        void AddCard(JsonElement card, string[] servers)
        {
            static string? Text(JsonElement value, string key) =>
                value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var text) &&
                text.ValueKind == JsonValueKind.String ? text.GetString() : null;
            string? icon = null;
            var asset = Text(card, "icon");
            if (asset != null && Regex.IsMatch(asset, @"\A\./assets/[A-Za-z0-9._-]+\.(png|svg)\z"))
            {
                var file = new FileInfo(Path.Combine(item.Root, asset));
                if (file.Exists && file.Length <= 256 * 1024 &&
                    ((file.Attributes | file.Directory!.Attributes) & FileAttributes.ReparsePoint) == 0)
                    icon = file.Extension == ".png" ? "data:image/png;base64," + Convert.ToBase64String(File.ReadAllBytes(file.FullName))
                        : "data:image/svg+xml," + Uri.EscapeDataString(File.ReadAllText(file.FullName));
            }
            card.TryGetProperty("description", out var description);
            _cards.Add(new(item.Package.Name, Text(card, "title") ?? item.Title, servers, icon, Text(description, "zh"), Text(description, "en")));
        }
    }

    public Summary[] Describe()
    {
        lock (_sync) return _entries.Values.Select(e => new Summary(e.Package.Name, e.Package.Kind, e.Title,
            e.Package.Version, e.Bundled, e.Enabled, e.Package.Entrypoints?.Length > 0,
            Directory.Exists(Path.Combine(e.Root, "skills")),
            _servers.Values.Where(s => s.Plugin == e.Package.Name).Select(s =>
                new ServerInfo(s.Server.ServerName, s.Server.AuthType == "oauth", Connected(s.Server))).ToArray())).ToArray();
    }

    public bool IsActiveContent(string name)
    {
        lock (_sync) return _entries.TryGetValue(name, out var item) && item.Bundled && item.Enabled &&
            item.Package.Kind == "content" && item.Package.Name == name;
    }

    public void Enable(string id, bool enabled)
    {
        lock (_sync)
        {
            var entry = _entries[id];
            if (!enabled && entry.Package.Entrypoints?.Length > 0) throw new InvalidOperationException("宿主入口插件无法关闭。");
            var next = new Dictionary<string,bool>(_enabled) { [entry.Package.Name] = enabled };
            TurnStore.Write(_file, next);
            _enabled[entry.Package.Name] = enabled;
            _entries[id] = entry with { Enabled = enabled };
        }
    }

    private bool Connected(MCPServer server) => server.Enabled || _connected.Contains(server.ServerName);
    public MCPServer ForLogin(string name)
    {
        lock (_sync)
        {
            var (plugin, server) = _servers[name];
            if (!_entries[plugin].Enabled || server.AuthType != "oauth") throw new InvalidOperationException("OAuth server unavailable.");
            return server;
        }
    }
    public void MarkConnected(string name)
    {
        lock (_sync) { _connected.Add(name); TurnStore.Write(_connectedFile, _connected); }
    }

    public MCPServer[] Servers()
    {
        lock (_sync) return _servers.Values.Where(s => _entries[s.Plugin].Enabled && Connected(s.Server))
            .Select(s => s.Server with { Enabled = true, ActivatedByLogin = !s.Server.Enabled }).ToArray();
    }
    // Host policy is shipped with the product and must not depend on user plugin toggles.
    internal string? BundledContentFile(string name)
    {
        lock (_sync) return _entries.Values.Where(e => e.Bundled && e.Package.Kind == "content")
            .Select(e => Path.Combine(e.Root, name)).Where(File.Exists).SingleOrDefault();
    }
    public string[] Files(string name, bool directories = false)
    {
        lock (_sync) return _entries.Values.Where(e => e.Enabled && (directories || e.Package.Kind == "content"))
            .Select(e => Path.Combine(e.Root, name)).Where(p => directories ? Directory.Exists(p) : File.Exists(p)).ToArray();
    }
    public string[] RoleFiles
    {
        get
        {
            lock (_sync) return _entries.Values.Where(e => e.Enabled)
                .Select(e => Path.Combine(e.Root, "agent-roles.json")).Where(File.Exists).ToArray();
        }
    }
    public string Fingerprint
    {
        get { lock (_sync) return TurnStore.Hash(_entries.Values.Where(e => e.Enabled).Select(e => e.Package)); }
    }
}
