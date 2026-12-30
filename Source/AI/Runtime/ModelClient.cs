using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;

// Runtime retains provider credentials, attachment handles and adapter-specific replay state.
internal sealed class ModelClient(Bridge bridge, string model, bool manager) : IChatClient
{
    private readonly string _scope = Guid.NewGuid().ToString("N");
    public List<JsonElement> Previous { get; } = [];
    public JsonElement? Reply { get; set; }
    public object? GetService(Type type, object? key = null) =>
        type == typeof(ModelClient) ? this :
        type == typeof(ChatClientMetadata) ? new ChatClientMetadata("heron", defaultModelId: model) : null;
    public void Dispose() { }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Reply = null;
        var history = messages.ToArray();
        var request = new
        {
            scope = _scope, manager, previous = Previous, maxOutputTokens = options?.MaxOutputTokens,
            instructions = string.Join("\n", history.Where(m => m.Role == ChatRole.System)
                .Select(m => m.Text).Append(options?.Instructions)),
            input = history.LastOrDefault(m => m.Role == ChatRole.User)?.Text,
            history = history.Where(m => m.Role != ChatRole.System).Select(m => new
            {
                role = m.Role.Value, text = m.Text,
                source = m.AdditionalProperties?.TryGetValue("hostIndex", out var index) == true ? index : null,
                call = m.Contents.OfType<FunctionCallContent>().FirstOrDefault()?.CallId,
                results = m.Contents.OfType<FunctionResultContent>().Select(r => r.CallId)
            }),
            results = history.SelectMany(m => m.Contents).OfType<FunctionResultContent>()
                .Select(r => new { r.CallId, r.Result, error = r.Exception != null }),
            tools = options?.Tools?.OfType<AIFunctionDeclaration>()
                .Select(f => new { f.Name, f.Description, parameters = f.JsonSchema })
        };
        var responseId = Guid.NewGuid().ToString("N");
        ChatResponseUpdate Update() => new() { Role = ChatRole.Assistant, MessageId = responseId, ResponseId = responseId, ModelId = model };
        await foreach (var frame in bridge.RequestAsync("model", request, cancellationToken))
        {
            var update = Update();
            if (frame.TryGetProperty("text", out var delta))
                update.Contents.Add(new TextContent(delta.GetString()));
            else
            {
                Reply = frame.TryGetProperty("reply", out var reply) && reply.ValueKind == JsonValueKind.Object ? reply : null;
                foreach (var call in frame.GetProperty("calls").EnumerateArray())
                {
                    var arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(call.GetProperty("arguments").GetString()!);
                    update.Contents.Add(new FunctionCallContent(call.GetProperty("id").GetString()!,
                        call.GetProperty("name").GetString()!, arguments));
                }
                update.FinishReason = update.Contents.Count > 0 ? ChatFinishReason.ToolCalls :
                    frame.GetProperty("reason").GetString() == "max-tokens" ? ChatFinishReason.Length : ChatFinishReason.Stop;
                if (frame.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                {
                    long Count(string key) => usage.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number
                        && value.TryGetInt64(out var count) && count > 0 ? count : 0;
                    // DSH counts cache tokens separately. Extensions.AI includes them in total input.
                    var cached = Count("cacheReadTokens");
                    var input = Count("inputTokens") + cached + Count("cacheWriteTokens");
                    var output = Count("outputTokens");
                    update.Contents.Add(new UsageContent(new UsageDetails
                    {
                        InputTokenCount = input, OutputTokenCount = output, CachedInputTokenCount = cached,
                        ReasoningTokenCount = Count("reasoningTokens"),
                        TotalTokenCount = Math.Max(Count("totalTokens"), input + output)
                    }));
                }
            }
            yield return update;
        }
    }
}

internal sealed class HostTool(Bridge bridge, JsonElement schema) : AIFunction
{
    public override string Name => schema.GetProperty("name").GetString()!;
    public override string Description => schema.GetProperty("description").GetString()!;
    public override JsonElement JsonSchema => schema.GetProperty("parameters");

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var invocation = FunctionInvokingChatClient.CurrentContext!;
        var request = new { invocation.CallContent.CallId, Name, arguments };
        await foreach (var frame in bridge.RequestAsync("tool", request, cancellationToken))
        {
            if (frame.GetProperty("concluded").GetBoolean()) invocation.Terminate = true;
            var text = frame.GetProperty("text").GetString();
            return frame.GetProperty("isError").GetBoolean() ? "Tool failed: " + text : text;
        }
        throw new InvalidOperationException("Missing tool result.");
    }
}
