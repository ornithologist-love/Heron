namespace Heron.Pregel.Tests;

[Anchor("Docs/pregel-engine.md#运行时子图")]
public sealed class RuntimeChildTests
{
    [Fact]
    public async Task RestoringParentRebuildsChildFromFirstPlanAndReusesCommittedResult()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var fault = new StopParentWrite();
            var options = new PregelRunOptions(MaxDegreeOfParallelism: 1, Observer: new FilePregelRunObserver(directory.FullName));
            var id = new PregelRunId("parent");
            var calls = new List<string>();
            string[] names = ["red", "green"];
            var builder = new PregelGraphBuilder("parent");
            var answer = builder.Output("answer", "");
            var parent = builder.Node("manager", async (context, token) =>
            {
                var child = await context.RunChildAsync<string[], string>("slot", "colors",
                    _ => ValueTask.FromResult(names), (graph, plan) =>
                    {
                        var value = graph.Output("value", "");
                        NodeRef<PregelUnit>? previous = null;
                        foreach (var name in plan)
                        {
                            var current = graph.Node(name, (step, _) =>
                            {
                                calls.Add(name);
                                step.Write(value, step.Read(value) + name);
                                return ValueTask.CompletedTask;
                            });
                            if (previous == null) graph.SetEntry(current);
                            else graph.AddEdge(previous, current);
                            previous = current;
                        }
                        return value;
                    }, token);
                context.Write(answer, child);
                fault.Armed = true;
            });
            var graph = builder.SetEntry(parent).Compile();
            var engine = new PregelEngine(new FilePregelCheckpointStore(directory.FullName, fault));
            var crash = await Assert.ThrowsAsync<IOException>(() => engine.StartAsync(graph, id, options: options)
                .AsTask().WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.Equal("stop", crash.Message);

            var original = names;
            names = ["different"];
            var restored = await new PregelEngine(new FilePregelCheckpointStore(directory.FullName))
                .ResumeAsync(graph, id, options);
            Assert.True(restored.Status == PregelRunStatus.Completed, restored.Error?.Message);
            Assert.Equal(string.Concat(original), graph.Read(restored, answer));
            Assert.Equal(original, calls);
        }
        finally { directory.Delete(true); }
    }

    private sealed class StopParentWrite : IFilePregelStoreFaultInjector
    {
        public bool Armed { get; set; }
        public ValueTask OnFaultPointAsync(FilePregelStoreFaultPoint point, CancellationToken cancellationToken)
        {
            if (Armed && point == FilePregelStoreFaultPoint.BeforeOutcomeWrite) throw new IOException("stop");
            return ValueTask.CompletedTask;
        }
    }
}
