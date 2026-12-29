using System.Text;

namespace Heron.Pregel.Tests;

[Anchor("Docs/pregel-engine.md")]
public sealed class RunOutputTests
{

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 42)]
    public async Task CancellationExposesOnlyCommittedOutputAndStopsTheNextNode(bool insideNode, int expected)
    {
        using var cancel = new CancellationTokenSource();
        var builder = new PregelGraphBuilder("cancel-pending-output");
        var output = builder.Output("output", 0);
        var node = builder.Node("cancel-with-write", (context, token) =>
        {
            context.Write(output, 42);
            cancel.Cancel();
            if (insideNode) token.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        });
        var next = builder.Node("next", (_, _) => throw new InvalidOperationException("unexpected second node"));
        var graph = builder.SetEntry(node).AddEdge(node, next).Compile();
        var engine = new PregelEngine();
        var result = await engine.StartAsync(graph, cancel.Token);
        Assert.Equal(PregelRunStatus.Cancelled, result.Status);
        Assert.Equal(expected, graph.Read(result, output));
        Assert.Equal(PregelRunStatus.Cancelled, (await engine.GetStateAsync(result.RunId))!.Status);
    }

    [Fact]
    public async Task CancellationWhileWaitingForRetry_ReturnsCancelled()
    {
        using var cancel = new CancellationTokenSource();
        var graph = Pregel.Define("retry-cancellation").Then(Fail)
            .Retry(new(3, TimeSpan.FromSeconds(30))).Compile();
        var observer = new Observer(value => { if (value.Kind == "node.finished") cancel.Cancel(); });
        var result = await graph.RunAsync(PregelUnit.Value, new(Observer: observer), cancel.Token);
        Assert.Equal(PregelRunStatus.Cancelled, result.Status);
    }

    [Fact]
    public async Task LocalRunner_EmitsBeforeProcessExits_AndCancellationReapsProcess()
    {
        var folder = Path.Combine(Path.GetTempPath(), "pregel-output-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var text = new StringBuilder();
            var runner = new LocalToolExecutionRunner();
            ToolExecution execution = OperatingSystem.IsWindows()
                ? NewPSExecution("[Console]::Write('ready'); Start-Sleep -Seconds 30")
                : NewBashExecution("printf ready; exec sleep 30");
            var task = runner.ExecuteAsync(execution,
                (chunk, source) => { if (source == "stdout") { text.Append(chunk); if (text.ToString().Contains("ready")) seen.TrySetResult(); } }, cancel.Token).AsTask();
            await seen.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(task.IsCompleted);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        }
        finally { Directory.Delete(folder, true); }
    }

    private static void Fail(PregelUnit _, PregelNodeContext context, CancellationToken token) =>
        throw new InvalidOperationException("retry me");

    private sealed class Observer(Action<PregelRunEvent>? callback = null) : IPregelRunObserver
    {
        public List<PregelRunEvent> Events { get; } = [];
        public void OnEvent(PregelRunEvent value) { Events.Add(value); callback?.Invoke(value); }
    }
}
