using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

internal sealed record AutomationSource(string SessionId, string Version);
internal sealed record InterruptTool(string CallId);
internal sealed record CreateChat(string Model, string Workspace, bool ReadOnly = true, string? History = null,
    AutomationSource? Automation = null, bool Preview = false, string? Effort = null, bool Orchestrate = false, bool UseDefaultPermission = false);
internal sealed record ScheduledTurn(string TaskID, string RunID);
internal sealed record ScheduledPrompt(string TaskID, string RunID, string? SessionID, string? Model, string? Workspace,
    string Text, string Permission, bool Orchestrate);
internal sealed record ForkChat(int? Turns);
internal sealed record EditChat(string? Title, bool? Archived, bool TemporaryTitle = false);
internal sealed record WebDecision(string Challenge, bool Allow);
internal sealed record Steer(string Target, string Text, Guid? RequestId = null, Upload[]? Files = null,
    string? Permission = null, bool QueueIfClosed = false, string[]? FleetRefs = null);
internal sealed record QueueEdit(string Kind, string? Text);

internal static class WebHost
{
    private static readonly object ActivityLock = new();
    private static int _running;

    internal static void Activity(bool started)
    {
        lock (ActivityLock)
        {
            var wasBusy = _running > 0;
            _running += started ? 1 : -1;
            if (wasBusy == (_running > 0)) return;
            try { Bridge.Send(new { @event = "activity", busy = _running > 0 }); }
            catch (IOException) { } // The desktop may already have closed its output pipe.
        }
    }

    // Custom OS dynamic ranges can overlap https://fetch.spec.whatwg.org/#port-blocking.
    // Keep rejected sockets bound until Kestrel owns an acceptable socket. Probing a
    // free port and binding it again would let another process take it in between.
    internal static void UseBrowserPorts(SocketTransportOptions options)
    {
        var bind = options.CreateBoundListenSocket;
        options.CreateBoundListenSocket = endpoint =>
        {
            if (endpoint is not IPEndPoint { Port: 0 }) return bind(endpoint);
            List<Socket>? rejected = null;
            try
            {
                // Fetch excludes 19 non-privileged ports. Bound retries even on a
                // system that hands out the same rejected address repeatedly.
                for (var attempt = 0; attempt < 20; attempt++)
                {
                    var socket = bind(endpoint);
                    if (socket.LocalEndPoint is not IPEndPoint { Port: < 1024 or 1719 or 1720 or 1723 or 2049 or
                        3659 or 4045 or 4190 or 5060 or 5061 or 6000 or 6566 or >= 6665 and <= 6669 or 6679 or 6697 or 10080 })
                        return socket;
                    (rejected ??= []).Add(socket);
                }
                throw new IOException("No browser-accessible loopback port available.");
            }
            finally
            {
                if (rejected != null) foreach (var socket in rejected) socket.Dispose();
            }
        };
    }

    public static async Task RunAsync(string[] args, bool headless = false, CancellationToken stopToken = default)
    {
        var watch = Stopwatch.StartNew();
        var settings = WebSettings.Parse(args);
        if (settings.HasDesktop)
        {
            if (Heron.AI.MAF.Hosting.Setting("HERON_DESKTOP_AUTOMATION") == "1")
                settings.Desktop = new Bridge();
            if (Heron.AI.MAF.Hosting.Setting("HERON_DESKTOP_TOOLS") == "1")
                settings.DesktopTools = settings.Desktop ?? new Bridge();
        }
        if (!settings.IsWorkspace(settings.Workspace)) throw new ArgumentException("Keep the workspace separate from runtime state.");
        var chatsPath = Directory.CreateDirectory(Path.Combine(settings.WebState, "chats")).FullName;
        using var lease = new FileStream(Path.Combine(settings.WebState, "owner"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var productAgents = new ProductAGUICatalog();
        var models = new WebModels(settings, productAgents);
        await models.LoadAsync();
        var workspaces = new Workspaces(settings);
        var old = new HistoryImport(settings);
        var history = settings.GatewayOnly ? [] : old.Inventory();
        var membership = old.Restore(workspaces, history);
        var transcripts = history.Where(e => membership.ContainsKey(e.Title)).ToDictionary(HistoryImport.ChatID);
        ChannelModel? HistoryModel() =>
            models.Options.FirstOrDefault(m => m.Agent == null && !m.Gateway);
        var chats = new ConcurrentDictionary<string, WebChat>();
        if (!settings.GatewayOnly && settings.AllowAgentOrchestration)
            workspaces.Fleets = new FleetDirectory(settings, workspaces, chats, () => models);
        foreach (var path in Directory.EnumerateFiles(chatsPath, "*.json"))
        {
            var doc = ChatTranscript.ReadSummary(path);
            if (!Guid.TryParseExact(doc.ID, "D", out _) || doc.ID != Path.GetFileNameWithoutExtension(path)) continue;
            if (settings.HasDesktop && !doc.Deleted &&
                transcripts.TryGetValue(doc.ID, out var entry))
            {
                var assignment = membership[entry.Title];
                if (HistoryImport.IsAutomaticArchive(doc, entry, assignment))
                {
                    doc.Archived = false;
                    doc.Transcript.Save(path, doc);
                }
                if (doc.Model.Length == 0 && doc.Transcript.RoundCount == 0 && HistoryModel() is { } model)
                    doc = doc with { Model = model.ID };
            }
            var chat = new WebChat(doc, settings);
            if (doc.Transcript.Running)
            {
                string? model = null;
                try { model = models.Get(doc.Model).Provider.Model; } catch (InvalidOperationException) { }
                chat.Recover(model);
            }
            // Earlier builds persisted the same deterministic ID. Classify after
            // interrupted-turn recovery, without rewriting the whole catalog at boot.
            if (!doc.Deleted && doc.DSHSource == null && transcripts.TryGetValue(doc.ID, out var legacy) &&
                !doc.Transcript.Completed)
                doc.DSHSource = legacy.ID;
            chats[doc.ID] = chat;
        }
        workspaces.Fleets?.RecoverMessages();
        foreach (var child in chats.Values)
            if (!child.Deleted && child.Document.ContinuedFrom is { } source && chats.TryGetValue(source, out var parent))
                parent.Continuation = child;
        string[] RemotePins()
        {
            try
            {
                var layout = TurnStore.Read<System.Text.Json.Nodes.JsonObject>(Path.Combine(settings.WebState, "workspace-layout.json"));
                if (layout?["pins"] is System.Text.Json.Nodes.JsonArray pins)
                    return pins.Select(p => p?.ToString()).OfType<string>().Where(id =>
                        chats.TryGetValue(id, out var chat) ? !chat.Deleted && !chat.Document.Archived &&
                            chat.Document.ParentSessionId == null : transcripts.TryGetValue(id, out var entry) &&
                            !membership[entry.Title].Archived && workspaces.ByPath(membership[entry.Title].Path) != null)
                        .Distinct().ToArray();
            }
            catch (Exception e) when (e is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
            { /* A missing or unreadable layout must not block chat history. */ }
            return [];
        }

        IEnumerable<object> ListChats(WebAccess access)
        {
            var known = chats.ToArray();
            foreach (var chat in known.Where(p => !p.Value.Deleted)
                .OrderByDescending(p => p.Value.Document.Updated)) yield return chat.Value.Summary(remote: access.Remote);
            if (transcripts.Count == 0) yield break;
            var selected = HistoryModel()?.ID ?? "";
            var ids = known.Select(p => p.Key).ToHashSet();
            foreach (var (id, entry) in transcripts)
            {
                if (ids.Contains(id)) continue;
                var assignment = membership[entry.Title];
                var owner = workspaces.ByPath(assignment.Path);
                if (owner == null && settings.ShellToken == null) continue;
                yield return new { id, title = old.PendingTitle(entry), model = selected, dshHistory = true, feedbackSupported = !access.Remote,
                    workspace = owner?.Path ?? assignment.Path, readOnly = true, entry.Updated, assignment.Archived, blank = false };
            }
        }
        WebChat OpenChat(string id)
        {
            if (chats.TryGetValue(id, out var known)) return known.Deleted ? throw new KeyNotFoundException() : known;
            if (!transcripts.TryGetValue(id, out var entry))
                throw new KeyNotFoundException();
            WebChat result;
            lock (entry)
            {
                if (chats.TryGetValue(id, out known)) return known.Deleted ? throw new KeyNotFoundException() : known;
                var assignment = membership[entry.Title];
                var owner = workspaces.ByPath(assignment.Path);
                var path = owner?.Path ?? assignment.Path;
                var transcript = old.Load(entry.ID);
                var model = HistoryModel();
                var scope = settings.ChatScope(model, path);
                var doc = new ChatDocument(id, model?.ID ?? "", path, true, scope, transcript.Items, [])
                    { Title = transcript.Title, Updated = entry.Updated, Archived = assignment.Archived, DSHSource = entry.ID };
                HistoryImport.Persist(settings, doc, transcript);
                result = chats[id] = new WebChat(doc, settings);
            }
            return result.Deleted ? throw new KeyNotFoundException() : result;
        }
        var root = Path.Combine(Heron.AI.MAF.Hosting.Root, "wwwroot");
        if (!File.Exists(Path.Combine(root, "index.html"))) throw new FileNotFoundException("Missing Heron Web assets.");
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = Heron.AI.MAF.Hosting.Root, WebRootPath = root
        });
        builder.Logging.ClearProviders();
        builder.Services.Configure<SocketTransportOptions>(UseBrowserPorts);
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Limits.MaxRequestBodySize = 14 * 1024 * 1024;
            server.Listen(IPAddress.Loopback, settings.Port);
        });
        await using var app = builder.Build();
        using var hmr = settings.DevelopmentHmr ? DevelopmentHmr.Start(root) : null;
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        app.UseWebSockets();
        var routes = new WebRoutes(app, settings);
        using var product = Heron.AI.MAF.WebProduct.Attach(routes, settings, productAgents, app.Lifetime.ApplicationStopping);
        models.RestoreDefault();
        static bool Same(string a, string b) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
        app.Use(async (context, next) =>
        {
            var req = context.Request;
            var res = context.Response;
            res.Headers.CacheControl = "no-store";
            res.Headers["Referrer-Policy"] = "no-referrer";
            res.Headers["X-Content-Type-Options"] = "nosniff";
            var frameOrigin = req.Path == "/" && req.Query.ContainsKey("remoteHost") ? "'self'" : "'none'";
            res.Headers["Content-Security-Policy"] = req.Path == "/html-preview-frame.html"
                // A separate response keeps file scripts out of the host's origin and CSP.
                ? "sandbox allow-scripts; default-src 'none'; script-src 'unsafe-inline' blob:; style-src 'unsafe-inline' blob:; img-src data: blob:; font-src data: blob:; media-src data: blob:; frame-ancestors 'self'; base-uri 'none'; form-action 'none'"
                : $"default-src 'self'; connect-src 'self' ws://127.0.0.1:{context.Connection.LocalPort}; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self' data:; frame-ancestors {frameOrigin}; base-uri 'none'; object-src 'none'; form-action 'self'";
            if (product?.AcceptRemote(req) == true)
            {
                req.Headers.Remove("Authorization");
                req.Headers["X-Dsh-Model-Remote"] = "1";
                context.Items[typeof(Heron.AI.MAF.WebProductContext)] = product;
            }
            else if (req.Host.Value != $"127.0.0.1:{context.Connection.LocalPort}" ||
                req.Headers.Origin.Count != 0 && req.Headers.Origin.ToString() != $"http://{req.Host}")
            { res.StatusCode = 403; return; }
            else if (req.Path.StartsWithSegments("/heron-ai-host"))
            {
                if (settings.ShellToken == null) { res.StatusCode = 404; return; }
                if (!Same(req.Headers.Authorization.ToString(), "Bearer " + settings.ShellToken)) { res.StatusCode = 401; return; }
            }
            else if (req.Path.StartsWithSegments("/api") && !Same(req.Headers.Authorization.ToString(), "Bearer " + secret))
            { res.StatusCode = 401; return; }
            try { await next(context); }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
            catch (DeepSeekAPIError error) when (!res.HasStarted)
            {
                res.StatusCode = error.Status;
                await res.WriteAsJsonAsync(new { error = error.Message, error.Code });
            }
            catch (Exception error) when (!res.HasStarted)
            {
                res.StatusCode = error switch
                {
                    UnauthorizedAccessException => 403, KeyNotFoundException => 404,
                    InvalidOperationException => 409, ArgumentException or FormatException or JsonException or BadHttpRequestException => 400,
                    _ => 500
                };
                await res.WriteAsJsonAsync(new { error = error is ArgumentException or InvalidOperationException
                    ? error.Message : "请求无效或无法完成。" });
            }
        });
        hmr?.Map(app, settings);
        app.UseDefaultFiles();
        app.UseStaticFiles();
        if (product?.RemoteModelGateway != null)
            app.MapGet("/heron-ai-acp/model-gateway", (HttpContext ctx) =>
                settings.Access(ctx).Remote ? Results.Ok(new { enabled = true }) : Results.NotFound());
        app.MapGet("/heron-ai-host/workspaces", () => new { items = workspaces.List(), errors = Array.Empty<string>() });
        app.MapPut("/heron-ai-host/workspaces/{source}", (string source, ProjectList input) => workspaces.Replace(source, input));
        if (!settings.GatewayOnly)
        {
            app.MapPost("/heron-ai-host/workspaces/selected", (WorkspaceSelection input) => workspaces.Select(input.Path));
            app.MapPost("/heron-ai-host/workspaces/folders", (WorkspaceFolders input) => workspaces.ChangeFolders(input, chats.Values));
        }
        // Desktop-only, same-origin access to the packaged faces owned by the host. Never serve arbitrary paths.
        if (settings.HasDesktop &&
            Heron.AI.MAF.Hosting.Setting("HERON_DESKTOP_FONT_DIRECTORY") is { Length: > 0 } fontDirectory &&
            Path.IsPathFullyQualified(fontDirectory))
        {
            var faces = (from family in new[] { "GoogleSans", "NotoSansSC" }
                         from weight in new[] { 400, 500, 600, 700 }
                         select $"{family}-{weight}.ttf").ToHashSet(StringComparer.Ordinal);
            routes.Workspace.MapGet("/desktop-fonts/{file}", (string file, HttpContext context) =>
            {
                if (!faces.Contains(file)) return Results.NotFound();
                var path = Path.Combine(fontDirectory, file);
                if (!File.Exists(path)) return Results.NotFound();
                context.Response.Headers.CacheControl = "private, max-age=86400";
                return Results.File(path, "font/ttf");
            });
        }
        HostFeatures.Register(routes.Host, settings);
        if (workspaces.Fleets is { } fleets)
            routes.Host.MapPost("/api/fleets", (FleetEdit edit) => fleets.Edit(edit));
        Docking.Register(routes.Workspace, app.Lifetime.ApplicationStopping, settings, OpenChat, workspaces, () => models);
        WebTerminals.Register(routes.Workspace, settings, OpenChat, workspaces);
        DockingSessions.Register(routes.Workspace, settings, OpenChat, workspaces, chats, () => models);
        WebCapabilities.Register(routes.Workspace, settings, app.Lifetime.ApplicationStopping);
        if (!settings.GatewayOnly)
        {
            if (settings.AllowAgentOrchestration) AgentEditor.Register(routes.Local, settings);
            WorkspaceFiles.Register(routes.Workspace, settings, workspaces, chats);
            WebFeedback.Register(routes.Local, OpenChat);
        }
        // Keep the first view responsive. A view opened during import refreshes
        // once when all the temporary catalog rows have their actual titles.
        var historyImport = Task.CompletedTask;
        if (settings.HasDesktop && transcripts.Keys.Any(id => !chats.ContainsKey(id)))
        {
            historyImport = Task.Run(() =>
            {
                foreach (var id in transcripts.Keys)
                {
                    if (app.Lifetime.ApplicationStopping.IsCancellationRequested) return;
                    if (chats.ContainsKey(id)) continue;
                    // Opening a chat from the UI shares the same per-transcript lock.
                    try { OpenChat(id); }
                    catch (Exception e) when (e is not OutOfMemoryException)
                    { Console.Error.WriteLine($"[History] {id}: {e.GetType().Name}"); }
                }
            });
        }
        routes.Host.MapGet("/api/history/ready", async (HttpContext ctx) =>
        {
            await historyImport.WaitAsync(ctx.RequestAborted);
            return Results.NoContent();
        });
        app.MapGet("/api/models/pending", (HttpContext ctx) => settings.Access(ctx).CanDiscover ? models.Pending : 0);
        var installedHistory = LocalAgents.Sources(settings).Select(s => s.Name).ToArray();
        app.MapGet("/api/bootstrap", (HttpContext ctx) =>
        {
            var access = settings.Access(ctx);
            var remote = access.Remote;
            var catalog = models;
            var pending = access.CanDiscover ? catalog.Discover() : 0;
            var historySources = access.Local && !access.WorkspaceRelay && !access.ModelGrant
                ? AgentConversations.Sources(installedHistory, catalog.Options) : [];
            var available = remote ? catalog.Options.Where(m => m.RemoteAvailable(access))
                .OrderByDescending(m => m.RemoteMachine(access)).ThenByDescending(m => m.ID == catalog.MachineDefault)
                .ThenBy(m => m.Agent != null).ToArray() : [];
            var selected = remote && !(access.InteractiveRemote && available.Any(m => m.ID == catalog.Default))
                ? available.FirstOrDefault()?.ID : catalog.Default;
            return new
            {
                deepSeekAccount = access.Local,
                historySources,
                pendingLocalModels = pending,
                pendingHistory = access.Host && !historyImport.IsCompleted,
                runtime = "maf", hmr = !remote && hmr?.Active == true,
                feedbackSupported = access.Local, chatAccess = access.ChatCapabilities(),
                localPicker = settings.HasDesktop && access.Local, theme = settings.HostTheme, settings.HostIntegration,
                models = remote ? available.Select(m => m.DescribeRemote(access)).ToArray() : catalog.List(),
                defaultModel = selected, defaultEffort = selected == catalog.Default ? catalog.DefaultEffort : null,
                channels = remote ? [] : catalog.Channels(), catalog.Notice,
                gatewayOnly = !access.Host, interactiveRemote = access.InteractiveRemote,
                team = remote ? null : product?.Features, settings.AllowAgentOrchestration,
                fileRevealSupported = access.Workspace && WorkspaceFiles.CanReveal(settings),
                terminalSupported = access.Workspace && WebTerminals.Supported,
                workspaces = workspaces.List(), chats = ListChats(access), fleets = workspaces.Fleets?.List(),
                personalRemote = access.Personal, sharedRemote = access.Shared, pinnedSessionIds = access.Personal ? RemotePins() : null,
                history = access.Host ? history : [], plugins = settings.Plugins.Describe(), skills = access.Workspace,
                mcp = WebCapabilities.CustomServers(settings).Any() || settings.Plugins.Servers().Length > 0 || settings.MCPConfigFile != null ||
                    Environment.GetEnvironmentVariable("HERON_MAF_MCP_URL") != null
            };
        });
        var pluginGate = new SemaphoreSlim(1, 1);
        app.MapPost("/api/plugins/{name}/{action}", async (string name, string action, CancellationToken token) =>
        {
            if (action is not ("enable" or "disable")) return Results.BadRequest();
            await pluginGate.WaitAsync(token);
            try
            {
                settings.Plugins.Enable(name, action == "enable");
                var next = new WebModels(settings, productAgents);
                await next.LoadAsync(token);
                models = next;
                return Results.NoContent();
            }
            finally { pluginGate.Release(); }
        });
        app.MapPost("/api/models", async (ModelSetup setup, CancellationToken token) =>
            new { id = await models.SaveAsync(setup, token) });
        app.MapGet("/api/history/{id}", (string id) => old.Read(id));
        // Both preview and import read the managed store by ID. Never accept a file, tool scope or history from the page.
        ManagedSession Automation(string id, HttpRequest request)
        {
            settings.Access(request.HttpContext).RequireHost();
            var source = TurnStore.Read<ManagedSession>(ManagedAgent.SessionFile(settings.State, id));
            if (source is not { Kind: "automation" } || source.ID != id)
                throw new KeyNotFoundException();
            return source with { Messages = source.Messages
                .Where(m => m.Role is "user" or "assistant" && !string.IsNullOrWhiteSpace(m.Text))
                .Select(m => new WebItem(m.Role, m.Text)).ToList() };
        }
        app.MapGet("/api/automation/{id:guid}", (string id, HttpRequest request) =>
        {
            var source = Automation(id, request);
            var model = models.Options.FirstOrDefault(m => m.Agent == null && !m.Gateway &&
                m.Provider.ID + "/" + m.Provider.Model == source.Model);
            var workspace = workspaces.List().FirstOrDefault(w => w.Path == source.Workspace);
            return new { rows = source.Messages, automation = new AutomationSource(id, TurnStore.Hash(source.Messages)),
                model = model?.ID, workspace = workspace?.ID };
        });
        var defaultPermission = ModelSettings.Register(app, routes, settings, OpenChat, () => models);
        DeepSeekAccount.Register(routes.Local, () => models);
        app.MapPost("/api/chats", (CreateChat input, HttpRequest request) =>
        {
            var access = settings.Access(request.HttpContext);
            var workspace = workspaces.List().FirstOrDefault(w => w.ID == input.Workspace) ??
                throw new ArgumentException(Tr("web.selectWorkspace"));
            var model = models.Get(input.Model);
            if (access.Remote && !model.RemoteAvailable(access)) throw new UnauthorizedAccessException();
            if (input.Orchestrate && (model.Agent?.Protocol == "ag-ui" || !settings.AllowAgentOrchestration))
                throw new InvalidOperationException(Tr("web.orchestrationUnavailable"));
            if (model.Agent != null && (input.History != null || input.Automation != null))
                throw new ArgumentException(Tr("web.externalHistory"));
            List<WebItem> seed;
            if (input.Automation is { } source)
            {
                if (input.History != null) throw new ArgumentException(Tr("web.singleHistory"));
                seed = Automation(source.SessionId, request).Messages;
                if (TurnStore.Hash(seed) != source.Version)
                    throw new InvalidOperationException(Tr("web.automationChanged"));
            }
            else seed = input.History == null ? [] : old.Load(input.History).Items;
            var scope = settings.ChatScope(model, workspace.Path);
            var id = Guid.NewGuid().ToString();
            var permission = ChatPermission.Create(input, model, access, defaultPermission);
            var doc = new ChatDocument(id, model.ID, workspace.Path, permission.ReadOnly, scope, seed, [])
                { Effort = string.IsNullOrWhiteSpace(input.Effort) ? null : input.Effort, Orchestrate = input.Orchestrate,
                    ConfirmedFullAccess = permission.Confirmed, DSHSource = input.History, LocalExternal = model.Agent?.Protocol == "ag-ui" };
            var chat = new WebChat(doc, settings, input.Preview && (input.Automation != null || input.History != null));
            chat.Save();
            chats[id] = chat;
            return chat.Summary();
        });
        var hasBalance = Quota.Register(app, settings, () => models, product);
        AgentConversations.Register(app, routes.Local, settings, () => models, workspaces, chats);
        CodexHost.Register(routes.Host, () => models, async token =>
        {
            await pluginGate.WaitAsync(token);
            try
            {
                var next = new WebModels(settings, productAgents);
                await next.LoadAsync(token);
                models = next;
            }
            finally { pluginGate.Release(); }
        });
        // Only the desktop control token can supply a task identity. Keep user batches intact.
        if (settings.Desktop != null)
            app.MapPost("/heron-ai-host/scheduled-turn", async (ScheduledPrompt input, HttpRequest request, CancellationToken token) =>
            {
                if (input.Permission is not ("read-only" or "workspace-write") ||
                    string.IsNullOrWhiteSpace(input.TaskID) || string.IsNullOrWhiteSpace(input.RunID) ||
                    string.IsNullOrWhiteSpace(input.Text) || input.Text.Length > 32000)
                    throw new ArgumentException(Tr("web.invalidAutomation"));
                var origin = new ScheduledTurn(input.TaskID, input.RunID);
                var turn = Guid.ParseExact(TurnStore.Hash(origin)[..32], "N").ToString();
                var id = input.SessionID ?? Guid.ParseExact(TurnStore.Hash(new { origin, kind = "chat" })[..32], "N").ToString();
                await models.DiscoverScheduledAsync(chats.TryGetValue(id, out var existing) ? existing.Document.Model : input.Model, token);
                lock (workspaces.Sync)
                {
                    if (!chats.TryGetValue(id, out var chat))
                    {
                        if (input.SessionID != null) return Results.NotFound();
                        var workspace = workspaces.List().FirstOrDefault(w => w.ID == input.Workspace)
                            ?? throw new ArgumentException(Tr("web.workspaceUnavailable"));
                        var model = models.Get(input.Model ?? "");
                        if (model.Agent?.Protocol == "ag-ui") throw new InvalidOperationException(Tr("web.unattendedUnavailable"));
                        var readOnly = input.Permission == "read-only";
                        var scope = settings.ChatScope(model, workspace.Path);
                        chat = new WebChat(new ChatDocument(id, model.ID, workspace.Path, readOnly, scope, [], [])
                            { Orchestrate = input.Orchestrate, CreatedByTaskID = input.TaskID }, settings);
                    }
                    lock (chat.Sync)
                    {
                        var doc = chat.Document;
                        if (doc.Deleted || doc.Archived || doc.ParentSessionId != null) return Results.NotFound();
                        var current = models.Get(doc.Model);
                        if (current.Agent?.Protocol == "ag-ui") throw new InvalidOperationException(Tr("web.unattendedUnavailable"));
                        if (!chat.Received(turn))
                        {
                            if (chat.Active || doc.Queue.Length != 0) return Results.Conflict(new { busy = true });
                            workspaces.Start(chat, new WebPrompt(turn, input.Text, Permission: input.Permission)
                                { Schedule = origin }, models, request);
                            chats[id] = chat;
                        }
                        return Results.Ok(new { sessionID = id, turnID = turn });
                    }
                }
            });
        app.MapPost("/api/chats/{id}/fork", (string id, ForkChat input, HttpContext context) =>
        {
            var source = OpenChat(id);
            ChatDocument child;
            lock (source.Sync)
            {
                var doc = source.Document;
                if (doc.Deleted) throw new KeyNotFoundException();
                if (doc.DSHSource != null) throw new InvalidOperationException(Tr("web.compactLegacy"));
                using var transcript = doc.Transcript.Open();
                var count = input.Turns ?? doc.Rounds.TakeWhile(r => r.Status != "running").Count();
                if (count < 0 || count > doc.Rounds.Count || (count == 0 && doc.Seed.Count == 0)
                    || doc.Rounds.Take(count).Any(r => r.Status == "running"))
                    return Results.Ok(new { unavailable = true });
                var model = models.Get(doc.Model);
                var permission = source.Permissions.Fork(model, settings.Access(context));
                var scope = settings.ChatScope(model, doc.Workspace);
                child = new(Guid.NewGuid().ToString(), doc.Model, doc.Workspace, permission.ReadOnly, scope,
                    [.. doc.Seed], [.. doc.Rounds.Take(count)])
                {
                    ForkSessions = doc.PrefixSessions(count, model.Provider.Model),
                    Attachments = doc.Rounds.Take(count).SelectMany(r => r.Items)
                        .Select(i => i.Role == "user" ? i.ID : i.Role == "tool" ? i.Image : null)
                        .Where(key => key != null && doc.Attachments.ContainsKey(key))
                        .Select(key => key!).Distinct().ToDictionary(key => key, key => doc.Attachments[key]),
                    Title = doc.Title, ForkRounds = count, Effort = doc.Effort, Fast = doc.Fast,
                    Orchestrate = doc.Orchestrate, ConfirmedFullAccess = permission.Confirmed,
                    LocalExternal = doc.LocalExternal, AgentOptions = doc.AgentOptions
                };
            }
            var chat = new WebChat(child, settings);
            chat.Save();
            chats[child.ID] = chat;
            return Results.Ok(chat.Summary());
        });
        app.MapPatch("/api/chats/{id}", (string id, EditChat edit) =>
            edit.Archived == true && workspaces.Fleets is { } directory
                ? directory.Archive(OpenChat(id), edit) : OpenChat(id).Edit(edit, remote: false));
        routes.Workspace.MapGet("/api/chats/{id}/commands", async (string id, bool? interactive, HttpContext ctx, CancellationToken token) =>
        {
            var doc = OpenChat(id).Document;
            ctx.Response.Headers.CacheControl = "no-store";
            if (doc.Model.Length == 0) return Array.Empty<object>();
            if (workspaces.ByPath(doc.Workspace) == null) throw new UnauthorizedAccessException();
            var agent = models.Get(doc.Model).Agent;
            return agent == null ? Array.Empty<object>() : await agent.ListCommandsAsync(doc.Workspace, token, interactive == true);
        });
        app.MapGet("/api/chats/{id}/images/{message}/{index:int}", (string id, string message, int index, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return OpenChat(id).Image(message, index);
        });
        // Resolve only for a viewed, untouched import. An explicit picker change advances
        // Updated, including on older builds. Never probe credentials during bulk import.
        async Task<WebChat> OpenForView(string id, HttpContext ctx)
        {
            var chat = OpenChat(id);
            var doc = chat.Document;
            if (doc.DSHSource != null && settings.Access(ctx).Host && !doc.Archived &&
                doc.Transcript.RoundCount == 0 && chat.Continuation is not { Deleted: false } &&
                transcripts.TryGetValue(id, out var entry) && doc.Updated == entry.Updated)
            {
                var suggestion = await models.HistoryCompactionModelAsync(hasBalance, ctx.RequestAborted);
                chat.SuggestHistoryModel(doc, suggestion);
            }
            return chat;
        }
        app.MapGet("/api/chats/{id}/events", async (string id, HttpContext ctx) =>
        {
            var chat = await OpenForView(id, ctx);
            await chat.StreamAsync(ctx, null);
        });
        // WebView's HTTP/1.1 connection pool must stay available for prompts and approvals.
        app.MapGet("/chat-stream/{id}", async (string id, HttpContext ctx) =>
        {
            var ws = ctx.WebSockets;
            if (!ws.IsWebSocketRequest || ws.WebSocketRequestedProtocols is not ["heron-chat", var key] ||
                !Same(key, secret)) throw new UnauthorizedAccessException();
            var chat = await OpenForView(id, ctx);
            using var socket = await ws.AcceptWebSocketAsync("heron-chat");
            await chat.FollowAsync(socket, ctx.RequestAborted);
        });
        if (!settings.GatewayOnly)
            routes.Workspace.MapGet("/file-stream/{id:guid}", async (string id, HttpContext ctx) =>
            {
                var ws = ctx.WebSockets;
                if (!ws.IsWebSocketRequest || ws.WebSocketRequestedProtocols is not ["heron-files", var key] ||
                    !Same(key, secret)) throw new UnauthorizedAccessException();
                if (!chats.TryGetValue(id, out var chat) || chat.Deleted) throw new KeyNotFoundException();
                await WorkspaceFiles.WatchAsync(ctx, workspaces, chat);
            });
        app.MapPost("/api/chats/{id}/compact", (string id, HttpRequest request, CancellationToken token) =>
            OpenChat(id).CompactAsync(models, request, token));
        app.MapPost("/api/chats/{id}/turns", async (string id, WebPrompt prompt, HttpRequest request, CancellationToken token) =>
        {
            var chat = OpenChat(id);
            var access = settings.Access(request.HttpContext);
            if (prompt.Origin != null || (prompt.FleetTargets != null || prompt.FleetGroup != null) && prompt.Mode == "steer" ||
                prompt.SeparateTurn && prompt.Mode is "compact" or "compact-history" or "open-history")
                return Results.BadRequest(new { error = Tr("fleet.invalidSelection") });
            // A managed model grant is issued for this exact turn ID and route.
            if (prompt.Mode == "compact")
            {
                access.RequireHost();
                if (!Guid.TryParseExact(prompt.ID, "D", out _)) return Results.BadRequest();
                return Results.Ok(await chat.CompactAsync(models, request, token, prompt.ID));
            }
            if (prompt.Mode == "steer" && prompt.SteerTurn is { } turn && access.Remote)
            {
                var item = access.Admit(prompt with { SteerTurn = null, Mode = null });
                if (!await chat.SteerRemoteAsync(turn, item, request, token))
                    workspaces.Start(chat, item, models, request, turn);
                return Results.Accepted(value: new { prompt.ID });
            }
            // Keep the same authenticated model route and request identity as an ordinary turn.
            if (prompt.Mode is "compact-history" or "open-history")
            {
                var child = await chat.ContinueHistoryAsync(prompt, old, models, workspaces, request,
                    created => chats[created.Document.ID] = created, token);
                return Results.Ok(new { child.Document.ID });
            }
            workspaces.Start(chat, prompt, models, request);
            return Results.Accepted(value: new { prompt.ID });
        });
        app.MapPost("/api/chats/{id}/turns/{turn}/approve", (string id, string turn, WebDecision decision, HttpRequest request) =>
            chats[id].Current(turn, request).Decide(decision.Challenge, decision.Allow) ? Results.NoContent() : Results.Conflict());
        app.MapPost("/api/chats/{id}/turns/{turn}/answer", (string id, string turn, QuestionReply reply, HttpRequest request) =>
            OpenChat(id).AnswerAsync(turn, reply, request, workspaces, models));
        app.MapPost("/api/chats/{id}/queue/{item}", async (string id, string item, QueueEdit edit, HttpRequest request) =>
        {
            var chat = OpenChat(id);
            var errorCode = edit.Kind == "send"
                ? workspaces.SendQueue(chat, item, models, request)
                : await chat.UpdateQueueAsync(item, edit, request, workspaces.Fleets);
            return new { errorCode };
        });
        app.MapPost("/api/chats/{id}/turns/{turn}/steer", async (string id, string turn, Steer input, HttpRequest request) =>
        {
            if (string.IsNullOrWhiteSpace(input.Target) || input.Text == null || input.Text.Length > 100_000 ||
                string.IsNullOrWhiteSpace(input.Text) && input.Files is not { Length: > 0 }) return Results.BadRequest();
            var chat = OpenChat(id);
            var access = settings.Access(request.HttpContext);
            var item = access.Admit(new WebPrompt((input.RequestId ?? Guid.NewGuid()).ToString("D"), input.Text, input.Files, input.Permission)
                { FleetRefs = input.FleetRefs });
            // DSH's foreground gesture becomes a follow-up only on a definite miss.
            // Bare protocol requests and targeted child messages never change turns.
            var fallback = input.QueueIfClosed && input.Target == "main" && input.RequestId != null && input.Permission != null;
            BrowserRun? run;
            lock (chat.Sync)
            {
                if (fallback && chat.Permissions.Effective(access) != input.Permission)
                    throw new InvalidOperationException(Tr("web.permissionChanged"));
                run = fallback && !chat.Active ? null : chat.Current(turn, request);
            }
            if (run == null || !await run.SteerAsync(input.Target, item))
            {
                if (!fallback) return Results.Conflict(new { error = "目标 Agent 当前无法接收插话，请改用排队发送。" });
                access.RequireHost();
                workspaces.Start(chat, item with { Mode = "queue" }, models, request, turn);
            }
            return Results.NoContent();
        });
        app.MapPost("/api/chats/{id}/turns/{turn}/interrupt", (string id, string turn, InterruptTool input, HttpRequest request) =>
        {
            var run = OpenChat(id).Current(turn, request);
            return new { accepted = run.Interrupt(input.CallId) };
        });
        app.MapPost("/api/chats/{id}/turns/{turn}/cancel", (string id, string turn, HttpRequest request) =>
        {
            var chat = OpenChat(id);
            lock (chat.Sync) chat.Current(turn, request).Lifetime.Cancel();
            return Results.NoContent();
        });
        await app.StartAsync(stopToken);
        await using var persistentMCP = settings.GatewayOnly ? null : new MCPHost.Persistent(
            () => settings.Servers(settings.Workspace), app.Lifetime.ApplicationStopping);
        settings.PersistentMCP = persistentMCP;
        var origin = new Uri(app.Urls.Single());
        product?.Started(origin.Port);
        var url = origin.AbsoluteUri + "?auth=" + secret;
        var ready = new { @event = "ready", port = origin.Port, url, runtime = "maf", pid = Environment.ProcessId,
            startupMs = watch.ElapsedMilliseconds, hmr = hmr?.Active == true };
        if (settings.ReadyFile != null) TurnStore.Write(settings.ReadyFile, ready);
        using var shutdown = stopToken.Register(app.Lifetime.StopApplication);
        Bridge.Send(ready);
        if (!headless) _ = Task.Run(async () =>
        {
            try
            {
                if ((settings.Desktop ?? settings.DesktopTools) is { } desktop)
                {
                    using var lifetime = new CancellationTokenSource();
                    await desktop.PumpAsync(lifetime);
                }
                else while (await Bridge.ReadAsync() != null) { }
            }
            finally { app.Lifetime.StopApplication(); }
        });
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = app.Lifetime.ApplicationStopping.Register(() => stop.TrySetResult());
        await stop.Task;
        await historyImport;
        await Task.WhenAll(chats.Values.Select(c => c.Stop()));
        await app.StopAsync(TimeSpan.FromSeconds(3));
    }
}
