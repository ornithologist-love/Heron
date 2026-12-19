using Microsoft.Extensions.AI;
using OpenAI.Responses;
using System.Runtime.ExceptionServices;
using System.Text;

// One provider request (or one native Codex turn). Neither word overlap nor the
// relative arrival of a tool is a safe identifier for an assistant message.
internal sealed class AssistantMessages(ITurnChannel channel, string prefix = "") : IDisposable
{
    private sealed class Message
    {
        public StringBuilder? Buffer;
        public string? Phase;
        public bool HasText, Completed;
        public int Published;
        public long NextPreview;
    }

    private readonly Dictionary<string, Message> _items = [];
    private Timer? _timer;
    private ExceptionDispatchInfo? _previewError;
    private bool _scheduled;
    private bool _calls;
    public bool OnlyProgress => !_calls && _items.Values.Any(i => i.Phase == "commentary") &&
        !_items.Values.Any(i => i.Phase != "commentary" && i.HasText);

    public void Update(string id, string? phase, string? text, bool completed)
    {
        lock (_items)
        {
            _previewError?.Throw();
            if (!_items.TryGetValue(id, out var item)) _items[id] = item = new();
            if (item.Completed) return;
            var previous = item.Phase;
            if (phase is "commentary" or "partial_answer" or "final_answer") item.Phase = phase;
            if (completed)
            {
                // A final snapshot can shorten or correct the preview.
                item.Completed = true;
                Publish(id, item, text);
                item.Buffer = null;
                return;
            }
            if (!string.IsNullOrEmpty(text))
            {
                (item.Buffer ??= new()).Append(text);
                item.HasText |= !string.IsNullOrWhiteSpace(text);
            }
            if (item.Buffer == null) return;
            var remaining = item.NextPreview - Environment.TickCount64;
            if (item.Published == 0 || previous != item.Phase || remaining <= 0) Publish(id, item);
            else if (!_scheduled)
            {
                // One trailing flush per stream, even if the provider pauses after a burst.
                _scheduled = true;
                (_timer ??= new Timer(Preview)).Change((int)remaining, Timeout.Infinite);
            }
        }
    }

    private void Publish(string id, Message item, string? text = null)
    {
        if (string.IsNullOrEmpty(text)) text = item.Buffer?.ToString();
        if (string.IsNullOrEmpty(text)) return;
        if (item.Completed) item.HasText = !string.IsNullOrWhiteSpace(text);
        item.Published = text.Length;
        item.NextPreview = Environment.TickCount64 + WebChat.RefreshMilliseconds;
        channel.AssistantMessage(new("assistant", text, prefix + id, Status: item.Completed ? "completed" : "streaming")
            { Phase = item.Phase });
    }

    private void Preview(object? state)
    {
        lock (_items)
        {
            // Surface channel failures on the owning turn, never on a timer thread.
            try { Flush(); }
            catch (Exception error) { _previewError = ExceptionDispatchInfo.Capture(error); }
        }
    }

    private void Flush()
    {
        if (!_scheduled) return;
        _scheduled = false;
        foreach (var (id, item) in _items)
            if (item.Buffer?.Length > item.Published) Publish(id, item);
    }

    public void Dispose()
    {
        lock (_items)
        {
            _timer?.Dispose();
            Flush();
        }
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
        foreach (var (id, item) in _items)
        {
            if (item.Completed || item.Buffer == null) continue;
            // Chat Completions has no message phase. Classify only at the step
            // boundary, after the provider has returned all native tool calls.
            var phase = item.Phase ?? (!api ? null : _calls ? "commentary" : "final_answer");
            Update(id, phase, null, true);
        }
    }
}
