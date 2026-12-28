using System.Globalization;
using System.Net;
using System.Text.Json;

internal sealed record DeepSeekWallet(string Currency, string TotalBalance, string GrantedBalance, string ToppedUpBalance);
internal sealed record DeepSeekBalance(bool IsAvailable, DeepSeekWallet[] BalanceInfos);

internal sealed class DeepSeekAPIError(string code, int status, string message) : Exception(message)
{
    public string Code { get; } = code;
    public int Status { get; } = status;
}

internal sealed class DeepSeekAPI(HttpClient client)
{
    public const string ID = "deepseek";
    public const string KeysUrl = "https://platform.deepseek.com/api_keys";
    public static readonly Uri Endpoint = new("https://api.deepseek.com/");
    public static readonly ModelProvider Provider = new(ID, Endpoint, "openai-completions", "");
    public static readonly DeepSeekAPI Official = new(new HttpClient(new HttpClientHandler
        { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 1024 * 1024 });

    public async Task<string[]> Models(string key, CancellationToken token)
    {
        using var doc = await Get("models", key, token);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("data", out var rows) ||
            rows.ValueKind != JsonValueKind.Array) throw Protocol();
        return rows.EnumerateArray().Select(row => Text(row, "id"))
            .OfType<string>().Where(id => id.Length is > 0 and <= 180 &&
                id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            .Distinct(StringComparer.Ordinal).Take(2000).ToArray();
    }

    public async Task<DeepSeekBalance> Balance(string key, CancellationToken token)
    {
        using var doc = await Get("user/balance", key, token);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("is_available", out var available) ||
            available.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            !root.TryGetProperty("balance_infos", out var rows) || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 32)
            throw Protocol();
        var wallets = rows.EnumerateArray().Select(row => new DeepSeekWallet(
            Text(row, "currency") is { } currency && currency is "CNY" or "USD" ? currency : throw Protocol(),
            Amount(row, "total_balance"), Amount(row, "granted_balance"), Amount(row, "topped_up_balance"))).ToArray();
        return new(available.GetBoolean(), wallets);
    }

    private static string? Text(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Amount(JsonElement row, string name) => Text(row, name) is { Length: > 0 and <= 40 } value &&
        decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _)
        ? value : throw Protocol();

    private static DeepSeekAPIError Protocol() => new("invalid-response", 502, "DeepSeek returned an invalid response.");

    private async Task<JsonDocument> Get(string path, string key, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Endpoint, path));
        try
        {
            request.Headers.Authorization = new("Bearer", key);
            using var response = await client.SendAsync(request, token);
            if (!response.IsSuccessStatusCode) throw response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => new DeepSeekAPIError("invalid-key", 401, "DeepSeek rejected the API Key."),
                HttpStatusCode.PaymentRequired => new DeepSeekAPIError("insufficient-balance", 402, "DeepSeek balance is insufficient."),
                HttpStatusCode.TooManyRequests => new DeepSeekAPIError("rate-limited", 429, "DeepSeek rate limit reached. Try again later."),
                _ => new DeepSeekAPIError("unavailable", 502, "DeepSeek API is unavailable.")
            };
            return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        }
        catch (JsonException) { throw Protocol(); }
        catch (FormatException) { throw new DeepSeekAPIError("invalid-key", 400, "Invalid DeepSeek API Key format."); }
        catch (Exception e) when (!token.IsCancellationRequested && e is HttpRequestException or IOException or OperationCanceledException)
        { throw new DeepSeekAPIError("unavailable", 502, "DeepSeek API is unavailable."); }
    }
}
