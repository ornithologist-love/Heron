namespace Heron.Pregel.Tests;

[Anchor("Docs/pregel-authoring.md")]
public sealed class RouteDslContractTests
{
    [Fact]
    public void Conditions_KeepTheHistoricalGraphFingerprint()
    {
        var nodes = new ResultNodes();
        var graph = Pregel.Define<int>("condition-fingerprint")
            .Then(nodes.Identity).When(value => value != 0, "zero").ReturnIf(value => value > 0)
            .Then(nodes.Double)
            .Compile();

        graph.Compiled.Definition.Fingerprint.Should().Be("8ff5ad357ff1ed53aab9289abe43ff591cb63ef189f88eee920b38e3eed32ebf");
    }

    [Fact]
    public async Task WhenFalse_SkipsBodyWithoutWriting_AndContinuesWithTheSkipReason()
    {
        const int initialValue = 17;
        const string skipReason = "optional step disabled";
        var nodes = new ConditionalNodes();
        var graph = Pregel.Define<int>("when-skip-contract").Stage("optional", "Optional", stage => stage
            .Then(nodes.Write).When(_ => false, skipReason)
            .ReturnIf(_ => throw new InvalidOperationException("skipped nodes do not evaluate ReturnIf"))
            .Then(nodes.Observe)).Compile();
        var store = new InMemoryPregelCheckpointStore();

        var result = await graph.Prepare(initialValue, new() { Engine = new PregelEngine(store) }).RunAsync();
        var history = await store.LoadHistoryAsync(result.RunId);

        result.Status.Should().Be(PregelRunStatus.Completed);
        nodes.BodyRan.Should().BeFalse();
        nodes.Observed.Should().Be(initialValue, "a skipped node must not publish output and must still trigger its successor");
        history.SelectMany(checkpoint => checkpoint.CommittedOutcomes)
            .Where(outcome => outcome.Invocation.NodeId == Pregel.NodeId(nodes.Write))
            .Select(outcome => outcome.Outcome).OfType<PregelInvocationOutcome.Skipped>()
            .Should().Contain(outcome => outcome.Reason == skipReason, "skipping must retain its declared reason");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReturnIf_CommitsTheCurrentResult_AndOnlyStopsWhenItsPredicateMatches(bool stopEarly)
    {
        var input = stopEarly ? -11 : 11;
        var nodes = new ResultNodes();
        var graph = Pregel.Define<int>("fast-return-contract")
            .Stage("check", "Check", stage => stage.Then(nodes.Negate).ReturnIf(value => value > 0))
            .Stage("next", "Next", stage => stage.Then(nodes.Double))
            .Compile();
        var run = graph.Prepare(input);

        var result = await run.RunAsync();

        result.Status.Should().Be(PregelRunStatus.Completed);
        nodes.NextRan.Should().Be(!stopEarly, "ReturnIf must suppress successors only when its predicate matches");
        run.Read().Should().Be(stopEarly ? -input : -2 * input, "the result must be committed even when the flow ends early");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Conditions_RejectStateWritesAndFlowCommands(bool afterNode, bool issueCommand)
    {
        var builder = new PregelGraphBuilder("pure-node-condition");
        var output = builder.Output("output", 0);
        var node = builder.Node("node", (context, _) =>
        {
            context.Write(output, 1);
            return ValueTask.CompletedTask;
        });
        bool Condition(PregelNodeContext context)
        {
            if (issueCommand) context.End();
            else context.Write(output, 2);
            return true;
        }
        if (afterNode) builder.ConfigureReturnIf(node, Condition);
        else builder.When(node, Condition);
        var graph = builder.SetEntry(node).Compile();

        var result = await new PregelEngine().StartAsync(graph);

        result.Status.Should().Be(PregelRunStatus.Failed);
        result.Error!.Code.Should().Be(afterNode ? "invalid_route_selector" : "invalid_node_condition");
        graph.Read(result, output).Should().Be(0);
    }

    [Fact]
    public async Task ReturnIf_YieldsToAnInterruptAndCommitsTheResultAfterResume()
    {
        var nodes = new ResultNodes();
        var evaluations = 0;
        var graph = Pregel.Define<int>("interrupt-before-return")
            .Then(nodes.InterruptOnce).ReturnIf(value => { evaluations++; return value > 0; })
            .Then(nodes.Double)
            .Compile();
        var engine = new PregelEngine();

        var interrupted = await graph.RunAsync(1, new() { Engine = engine });
        interrupted.Status.Should().Be(PregelRunStatus.Interrupted);
        evaluations.Should().Be(0);
        graph.Read(interrupted).Should().Be(1);

        var completed = await engine.ResumeAsync(graph.Compiled, interrupted.RunId, interrupted.Interrupt!.InterruptId);
        completed.Status.Should().Be(PregelRunStatus.Completed);
        evaluations.Should().Be(1);
        graph.Read(completed).Should().Be(2);
        nodes.NextRan.Should().BeFalse();
    }

    private sealed class ConditionalNodes
    {
        public bool BodyRan { get; private set; }
        public int? Observed { get; private set; }

        public int Write(int value, PregelNodeContext context, CancellationToken token)
        {
            BodyRan = true;
            return value + 1;
        }

        public void Observe(int value, PregelNodeContext context, CancellationToken token) => Observed = value;
    }

    private sealed class ResultNodes
    {
        public bool NextRan { get; private set; }

        public int Identity(int input, PregelNodeContext context, CancellationToken token) => input;

        public int Negate(int input, PregelNodeContext context, CancellationToken token) => -input;

        public int InterruptOnce(int input, PregelNodeContext context, CancellationToken token)
        {
            if (!context.HasResumeValue) context.Interrupt("review");
            return input + 1;
        }

        public int Double(int value, PregelNodeContext context, CancellationToken token)
        {
            NextRan = true;
            return value + value;
        }
    }
}
