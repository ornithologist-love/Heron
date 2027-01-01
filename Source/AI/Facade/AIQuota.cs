using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace HeronAI.Facade;

internal sealed record QuotaData(QuotaProvider[]? Providers, QuotaProvider? Provider, QuotaProvider? Snapshot, bool Refreshing);
internal sealed record QuotaProvider(string Id, string Name, string State, bool Billing, string? Plan,
    string? Note, string? Summary, string? Warning, long? UpdatedAt, DateTimeOffset? ResetsAt,
    bool Configured, QuotaConfig? Config, QuotaMetric[]? Metrics)
{
    public bool Active => State is "ready" or "error";
    public string? AgyUpdated => Id == "agy" && State == "ready" && UpdatedAt is long time
        ? $"更新于 {DateTimeOffset.FromUnixTimeMilliseconds(time).LocalDateTime:MM-dd HH:mm}" : null;
    public QuotaMetric? Peak => State == "ready" ? Metrics?.Where(m => m.Percent != null).MaxBy(m => m.Percent) : null;
}
internal sealed record QuotaConfig(string Title, string Description, bool CanClear, QuotaLink[]? Links, QuotaField[] Fields);
internal sealed record QuotaField(string Label, string Placeholder, string Hint);
internal sealed record QuotaLink(string Label, Uri Url);
internal sealed record QuotaMetric(string Label, double? UsedPercent, double Used, double? Limit,
    string? Format, string? Unit, DateTimeOffset? ResetsAt)
{
    public double? Percent => UsedPercent is double p ? Math.Clamp(p, 0, 100)
        : Limit is > 0 ? Math.Clamp(Used / Limit.Value * 100, 0, 100) : null;

    public string Amount(double n) => Format switch
    {
        "tokens" when n >= 1e8 => $"{n / 1e8:0.##}亿",
        "tokens" when n >= 1e4 => $"{n / 1e4:0.#}万",
        "usd" => $"US${n:0.##}",
        _ => $"{Unit}{n:0.##}"
    };

    public string Display(bool remaining = false)
    {
        if (UsedPercent != null) return $"{Math.Round((remaining ? 100 - Percent : Percent)!.Value, MidpointRounding.AwayFromZero)}%";
        if (Limit is not > 0) return Amount(Used);
        return $"{Amount(remaining ? Math.Max(0, Limit.Value - Used) : Used)} / {Amount(Limit.Value)}";
    }
}

public sealed partial class AIRuntime
{
    private static readonly HttpClient QuotaClient = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(45) };

    internal async Task<QuotaData> ReadQuotaAsync(CancellationToken token, bool fast = false, bool refresh = false,
        string? provider = null, string? action = null, string? value = null)
    {
        var ready = await StartAsync(token);
        var origin = $"http://127.0.0.1:{ready.Port}";
        var path = action != null ? "config" : fast ? "usage?fast=1" : refresh ? "usage?refresh=1" : "usage";
        if (action == null && provider != null) path += "&provider=" + Uri.EscapeDataString(provider);
        using var request = new HttpRequestMessage(action == null ? HttpMethod.Get : HttpMethod.Post,
            $"{origin}/heron-ai-host/quota/{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _hostToken);
        if (action != null)
        {
            request.Headers.Add("Origin", origin);
            request.Content = JsonContent.Create(new { provider, action, values = new { token = value } });
        }
        using var response = await QuotaClient.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<QuotaData>(token) ?? throw new InvalidDataException();
    }
}
