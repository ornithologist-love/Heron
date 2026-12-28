using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Heron.AI.MAF;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;

internal sealed record ModelSetup(string Provider, string Endpoint, string API, string Model,
    string? Key = null, int Window = ModelProvider.DefaultWindow, int? Output = null);
internal sealed record ChannelModel(ModelProvider Provider, bool Gateway, bool Custom, ExternalAgent? Agent = null,
    HostedIdentity? Identity = null, string? ProviderName = null, string? ModelName = null,
    string? KeyLabel = null, string? HelpUrl = null, bool Picked = false, string? Offer = null, ProviderLogin? Login = null,
    decimal? Credits = null, CodexAgent.CodexEffort[]? Efforts = null, string? DefaultEffort = null, bool ExplicitOffEffort = false,
    bool SupportsRemoteGateway = false, string? Description = null, string? CodeBuddyAuth = null)
{
    public string ID => Agent?.SessionKey ?? Provider.RouteID();
    // API history belongs to MAF. Native threads belong to the CLI that opened them.
    internal string Executor => Agent switch
    {
        null => "api",
        { Protocol: "codex" or "acp" } agent => TurnStore.Hash(new
        {
            Provider.ID, agent.Protocol, agent.Command, Args = agent.Args ?? [],
            Entry = agent.Installed ? null : agent.ID
        }),
        { Adapter: { ThreadScope: not null } adapter } => TurnStore.Hash(new { adapter.Provider, adapter.ThreadScope, adapter.Endpoint }),
        _ => ID
    };
    public bool Personal => !Gateway && Agent == null && Identity == null;
    public bool RemoteMachine(HttpContext context) =>
        WebHost.SharedRemote(context) && Identity is { UsesMachineIdentity: true } && !Gateway && Agent == null;
    public string? RemoteOwner(HttpContext context)
    {
        if (Login == null || !SupportsRemoteGateway ||
            context.Items[typeof(Heron.AI.MAF.WebProductContext)] is not Heron.AI.MAF.IWebProduct { SharedRemote: true } host ||
            host.RemoteLoginOwner(context, Provider.ID) is not { } owner) return null;
        // The catalog shares one login across all models of a channel.
        if (!context.Items.TryGetValue(Login, out var match))
            context.Items[Login] = match = Login.CanReuse(owner);
        return match is true ? owner : null;
    }
    public bool RemoteAvailable(HttpContext context, WebSettings settings)
    {
        if (Agent != null) return Agent.Protocol is "codex" or "acp" && WebHost.RemoteAgents(context);
        return WebHost.SharedRemote(context) && settings.ModelGatewayUrl == null
            ? RemoteMachine(context) || RemoteOwner(context) != null
            : SupportsRemoteGateway;
    }
    public bool RemoteLocal(HttpContext context, WebSettings settings) =>
        SupportsRemoteGateway && Agent == null && !Gateway && !settings.GatewayOnly &&
        context.Items[typeof(Heron.AI.MAF.WebProductContext)] is Heron.AI.MAF.IWebProduct { PersonalRemote: true } product &&
        product.CanUseRemoteLocalModels(context);
    public object Describe(bool hasKey, bool remote = false)
    {
        var limits = Agent == null ? Provider.Limits() : default;
        var effectiveEfforts = Efforts ?? Agent?.Efforts;
        return new { id = ID, provider = Provider.ID, model = Provider.Model, api = Provider.API,
            executor = Executor, externalProtocol = Agent?.Protocol, externalRoute = Agent?.Adapter == null ? null : Agent.ID,
            accessBadge = Agent?.Adapter?.AccessBadge, pickerOrder = Agent?.Adapter?.PickerOrder,
            agentCommands = !remote && Agent?.SupportsCommands == true, endpoint = Identity == null && Agent == null ? Provider.Endpoint : null,
            Window = Agent == null ? limits.Window : Provider.Window, Output = Agent == null ? limits.Output : Provider.Output,
            Custom, Gateway, hasKey,
            providerName = ProviderName ?? Provider.ID, modelName = ModelName ?? Provider.Model, Description, KeyLabel, HelpUrl, Picked, Credits, Offer,
            loginLabel = Login?.Label, signedIn = Login?.SignedIn == true,
            hosted = Identity != null, notice = Identity is { Available: false } ? Identity.Hint : null,
            needsKey = Personal && !Provider.Endpoint.IsLoopback && !hasKey,
            reasoning = effectiveEfforts is { Length: > 0 }
                ? new { efforts = effectiveEfforts.Select(e => new { id = e.Id, name = e.Name, description = e.Description }).ToArray(), defaultEffort = DefaultEffort ?? Agent?.Effort }
                : null,
            fastServiceTier = Agent?.FastServiceTier };
    }
    public ModelConnection Local()
    {
        if (Agent != null) return new(Provider, null, null, Agent);
        if (Identity != null) return Identity.Connect(Provider);
        if (Login?.SignedIn == true) return Login.Connect(Provider);
        var key = Provider.Key();
        if (string.IsNullOrWhiteSpace(key) && !Provider.Endpoint.IsLoopback)
            throw new InvalidOperationException("请在设置中配置此渠道的 API Key。");
        if (CodeBuddyAuth != null)
            return new(Provider, "configured", CodeBuddyProvider.Connect(Provider.Endpoint, CodeBuddyAuth, key))
                { Web = key == null ? null : Login?.Web(null, key) };
        return new(Provider, key, null) { Web = key == null ? null : Login?.Web(null, key) };
    }
}

internal sealed class ProductAGUICatalog
{
    private sealed record Entry(string Package, Dictionary<string, ChannelModel> Rows);
    private readonly ConcurrentDictionary<string, Entry> _providers = new();
    private IEnumerable<Entry> Active(WebSettings settings) => _providers.Values.Where(entry => settings.Plugins.IsActiveContent(entry.Package));
    internal IEnumerable<ChannelModel> Options(WebSettings settings) => Active(settings).SelectMany(entry => entry.Rows.Values);
    internal ChannelModel? Find(WebSettings settings, string id) => Active(settings).Select(entry => entry.Rows.GetValueOrDefault(id)).FirstOrDefault(row => row != null);

    internal void Publish(string package, string provider, IReadOnlyList<AGUIModel> models)
    {
        if (!Regex.IsMatch(provider, @"\A[a-z][a-z0-9-]{0,63}\z")) throw new ArgumentException("Invalid AG-UI provider.");
        var rows = new Dictionary<string, ChannelModel>();
        foreach (var model in models)
        {
            if (model.Provider != provider || !Regex.IsMatch(model.Route, @"\A[a-zA-Z0-9_.-]{1,128}\z") ||
                string.IsNullOrWhiteSpace(model.Model) || model.Window is < 2 ||
                model.Options?.Any(o => !o.Accepts(o.Default)) == true)
                throw new ArgumentException("Invalid AG-UI model.");
            var endpoint = ModelProvider.Server(model.Endpoint.AbsoluteUri);
            var agent = new ExternalAgent(model.Route, Protocol: "ag-ui", Model: model.Model,
                Endpoint: endpoint.AbsoluteUri, DisplayLabel: model.ModelName, ProviderGroup: provider) { Adapter = model };
            var row = new ChannelModel(new(provider, endpoint, "ag-ui", model.Model, model.Window), false, false, agent,
                ProviderName: model.ProviderName, ModelName: model.ModelName, Picked: model.Recommended,
                Credits: model.Credits, Efforts: model.Efforts?.Select(e => new CodexAgent.CodexEffort(e.ID, e.Name, e.Description)).ToArray(),
                Description: model.Description);
            rows.Add(row.ID, row);
        }
        _providers[provider] = new(package, rows);
    }
}

internal sealed class WebModels(WebSettings settings, ProductAGUICatalog? product = null)
{
    private readonly ConcurrentDictionary<string, ChannelModel> _models = new();
    private readonly SemaphoreSlim _edit = new(1);
    private string PathName => Path.Combine(settings.WebState, "models.json");
    public string? Default { get => Find(_default) != null ? _default : null; private set => _default = value; }
    private string? _default;
    public string? MachineDefault { get; private set; }
    public string? DefaultEffort { get; private set; }
    public string? Notice { get; private set; }
    public ChannelModel[] Options
    {
        get
        {
            var selected = Default;
            return _models.Values.Concat(product?.Options(settings) ?? []).OrderBy(m => m.ID != selected)
                .ThenBy(m => m.Agent != null).ThenBy(m => m.Provider.ID).ThenByDescending(m => m.Agent?.Adapter != null && m.Picked)
                .ThenBy(m => m.Agent?.Adapter?.PickerOrder ?? int.MaxValue)
                .ThenBy(m => m.Provider.Model).ToArray();
        }
    }
    public object[] List()
    {
        var credentials = new Dictionary<(string, Uri, string), bool>();
        return Options.Select(row =>
        {
            var channel = row.Provider;
            var key = (channel.ID, channel.Endpoint, channel.API);
            if (!credentials.TryGetValue(key, out var configured))
                credentials[key] = configured = row.Personal && (row.Login?.SignedIn == true || !string.IsNullOrEmpty(channel.Key()));
            return row.Describe(configured);
        }).ToArray();
    }
    private ChannelModel? Find(string? id) => id == null ? null : product?.Find(settings, id) ?? _models.GetValueOrDefault(id);
    public ChannelModel Get(string id) => Find(id) ??
        throw new InvalidOperationException("请先选择可用模型。");

    public bool CanViewRemote(ChatDocument chat, HttpContext context) =>
        !chat.LocalExternal && (Find(chat.Model) is { } model
            ? model.Agent == null || model.RemoteAvailable(context, settings)
            : chat.ExternalSession == null || WebHost.RemoteAgents(context));

    private sealed record Product(string ServerUrl, Dictionary<string, ModelBinding> ProviderBindings,
        Dictionary<string,string>? ModelFieldAliases, string? ProviderCatalogUrl, string[]? TitleModels,
        string[]? HistoryCompactionModels);

    private string[] _titleModels = [];
    private ChannelModel[] _historyModels = [];

    internal async Task<string?> HistoryCompactionModelAsync(
        Func<ChannelModel, CancellationToken, Task<bool>> hasBalance, CancellationToken token)
    {
        foreach (var model in _historyModels)
        {
            if (!_models.TryGetValue(model.ID, out var current) || !ReferenceEquals(current, model)) continue;
            if (model.Identity is { } identity)
            {
                if (identity.Available && (!identity.HasQuota || await hasBalance(model, token))) return model.ID;
                continue;
            }
            try
            {
                if (model.Login?.StoredGrantUsable ?? !string.IsNullOrWhiteSpace(model.Provider.Key())) return model.ID;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or System.Security.Cryptography.CryptographicException)
            { /* Unreadable local credentials cannot provide a default. */ }
        }
        return null;
    }

    public IEnumerable<ChannelModel> TitleCandidates(ChannelModel current)
    {
        if (_titleModels.Length == 0) yield break;
        var options = Options;
        var seen = new HashSet<string>();
        foreach (var route in _titleModels)
        {
            var candidate = options.FirstOrDefault(m => m.Identity != null && !m.Gateway &&
                $"{m.Provider.ID}/{m.Provider.Model}" == route);
            if (candidate != null && seen.Add(candidate.ID)) yield return candidate;
        }
        if (current.Agent == null && !current.Gateway && seen.Add(current.ID)) yield return current;
    }

    private static string? Value(JsonElement item, string field) =>
        item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private void AddCatalog(JsonElement root, Product? product, string? packageName, string? codeBuddyAuth = null)
    {
        var preferred = Value(root, "default_provider");
        var preferredPublic = Value(root, "public_default_provider");
        foreach (var entry in root.GetProperty("providers").EnumerateObject())
        {
            var channel = entry.Value;
            if (!Regex.IsMatch(entry.Name, @"\A[a-zA-Z0-9][a-zA-Z0-9_-]{0,63}\z") ||
                !channel.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array ||
                Value(channel, "api") is not ("openai-completions" or "openai-responses")) continue;
            var shared = channel.TryGetProperty("public", out var flag) && flag.ValueKind == JsonValueKind.True;
            var supportsGateway = !shared && entry.Name != "automation" &&
                Value(channel, "api") == "openai-completions" &&
                channel.TryGetProperty("credential", out var spec) && spec.ValueKind == JsonValueKind.Object;
            var gateway = supportsGateway && settings.ModelGatewayUrl != null;
            if (!gateway && settings.GatewayOnly) continue;
            var integration = Value(channel, "integration");
            var binding = packageName != null && integration == packageName
                ? product?.ProviderBindings?.GetValueOrDefault(entry.Name) : null;
            HostedIdentity? identity = null;
            if (shared)
            {
                if (binding?.Auth != "identity" || product == null || Value(channel, "api") != "openai-completions") continue;
                identity = new(settings, binding, new Uri(product.ServerUrl));
            }
            else if (!gateway && integration != null && binding?.Auth != "api-key") continue;
            var credential = channel.TryGetProperty("credential", out var c) && c.ValueKind == JsonValueKind.Object ? c : channel;
            var help = Value(credential, "help_url") ?? binding?.HelpUrl;
            if (!Uri.TryCreate(help, UriKind.Absolute, out var link) || link.Scheme != "https" || link.UserInfo != "") help = null;
            var login = !gateway && binding?.Login != null && Value(channel, "api") == "openai-completions" &&
                Uri.TryCreate(Value(channel, "base_url"), UriKind.Absolute, out var endpoint) &&
                endpoint == ModelProvider.Server(binding.Login.Endpoint) ? new ProviderLogin(entry.Name, binding.Login, binding.WebPath) : null;
            var limits = new Dictionary<string, (int Window, int Output)>();
            var textOnly = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in models.EnumerateArray())
            {
                bool Flag(string field, JsonValueKind expected = JsonValueKind.True)
                {
                    var aliased = product?.ModelFieldAliases?.GetValueOrDefault(field);
                    foreach (var name in new[] { aliased, field }.OfType<string>().Distinct())
                        if (row.TryGetProperty(name!, out var value) && value.ValueKind == expected) return true;
                    return false;
                }
                if (Flag("heron_ai_agent_unsupported") || Value(row, "id") is not { Length: > 0 } id) continue;
                try
                {
                    if (Flag("heron_ai_multimodal", JsonValueKind.False)) textOnly.Add(id);
                    var provider = ModelProvider.Resolve(root, entry.Name, id, identity?.Endpoint, limits) with { TextOnlyModels = textOnly };
                    (CodexAgent.CodexEffort[]? Efforts, bool ExplicitOff) ReadEfforts()
                    {
                        foreach (var logical in new[] { "heron_ai_wire_effort", "heron_ai_effort" })
                        {
                            var aliased = product?.ModelFieldAliases?.GetValueOrDefault(logical);
                            foreach (var name in new[] { aliased, logical }.OfType<string>().Distinct())
                            {
                                if (row.TryGetProperty(name!, out var arr) && arr.ValueKind == JsonValueKind.Array)
                                {
                                    var raw = arr.EnumerateArray()
                                        .Where(e => e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString()))
                                        .Select(e => e.GetString()!.Trim())
                                        .Distinct(StringComparer.OrdinalIgnoreCase)
                                        .ToArray();
                                    if (raw.Any(l => !string.Equals(l, "off", StringComparison.OrdinalIgnoreCase)))
                                    {
                                        var explicitOff = logical == "heron_ai_wire_effort" && raw.Any(l => string.Equals(l, "off", StringComparison.OrdinalIgnoreCase));
                                        var levels = raw
                                            .Select(level => new CodexAgent.CodexEffort(level, char.ToUpperInvariant(level[0]) + level[1..], null))
                                            .ToArray();
                                        return (levels, explicitOff);
                                    }
                                }
                            }
                        }
                        return (null, false);
                    }
                    var (efforts, explicitOff) = ReadEfforts();
                    var item = new ChannelModel(provider, gateway, false, Identity: identity, SupportsRemoteGateway: supportsGateway,
                        ProviderName: Value(channel,"name"), ModelName: Value(row,"name"),
                        KeyLabel: Value(credential, "label"), HelpUrl: help, Picked: Flag("heron_ai_picked"),
                        Offer: binding?.Offer, Login: login,
                        Credits: row.TryGetProperty("credits", out var amount) && amount.ValueKind == JsonValueKind.Number &&
                            amount.TryGetDecimal(out var rate) && rate >= 0 ? rate : null,
                        Efforts: efforts, ExplicitOffEffort: explicitOff, CodeBuddyAuth: codeBuddyAuth ??
                            (entry.Name == CodeBuddyProvider.ID && binding?.ChatAuth is "bearer" or "x-api-key" ? binding.ChatAuth : null));
                    _models[item.ID] = item;
                    if (Value(channel, "default_model") != id) continue;
                    if (identity?.UsesMachineIdentity == true && entry.Name == preferredPublic) MachineDefault = item.ID;
                    if (shared && entry.Name == preferredPublic && identity!.Available &&
                        (settings.HostIntegration != null && binding?.HostIntegrations?.Contains(settings.HostIntegration) == true ||
                         settings.HostEdition != null && binding?.MachineEditions?.Contains(settings.HostEdition) == true))
                        preferred = entry.Name;
                    if (entry.Name == preferred) Default = item.ID;
                }
                catch (Exception error) when (error is KeyNotFoundException or ArgumentException or InvalidOperationException)
                { Notice = "已跳过无效或不支持的模型。"; }
            }
        }
    }

    // The product directory supplies model lists. Keep endpoints and sign-in bindings
    // from the installed product, even when the intranet directory uses HTTP.
    private static async Task<JsonElement> ProductDirectory(JsonElement bundled, Uri url, CancellationToken token)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 1024 * 1024 };
        using var doc = JsonDocument.Parse(await http.GetByteArrayAsync(url, token));
        var root = doc.RootElement;
        if (root.GetProperty("schema_version").GetInt32() != 1) throw new JsonException();
        var channels = root.GetProperty("providers");
        var result = JsonNode.Parse(bundled.GetRawText())!;
        foreach (var (id, local) in result["providers"]!.AsObject())
        {
            if (local == null || !channels.TryGetProperty(id, out var channel) || Value(channel, "transport") != "llm" ||
                Value(channel, "api") != local["api"]?.GetValue<string>()) continue;
            var models = channel.GetProperty("models");
            var selected = Value(channel, "default_model");
            if (selected == null || !models.EnumerateArray().Any(m => Value(m, "id") == selected) ||
                models.EnumerateArray().Any(m => Value(m, "id") is not { } name ||
                    !Regex.IsMatch(name, @"\A[a-zA-Z0-9._-]{1,100}\z"))) continue;
            local["models"] = JsonNode.Parse(models.GetRawText());
            local["default_model"] = selected;
        }
        return JsonSerializer.SerializeToElement(result);
    }

    public async Task LoadAsync(CancellationToken token = default)
    {
        var bundled = settings.Plugins.Files("provider-catalog.json").SingleOrDefault();
        var source = settings.ProviderCatalogUrl;
        // Retain signed-in product channels even when an optional online directory is unavailable.
        if (bundled != null)
        {
            var folder = Path.GetDirectoryName(bundled)!;
            var product = TurnStore.Read<Product>(Path.Combine(folder, "product.json"));
            using var catalog = JsonDocument.Parse(await File.ReadAllBytesAsync(bundled, token));
            var directory = CodeBuddyProvider.ExpandProductCatalog(catalog.RootElement);
            if (Uri.TryCreate(product?.ProviderCatalogUrl, UriKind.Absolute, out var url) &&
                url.Scheme is "http" or "https" && url.UserInfo == "" && (source == null || source == url.AbsoluteUri))
            {
                source = null;
                try { directory = CodeBuddyProvider.ExpandProductCatalog(await ProductDirectory(directory, url, token)); }
                catch (Exception error) when (!token.IsCancellationRequested && error is HttpRequestException or TaskCanceledException
                    or JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
                {
                    Notice = "在线目录不可用，正在使用内置模型目录。";
                }
            }
            AddCatalog(directory, product, Path.GetFileName(folder));
            _titleModels = product?.TitleModels ?? [];
            // Bind to the installed product's API endpoints before any custom or external models are added.
            _historyModels = (product?.HistoryCompactionModels ?? []).Select(route =>
                _models.Values.FirstOrDefault(m => !m.Gateway && m.Agent == null &&
                    $"{m.Provider.ID}/{m.Provider.Model}" == route)).OfType<ChannelModel>().ToArray();
            if (!settings.GatewayOnly && product?.ProviderBindings != null)
                foreach (var (id, binding) in product.ProviderBindings)
                    if (id != DeepSeekAPI.ID && binding is { Auth: "api-key", Discover: not null } && Regex.IsMatch(id, @"\A[a-z0-9-]{1,64}\z"))
                    {
                        var endpoint = ModelProvider.Server(binding.Discover);
                        _channels[id] = (endpoint, binding);
                        foreach (var name in TurnStore.Read<string[]>(CatalogFile(id, endpoint)) ?? [])
                        {
                            var model = Discovered(id, name);
                            _models.TryAdd(model.ID, model);
                        }
                    }
        }
        if (source != null || bundled == null)
        {
            try
            {
                using var doc = await ModelProvider.DirectoryAsync(settings.ProviderCatalogUrl, token);
                AddCatalog(doc.RootElement, null, null);
            }
            catch (Exception error) when (!token.IsCancellationRequested && error is IOException or HttpRequestException or TaskCanceledException
                or JsonException or InvalidOperationException or ArgumentException or KeyNotFoundException)
            {
                Notice = bundled == null ? "在线模型目录不可用，请检查服务地址。" : "在线目录不可用，正在使用内置模型目录。";
            }
        }
        if (!settings.GatewayOnly)
        {
            if (settings.CodeBuddy is { } codeBuddy && !_models.Values.Any(row => row.Provider.ID == CodeBuddyProvider.ID))
                AddCatalog(CodeBuddyProvider.PublicCatalog(codeBuddy), null, null, codeBuddy.Auth);
            _channels[DeepSeekAPI.ID] = (DeepSeekAPI.Endpoint, new("api-key", Name: "DeepSeek", HelpUrl: DeepSeekAPI.KeysUrl));
            foreach (var name in TurnStore.Read<string[]>(CatalogFile(DeepSeekAPI.ID, DeepSeekAPI.Endpoint)) ?? [])
            {
                var model = Discovered(DeepSeekAPI.ID, name);
                _models.TryAdd(model.ID, model);
            }
            foreach (var provider in TurnStore.Read<ModelProvider[]>(PathName) ?? [])
            {
                var item = new ChannelModel(provider with { Endpoint = ModelProvider.Server(provider.Endpoint.AbsoluteUri) }, false, true);
                _models.TryAdd(item.ID, item);
            }
        }
        if (!settings.GatewayOnly)
            foreach (var candidate in settings.ExternalAgents)
            {
                var item = External(candidate);
                if (_models.Values.Any(row => row.Provider.ID == item.Provider.ID && row.Agent?.ID == item.Agent!.ID) || !_models.TryAdd(item.ID, item))
                    throw new ArgumentException("Duplicate external agent.");
            }
        RestoreDefault();
    }

    private static ChannelModel External(ExternalAgent candidate)
    {
        var external = candidate;
        if (!Regex.IsMatch(candidate.ID, @"\A[a-zA-Z0-9][a-zA-Z0-9_.:/-]{0,127}\z"))
        {
            // CLI model identifiers are opaque. Only the local route needs a restricted ID.
            if (!candidate.Installed || string.IsNullOrWhiteSpace(candidate.Model))
                throw new ArgumentException("Invalid external agent.");
            external = candidate with { ID = "local-" + TurnStore.Hash(candidate.ID) };
        }
        if (external.Protocol is not ("acp" or "codex" or "ag-ui") ||
            external.Protocol != "acp" && string.IsNullOrWhiteSpace(external.Model))
            throw new ArgumentException("Invalid external agent.");
        var endpoint = external.Protocol == "ag-ui" ? AGUIAgent.Endpoint(external)
            : external is { Endpoint: null, Credential: null, Command: { } cmd } &&
                Path.IsPathFullyQualified(cmd) && File.Exists(cmd) ? new Uri("http://127.0.0.1")
            : throw new ArgumentException("Invalid external agent command.");
        var providerId = external.ProviderGroup ?? external.Protocol;
        var title = providerId switch { "codex" => "Codex · ChatGPT", "cursor" => "Cursor", "agy" => "Antigravity", "ag-ui" => "AG-UI", _ => "ACP" };
        var item = new ChannelModel(new(providerId, endpoint, external.Protocol, external.ID),
            false, false, external, ProviderName: title, ModelName: external.DisplayName,
            Picked: external.Protocol is "codex" or "acp");
        return item;
    }

    private readonly object _discoveryGate = new();
    private int _pending = -1;
    public int Pending => Volatile.Read(ref _pending);

    private readonly TaskCompletionSource _discovered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // A schedule may run before the WebView's first bootstrap. Only wait for a missing route.
    public async Task DiscoverScheduledAsync(string? model, CancellationToken token)
    {
        if (model == null || _models.ContainsKey(model)) return;
        if (Discover() > 0 && !_models.ContainsKey(model)) await _discovered.Task.WaitAsync(token);
    }

    public int Discover()
    {
        lock (_discoveryGate)
        {
            if (_pending >= 0) return _pending;
            var sources = LocalAgents.Sources(settings).ToArray();
            _pending = sources.Length;
            foreach (var source in sources)
            {
                var file = Path.Combine(settings.WebState, "local-models-" + source.Name + ".json");
                var cached = Array.Empty<CodexAgent.CodexModelInfo>();
                try
                {
                    cached = TurnStore.Read<CodexAgent.CodexModelInfo[]>(file) ?? [];
                    if (cached.Length > 0) Publish(source, cached);
                }
                catch (Exception ex) when (ex is IOException or JsonException or ArgumentException or UnauthorizedAccessException)
                { cached = []; }
                _ = Task.Run(() =>
                {
                    try
                    {
                        var catalog = source.Probe();
                        if (catalog.Length == 0 && cached.Length > 0) return;
                        lock (_discoveryGate)
                        {
                            Publish(source, catalog);
                            RestoreDefault();
                        }
                        if (catalog.Length > 0) TurnStore.Write(file, catalog);
                    }
                    catch (Exception error) { Console.Error.WriteLine($"Model discovery {source.Name}: {error.GetType().Name}"); }
                    finally { if (Interlocked.Decrement(ref _pending) == 0) _discovered.TrySetResult(); }
                });
            }
            RestoreDefault();
            return _pending;
        }
    }

    private void Publish(LocalAgents.Source source, CodexAgent.CodexModelInfo[] catalog)
    {
        var rows = source.Bind(catalog).Select(External).ToArray();
        var ids = rows.Select(row => row.ID).ToHashSet();
        foreach (var row in rows) _models[row.ID] = row;
        foreach (var row in _models.Values)
            if (row.Agent is { Installed: true } && row.Provider.ID == source.Name && !ids.Contains(row.ID))
                _models.TryRemove(row.ID, out _);
    }

    internal void RestoreDefault()
    {
        var defaultPath = Path.Combine(settings.WebState, "default-model.json");
        if (File.Exists(defaultPath))
        {
            try
            {
                using var savedDoc = JsonDocument.Parse(File.ReadAllBytes(defaultPath));
                if (savedDoc.RootElement.ValueKind == JsonValueKind.String && savedDoc.RootElement.GetString() is { } sid && Find(sid) != null)
                    Default = sid;
                else if (savedDoc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var sid2 = Value(savedDoc.RootElement, "model");
                    if (sid2 != null && Find(sid2) != null)
                    {
                        Default = sid2;
                        DefaultEffort = Value(savedDoc.RootElement, "effort");
                    }
                }
            }
            catch (Exception error) when (error is IOException or JsonException) { }
        }
    }

    public void SaveDefault(string modelId, string? effort)
    {
        lock (_discoveryGate) SaveSelection(modelId, effort);
    }

    private void SaveSelection(string modelId, string? effort)
    {
        if (Find(modelId) == null) return;
        Default = modelId;
        DefaultEffort = string.IsNullOrWhiteSpace(effort) ? null : effort;
        try { TurnStore.Write(Path.Combine(settings.WebState, "default-model.json"), new { model = Default, effort = DefaultEffort }); }
        catch (IOException) { }
    }

    // These are credential cards only. Nothing becomes selectable until /models succeeds.
    private readonly Dictionary<string, (Uri Endpoint, ModelBinding Binding)> _channels = new();
    private string CatalogFile(string provider, Uri endpoint) =>
        Path.Combine(settings.WebState, "catalog-" + TurnStore.Hash(new { provider, endpoint }) + ".json");

    public IEnumerable<object> Channels() => _channels.Select(entry => new {
        provider = entry.Key, providerName = entry.Value.Binding.Name ?? entry.Key, endpoint = entry.Value.Endpoint,
        api = "openai-completions", needsKey = true, helpUrl = entry.Value.Binding.HelpUrl
    });

    private ChannelModel Discovered(string provider, string name)
    {
        var (endpoint, binding) = _channels[provider];
        return new(new(provider, endpoint, "openai-completions", name), false, false,
            ProviderName: binding.Name, HelpUrl: binding.HelpUrl);
    }

    public async Task ConfigureChannel(string provider, string? key, CancellationToken token)
    {
        if (!_channels.TryGetValue(provider, out var channel)) throw new KeyNotFoundException();
        if (string.IsNullOrWhiteSpace(key) || key.Length > 16384 || key.Any(char.IsControl))
            throw new ArgumentException("凭据无效。");
        var names = provider == DeepSeekAPI.ID ? await DeepSeekAPI.Official.Models(key.Trim(), token)
            : await ModelSettings.Discover(new(channel.Endpoint.AbsoluteUri, key), token);
        if (names.Length == 0) throw new InvalidOperationException("账号没有可用模型。");
        var rows = names.Select(name => Discovered(provider, name)).ToArray();
        await _edit.WaitAsync(token);
        try
        {
            await rows[0].Provider.SetKeyAsync(key.Trim(), token);
            TurnStore.Write(CatalogFile(provider, channel.Endpoint), names);
            var ids = rows.Select(r => r.ID).ToHashSet();
            foreach (var row in _models.Values.Where(r => r.Provider.ID == provider &&
                r.Provider.Endpoint == channel.Endpoint && !r.Custom && !ids.Contains(r.ID)))
                _models.TryRemove(row.ID, out _);
            foreach (var row in rows) _models[row.ID] = row;
            if (Default == null || !_models.ContainsKey(Default)) Default = rows[0].ID;
        }
        finally { _edit.Release(); }
    }

    internal async Task ClearDeepSeekKey(CancellationToken token)
    {
        await _edit.WaitAsync(token);
        try { DeepSeekAPI.Provider.ClearKey(); }
        finally { _edit.Release(); }
    }

    public async Task CredentialAsync(string id, string? value, CancellationToken token)
    {
        if (settings.GatewayOnly || Get(id) is not { Personal: true } item)
            throw new UnauthorizedAccessException();
        if (value != null && (string.IsNullOrWhiteSpace(value) || value.Length > 16384 || value.Any(char.IsControl)))
            throw new ArgumentException("凭据无效。");
        if (item.Provider.ID == DeepSeekAPI.ID && item.Provider.Endpoint == DeepSeekAPI.Endpoint &&
            item.Provider.API == DeepSeekAPI.Provider.API)
        {
            if (value == null) await ClearDeepSeekKey(token);
            else await ConfigureChannel(DeepSeekAPI.ID, value, token);
            return;
        }
        await _edit.WaitAsync(token);
        try
        {
            if (value == null) item.Provider.ClearKey();
            else await item.Provider.SetKeyAsync(value.Trim(), token);
            if (item.Login != null) await item.Login.ClearAsync(token);
        }
        finally { _edit.Release(); }
    }

    public async Task<string> SaveAsync(ModelSetup input, CancellationToken token)
    {
        if (settings.GatewayOnly || !Regex.IsMatch(input.Provider, @"\A[\w-]{1,64}\z") ||
            input.API is not ("openai-completions" or "openai-responses") ||
            string.IsNullOrWhiteSpace(input.Model) || input.Model.Length > 180 ||
            input.Window is < 128 or > 10_000_000 || input.Output <= 0 || input.Output >= input.Window)
            throw new ArgumentException("渠道、模型或上下文参数无效。");
        var model = new ModelProvider(input.Provider, ModelProvider.Server(input.Endpoint), input.API, input.Model,
            input.Window, input.Output);
        var item = new ChannelModel(model, false, true);
        await _edit.WaitAsync(token);
        try
        {
            foreach (var row in Options.Where(row => row.Provider.ID == input.Provider))
            {
                if (!row.Custom) throw new InvalidOperationException("内置渠道由宿主提供，请通过独立渠道添加模型。");
                if (row.Provider.Endpoint != model.Endpoint || row.Provider.API != model.API)
                    throw new InvalidOperationException("请保留现有模型及其地址，或添加新渠道。");
            }
            if (!string.IsNullOrWhiteSpace(input.Key)) await model.SetKeyAsync(input.Key, token);
            if (!_models.TryGetValue(item.ID, out var existing) || existing.Custom)
            {
                TurnStore.Write(PathName, _models.Values.Where(m => m.Custom && m.ID != item.ID)
                    .Select(m => m.Provider).Append(model).ToArray());
                _models[item.ID] = item;
            }
            TurnStore.Write(Path.Combine(settings.WebState, "default-model.json"), item.ID);
            Default = item.ID;
            return item.ID;
        }
        finally { _edit.Release(); }
    }

    public ModelConnection Connect(ChannelModel model, HttpRequest request, string session, string turn)
    {
        if (model.Agent?.Protocol == "ag-ui")
        {
            HostFeatures.Local(settings, request);
            WorkspaceFiles.Local(request.HttpContext);
            return model.Local();
        }
        var grant = request.Headers["x-dsh-model-grant"].ToString();
        if (!settings.GatewayOnly && !WebHost.Remote(request.HttpContext) && !request.Headers.ContainsKey("x-dsh-model-remote") &&
            !request.Headers.ContainsKey("x-dsh-model-grant"))
        {
            return model.Local();
        }
        if (model.Agent != null)
        {
            // Only the authenticated product adapter can authorize a registered process.
            // An API gateway grant is neither required nor forwarded to the CLI.
            if (!model.RemoteAvailable(request.HttpContext, settings)) throw new UnauthorizedAccessException();
            return model.Local();
        }
        // Managed turns retain their explicit gateway authorization. Only an
        // authenticated owner of a personal host may use its local credentials.
        if (!request.Headers.ContainsKey("x-dsh-model-grant") && model.RemoteLocal(request.HttpContext, settings))
            return model.Local();
        if (model.RemoteMachine(request.HttpContext))
        {
            if (settings.ModelGatewayUrl != null || request.Headers.ContainsKey("x-dsh-model-grant"))
                throw new InvalidOperationException("此构建机由个人模型网关管理，请选择个人渠道。");
            return model.Identity!.Connect(model.Provider);
        }
        if (WebHost.SharedRemote(request.HttpContext) && settings.ModelGatewayUrl == null &&
            !request.Headers.ContainsKey("x-dsh-model-grant"))
        {
            if (model.RemoteOwner(request.HttpContext) is not { } owner)
                throw new InvalidOperationException("无法确认当前账号与构建机登录一致，请切换到宿主应用后重试。");
            return model.Login!.Connect(model.Provider, owner);
        }
        if (WebHost.Remote(request.HttpContext) && model.SupportsRemoteGateway && grant.Length == 0)
            throw new InvalidOperationException("Remote 未签发个人模型授权，请检查服务器的模型网关配置。");
        var gateway = model.Gateway && settings.ModelGatewayUrl != null ? new Uri(settings.ModelGatewayUrl) :
            model.SupportsRemoteGateway && request.HttpContext.Items[typeof(Heron.AI.MAF.WebProductContext)] is Heron.AI.MAF.IWebProduct adapter
                ? adapter.RemoteModelGateway : null;
        if (gateway == null || grant.Length > 2048 ||
            !Regex.IsMatch(grant, @"\A[\w-]+\.[\w-]+\z")) throw new UnauthorizedAccessException();
        using var doc = JsonDocument.Parse(Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(grant.Split('.')[0]));
        var claims = doc.RootElement;
        if (claims.GetProperty("session").GetString() != session || claims.GetProperty("request").GetString() != turn ||
            string.IsNullOrEmpty(claims.GetProperty("user").GetString()) ||
            claims.GetProperty("expiresAt").GetInt64() <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            throw new UnauthorizedAccessException();
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        http.DefaultRequestHeaders.Add("x-dsh-model-grant", grant);
        http.DefaultRequestHeaders.Add("x-dsh-model-session", session);
        var endpoint = new Uri(gateway, Uri.EscapeDataString(model.Provider.ID));
        return new(model.Provider with { Endpoint = endpoint }, "gateway", http);
    }
}

internal sealed class ModelConnection(ModelProvider model, string? key, HttpClient? http, ExternalAgent? external = null) : IDisposable
{
    public ExternalAgent? Agent => external;
    internal string? RemoteOwner { get; init; }
    internal ProviderWeb? Web { get; init; }
    internal bool AllowsControl(HttpContext context) => RemoteOwner == null || !WebHost.Remote(context) ||
        (context.Items[typeof(Heron.AI.MAF.WebProductContext)] is Heron.AI.MAF.IWebProduct host &&
         host.RemoteLoginOwner(context, model.ID) == RemoteOwner);
    public IChatClient CreateClient(string? selected = null) => (model with { Model = selected ?? model.Model }).CreateClient(key, http);
    public void Dispose() => http?.Dispose();
}
