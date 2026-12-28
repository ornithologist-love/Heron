using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

internal sealed record FeedbackRemark(string? Text, string? Category, long CreatedAt);
internal sealed record MessageRating(string MessageId, string Rating,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Category,
    string Version, long CreatedAt, long UpdatedAt);
internal sealed record ChatFeedback(FeedbackRemark[] Remarks, MessageRating[] Items);

internal static class WebFeedback
{
    private const int MaxNoteBytes = 4096;
    private sealed record RemarkInput(string? Text, string? Category);
    private sealed record RatingInput(string? MessageId, string? Rating, string? Note, string? Category,
        [property: JsonRequired] string? IfVersion);
    private sealed record RemoveInput(string? MessageId, string? IfVersion);

    public static void Register(WebApplication app, Func<string, WebChat> open)
    {
        var routes = app.MapGroup("/api/chats/{id}/feedback");
        routes.AddEndpointFilter(async (invocation, next) =>
        {
            if (WebHost.Remote(invocation.HttpContext)) throw new UnauthorizedAccessException();
            WorkspaceFiles.Local(invocation.HttpContext);
            return await next(invocation);
        });
        routes.MapPost("", (string id, RemarkInput input) => WithChat(open, id, (chat, state) =>
        {
            CheckCategory(input.Category);
            var text = input.Text?.Trim();
            if (SizeError(text) is { } error) return Fail(error);
            chat.SaveFeedback(state with { Remarks = [.. state.Remarks,
                new(string.IsNullOrEmpty(text) ? null : text, input.Category, Now())] });
            return Ok(new { recorded = true });
        }));
        routes.MapGet("/messages", (string id) => WithChat(open, id, (_, state) => Ok(new { items = state.Items })));
        routes.MapPut("/messages", (string id, RatingInput input) => WithChat(open, id, (chat, state) =>
        {
            CheckCategory(input.Category);
            if (input.Rating is not ("positive" or "negative")) throw new ArgumentException("Invalid rating.");
            if (input.Note != null && string.IsNullOrWhiteSpace(input.Note)) return Fail(new { code = "note-blank" });
            if (SizeError(input.Note) is { } error) return Fail(error);
            if (!IsAssistantMessage(chat.Document, input.MessageId))
                return Fail(new { code = "target-not-found", sessionId = id, messageId = input.MessageId });
            var index = Array.FindIndex(state.Items, item => item.MessageId == input.MessageId);
            var current = index < 0 ? null : state.Items[index];
            if (current != null && (current.Rating, current.Note, current.Category) == (input.Rating, input.Note, input.Category))
                return Ok(current); // A lost reply can be retried without creating a new revision.
            if (current?.Version != input.IfVersion) return Conflict(current);
            var now = Now();
            var next = new MessageRating(input.MessageId!, input.Rating, input.Note, input.Category,
                Guid.NewGuid().ToString("N"), current?.CreatedAt ?? now, now);
            MessageRating[] items = index < 0 ? [.. state.Items, next] : state.Items.ToArray();
            if (index >= 0) items[index] = next;
            chat.SaveFeedback(state with { Items = items });
            return Ok(next);
        }));
        // POST avoids relying on a DELETE request body through intermediaries.
        routes.MapPost("/messages/retract", (string id, RemoveInput input) => WithChat(open, id, (chat, state) =>
        {
            if (string.IsNullOrEmpty(input.MessageId) || string.IsNullOrEmpty(input.IfVersion))
                throw new ArgumentException("A message and revision are required.");
            var current = state.Items.FirstOrDefault(item => item.MessageId == input.MessageId);
            if (current == null) return Ok(new { absent = true });
            if (current.Version != input.IfVersion) return Conflict(current);
            chat.SaveFeedback(state with { Items = state.Items.Where(item => item != current).ToArray() });
            return Ok(new { absent = true });
        }));
    }

    private static object WithChat(Func<string, WebChat> open, string id, Func<WebChat, ChatFeedback, object> action)
    {
        WebChat chat;
        try { chat = open(id); }
        catch (KeyNotFoundException) { return Fail(new { code = "session-not-found", sessionId = id }); }
        lock (chat.Sync)
        {
            if (!chat.CanRecordFeedback) return Fail(new { code = "session-not-found", sessionId = id });
            return action(chat, chat.Document.Feedback ?? new([], []));
        }
    }

    // The bridge identifies transcript rows by <round-id>/<item-index> (or seed/<index>).
    private static bool IsAssistantMessage(ChatDocument doc, string? id)
    {
        if (id == null || id.Length > 180) return false;
        var separator = id.LastIndexOf('/');
        if (separator < 1 || !int.TryParse(id.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var index) ||
            !id.AsSpan(separator + 1).SequenceEqual(index.ToString(CultureInfo.InvariantCulture))) return false;
        var group = id[..separator];
        var round = group == "seed" ? null : doc.Rounds.FirstOrDefault(value => value.ID == group);
        var items = group == "seed" ? doc.Seed : round is { Status: not ("running" or "cancelled") } ? round.Items : null;
        return items != null && index < items.Count &&
            items[index] is { Role: "assistant", Status: not ("streaming" or "interrupted"), Phase: not "commentary" };
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static object Ok(object value) => new { ok = true, value };
    private static object Fail(object error) => new { ok = false, error };
    private static object Conflict(MessageRating? current) => Fail(new { code = "version-conflict", current });
    private static object? SizeError(string? note) => note != null && Encoding.UTF8.GetByteCount(note) is > MaxNoteBytes and var bytes
        ? new { code = "note-too-large", maxBytes = MaxNoteBytes, actualBytes = bytes } : null;
    private static void CheckCategory(string? category)
    {
        if (category is not (null or "task-result" or "instruction-following" or "product-interaction" or
            "service-stability" or "resource-cost" or "security-privacy-permission" or "other"))
            throw new ArgumentException("Invalid feedback category.");
    }
}
