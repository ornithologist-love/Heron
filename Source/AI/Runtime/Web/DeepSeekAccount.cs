using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

internal sealed class DeepSeekAccount
{
    internal sealed record State(bool Configured, DeepSeekBalance? Balance = null, string? Code = null,
        Guid? Notice = null);

    private readonly SemaphoreSlim _gate = new(1);
    private string? _keyDigest;
    private State _state = new(false);
    private DateTimeOffset _next;
    private DateTimeOffset _tryAgain;

    private async Task<State> Read(CancellationToken token, bool refresh = false)
    {
        await _gate.WaitAsync(token);
        try
        {
            var key = DeepSeekAPI.Provider.Key();
            if (string.IsNullOrEmpty(key))
            {
                _keyDigest = null;
                return _state = new(false);
            }
            var digest = TurnStore.Hash(key);
            if (digest != _keyDigest)
            {
                _state = new(true);
                _keyDigest = digest;
                _next = _tryAgain = default;
            }
            if ((refresh ? _tryAgain : _next) > DateTimeOffset.UtcNow) return _state;
            DeepSeekBalance? balance = null;
            string? code;
            try
            {
                balance = await DeepSeekAPI.Official.Balance(key, token);
                code = balance.IsAvailable ? null : "insufficient-balance";
            }
            catch (DeepSeekAPIError error) { code = error.Code; }
            var notice = code is "invalid-key" or "insufficient-balance"
                ? _state.Code == code ? _state.Notice ?? Guid.NewGuid() : Guid.NewGuid() : (Guid?)null;
            var now = DateTimeOffset.UtcNow;
            _next = now.AddSeconds(code == "rate-limited" ? 60 : 30);
            _tryAgain = code == "rate-limited" ? _next : now.AddSeconds(3);
            // The protected store is also writable through the Models page or CLI.
            // Never publish a balance from a key replaced during the network request.
            if (DeepSeekAPI.Provider.Key() != key)
            {
                _keyDigest = null;
                return _state = new(false);
            }
            return _state = new(true, balance, code, notice);
        }
        catch (Exception e) when (e is IOException or CryptographicException or JsonException or UnauthorizedAccessException)
        {
            _keyDigest = null;
            return _state = new(false, Code: "storage-error");
        }
        finally { _gate.Release(); }
    }

    internal static void Register(WebApplication app, WebSettings settings, Func<WebModels> models)
    {
        var account = new DeepSeekAccount();
        void RequireLocal(HttpRequest request)
        {
            HostFeatures.Local(settings, request);
            WorkspaceFiles.Local(request.HttpContext);
            if (WebHost.Remote(request.HttpContext)) throw new UnauthorizedAccessException();
        }

        app.MapGet("/api/account/state", (HttpRequest request, CancellationToken token) =>
        {
            RequireLocal(request);
            return account.Read(token, refresh: true);
        });
        app.MapPut("/api/account/key", async (HttpRequest request, ModelCredential credential, CancellationToken token) =>
        {
            RequireLocal(request);
            await models().ConfigureChannel(DeepSeekAPI.ID, credential.Key, token);
            return Results.NoContent();
        });
        app.MapDelete("/api/account/key", async (HttpRequest request, CancellationToken token) =>
        {
            RequireLocal(request);
            await models().ClearDeepSeekKey(token);
            return Results.NoContent();
        });
        app.MapGet("/api/account/watch", async (HttpContext context, CancellationToken token) =>
        {
            RequireLocal(context.Request);
            context.Response.ContentType = "text/event-stream";
            var last = "";
            while (!token.IsCancellationRequested)
            {
                var state = JsonSerializer.Serialize(await account.Read(token), Bridge.Json);
                await context.Response.WriteAsync(state != last ? $"data: {state}\n\n" : ": heartbeat\n\n", token);
                await context.Response.Body.FlushAsync(token);
                last = state;
                await Task.Delay(TimeSpan.FromSeconds(5), token);
            }
        });
    }
}
