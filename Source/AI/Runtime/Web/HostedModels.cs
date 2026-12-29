using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

// Only a built-in product can supply a transport binding. Downloaded model lists
// cannot name an identity file, change its destination, or add request headers.
internal sealed record ModelBinding(string Auth, string? Path = null, string? IdentityPath = null,
    string? Header = null, string? Field = null, string[]? HostIntegrations = null,
    string[]? MachineEditions = null, string? EditionHeader = null, string? MachineHeader = null,
    string? LoginHint = null, string? Offer = null, LoginConfig? Login = null,
    string? Name = null, string? Discover = null, string? HelpUrl = null, string? QuotaPath = null, string? WebPath = null,
    string? ChatAuth = null);

internal sealed class HostedIdentity
{
    public Uri Endpoint { get; }
    private readonly ModelBinding _binding;
    private readonly string? _file;
    private readonly string? _machineEdition;
    public string Hint => _binding.LoginHint ?? "请先登录宿主账户。";
    public bool Available => UsesMachineIdentity || Token() != null;
    public bool UsesMachineIdentity => _machineEdition != null;

    public HostedIdentity(WebSettings settings, ModelBinding binding, Uri server)
    {
        _binding = binding;
        if (binding.Path == null || !binding.Path.StartsWith('/') || !binding.Path.EndsWith('/') ||
            binding.IdentityPath == null || Path.IsPathRooted(binding.IdentityPath) ||
            binding.IdentityPath.Split('/', '\\').Contains("..") || string.IsNullOrWhiteSpace(binding.Field))
            throw new InvalidDataException("Invalid product identity configuration.");
        Endpoint = new Uri(server, binding.Path);
        if (Endpoint.Scheme is not ("http" or "https") || Endpoint.GetLeftPart(UriPartial.Authority) != server.GetLeftPart(UriPartial.Authority) ||
            Endpoint.UserInfo != "" || Endpoint.Query != "" || Endpoint.Fragment != "")
            throw new InvalidDataException("Invalid product model endpoint.");
        if (settings.HostEdition != null && binding.MachineEditions?.Contains(settings.HostEdition) == true)
            _machineEdition = settings.HostEdition;
        var headers = UsesMachineIdentity ? new[] {binding.MachineHeader, binding.EditionHeader} : new[] {binding.Header};
        if (headers.Any(h => h == null || !Regex.IsMatch(h, @"\Ax-[a-z0-9-]{1,64}\z")))
            throw new InvalidDataException("Invalid identity header.");
        _file = settings.IdentityFile ?? (settings.LocalRoot == null ? null : Path.Combine(settings.LocalRoot, binding.IdentityPath));
    }

    private string? Token()
    {
        if (_file == null || !File.Exists(_file)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(_file));
            return doc.RootElement.TryGetProperty(_binding.Field!, out var field) &&
                field.ValueKind == JsonValueKind.String && field.GetString() is { Length: > 0 and <= 4096 } token &&
                token.All(c => c is > ' ' and < (char)127) ? token : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
        { return null; }
    }

    public ModelConnection Connect(ModelProvider provider)
    {
        if (provider.API != "openai-completions" || provider.Endpoint != Endpoint || !Available)
            throw new InvalidOperationException(Hint);
        return new(provider, "host", new HttpClient(new IdentityHandler(this)))
        {
            Web = ProviderWeb.Create(Endpoint, _binding.WebPath, uri => new IdentityHandler(this, web: uri))
        };
    }

    public bool HasQuota => _binding.QuotaPath != null;
    private Uri QuotaEndpoint
    {
        get
        {
            var uri = new Uri(Endpoint, "../quota");
            if (!HasQuota || uri.AbsolutePath != _binding.QuotaPath) throw new InvalidOperationException();
            return uri;
        }
    }

    public async Task<JsonDocument> ReadQuotaAsync(CancellationToken token)
    {
        using var client = new HttpClient(new IdentityHandler(this, quota: true))
            { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 32 * 1024 };
        using var response = await client.GetAsync(QuotaEndpoint, token);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
    }

    private sealed class IdentityHandler(HostedIdentity identity, bool quota = false, Uri? web = null) : DelegatingHandler(
        new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var expected = quota ? identity.QuotaEndpoint : web ?? new Uri(identity.Endpoint.AbsoluteUri.TrimEnd('/') + "/chat/completions");
            if (request.Method != (quota ? HttpMethod.Get : HttpMethod.Post) || request.RequestUri != expected) throw new UnauthorizedAccessException();
            request.Headers.Authorization = null;
            if (identity._machineEdition is { } edition)
            {
                request.Headers.Add(identity._binding.EditionHeader!, edition);
                request.Headers.Add(identity._binding.MachineHeader!, Regex.Replace(Environment.MachineName.ToLowerInvariant(), "[^a-z0-9_.-]", "_"));
            }
            else request.Headers.Add(identity._binding.Header!, identity.Token() ?? throw new InvalidOperationException(identity.Hint));
            var response = await base.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode) return response;
            // Upstream diagnostics may reflect identity headers. Keep only the status in durable run state.
            var status = response.StatusCode;
            response.Dispose();
            return new HttpResponseMessage(status) { RequestMessage = request };
        }
    }
}
