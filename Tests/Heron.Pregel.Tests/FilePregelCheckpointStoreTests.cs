using System.Text.Json;

namespace Heron.Pregel.Tests;

[Anchor("Docs/pregel-engine.md")]
public sealed class FilePregelCheckpointStoreTests
{
    [Theory]
    [InlineData(null, true)]
    [InlineData("null", true)]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("\"false\"", null)]
    [InlineData("0", null)]
    public void ExecutionStarted_DecodesLegacyValuesAndRejectsInvalidTypes(string? value, bool? expected)
    {
        var field = value is null ? "" : $"\"ExecutionStarted\":{value},";
        var json = "{" + field + "\"RunId\":\"mock-run\",\"CheckpointId\":\"mock-checkpoint\"}";
        var deserialize = () => JsonSerializer.Deserialize<PregelCheckpoint>(json, FilePregelCheckpointStore.JsonOptions);

        if (expected is { } started)
            deserialize()!.ExecutionStarted.Should().Be(started);
        else
            deserialize.Should().Throw<JsonException>();
    }

    [Fact]
    public async Task DurableInterruptResumesTheSameInvocationWithANewAttemptAndTypedValue()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var calls = new List<(PregelInvocationId Invocation, PregelAttemptId Attempt, int Number)>();
            string? accepted = null;
            var builder = new PregelGraphBuilder("interrupt-resume");
            var node = builder.Node("approval", (context, _) =>
            {
                calls.Add((context.InvocationId, context.AttemptId, context.AttemptNumber));
                if (!context.HasResumeValue)
                {
                    context.Interrupt("waiting", 123);
                    return ValueTask.CompletedTask;
                }

                accepted = context.ResumeValue<string>();
                return ValueTask.CompletedTask;
            });
            var graph = builder.SetEntry(node).Compile();
            var first = new PregelEngine(new FilePregelCheckpointStore(directory));

            var interrupted = await first.StartAsync(graph);
            var engine = new PregelEngine(new FilePregelCheckpointStore(directory));
            var wrongResume = async () => await engine.ResumeWithValueAsync(graph, interrupted.RunId, "wrong", "continue");
            await wrongResume.Should().ThrowAsync<PregelException>()
                .Where(exception => exception.Code == "interrupt_id_mismatch");
            var completed = await engine.ResumeWithValueAsync(
                graph,
                interrupted.RunId,
                interrupted.Interrupt!.InterruptId,
                "continue");

            interrupted.Status.Should().Be(PregelRunStatus.Interrupted);
            completed.Status.Should().Be(PregelRunStatus.Completed);
            accepted.Should().Be("continue");
            calls.Select(call => call.Number).Should().Equal(1, 2);
            calls[0].Invocation.Should().Be(calls[1].Invocation);
            calls[0].Attempt.Should().NotBe(calls[1].Attempt);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(nameof(FilePregelStoreFaultPoint.BeforeOutcomeWrite), 2)]
    [InlineData(nameof(FilePregelStoreFaultPoint.AfterOutcomeWriteBeforeBarrier), 1)]
    [InlineData(nameof(FilePregelStoreFaultPoint.AfterBarrierCheckpointWriteBeforeManifest), 1)]
    [InlineData(nameof(FilePregelStoreFaultPoint.AfterManifestWriteBeforeOutcomeCleanup), 1)]
    public async Task CrashAtDurabilityBoundary_RecoversOnlyWholeCheckpoint(
        string faultPointName,
        int expectedExecutions)
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var faultPoint = Enum.Parse<FilePregelStoreFaultPoint>(faultPointName);
            var executions = 0;
            var runId = new PregelRunId($"fault-{faultPoint}");
            var builder = new PregelGraphBuilder($"fault-{faultPoint}");
            var node = builder.Node("node", (_, _) =>
            {
                executions++;
                return ValueTask.CompletedTask;
            });
            var graph = builder.SetEntry(node).Compile();
            var injector = new ThrowOnceFaultInjector(faultPoint);
            var firstEngine = new PregelEngine(new FilePregelCheckpointStore(directory, injector));

            var start = async () => await firstEngine.StartAsync(graph, runId);
            await start.Should().ThrowAsync<PregelException>()
                .Where(exception => exception.Code == "simulated_crash");

            var recoveredStore = new FilePregelCheckpointStore(directory);
            var durable = await recoveredStore.LoadLatestAsync(runId);
            durable.Should().NotBeNull();
            durable!.Status.Should().Be(PregelRunStatus.Running);
            await recoveredStore.CleanupConsumedOutcomesAsync(runId);

            var completed = await new PregelEngine(recoveredStore).ResumeAsync(graph, runId);

            completed.Status.Should().Be(PregelRunStatus.Completed);
            executions.Should().Be(expectedExecutions);

            // Only a complete checkpoint referenced by the recovered manifest is usable.
            var manifestPath = Directory.GetFiles(directory, "manifest.json", SearchOption.AllDirectories).Single();
            using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath));
            var checkpointFile = manifest.RootElement.GetProperty("CheckpointFile").GetString()!;
            var checkpointPath = Path.Combine(Path.GetDirectoryName(manifestPath)!, "checkpoints", checkpointFile);
            await File.WriteAllTextAsync(checkpointPath, "{");

            var load = async () => await new FilePregelCheckpointStore(directory).LoadLatestAsync(runId);

            await load.Should().ThrowAsync<PregelException>()
                .Where(exception => exception.Code == "store_read_failed");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string CreateTemporaryDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"heron-pregel-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }

    private sealed class ThrowOnceFaultInjector(FilePregelStoreFaultPoint selectedPoint)
        : IFilePregelStoreFaultInjector
    {
        private int _armed = 1;

        public ValueTask OnFaultPointAsync(
            FilePregelStoreFaultPoint faultPoint,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (faultPoint == selectedPoint && Interlocked.Exchange(ref _armed, 0) == 1)
            {
                throw new PregelException("simulated_crash", $"Crash at {faultPoint}.");
            }

            return ValueTask.CompletedTask;
        }
    }
}
