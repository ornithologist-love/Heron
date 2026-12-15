using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;

// DSH compaction-basic policy. MAF groups calls with their results and estimates prompt pressure.
#pragma warning disable MAAI001
internal sealed class ContextCompactor(int window, int output)
{
    private const int Headroom = 65_536;
    private const string Instruction = """
        Condense the conversation above into a structured checkpoint for the next assistant.
        Preserve the user's intent and corrections, technical decisions, exact file paths, changes,
        errors and fixes, outstanding work, current state and next steps. Merge earlier checkpoints,
        dropping stale details. Return only the checkpoint text. Do not call tools or take actions.
        """;
    private sealed record Checkpoint(int Count, string Digest, string Text);
    private readonly List<Checkpoint> _steps = [];
    public bool Changed => _steps.Count != 0;

    private static int Start(ChatMessage[] messages) =>
        messages.TakeWhile(m => m.Role == ChatRole.System).Count();

    // MAF changes source attribution when it moves a request into chat history.
    private static string Digest(IEnumerable<ChatMessage> messages) =>
        TurnStore.Hash(messages.Select(m => new { m.Role, m.Contents }));

    // The Harness keeps its own transcript during a tool loop. Reapply only matching prefixes,
    // ignoring the injected system head which is absent from the serialized session.
    public ChatMessage[] Apply(ChatMessage[] messages)
    {
        var start = Start(messages);
        foreach (var entry in _steps)
        {
            var end = start + entry.Count;
            if (end > messages.Length || Digest(messages[start..end]) != entry.Digest) continue;
            messages = [.. messages[..start], new ChatMessage(ChatRole.User,
                $"Earlier conversation checkpoint. Continue from the messages below.\n<compacted-summary>\n{entry.Text}\n</compacted-summary>"),
                .. messages[end..]];
        }
        return messages;
    }

    private sealed class Tail(int threshold, int retain, int keepMessages) : CompactionStrategy(index => index.TotalTokenCount >= threshold, null)
    {
        public int Kept { get; private set; }

        protected override ValueTask<bool> CompactCoreAsync(CompactionMessageIndex index,
            Microsoft.Extensions.Logging.ILogger? logger, CancellationToken cancellationToken)
        {
            var changed = false;
            var remaining = keepMessages;
            foreach (var group in index.Groups.Reverse())
            {
                if (group.Kind == CompactionGroupKind.System) break;
                if (remaining > 0 || Kept < retain)
                {
                    Kept += group.TokenCount;
                    remaining -= group.MessageCount;
                }
                else
                {
                    group.IsExcluded = true;
                    changed = true;
                }
            }
            return ValueTask.FromResult(changed);
        }
    }

    public async Task<ChatMessage[]> PrepareAsync(ChatMessage[] messages, IChatClient client, ChatOptions? options,
        string path, Action<UsageDetails> account, CancellationToken token, bool overflow = false, bool manual = false)
    {
        messages = Apply(messages);
        var available = window - output;
        // Small local windows cannot reserve the full DSH headroom.
        var reserve = available - Headroom > available * .16 ? Headroom : available / 5;
        var threshold = Math.Min((int)(window * .8), available - reserve);
        var retain = (int)(available * .16);
        var schema = options?.Tools?.OfType<AIFunctionDeclaration>().Sum(f =>
            (f.JsonSchema.GetRawText().Length + f.Name.Length + (f.Description?.Length ?? 0)) / 4) ?? 0;
        for (var attempt = 0; attempt <= 1; attempt++)
        {
            // TodoProvider appends a synthetic user message after the actual request.
            var lastUser = manual ? Array.FindLastIndex(messages, m => m.Role == ChatRole.User &&
                !m.Text.StartsWith("### Current todo list", StringComparison.Ordinal)) : -1;
            var tail = new Tail((overflow || manual) && attempt == 0 ? 0 : threshold - schema,
                manual ? 1 : Math.Max(1, retain), lastUser < 0 ? 0 : messages.Length - lastUser);
            var reduced = await tail.AsChatReducer().ReduceAsync(messages, token);
            var start = Start(messages);
            var end = messages.Length - reduced.Count() + start;
            if (end <= start || end == messages.Length) break;
            if (end == start + 1 && messages[start].Text.StartsWith("Earlier conversation checkpoint.", StringComparison.Ordinal)) break;
            var digest = Digest(messages[start..end]);
            var file = $"{path}-summary-{attempt}";
            var entry = TurnStore.Read<Checkpoint>(file);
            if (entry == null)
            {
                // Same model and prefix, no tool execution. Use the metered client outside the
                // Harness loop so the checkpoint is never streamed as the user's reply.
                var controls = options?.Clone() ?? new ChatOptions();
                controls.MaxOutputTokens = Math.Min(output, Headroom);
                controls.ToolMode = ChatToolMode.None;
                var response = await client.GetResponseAsync(
                    [.. messages[..end], new ChatMessage(ChatRole.User, Instruction)], controls, token);
                if (response.Usage != null) account(response.Usage);
                if (string.IsNullOrWhiteSpace(response.Text) || response.FinishReason == ChatFinishReason.Length ||
                    response.Messages.Any(m => m.Contents.Any(c => c is FunctionCallContent)))
                    throw new InvalidOperationException("Incomplete context checkpoint.");
                entry = new(end - start, digest, response.Text);
                TurnStore.Write(file, entry);
            }
            if (entry.Digest != digest || entry.Count != end - start)
                throw new InvalidDataException("Compaction input changed during recovery.");
            _steps.Add(entry);
            messages = Apply(messages);
        }
        return messages;
    }
}
#pragma warning restore MAAI001
