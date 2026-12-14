using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

internal sealed record CodexAction(string Action);

internal static class CodexHost
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static object? _login;
    private static string? _loginFailure;
    private static Process? _loginProc;

    public static void Register(WebApplication app, WebSettings settings, Func<WebModels> getModels, Func<CancellationToken, Task> reloadModels)
    {
        app.MapGet("/api/codex", async (HttpRequest request, CancellationToken token) =>
        {
            HostFeatures.Local(settings, request);
            if (settings.GatewayOnly) return Results.NotFound(new { error = "当前模式未启用本机 Codex。" });
            try
            {
                var status = await ReadStatusAsync(token);
                return Results.Ok(status);
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                return Results.BadRequest(new { error = error.Message });
            }
        });

        app.MapPost("/api/codex", async (HttpRequest request, CodexAction input, CancellationToken token) =>
        {
            HostFeatures.Local(settings, request);
            if (settings.GatewayOnly) return Results.NotFound(new { error = "当前模式未启用本机 Codex。" });
            try
            {
                switch (input.Action)
                {
                    case "login":
                        var login = await StartLoginAsync(token);
                        return Results.Ok(new { login });
                    case "cancelLogin":
                        await CancelLoginAsync();
                        return Results.Ok(new { ok = true });
                    case "logout":
                        await CancelLoginAsync();
                        await CallOnceAsync("account/logout", new { }, token);
                        await reloadModels(token);
                        return Results.Ok(new { ok = true });
                    case "refresh":
                        await reloadModels(token);
                        var count = getModels().Options.Count(m => m.Provider.ID == "codex");
                        return Results.Ok(new { result = new { count } });
                    default:
                        return Results.BadRequest(new { error = "不支持的 Codex 操作。" });
                }
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                return Results.BadRequest(new { error = error.Message });
            }
        });
    }

    private static string RequireCodex() =>
        LocalAgents.FindCodex() ?? throw new InvalidOperationException("未检测到本机 Codex CLI。");

    private static async Task<JsonElement> CallOnceAsync(string method, object parameters, CancellationToken token)
    {
        var exe = RequireCodex();
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, CreateNoWindow = true
        };
        start.ArgumentList.Add("app-server");
        start.ArgumentList.Add("--stdio");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 Codex CLI。");
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(TimeSpan.FromSeconds(12));
            await SendAsync(process, new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new { clientInfo = new { name = "heron-ai", version = "0.1.0" }, capabilities = new { experimentalApi = true } } });
            await WaitResponseAsync(process, 1, cts.Token);
            await SendAsync(process, new { jsonrpc = "2.0", method = "initialized", @params = new { } });
            await SendAsync(process, new { jsonrpc = "2.0", id = 2, method, @params = parameters });
            return await WaitResponseAsync(process, 2, cts.Token);
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(true); } catch { }
        }
    }

    private static async Task<object> ReadStatusAsync(CancellationToken token)
    {
        var result = await CallOnceAsync("account/read", new { refreshToken = false }, token);
        object? account = null;
        if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("account", out var acc) && acc.ValueKind == JsonValueKind.Object)
        {
            var type = acc.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            var email = acc.TryGetProperty("email", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            var plan = acc.TryGetProperty("planType", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            if (type != null) account = new { type, email, plan };
            if (type == "chatgpt") { await CancelLoginAsync(); }
        }
        return new { account, login = _login, loginFailure = _loginFailure };
    }

    private static async Task<object?> StartLoginAsync(CancellationToken token)
    {
        await Gate.WaitAsync(token);
        try
        {
            if (_login != null && _loginProc is { HasExited: false }) return _login;
            await CancelLoginLockedAsync();
            var exe = RequireCodex();
            var start = new ProcessStartInfo(exe)
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, CreateNoWindow = true
            };
            start.ArgumentList.Add("app-server");
            start.ArgumentList.Add("--stdio");
            var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 Codex CLI。");
            _loginProc = process;
            _loginFailure = null;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            await SendAsync(process, new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new { clientInfo = new { name = "heron-ai", version = "0.1.0" }, capabilities = new { experimentalApi = true } } });
            await WaitResponseAsync(process, 1, cts.Token);
            await SendAsync(process, new { jsonrpc = "2.0", method = "initialized", @params = new { } });
            await SendAsync(process, new { jsonrpc = "2.0", id = 2, method = "account/login/start", @params = new { type = "chatgpt" } });
            var res = await WaitResponseAsync(process, 2, cts.Token);
            var loginId = res.ValueKind == JsonValueKind.Object && res.TryGetProperty("loginId", out var lid) ? lid.GetString() : null;
            var authUrl = res.ValueKind == JsonValueKind.Object && res.TryGetProperty("authUrl", out var url) ? url.GetString() : null;
            _login = new { loginId, authUrl };
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!process.HasExited)
                    {
                        var line = await process.StandardOutput.ReadLineAsync();
                        if (line == null) break;
                        try
                        {
                            using var doc = JsonDocument.Parse(line);
                            if (doc.RootElement.TryGetProperty("method", out var m) && m.GetString() == "account/login/completed")
                            {
                                if (doc.RootElement.TryGetProperty("params", out var p) &&
                                    p.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
                                    _loginFailure = err.GetString();
                                break;
                            }
                        }
                        catch (JsonException) { }
                    }
                }
                finally
                {
                    _login = null;
                    try { if (!process.HasExited) process.Kill(true); } catch { }
                    process.Dispose();
                }
            });
            return _login;
        }
        finally { Gate.Release(); }
    }

    private static async Task CancelLoginAsync()
    {
        await Gate.WaitAsync();
        try { await CancelLoginLockedAsync(); }
        finally { Gate.Release(); }
    }

    private static Task CancelLoginLockedAsync()
    {
        _login = null;
        if (_loginProc != null)
        {
            try { if (!_loginProc.HasExited) _loginProc.Kill(true); } catch { }
            try { _loginProc.Dispose(); } catch { }
            _loginProc = null;
        }
        return Task.CompletedTask;
    }

    private static async Task SendAsync(Process process, object payload)
    {
        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(payload, Bridge.Json));
        await process.StandardInput.FlushAsync();
    }

    private static async Task<JsonElement> WaitResponseAsync(Process process, int id, CancellationToken token)
    {
        while (true)
        {
            var line = await process.StandardOutput.ReadLineAsync(token);
            if (line == null) throw new InvalidOperationException("Codex CLI 提前退出。");
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (!doc.RootElement.TryGetProperty("id", out var rid) || rid.ValueKind != JsonValueKind.Number || rid.GetInt32() != id)
                    continue;
                if (doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
                {
                    var msg = err.TryGetProperty("message", out var m) ? m.GetString() : "Codex 请求失败。";
                    throw new InvalidOperationException(msg);
                }
                return doc.RootElement.TryGetProperty("result", out var res) ? res.Clone() : default;
            }
            catch (JsonException) { }
        }
    }
}
