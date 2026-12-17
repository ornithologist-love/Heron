using System.Diagnostics;
using System.Text.Json;

namespace HeronAI.Release;

internal static partial class AIReleaseCommand
{
    private static async Task Smoke(string payload, string stage)
    {
        var start = new ProcessStartInfo(Path.Combine(payload, "AIHost", "maf", "HeronAI.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = payload,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add("--web");
        start.ArgumentList.Add("--state-dir");
        start.ArgumentList.Add(Path.Combine(stage, "smoke-state"));
        foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("HERON_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        using var process = Process.Start(start) ?? throw new IOException("AI 冒烟启动失败");
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                using var message = JsonDocument.Parse(line);
                var frame = message.RootElement;
                if (!frame.TryGetProperty("event", out var name) || name.GetString() != "ready") continue;
                if (frame.GetProperty("runtime").GetString() != "maf")
                    throw new InvalidDataException("AI 冒烟收到错误的运行时标识");
                var port = frame.GetProperty("port").GetInt32();
                using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
                using var page = await client.GetAsync($"http://127.0.0.1:{port}/", timeout.Token);
                page.EnsureSuccessStatusCode();
                return;
            }
            throw new IOException("MAF Web 未就绪：" + await stderr);
        }
        finally
        {
            process.StandardInput.Close();
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(true);
                await process.WaitForExitAsync();
                throw;
            }
        }
    }
}
