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

    public static Func<string?> Register(WebApplication app, WebRoutes routes, WebSettings settings, Func<string, WebChat> openChat,
        Func<WebModels> models)
    {
        routes.Host.MapPost("/api/models/discover", async (ModelProbe draft, CancellationToken token) =>
        {
            return (await Discover(draft, token)).Select(id => new { id });
        });
        routes.Host.MapPut("/api/channels/{provider}/credential", async (string provider, ModelCredential input, CancellationToken token) =>
        {
            await models().ConfigureChannel(provider, input.Key, token);
            return Results.NoContent();
        });
        ProviderLogin.Register(routes.Host, models);
        routes.Host.MapPut("/api/models/{id}/credential", async (string id, ModelCredential input, CancellationToken token) =>
        {
            await models().CredentialAsync(id, input.Key ?? throw new ArgumentException("请填写凭据。"), token);
            return Results.NoContent();
        });
        routes.Host.MapDelete("/api/models/{id}/credential", async (string id, CancellationToken token) =>
        {
            await models().CredentialAsync(id, null, token);
            return Results.NoContent();
        });
        var file = Path.Combine(settings.WebState, "preferences.json");
        var preferences = TurnStore.Read<Preferences>(file) ?? new Preferences(0, []);
        // Normalize saved theme IDs once for both the native settings page and WebUI.
        if (preferences.Values.TryGetValue("ui-theme", out var appearance) && appearance.ValueKind == JsonValueKind.Object &&
            appearance.TryGetProperty("preference", out var mode) && mode.ValueKind == JsonValueKind.String &&
            mode.GetString() is "heron-ai-warm-jade" or "heron-ai-ink-jade")
        {
            var fields = appearance.Deserialize<Dictionary<string, JsonElement>>()!;
            fields["preference"] = JsonSerializer.SerializeToElement(mode.GetString() == "heron-ai-ink-jade" ? "dark" : "light");
            preferences.Values["ui-theme"] = JsonSerializer.SerializeToElement(fields);
        }
        var gate = new object();
        bool English()
        {
            lock (gate)
                return preferences.Values.TryGetValue("locale", out var locale) && locale.ValueKind == JsonValueKind.Object &&
                    locale.TryGetProperty("preference", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() == "en";
        }

        app.Use(async (context, next) =>
        {
            var previous = L10n.UsesEnglish.Value;
            L10n.UsesEnglish.Value = English;
            try { await next(context); }
            finally { L10n.UsesEnglish.Value = previous; }
        });

        app.MapGet("/api/preferences", () => { lock (gate) return preferences; });
        app.MapPost("/api/preferences", (PreferenceChange update, HttpRequest request) =>
        {
            if (!Fields.TryGetValue(update.Namespace, out var allowed) || update.Value.ValueKind != JsonValueKind.Object ||
                update.Value.GetRawText().Length > 8192 || update.Value.EnumerateObject().Any(field =>
                    !allowed.Contains(field.Name) || field.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object))
                throw new ArgumentException("无效的偏好设置。");
            if (update.Namespace == "permission" && update.Value.TryGetProperty("defaultPreset", out var preset))
            {
                if (preset.ValueKind != JsonValueKind.String || preset.GetString() is not ("read-only" or "workspace-write" or ChatPermission.FullAccess))
                    throw new ArgumentException("无效的权限设置。");
                if (preset.GetString() == ChatPermission.FullAccess)
                {
                    settings.Access(request.HttpContext).RequireWorkspace();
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
            var access = settings.Access(request.HttpContext);
            var chat = openChat(id);
            lock (chat.Sync)
            {
                var doc = chat.Document;
                if (doc.Archived) throw new InvalidOperationException("请先恢复已归档的会话。");
                if (chat.Active) chat.ValidateControl(access);
                var modelChanged = input.Model != null && input.Model != doc.Model;
                if (input.Model == null && input.Permission == null && input.Effort == null && input.Fast == null && input.Orchestrate == null)
                    throw new ArgumentException("请指定会话配置。");
                var directory = models();
                var model = directory.Get(input.Model ?? doc.Model);
                var previousModel = model;
                if (modelChanged && !doc.Blank && doc.DSHSource == null && !(doc.Transcript.RoundCount == 0 && doc.Model.Length == 0))
                {
                    previousModel = directory.Get(doc.Model);
                    if (previousModel.Executor != model.Executor)
                        throw new InvalidOperationException("已有会话不能更换执行器，请新建会话。");
                }
                if (access.Remote && !model.RemoteAvailable(access))
                    throw new InvalidOperationException("此会话使用了仅本机可用的模型，请先切换到远程可用模型。");
                if (input.Orchestrate != null)
                {
                    if (model.Agent?.Protocol == "ag-ui" || !settings.AllowAgentOrchestration)
                        throw new InvalidOperationException("当前会话不支持切换编排模式。");
                }
                if (model.Agent != null && (doc.DSHSource != null || doc.Transcript.HasSeed && doc.Transcript.RoundCount == 0 &&
                    !(model.Agent.Protocol == "codex" && doc.ExternalSession != null)))
                    throw new ArgumentException("外部 Agent 暂不支持导入历史。");
                var permission = chat.Permissions.Change(input, model, access, chat.Active);
                var scope = doc.MigratedScope ?? doc.Scope;
                if (doc.Transcript.RoundCount == 0 && (modelChanged || input.Permission != null))
                    scope = settings.ChatScope(model, doc.Workspace);
                else if (modelChanged && previousModel.Gateway != model.Gateway)
                {
                    settings.ValidateChatScope(doc, previousModel);
                    scope = settings.ChatScope(model, doc.Workspace);
                }
                var effort = input.Effort is "" ? null : input.Effort;
                var clearEffort = input.Effort == "" || (modelChanged && input.Effort == null);
                chat.Configure(model.ID, permission, scope, effort, input.Fast, clearEffort,
                    previousModel.Provider.Model, previousModel.ID, input.Orchestrate, model.Agent?.Protocol == "ag-ui");
                if (doc.DSHSource == null && (input.Model != null || input.Effort != null) &&
                    !(model.Agent != null && access.Remote))
                    directory.SaveDefault(model.ID, clearEffort ? null : effort ?? chat.Document.Effort);
                return chat.Summary();
            }
        });

        object SessionOptionsReply(WebChat chat, string provider, string modelId)
        {
            var session = chat.Document.ID;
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

        routes.Workspace.MapGet("/api/session-options", (string? session, string? provider, string? model) =>
        {
            if (string.IsNullOrWhiteSpace(session) || string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(model))
                return Results.BadRequest(new { error = "缺少会话或模型参数。" });
            try { return Results.Ok(SessionOptionsReply(openChat(session), provider, model)); }
            catch (KeyNotFoundException) { return Results.Ok(new { session, provider, model, options = Array.Empty<object>(), values = new Dictionary<string, object>() }); }
        });

        routes.Workspace.MapPost("/api/session-options", (SessionOptionUpdate input) =>
        {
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
                    chat.Configure(doc.Model, chat.Permissions, doc.MigratedScope ?? doc.Scope, fast: input.Value.GetBoolean());
                }
            }
            return Results.Ok(SessionOptionsReply(chat, input.Provider, input.Model));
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
