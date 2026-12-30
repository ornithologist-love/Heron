using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.AI;
using System.ClientModel;

// Same directory contract as the Web ProviderRegistry. Only the host selects a catalog and channel.
internal sealed record ModelProvider(string ID, Uri Endpoint, string API, string Model, int? Window = null, int? Output = null)
{
    public string RouteID() => TurnStore.Hash(new { ID, Endpoint, API, Model });

    // DSH's direct DeepSeek and OpenAI-compatible adapters have different fallbacks.
    // A routed model's explicit output limit always wins, even above half the window.
    public const int DefaultWindow = 1_000_000;
    public (int Window, int Output) Limits(int? context = null, int? completion = null)
    {
        var window = context ?? Window ?? DefaultWindow;
        var fallback = Endpoint.Host == "api.deepseek.com" ? 256_000 : 128_000;
        var output = completion ?? Output ?? Math.Min(fallback, window / 2);
        if (output <= 0 || output >= window)
            throw new ArgumentException("Output limit must be smaller than the context window.");
        return (window, output);
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<string, (int Window, int Output)>? ModelLimits { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlySet<string> TextOnlyModels { get; init; } = new HashSet<string>();

    public static Uri Server(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback) &&
        uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "" ? uri :
            throw new ArgumentException("Expected an HTTPS or loopback HTTP endpoint without credentials, query or fragment.");

    public static async Task<ModelProvider> ResolveAsync(string id, string model, CancellationToken token)
    {
        using var directory = await DirectoryAsync(null, token);
        return Resolve(directory.RootElement, id, model);
    }

    public static async Task<JsonDocument> DirectoryAsync(string? source, CancellationToken token)
    {
        source ??= Environment.GetEnvironmentVariable("HERON_MAF_PROVIDER_CATALOG");
        var bundled = Path.Combine(Heron.AI.MAF.Hosting.Root, "provider-catalog.json");
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 1024 * 1024
        };
        return JsonDocument.Parse(string.IsNullOrWhiteSpace(source)
            ? await File.ReadAllBytesAsync(bundled, token)
            : await http.GetByteArrayAsync(Server(source), token));
    }

    public static ModelProvider Resolve(JsonElement root, string id, string model, Uri? boundEndpoint = null,
        Dictionary<string, (int Window, int Output)>? limits = null)
    {
        if (id == "default") id = root.GetProperty("default_provider").GetString()!;
        if (root.GetProperty("schema_version").GetInt32() != 1 ||
            !root.GetProperty("providers").TryGetProperty(id, out var channel) ||
            channel.GetProperty("transport").GetString() != "llm")
            throw new ArgumentException("Unknown or unsupported LLM provider.");
        var api = channel.GetProperty("api").GetString();
        if (api is not ("openai-completions" or "openai-responses"))
            throw new ArgumentException("This provider requires the hosted adapter.");
        var endpoint = boundEndpoint ?? Server(channel.GetProperty("base_url").GetString()!);
        if (model == "default") model = channel.GetProperty("default_model").GetString()!;
        var selected = channel.GetProperty("models").EnumerateArray().SingleOrDefault(m => m.GetProperty("id").GetString() == model);
        if (selected.ValueKind != JsonValueKind.Object ||
            selected.TryGetProperty("heron_ai_agent_unsupported", out var unsupported) && unsupported.GetBoolean())
            throw new ArgumentException("Model unavailable for this provider.");
        static int? LimitOf(JsonElement entry, string field) =>
            entry.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out var n) && n is > 0 and <= 10_000_000 ? n : null;
        ModelProvider Route(JsonElement row, string name) => new(id, endpoint, api, name,
            LimitOf(row, "context_window") ?? LimitOf(channel, "context_window"),
            LimitOf(row, "max_tokens") ?? LimitOf(channel, "max_tokens"));
        var provider = Route(selected, model);
        if (limits == null)
        {
            limits = new();
            foreach (var row in channel.GetProperty("models").EnumerateArray())
            {
                var name = row.GetProperty("id").GetString()!;
                var route = Route(row, name);
                if (route.Output < (route.Window ?? DefaultWindow) || route.Output == null)
                    limits[name] = route.Limits();
            }
        }
        limits[model] = provider.Limits();
        return provider with { ModelLimits = limits };
    }

    // Never send a stored provider key to a different endpoint after a catalog change.
    private ProtectedStore Credentials => new("providers", TurnStore.Hash(new { ID, Endpoint, API }));

    public async Task SetKeyAsync(CancellationToken token)
    {
        if (!Console.IsInputRedirected) throw new ArgumentException("Pipe a provider API key through stdin.");
        var key = await Console.In.ReadLineAsync(token);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        await SetKeyAsync(key, token);
    }

    public void ClearKey() => Credentials.Remove();
    public Task SetKeyAsync(string key, CancellationToken token) => Credentials.WriteAsync(key, token);
    public string? Key() => Credentials.Read<string>();
    public IChatClient CreateClient() =>
        CreateClient(ID == "" ? Environment.GetEnvironmentVariable("HERON_MAF_API_KEY") : Credentials.Read<string>());

    public IChatClient CreateClient(string? key, HttpClient? http = null)
    {
        if (string.IsNullOrWhiteSpace(key) && !Endpoint.IsLoopback)
            throw new InvalidOperationException(ID == "" ? "HERON_MAF_API_KEY is required." : "Configure this channel with --provider-key first.");
        var credential = new ApiKeyCredential(string.IsNullOrWhiteSpace(key) ? "local" : key);
#pragma warning disable OPENAI001 // The Responses adapter is experimental in the pinned SDK.
        var options = new OpenAI.OpenAIClientOptions { Endpoint = Endpoint };
        options.AddPolicy(new ChatStreamPolicy(), System.ClientModel.Primitives.PipelinePosition.PerCall);
        if (http != null) options.Transport = new System.ClientModel.Primitives.HttpClientPipelineTransport(http);
        return API == "openai-responses"
            ? new OpenAI.Responses.ResponsesClient(credential, new() { Endpoint = Endpoint }).AsIChatClient(Model)
            : new OpenAI.Chat.ChatClient(Model, credential, options).AsIChatClient();
#pragma warning restore OPENAI001
    }
}

// Keep provider credentials and SDK OAuth tokens out of session journals and MCP manifests.
internal sealed class ProtectedStore(string purpose, string id)
{
    private static readonly Lazy<IDataProtectionProvider> Protection = new(() => DataProtectionProvider.Create("Heron.AI.MAF"));
    private readonly string _path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Heron.AI", purpose, id);
    private IDataProtector Protector => Protection.Value.CreateProtector(purpose, id);

    public void Remove()
    {
        try { File.Delete(_path); }
        catch (DirectoryNotFoundException) { } // No prior sign-in to clear on first API key setup.
    }
    public T? Read<T>() where T : class => File.Exists(_path)
        ? JsonSerializer.Deserialize<T>(Protector.Unprotect(File.ReadAllBytes(_path))) : null;

    public async Task WriteAsync<T>(T value, CancellationToken token, bool overwrite = true)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var pending = _path + "." + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllBytesAsync(pending, Protector.Protect(JsonSerializer.SerializeToUtf8Bytes(value)), token);
            File.Move(pending, _path, overwrite);
        }
        finally { File.Delete(pending); }
    }
}
