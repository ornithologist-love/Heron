using System.Text.Json;
using Heron.AI.Workflow;
using Heron.Pregel;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Xunit;

namespace Heron.AI.Tests;

[Anchor("Docs/pregel.md#agent-编排工具")]
public sealed class AgentHarnessTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
    public void Dispose() => _directory.Delete(true);

    [Fact]
    public async Task Harness_FanoutExposesBusinessArgumentsAndReturnsBothReplies()
    {
        using var model = new FanoutClient();
        var builder = new PregelGraphBuilder("harness");
        var output = builder.Output("answer", "");
        var entry = builder.Node("manager", async (context, token) =>
        {
            var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<string> Reply(AgentTurn turn, CancellationToken stop)
            {
                if (turn.Agent == "north") await second.Task.WaitAsync(stop);
                else second.SetResult();
                return $"{turn.Agent}/{turn.Task}";
            }

            var agents = new Dictionary<string, AgentHandler> { ["north"] = Reply, ["south"] = Reply };
            await using var tools = new AgentWorkflowTools(context, "manager", agents,
                () => FunctionInvokingChatClient.CurrentContext!.CallContent.CallId,
                () => FunctionInvokingChatClient.CurrentContext!.Terminate = true);
#pragma warning disable MAAI001 // HarnessAgent is experimental in Microsoft.Agents.AI.Harness.
            var agent = new HarnessAgent(model, new HarnessAgentOptions
            {
                ChatOptions = new() { Tools = [.. tools.Functions.Select(f => AIFunctionFactory.Create(f))] },
                DisableFileMemory = true,
                DisableWebSearch = true,
                DisableTodoProvider = true,
                DisableAgentModeProvider = true,
                DisableAgentSkillsProvider = true,
            });
            var reply = await agent.RunAsync("sample", cancellationToken: token);
#pragma warning restore MAAI001
            context.Write(output, reply.Text);
        });

        var graph = builder.SetEntry(entry).Compile();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var options = new PregelRunOptions(Observer: new FilePregelRunObserver(_directory.FullName));
        var result = await new PregelEngine().StartAsync(graph, options, stop.Token);
        Assert.True(result.Status == PregelRunStatus.Completed, result.Error?.Message);
        Assert.Equal(new[] { "agents", "task" }, model.Parameters);
        var answer = graph.Read(result, output);
        Assert.Contains("north/sample", answer);
        Assert.Contains("south/sample", answer);
        Assert.True(answer.IndexOf("north/sample", StringComparison.Ordinal) < answer.IndexOf("south/sample", StringComparison.Ordinal));
    }

    private sealed class FanoutClient : IChatClient
    {
        public const string CallID = "sample-call";
        public string[]? Parameters { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            if (Parameters is null)
            {
                var fanout = options!.Tools!.OfType<AIFunctionDeclaration>()
                    .Single(f => f.Name == nameof(AgentWorkflowTools.Fanout));
                Parameters = fanout.JsonSchema.GetProperty("properties").EnumerateObject()
                    .Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();
                var call = new FunctionCallContent(CallID, fanout.Name, new Dictionary<string, object?>
                {
                    ["agents"] = new[] { "north", "south" },
                    ["task"] = "sample"
                });
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [call])));
            }

            var result = messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>()
                .Single(r => r.CallId == CallID);
            if (result.Exception is not null) throw result.Exception;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, JsonSerializer.Serialize(result.Result))));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
