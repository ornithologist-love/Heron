using System.Diagnostics;
using System.Net;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Authentication;
using System.Text.RegularExpressions;
using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;

internal static class WebCapabilities
{
    internal sealed record Probe(string Name);
    internal sealed record ToolChange(string Name, MCPToolRule Rule);
    internal sealed record Custom(string Name, string Url, string Transport, bool OAuth, bool Enabled = false);
    private static readonly object CustomGate = new();
    private static string CustomPath(WebSettings settings) => Path.Combine(settings.WebState, "mcp.json");
    private static Custom[] CustomList(WebSettings settings) => TurnStore.Read<Custom[]>(CustomPath(settings)) ?? [];

    private static bool Allowed(WebSettings settings, Uri url)
    {
        static string Listener(Uri uri) => $"{uri.Scheme}://{(uri.IsLoopback ? "localhost" : uri.Host)}:{uri.Port}";
        return (url.Scheme == "https" || url.Scheme == "http" && url.IsLoopback) &&
            url.UserInfo == "" && url.Fragment == "" &&
            !settings.ReservedMcpEndpoints.Any(value => Listener(new Uri(value)) == Listener(url));
    }

    private static bool Valid(WebSettings settings, Custom input) =>
        input.Name != null && Regex.IsMatch(input.Name, @"\A[A-Za-z0-9_-]{1,32}\z") && !input.Name.Contains("__") &&
        input.Transport is "streamable-http" or "sse" &&
        input.Url is { Length: <= 2048 } && Uri.TryCreate(input.Url, UriKind.Absolute, out var uri) &&
        uri.Query == "" && Allowed(settings, uri);

    private static MCPServer[] Enabled(WebSettings settings, Custom[] entries) =>
        entries.Where(s => s.Enabled && Valid(settings, s)).Select(s => new MCPServer
        {
            ServerName = s.Name, Transport = s.Transport, Url = s.Url, AuthType = s.OAuth ? "oauth" : null
        }).ToArray();

    public static MCPServer[] CustomServers(WebSettings settings)
    {
        lock (CustomGate) return Enabled(settings, CustomList(settings));
    }

    private sealed record Connector(string Name, bool Active, [property: JsonPropertyName("oauth")] bool OAuth,
        string? Transport = null, string? Package = null, bool NeedsLogin = false,
        bool Custom = false, bool? Enabled = null, string? Origin = null,
        string? ConnectionStatus = null, string[]? ToolNames = null);
    private sealed record Group(string Package, string Title, Connector[] Servers, string? Icon = null, string? Zh = null, string? En = null);

    // The browser never reconciles MCP sources. Resolve once using the same precedence and
    // reserved endpoint filter as a turn. Project only display metadata, never an MCPServer.
    private static (Group[] Groups, Connector[] Personal) Inventory(WebSettings settings, PluginCatalog.Summary[] plugins)
    {
        Custom[] custom;
        lock (CustomGate) custom = CustomList(settings);
        var configured = MCPServer.Load(settings.Workspace, settings.McpConfigFile);
        var enabled = Enabled(settings, custom);
        var active = settings.Servers(configured, enabled).ToDictionary(s => s.ServerName, StringComparer.OrdinalIgnoreCase);
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var personal = new List<Connector>();
        Connector Status(Connector row, MCPServer server)
        {
            if (!server.KeepAlive || settings.PersistentMcp is not { } persistent) return row;
            var names = persistent.ToolNames(server);
            return row with { ConnectionStatus = names == null ? "connecting" : "connected", ToolNames = names };
        }
        foreach (var server in configured)
        {
            claimed.Add(server.ServerName);
            if (active.ContainsKey(server.ServerName))
                personal.Add(Status(new(server.ServerName, true, UsesOAuth(server), server.Transport), server));
        }
        foreach (var server in custom)
        {
            var live = enabled.Any(s => s.ServerName == server.Name) && active.ContainsKey(server.Name);
            if (!live && settings.Plugins.HasServer(server.Name) || !claimed.Add(server.Name)) continue;
            var origin = Valid(settings, server) ? new Uri(server.Url).GetLeftPart(UriPartial.Authority) : null;
            personal.Add(new(server.Name, live, server.OAuth, server.Transport, Custom: true, Enabled: server.Enabled, Origin: origin));
        }

        var packages = new Dictionary<string, Connector>(StringComparer.OrdinalIgnoreCase);
        foreach (var plugin in plugins)
        foreach (var entry in plugin.Servers)
        {
            if (!claimed.Add(entry.Name)) continue;
            var live = active.TryGetValue(entry.Name, out var server);
            var row = new Connector(entry.Name, live, live ? UsesOAuth(server!) : entry.OAuth, server?.Transport,
                plugin.Name, !live && plugin.Enabled && entry.OAuth && !entry.Enabled);
            packages.Add(entry.Name, live ? Status(row, server!) : row);
        }
        var groups = new List<Group>();
        foreach (var card in settings.Plugins.Cards)
        {
            var members = new List<Connector>();
            foreach (var name in card.Servers)
                if (packages.Remove(name, out var member)) members.Add(member);
            if (members.Count != 0) groups.Add(new(card.Package, card.Title, members.ToArray(), card.Icon, card.Zh, card.En));
        }
        foreach (var member in packages.Values)
            groups.Add(new(member.Package!, plugins.First(p => p.Name == member.Package).Title, [member]));
        return (groups.ToArray(), personal.ToArray());
    }

    public static void Register(WebApplication app, WebSettings settings)
    {
        var checks = new SemaphoreSlim(1, 1);

        bool Local(HttpContext context)
        {
            HostFeatures.Local(settings, context.Request);
            return LocalSkillAccess(settings, context);
        }

        app.MapGet("/api/skills", async (HttpContext context, CancellationToken token) =>
            Local(context) ? Results.Ok(await SkillsAsync(settings, token)) : Results.StatusCode(403));
        app.MapGet("/api/capabilities", async (HttpContext context, CancellationToken token) =>
        {
            if (!Local(context)) return Results.StatusCode(403);
            // Keep the inventory usable even if a skill source or a local MCP configuration is invalid.
            var plugins = settings.Plugins.Describe();
            object[]? skills = null;
            Group[]? servers = null;
            Connector[] personal = [];
            try { skills = await SkillsAsync(settings, token); }
            catch (Exception) when (!token.IsCancellationRequested) { }
            try { (servers, personal) = Inventory(settings, plugins); }
            catch (Exception) when (!token.IsCancellationRequested) { }
            return Results.Ok(new { plugins, skills, servers, personal });
        });

        app.MapPost("/api/capabilities/custom/{action}", (HttpContext context, string action, Custom input) =>
        {
            if (!Local(context)) return Results.StatusCode(403);
            lock (CustomGate)
            {
                if (string.IsNullOrEmpty(input.Name)) return Results.BadRequest();
                var rows = CustomList(settings).ToList();
                int index = rows.FindIndex(s => string.Equals(s.Name, input.Name, StringComparison.OrdinalIgnoreCase));
                if ((action is "add" or "enable") && (settings.Plugins.HasServer(input.Name) ||
                    MCPServer.Load(settings.Workspace, settings.McpConfigFile)
                        .Any(s => string.Equals(s.ServerName, input.Name, StringComparison.OrdinalIgnoreCase))))
                    return Results.Conflict();
                if (action == "add")
                {
                    if (index >= 0 || rows.Count >= 64) return Results.Conflict();
                    if (!Valid(settings, input)) return Results.BadRequest();
                    rows.Add(input with { Enabled = false });
                }
                else if (index < 0) return Results.NotFound();
                else if (action == "remove") rows.RemoveAt(index);
                else if (action is "enable" or "disable")
                {
                    if (action == "enable" && !Valid(settings, rows[index])) return Results.BadRequest();
                    rows[index] = rows[index] with { Enabled = action == "enable" };
                }
                else return Results.BadRequest();
                TurnStore.Write(CustomPath(settings), rows);
                return Results.NoContent();
            }
        });

        app.MapPost("/api/capabilities/login", async (HttpContext context, Probe input, CancellationToken token) =>
        {
            if (!Local(context) || context.Request.Headers.Origin.ToString() != $"http://{context.Request.Host}")
                return Results.StatusCode(403);
            if (!await checks.WaitAsync(0, token)) return Results.Json(new { error = "已有连接器正在授权或检查，请稍后重试。" }, statusCode: 429);
            try
            {
                var configured = MCPServer.Load(settings.Workspace, settings.McpConfigFile).Concat(CustomServers(settings))
                    .FirstOrDefault(s => string.Equals(s.ServerName, input.Name, StringComparison.OrdinalIgnoreCase));
                var server = configured ?? settings.Plugins.ForLogin(input.Name);
                if (server.ServerName != input.Name || !UsesOAuth(server) || !Uri.TryCreate(server.Url, UriKind.Absolute, out var url)
                    || !Allowed(settings, url)) return Results.NotFound();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, app.Lifetime.ApplicationStopping);
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                void Progress(string stage) => Bridge.Send(new { @event = "connector-login", name = server.ServerName, stage });
                await MCPServer.LoginAsync(server, timeout.Token, OncePerLogin((flow, ct) => AuthorizeAsync(flow, ct, Progress)));
                timeout.Token.ThrowIfCancellationRequested();
                if (configured == null)
                {
                    _ = settings.Plugins.ForLogin(input.Name);
                    settings.Plugins.MarkConnected(server.ServerName);
                }
                return Results.NoContent();
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (RepeatAuthorizationException)
            { return Results.Json(new { error = "服务再次请求授权，请检查账号权限后重试。" }, statusCode: 502); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { return Results.Json(new { error = "等待授权超时，请重新连接。" }, statusCode: 504); }
            catch (Exception ex) when (!token.IsCancellationRequested && MCPServer.ConnectionIssue(ex) is { } reason)
            { return Results.Json(new { error = reason }, statusCode: 502); }
            catch (Exception) when (!token.IsCancellationRequested)
            { return Results.Json(new { error = "连接未完成，请检查浏览器授权结果或网络后重试。" }, statusCode: 502); }
            finally { checks.Release(); }
        });

        // Listing the page must never start processes, authenticate or contact an external server.
        // An explicit check only accepts the name of an already enabled service in the runtime catalog.
        app.MapPost("/api/capabilities/mcp/tools", (HttpContext context, ToolChange change) =>
        {
            if (!Local(context)) return Results.StatusCode(403);
            if (change.Rule?.Exceptions is not { Length: <= 8192 } names ||
                names.Any(n => string.IsNullOrWhiteSpace(n) || n.Length > 512 || n.Any(char.IsControl)) ||
                names.Distinct(StringComparer.Ordinal).Count() != names.Length) return Results.BadRequest();
            if (!settings.Servers(settings.Workspace).Any(s => s.ServerName == change.Name)) return Results.NotFound();
            settings.ToolPolicies!.Set(change.Name, change.Rule);
            return Results.NoContent();
        });
        app.MapPost("/api/capabilities/mcp", async (HttpContext context, Probe probe, CancellationToken token) =>
        {
            if (!Local(context)) return Results.StatusCode(403);
            if (!await checks.WaitAsync(0, token)) return Results.StatusCode(429);
            try
            {
                var server = settings.Servers(settings.Workspace).FirstOrDefault(s => s.ServerName == probe.Name);
                if (server == null) return Results.NotFound();
                var rule = settings.ToolPolicies!.Get(server.ServerName);
                if (server.KeepAlive && settings.PersistentMcp is { } persistent)
                    return persistent.ToolNames(server) is { } names ? Results.Ok(new { tools = names, rule }) : Results.StatusCode(503);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                await using var host = new MCPHost();
                await host.ConnectAsync([server with { FailOnStartupError = true }], timeout.Token,
                    localWorkspace: settings.Workspace);
                return Results.Ok(new { tools = host.ToolNames(), rule });
            }
            catch (Exception ex) when (!token.IsCancellationRequested && MCPServer.ConnectionIssue(ex) is { } reason)
            { return Results.Json(new { error = reason }, statusCode: 502); }
            catch (Exception) when (!token.IsCancellationRequested) { return Results.StatusCode(502); }
            finally { checks.Release(); }
        });
    }

    private static bool UsesOAuth(MCPServer server) => server.AuthType == "oauth" || server.AuthType == null && server.OAuth != null;

    private sealed class RepeatAuthorizationException : Exception { }

    // A new SDK challenge has a different state and PKCE verifier. Never replay
    // a previous code, or silently launch a second tab for the same click.
    internal static Func<AuthorizationCallbackContext, CancellationToken, Task<AuthorizationResult?>> OncePerLogin(
        Func<AuthorizationCallbackContext, CancellationToken, Task<AuthorizationResult?>> authorize)
    {
        int started = 0;
        return (flow, token) => Interlocked.Exchange(ref started, 1) == 0
            ? authorize(flow, token)
            : Task.FromException<AuthorizationResult?>(new RepeatAuthorizationException());
    }

    // The SDK's default callback reads stdin. Web owns a short-lived loopback listener
    // instead, and passes the authorization response back to the SDK for validation.
    private static async Task<AuthorizationResult?> AuthorizeAsync(AuthorizationCallbackContext flow, CancellationToken token, Action<string> progress)
    {
        var redirect = flow.RedirectUri;
        var authorize = flow.AuthorizationUri;
        if (authorize.Scheme != "https" || authorize.UserInfo != "" || authorize.Fragment != "" ||
            redirect.Scheme != "http" || redirect.Host is not ("127.0.0.1" or "localhost") ||
            redirect.Port < 1024 || redirect.UserInfo != "" || redirect.Query != "" || redirect.Fragment != "" ||
            !QueryHelpers.ParseQuery(authorize.Query).TryGetValue("state", out var expected) ||
            expected.Count != 1 || string.IsNullOrEmpty(expected[0])) throw new InvalidOperationException();

        var completion = new TaskCompletionSource<AuthorizationResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Limits.MaxRequestBodySize = 0;
            server.Listen(IPAddress.Loopback, redirect.Port);
        });
        await using var receiver = builder.Build();
        receiver.Run(async context =>
        {
            var request = context.Request;
            var query = request.Query;
            if (request.Method != "GET" || request.Host.Value != redirect.Authority ||
                request.Path.ToUriComponent() != redirect.AbsolutePath ||
                query["state"].Count != 1 || query["state"][0] != expected[0] ||
                query["iss"].Count > 1 || query["code"].Count > 1)
            {
                context.Response.StatusCode = 400;
                return;
            }
            var result = !query.ContainsKey("error") && query["code"].FirstOrDefault() is { Length: > 0 } code
                ? new AuthorizationResult { Code = code, State = query["state"][0]!, Iss = query["iss"].FirstOrDefault() }
                : null;
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync("请返回应用查看授权结果。You can close this tab.");
            completion.TrySetResult(result);
        });
        await receiver.StartAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            using var browser = Process.Start(new ProcessStartInfo(authorize.AbsoluteUri) { UseShellExecute = true });
            progress("browser");
            var result = await completion.Task.WaitAsync(token);
            if (result != null) progress("verifying");
            return result;
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await receiver.StopAsync(stop.Token);
        }
    }

#pragma warning disable MAAI001
    private static async Task<object[]> SkillsAsync(WebSettings settings, CancellationToken token)
    {
        var roots = settings.LocalSkillRoots;
        if (roots.Length == 0) return [];
        var packages = settings.Plugins.Files("skills", true).ToHashSet();
        var personal = settings.PersonalSkillRoots.ToHashSet();
        using var source = RuntimeTools.Skills(roots, null);
        using var local = new ModelClient(new Bridge(), "skills", true);
        var context = new AgentSkillsSourceContext(new ChatClientAgent(local), null);
        var skills = await source.GetSkillsAsync(context, token);
        return skills.Select(skill =>
        {
            var root = skill is AgentFileSkill file ? roots.FirstOrDefault(dir =>
            {
                var relative = Path.GetRelativePath(dir, file.Path);
                return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar);
            }) : null;
            var package = root != null && packages.Contains(root) ? Path.GetFileName(Path.GetDirectoryName(root)) : null;
            return new { skill.Frontmatter.Name, skill.Frontmatter.Description, package, personal = root != null && personal.Contains(root) };
        }).ToArray();
    }
#pragma warning restore MAAI001

    internal static bool LocalSkillAccess(WebSettings settings, HttpContext context)
    {
        var headers = context.Request.Headers;
        if (WebHost.InteractiveRemote(context)) return !settings.GatewayOnly;
        return !settings.GatewayOnly && !WebHost.Remote(context) &&
            context.Connection.RemoteIpAddress is { } peer && IPAddress.IsLoopback(peer) &&
            !headers.ContainsKey("Forwarded") && !headers.ContainsKey("X-Forwarded-For") &&
            !headers.ContainsKey("x-heron-workspace") && !headers.ContainsKey("x-dsh-model-remote") &&
            !headers.ContainsKey("x-dsh-model-grant");
    }
}
