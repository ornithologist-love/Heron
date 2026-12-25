internal sealed partial class TurnRuntime
{
    // This small host-owned skill is part of the first request's instructions. It has no discovery dependency.
    internal const string OrchestrationMarker = "[Heron orchestration skill]";

    private static string OrchestrationGuide(bool targets) => "\n\n" + OrchestrationMarker + "\n" +
        "Use the orchestration tools already supplied for this turn; do not search for them or simulate delegates. " +
        "For independent work use Fanout. For a shared discussion with a fixed speaking order use GroupChat(topic, rounds). " +
        "For parallel multi-turn sessions, call Spawn for each distinct worker before waiting, then Wait for each task. " +
        "To continue a worker, use Spawn(task, worker) with the same name after Wait; the worker retains its own conversation. " +
        (targets ? "Use ListAgentTargets to resolve exact IDs for the requested providers/models. " +
            "Use Spawn(task, target, worker) to pin a worker to a model or executor; use ordered targets for Fanout and GroupChat. " +
            "A GroupChat seat receives the committed public replies from earlier speakers; do not substitute your own replies. " +
            "If a target is ambiguous, ask; if it is unavailable, report the failure without substituting or doing the work yourself. " +
            "Verify the execution receipts before claiming a model participated."
            : "If a requested execution target cannot be selected here, report that limit without substituting or doing the work yourself.") +
        "\n[End Heron orchestration skill]\n\n";
}
