using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;

internal sealed record UserOption(string Label,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description = null);
internal sealed record UserQuestion(string ID, string Question,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UserOption[]? Options = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Header = null,
    bool MultiSelect = false, bool AllowCustom = true,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Detail = null, bool Required = false);
internal sealed record UserAnswer(string ID, string[] Selected,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Custom = null);
internal sealed record QuestionReply(string Challenge, [property: JsonRequired] UserAnswer[]? Answers);

internal sealed record QuestionRequest(string ID, string Turn, UserQuestion[] Questions)
{
    internal static bool Supported(UserQuestion[] questions) =>
        questions.Length is > 0 and <= 64 && questions.All(q =>
            !string.IsNullOrWhiteSpace(q.ID) && !string.IsNullOrWhiteSpace(q.Question) &&
            (q.Options is not { Length: > 0 } options ? q.AllowCustom :
                options.All(o => !string.IsNullOrWhiteSpace(o.Label)) &&
                options.DistinctBy(o => o.Label).Count() == options.Length)) &&
        questions.DistinctBy(q => q.ID).Count() == questions.Length;

    internal bool Accepts(UserAnswer[] answers)
    {
        if (answers.Length != Questions.Length) return false;
        for (var i = 0; i < Questions.Length; i++)
        {
            var q = Questions[i];
            var a = answers[i];
            if (a == null || a.ID != q.ID || a.Selected == null || a.Custom?.Length > 100_000 ||
                a.Selected.Length > (q.Options?.Length ?? 0) ||
                a.Selected.Distinct().Count() != a.Selected.Length ||
                a.Selected.Any(label => q.Options?.Any(o => o.Label == label) != true)) return false;
            var custom = !string.IsNullOrWhiteSpace(a.Custom);
            var count = a.Selected.Length + (custom ? 1 : 0);
            if (custom && !q.AllowCustom || count == 0 && q.Required || count > 1 && !q.MultiSelect) return false;
        }
        return true;
    }
}

internal sealed partial class WebChat
{
    // Only the live chat owns the challenge. Neither a fork nor replay of a tool row can recreate it.
    private sealed record Interaction(QuestionRequest Request, string Model, string Permission,
        TaskCompletionSource<UserAnswer[]?>? Waiter, string? CodexItem = null)
    {
        internal bool Sending;
    }
    private readonly List<Interaction> _questions = [];
    internal QuestionRequest? PendingQuestion => _questions.FirstOrDefault()?.Request;

    internal async Task<UserAnswer[]?> AskUserAsync(BrowserRun run, UserQuestion[] questions, CancellationToken token)
    {
        if (!run.CanAskUser || !QuestionRequest.Supported(questions)) return null;
        var waiter = new TaskCompletionSource<UserAnswer[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var interrupt = new CancellationTokenSource();
        using var registration = interrupt.Token.Register(() => waiter.TrySetResult(null));
        var call = "question-" + Guid.NewGuid().ToString("N");
        var pending = new Interaction(new(Guid.NewGuid().ToString("N"), run.ID, questions), Document.Model, Permission, waiter);
        lock (Sync)
        {
            token.ThrowIfCancellationRequested();
            if (_active != run) return null;
            _questions.Add(pending);
            run.TrackCall(call, interrupt);
            run.ToolRow(call, "ask_user_question", "waiting", null, null,
                JsonSerializer.Serialize(new { questions }, Bridge.Json), null);
        }
        UserAnswer[]? answers = null;
        try
        {
            answers = await waiter.Task.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            return answers;
        }
        finally
        {
            lock (Sync)
            {
                _questions.Remove(pending);
                run.TrackCall(call, null);
                if (_active == run)
                {
                    var output = answers == null ? (token.IsCancellationRequested ? "ASK_ABORTED" : "ASK_CANCELLED") :
                        JsonSerializer.Serialize(new { answers }, Bridge.Json);
                    run.ToolRow(call, "ask_user_question", answers == null ? "interrupted" : "completed", null, null, null, output);
                }
                Changed();
            }
        }
    }

    // An asynchronous Codex message has no JSON-RPC request to unblock. It remains answerable
    // after successful completion, until another turn replaces its native conversation context.
    internal void OfferQuestion(BrowserRun run, string itemID, UserQuestion[] questions)
    {
        lock (Sync)
        {
            if (_active != run || run.Lifetime.IsCancellationRequested) return;
            _questions.Add(new(new(Guid.NewGuid().ToString("N"), run.ID, questions), Document.Model, Permission, null, itemID));
            Changed();
        }
    }

    internal async Task<IResult> AnswerAsync(string turn, QuestionReply reply, HttpRequest request,
        Workspaces workspaces, WebModels models)
    {
        var access = settings.Access(request.HttpContext);
        Interaction pending;
        BrowserRun? run;
        WebPrompt message;
        lock (Sync)
        {
            ValidateControl(access);
            run = _active;
            if (_questions.FirstOrDefault() is not { } current || current.Sending ||
                current.Request.Turn != turn || current.Request.ID != reply.Challenge ||
                run?.Lifetime.IsCancellationRequested == true || Document.Archived || Deleted)
                return Results.Conflict();
            if (reply.Answers != null && !current.Request.Accepts(reply.Answers)) return Results.BadRequest();
            if (current.Waiter != null)
                return current.Waiter.TrySetResult(reply.Answers) ? Results.NoContent() : Results.Conflict();
            if (reply.Answers == null || reply.Answers.All(a => a.Selected.Length == 0 && string.IsNullOrWhiteSpace(a.Custom)))
            {
                _questions.Remove(current);
                Changed();
                return Results.NoContent();
            }
            access.RequireHost();
            if (current.Model != Document.Model || current.Permission != Permissions.Effective(access)) return Results.Conflict();
            message = access.Admit(CodexAgent.QuestionResponse(current.CodexItem!, current.Request.Questions, reply.Answers, current.Permission));
            pending = current;
            pending.Sending = true;
        }
        try
        {
            if (run == null || !await run.SteerAsync("main", message))
            {
                // Only a definite miss may start a follow-up, using normal turn admission and lock order.
                lock (workspaces.Sync)
                lock (Sync)
                {
                    if (!_questions.Contains(pending) || Document.Model != pending.Model || Document.Archived) return Results.Conflict();
                    workspaces.Start(this, message with { Mode = "queue" }, models, request, turn);
                }
            }
            lock (Sync)
            {
                _questions.Remove(pending);
                Changed();
            }
            return Results.NoContent();
        }
        finally { lock (Sync) pending.Sending = false; }
    }
}
