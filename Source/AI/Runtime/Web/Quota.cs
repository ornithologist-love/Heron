using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

internal static class Quota
{
    // Only a bundled content plugin can declare a billing service. No URL or request
    // header comes from the browser, remote model directories, or installed agents.
    private sealed record Product(Board? Quota);
    private sealed record Board(string Id, string Name, Uri Endpoint, Uri HelpUrl, Uri AuthorizationUrl);
    private sealed record CachedEntry(object Snapshot, DateTimeOffset ExpiresAt);
    private sealed record HostedBalance(object Snapshot, bool Available);
    private static object Display(object value) => value switch
    {
        HostedBalance balance => balance.Snapshot,
        AgentQuota.AgySnapshot agy => AgentQuota.DisplayAgy(agy),
        _ => value
    };
    internal sealed record Edit(string Provider, string Action, Dictionary<string, string>? Values);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(2);
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 32 * 1024 };

    private static Board? Billing(WebSettings settings)
    {
        static bool Trusted(Uri? uri) => uri is { IsAbsoluteUri: true, Scheme: "https", UserInfo: "", Query: "", Fragment: "" };
        var board = settings.Plugins.Files("product.json").Select(file => TurnStore.Read<Product>(file)?.Quota)
            .FirstOrDefault(b => b != null);
        return board != null && Trusted(board.Endpoint) && board.Endpoint.AbsolutePath.EndsWith('/') &&
            Trusted(board.HelpUrl) && Trusted(board.AuthorizationUrl) ? board : null;
    }

    private static ProtectedStore Credentials(WebSettings settings, Board board) =>
        new("quota", TurnStore.Hash(new { settings.State, board.Id, board.Endpoint }));

    public static Func<ChannelModel, CancellationToken, Task<bool>> Register(
        WebApplication app, WebSettings settings, Func<WebModels> current, Heron.AI.MAF.IWebProduct? product)
    {
        var cache = new ConcurrentDictionary<string, CachedEntry>(StringComparer.Ordinal);
        var pending = new ConcurrentDictionary<string, Lazy<Task<object>>>(StringComparer.Ordinal);
        var agyFile = Path.Combine(settings.WebState, "quota-agy.json");
        var agy = new Lazy<AgentQuota.AgySnapshot>(() => AgentQuota.RestoreAgy(agyFile));

        async Task<object> RefreshAgy(CancellationToken token)
        {
            var next = await AgentQuota.ReadAgyAsync(token);
            if (next.Error != null)
            {
                var previous = cache.TryGetValue("agy", out var entry) && entry.Snapshot is AgentQuota.AgySnapshot saved
                    ? saved : agy.Value;
                return previous with { Error = next.Error };
            }
            try
            {
                Directory.CreateDirectory(settings.WebState);
                TurnStore.Write(agyFile, next);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return next;
        }

        // Fast requests return immediately. The next foreground read joins the same provider query.
        Task<object> Refresh(string id, Func<CancellationToken, Task<object>> read) =>
            pending.GetOrAdd(id, key => new Lazy<Task<object>>(() => Task.Run(async () =>
            {
                try
                {
                    var value = await read(app.Lifetime.ApplicationStopping);
                    cache[key] = new(value, DateTimeOffset.UtcNow + CacheTtl);
                    return value;
                }
                finally { pending.TryRemove(key, out _); }
            }))).Value;

        app.MapGet("/api/quota/usage", Usage);
        app.MapGet("/heron-ai-host/quota/usage", Usage);
        app.MapPost("/api/quota/config", Configure);
        app.MapPost("/heron-ai-host/quota/config", Configure);
        return HasBalanceAsync;

        // Reuse the quota board's cached or in-flight check. A slow billing service
        // must not hold up opening the transcript or cause a model request.
        async Task<bool> HasBalanceAsync(ChannelModel model, CancellationToken token)
        {
            var id = model.Provider.ID;
            if (cache.TryGetValue(id, out var entry) && entry.ExpiresAt > DateTimeOffset.UtcNow)
                return entry.Snapshot is HostedBalance { Available: true };
            try
            {
                var result = await Refresh(id, ct => BalanceAsync(model, ct)).WaitAsync(TimeSpan.FromSeconds(1), token);
                return result is HostedBalance { Available: true };
            }
            catch (TimeoutException) { return false; }
        }

        async Task<IResult> Usage(HttpContext context, string? provider, string? fast, string? refresh, CancellationToken token)
        {
            if (!settings.Access(context).Host) return Results.StatusCode(403);
            var forceRefresh = refresh is "1" or "true";
            var fastMode = !forceRefresh && fast is "1" or "true";
            var now = DateTimeOffset.UtcNow;

            var sources = new List<(string Id, Func<CancellationToken, Task<object>> Read)>();
            if (Billing(settings) is { } board)
                sources.Add((board.Id, ct => BoardAsync(settings, board, ct, product)));
            foreach (var model in current().Options.Where(m => m.Identity?.HasQuota == true)
                .DistinctBy(m => m.Provider.ID))
                sources.Add((model.Provider.ID, ct => BalanceAsync(model, ct)));
            if (settings.DiscoverLocalAgents)
            {
                sources.Add(("codex", AgentQuota.ReadCodexAsync));
                sources.Add(("agy", RefreshAgy));
                sources.Add(("cursor", AgentQuota.ReadCursorAsync));
            }

            if (provider != null)
            {
                sources = sources.Where(s => s.Id == provider).ToList();
                if (sources.Count == 0) return Results.NotFound();
            }

            // AGY /usage can open Google OAuth. Never query it on timers or a board-wide refresh.
            object? Cached(string id)
            {
                cache.TryGetValue(id, out var entry);
                if (id == "agy" && settings.DiscoverLocalAgents)
                    return forceRefresh && provider == "agy" ? null : Display(entry?.Snapshot ?? agy.Value);
                return !forceRefresh && entry != null && entry.ExpiresAt > now ? Display(entry.Snapshot) : null;
            }

            if (fastMode)
            {
                var cached = new List<object>();
                var missing = false;
                foreach (var source in sources)
                {
                    if (Cached(source.Id) is { } value)
                        cached.Add(value);
                    else
                    {
                        _ = Refresh(source.Id, source.Read);
                        missing = true;
                    }
                }
                if (provider == null) return Results.Ok(new { providers = cached, refreshing = missing });
                return cached.Count == 0 ? Results.Ok(new { refreshing = true }) : Results.Ok(new { provider = cached[0], refreshing = false });
            }

            async Task<object> LoadAsync(string id, Func<CancellationToken, Task<object>> read)
            {
                if (Cached(id) is { } value) return value;
                return Display(await Refresh(id, read).WaitAsync(token));
            }

            var snapshots = await Task.WhenAll(sources.Select(s => LoadAsync(s.Id, s.Read)));
            if (provider == null) return Results.Ok(new { providers = snapshots, refreshing = false });
            return snapshots.Length == 0 ? Results.NotFound() : Results.Ok(new { provider = snapshots[0], refreshing = false });
        }

        async Task<IResult> Configure(HttpContext context, Edit edit, CancellationToken token)
        {
            if (!settings.Access(context).Local || context.Request.Headers.Origin.ToString() != $"http://{context.Request.Host}")
                return Results.StatusCode(403);
            if (Billing(settings) is not { } board || board.Id != edit.Provider) return Results.NotFound();
            var store = Credentials(settings, board);
            // An explicit clear must survive restarts without importing the old token again.
            if (edit.Action == "clear") await store.WriteAsync("", token);
            else if (edit.Action == "save" && edit.Values?.GetValueOrDefault("token")?.Trim() is { Length: > 0 and <= 4096 } key &&
                key.All(c => c is > ' ' and < (char)127)) await store.WriteAsync(key, token);
            else return Results.BadRequest(new { error = "请输入有效的个人访问令牌。" });
            var snapshot = await BoardAsync(settings, board, token);
            cache[board.Id] = new(snapshot, DateTimeOffset.UtcNow + CacheTtl);
            return Results.Ok(new { snapshot });
        }
    }

    private static async Task<object> BalanceAsync(ChannelModel channel, CancellationToken token)
    {
        var id = channel.Provider.ID;
        var name = channel.ProviderName ?? id;
        var identity = channel.Identity!;
        object Error(string note) => new { id, name, order = 20, state = "error", note };
        if (!identity.Available) return Error(identity.Hint);
        try
        {
            using var doc = await identity.ReadQuotaAsync(token);
            var balance = doc.RootElement;
            if (!balance.GetProperty("configured").GetBoolean()) return Error("公共模型服务尚未配置。");
            var unlimited = balance.GetProperty("unlimited").GetBoolean();
            var used = balance.GetProperty("used_tokens").GetInt64();
            var reserved = balance.GetProperty("reserved_tokens").GetInt64();
            long? limit = unlimited ? null : balance.GetProperty("limit_tokens").GetInt64();
            long? remaining = unlimited ? null : balance.GetProperty("remaining_tokens").GetInt64();
            if (used < 0 || reserved < 0 || limit < 0 || remaining < 0) throw new InvalidDataException();
            return new HostedBalance(new
            {
                id, name, order = 20, state = "ready", configured = true, plan = "公共 Token", unlimited,
                updatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                summary = unlimited ? "不限额" : null,
                warning = remaining == 0 ? "公共额度已用完。" : null,
                note = $"已用 {used:N0} · 预留 {reserved:N0}" + (remaining == null ? "" : $" · 可用 {remaining:N0}"),
                metrics = new[] { new { kind = "amount", label = reserved > 0 ? "已用及预留" : "已用",
                    used = checked(used + reserved), limit, format = "tokens" } }
            }, unlimited || remaining > 0);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Unauthorized) { return Error(identity.Hint); }
        catch (Exception) when (!token.IsCancellationRequested) { return Error("无法读取公共模型额度，请稍后重试。"); }
    }

    private static async Task<object> BoardAsync(WebSettings settings, Board board, CancellationToken token, Heron.AI.MAF.IWebProduct? product = null)
    {
        var config = new
        {
            title = board.Name + "访问令牌", description = "用于查询个人当月额度和用量。", canClear = true,
            links = new[] { new { label = "接入说明 ↗", url = board.HelpUrl }, new { label = "申请访问令牌 ↗", url = board.AuthorizationUrl } },
            fields = new[] { new { key = "token", type = "secret", label = "个人访问令牌", placeholder = "输入个人访问令牌",
                hint = $"仅加密保存在本机，查询时发送至 {board.Endpoint.Host}。" } }
        };
        object Result(string state, string note, decimal? used = null, decimal? limit = null) => new
        {
            board.Id, board.Name, order = 10, state, note, billing = true, hasConfig = true, config,
            configured = state != "unconfigured", updatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            plan = limit != null ? "当月额度" : "当月用量",
            summary = used == null ? null : $"¥{used:0.##} / " + (limit == null ? "—" : $"¥{limit:0.##}"),
            warning = limit > 0 && used >= limit * 0.8m ? "当月额度剩余不超过 20%。" : null,
            metrics = used == null ? null : new[] { new { kind = "amount", label = "当月用量", used, limit, unit = "¥", format = "currency" } }
        };
        try
        {
            var store = Credentials(settings, board);
            var key = store.Read<string>();
            if (key == null && product?.LegacyQuotaToken(board.Id, board.Endpoint) is { Length: > 0 and <= 4096 } legacy &&
                legacy.All(c => c is > ' ' and < (char)127))
            {
                try { await store.WriteAsync(legacy, token, overwrite: false); }
                catch (IOException) when (store.Read<string>() != null) { /* A concurrent save wins. */ }
                key = store.Read<string>();
            }
            if (string.IsNullOrWhiteSpace(key)) return Result("unconfigured", "请先配置个人访问令牌。");
            async Task<(int Code, string? Value)> ReadAsync(string path, string field)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(board.Endpoint, path));
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                using var response = await Client.SendAsync(request, token);
                response.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
                var code = doc.RootElement.GetProperty("code").GetInt32();
                return (code, code == 0 ? doc.RootElement.GetProperty("data").GetProperty(field).GetString() : null);
            }
            static decimal Amount(string? value) => decimal.TryParse(value, NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var amount) && amount >= 0 ? amount : throw new InvalidDataException();
            var results = await Task.WhenAll(ReadAsync("usage/total", "cost"), ReadAsync("quota/total", "quota"));
            var (usageCode, cost) = results[0];
            var (quotaCode, quota) = results[1];
            if (usageCode != 0 || quotaCode is not (0 or 200004)) return Result("error", "查询失败，请检查访问令牌及授权。");
            var used = Amount(cost);
            if (quotaCode == 200004 || quota == "-") return Result("ready", quotaCode == 200004 ? "尚未设置总额度。" : "总额度暂不可见。", used);
            var limit = Amount(quota);
            return Result("ready", $"剩余 ¥{Math.Max(0, limit - used):0.##}", used, limit);
        }
        catch (Exception) when (!token.IsCancellationRequested) { return Result("error", "读取失败，请检查网络及访问令牌。"); }
    }
}
