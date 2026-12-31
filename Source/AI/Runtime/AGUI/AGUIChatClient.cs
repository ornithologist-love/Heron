using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.AI;

// The adapter owns its remote conversation. Only MAF owns local tools, approvals and their journal.
internal sealed class AGUIChatClient(ExternalAgent agent, string workspace, string? thread,
    string? effort, IReadOnlyDictionary<string, JsonElement>? settings, ITurnChannel channel,
    Action<string> checkpoint) : IChatClient
{
    private readonly AGUIClientTools _client = new();

    public object? GetService(Type type, object? key = null) =>
        type == typeof(ChatClientMetadata) ? new ChatClientMetadata("ag-ui", defaultModelId: agent.Model) : null;
    public void Dispose() { }
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var history = messages.ToArray();
        var tools = options?.Tools?.OfType<AIFunctionDeclaration>().ToArray() ?? [];
        var request = Guid.NewGuid().ToString("N");
        var instructions = string.Join("\n", history.Where(m => m.Role == ChatRole.System).Select(m => m.Text)
            .Append(options?.Instructions).Where(s => !string.IsNullOrWhiteSpace(s)));
        var message = _client.Begin(history, tools, instructions, thread == null);
        var output = Channel.CreateUnbounded<ChatResponseUpdate>(new() { SingleReader = true, SingleWriter = true });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var run = ProduceAsync();
        try
        {
            await foreach (var update in output.Reader.ReadAllAsync(cancellationToken)) yield return update;
        }
        finally { stop.Cancel(); await run; }

        async Task ProduceAsync()
        {
            void Send(AIContent? content, ChatFinishReason? finish = null)
            {
                var update = new ChatResponseUpdate { Role = ChatRole.Assistant, MessageId = request,
                    ResponseId = request, ModelId = agent.Model, FinishReason = finish };
                if (content != null) update.Contents.Add(content);
                output.Writer.TryWrite(update);
            }
            try
            {
                thread = await AGUIAgent.RunAsync(agent, workspace, thread, message, instructions, effort, settings,
                    channel, checkpoint, stop.Token, chunk => Send(new TextContent(chunk)), _client);
                var calls = _client.Calls();
                foreach (var call in calls) Send(call);
                Send(null, calls.Length == 0 ? ChatFinishReason.Stop : ChatFinishReason.ToolCalls);
                output.Writer.Complete();
            }
            catch (Exception error) { output.Writer.TryComplete(error); }
        }
    }
}
