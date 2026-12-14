using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

// Host indices preserve opaque attachments and replay blocks in the adapter path.
// The transient key is only passed to the OpenAI SDK, never to a journal or checkpoint.
internal sealed class WebTurn
{
    internal sealed record Message(int Source, string Role, string Text)
    {
        public ChatMessage ToChat() => new(new ChatRole(Role), Text)
        {
            AdditionalProperties = new() { ["hostIndex"] = Source }
        };
    }

    public required Message[] Messages { get; init; }
    public required int Window { get; init; }
    public required int Output { get; init; }
    public required string Route { get; init; }
    public string? Endpoint { get; init; }
    public string? API { get; init; }
    public string? Key { private get; init; }
    public bool Memory { get; init; }
    public bool Skills { get; init; }
    public bool MCP { get; init; }
    public string? Workspace { get; init; }
    public string? SkillsRoot { get; private set; }
    public MCPServer[] Servers { get; private set; } = [];
    private ModelProvider? _provider;

    public async Task InitializeAsync(string provider, string model, Bridge bridge, CancellationToken token)
    {
        if (Window <= Output || Output <= 0) throw new ArgumentException("Invalid model context limits.");
        if (Endpoint != null)
        {
            if (API is not ("openai-completions" or "openai-responses")) throw new ArgumentException("Unsupported model API.");
            ArgumentException.ThrowIfNullOrWhiteSpace(Key);
            _provider = new(provider, ModelProvider.Server(Endpoint), API, model, Window, Output);
        }
        if (Skills) SkillsRoot = Headless.Root("HERON_MAF_SKILLS");
        if (!MCP) return;
        var servers = MCPServer.Load(Workspace);
        var entries = servers.Select(s => new { s.ServerName, s.Url, s.Enabled });
        await foreach (var reply in bridge.RequestAsync("servers", entries, token))
        {
            var allowed = reply.GetProperty("names").Deserialize<string[]>()!.ToHashSet(StringComparer.Ordinal);
            Servers = servers.Where(s => allowed.Contains(s.ServerName)).ToArray();
        }
    }

    public IChatClient? CreateClient() => _provider?.CreateClient(Key);

    public async Task<bool> ApproveAsync(Bridge bridge, TurnStore store, ToolApprovalRequestContent request, TargetAgent? child, CancellationToken token)
    {
        if (request.ToolCall is not FunctionCallContent call || call.Name == "run_skill_script") return false;
        var data = new { child, call.CallId, call.Name, call.Arguments };
        await foreach (var reply in bridge.RequestAsync("approval", data, token))
        {
            var approved = reply.GetProperty("approved").GetBoolean();
            if (approved) store.MarkInteractive();
            return approved;
        }
        return false;
    }

    public static async Task SteerAsync(Bridge bridge, TurnStore store, AIAgent agent, AgentSession session, CancellationToken token)
    {
        await foreach (var reply in bridge.RequestAsync("steering", new { }, token))
        {
            var messages = reply.GetProperty("messages").Deserialize<Message[]>(Bridge.Json)!;
            if (messages.Length == 0) return;
            store.MarkInteractive();
            var queue = agent.GetService<MessageInjectingChatClient>()
                ?? throw new InvalidOperationException("MAF message injection unavailable.");
            await queue.EnqueueMessagesAsync(session, messages.Select(m => m.ToChat()).ToArray(), token);
        }
    }

    public static void Account(UsageDetails usage)
    {
        var cacheReadTokens = usage.CachedInputTokenCount ?? 0;
        Bridge.Send(new { kind = "usage", usage = new
        {
            inputTokens = Math.Max(0, (usage.InputTokenCount ?? 0) - cacheReadTokens), cacheReadTokens,
            outputTokens = usage.OutputTokenCount, reasoningTokens = usage.ReasoningTokenCount,
            totalTokens = usage.TotalTokenCount
        } });
    }
}
