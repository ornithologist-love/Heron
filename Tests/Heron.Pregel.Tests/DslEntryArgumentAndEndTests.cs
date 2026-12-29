namespace Heron.Pregel.Tests;

[Anchor("Docs/pregel-engine.md")]
public sealed class DslEntryArgumentAndEndTests
{

    [Fact]
    public async Task ContextEnd_InMiddleNode_StopsTheChainAndCompletes()
    {
        var observed = new List<string>();
        var tasks = new DslTasks(observed, endAtSecond: true);
        var graph = Pregel
            .Define<string>("flow-end-middle")
            .Then(tasks.First)
            .Then(tasks.Second)
            .Then(tasks.Third)
            .Compile();

        var result = await graph.RunAsync("A");

        result.Status.Should().Be(PregelRunStatus.Completed);
        result.Error.Should().BeNull();
        observed.Should().Equal("A", "A");
    }

    [Fact]
    [Anchor("Docs/pregel-engine.md#实现现状")]
    public async Task OnlyValidatedVariablesCreateARunAndTheirValuesSurviveRecovery()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"heron-pregel-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var observed = new List<string>();
            var builder = new PregelGraphBuilder("variable-resume");
            var path = builder.Variable<string>("path");
            var first = builder.Node("first", (context, _) => { observed.Add(context.Read(path)); return ValueTask.CompletedTask; });
            var second = builder.Node("second", (context, _) => { observed.Add(context.Read(path)); return ValueTask.CompletedTask; });
            var graph = builder.SetEntry(first).AddEdge(first, second).Compile();
            var runId = new PregelRunId("variable-resume-run");

            var store = new FilePregelCheckpointStore(directory);
            var engine = new PregelEngine(store);
            var unknown = new PregelGraphBuilder("other-graph").Variable<int>("unknown");
            var missing = () => engine.StartAsync(graph, runId, new PregelVariables()).AsTask();
            var extra = () => engine.StartAsync(graph, runId, new PregelVariables().Set(path, "Kept").Set(unknown, 3)).AsTask();
            (await missing.Should().ThrowAsync<PregelException>()).Which.Code.Should().Be("missing_graph_variable");
            (await extra.Should().ThrowAsync<PregelException>()).Which.Code.Should().Be("unknown_graph_variable");
            (await store.LoadLatestAsync(runId)).Should().BeNull();

            var firstRun = async () => await new PregelEngine(new FilePregelCheckpointStore(directory, new ThrowOnceAfterOutcome()))
                .StartAsync(graph, runId, new PregelVariables().Set(path, "Kept"));
            await firstRun.Should().ThrowAsync<PregelException>()
                .Where(exception => exception.Code == "simulated_crash");

            var resumed = await new PregelEngine(new FilePregelCheckpointStore(directory)).ResumeAsync(graph, runId);

            resumed.Status.Should().Be(PregelRunStatus.Completed);
            observed.Should().Equal("Kept", "Kept");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class ThrowOnceAfterOutcome : IFilePregelStoreFaultInjector
    {
        private int _armed = 1;

        public ValueTask OnFaultPointAsync(FilePregelStoreFaultPoint faultPoint, CancellationToken cancellationToken)
        {
            if (faultPoint == FilePregelStoreFaultPoint.AfterOutcomeWriteBeforeBarrier
                && Interlocked.Exchange(ref _armed, 0) == 1)
            {
                throw new PregelException("simulated_crash", "Crash after End outcome was persisted.");
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class DslTasks(List<string> observed, bool endAtSecond = false)
    {
        public void First(string value, PregelNodeContext context, CancellationToken token) => observed.Add(value);

        public void Second(string value, PregelNodeContext context, CancellationToken token)
        {
            observed.Add(value);
            if (endAtSecond) context.End();
        }

        public void Third(string value, PregelNodeContext context, CancellationToken token) => observed.Add(value);
    }
}
