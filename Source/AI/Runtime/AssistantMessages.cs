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
    // Responses deltas are previews. Feed the completed item through normal validation
    // exactly once, even if a gateway sends both item.done and response.completed.
    // This also covers corrected (including shorter) and snapshot-only messages.
    private sealed record ResolvedText(string? Phase);
    private sealed class Draft
    {
        public readonly StringBuilder Text = new();
        public string? Phase;
    }
    public static bool PreviewOnly(ChatResponseUpdate frame) =>
        frame.RawRepresentation is StreamingResponseOutputTextDeltaUpdate { ItemId.Length: > 0 }
            or ResolvedText { Phase: "commentary" };

    public static async IAsyncEnumerable<ChatResponseUpdate> ResolveResponseText(
        IAsyncEnumerable<ChatResponseUpdate> stream, bool previews)
    {
        Dictionary<string, Draft>? pending = null;
        HashSet<string>? settled = null;
        Draft GetDraft(string id)
        {
            pending ??= [];
            if (!pending.TryGetValue(id, out var draft)) pending[id] = draft = new();
            return draft;
        }
        await foreach (var frame in stream)
        {
            if (frame.RawRepresentation is StreamingResponseOutputItemAddedUpdate
                { Item: MessageResponseItem { Role: MessageRole.Assistant, Id.Length: > 0 } added } &&
                settled?.Contains(added.Id) != true)
                GetDraft(added.Id).Phase ??= Phase(added);
            if (frame.RawRepresentation is StreamingResponseOutputTextDeltaUpdate delta && !string.IsNullOrEmpty(delta.ItemId))
            {
                if (settled?.Contains(delta.ItemId) == true) continue;
                GetDraft(delta.ItemId).Text.Append(delta.Delta);
                if (previews) yield return frame;
                continue;
            }
            foreach (var message in CompletedMessages(frame))
            {
                if (message.Role != MessageRole.Assistant || string.IsNullOrEmpty(message.Id)) continue;
                if (!(settled ??= []).Add(message.Id)) continue;
                var full = string.Concat(message.Content.Select(c => c.Text));
                var phase = Phase(message);
                if (pending != null && pending.Remove(message.Id, out var prior))
                {
                    if (full.Length == 0) full = prior.Text.ToString();
                    phase ??= prior.Phase;
                }
                if (full.Length != 0 && (previews || phase != "commentary"))
                    yield return Resolved(frame, message.Id, full, phase);
            }
            // Some gateways send a turn receipt without repeating any output items.
            if (frame.RawRepresentation is StreamingResponseCompletedUpdate && pending is { Count: > 0 })
            {
                foreach (var (id, draft) in pending)
                    if (draft.Text.Length > 0 && (previews || draft.Phase != "commentary"))
                        yield return Resolved(frame, id, draft.Text.ToString(), draft.Phase);
                pending.Clear();
            }
            yield return frame;
        }
    }

    private static ChatResponseUpdate Resolved(ChatResponseUpdate frame, string id, string text, string? phase) =>
        new(ChatRole.Assistant, text)
        {
            MessageId = id, ResponseId = frame.ResponseId, ConversationId = frame.ConversationId,
            ModelId = frame.ModelId, CreatedAt = frame.CreatedAt, RawRepresentation = new ResolvedText(phase)
        };

    private static string? Phase(MessageResponseItem message)
    {
        // The pinned SDK retains the wire phase in its JSON extension fields.
        message.Patch.TryGetValue("$.phase"u8, out string? phase);
        return phase;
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
        if (update.RawRepresentation is StreamingResponseOutputItemAddedUpdate
            { Item: MessageResponseItem { Role: MessageRole.Assistant, Id.Length: > 0 } added })
            Update(added.Id, Phase(added), null, false);
        if (update.RawRepresentation is ResolvedText resolved)
            Update(update.MessageId!, resolved.Phase, update.Text, true);
        else if (update.RawRepresentation is StreamingResponseOutputTextDeltaUpdate { ItemId.Length: > 0 } delta)
            Update(delta.ItemId, null, delta.Delta, false);
        else if (update.Text.Length > 0 && (update.Role == null || update.Role == ChatRole.Assistant))
            Update(update.MessageId ?? "text", null, update.Text, false);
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
