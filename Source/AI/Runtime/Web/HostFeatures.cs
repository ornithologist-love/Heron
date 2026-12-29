using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

internal static class HostFeatures
{
    public static void Local(WebSettings settings, HttpRequest request)
    {
        if (!settings.GatewayOnly && WebHost.InteractiveRemote(request.HttpContext)) return;
        if (settings.GatewayOnly || request.Headers.ContainsKey("x-heron-workspace") ||
            request.Headers.ContainsKey("x-dsh-model-remote") ||
            request.Headers.ContainsKey("x-dsh-model-grant")) throw new UnauthorizedAccessException();
    }

    public static void Register(WebApplication app, WebSettings settings)
    {
        var gate = new object();
        string Storage(HttpRequest request, string name, string key)
        {
            if (!settings.Plugins.IsActiveContent(name) || !Regex.IsMatch(key, @"\A[a-z0-9][a-z0-9-]{0,63}\z"))
                throw new KeyNotFoundException();
            return Path.Combine(settings.WebState, "views", TurnStore.Hash(new { name, key }) + ".json");
        }
        RegisterState("/api/plugins/{name}/data/{key}", request =>
            Storage(request, (string)request.RouteValues["name"]!, (string)request.RouteValues["key"]!));
        foreach (var feature in new[] { "workbench", "workspace-layout", "workspace-decorations" })
            RegisterState("/api/" + feature, _ => Path.Combine(settings.WebState, feature + ".json"));

        void RegisterState(string route, Func<HttpRequest, string> storage)
        {
            app.MapGet(route, (HttpRequest request) =>
            {
                Local(settings, request);
                var file = storage(request);
                lock (gate) return Results.Content(File.Exists(file) ? File.ReadAllText(file) : "{}", "application/json");
            });
            app.MapPut(route, (HttpRequest request, JsonElement input) =>
            {
                Local(settings, request);
                var file = storage(request);
                if (input.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(input.GetRawText()) > 2 * 1024 * 1024)
                    throw new ArgumentException("界面设置无效或过大。");
                lock (gate)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    TurnStore.Write(file, input);
                }
                return Results.NoContent();
            });
        }

        app.MapGet("/api/automation", (HttpRequest request) =>
        {
            Local(settings, request);
            var directory = Path.Combine(settings.State, "managed");
            var rows = new List<AutomationSummary>();
            if (Directory.Exists(directory))
            {
                foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
                {
                    var id = Path.GetFileNameWithoutExtension(path);
                    if (!Guid.TryParseExact(id, "D", out _)) continue;
                    try
                    {
                        var session = TurnStore.Read<ManagedSession>(path);
                        if (session is not { Kind: "automation" } || session.ID != id) continue;
                        var prompt = session.Messages.FirstOrDefault(m => m.Role == "user")?.Text ?? "";
                        var title = string.Concat(prompt.Trim().EnumerateRunes().Take(64));
                        rows.Add(new(id, title.Length > 0 ? title : "自动化会话", session.Model,
                            Path.GetFileName(Path.TrimEndingDirectorySeparator(session.Workspace)),
                            new DateTimeOffset(File.GetCreationTimeUtc(path)).ToUnixTimeMilliseconds(), session.Updated));
                    }
                    catch (Exception e) when (e is JsonException or IOException or InvalidDataException) { }
                }
            }
            return new { items = rows.OrderByDescending(s => s.UpdatedAt) };
        });
    }

    private sealed record AutomationSummary(string SessionId, string Title, string Model, string Workspace, long CreatedAt, long UpdatedAt);
}
