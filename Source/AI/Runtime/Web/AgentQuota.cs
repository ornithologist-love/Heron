using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

internal static class AgentQuota
{
    private static readonly HttpClient CursorHttp = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 256 * 1024
    };

    private static object SvgAsset(string pathD, string? color = null)
    {
        var svg = $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 24 24\" fill=\"currentColor\" fill-rule=\"evenodd\"><path d=\"{pathD}\" clip-rule=\"evenodd\"/></svg>";
        var src = "data:image/svg+xml;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(svg));
        return color == null ? new { src, monochrome = true } : new { src, monochrome = true, color };
    }

    private static readonly object CodexIcon = SvgAsset("M8.086.457a6.105 6.105 0 013.046-.415c1.333.153 2.521.72 3.564 1.7a.117.117 0 00.107.029c1.408-.346 2.762-.224 4.061.366l.063.03.154.076c1.357.703 2.33 1.77 2.918 3.198.278.679.418 1.388.421 2.126a5.655 5.655 0 01-.18 1.631.167.167 0 00.04.155 5.982 5.982 0 011.578 2.891c.385 1.901-.01 3.615-1.183 5.14l-.182.22a6.063 6.063 0 01-2.934 1.851.162.162 0 00-.108.102c-.255.736-.511 1.364-.987 1.992-1.199 1.582-2.962 2.462-4.948 2.451-1.583-.008-2.986-.587-4.21-1.736a.145.145 0 00-.14-.032c-.518.167-1.04.191-1.604.185a5.924 5.924 0 01-2.595-.622 6.058 6.058 0 01-2.146-1.781c-.203-.269-.404-.522-.551-.821a7.74 7.74 0 01-.495-1.283 6.11 6.11 0 01-.017-3.064.166.166 0 00.008-.074.115.115 0 00-.037-.064 5.958 5.958 0 01-1.38-2.202 5.196 5.196 0 01-.333-1.589 6.915 6.915 0 01.188-2.132c.45-1.484 1.309-2.648 2.577-3.493.282-.188.55-.334.802-.438.286-.12.573-.22.861-.304a.129.129 0 00.087-.087A6.016 6.016 0 015.635 2.31C6.315 1.464 7.132.846 8.086.457zm-.804 7.85a.848.848 0 00-1.473.842l1.694 2.965-1.688 2.848a.849.849 0 001.46.864l1.94-3.272a.849.849 0 00.007-.854l-1.94-3.393zm5.446 6.24a.849.849 0 000 1.695h4.848a.849.849 0 000-1.696h-4.848z");
    private static readonly object AgyIcon = SvgAsset("M21.751 22.607c1.34 1.005 3.35.335 1.508-1.508C17.73 15.74 18.904 1 12.037 1 5.17 1 6.342 15.74.815 21.1c-2.01 2.009.167 2.511 1.507 1.506 5.192-3.517 4.857-9.714 9.715-9.714 4.857 0 4.522 6.197 9.714 9.715z", "#3186ff");
    private static readonly object CursorIcon = SvgAsset("M22.106 5.68L12.5.135a.998.998 0 00-.998 0L1.893 5.68a.84.84 0 00-.419.726v11.186c0 .3.16.577.42.727l9.607 5.547a.999.999 0 00.998 0l9.608-5.547a.84.84 0 00.42-.727V6.407a.84.84 0 00-.42-.726zm-.603 1.176L12.228 22.92c-.063.108-.228.064-.228-.061V12.34a.59.59 0 00-.295-.51l-9.11-5.26c-.107-.062-.063-.228.062-.228h18.55c.264 0 .428.286.296.514z");

    private static double? ClampPercent(double? value) =>
        value is { } v && double.IsFinite(v) ? Math.Clamp(v, 0, 100) : null;

    private static double? TryNumber(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var prop)) return null;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var n) && double.IsFinite(n)) return n;
        if (prop.ValueKind == JsonValueKind.String && double.TryParse(prop.GetString()?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed))
            return parsed;
        return null;
    }

    private static string? ToIsoDate(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var prop)) return null;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var n) && double.IsFinite(n) && n > 0)
        {
            var ms = (long)(n < 1e12 ? n * 1000 : n);
            return DateTimeOffset.FromUnixTimeMilliseconds(ms).ToString("O");
        }
        if (prop.ValueKind == JsonValueKind.String)
        {
            var raw = prop.GetString();
            if (string.IsNullOrWhiteSpace(raw)) return null;
            if (double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var num) && double.IsFinite(num) && num > 0)
            {
                var ms = (long)(num < 1e12 ? num * 1000 : num);
                return DateTimeOffset.FromUnixTimeMilliseconds(ms).ToString("O");
            }
            if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                return parsed.ToUniversalTime().ToString("O");
        }
        return null;
    }

    private static string? EarliestReset(IEnumerable<string?> dates)
    {
        DateTimeOffset? best = null;
        foreach (var raw in dates)
        {
            if (string.IsNullOrEmpty(raw)) continue;
            if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
                if (best == null || dt < best.Value) best = dt;
        }
        return best?.ToUniversalTime().ToString("O");
    }

    private static string FormatWindowLabel(double? minutes)
    {
        if (minutes is not { } m || m <= 0) return "额度";
        if (m == 10080) return "每周";
        if (m == 300) return "5h";
        if (m % 1440 == 0) return $"{(int)(m / 1440)}天";
        if (m % 60 == 0) return $"{(int)(m / 60)}h";
        return $"{(int)m}m";
    }

    internal sealed record AgyMetric(string Label, double UsedPercent, string? ResetsAt);
    internal sealed record AgySnapshot(AgyMetric[] Metrics, long UpdatedAt, string? Error = null);

    internal static AgySnapshot RestoreAgy(string path)
    {
        try
        {
            if (TurnStore.Read<AgySnapshot>(path) is { Metrics.Length: > 0, UpdatedAt: > 0 and <= 253402300799999 } saved &&
                saved.Metrics.All(m => m is { Label.Length: > 0, UsedPercent: >= 0 and <= 100 })) return saved;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { }
        return new([], 0);
    }

    internal static object DisplayAgy(AgySnapshot snapshot)
    {
        var config = new
        {
            title = "管理 Antigravity 账户",
            description = "额度来自本机 agy 当前登录的账号。在本机终端运行 agy acp --login，完成登录或切换账号后刷新额度。",
            fields = Array.Empty<object>()
        };
        if (snapshot.Metrics.Length == 0) return new
        {
            id = "agy", name = "Antigravity", order = 30, iconAsset = AgyIcon,
            state = "unavailable", hasConfig = true, config,
            note = snapshot.Error ?? (LocalAgents.FindAgy() == null ? "未检测到本机安装 Antigravity CLI（agy）"
                : "点击 Antigravity 的刷新按钮查询额度，未登录时可能打开 Google 登录页。")
        };
        return new
        {
            id = "agy", name = "Antigravity", order = 30, iconAsset = AgyIcon,
            state = "ready", configured = true, hasConfig = true, config,
            resetsAt = EarliestReset(snapshot.Metrics.Select(m => m.ResetsAt)),
            updatedAt = snapshot.UpdatedAt,
            warning = snapshot.Error == null ? null : "刷新失败，显示上次成功查询的额度。",
            metrics = snapshot.Metrics.Select(m => new { kind = "percent", label = m.Label, usedPercent = m.UsedPercent, resetsAt = m.ResetsAt })
        };
    }

    internal static async Task<AgySnapshot> ReadAgyAsync(CancellationToken token)
    {
        static AgySnapshot Unavailable(string note) => new([], 0, note);
        var exe = LocalAgents.FindAgy();
        if (exe == null) return Unavailable("未检测到本机安装 Antigravity CLI（agy）");

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(22));
            var start = new ProcessStartInfo(exe)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            start.ArgumentList.Add("-p");
            start.ArgumentList.Add("/usage");
            start.ArgumentList.Add("--output-format");
            start.ArgumentList.Add("json");
            start.ArgumentList.Add("--print-timeout");
            start.ArgumentList.Add("18s");
            start.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";

            using var process = Process.Start(start);
            if (process == null) return Unavailable("无法调用本机 Antigravity CLI");
            try { process.StandardInput.Close(); } catch { }
            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                throw;
            }
            var stdout = await stdoutTask;
            _ = await stderrTask;

            foreach (var line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                JsonDocument? doc = null;
                try { doc = JsonDocument.Parse(line); } catch { continue; }
                using (doc)
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;
                    if (!root.TryGetProperty("status", out var st) || st.GetString() != "SUCCESS") continue;
                    if (!root.TryGetProperty("command", out var cmd) || cmd.ValueKind != JsonValueKind.Object) continue;
                    if (!cmd.TryGetProperty("name", out var cmdName) || cmdName.GetString() != "usage") continue;
                    if (!cmd.TryGetProperty("data", out var data) || !data.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array) continue;

                    var metrics = new List<AgyMetric>();
                    foreach (var group in groups.EnumerateArray())
                    {
                        if (!group.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array) continue;
                        var groupName = group.TryGetProperty("name", out var gn) && gn.ValueKind == JsonValueKind.String ? gn.GetString() : null;
                        foreach (var bucket in buckets.EnumerateArray())
                        {
                            if (bucket.TryGetProperty("disabled", out var dis) && dis.ValueKind == JsonValueKind.True) continue;
                            var frac = TryNumber(bucket, "remaining_fraction");
                            var remaining = ClampPercent(frac * 100);
                            if (remaining == null) continue;
                            var rawWindow = bucket.TryGetProperty("window", out var w) && w.ValueKind == JsonValueKind.String ? w.GetString() : null;
                            var bucketName = bucket.TryGetProperty("name", out var bn) && bn.ValueKind == JsonValueKind.String ? bn.GetString() : null;
                            var window = rawWindow == "weekly" ? "每周" : rawWindow == "5h" ? "5h" : (bucketName ?? rawWindow);
                            var label = string.Join(" · ", new[] { groupName, window }.Where(s => !string.IsNullOrWhiteSpace(s)));
                            if (string.IsNullOrWhiteSpace(label)) label = "额度";
                            var resetAt = ToIsoDate(bucket, "reset_time");
                            metrics.Add(new(label, Math.Round(100 - remaining.Value), resetAt));
                        }
                    }

                    if (metrics.Count > 0) return new(metrics.ToArray(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                }
            }
            return Unavailable("AGY 未返回额度，请先确认本机已登录 AGY");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch
        {
            return Unavailable("Antigravity 额度读取失败，请检查登录状态");
        }
    }

    public static async Task<object> ReadCursorAsync(CancellationToken token)
    {
        object Status(string state, string note) => new
        {
            id = "cursor", name = "Cursor", order = 40, iconAsset = CursorIcon,
            state, note, updatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };

        if (!OperatingSystem.IsWindows())
            return Status("unavailable", "当前仅支持读取 Windows 本机 Cursor CLI 登录");

        var accessToken = TryReadCursorToken();
        if (string.IsNullOrWhiteSpace(accessToken))
            return Status("unavailable", "未检测到本机 Cursor CLI 登录，可先运行 cursor-agent login");

        string? sub = null;
        try
        {
            var parts = accessToken.Split('.');
            if (parts.Length != 3) return Status("unavailable", "Cursor CLI 登录已过期，请重新登录");
            var payloadJson = Encoding.UTF8.GetString(Base64UrlDecode(parts[1]));
            using var claims = JsonDocument.Parse(payloadJson);
            sub = claims.RootElement.TryGetProperty("sub", out var subEl) ? subEl.GetString() : null;
            var exp = TryNumber(claims.RootElement, "exp");
            if (string.IsNullOrEmpty(sub) || exp == null || exp.Value * 1000 <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                return Status("unavailable", "Cursor CLI 登录已过期，请重新登录");
        }
        catch
        {
            return Status("unavailable", "Cursor CLI 登录已过期，请重新登录");
        }

        try
        {
            const string origin = "https://cursor.com";
            var cookie = $"WorkosCursorSessionToken={Uri.EscapeDataString(sub)}%3A%3A{accessToken}";

            async Task<(bool Ok, int StatusCode, JsonDocument? Doc)> FetchAsync(HttpMethod method, string path, string? body = null)
            {
                using var req = new HttpRequestMessage(method, origin + path);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                req.Headers.Add("Origin", origin);
                req.Headers.Add("Referer", origin + "/dashboard");
                req.Headers.Add("Cookie", cookie);
                if (body != null) req.Content = new StringContent(body, Encoding.UTF8, "application/json");
                using var res = await CursorHttp.SendAsync(req, token);
                if (!res.IsSuccessStatusCode) return (false, (int)res.StatusCode, null);
                var bytes = await res.Content.ReadAsByteArrayAsync(token);
                return (true, (int)res.StatusCode, JsonDocument.Parse(bytes));
            }

            var first = await FetchAsync(HttpMethod.Get, "/api/usage-summary");
            if (!first.Ok || first.Doc == null)
                return Status("error", $"Cursor 额度查询失败（HTTP {first.StatusCode}）");

            using (first.Doc)
            {
                var parsed = ParseCursorUsage(first.Doc.RootElement);
                if (parsed.HasData) return parsed.Payload;
                var second = await FetchAsync(HttpMethod.Post, "/api/dashboard/get-current-period-usage", "{}");
                if (second.Ok && second.Doc != null)
                {
                    using (second.Doc) return ParseCursorUsage(second.Doc.RootElement).Payload;
                }
                return parsed.Payload;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch
        {
            return Status("error", "Cursor 额度读取失败，请检查网络或重新登录");
        }
    }

    private static (bool HasData, object Payload) ParseCursorUsage(JsonElement summary)
    {
        var resetsAt = ToIsoDate(summary, "billingCycleEnd");
        JsonElement pools = summary.TryGetProperty("individualUsage", out var iu) && iu.ValueKind == JsonValueKind.Object ? iu : default;
        JsonElement? planPool = null;
        if (pools.ValueKind == JsonValueKind.Object)
        {
            var hasPlan = pools.TryGetProperty("plan", out var planEl) && planEl.ValueKind == JsonValueKind.Object;
            var hasOverall = pools.TryGetProperty("overall", out var overallEl) && overallEl.ValueKind == JsonValueKind.Object;
            var planDisabled = hasPlan && planEl.TryGetProperty("enabled", out var pe) && pe.ValueKind == JsonValueKind.False;
            var overallEnabled = hasOverall && overallEl.TryGetProperty("enabled", out var oe) && oe.ValueKind == JsonValueKind.True;
            if (planDisabled && overallEnabled) planPool = overallEl;
            else if (hasPlan) planPool = planEl;
            else if (hasOverall) planPool = overallEl;
        }
        if (planPool == null && summary.TryGetProperty("planUsage", out var pu) && pu.ValueKind == JsonValueKind.Object)
            planPool = pu;

        var metrics = new List<object>();
        void AddPercent(string label, double? value)
        {
            var pct = ClampPercent(value);
            if (pct != null) metrics.Add(new { kind = "percent", label, usedPercent = pct.Value, resetsAt });
        }
        static double? Ratio(JsonElement pool)
        {
            var used = TryNumber(pool, "used");
            var limit = TryNumber(pool, "limit");
            return used != null && limit is > 0 ? ClampPercent(used.Value / limit.Value * 100) : null;
        }

        var planPoolEnabled = planPool is { } pp && !(pp.TryGetProperty("enabled", out var ppe) && ppe.ValueKind == JsonValueKind.False);
        if (planPoolEnabled && planPool is { } activePlan)
        {
            AddPercent("Cursor Models", TryNumber(activePlan, "autoPercentUsed"));
            AddPercent("Other Models", TryNumber(activePlan, "apiPercentUsed"));
        }
        if (pools.ValueKind == JsonValueKind.Object && pools.TryGetProperty("onDemand", out var onDemand)
            && onDemand.ValueKind == JsonValueKind.Object
            && onDemand.TryGetProperty("enabled", out var ode) && ode.ValueKind == JsonValueKind.True)
        {
            var usedPct = Ratio(onDemand) ?? ClampPercent(TryNumber(onDemand, "totalPercentUsed"));
            if (usedPct != null) AddPercent("On-demand", usedPct);
            else if (TryNumber(onDemand, "used") is { } usedCents)
            {
                metrics.Add(new { kind = "amount", label = "On-demand", used = usedCents / 100.0, limit = (double?)null, unit = "US$", format = "usd", resetsAt });
            }
        }
        if (planPoolEnabled && planPool is { } totalPlan)
        {
            AddPercent("套餐", ClampPercent(TryNumber(totalPlan, "totalPercentUsed")) ?? Ratio(totalPlan));
        }

        string? plan = null;
        if (summary.TryGetProperty("membershipType", out var mt) && mt.ValueKind == JsonValueKind.String && mt.GetString() is { Length: > 0 } rawPlan)
            plan = char.ToUpperInvariant(rawPlan[0]) + rawPlan[1..];
        var unlimited = summary.TryGetProperty("isUnlimited", out var ul) && ul.ValueKind == JsonValueKind.True && metrics.Count == 0;
        return (metrics.Count > 0 || unlimited, new
        {
            id = "cursor", name = "Cursor", order = 40, iconAsset = CursorIcon,
            state = "ready", configured = true, plan, resetsAt, unlimited,
            summary = unlimited ? "不限额" : null,
            updatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            metrics
        });
    }

    public static async Task<object> ReadCodexAsync(CancellationToken token)
    {
        object Status(string state, string note) => new
        {
            id = "codex", name = "Codex", order = 25, iconAsset = CodexIcon,
            state, note, updatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };

        var exe = LocalAgents.FindCodex();
        if (exe == null)
            return Status("unavailable", "未检测到本机 Codex CLI，安装并执行 codex login 后可自动接入");

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var start = new ProcessStartInfo(exe)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false, true)
            };
            start.ArgumentList.Add("app-server");
            start.ArgumentList.Add("--stdio");

            using var process = Process.Start(start);
            if (process == null) return Status("unavailable", "无法启动本机 Codex CLI");
            _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            process.StandardInput.NewLine = "\n";

            async Task<JsonElement?> RpcAsync(int id, string method, object @params)
            {
                var line = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params }, Bridge.Json);
                await process.StandardInput.WriteLineAsync(line.AsMemory(), timeout.Token);
                await process.StandardInput.FlushAsync(timeout.Token);
                while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } replyLine)
                {
                    if (string.IsNullOrWhiteSpace(replyLine)) continue;
                    try
                    {
                        using var doc = JsonDocument.Parse(replyLine);
                        var root = doc.RootElement;
                        if (root.TryGetProperty("id", out var rid) && rid.ValueKind == JsonValueKind.Number && rid.GetInt32() == id)
                        {
                            if (root.TryGetProperty("result", out var res)) return res.Clone();
                            return null;
                        }
                    }
                    catch { }
                }
                return null;
            }

            try
            {
                var init = await RpcAsync(1, "initialize", new
                {
                    clientInfo = new { name = "heron-ai-quota", version = "1.0.0" },
                    capabilities = new { experimentalApi = true }
                });
                if (init == null) return Status("unavailable", "Codex 握手失败，请检查 CLI 版本");

                var accRes = await RpcAsync(2, "account/read", new { refreshToken = false });
                if (accRes == null || !accRes.Value.TryGetProperty("account", out var account) || account.ValueKind != JsonValueKind.Object)
                    return Status("unavailable", "请在设置 → Agent 工具 中登录 ChatGPT 订阅账号");

                var accType = account.TryGetProperty("type", out var at) ? at.GetString() : null;
                if (accType != "chatgpt")
                    return Status("unavailable", "请在设置 → Agent 工具 中登录 ChatGPT 订阅账号");

                string? plan = null;
                if (account.TryGetProperty("planType", out var pt) && pt.ValueKind == JsonValueKind.String && pt.GetString() is { Length: > 0 } rawPlan)
                    plan = char.ToUpperInvariant(rawPlan[0]) + rawPlan[1..];

                var limitsRes = await RpcAsync(3, "account/rateLimits/read", new { });
                var metrics = new List<object>();
                var resets = new List<string?>();
                if (limitsRes is { } lr && lr.ValueKind == JsonValueKind.Object)
                {
                    var pools = new List<JsonElement>();
                    var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (lr.TryGetProperty("rateLimitsByLimitId", out var byId) && byId.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in byId.EnumerateObject())
                        {
                            if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                            pools.Add(prop.Value);
                            var lid = prop.Value.TryGetProperty("limitId", out var l) ? l.GetString() : null;
                            seenIds.Add(lid ?? "codex");
                        }
                    }
                    if (lr.TryGetProperty("rateLimits", out var rl) && rl.ValueKind == JsonValueKind.Object)
                    {
                        var lid = rl.TryGetProperty("limitId", out var l) ? l.GetString() : null;
                        if (seenIds.Add(lid ?? "codex")) pools.Insert(0, rl);
                    }
                    foreach (var pool in pools)
                    {
                        var lid = pool.TryGetProperty("limitId", out var l) ? l.GetString() : null;
                        var lname = pool.TryGetProperty("limitName", out var ln) ? ln.GetString() : null;
                        var group = string.IsNullOrEmpty(lid) || lid.Equals("codex", StringComparison.OrdinalIgnoreCase)
                            ? "系统默认" : (lname ?? lid);
                        foreach (var winKey in new[] { "primary", "secondary" })
                        {
                            if (!pool.TryGetProperty(winKey, out var win) || win.ValueKind != JsonValueKind.Object) continue;
                            var used = ClampPercent(TryNumber(win, "usedPercent"));
                            if (used == null) continue;
                            var resetAt = ToIsoDate(win, "resetsAt");
                            resets.Add(resetAt);
                            metrics.Add(new
                            {
                                kind = "percent",
                                label = FormatWindowLabel(TryNumber(win, "windowDurationMins")),
                                group,
                                usedPercent = Math.Round(used.Value * 10) / 10,
                                resetsAt = resetAt
                            });
                        }
                    }
                }

                return new
                {
                    id = "codex", name = "Codex", order = 25, iconAsset = CodexIcon,
                    state = "ready", configured = true, plan,
                    resetsAt = EarliestReset(resets),
                    updatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    metrics
                };
            }
            finally
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch
        {
            return Status("unavailable", "Codex 额度读取失败，请检查登录状态");
        }
    }

    private static string? TryReadCursorToken()
    {
        try
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!Path.IsPathFullyQualified(appData)) return null;
            var root = Path.Combine(appData, "Cursor");
            var authJson = Path.Combine(root, "auth.json");
            if (!File.Exists(authJson)) return null;
            using (var doc = JsonDocument.Parse(File.ReadAllText(authJson, Encoding.UTF8)))
            {
                if (doc.RootElement.TryGetProperty("accessToken", out var tok) && tok.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(tok.GetString()))
                    return tok.GetString()!.Trim();
            }
            var dpapiPath = Path.Combine(root, "auth.dpapi");
            if (!File.Exists(dpapiPath)) return null;
            using var wrapper = JsonDocument.Parse(File.ReadAllText(dpapiPath, Encoding.UTF8));
            if (!wrapper.RootElement.TryGetProperty("version", out var ver) || ver.GetInt32() != 1) return null;
            var encrypted = Convert.FromBase64String(wrapper.RootElement.GetProperty("dpapi").GetString()!);
            var decrypted = UnprotectCurrentUser(encrypted);
            if (decrypted == null) return null;
            using var secret = JsonDocument.Parse(decrypted);
            return secret.RootElement.TryGetProperty("accessToken", out var secretTok) ? secretTok.GetString()?.Trim() : null;
        }
        catch { return null; }
    }

    private static byte[] Base64UrlDecode(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded += (padded.Length % 4) switch { 2 => "==", 3 => "=", _ => "" };
        return Convert.FromBase64String(padded);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob { public int Size; public nint Data; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref DataBlob dataIn, nint description, nint entropy, nint reserved, nint prompt, int flags, out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint hMem);

    private static byte[]? UnprotectCurrentUser(byte[] encrypted)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var inputPtr = Marshal.AllocHGlobal(encrypted.Length);
        try
        {
            Marshal.Copy(encrypted, 0, inputPtr, encrypted.Length);
            var input = new DataBlob { Size = encrypted.Length, Data = inputPtr };
            if (!CryptUnprotectData(ref input, 0, 0, 0, 0, 0, out var output)) return null;
            try
            {
                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            }
            finally { LocalFree(output.Data); }
        }
        finally { Marshal.FreeHGlobal(inputPtr); }
    }
}
