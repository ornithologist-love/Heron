using Heron.AI.Workflow;
using Heron.Pregel;
using Xunit;

namespace Heron.AI.Tests;

[Anchor("Docs/pregel.md#agent-编排工具")]
public sealed class AgentWorkflowTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();

    private static string CountFruit(AgentGraphInput input, PregelNodeContext context, CancellationToken token)
    {
        context.Log("count fruit");
        return input.RootRunId.Value + "/" + input.Task.Length;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelegatedGraphReceivesRootRunAndCannotTakeOwnership(bool compiled)
    {
        var builder = new PregelGraphBuilder("dispatch");
        var root = builder.Node("root", async (context, token) =>
        {
            var graph = new AgentGraphDefinition("fruit", "fruit:v1", "Count fruit", (child, input) =>
            {
                var output = child.Output("result", "");
                child.SetEntry(child.Node("count", (node, _) =>
                {
                    node.Write(output, input.RootRunId.Value + "/" + input.Task.Length);
                    return ValueTask.CompletedTask;
                }));
                return output;
            });
            if (compiled)
                graph = AgentGraphDefinition.FromGraph("fruit", "fruit:v2", "Count fruit",
                    Heron.Pregel.Pregel.Define<AgentGraphInput>("count").Then(CountFruit).Compile(), input => input, text => text);
            var agents = new Dictionary<string, AgentHandler> { [graph.Name] = graph.Bind(context) };
            await using var tools = new AgentWorkflowTools(context, "manager", agents, () => "call", graphs: agents.Keys);
            var reply = await tools.Wait(tools.Spawn("fruit", "pear", token), token);
            Assert.Equal(context.RunId.Value + "/4", Assert.Single(reply.Messages).Text);
            await Assert.ThrowsAsync<ArgumentException>(() => tools.Handoff("fruit", "pear", token));
        });
        var options = new PregelRunOptions(MaxDegreeOfParallelism: 1, Observer: new FilePregelRunObserver(_directory.FullName));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var result = await new PregelEngine().StartAsync(builder.SetEntry(root).Compile(), options, stop.Token);
        Assert.True(result.Status == PregelRunStatus.Completed, result.Error?.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandoffTransfersAuthorityOnlyAfterTheDelegateSucceeds(bool denied)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Run(async (tools, token) =>
        {
            var id = tools.Spawn("a", "inspect", token);
            release.SetResult();
            var reply = await tools.Wait(id, token);
            Assert.Equal("a", Assert.Single(reply.Messages).Agent);
            var transfer = await tools.Handoff("b", "continue", token);
            if (denied)
            {
                Assert.Null(tools.Transfer);
                Assert.Equal("origin", transfer.Owner);
                var fanout = await tools.Fanout(["a", "b"], "inspect", token);
                Assert.Equal("inspect", fanout.Messages.Single(m => m.Agent == "a").Text);
                Assert.Equal("tool_denied", fanout.Messages.Single(m => m.Agent == "b").Error);
                return;
            }
            Assert.Equal("b", transfer.Owner);
            Assert.Equal(transfer, tools.Transfer);
            Assert.Throws<InvalidOperationException>(() => tools.Spawn("a", "inspect", token));
        }, async (turn, token) =>
        {
            await release.Task.WaitAsync(token);
            if (denied && turn.Agent == "b")
                throw new AgentTaskException("tool_denied", "Denied.");
            return turn.Task;
        });
    }

    private async Task Run(Func<AgentWorkflowTools, CancellationToken, Task> body, AgentHandler handler)
    {
        var builder = new PregelGraphBuilder("manager");
        var node = builder.Node("run", async (context, token) =>
        {
            var sequence = 0;
            var agents = new Dictionary<string, AgentHandler> { ["a"] = handler, ["b"] = handler };
            await using var tools = new AgentWorkflowTools(context, "origin", agents, () => $"call-{++sequence}");
            await body(tools, token);
        });
        var options = new PregelRunOptions(MaxDegreeOfParallelism: 1, Observer: new FilePregelRunObserver(_directory.FullName));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var result = await new PregelEngine().StartAsync(builder.SetEntry(node).Compile(), options, stop.Token);
        Assert.True(result.Status == PregelRunStatus.Completed, result.Error?.Message);
    }

    public void Dispose() => _directory.Delete(true);
}
