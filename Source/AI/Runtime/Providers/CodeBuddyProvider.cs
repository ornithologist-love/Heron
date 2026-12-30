using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

internal sealed record CodeBuddyConfig(string Endpoint, string[] Models, string? DefaultModel = null, string Auth = "x-api-key");

internal static class CodeBuddyProvider
{
    public const string ID = "codebuddy";
    private static readonly Lazy<JsonObject> Templates = new(() =>
    {
        using var stream = typeof(CodeBuddyProvider).Assembly.GetManifestResourceStream("Heron.AI.CodeBuddy.Models")!;
        return JsonNode.Parse(stream)!.AsObject();
    });

    internal static JsonElement PublicCatalog(CodeBuddyConfig config)
    {
        var endpoint = ModelProvider.Server(config.Endpoint);
        var models = config.Models;
        if (config.Auth is not ("x-api-key" or "bearer") || endpoint.AbsolutePath.TrimEnd('/').EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase) ||
            models is not { Length: > 0 and <= 200 } || models.Any(id => id == null || !Regex.IsMatch(id, @"\A[a-zA-Z0-9._:/-]{1,180}\z")) ||
            models.Distinct(StringComparer.Ordinal).Count() != models.Length ||
            config.DefaultModel != null && !models.Contains(config.DefaultModel, StringComparer.Ordinal))
            throw new ArgumentException("CodeBuddy requires a chat base URL, authentication mode and valid model IDs.");
        var channel = new JsonObject
        {
            ["base_url"] = endpoint.AbsoluteUri,
            ["default_model"] = config.DefaultModel ?? models[0],
            ["help_url"] = "https://www.codebuddy.ai/profile/keys",
            ["models"] = new JsonArray(models.Select(id => (JsonNode)new JsonObject { ["id"] = id }).ToArray()),
        };
        Expand(channel);
        return JsonSerializer.SerializeToElement(new JsonObject
        {
            ["schema_version"] = 1, ["default_provider"] = ID,
            ["providers"] = new JsonObject { [ID] = channel }
        });
    }

    // Only the trusted bundled directory may opt into the shared model metadata.
    internal static JsonElement ExpandProductCatalog(JsonElement root)
    {
        if (!root.GetProperty("providers").TryGetProperty(ID, out var channel) ||
            !channel.TryGetProperty("template", out var template) || template.ValueKind != JsonValueKind.String || template.GetString() != ID) return root;
        var data = JsonNode.Parse(root.GetRawText())!;
        Expand(data["providers"]![ID]!.AsObject());
        return JsonSerializer.SerializeToElement(data);
    }

    private static void Expand(JsonObject channel)
    {
        channel["name"] ??= "CodeBuddy";
        channel["transport"] = "llm";
        channel["api"] = "openai-completions";
        foreach (var item in channel["models"]!.AsArray())
        {
            var row = item!.AsObject();
            var source = Templates.Value[row["id"]!.GetValue<string>()]?.AsObject();
            if (source == null) continue;
            foreach (var (name, value) in source)
                if (!row.ContainsKey(name)) row[name] = value?.DeepClone();
        }
    }

    internal static HttpClient Connect(Uri endpoint, string auth, string? key) => new(Wire(endpoint, auth, key,
        new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }));

    internal static HttpMessageHandler Wire(Uri endpoint, string auth, string? key, HttpMessageHandler next) =>
        new ChatHandler(new Uri(endpoint.AbsoluteUri.TrimEnd('/') + "/chat/completions"), auth, key, next);

    private sealed class ChatHandler(Uri target, string auth, string? key, HttpMessageHandler next) : DelegatingHandler(next)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method != HttpMethod.Post || request.RequestUri != target) throw new UnauthorizedAccessException();
            request.Headers.Remove("X-Api-Key");
            request.Headers.Authorization = null;
            if (key != null)
            {
                if (auth == "bearer") request.Headers.Authorization = new("Bearer", key);
                else request.Headers.Add("X-Api-Key", key);
            }
            var response = await base.SendAsync(request, token);
            if (response.IsSuccessStatusCode) return response;
            var sanitized = new HttpResponseMessage(response.StatusCode)
            {
                RequestMessage = request,
                ReasonPhrase = response.ReasonPhrase
            };
            if (response.Headers.RetryAfter is { } retryAfter)
                sanitized.Headers.RetryAfter = retryAfter;
            response.Dispose();
            return sanitized;
        }
    }
}
