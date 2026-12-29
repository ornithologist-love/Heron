using System.Collections.Concurrent;

namespace Heron.Pregel.Tests;

[Anchor("Docs/pregel-authoring.md")]
public sealed class CollectionBranchTests
{
    [Fact]
    public async Task LeadingWhen_GatesTheWholeFixedBranch_WhileLaterWhenStillGatesItsOwnNode()
    {
        const string reason = "not selected";
        var steps = new FixedSteps();
        var store = new InMemoryPregelCheckpointStore();
        var graph = Pregel.Define<bool>("leading-when")
            .Stage("tools", "Tools", stage => stage.Parallel(
                node => node.When(selected => selected, reason)
                    .Then(steps.DetectNode).Then(steps.VerifyNode),
                git => git.When(_ => true, "never")
                    .Then(steps.DetectGit).Then(steps.InstallGit).When(_ => false, "already installed"))
                .Then(steps.Join))
            .Compile();

        var result = await graph.Prepare(false, new() { Engine = new PregelEngine(store) }).RunAsync();
        var outcomes = (await store.LoadHistoryAsync(result.RunId)).SelectMany(checkpoint => checkpoint.CommittedOutcomes).ToArray();

        result.Status.Should().Be(PregelRunStatus.Completed);
        steps.Ran.Should().BeEquivalentTo("detect-git");
        steps.Joined.Should().BeTrue("a gated branch must still arrive at the join");
        foreach (var id in new[] { Pregel.NodeId(steps.DetectNode), Pregel.NodeId(steps.VerifyNode) })
            outcomes.Where(outcome => outcome.Invocation.NodeId == id)
                .Select(outcome => outcome.Outcome).OfType<PregelInvocationOutcome.Skipped>()
                .Should().Contain(outcome => outcome.Reason == reason);
    }

    [Fact]
    public void LeadingWhen_WithoutAnyNodeAfterIt_IsRejected()
    {
        var steps = new FixedSteps();
        var build = () => Pregel.Define<bool>("empty-branch")
            .Stage("tools", "Tools", stage => stage.Parallel(
                left => left.When(_ => true, "never"),
                right => right.Then(steps.DetectGit)))
            .Compile();

        build.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task CollectionBranch_WithSteps_RunsEachItemAsItsOwnChild_AndLeadingWhenSkipsOnlyThatItem()
    {
        var ran = new ConcurrentBag<string>();
        var steps = new BranchSteps(ran);
        var graph = Pregel.Define<Run>("inline").Then(Plan)
            .ForEach("units", run => run.Units, unit => unit.Scene, unit => unit
                .When(item => item.Tier != "low", "low tier")
                .Then(steps.Prepare)
                .Then(steps.Publish), PregelMutationMode.Parallel)
            .Then(Count)
            .Compile();

        var result = await graph.RunAsync(new Run([new("city", "epic"), new("forest", "low")]));

        result.Status.Should().Be(PregelRunStatus.Completed);
        ran.Should().BeEquivalentTo("prepare:city", "publish:city");
        graph.Read(result).Should().Be(2, "a collection branch without a result keeps the upstream result");
    }

    [Fact]
    public async Task CollectionBranch_WithAResult_CollectsOnlyExecutedItemsInOrder()
    {
        var store = new InMemoryPregelCheckpointStore();
        var child = Pregel.Define<Unit>("report").Then(Report).Compile();
        var graph = Pregel.Define<Run>("daily").Then(Plan)
            .Map("reports", run => run.Units, unit => unit.Scene, unit => unit
                .When(item => item.Tier == "epic", "low tier").Graph("report", child))
            .Compile();

        var input = new Run([new("city", "epic"), new("forest", "low"), new("river", "epic")]);
        var result = await graph.Prepare(input, new() { Engine = new PregelEngine(store) }).RunAsync();
        var expansion = result.Checkpoint.Mutations.Should().ContainSingle().Which;
        var skipped = expansion.Instances.Single(item => item.Key == "forest");
        var outcomes = (await store.LoadHistoryAsync(result.RunId)).SelectMany(x => x.CommittedOutcomes);

        result.Status.Should().Be(PregelRunStatus.Completed);
        graph.Read(result).Items.Should().Equal("city/epic", "river/epic");
        (await store.LoadLatestAsync(skipped.ChildRunId, CancellationToken.None)).Should().BeNull();
        outcomes.Where(x => x.Invocation.NodeId == skipped.NodeId).Select(x => x.Outcome)
            .OfType<PregelInvocationOutcome.Skipped>().Should().Contain(x => x.Reason == "low tier");
    }

    [Fact]
    public async Task SkipIf_CannotChangeAnAlreadyCompiledGraph()
    {
        var child = Pregel.Define<Unit>("report").Then(Report).Compile();
        var chain = Pregel.Define<Unit>("daily").Then(ReportInput).Graph("report", child);
        var graph = chain.Compile();

        var mutate = () => chain.SkipIf(_ => "too late");
        mutate.Should().Throw<InvalidOperationException>();
        graph.Compiled.Definition.Mutations.Should().ContainSingle().Which.HasResultSkipCondition.Should().BeFalse();
        graph.Read(await graph.RunAsync(new Unit("city", "epic"))).Should().Be("city/epic");
    }

    [Fact]
    public void SkipIf_NotDirectlyAfterAGraphCall_IsRejected()
    {
        var build = () => Pregel.Define<Run>("misplaced").Then(Plan).SkipIf(_ => "never");

        build.Should().Throw<InvalidOperationException>();
    }

    private sealed record Run(Unit[] Units);

    private sealed record Unit(string Scene, string Tier);

    private sealed class FixedSteps
    {
        public ConcurrentBag<string> Ran { get; } = [];
        public bool Joined { get; private set; }
        public void DetectNode(bool input, PregelNodeContext context, CancellationToken token) => Ran.Add("detect-node");
        public void VerifyNode(bool input, PregelNodeContext context, CancellationToken token) => Ran.Add("verify-node");
        public void DetectGit(bool input, PregelNodeContext context, CancellationToken token) => Ran.Add("detect-git");
        public void InstallGit(bool input, PregelNodeContext context, CancellationToken token) => Ran.Add("install-git");
        public void Join(bool input, PregelNodeContext context, CancellationToken token) => Joined = true;
    }

    private sealed class BranchSteps(ConcurrentBag<string> ran)
    {
        public Task Prepare(Unit item, PregelNodeContext context, CancellationToken token)
        {
            ran.Add("prepare:" + item.Scene);
            return Task.CompletedTask;
        }

        public Task Publish(Unit item, PregelNodeContext context, CancellationToken token)
        {
            ran.Add("publish:" + item.Scene);
            return Task.CompletedTask;
        }
    }

    private static Run Plan(Run run, PregelNodeContext context, CancellationToken token) => run;

    private static Unit ReportInput(Unit unit, PregelNodeContext context, CancellationToken token) => unit;

    private static string Report(Unit unit, PregelNodeContext context, CancellationToken token) => $"{unit.Scene}/{unit.Tier}";

    private static Task<int> Count(Run run, PregelNodeContext context, CancellationToken token) => Task.FromResult(run.Units.Length);
}
