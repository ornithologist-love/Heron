using Heron.Pregel;

namespace Heron.Pregel.Automation;

internal sealed class HostMutationRunner(PregelEngine engine, CompiledPregelGraph graph, IPregelMutationRunner? remote,
    PregelError? rejectNodeInterruptsWith = null) : IPregelMutationRunner
{
    public ValueTask<PregelMutationExecutionResult> ExecuteAsync(PregelMutationExecutionRequest request,
        IPregelRunObserver observer, CancellationToken cancellationToken, CancellationToken finalizationCancellationToken)
    {
        if (!AutomationSubgraphScript.IsCurrentMachine(request.Target))
        {
            if (remote != null)
                return remote.ExecuteAsync(request, observer, cancellationToken, finalizationCancellationToken);
            throw new PregelException("mutation_runner_missing", $"没有为子图目标“{request.Target}”配置执行器。");
        }

        var runDirectory = observer.GetRunDirectory(new PregelRunId(request.ParentRunId))
            ?? throw new InvalidOperationException("父运行没有工作目录。");
        var files = new FilePregelRunObserver(Path.Combine(runDirectory, "instances"));
        var options = new PregelRunOptions(Observer: new CompositePregelRunObserver(files, observer),
            FinalizationCancellationToken: finalizationCancellationToken)
        {
            MutationRunner = this,
            ResourceQueueTimeout = request.ResourceQueueTimeout,
            RejectNodeInterruptsWith = rejectNodeInterruptsWith
        };
        // The direct call keeps the ambient resource lease. The request also carries its encoded context.
        return engine.RunMutationAsync(graph, request, options, cancellationToken);
    }
}
