using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

// Only the local development launcher supplies the source root. Never write into the signed payload.
internal sealed class DevelopmentHmr : IDisposable
{
    private sealed record Update(string Id, string Rev, Dictionary<string, byte[]> Files);
    private sealed record Revisions(Update Current, Update? Previous);
    private static readonly Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider ContentTypes = new();
    private readonly ConcurrentDictionary<string, Revisions> _changes = new();
    private readonly Process _watcher;
    public bool Active => !_watcher.HasExited;

    public static DevelopmentHmr? Start(string www)
    {
        var root = Environment.GetEnvironmentVariable("HERON_AI_HMR_ROOT");
        if (root == null || !Path.IsPathFullyQualified(root) || !File.Exists(Path.Combine(root, "scripts", "watch-web.mjs")))
            return null;
        try { return new DevelopmentHmr(root, www); }
        catch (System.ComponentModel.Win32Exception e)
        {
            Console.Error.WriteLine($"Web HMR unavailable: {e.Message}");
            return null;
        }
    }

    private DevelopmentHmr(string root, string www)
    {
        var start = new ProcessStartInfo("node")
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            ArgumentList = { "scripts/watch-web.mjs", www }
        };
        start.Environment.Clear();
        if (Environment.GetEnvironmentVariable("HERON_AI_HMR_PRODUCT") is { } product)
            start.ArgumentList.Add(product);
        foreach (var name in new[] { "PATH", "SystemRoot", "TEMP", "TMP", "HOME", "USERPROFILE", "LOCALAPPDATA" })
            if (Environment.GetEnvironmentVariable(name) is { } value) start.Environment[name] = value;
        _watcher = Process.Start(start)!;
        _watcher.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            try
            {
                if (JsonSerializer.Deserialize<Update>(e.Data) is { Id.Length: > 0, Files: not null } update &&
                    update.Files.ContainsKey("client.js"))
                {
                    var key = "/plugins/" + update.Id;
                    // A plugin still running after a failed replacement may request a lazy chunk for the first time.
                    _changes.AddOrUpdate(key, new Revisions(update, null), (_, old) =>
                        old.Current.Rev == update.Rev ? old : new Revisions(update, old.Current));
                }
            }
            catch (JsonException) { Console.Error.WriteLine("Invalid HMR frame."); }
        };
        _watcher.BeginOutputReadLine();
    }

    public void Map(WebApplication app, WebSettings settings)
    {
        app.MapGet("/api/dev/hmr", (HttpContext context) => settings.Access(context).Local
            ? Results.Ok(_changes.Values.Select(item => new { item.Current.Id, item.Current.Rev })) : Results.NotFound());
        // Enable live bindings before any client can cache an export. Leave relay and signed pages untouched.
        var index = File.ReadAllText(Path.Combine(app.Environment.WebRootPath, "index.html"));
        var page = System.Text.Encoding.UTF8.GetBytes(index.Replace("<html ", "<html data-heron-hmr ", StringComparison.Ordinal));
        app.Use(async (context, next) =>
        {
            // The docking client revalidates cached chunk factories with HEAD. Serve the exact
            // same revision on both verbs, including assets belonging to a scoped package.
            var path = context.Request.Path.Value ?? "";
            var split = path.LastIndexOf('/');
            var head = HttpMethods.IsHead(context.Request.Method);
            if ((head || HttpMethods.IsGet(context.Request.Method)) && settings.Access(context).Local)
            {
                if (path is "/" or "/index.html" && Active)
                {
                    context.Response.ContentType = "text/html; charset=utf-8";
                    context.Response.ContentLength = page.Length;
                    if (!head) await context.Response.Body.WriteAsync(page, context.RequestAborted);
                    return;
                }
                if (!path.StartsWith("/plugins/", StringComparison.Ordinal)) { await next(context); return; }
                if (!_changes.TryGetValue(path[..split], out var revisions) &&
                    path.AsSpan(0, split).EndsWith("/assets", StringComparison.Ordinal))
                {
                    split -= "/assets".Length;
                    _changes.TryGetValue(path[..split], out revisions);
                }
                var update = revisions?.Current;
                var revision = context.Request.Query["rev"].ToString();
                if (revision.Length > 0 && revision != update?.Rev)
                {
                    // The boot manifest names packaged scripts. Load those first even when the
                    // latest development edit throws, so the page can still start its HMR poll.
                    if (!revision.StartsWith("hmr-", StringComparison.Ordinal)) { await next(context); return; }
                    update = revisions?.Previous;
                    if (update?.Rev != revision)
                    {
                        context.Response.StatusCode = StatusCodes.Status410Gone;
                        return;
                    }
                }
                if (update != null && update.Files.TryGetValue(path[(split + 1)..], out var bytes) &&
                    ContentTypes.TryGetContentType(path, out var type))
                {
                    context.Response.ContentType = type;
                    context.Response.ContentLength = bytes.Length;
                    context.Response.Headers.ETag = $"\"{Convert.ToHexString(SHA256.HashData(bytes))}\"";
                    if (!head) await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
                    return;
                }
            }
            await next(context);
        });
    }

    public void Dispose()
    {
        _watcher.StandardInput.Close();
        if (!_watcher.WaitForExit(1000)) _watcher.Kill(entireProcessTree: true);
        _watcher.Dispose();
    }
}
