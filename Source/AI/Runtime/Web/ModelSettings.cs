using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

internal sealed record ModelProbe(string Endpoint, string? Key);
internal sealed record ModelCredential(string? Key);
internal sealed record ChatConfiguration(string? Model = null, string? Permission = null, bool ConfirmFullAccess = false,
    string? Effort = null, bool? Fast = null, bool? Orchestrate = null);
internal sealed record SessionOptionUpdate(string Session, string Provider, string Model, string Option, JsonElement Value);

internal sealed record Preferences(int Revision, Dictionary<string, JsonElement> Values);
internal sealed record PreferenceChange(string Namespace, JsonElement Value, int Revision, bool ConfirmFullAccess = false);

internal static class ModelSettings
{
    private static readonly Dictionary<string, string[]> Fields = new()
    {
        ["locale"] = ["preference"],
        ["ui-theme"] = ["preference", "fontSize", "textFontFamily", "codeFontSize", "codeFontFamily",
            "terminalFontSize", "terminalFontFamily"],
        ["ui-chat"] = ["collapseTiming", "foldedReplies", "linkOpening", "performanceUsage", "transcriptView"],
        ["ui-conversation"] = ["busyEnter"],
        ["ui-settings"] = ["enabled"],
        ["ui-permission"] = ["fullAccessAcknowledged"],
        ["permission"] = ["defaultPreset"]
    };

    internal static bool AllowsFullAccess(ChannelModel model) =>
        !model.Gateway && model.Agent is null or { Protocol: "codex" or "acp" };

    internal static async Task<string[]> Discover(ModelProbe draft, CancellationToken token)
    {
        var url = ModelProvider.Server(draft.Endpoint);
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 2 * 1024 * 1024 };
        if (!string.IsNullOrWhiteSpace(draft.Key))
            http.DefaultRequestHeaders.Authorization = new("Bearer", draft.Key.Trim());
        try
        {
            using var doc = JsonDocument.Parse(await http.GetByteArrayAsync(url.AbsoluteUri.TrimEnd('/') + "/models", token));
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                return data.EnumerateArray().Where(m => m.ValueKind == JsonValueKind.Object && m.TryGetProperty("id", out var id)
                    && id.ValueKind == JsonValueKind.String && id.GetString() is { Length: > 0 and <= 180 })
                    .Take(2000).Select(m => m.GetProperty("id").GetString()!).Distinct().ToArray();
        }
        catch (Exception e) when (!token.IsCancellationRequested && e is HttpRequestException or OperationCanceledException or JsonException) { }
        throw new InvalidOperationException("获取模型列表失败，请检查地址和密钥，或手动填写模型 ID。");
    }

    public static Func<string?> Register(WebApplication app, WebSettings settings, Func<string, WebChat> openChat,
        Func<WebModels> models)
    {
        app.MapPost("/api/models/discover", async (HttpRequest request, ModelProbe draft, CancellationToken token) =>
        {
            HostFeatures.Local(settings, request);
            return (await Discover(draft, token)).Select(id => new { id });
        });
        app.MapPut("/api/channels/{provider}/credential", async (HttpRequest request, string provider, ModelCredential input, CancellationToken token) =>
        {
            HostFeatures.Local(settings, request);
            await models().ConfigureChannel(provider, input.Key, token);
            return Results.NoContent();
        });
        ProviderLogin.Register(app, settings, models);
        app.MapPut("/api/models/{id}/credential", async (HttpRequest request, string id, ModelCredential input, CancellationToken token) =>
        {
            HostFeatures.Local(settings, request);
            await models().CredentialAsync(id, input.Key ?? throw new ArgumentException("请填写凭据。"), token);
            return Results.NoContent();
        });
        app.MapDelete("/api/models/{id}/credential", async (HttpRequest request, string id, CancellationToken token) =>
        {
            HostFeatures.Local(settings, request);
            await models().CredentialAsync(id, null, token);
            return Results.NoContent();
        });
        var file = Path.Combine(settings.WebState, "preferences.json");
        var preferences = TurnStore.Read<Preferences>(file) ?? new Preferences(0, []);
        var gate = new object();
        app.MapGet("/api/preferences", () => { lock (gate) return preferences; });
        app.MapPost("/api/preferences", (PreferenceChange update, HttpRequest request) =>
        {
            if (!Fields.TryGetValue(update.Namespace, out var allowed) || update.Value.ValueKind != JsonValueKind.Object ||
                update.Value.GetRawText().Length > 8192 || update.Value.EnumerateObject().Any(field =>
                    !allowed.Contains(field.Name) || field.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object))
                throw new ArgumentException("无效的偏好设置。");
            if (update.Namespace == "permission" && update.Value.TryGetProperty("defaultPreset", out var preset))
            {
                if (preset.ValueKind != JsonValueKind.String || preset.GetString() is not ("read-only" or "workspace-write" or WebChat.FullAccess))
                    throw new ArgumentException("无效的权限设置。");
                if (preset.GetString() == WebChat.FullAccess)
                {
                    HostFeatures.Local(settings, request);
                    WorkspaceFiles.Local(request.HttpContext);
                    if (!update.ConfirmFullAccess) throw new UnauthorizedAccessException();
                }
            }
            lock (gate)
            {
                if (preferences.Revision != update.Revision)
                    throw new InvalidOperationException("偏好设置已更新，请刷新后重试。");
                var next = new Preferences(preferences.Revision + 1,
                    new(preferences.Values) { [update.Namespace] = update.Value.Clone() });
                TurnStore.Write(file, next);
                return preferences = next;
            }
        });
        app.MapPost("/api/chats/{id}/configuration", (string id, ChatConfiguration input, HttpRequest request) =>
        {
            var chat = openChat(id);
            lock (chat.Sync)
            {
                var doc = chat.Document;
                if (doc.Archived) throw new InvalidOperationException("请先恢复已归档的会话。");
                if (chat.Active)
                {
                    chat.ValidateControl(request);
                    if (input.Permission != null)
                        throw new InvalidOperationException("请在当前回合结束后切换权限。");
                }
                var modelChanged = input.Model != null && input.Model != doc.Model;
                if (input.Model == null && input.Permission == null && input.Effort == null && input.Fast == null && input.Orchestrate == null)
                    throw new ArgumentException("请指定会话配置。");
                var directory = models();
                var model = directory.Get(input.Model ?? doc.Model);
                var previousModel = model;
                if (modelChanged && !doc.Blank && doc.DSHSource == null && !(doc.Rounds.Count == 0 && doc.Model.Length == 0))
                {
                    previousModel = directory.Get(doc.Model);
                    if (previousModel.Executor != model.Executor)
                        throw new InvalidOperationException("已有会话不能更换执行器，请新建会话。");
                }
                if (WebHost.Remote(request.HttpContext) && !model.RemoteAvailable(request.HttpContext, settings))
                    throw new InvalidOperationException("此会话使用了仅本机可用的模型，请先切换到远程可用模型。");
                if (input.Orchestrate != null)
                {
                    if (model.Agent?.Protocol == "ag-ui" || !settings.AllowAgentOrchestration)
                        throw new InvalidOperationException("当前会话不支持切换编排模式。");
                }
                if (model.Agent != null && (doc.DSHSource != null || doc.Seed.Count != 0 && doc.Rounds.Count == 0))
                    throw new ArgumentException("外部 Agent 暂不支持导入历史。");
                if (input.Permission != null && model.Agent?.Protocol is "ag-ui")
                    throw new InvalidOperationException("外部 Agent 使用自己的权限策略。");
                var fullAllowed = AllowsFullAccess(model) || (model.Gateway && model.Agent == null &&
                    !settings.GatewayOnly && WebHost.CanAccessFullChat(request.HttpContext));
                var full = input.Permission == WebChat.FullAccess ||
                    (input.Permission == null && chat.Permission == WebChat.FullAccess && fullAllowed);
                var sharedFull = full && WebHost.SharedRemote(request.HttpContext) && !WebHost.InteractiveRemote(request.HttpContext) && chat.Permission != WebChat.FullAccess;
                if (chat.Active && chat.Permission == WebChat.FullAccess && (!full || sharedFull))
                    throw new InvalidOperationException("目标模型不支持保留本轮完全权限，请在本轮结束后切换。");
                if ((full || chat.Permission == WebChat.FullAccess) && !sharedFull && !WebHost.CanAccessFullChat(request.HttpContext))
                    HostFeatures.Local(settings, request);
                if (input.Permission == WebChat.FullAccess && (!input.ConfirmFullAccess || !fullAllowed))
                    throw new UnauthorizedAccessException();
                Guid? tab = sharedFull ? WebChat.SharedTab(request) : null;
                // Keep the fallback read-only for unattended runs and forks.
                var readOnly = input.Permission switch
                {
                    null => doc.ReadOnly,
                    "workspace-write" => false,
                    "read-only" or WebChat.FullAccess => true,
                    _ => throw new ArgumentException("无效的工作区权限。")
                };
                var scope = doc.MigratedScope ?? doc.Scope;
                if (doc.Rounds.Count == 0 && (modelChanged || input.Permission != null))
                    scope = settings.ChatScope(model, doc.Workspace);
                else if (modelChanged && previousModel.Gateway != model.Gateway)
                {
                    settings.ValidateChatScope(doc, previousModel);
                    scope = settings.ChatScope(model, doc.Workspace);
                }
                var effort = input.Effort is "" ? null : input.Effort;
                var clearEffort = input.Effort == "" || (modelChanged && input.Effort == null);
                chat.Configure(model.ID, sharedFull ? doc.ReadOnly : readOnly, scope, full && !sharedFull, effort, input.Fast, clearEffort,
                    previousModel.Provider.Model, previousModel.ID, input.Orchestrate, model.Agent?.Protocol == "ag-ui");
                if (input.Permission != null) chat.SetSharedTab(tab);
                if (doc.DSHSource == null && (input.Model != null || input.Effort != null) &&
                    !(model.Agent != null && WebHost.Remote(request.HttpContext)))
                    directory.SaveDefault(model.ID, clearEffort ? null : effort ?? chat.Document.Effort);
                return chat.Summary();
            }
        });

        object SessionOptionsReply(string session, string provider, string modelId)
        {
            var chat = openChat(session);
            var document = chat.Document;
            var matched = models().Options.FirstOrDefault(m => m.ID == document.Model && m.Provider.ID == provider && m.Provider.Model == modelId);
            if (matched is { Agent.Adapter.Options: { } options })
            {
                var saved = document.AgentOptions;
                var values = options.ToDictionary(o => o.ID, o => saved?.TryGetValue(o.ID, out var value) == true &&
                    o.Accepts(value) ? value : o.Default);
                return new { session, provider, model = modelId, options, values };
            }
            if (matched?.Agent?.FastServiceTier != null)
            {
                return new
                {
                    session, provider, model = modelId,
                    options = new object[] { new { id = "serviceTier", label = "Fast", kind = "toggle", @default = false, icon = "lightning" } },
                    values = new Dictionary<string, object> { ["serviceTier"] = document.Fast }
                };
            }
            return new { session, provider, model = modelId, options = Array.Empty<object>(), values = new Dictionary<string, object>() };
        }

        app.MapGet("/api/session-options", (string? session, string? provider, string? model, HttpRequest request) =>
        {
            HostFeatures.Local(settings, request);
            WorkspaceFiles.Local(request.HttpContext);
            if (string.IsNullOrWhiteSpace(session) || string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(model))
                return Results.BadRequest(new { error = "缺少会话或模型参数。" });
            try { return Results.Ok(SessionOptionsReply(session, provider, model)); }
            catch (KeyNotFoundException) { return Results.Ok(new { session, provider, model, options = Array.Empty<object>(), values = new Dictionary<string, object>() }); }
        });

        app.MapPost("/api/session-options", (SessionOptionUpdate input, HttpRequest request) =>
        {
            HostFeatures.Local(settings, request);
            WorkspaceFiles.Local(request.HttpContext);
            if (string.IsNullOrWhiteSpace(input.Session) || string.IsNullOrWhiteSpace(input.Provider) || string.IsNullOrWhiteSpace(input.Model))
                return Results.BadRequest(new { error = "缺少会话或模型参数。" });
            var chat = openChat(input.Session);
            lock (chat.Sync)
            {
                var doc = chat.Document;
                var model = models().Get(doc.Model);
                if (input.Provider != model.Provider.ID || input.Model != model.Provider.Model)
                    throw new InvalidOperationException("会话模型已变更，请刷新后重试。");
                if (model.Agent?.Adapter != null)
                {
                    var option = model.Agent.Adapter.Options?.FirstOrDefault(o => o.ID == input.Option);
                    if (option == null || !option.Accepts(input.Value)) throw new ArgumentException("无效的会话选项。");
                    chat.SetAgentOption(option.ID, input.Value);
                }
                else if (model.Agent?.FastServiceTier != null && input.Option == "serviceTier" &&
                    input.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    var full = chat.Permission == WebChat.FullAccess;
                    chat.Configure(doc.Model, doc.ReadOnly, doc.MigratedScope ?? doc.Scope, full, fast: input.Value.GetBoolean());
                }
            }
            return Results.Ok(SessionOptionsReply(input.Session, input.Provider, input.Model));
        });
        return () =>
        {
            lock (gate)
                return preferences.Values.TryGetValue("permission", out var value) &&
                    value.ValueKind == JsonValueKind.Object && value.TryGetProperty("defaultPreset", out var preset) &&
                    preset.ValueKind == JsonValueKind.String ? preset.GetString() : null;
        };
    }
}
