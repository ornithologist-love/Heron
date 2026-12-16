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
                    if (WebHost.Remote(request.HttpContext) || !update.ConfirmFullAccess) throw new UnauthorizedAccessException();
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
                if (doc.Archived || chat.Active) throw new InvalidOperationException("请先停止当前回合或恢复已归档的会话。");
                var modelChanged = input.Model != null && input.Model != doc.Model;
                if (input.Model == null && input.Permission == null && input.Effort == null && input.Fast == null && input.Orchestrate == null)
                    throw new ArgumentException("请指定会话配置。");
                var model = models().Get(input.Model ?? doc.Model);
                if (WebHost.Remote(request.HttpContext) && !model.RemoteAvailable(request.HttpContext, settings))
                    throw new InvalidOperationException("此会话使用了仅本机可用的模型，请先切换到远程可用模型。");
                if (input.Orchestrate != null)
                {
                    if (model.Agent?.Protocol == "ag-ui" || !settings.AllowAgentOrchestration)
                        throw new InvalidOperationException("当前会话不支持切换编排模式。");
                }
                ChannelModel? previousModel = null;
                try { previousModel = models().Get(doc.Model); } catch (InvalidOperationException) { }
                var switchRoute = false;
                if (modelChanged && doc.Rounds.Count != 0)
                {
                    var bothNative = previousModel?.Agent == null && model.Agent == null && previousModel?.Gateway == model.Gateway;
                    var sameExternal = previousModel?.Agent != null && model.Agent != null &&
                        previousModel.Provider.ID == model.Provider.ID &&
                        previousModel.Agent.Protocol == model.Agent.Protocol &&
                        previousModel.Agent.Command == model.Agent.Command &&
                        (previousModel.Agent.Args ?? []).SequenceEqual(model.Agent.Args ?? []) &&
                        model.Agent.Protocol is "codex" or "acp";
                    switchRoute = !bothNative && !sameExternal;
                    if (switchRoute)
                    {
                        HostFeatures.Local(settings, request);
                        if (previousModel?.Gateway == true || model.Gateway ||
                            previousModel?.Agent?.Protocol == "ag-ui" || model.Agent?.Protocol == "ag-ui")
                            throw new InvalidOperationException("请在新会话中切换网关或 AG-UI。");
                        if (doc.Queue.Length != 0 || doc.NextStep.Length != 0)
                            throw new InvalidOperationException("请先处理待发送的消息。");
                    }
                }
                if (model.Agent != null && doc.Seed.Count != 0 && doc.Rounds.Count == 0)
                    throw new ArgumentException("外部 Agent 暂不支持导入历史。");
                if (input.Permission != null && model.Agent?.Protocol is "ag-ui")
                    throw new InvalidOperationException("外部 Agent 使用自己的权限策略。");
                var fullAllowed = AllowsFullAccess(model);
                var full = input.Permission == WebChat.FullAccess ||
                    (input.Permission == null && chat.Permission == WebChat.FullAccess && fullAllowed);
                var sharedFull = full && WebHost.SharedRemote(request.HttpContext);
                if ((full || chat.Permission == WebChat.FullAccess) && !sharedFull && !WebHost.PersonalRemote(request.HttpContext))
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
                var scope = switchRoute || (doc.Rounds.Count == 0 && (modelChanged || input.Permission != null))
                    ? settings.ChatScope(model, doc.Workspace)
                    : doc.Scope;
                var effort = input.Effort is "" ? null : input.Effort;
                var clearEffort = input.Effort == "" || (modelChanged && input.Effort == null);
                chat.Configure(model.ID, sharedFull ? doc.ReadOnly : readOnly, scope, full && !sharedFull, effort, input.Fast ?? (switchRoute ? false : null), clearEffort,
                    previousModel?.Provider.Model, previousModel?.ID, input.Orchestrate, switchRoute);
                if (input.Permission != null) chat.SetSharedTab(tab);
                if (input.Model != null || input.Effort != null)
                    models().SaveDefault(model.ID, clearEffort ? null : effort ?? chat.Document.Effort);
                return chat.Summary();
            }
        });

        object SessionOptionsReply(string session, string provider, string modelId)
        {
            var chat = openChat(session);
            var matched = models().Options.FirstOrDefault(m => m.Provider.ID == provider && m.Provider.Model == modelId);
            if (matched?.Agent?.FastServiceTier != null)
            {
                return new
                {
                    session, provider, model = modelId,
                    options = new object[] { new { id = "serviceTier", label = "Fast", kind = "toggle", @default = false, icon = "lightning" } },
                    values = new Dictionary<string, object> { ["serviceTier"] = chat.Document.Fast }
                };
            }
            return new { session, provider, model = modelId, options = Array.Empty<object>(), values = new Dictionary<string, object>() };
        }

        app.MapGet("/api/session-options", (string? session, string? provider, string? model) =>
        {
            if (string.IsNullOrWhiteSpace(session) || string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(model))
                return Results.BadRequest(new { error = "缺少会话或模型参数。" });
            try { return Results.Ok(SessionOptionsReply(session, provider, model)); }
            catch (KeyNotFoundException) { return Results.Ok(new { session, provider, model, options = Array.Empty<object>(), values = new Dictionary<string, object>() }); }
        });

        app.MapPost("/api/session-options", (SessionOptionUpdate input) =>
        {
            if (string.IsNullOrWhiteSpace(input.Session) || string.IsNullOrWhiteSpace(input.Provider) || string.IsNullOrWhiteSpace(input.Model))
                return Results.BadRequest(new { error = "缺少会话或模型参数。" });
            var chat = openChat(input.Session);
            lock (chat.Sync)
            {
                if (input.Option == "serviceTier" && input.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    var doc = chat.Document;
                    var full = chat.Permission == WebChat.FullAccess;
                    chat.Configure(doc.Model, doc.ReadOnly, doc.Scope, full, fast: input.Value.GetBoolean());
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
