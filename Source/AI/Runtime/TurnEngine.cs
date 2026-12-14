using Heron.Pregel;

internal static class TurnEngine
{
    public static async Task<Conversation> RunAsync(TurnRuntime runtime, TurnStore store, string state, string prompt,
        bool orchestrate, CancellationToken token)
    {
        var graph = new PregelGraphBuilder("maf-turn:v2");
        var entry = graph.Node("manager", (context, token) => runtime.Execute(context, prompt, orchestrate, token));
        var compiled = graph.SetEntry(entry).Compile();
        var engine = new PregelEngine(new FilePregelCheckpointStore(state));
        var options = new PregelRunOptions(Observer: new FilePregelRunObserver(state));
        var id = new PregelRunId(store.ID);
        var result = await engine.GetStateAsync(id, token) == null
            ? await engine.StartAsync(compiled, id, options: options, cancellationToken: token)
            : await engine.ResumeAsync(compiled, id, options, token);
        if (result.Status != PregelRunStatus.Completed)
            throw new InvalidOperationException(result.Error?.Message ?? result.Status.ToString());
        var committed = store.Commit();
        if (!runtime.Executed) runtime.Emit(committed.Answer);
        return committed;
    }
}
