using Heron.Pregel;

internal static class TurnEngine
{
    // Keep only the status across the graph boundary. SDK messages can include response bodies.
    internal static int? RequestLimitStatus(Exception? error)
    {
        for (; error != null; error = error.InnerException)
        {
            int? status = error switch
            {
                System.ClientModel.ClientResultException response => response.Status,
                HttpRequestException http => (int?)http.StatusCode,
                _ => null
            };
            if (status is 402 or 429) return status;
        }
        return null;
    }

    public static async Task<Conversation> RunAsync(TurnRuntime runtime, TurnStore store, string state, string prompt,
        bool orchestrate, CancellationToken token)
    {
        var graph = new PregelGraphBuilder("maf-turn:v2");
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? providerFailure = null;
        var entry = graph.Node("manager", async (context, token) =>
        {
            try { await runtime.Execute(context, prompt, orchestrate, token); }
            catch (Exception e) when (e is ExternalAgentException or Heron.AI.MAF.AGUIProviderException)
            {
                providerFailure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e);
                throw;
            }
            catch (Exception e) when (RequestLimitStatus(e) is int status)
            {
                var failure = new HttpRequestException($"HTTP {status}", null, (System.Net.HttpStatusCode)status);
                providerFailure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure);
                throw failure;
            }
        });
        var compiled = graph.SetEntry(entry).Compile();
        var engine = new PregelEngine(new FilePregelCheckpointStore(state));
        var options = new PregelRunOptions(Observer: new FilePregelRunObserver(state));
        var id = new PregelRunId(store.ID);
        var result = await engine.GetStateAsync(id, token) == null
            ? await engine.StartAsync(compiled, id, options: options, cancellationToken: token)
            : await engine.ResumeAsync(compiled, id, options, token);
        if (result.Status != PregelRunStatus.Completed)
        {
            providerFailure?.Throw();
            throw new InvalidOperationException(result.Error?.Message ?? result.Status.ToString());
        }
        var committed = store.Commit();
        if (!runtime.Executed) runtime.Emit(committed.Answer);
        return committed;
    }
}
