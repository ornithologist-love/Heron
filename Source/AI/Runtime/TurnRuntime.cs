using System.Text;
using System.Text.Json;
using Heron.AI.Workflow;
using Heron.Pregel;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

internal sealed class TurnRuntime(Headless? direct, WebTurn? web, Bridge bridge, string model, HostTool[] native,
    TurnStore store, RunBudget budget, ITurnChannel? browser = null)
{
    // All sibling workflows in this session turn share one Pregel resource pool.
    private readonly PregelLocalResourceCoordinator _roleResources = new();
    private readonly AgentCatalog _catalog = new(direct, AgentGraphRegistry.Snapshot());
    private readonly CommandHooks? _hooks = CommandHooks.Load(direct, store);
    private static readonly AsyncLocal<FunctionCallContent?> ExternalCall = new();
    private static FunctionCallContent? CurrentCall => ExternalCall.Value ?? FunctionInvokingChatClient.CurrentContext?.CallContent;
    private JsonElement? _session;
    private LiveInput? _input;
    private readonly MCPHost _mcp = new();
    private string ChildID(string scope) => TurnStore.Hash(new { store.ID, scope });
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ChildSession> _continuations = new();
    public bool Executed { get; private set; }

    public void Emit(string text)
    {
        if (browser != null) browser.Text(text);
        else if (direct == null) Bridge.Send(new { kind = "text", text });
        else Console.Write(text);
    }

    public async ValueTask Execute(PregelNodeContext context, string prompt, bool orchestrate, CancellationToken token)
    {
        store.EnsureReplayable();
        if (_hooks != null)
        {
            if (store.Previous.Session == null) await _hooks.Emit("SessionStart", token, source: "startup");
            if (!await _hooks.Emit("UserPromptSubmit", token, prompt: prompt))
                throw new InvalidOperationException("Prompt denied by UserPromptSubmit hook.");
        }
        Executed = true;
        if (direct?.Interactive == true) _input = new LiveInput(store, token, browser);
        await using var connections = _mcp;
        var external = browser as BrowserRun;
        if (external?.External != true && direct?.NoTools != true && (direct?.MCP ?? web?.Servers) is { Length: > 0 } servers)
            await connections.ConnectAsync(servers, token);
        var owner = store.Previous.Owner;
        var instructions = $"You are {owner}. {_catalog.Roles[owner].Instructions} Use only the tools provided for this turn. ";
        if (browser != null) instructions += browser.Instructions;
        var roster = _catalog.Roles.Keys.Where(name => name != "manager" || owner != name)
            .Where(name => external?.External != true || _catalog.Roles[name] is { AllowedTools: null, Model: null })
            .ToDictionary(name => name, _ => (AgentHandler)Speak);
        if (orchestrate && _catalog.IsHost(owner) && direct is { NoTools: false, Restricted: false, ReadOnly: false })
        {
            foreach (var graph in _catalog.Graphs.Values)
            {
                var handler = graph.Bind(context);
                roster.Add(graph.Name, async (turn, stop) =>
                {
                    var id = ChildID(turn.Context.InvocationId.Value);
                    var parent = CurrentCall?.CallId;
                    browser?.Activity(id, graph.Name, "running", parent);
                    try
                    {
                        var result = await handler(turn, stop);
                        browser?.Activity(id, graph.Name, "completed", parent);
                        return result;
                    }
                    catch (PregelException e) when (e.Code == "node_exception" && !stop.IsCancellationRequested)
                    {
                        browser?.Activity(id, graph.Name, "failed", parent);
                        throw new AgentTaskException("graph_failed", "Delegated graph node failed.");
                    }
                    catch { browser?.Activity(id, graph.Name, stop.IsCancellationRequested ? "interrupted" : "failed", parent); throw; }
                });
                instructions += $" Delegate to {graph.Name} via Spawn or Fanout only: {graph.Description}. ";
            }
        }
        string answer;
        await using (var tools = new AgentWorkflowTools(context, owner, roster,
            () => CurrentCall!.CallId,
            () => { if (FunctionInvokingChatClient.CurrentContext is { } ctx) ctx.Terminate = true; }, _catalog.Graphs.Keys))
        {
            AIFunction[] functions = [];
            if (orchestrate && _catalog.IsBuiltIn(owner))
            {
                instructions += " Answer single-step questions and make small edits to one known file directly. " +
                    "Do not Spawn or start GroupChat for routine work, redundant opinions or tasks you can finish directly. " +
                    "Use Fanout for parallel evidence gathering and Spawn for isolated long-context retrieval. " +
                    "Fanout can repeat a role. Put all roles in agents and give numbered assignments in task, one per position. " +
                    "For independent cross-checks use reviewer, and for an explicit change of responsibility use Handoff. " +
                    $"Use GroupChat only when independent reviewers need to reconcile conflicting evidence, for 1 to {AgentWorkflowTools.MaxGroupChatRounds} rounds. " +
                    $"Spawn allows {AgentWorkflowTools.MaxPendingSpawns} outstanding tasks and {AgentWorkflowTools.MaxSpawnsPerTurn} total per turn, including ContinueAgent. " +
                    "Collect results with Wait before starting more. If a limit is reached, finish with the evidence available. " +
                    $"Approved agents: {string.Join(", ", roster.Keys)}. " +
                    "Pass the goal and key workspace paths or artifact references, not full file contents. Ask for findings with evidence paths. " +
                    "Include constraints on length, language and output format verbatim in the delegated task or GroupChat topic. " +
                    "Pass the exact task ID from Spawn to Wait. Never construct a graph or write a tool call as message text.";
                functions = tools.Functions.Select(f => new Operation(AIFunctionFactory.Create(f), direct == null, browser)).ToArray();
                if (store.Previous.Children is { Length: > 0 } children)
                {
                    var saved = children.Where(child => roster.ContainsKey(child.Agent)).ToDictionary(child => child.ID);
                    string ContinueAgent(string sessionId, string task, CancellationToken cancellationToken)
                    {
                        if (!saved.TryGetValue(sessionId, out var previous))
                            throw new ArgumentException("Unknown child session.");
                        var call = CurrentCall!;
                        if (!_continuations.TryAdd(call.CallId, previous))
                            throw new InvalidOperationException("Duplicate continuation call.");
                        try { return tools.Spawn(previous.Agent, task, cancellationToken); }
                        catch { _continuations.TryRemove(call.CallId, out _); throw; }
                    }
                    if (saved.Count != 0)
                    {
                        instructions += " Use ContinueAgent(sessionId, task) to resume a previous child, then Wait on the returned task ID. " +
                            "Available child sessions: " + string.Join(", ", saved.Values.Select(c => $"{c.Agent}={c.ID}"));
                        functions = [.. functions, new Operation(AIFunctionFactory.Create(ContinueAgent, name: "ContinueAgent"), direct == null, browser)];
                    }
                }
            }
            if (_catalog.IsHost(owner) && browser is BrowserRun { External: false, OpenTool: { } open }) functions = [.. functions, open];
            if (_catalog.IsHost(owner) && browser is BrowserRun { Desktop: { } desktop }) functions = [.. functions, .. desktop.Tools()];
            answer = await Run(context, owner, instructions, prompt, functions, true, token, workflow: tools);
            if (tools.Transfer is { } transfer)
            {
                owner = transfer.Owner;
                var final = transfer.Messages.Last().Text;
                Emit(final);
                answer += final;
            }
        }
        if (store.Failure != null) throw new InvalidOperationException(store.Failure);
        token.ThrowIfCancellationRequested();
        if (_hooks != null) await _hooks.Emit("Stop", token, answer: answer);
        store.Stage(new(owner, answer, _session));
    }

    // One broad grep (especially over generated files) can consume a worker's
    // entire budget on the next request. Keep the tool pair and flag partial evidence.
    private static void LimitFileResults(ChatMessage[] history)
    {
        const int limit = 48 * 1024;
        var reads = new HashSet<string>();
        foreach (var content in history.SelectMany(message => message.Contents))
        {
            if (content is FunctionCallContent { Name: "file_access_grep" or "file_access_ls" or
                "file_access_read" or "file_access_read_lines" } call)
                reads.Add(call.CallId);
            if (content is not FunctionResultContent result || !reads.Remove(result.CallId) || result.Exception != null)
                continue;
            var text = result.Result switch
            {
                string value => value,
                JsonElement json => json.ToString(),
                _ => JsonSerializer.Serialize(result.Result, Bridge.Json)
            };
            if (text.Length <= limit) continue;
            var end = char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
            result.Result = text[..end] + "\n[Partial file result. Narrow the search or request specific lines.]";
        }
    }

    private async Task<string> Speak(AgentTurn turn, CancellationToken token)
    {
        var id = ChildID(turn.Context.InvocationId.Value);
        var call = CurrentCall;
        void Report(string status, string? detail = null)
        {
            if (browser != null) browser.Activity(id, turn.Agent, status, call?.CallId, detail);
            else if (direct == null)
                Bridge.Send(new { kind = "activity", id, title = turn.Agent, status, parentId = call?.CallId, detail });
            else Console.Error.WriteLine($"[Pregel] {turn.Agent} {status}");
        }
        try
        {
            var rules = _catalog.Roles[turn.Agent].MutexRules;
            await using var lease = rules is { Length: > 0 }
                ? await _roleResources.AcquireAsync(new(id, turn.Context.RunId.Value, rules, null, null),
                    _ => Report("waiting"), token)
                : null;
            Report("running");
            var assignment = turn.Task;
            if (turn.History.Count > 0)
                assignment += "\nPrevious replies for reference:\n" + string.Join("\n", turn.History.Select(m => m.Seat is int seat ? $"{m.Agent} #{seat}: {m.Text}" : $"{m.Agent}: {m.Text}"));
            var instructions = $"You are {turn.Agent}. {_catalog.Roles[turn.Agent].Instructions} Give only your own brief reply. " +
                "Read referenced files and artifacts as needed using available tools. Report findings, evidence paths with line numbers, " +
                "and unresolved gaps. State which references you could not access. Do not paste entire files. " +
                "Honor the task's exact length, language and format. Do not simulate other participants or repeat their messages.";
            ChildSession? previous = null;
            if (call?.Name == "ContinueAgent" && !_continuations.TryGetValue(call.CallId, out previous))
                throw new InvalidOperationException("Missing child session for continuation.");
            var reply = await Run(turn.Context, turn.Agent, instructions, assignment, [], false, token,
                call?.Name is "Spawn" or "ContinueAgent", previous,
                // GroupChat gives each speaker a new invocation per round within the same workflow run.
                childBudget: turn.SpeakerSeat is int speaker ? TurnStore.Hash(new { turn.Context.RunId, speaker }) : id);
            Report("completed", call?.Name == "Handoff" ? null : reply);
            return reply;
        }
        catch (Exception error)
        {
            if (token.IsCancellationRequested || budget.Failure != null || store.Failure != null)
            {
                Report("interrupted");
                throw;
            }
            if (error is InvalidDataException or JsonException or IOException or PregelException or OutOfMemoryException)
            {
                store.Fail("Child state or checkpoint could not be verified.");
                Report("failed");
                throw;
            }
            var local = error as AgentTaskException ?? (error is UnauthorizedAccessException
                ? new AgentTaskException("tool_denied", "Child tool access denied.")
                : new AgentTaskException("agent_failed", "Child agent failed to complete its assignment."));
            Report("failed", local.Message);
            throw local;
        }
    }

#pragma warning disable MAAI001, MEAI001 // HarnessAgent is experimental in the pinned SDK.
    private async Task<string> Run(PregelNodeContext context, string name, string instructions, string prompt,
        AIFunction[] functions, bool root, CancellationToken token, bool spawned = false, ChildSession? previous = null,
        AgentWorkflowTools? workflow = null, string? childBudget = null)
    {
        var scope = context.InvocationId.Value;
        var role = _catalog.Roles[name];
        if (browser is BrowserRun { Agent: { } peer } managerRun)
        {
            var writable = role.Writable && _catalog.Roles[store.Previous.Owner].Writable;
            if (root) return await managerRun.RunExternalAsync(instructions, functions, token, writable);
            var workerID = ChildID(scope);
            string? resume = previous == null ? null : store.LoadChild(previous).GetString();
            var channel = new ExternalChild(managerRun, new(workerID, name));
            var task = instructions + "\n\n" + prompt;
            return await budget.ExternalAsync(role, scope, childBudget!, task, async stop =>
            {
                var session = await peer.RunAsync(direct!.Workspace!, resume, task, channel, stop,
                    writable && !direct.ReadOnly ? "workspace-write" : "read-only", _ => { }, _ => { }, direct.ReasoningEffort);
                if (spawned) store.SaveChild(workerID, name, JsonSerializer.SerializeToElement(session));
                return channel.Answer;
            }, token);
        }
        var transport = browser?.CreateClient(role.Model) ?? (direct != null
            ? (direct.Provider with { Model = role.Model ?? direct.Provider.Model }).CreateClient()
            : web?.CreateClient() ?? new ModelClient(bridge, model, root));
        var window = direct?.Window ?? web?.Window;
        var output = direct?.Output ?? web?.Output;
        if (direct != null && role.Model is { } route && route != direct.Provider.Model &&
            direct.Provider.ModelLimits?.TryGetValue(route, out var limits) == true)
            (window, output) = limits;
        var compactor = window != null && transport.GetService<ModelClient>() == null
            ? new ContextCompactor(window.Value, output!.Value) : null;
        var profile = CapabilityProfile.Resolve(role, _catalog.Roles[store.Previous.Owner], root, _catalog.IsBuiltIn(name), direct);
        var mcp = _mcp.ForAgent();
        var hosted = root && web != null;
        var id = root ? "main" : ChildID(scope);
        using var client = new TurnStore.JournalClient(transport, store, scope, budget, role, id, childBudget, mcp,
            hosted ? bridge : null, web?.Endpoint != null, browser, compactor);
        if (web != null)
            instructions = string.Join("\n", web.Messages.Where(m => m.Role == "system").Select(m => m.Text).Append(instructions));
        if (direct is { Workspace: not null, AdditionalRoots.Length: > 0 })
            instructions += "\n" + WorkspaceFileStore.Describe(direct.Workspace, direct.AdditionalRoots);
        var gpt = root && browser != null && direct != null &&
            (role.Model ?? direct.Provider.Model).StartsWith("gpt-", StringComparison.OrdinalIgnoreCase);
        if (gpt)
            instructions += "\nContinue across tool results without repeating tool preambles or user constraints. " +
                "Use independent read tools together when possible. Report only meaningful progress or blockers. " +
                "If available, use todos_get_remaining to recover task state when needed.";
        var hostTools = profile.HostAuthority ? native.Select(t => store.Bind(scope, t)) : [];
        var persist = direct != null && root;
        var history = window == null ? null : new InMemoryChatHistoryProvider();
        var chatOptions = new ChatOptions { Tools = [.. hostTools, .. functions] };
        if (direct?.ReasoningEffort is { Length: > 0 } effort &&
            (effort is "minimal" or "low" or "medium" or "high" or "xhigh" or "max" ||
             effort == "off" && direct.ExplicitOffEffort))
        {
            // The common ReasoningEffort enum loses provider-specific levels such as max.
#pragma warning disable OPENAI001
            chatOptions.RawRepresentationFactory = _ => direct.Provider.API == "openai-responses"
                ? new OpenAI.Responses.CreateResponseOptions
                {
                    ReasoningOptions = new() { ReasoningEffortLevel = new OpenAI.Responses.ResponseReasoningEffortLevel(effort) }
                }
                : new OpenAI.Chat.ChatCompletionOptions { ReasoningEffortLevel = new OpenAI.Chat.ChatReasoningEffortLevel(effort) };
#pragma warning restore OPENAI001
        }
        var options = new HarnessAgentOptions
        {
            Name = name, HarnessInstructions = instructions,
            ChatOptions = chatOptions,
            DisableCompaction = true, MaxOutputTokens = output,
            ChatHistoryProvider = history,
            DisableFileMemory = true, DisableWebSearch = true,
            DisableTodoProvider = true, DisableAgentModeProvider = true, DisableAgentSkillsProvider = true,
            MaximumIterationsPerRequest = 32
        };
        RuntimeTools.Configure(direct, web, options, store, mcp, browser != null, profile);
        if (gpt && !options.DisableTodoProvider)
        {
            // Keep the SDK tools and session state without a synthetic user message after every tool.
            options.DisableTodoProvider = true;
            options.AIContextProviders = [.. options.AIContextProviders ?? [],
                new TodoProvider(new() { SuppressTodoListMessage = true })];
        }
        if (role.AllowedTools != null)
            options.ChatOptions.Tools = options.ChatOptions.Tools!.Where(t => role.Allows(t.Name)).ToList();
        var agent = new HarnessAgent(client, options);
        var runner = _hooks?.Attach(agent, id, name) ?? agent;
        if (!root && _hooks != null) await _hooks.Emit("SubagentStart", token, id, name, prompt: prompt);
        if (!profile.Unattended && direct?.NoTools != true)
            mcp.Bind(agent, hosted && profile.HostAuthority && native.Any(t => t.Name == "search_mcp_tools"));
        // The foreground conversation follows its owner. Web history comes from the host.
        var saved = previous != null ? store.LoadChild(previous) : persist ? store.Previous.Session : null;
        if (persist && saved == null && browser is BrowserRun branch) saved = branch.ForkHistory();
        var session = saved is { } state ? await agent.DeserializeSessionAsync(state, cancellationToken: token)
            : await agent.CreateSessionAsync(token);
        var child = root ? null : new TargetAgent(id, name);
        using var registration = _input?.Register(id, name, agent, session);
        var text = new StringBuilder();
        ChatMessage[] messages = hosted
            ? web!.Messages.Where(m => m.Role != "system").Select(m => m.ToChat()).ToArray()
            : [new(ChatRole.User, prompt)];
        if (root && browser != null) messages = browser.Input(prompt, saved == null);
        using var progress = !root && browser != null ? new ChildToolActivity(browser, id, token) : null;
        if (progress != null) client.OnCall = progress.Start;
        var approvalCycles = 0;
        client.OnStep = incoming =>
        {
            // A new model step starts a fresh batch of approvals. Token budgets span batches.
            approvalCycles = 0;
            if (!root && !hosted) LimitFileResults(incoming);
            progress?.Observe(incoming);
            if (browser is BrowserRun live) live.ClaimSteering(id, incoming);
        };
        if (hosted) client.AdmitSteering = ct => WebTurn.SteerAsync(bridge, store, agent, session, ct);
        var denied = new HashSet<string>();
        while (true)
        {
            var pending = new List<ToolApprovalRequestContent>();
            await foreach (var update in runner.RunStreamingAsync(messages, session, cancellationToken: token))
            {
                pending.AddRange(update.Contents.OfType<ToolApprovalRequestContent>());
                if (update.Role is { } author && author != ChatRole.Assistant) continue;
                if (root && browser != null)
                    foreach (var thought in update.Contents.OfType<TextReasoningContent>())
                        if (!string.IsNullOrEmpty(thought.Text)) browser.Reasoning(thought.Text);
                if (string.IsNullOrEmpty(update.Text)) continue;
                if (root) Emit(update.Text);
                text.Append(update.Text);
            }
            if (pending.Count == 0)
            {
                // A steer may race the SDK's last empty-queue check and turn completion.
                if (_input == null || browser is not BrowserRun run || workflow?.Transfer != null ||
                    await run.CanCloseAsync(id, _input)) break;
                messages = [];
                continue;
            }
            if (++approvalCycles > 32) throw new InvalidOperationException("Too many approval cycles.");
            var message = new ChatMessage(ChatRole.User, new List<AIContent>());
            messages = [message];
            foreach (var request in pending)
            {
                var permitted = _hooks == null || await _hooks.Emit("PermissionRequest", token, id, name,
                    request.ToolCall as FunctionCallContent);
                // Only the native worker's sandboxed shell inherits the foreground grant.
                // External agents and MCP approvals do not pass through this tool path.
                var grantedShell = !root && profile.WritableRole && !profile.Unattended &&
                    browser is BrowserRun { External: false } &&
                    direct is { FullAccess: true, Scheduled: false, ReadOnly: false } &&
                    request.ToolCall is FunctionCallContent { Name: "run_shell" };
                var approved = permitted && (grantedShell || (web != null ? await web.ApproveAsync(bridge, store, request, child, token)
                    : _input != null && await _input.Decide(request, child, token)));
                if (!approved && request.ToolCall is FunctionCallContent call)
                {
                    progress?.Finish(call.CallId, "denied");
                    if (!denied.Add(TurnStore.Hash(new { call.Name, call.Arguments })))
                    {
                        if (!root) throw new AgentTaskException("tool_denied", "Repeated child tool request denied.");
                        throw new InvalidOperationException($"Repeated denied tool call: {call.Name}");
                    }
                }
                message.Contents.Add(request.CreateResponse(approved));
            }
        }
        progress?.FinishAll("completed");
        if (root && store.Failure != null) throw new InvalidOperationException(store.Failure);
        if ((persist || spawned) && history != null && compactor is { Changed: true })
            history.SetMessages(session, compactor.Apply(history.GetMessages(session).ToArray()).ToList());
        if (persist)
        {
            // Terminate stops the Harness before it stores the transfer result. Close the
            // assistant tool call in MAF's history before the new owner restores it.
            if (history != null && workflow?.Transfer is { } transfer)
            {
                var transcript = history.GetMessages(session).ToList();
                var last = transcript.FindLastIndex(m => m.Contents.OfType<FunctionCallContent>().Any(c => c.Name == "Handoff"));
                if (last < 0) throw new InvalidOperationException("Missing handoff call in agent history.");
                var results = transcript.Skip(last + 1).SelectMany(m => m.Contents).OfType<FunctionResultContent>()
                    .Select(result => result.CallId).ToHashSet();
                foreach (var call in transcript[last].Contents.OfType<FunctionCallContent>())
                    if (!results.Contains(call.CallId))
                        transcript.Add(new(ChatRole.Tool, [new FunctionResultContent(call.CallId,
                            call.Name == "Handoff" ? $"Transferred to {transfer.Owner}." : "No result recorded during transfer.")]));
                transcript.Add(new(ChatRole.Assistant, transfer.Messages.Last().Text));
                history.SetMessages(session, transcript);
            }
            _session = await agent.SerializeSessionAsync(session, cancellationToken: token);
        }
        else if (spawned)
            store.SaveChild(id, name, await agent.SerializeSessionAsync(session, cancellationToken: token));
        if (!root && _hooks != null) await _hooks.Emit("SubagentStop", token, id, name, answer: text.ToString());
        return text.ToString();
    }
#pragma warning restore MAAI001, MEAI001

    private sealed class Operation(AIFunction inner, bool hosted, ITurnChannel? browser) : DelegatingAIFunction(inner)
    {
        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            var previous = ExternalCall.Value;
            if (browser is BrowserRun { External: true })
                ExternalCall.Value = new FunctionCallContent(Guid.NewGuid().ToString("N"), Name);
            var id = CurrentCall!.CallId;
            void Report(string status)
            {
                if (browser != null) browser.Activity(id, Name, status);
                else if (hosted) Bridge.Send(new { kind = "activity", id, title = Name, status });
                else if (status == "running") Console.Error.WriteLine($"[MAF] {Name}");
            }
            var run = browser as BrowserRun;
            using var interrupt = run != null && Name != "Spawn"
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : null;
            if (interrupt != null) run!.TrackCall(id, interrupt);
            Report("running");
            try
            {
                var result = await base.InvokeCoreAsync(arguments, interrupt?.Token ?? cancellationToken);
                Report("completed");
                return result;
            }
            catch (OperationCanceledException) when (interrupt?.IsCancellationRequested == true && !cancellationToken.IsCancellationRequested)
            {
                Report("interrupted");
                return "Tool interrupted by the user. Do not retry without a new request.";
            }
            catch { Report(cancellationToken.IsCancellationRequested ? "interrupted" : "failed"); throw; }
            finally
            {
                if (interrupt != null) run!.TrackCall(id, null);
                ExternalCall.Value = previous;
            }
        }
    }
}
