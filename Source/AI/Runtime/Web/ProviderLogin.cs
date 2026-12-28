using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

internal sealed record LoginConfig(string Endpoint, string Label, Dictionary<string, string> Headers,
    Dictionary<string, string?>? StateQuery = null, Dictionary<string, string>? BrowserQuery = null,
    string? OwnerEmailDomain = null);

// Browser sign-in for the bundled enterprise channel. Only a login URL and the
// completion status cross the bridge. Manual keys remain separate from SSO.
internal sealed class ProviderLogin(string channel, LoginConfig config, string? webPath)
{
    private sealed record Grant(string AccessToken, string? RefreshToken, DateTimeOffset Expiry);
    private sealed record Attempt(string ID, string State, DateTimeOffset Expiry);
    private readonly ProtectedStore _store = new("sign-in", TurnStore.Hash(new { channel, config.Endpoint }));
    private readonly Uri _endpoint = ModelProvider.Server(config.Endpoint);
    private readonly SemaphoreSlim _write = new(1);
    private Attempt? _attempt;
    public string Label => config.Label;
    public bool SignedIn => _store.Read<Grant>() != null;
    private static bool Usable(Grant grant) =>
        grant.Expiry > DateTimeOffset.UtcNow || !string.IsNullOrEmpty(grant.RefreshToken);
    // Local connections use a manual key only if there is no saved sign-in.
    public bool? StoredGrantUsable => _store.Read<Grant>() is { } grant ? Usable(grant) : null;
    // Only inspect an SSO grant obtained from the pinned login endpoint and
    // saved in ProtectedStore. Display names and pasted keys are not identities.
    private bool Matches(Grant grant, string owner)
    {
        if (grant.AccessToken?.Split('.') is not [_, var payload, { Length: > 0 }]) return false;
        try
        {
            using var doc = JsonDocument.Parse(WebEncoders.Base64UrlDecode(payload));
            var claims = doc.RootElement;
            if (claims.ValueKind != JsonValueKind.Object) return false;
            var account = Read(claims, "preferred_username");
            var email = Read(claims, "email");
            bool Same(string value) => string.Equals(value, owner, StringComparison.OrdinalIgnoreCase) ||
                config.OwnerEmailDomain is { Length: > 0 } domain &&
                string.Equals(value, owner + "@" + domain, StringComparison.OrdinalIgnoreCase);
            if (email != null && !Same(email)) return false;
            if (account != null) return Same(account);
            return email != null && claims.TryGetProperty("email_verified", out var verified) &&
                verified.ValueKind == JsonValueKind.True;
        }
        catch (Exception e) when (e is JsonException or FormatException or ArgumentException) { return false; }
    }

    public bool CanReuse(string owner)
    {
        try
        {
            return _store.Read<Grant>() is { } grant && Usable(grant) && Matches(grant, owner);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or System.Security.Cryptography.CryptographicException)
        { return false; }
    }
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 1024 * 1024 };

    public static void Register(WebApplication app, WebSettings settings, Func<WebModels> models)
    {
        ProviderLogin Resolve(HttpRequest request, string id)
        {
            HostFeatures.Local(settings, request);
            return models().Get(id).Login ?? throw new KeyNotFoundException();
        }
        const string path = "/api/models/{id}/login";
        app.MapPost(path, (HttpRequest request, string id, CancellationToken token) =>
            Resolve(request, id).Start(token));
        app.MapPost(path + "/{attempt}", (HttpRequest request, string id, string attempt, CancellationToken token) =>
            Resolve(request, id).Poll(attempt, token));
        app.MapDelete(path, async (HttpRequest request, string id, CancellationToken token) =>
        {
            await Resolve(request, id).ClearAsync(token);
            return Results.NoContent();
        });
    }

    private async Task<JsonElement> Request(string path, CancellationToken token, string? refresh = null)
    {
        var get = path.StartsWith("token?", StringComparison.Ordinal);
        using var request = new HttpRequestMessage(get ? HttpMethod.Get : HttpMethod.Post, new Uri(_endpoint, "plugin/auth/" + path));
        if (!get) request.Content = JsonContent.Create(new { });
        foreach (var (name, value) in config.Headers) request.Headers.Add(name, value);
        request.Headers.Accept.ParseAdd("application/json");
        if (refresh == null)
        {
            request.Headers.Add("X-No-Authorization", "true");
            request.Headers.Add("X-No-User-Id", "true");
        }
        else request.Headers.Authorization = new("Bearer", refresh);
        using var result = await Client.SendAsync(request, token);
        if (!result.IsSuccessStatusCode) return default;
        using var body = JsonDocument.Parse(await result.Content.ReadAsByteArrayAsync(token));
        var root = body.RootElement;
        return root.TryGetProperty("code", out var code) && code.TryGetInt32(out var n) && n == 0 &&
            root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object ? data.Clone() : default;
    }

    private static string? Read(JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private async Task<object> Start(CancellationToken token)
    {
        var data = await Request(QueryHelpers.AddQueryString("state", config.StateQuery ?? new() { ["platform"] = "CLI" }), token);
        var state = Read(data, "state");
        if (string.IsNullOrEmpty(state)) throw new InvalidOperationException("暂时无法发起登录。");
        var url = Read(data, "authUrl")?.Replace("&amp;", "&") ??
            QueryHelpers.AddQueryString(new Uri(_endpoint, "/login?platform=CLI").AbsoluteUri, "state", state);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var login) || login.UserInfo.Length > 0 ||
            login.GetLeftPart(UriPartial.Authority) != _endpoint.GetLeftPart(UriPartial.Authority))
            throw new InvalidOperationException("登录地址不属于当前渠道。");
        var query = QueryHelpers.ParseQuery(login.Query);
        if (config.BrowserQuery != null)
            foreach (var (name, value) in config.BrowserQuery) query[name] = value;
        var attempt = new Attempt(Guid.NewGuid().ToString("N"), state, DateTimeOffset.UtcNow.AddMinutes(10));
        Interlocked.Exchange(ref _attempt, attempt);
        return new { attempt.ID, url = QueryHelpers.AddQueryString(login.GetLeftPart(UriPartial.Path), query) + login.Fragment };
    }

    private static Grant? Parse(JsonElement data, string? refresh = null)
    {
        if (Read(data, "accessToken") is not { Length: > 0 } access || access.Any(char.IsControl)) return null;
        var seconds = data.TryGetProperty("expiresIn", out var life) && life.TryGetInt32(out var n) ? n : 86400;
        var expiry = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(seconds, 1, 31_536_000));
        if (access.Split('.') is [_, var payload, _])
        {
            try
            {
                using var claims = JsonDocument.Parse(WebEncoders.Base64UrlDecode(payload));
                if (claims.RootElement.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var ts))
                    expiry = DateTimeOffset.FromUnixTimeSeconds(ts);
            }
            catch (Exception e) when (e is JsonException or FormatException or ArgumentException or InvalidOperationException) { }
        }
        return new(access, Read(data, "refreshToken") ?? refresh, expiry);
    }

    private async Task<object> Poll(string id, CancellationToken token)
    {
        var current = _attempt;
        if (current?.ID != id || current.Expiry <= DateTimeOffset.UtcNow) throw new InvalidOperationException("登录已过期。");
        var grant = Parse(await Request("token?state=" + Uri.EscapeDataString(current.State), token));
        if (grant == null) return new { signedIn = false };
        await _write.WaitAsync(token);
        try
        {
            if (Interlocked.CompareExchange(ref _attempt, null, current) != current) throw new InvalidOperationException("登录已取消。");
            await _store.WriteAsync(grant, token);
            return new { signedIn = true };
        }
        finally { _write.Release(); }
    }

    public async Task ClearAsync(CancellationToken token)
    {
        await _write.WaitAsync(token);
        try { Interlocked.Exchange(ref _attempt, null); _store.Remove(); }
        finally { _write.Release(); }
    }

    private async Task<string> Access(CancellationToken token, string? owner)
    {
        await _write.WaitAsync(token);
        try
        {
            var grant = _store.Read<Grant>() ?? throw new InvalidOperationException("已退出登录。");
            if (owner != null && !Matches(grant, owner)) throw new UnauthorizedAccessException();
            if (grant.Expiry <= DateTimeOffset.UtcNow.AddMinutes(5) && grant.RefreshToken is { Length: > 0 } refresh)
            {
                var next = Parse(await Request("token/refresh", token, refresh), refresh);
                if (next != null && owner != null && !Matches(next, owner)) throw new UnauthorizedAccessException();
                if (next != null) await _store.WriteAsync(grant = next, token);
            }
            if (grant.Expiry <= DateTimeOffset.UtcNow) throw new InvalidOperationException("登录已过期，请重新登录。");
            return grant.AccessToken;
        }
        finally { _write.Release(); }
    }

    public ProviderWeb? Web(string? owner, string? key = null) =>
        ProviderWeb.Create(_endpoint, webPath, uri => new Handler(this, owner, uri, key));

    public ModelConnection Connect(ModelProvider provider, string? owner = null) =>
        new(provider, "host", new HttpClient(new Handler(this, owner))) { RemoteOwner = owner, Web = Web(owner) };

    private sealed class Handler(ProviderLogin login, string? owner, Uri? web = null, string? key = null) : DelegatingHandler(
        new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method != HttpMethod.Post || request.RequestUri != (web ?? new Uri(login._endpoint, "chat/completions")))
                throw new UnauthorizedAccessException();
            request.Headers.Authorization = new("Bearer", key ?? await login.Access(token, owner));
            var response = await base.SendAsync(request, token);
            if (response.IsSuccessStatusCode) return response;
            response.Dispose();
            return new HttpResponseMessage(response.StatusCode) { RequestMessage = request };
        }
    }
}
