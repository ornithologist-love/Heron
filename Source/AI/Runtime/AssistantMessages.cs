using Microsoft.Extensions.AI;
using OpenAI.Responses;
using System.Text;

// One provider request (or one native Codex turn). Neither word overlap nor the
// relative arrival of a tool is a safe identifier for an assistant message.
internal sealed class AssistantMessages(ITurnChannel channel, string prefix = "")
{
    private readonly Dictionary<string, WebItem> _items = [];
    private bool _calls;
    public bool OnlyProgress => !_calls && _items.Values.Any(i => i.Phase == "commentary") &&
        !_items.Values.Any(i => i.Phase != "commentary" && !string.IsNullOrWhiteSpace(i.Text));

    public void Update(string id, string? phase, string? text, bool completed)
    {
        var item = _items.GetValueOrDefault(id) ?? new WebItem("assistant", "", prefix + id);
        if (item.Status == "completed") return;
        // Deltas are previews. A completed item can be longer, shorter or corrected.
        item = item with
        {
            Text = completed && !string.IsNullOrEmpty(text) ? text : item.Text + text,
            Phase = phase is "commentary" or "partial_answer" or "final_answer" ? phase : item.Phase,
            Status = completed ? "completed" : "streaming"
        };
        _items[id] = item;
        if (item.Text.Length != 0) channel.AssistantMessage(item);
    }

#pragma warning disable OPENAI001, SCME0001
    // Some compatible gateways emit only output_item.done/response.completed.
    // Pass missing text through the same validation as ordinary model deltas.
    public static async IAsyncEnumerable<ChatResponseUpdate> FillResponseGaps(IAsyncEnumerable<ChatResponseUpdate> stream)
    {
        Dictionary<string, StringBuilder>? received = null;
        await foreach (var frame in stream)
        {
            if (frame.RawRepresentation is StreamingResponseOutputTextDeltaUpdate delta && !string.IsNullOrEmpty(delta.ItemId))
            {
                received ??= [];
                if (!received.TryGetValue(delta.ItemId, out var value)) received[delta.ItemId] = value = new();
                value.Append(delta.Delta);
            }
            foreach (var message in CompletedMessages(frame))
            {
                if (message.Role != MessageRole.Assistant || string.IsNullOrEmpty(message.Id)) continue;
                var full = string.Concat(message.Content.Select(c => c.Text));
                var seen = received?.GetValueOrDefault(message.Id);
                var count = seen?.Length ?? 0;
                if (full.Length <= count || seen != null && !full.StartsWith(seen.ToString(), StringComparison.Ordinal)) continue;
                (received ??= [])[message.Id] = new(full);
                yield return new ChatResponseUpdate(ChatRole.Assistant, full[count..])
                {
                    MessageId = message.Id, ResponseId = frame.ResponseId, ConversationId = frame.ConversationId,
                    ModelId = frame.ModelId, CreatedAt = frame.CreatedAt
                };
            }
            yield return frame;
        }
    }

    private static IEnumerable<MessageResponseItem> CompletedMessages(ChatResponseUpdate update) =>
        update.RawRepresentation switch
        {
            StreamingResponseOutputItemDoneUpdate { Item: MessageResponseItem done } => [done],
            StreamingResponseCompletedUpdate completed => completed.Response.OutputItems.OfType<MessageResponseItem>(),
            _ => []
        };

    public void Observe(ChatResponseUpdate update)
    {
        _calls |= update.Contents.Any(c => c is FunctionCallContent or ToolApprovalRequestContent);
        if (update.RawRepresentation is StreamingResponseOutputItemAddedUpdate { Item: MessageResponseItem added })
            Record(added, false);
        foreach (var message in CompletedMessages(update)) Record(message, true);
        if (update.Text.Length > 0 && (update.Role == null || update.Role == ChatRole.Assistant))
            Update(update.MessageId ?? "text", null, update.Text, false);
    }

    private void Record(MessageResponseItem message, bool completed)
    {
        if (string.IsNullOrEmpty(message.Id) || message.Role != MessageRole.Assistant) return;
        // The pinned SDK retains the wire phase in its JSON extension fields.
        message.Patch.TryGetValue("$.phase"u8, out string? phase);
        Update(message.Id, phase, completed ? string.Concat(message.Content.Select(c => c.Text)) : null, completed);
    }
#pragma warning restore OPENAI001, SCME0001

    public void Finish(bool api = false)
    {
        foreach (var item in _items.Values)
        {
            if (item.Status == "completed" || item.Text.Length == 0) continue;
            // Chat Completions has no message phase. Classify only at the step
            // boundary, after the provider has returned all native tool calls.
            var phase = item.Phase ?? (!api ? null : _calls ? "commentary" : "final_answer");
            channel.AssistantMessage(item with { Status = "completed", Phase = phase });
        }
    }
}
