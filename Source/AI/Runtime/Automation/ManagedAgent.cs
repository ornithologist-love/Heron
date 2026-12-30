using System.Text;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

internal sealed record ManagedModel(string Value, string Label);
internal sealed record ManagedSession(string ID, string Workspace, string Scope, string Model, List<WebItem> Messages, string Kind)
{
    public long Updated { get; init; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public string? ExternalSession { get; init; }
}

// Both ACP and request.json own their transport. The model loop, approval gate, journal,
// session, and graph are the same objects used by Web.
internal sealed class ManagedAgent(WebSettings settings, ChannelModel selected, ManagedModel[] models,
    string access, string[]? skills, MCPServer[] servers, bool restricted, bool synthesisOnly, string? instructions,
    ModelConnection? connection = null, string kind = "automation")
{
    public string Provider => selected.Provider.ID;
    public string Model => Provider + "/" + RouteName(selected);
    public ManagedModel[] Models => models;
    public string Workspace => settings.Workspace;
    public string Scope => TurnStore.Hash(new { kind, profile = settings.Scope(selected, Workspace, access == "none", servers, includeLogins: true),
        access, skills, restricted, synthesisOnly, instructions });

    public static async Task<ManagedAgent> FromSettingsAsync(WebSettings config, string? provider, string? model, string access,
        string[]? skills, string[]? mcp, bool restricted, bool synthesisOnly, string? systemPrompt, CancellationToken token, string kind = "automation")
    {
        if (!config.IsWorkspace(config.Workspace) || config.GatewayOnly) throw new UnauthorizedAccessException();
        var catalog = new WebModels(config);
        await catalog.LoadAsync(token);
        if (model?.IndexOf('/') is >= 0)
        {
            var route = model.Split('/', 2);
            if (!string.IsNullOrEmpty(provider) && provider != route[0]) throw new ArgumentException("Model channel mismatch.");
            (provider, model) = (route[0], route[1]);
        }
        var selected = Select(catalog, provider, model, agents: false);
        if (selected == null && !string.IsNullOrEmpty(model))
        {
            catalog.Discover();
            selected = Select(catalog, provider, model, agents: true);
            if (selected == null)
            {
                await catalog.WaitForDiscoveryAsync(token);
                selected = Select(catalog, provider, model, agents: true);
            }
        }
        if (selected == null) throw new InvalidOperationException("No configured model.");
        var listed = Listed(catalog, selected);
        var models = listed.Select(c => new ManagedModel(c.Provider.ID + "/" + RouteName(c), RouteName(c))).ToArray();
        var servers = config.Servers(config.Workspace).Where(s => mcp == null || mcp.Contains(s.ServerName)).ToArray();
        return new(config, selected, models, access, skills, servers, restricted, synthesisOnly, systemPrompt, kind: kind);
    }

    private static ChannelModel? Select(WebModels catalog, string? provider, string? model, bool agents)
    {
        var options = catalog.Options.Where(c => !c.Gateway &&
            (string.IsNullOrEmpty(provider) || c.Provider.ID == provider)).ToArray();
        var llm = options.Where(c => c.Agent == null).ToArray();
        if (string.IsNullOrEmpty(model)) return llm.FirstOrDefault();
        return Match(llm, model) ?? (agents ? Match(options.Where(IsLocalAgent).ToArray(), model) : null);
    }

    private static ChannelModel[] Listed(WebModels catalog, ChannelModel selected) =>
        catalog.Options.Where(c => !c.Gateway && c.Provider.ID == selected.Provider.ID &&
            (selected.Agent == null ? c.Agent == null : IsLocalAgent(c))).ToArray();

    private static bool IsLocalAgent(ChannelModel candidate) =>
        candidate.Agent is { Protocol: "acp" or "codex" };

    private static ChannelModel? Match(ChannelModel[] candidates, string model)
    {
        var exact = candidates.Where(c => Names(c).Contains(model, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (exact.Length > 1) throw new InvalidOperationException("No configured model.");
        return exact.Length == 1 ? exact[0] : null;
    }

    private static string RouteName(ChannelModel candidate) =>
        candidate.Agent == null ? candidate.Provider.Model
        : candidate.ModelName ?? candidate.Agent.DisplayLabel ?? candidate.Agent.Model ?? candidate.Provider.Model;

    private static IEnumerable<string> Names(ChannelModel candidate)
    {
        yield return candidate.Provider.Model;
        yield return RouteName(candidate);
        if (candidate.Agent?.Model is { Length: > 0 } native) yield return native;
        if (candidate.Agent?.DisplayLabel is { Length: > 0 } label) yield return label;
        if (candidate.ModelName is { Length: > 0 } name) yield return name;
        if (candidate.Agent?.DisplayName is { Length: > 0 } display) yield return display;
    }

    public async Task<string[]> CheckAsync(string[] names, CancellationToken token)
    {
        if (names.Length == 0) return [];
        await using var probe = new MCPHost();
        await probe.ConnectAsync(servers.Where(s => names.Contains(s.ServerName)).Select(s => s with { FailOnStartupError = false }).ToArray(), token);
        return names.Except(probe.Available)
            .Select(name => probe.Issue(name) is { } issue ? $"{name}（{issue}）" : name).ToArray();
    }

#pragma warning disable MAAI001
    private async Task<AgentSkillFrontmatter[]> ReadSkillsAsync(CancellationToken token)
    {
        if (selected.Agent != null || settings.SkillRoots.Length == 0 || skills is { Length: 0 }) return [];
        using var source = RuntimeTools.Skills(settings.SkillRoots, skills);
        // Source discovery needs an agent context, never a model request or a provider credential.
        using var local = new ModelClient(new Bridge(), selected.Provider.Model, true);
        var context = new AgentSkillsSourceContext(new ChatClientAgent(local), null);
        return (await source.GetSkillsAsync(context, token)).Select(s => s.Frontmatter).ToArray();
    }
#pragma warning restore MAAI001

    public async Task<object> CapabilitiesAsync(CancellationToken token)
    {
        var available = await ReadSkillsAsync(token);
        await using var probe = new MCPHost();
        await probe.ConnectAsync(servers.Select(s => s with { FailOnStartupError = false }).ToArray(), token);
        return new
        {
            protocol = 1, provider = Provider, models = Models.Where(m => m.Value.StartsWith(Provider + "/", StringComparison.Ordinal)),
            defaultModel = Model, credentialConfigured = connection != null || selected.Login?.SignedIn == true || selected.Agent != null || selected.Provider.Endpoint.IsLoopback || !string.IsNullOrEmpty(selected.Provider.Key()),
            skills = available.Select(s => new { s.Name, s.Description }),
            mcp = servers.Select(s => new { name = s.ServerName, status = probe.Available.Contains(s.ServerName) ? "connected" : "unavailable" }),
            tools = (synthesisOnly ? Enumerable.Empty<AITool>() : probe.Catalog).OfType<AIFunction>()
                .Select(t => new { t.Name, t.Description, parameters = t.JsonSchema }),
            customTools = Array.Empty<object>()
        };
    }

    internal static string SessionFile(string state, string sessionID)
    {
        if (!Guid.TryParseExact(sessionID, "D", out _)) throw new ArgumentException("Invalid session ID.");
        return Path.Combine(state, "managed", sessionID + ".json");
    }
    public ManagedSession Open(string id, bool resume)
    {
        var file = SessionFile(settings.State, id);
        var saved = TurnStore.Read<ManagedSession>(file);
        if (resume && (saved == null || saved.Kind != kind || saved.Scope != Scope || saved.Workspace != Workspace || saved.Model != Model))
            throw new InvalidOperationException("Session or granted tool scope is unavailable.");
        if (resume) return saved!;
        if (saved != null) throw new InvalidOperationException("Duplicate session.");
        var result = new ManagedSession(id, Workspace, Scope, Model, [], kind);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        TurnStore.Write(file, result);
        return result;
    }

    public async Task<string> RunAsync(string sessionID, bool resume, string turnID, string prompt,
        Func<FunctionCallContent, CancellationToken, Task<bool>> approve, CancellationToken token,
        Action<string>? delta = null, Action<string,string,string,string?,string?>? progress = null, Upload[]? files = null,
        Action<object>? events = null, string? thoughtLevel = null)
    {
        if (!synthesisOnly && skills is { Length: > 0 } &&
            skills.Except((await ReadSkillsAsync(token)).Select(s => s.Name)).Any())
            throw new InvalidOperationException("Requested skill unavailable.");
        var session = Open(sessionID, resume);
        if (selected.Agent is { } peer)
            return await RunExternalAsync(session, resume, prompt, approve, token, delta, progress, files, events, thoughtLevel, peer);

        var provider = selected.Provider;
        var (window, output) = provider.Limits();
        var orchestrate = !synthesisOnly && !restricted && settings.AllowAgentOrchestration;
        var workspace = access == "none" || restricted || synthesisOnly ? null : Workspace;
        var config = new Headless(provider, settings.State, sessionID, turnID, true, workspace != null, access == "none",
            workspace, null, synthesisOnly ? [] : servers, window, output)
        {
            ReasoningEffort = thoughtLevel,
            UnattendedChildren = kind == "automation", NoTools = synthesisOnly, Restricted = restricted || access == "none", PluginRoles = settings.Plugins.RoleFiles, ExtraSkills = settings.SkillRoots, SelectedSkills = skills
        };
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var store = new TurnStore(settings.State, Scope, provider.Model, sessionID, turnID,
            new { prompt, files, orchestrate, window, output });
        if (session.Messages.Count != 0 && store.Previous.Session == null)
            throw new InvalidOperationException("Missing previous MAF session.");
        using var budget = RunBudget.FromEnvironment(lifetime, store);
        using var hosted = connection == null && (selected.Identity != null || selected.Login?.SignedIn == true) ? selected.Local() : null;
        if (events != null)
            budget.Charged = (agentId, role, tokens, total, estimated) =>
                events(new { kind = "usage", agentId, role, tokens, total, estimated });
        var channel = new Channel(provider, connection ?? hosted, approve, delta, progress, instructions, files, events);
        var runtime = new TurnRuntime(config, null, new Bridge(), provider.Model, [], store, budget, channel);
        var answer = await TurnEngine.RunAsync(runtime, store, settings.State, prompt, orchestrate, lifetime.Token);
        session.Messages.Add(new("user", prompt));
        session.Messages.Add(new("assistant", answer.Answer));
        TurnStore.Write(SessionFile(settings.State, sessionID), session with { Updated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        return answer.Answer;
    }

    private async Task<string> RunExternalAsync(ManagedSession session, bool resume, string prompt,
        Func<FunctionCallContent, CancellationToken, Task<bool>> approve, CancellationToken token,
        Action<string>? delta, Action<string,string,string,string?,string?>? progress, Upload[]? files,
        Action<object>? events, string? thoughtLevel, ExternalAgent peer)
    {
        if (resume && string.IsNullOrWhiteSpace(session.ExternalSession))
            throw new InvalidOperationException("Session or granted tool scope is unavailable.");
        var permission = access == "none" || restricted || synthesisOnly ? "read-only"
            : access == "full" ? ChatPermission.FullAccess : "workspace-write";
        var answer = new StringBuilder();
        var channel = new Channel(selected.Provider, null, approve, text =>
        {
            answer.Append(text);
            delta?.Invoke(text);
        }, progress, instructions, files, events);
        var resumeID = resume ? session.ExternalSession : null;
        await peer.RunAsync(Workspace, resumeID, prompt, channel, token, permission, _ => { },
            id =>
            {
                session = session with { ExternalSession = id, Updated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
                TurnStore.Write(SessionFile(settings.State, session.ID), session);
            }, thoughtLevel, files: files, context: instructions);
        var text = answer.ToString();
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException(TurnStore.EmptyReply);
        session.Messages.Add(new("user", prompt));
        session.Messages.Add(new("assistant", text));
        TurnStore.Write(SessionFile(settings.State, session.ID), session with { Updated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        return text;
    }

    private sealed class Channel(ModelProvider provider, ModelConnection? connection, Func<FunctionCallContent,CancellationToken,Task<bool>> approve,
        Action<string>? delta, Action<string,string,string,string?,string?>? progress, string? instructions, Upload[]? files, Action<object>? events) : ITurnChannel
    {
        public string Instructions => instructions == null ? "" : instructions + "\n";
        public IChatClient CreateClient(string? model) => connection?.CreateClient(model) ??
            (provider with { Model = model ?? provider.Model }).CreateClient();
        public ChatMessage[] Input(string text, bool first)
        {
            var message = new ChatMessage(ChatRole.User, text);
            foreach (var file in BrowserRun.Files(files)) message.Contents.Add(file);
            return [message];
        }
        public void ToolCall(string agentId, string role, FunctionCallContent call) =>
            events?.Invoke(new { kind = "tool", agentId, role, id = call.CallId, title = call.Name, status = "requested" });
        public void Text(string text) => delta?.Invoke(text);
        public void Activity(string id, string title, string status, string? parent = null, string? detail = null, AppliedPatch? patch = null)
        {
            progress?.Invoke(id, title, status, parent, detail);
            events?.Invoke(new { kind = "activity", id, title, status, parent });
        }
        public Task<bool> ApproveAsync(FunctionCallContent call, TargetAgent? child, CancellationToken token) =>
            approve(child == null ? call : new FunctionCallContent($"{child.ID}/{call.CallId}",
                $"{child.Name} ({child.ID[..8]}) · {call.Name}", call.Arguments), token);
    }
}
