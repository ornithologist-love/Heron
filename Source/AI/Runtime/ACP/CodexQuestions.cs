using System.Text;
using System.Text.Json;

internal static partial class CodexAgent
{
    private const string QuestionReplyStart = "<send_user_message_question_reply>\n";

    // Native questions come in two distinct shapes. Never extract choices from rendered Markdown.
    private static UserQuestion[] ReadQuestions(JsonElement item, bool asynchronous)
    {
        if (!item.TryGetProperty("questions", out var entries) || entries.ValueKind != JsonValueKind.Array) return [];
        var result = new List<UserQuestion>();
        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object ||
                entry.TryGetProperty("isSecret", out var secret) && secret.ValueKind == JsonValueKind.True) return [];
            var id = asynchronous ? result.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) : Value(entry, "id");
            var title = Value(entry, asynchronous ? "title" : "question");
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(id)) return [];
            var options = new List<UserOption>();
            if (entry.TryGetProperty("options", out var choices) && choices.ValueKind != JsonValueKind.Null)
            {
                if (choices.ValueKind != JsonValueKind.Array) return [];
                foreach (var choice in choices.EnumerateArray())
                {
                    var label = asynchronous && choice.ValueKind == JsonValueKind.String ? choice.GetString() : Value(choice, "label");
                    if (string.IsNullOrWhiteSpace(label)) return [];
                    options.Add(new(label, Value(choice, "description")));
                }
            }
            result.Add(new(id, title, options.ToArray(), Value(entry, "header")));
        }
        return result.ToArray();
    }

    private static async Task RequestInputAsync(Connection rpc, JsonElement id, JsonElement data, ITurnChannel channel,
        CancellationToken token)
    {
        var questions = ReadQuestions(data, asynchronous: false);
        var response = channel.CanAskUser && questions.Length > 0 ? await channel.AskUserAsync(questions, token) : null;
        var answers = new Dictionary<string, object>();
        foreach (var answer in response ?? [])
            answers.Add(answer.ID, new { answers = string.IsNullOrWhiteSpace(answer.Custom) ? answer.Selected : [answer.Custom] });
        await rpc.SendAsync(new { id, result = new { answers } }, token);
    }

    // Codex associates asynchronous replies with the tool call and zero-based question index.
    // Bound provider-authored framing at a UTF-8 scalar boundary, as in the native client.
    internal static WebPrompt QuestionResponse(string itemID, UserQuestion[] questions, UserAnswer[] answers, string permission)
    {
        var entries = new List<object>();
        var preview = new List<string>();
        var plain = new List<string>();
        Span<byte> buffer = stackalloc byte[512];
        for (var i = 0; i < questions.Length; i++)
        {
            var answer = string.IsNullOrWhiteSpace(answers[i].Custom) ? answers[i].Selected.FirstOrDefault() : answers[i].Custom;
            if (string.IsNullOrWhiteSpace(answer)) continue;
            Encoding.UTF8.GetEncoder().Convert(questions[i].Question, buffer, true, out var chars, out _, out _);
            var question = questions[i].Question[..chars].Replace('\n', ' ').Replace('\r', ' ');
            var questionItemId = JsonSerializer.Serialize(new object[] { "request_user_input_async", itemID, i });
            if (Encoding.UTF8.GetByteCount(questionItemId) <= 512)
                entries.Add(new { questionItemId, question, answer });
            else plain.Add($"> {question}\n\n{answer}");
            preview.Add(answer);
        }
        if (entries.Count != 0)
            plain.Insert(0, QuestionReplyStart + JsonSerializer.Serialize(entries, Bridge.Json) +
                "\n</send_user_message_question_reply>");
        return new WebPrompt(Guid.NewGuid().ToString("D"), string.Join("\n\n", plain), Permission: permission)
            { AnswerPreview = string.Join("\n", preview) };
    }
}
