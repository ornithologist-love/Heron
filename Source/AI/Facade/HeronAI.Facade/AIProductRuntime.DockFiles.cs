using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace HeronAI.Facade;

public sealed partial class AIProductRuntime
{
    public Task<JsonNode> DockFileActivityAsync(string sessionID, string? operation, CancellationToken token) =>
        SettingsAsync("sidebar/file-activity/" + Uri.EscapeDataString(sessionID) +
            (operation == null ? "" : "?operation=" + Uri.EscapeDataString(operation)), token);

    public Task<JsonNode> DockFileAsync(string method, object args, CancellationToken token = default)
    {
        if (method is not ("session.cwd" or "fs.tree" or "fs.read" or "fs.readPage" or "fs.write" or "fs.createFile" or "fs.mkdir" or "fs.rename" or "fs.remove"))
            throw new ArgumentOutOfRangeException(nameof(method));
        return SettingsAsync("sidebar/" + method, token, HttpMethod.Post, args);
    }

    public async Task<byte[]> DockImageAsync(string sessionID, string path, CancellationToken token)
    {
        const int maxBytes = 16 * 1024 * 1024;
        var ready = await StartAsync(token);
        var origin = $"http://127.0.0.1:{ready.Port}";
        using var request = new HttpRequestMessage(HttpMethod.Post, origin + "/api/sidebar/fs.download")
        { Content = JsonContent.Create(new { sessionId = sessionID, path }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", System.Web.HttpUtility.ParseQueryString(ready.Query)["auth"]);
        request.Headers.Add("Origin", origin);
        using var response = await SettingsClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > maxBytes) throw new InvalidOperationException("图片超过 16 MiB，无法预览。");
        using var input = await response.Content.ReadAsStreamAsync(token);
        using var output = new MemoryStream();
        var buffer = new byte[65536];
        int count;
        while ((count = await input.ReadAsync(buffer, token)) != 0)
        {
            if (output.Length + count > maxBytes) throw new InvalidOperationException("图片超过 16 MiB，无法预览。");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }
}
