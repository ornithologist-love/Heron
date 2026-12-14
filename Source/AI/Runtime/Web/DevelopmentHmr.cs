using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

// Only the local development launcher supplies the source root. Never write into the signed payload.
internal sealed class DevelopmentHmr : IDisposable
{
    private sealed record Update(string Id, string Rev, string Code);
    private readonly ConcurrentDictionary<string, Update> _changes = new();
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
                if (JsonSerializer.Deserialize<Update>(e.Data) is { } update)
                    _changes["/plugins/" + update.Id + "/client.js"] = update;
            }
            catch (JsonException) { Console.Error.WriteLine("Invalid HMR frame."); }
        };
        _watcher.BeginOutputReadLine();
    }

    public void Map(WebApplication app)
    {
        app.MapGet("/api/dev/hmr", () => _changes.Values.Select(item => new { item.Id, item.Rev }));
        app.Use(async (context, next) =>
        {
            if (HttpMethods.IsGet(context.Request.Method) &&
                _changes.TryGetValue(context.Request.Path.Value ?? "", out var update))
            {
                context.Response.ContentType = "text/javascript; charset=utf-8";
                await context.Response.WriteAsync(update.Code);
                return;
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
