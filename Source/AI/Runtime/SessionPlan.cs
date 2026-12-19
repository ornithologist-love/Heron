using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

internal sealed class SessionPlan
{
    internal const string ToolName = "update_plan";
    private const string StateKey = "Heron.AI.SessionPlan";
    private sealed record PlanStep(string Step, string Status);
    private sealed record Snapshot(string CallId, PlanStep[] Plan);
    private AgentSession? _session;

    public AIFunction Tool() => AIFunctionFactory.Create(Update, name: ToolName,
        description: "Replace the task plan with the full ordered list of steps and an optional explanation. " +
            "Each status must be pending, in_progress or completed. At most one step may be in_progress.");

    private string Update(PlanStep[] plan, string? explanation = null)
    {
        if (plan == null || plan.Any(item => item == null || string.IsNullOrWhiteSpace(item.Step) ||
            item.Status is not ("pending" or "in_progress" or "completed")) ||
            plan.Count(item => item.Status == "in_progress") > 1)
            throw new ArgumentException("Provide non-empty steps with status pending, in_progress or completed and at most one in_progress step.");

        var session = _session ?? throw new InvalidOperationException("No active plan session.");
        if (plan.All(item => item.Status == "completed"))
            session.StateBag.TryRemoveValue(StateKey);
        else
        {
            var callId = FunctionInvokingChatClient.CurrentContext?.CallContent.CallId ?? Guid.NewGuid().ToString("N");
            session.StateBag.SetValue(StateKey, new Snapshot(callId, plan), Bridge.Json);
        }
        return "Plan updated";
    }

    public void Bind(AgentSession session, InMemoryChatHistoryProvider? history)
    {
        _session = session;
        // The tool call already contains the full plan. Restore it only if a model switch or
        // compaction removed the call, keeping model-authored text at assistant authority.
        if (history == null || !session.StateBag.TryGetValue<Snapshot>(StateKey, out var saved, Bridge.Json) || saved == null) return;
        var messages = history.GetMessages(session);
        var marker = $"{StateKey}:{saved.CallId}";
        if (messages.Any(m => m.MessageId == marker || m.Contents.OfType<FunctionCallContent>()
            .Any(c => c.Name == ToolName && c.CallId == saved.CallId))) return;
        history.SetMessages(session, [.. messages, new ChatMessage(ChatRole.Assistant,
            "Previous task plan: " + JsonSerializer.Serialize(saved.Plan, Bridge.Json)) { MessageId = marker }]);
    }
}
