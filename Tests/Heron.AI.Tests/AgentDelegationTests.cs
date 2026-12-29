using Heron.AI.Workflow;
using Heron.Pregel;
using Xunit;

namespace Heron.AI.Tests;

[Anchor("Docs/pregel.md#agent-编排工具")]
public sealed class AgentDelegationTests
{
    [Fact]
    public Task GroupChatValidatesTheRosterAndLimitsBeforeSharingCommittedHistory() => Run(async (tools, count, token) =>
    {
        foreach (var rounds in new[] { -1, 0, 7, int.MaxValue })
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => tools.GroupChat(["a0"], "fruit", rounds, token));
        var names = Enumerable.Range(0, 11).Select(i => $"a{i}").ToArray();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => tools.GroupChat(names, "fruit", 6, token));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.Fanout(["a0", "unknown"], "topic", token));
        Assert.Equal(0, count());
        Assert.Single((await tools.GroupChat(["a0"], "fruit", 1, token)).Messages);
        Assert.Equal(6, (await tools.GroupChat(["a0"], "fruit", 6, token)).Messages.Count);
        var chat = await tools.GroupChat(["a0", "a1"], "topic", 2, token);
        Assert.Equal(["a0:0", "a1:1", "a0:2", "a1:3"], chat.Messages.Select(m => m.Text));
        Assert.Equal(11, count());
    });

    [Fact]
    public Task WaitReleasesOneConcurrentSlotButDoesNotResetTheTurnLimit() => Run(async (tools, count, token) =>
    {
        var attempts = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() =>
        {
            try { return tools.Spawn("a0", "fruit", token); }
            catch (InvalidOperationException) { return null; }
        }, token)));
        var accepted = attempts.OfType<string>().ToArray();
        Assert.Equal(4, accepted.Length);
        await tools.Wait(accepted[0], token);
        var next = tools.Spawn("a0", "fruit", token);
        Assert.Throws<InvalidOperationException>(() => tools.Spawn("a0", "fruit", token));
        foreach (var id in accepted.Skip(1).Append(next)) await tools.Wait(id, token);
        Assert.Equal(accepted.Length + 1, count());
        for (var i = count(); i < 16; i++)
            await tools.Wait(tools.Spawn("a0", "fruit", token), token);
        Assert.Throws<InvalidOperationException>(() => tools.Spawn("a0", "fruit", token));
        Assert.Equal(16, count());
    });

    private static async Task Run(Func<AgentWorkflowTools, Func<int>, CancellationToken, Task> check)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var graph = new PregelGraphBuilder("orchard");
            var root = graph.Node("root", async (context, token) =>
            {
                int sequence = 0, calls = 0;
                AgentHandler handler = (turn, _) =>
                {
                    Interlocked.Increment(ref calls);
                    return Task.FromResult($"{turn.Agent}:{turn.History.Count}");
                };
                var agents = Enumerable.Range(0, 11).ToDictionary(i => $"a{i}", _ => handler);
                await using var tools = new AgentWorkflowTools(context, "owner", agents,
                    () => $"id-{Interlocked.Increment(ref sequence)}");
                await check(tools, () => Volatile.Read(ref calls), token);
            });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var result = await new PregelEngine().StartAsync(graph.SetEntry(root).Compile(),
                new PregelRunOptions(Observer: new FilePregelRunObserver(dir.FullName)), timeout.Token);
            Assert.True(result.Status == PregelRunStatus.Completed, result.Error?.Message);
        }
        finally { dir.Delete(true); }
    }
}
