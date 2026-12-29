namespace Heron.Pregel.Tests;

[Anchor("Docs/pregel-authoring.md")]
public sealed class DslContractTests
{
    [Fact]
    public async Task Then_ResolvesAllFourNamedMethodShapes()
    {
        var steps = new PipelineSteps();
        var retry = new PregelRetryPolicy(MaxAttempts: 2);
        var graph = Pregel.Define<int>("dsl-overloads")
            .Then(steps.RecordSync)
            .Then(steps.RecordAsync).Retry(retry)
            .Then(steps.ToSeedSync)
            .Then(steps.ObserveResultSync)
            .Then(steps.ObserveResultAsync).Retry(retry)
            .Then(steps.IncrementSameTypeSync)
            .Then(steps.IncrementSameTypeAsync).Retry(retry)
            .Then(steps.FormatAsync)
            .Then(steps.SuffixSync).Retry(retry)
            .Compile();

        var result = await graph.RunAsync(10);

        result.Status.Should().Be(PregelRunStatus.Completed);
        graph.Read(result).Should().Be("12!");
        steps.Log.Should().Equal("sync:10", "async:10", "res-sync:10", "res-async:10");
    }

    [Fact]
    public async Task SameTypeSyncResultStep_WhenSkipped_PreservesCommittedResult()
    {
        var steps = new PipelineSteps();
        var graph = Pregel.Define<int>("dsl-same-type-sync-skip")
            .Then(steps.ToSeedSync)
            .Then(steps.IncrementSameTypeSync).When(value => value != 7, "skip increment for 7")
            .Then(steps.ObserveResultSync)
            .Compile();

        var result = await graph.RunAsync(7);

        result.Status.Should().Be(PregelRunStatus.Completed);
        graph.Read(result).Should().Be(7);
        steps.Log.Should().Equal("res-sync:7");
    }

    [Fact]
    public void TypeChangingNodes_RejectSkippingAndContinuingOnError()
    {
        var steps = new PipelineSteps();
        var flow = Pregel.Define<int>("required-result").Then(steps.FormatAsync);

        var skip = () => flow.When(_ => false);
        var continueOnError = () => flow.ContinueOnError();

        skip.Should().Throw<InvalidOperationException>();
        continueOnError.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task RetryAndContinueOnError_KeepTheLastCommittedValue()
    {
        var steps = new PipelineSteps();
        var graph = Pregel.Define<int>("failed-result")
            .Then(steps.IncrementSameTypeSync)
            .Then(steps.Fail).Retry(new(MaxAttempts: 2)).ContinueOnError()
            .Then(steps.ObserveResultSync)
            .Compile();

        var run = graph.Prepare(7);
        var result = await run.RunAsync();

        result.Status.Should().Be(PregelRunStatus.Completed);
        steps.Attempts.Should().Be(2);
        steps.Log.Should().Equal("res-sync:8");
        run.Read().Should().Be(8);
    }

    [Fact]
    public void ReturnIf_RejectsAnEarlyExitThatCannotSupplyTheFinalResult()
    {
        var steps = new PipelineSteps();
        var flow = Pregel.Define<int>("wrong-early-result")
            .Then(steps.IncrementSameTypeSync).ReturnIf(value => value > 0)
            .Then(steps.FormatAsync);
        var compileString = () => flow.Compile();
        compileString.Should().Throw<InvalidOperationException>().WithMessage("ReturnIf*final result*");

        var compileInt = () => flow.Then(steps.ParseSync).Compile();
        compileInt.Should().Throw<InvalidOperationException>().WithMessage("ReturnIf*final result*");
    }

    [Fact]
    public void Then_RejectsAnonymousNodes()
    {
        var flow = Pregel.Define<int>("anonymous-node");
        var define = () => flow.Then((int value, PregelNodeContext context, CancellationToken token) => value + 1);

        define.Should().Throw<PregelException>().Which.Code.Should().Be("unstable_task_method");
    }

    [Fact]
    public async Task Then_CanCommitNullAsAValue()
    {
        var steps = new PipelineSteps();
        var graph = Pregel.Define<string>("nullable-value").Then(steps.Clear).Compile();
        graph.Read(await graph.RunAsync("initial")).Should().BeNull();
    }

    private sealed class PipelineSteps
    {
        public List<string> Log { get; } = [];
        public int Attempts { get; private set; }

        public void RecordSync(int input, PregelNodeContext context, CancellationToken token) => Log.Add($"sync:{input}");

        public Task RecordAsync(int input, PregelNodeContext context, CancellationToken token)
        {
            Log.Add($"async:{input}");
            return Task.CompletedTask;
        }

        public int ToSeedSync(int input, PregelNodeContext context, CancellationToken token) => input;

        public void ObserveResultSync(int value, PregelNodeContext context, CancellationToken token) => Log.Add($"res-sync:{value}");

        public Task ObserveResultAsync(int value, PregelNodeContext context, CancellationToken token)
        {
            Log.Add($"res-async:{value}");
            return Task.CompletedTask;
        }

        public int IncrementSameTypeSync(int value, PregelNodeContext context, CancellationToken token) => value + 1;

        public Task<int> IncrementSameTypeAsync(int value, PregelNodeContext context, CancellationToken token) => Task.FromResult(value + 1);

        public Task<string> FormatAsync(int value, PregelNodeContext context, CancellationToken token) => Task.FromResult(value.ToString());

        public string SuffixSync(string value, PregelNodeContext context, CancellationToken token) => value + "!";

        public int ParseSync(string value, PregelNodeContext context, CancellationToken token) => int.Parse(value);

        public string? Clear(string value, PregelNodeContext context, CancellationToken token) => null;

        public int Fail(int value, PregelNodeContext context, CancellationToken token)
        {
            Attempts++;
            throw new IOException("synthetic failure");
        }
    }
}
