using System.Net;
using System.Text.Json;
using Heron.AI.MAF;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Heron.AI.Tests;

[Anchor("Source/AI/Docs/architecture/HOST-INTEGRATION.md")]
public sealed class AGUIProviderTests
{
    [Fact]
    public async Task ClientToolsReturnThroughTheHarnessOnlyAfterACompleteRun()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var state = new Scratch();
        File.WriteAllText(Path.Combine(state.Workspace, "sample.txt"), "fixture");
        var catalog = new ProductAGUICatalog();
        var requests = new System.Collections.Concurrent.ConcurrentQueue<AGUIRunInput>();
        var command = OperatingSystem.IsWindows() ? "Get-ChildItem -Name" : "ls";
        const string prose = """{"hostCall":"ignored","name":"exec_command","arguments":{}}""";
        await using var server = await Listen(async ctx =>
        {
            var input = (await ctx.Request.ReadFromJsonAsync<AGUIRunInput>())!;
            requests.Enqueue(input);
            ctx.Response.ContentType = "text/event-stream";
            await Emit(ctx, new { type = "RUN_STARTED", threadId = "server-thread", runId = input.RunId });
            if (requests.Count == 1)
            {
                var list = input.Tools.Single(t => t.Name.EndsWith("_exec_command", StringComparison.Ordinal));
                await Emit(ctx, new { type = "TEXT_MESSAGE_CONTENT", delta = prose });
                await Emit(ctx, new { type = "TOOL_CALL_START", toolCallId = "remote", toolCallName = "exec_command" });
                await Emit(ctx, new { type = "TOOL_CALL_RESULT", toolCallId = "remote", content = "remote-only" });
                await Emit(ctx, new { type = "TOOL_CALL_START", toolCallId = "read-1", parentMessageId = "m", toolCallName = list.Name });
                await Emit(ctx, new { type = "TOOL_CALL_ARGS", toolCallId = "read-1", delta = "{\"cmd\":" });
                await Emit(ctx, new { type = "TOOL_CALL_ARGS", toolCallId = "read-1", delta = JsonSerializer.Serialize(command) + "}" });
                await Emit(ctx, new { type = "TOOL_CALL_END", toolCallId = "read-1" });
            }
            else await Emit(ctx, new { type = "TEXT_MESSAGE_CONTENT", delta = "done" });
            await Emit(ctx, new { type = "RUN_FINISHED" });
        });
        var settings = new WebSettings { StateDir = state.Path, Workspace = state.Workspace };
        var chat = Chat(settings, Register(catalog, server, settings, local: true));
        var workspaces = new Workspaces(settings);
        var request = new DefaultHttpContext();
        request.Connection.RemoteIpAddress = IPAddress.Loopback;
        chat.Document.ExternalSession = "legacy-thread";
        var turn = new WebPrompt(Guid.NewGuid().ToString(), "List the sample directory.");
        BrowserRun active;
        lock (workspaces.Sync)
        lock (chat.Sync)
        {
            workspaces.Start(chat, turn, new(settings, catalog), request.Request);
            active = chat.Current(turn.ID, request.Request);
        }
        using var stop = deadline.Token.Register(() => active.Lifetime.Cancel());
        Approval? approved = null;
        while (!active.Completion.IsCompleted)
        {
            lock (chat.Sync)
                if (active.Pending is { } approval)
                {
                    var expected = approval.Tool == "exec_command" && approval.CallID == "read-1" &&
                        JsonSerializer.Deserialize<JsonElement>(approval.Arguments).GetProperty("cmd").GetString() == command;
                    if (active.Decide(approval.ID, expected) && expected) approved = approval;
                    break;
                }
            await Task.Delay(10, deadline.Token);
        }
        await active.Completion;
        Assert.NotNull(approved);
        var round = Assert.Single(chat.Document.Rounds);
        var runs = requests.ToArray();
        Assert.Equal(2, runs.Length);
        Assert.NotEqual("legacy-thread", runs[0].ThreadId);
        Assert.Equal("completed", round.Status);
        Assert.Equal("server-thread", runs[1].ThreadId);
        Assert.NotEqual(runs[0].RunId, runs[1].RunId);
        Assert.Equal(turn.Text, runs[0].Messages.Last().GetProperty("content").GetString());
        Assert.DoesNotContain("hostCall", JsonSerializer.Serialize(runs[0].Messages));
        var reply = runs[1].Messages[^2];
        Assert.Equal("assistant", reply.GetProperty("role").GetString());
        Assert.Equal("read-1", reply.GetProperty("toolCalls")[0].GetProperty("id").GetString());
        var result = Assert.Single(runs[1].Messages.Where(m => m.GetProperty("role").GetString() == "tool"));
        Assert.Equal("read-1", result.GetProperty("toolCallId").GetString());
        Assert.Contains("sample.txt", result.GetProperty("content").GetString());
        Assert.DoesNotContain("remote-only", result.ToString());
        Assert.Contains(round.Items, i => i.Role == "assistant" && i.Text.Contains(prose));
    }

    [Fact]
    public void ClientCallsRejectPartialConflictingAndReplayedEvents()
    {
        var client = new AGUIClientTools();
        var tool = AIFunctionFactory.Create(() => "sample", name: "sample");
        client.Begin([new(ChatRole.User, "fixture")], [tool], "", true);
        var name = Assert.Single(client.Input(null, "run", "model").Tools).Name;
        Assert.True(client.Receive("TOOL_CALL_START", "a", name, null, null));
        Assert.Throws<ExternalAgentException>(() => client.Receive("TOOL_CALL_START", "a", name, null, null));
        Assert.Throws<ExternalAgentException>(() => client.Calls());
        Assert.True(client.Receive("TOOL_CALL_END", "a", null, null, null));
        Assert.Throws<ExternalAgentException>(() => client.Receive("TOOL_CALL_RESULT", "a", null, null, null));
        Assert.True(client.Receive("TOOL_CALL_START", "b", name, null, null));
        Assert.True(client.Receive("TOOL_CALL_ARGS", "b", null, null, "{\"a\":1,\"a\":2}"));
        Assert.True(client.Receive("TOOL_CALL_END", "b", null, null, null));
        client.Finish();
        Assert.Throws<ExternalAgentException>(() => client.Calls());
    }

    [Theory]
    [InlineData(false, 27)]
    [InlineData(true, 41)]
    public async Task AGUISseKeepsToolFailureAndCountsUsageOnce(bool runTotal, int expectedTokens)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var state = new Scratch();
        var catalog = new ProductAGUICatalog();
        await using var server = await Listen(async ctx =>
        {
            ctx.Response.ContentType = "text/event-stream";
            await Emit(ctx, new { type = "RUN_STARTED", threadId = "server-thread" });
            await Emit(ctx, new { type = "THINKING_START" });
            await Emit(ctx, new { type = "THINKING_TEXT_MESSAGE_START" });
            await Emit(ctx, new { type = "THINKING_TEXT_MESSAGE_CONTENT", delta = "legacy " });
            await Emit(ctx, new { type = "HEARTBEAT", delta = "not visible", runId = "unrelated" });
            await Emit(ctx, new { type = "THINKING_TEXT_MESSAGE_CONTENT", delta = "thought" });
            await Emit(ctx, new { type = "THINKING_TEXT_MESSAGE_END" });
            await Emit(ctx, new { type = "THINKING_END" });
            await Emit(ctx, new { type = "TOOL_CALL_START", toolCallId = "remote", toolCallName = "exec_command" });
            await Emit(ctx, new { type = "CUSTOM", rawEvent = new { type = "remove-tool", toolCallId = "remote" } });
            var toolUsage = new { prompt_tokens = 15, completion_tokens = 5 };
            await Emit(ctx, new { type = "TOOL_CALL_RESULT", toolCallId = "remote", content = "not visible", error = true, usage = toolUsage });
            await Emit(ctx, new { type = "TOOL_CALL_END", toolCallId = "remote", usage = toolUsage });
            await Emit(ctx, new { type = "REASONING_START", messageId = "reasoning" });
            await Emit(ctx, new { type = "REASONING_MESSAGE_START", messageId = "reasoning", role = "reasoning" });
            await Emit(ctx, new { type = "REASONING_MESSAGE_CONTENT", messageId = "reasoning", delta = "standard " });
            await Emit(ctx, new { type = "REASONING_MESSAGE_CHUNK", messageId = "reasoning", delta = "thought" });
            await Emit(ctx, new { type = "REASONING_MESSAGE_END", messageId = "reasoning" });
            await Emit(ctx, new { type = "REASONING_END", messageId = "reasoning" });
            await Emit(ctx, new { type = "REASONING_ENCRYPTED_VALUE", encryptedValue = "not visible" });
            await Emit(ctx, new { type = "TEXT_MESSAGE_START", messageId = "answer", role = "assistant" });
            var answerUsage = new { input_tokens = 4, output_tokens = 3, total_tokens = 7 };
            await Emit(ctx, new { type = "TEXT_MESSAGE_CONTENT", messageId = "answer", delta = "OK", usage = answerUsage });
            await Emit(ctx, new { type = "TEXT_MESSAGE_END", messageId = "answer", usage = answerUsage });
            await Emit(ctx, new { type = "RUN_FINISHED", usage = runTotal ? new { total_tokens = 41 } : null });
        });
        var settings = new WebSettings { StateDir = state.Path, Workspace = state.Workspace };
        var chat = Chat(settings, Register(catalog, server, settings));
        var workspaces = new Workspaces(settings);
        var request = new DefaultHttpContext();
        request.Connection.RemoteIpAddress = IPAddress.Loopback;
        var turn = new WebPrompt(Guid.NewGuid().ToString(), "Answer briefly");
        Task run;
        lock (workspaces.Sync)
        lock (chat.Sync)
        {
            workspaces.Start(chat, turn, new(settings, catalog), request.Request);
            run = chat.Current(turn.ID, request.Request).Completion;
        }
        await run.WaitAsync(deadline.Token);

        var round = Assert.Single(chat.Document.Rounds);
        Assert.Equal("completed", round.Status);
        Assert.Equal("OK", WebItem.Answer(round.Items));
        Assert.Equal(new[] { "legacy thought", "standard thought" }, round.Items.Where(i => i.Role == "reasoning").Select(i => i.Text));
        var tool = Assert.Single(round.Items.Where(i => i.Role == "tool"));
        Assert.Contains("exec_command", tool.Text);
        Assert.Equal("failed", tool.Status);
        Assert.Equal(expectedTokens, round.Tokens);
        Assert.False(tool.Interruptible);
        Assert.DoesNotContain("not visible", JsonSerializer.Serialize(round.Items));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task AGUITailBoundsQueueAndRequiresThread(bool holdTail, bool hasThread)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var state = new Scratch();
        var catalog = new ProductAGUICatalog();
        var calls = System.Threading.Channels.Channel.CreateUnbounded<Call>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await Listen(async ctx =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<AGUIInput>(cancellationToken: ctx.RequestAborted);
            ctx.Response.ContentType = "text/event-stream";
            var late = body!.Message.StartsWith("first", StringComparison.Ordinal);
            var stop = body.Message == "stop here";
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancel = ctx.RequestAborted.Register(() => disconnected.TrySetResult());
            await Emit(ctx, new { type = "TOOL_CALL_START", toolCallId = "lookup", toolCallName = "lookup" });
            await Emit(ctx, new { type = "TEXT_MESSAGE_CONTENT", delta = "reply" });
            await Emit(ctx, new { type = "RUN_FINISHED" });
            await calls.Writer.WriteAsync(new(body, disconnected.Task));
            if (stop) { await disconnected.Task.WaitAsync(deadline.Token); return; }
            if (late) await release.Task.WaitAsync(ctx.RequestAborted);
            await Emit(ctx, new { type = "TOOL_CALL_RESULT", toolCallId = "lookup", content = "private output" });
            if (hasThread) await Emit(ctx, new { type = "RUN_STARTED", threadId = "server-thread" });
            if (late && holdTail) await disconnected.Task.WaitAsync(deadline.Token);
        });
        var settings = new WebSettings { StateDir = state.Path, Workspace = state.Workspace };
        var route = Register(catalog, server, settings);
        var directory = new WebModels(settings, catalog);
        var chat = Chat(settings, route);
        chat.SetAgentOption("toggle", JsonSerializer.SerializeToElement("invalid"));
        var workspaces = new Workspaces(settings);
        var request = new DefaultHttpContext();
        request.Connection.RemoteIpAddress = IPAddress.Loopback;
        var file = new Upload("note.txt", "text/plain", Convert.ToBase64String("附件内容"u8));
        var first = new WebPrompt(Guid.NewGuid().ToString(), "first", [file]);
        workspaces.Start(chat, first, directory, request.Request);
        var initial = await calls.Reader.ReadAsync(deadline.Token);
        Assert.Null(initial.Input.ThreadID);
        Assert.Contains("附件内容", initial.Input.Message);
        Assert.False(initial.Input.Options["toggle"].GetBoolean());
        Assert.False(chat.Current(first.ID, request.Request).CanSteer);
        var queued = new WebPrompt(Guid.NewGuid().ToString(), "next", Mode: "queue");
        workspaces.Start(chat, queued, directory, request.Request);
        Assert.Single(chat.Document.Queue);
        Assert.False(calls.Reader.TryRead(out _));
        chat.SetAgentOption("toggle", JsonSerializer.SerializeToElement(true));
        var firstDone = chat.Current(first.ID, request.Request).Completion;
        release.SetResult();
        await firstDone.WaitAsync(deadline.Token);
        if (holdTail) await initial.Disconnected.WaitAsync(deadline.Token);
        if (!hasThread)
        {
            var incomplete = Assert.Single(chat.Document.Rounds);
            Assert.Equal("failed", incomplete.Status);
            Assert.Equal("reply", WebItem.Answer(incomplete.Items));
            Assert.Contains("续接标识", Assert.Single(incomplete.Items.Where(i => i.Role == "error")).Text);
            Assert.Equal(queued.ID, Assert.Single(chat.Document.Queue).ID);
            Assert.Null(chat.Document.ExternalSession);
            Assert.False(calls.Reader.TryRead(out _));
            return;
        }
        var second = await calls.Reader.ReadAsync(deadline.Token);
        Assert.Equal("server-thread", second.Input.ThreadID);
        Assert.Equal("next", second.Input.Message);
        Assert.True(second.Input.Options["toggle"].GetBoolean());
        Assert.Equal("completed", chat.Document.Rounds[0].Items.Single(i => i.Role == "tool").Status);
        Assert.DoesNotContain("private output", File.ReadAllText(Path.Combine(settings.WebState, "chats", chat.Document.ID + ".json")));

        var secondDone = chat.Document.Rounds[1];
        if (secondDone.Status == "running")
        {
            Task settled;
            lock (chat.Sync) settled = chat.Active ? chat.Current(queued.ID, request.Request).Completion : Task.CompletedTask;
            await settled.WaitAsync(deadline.Token);
        }
        var third = new WebPrompt(Guid.NewGuid().ToString(), "stop here");
        workspaces.Start(chat, third, directory, request.Request);
        var stopped = await calls.Reader.ReadAsync(deadline.Token);
        workspaces.Start(chat, new(Guid.NewGuid().ToString(), "keep me", Mode: "queue"), directory, request.Request);
        await chat.Stop().WaitAsync(deadline.Token);
        await stopped.Disconnected.WaitAsync(deadline.Token);
        Assert.Equal("cancelled", chat.Document.Rounds[^1].Status);
        Assert.Equal("keep me", Assert.Single(chat.Document.Queue).Text);
        Assert.False(calls.Reader.TryRead(out _));
        settings.Plugins.Enable("fixture-http", false);
        Assert.Empty(directory.Options);
    }

    [Fact]
    public async Task AGUIWorkerIsDiscoveredAndNamedWorkerResumesOnlyItsRemoteThread()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var state = new Scratch();
        var catalog = new ProductAGUICatalog();
        var children = new System.Collections.Concurrent.ConcurrentQueue<AGUIInput>();
        string? target = null;
        int stage = 0;
        await using var server = await Listen(async ctx =>
        {
            ctx.Response.ContentType = "text/event-stream";
            if (ctx.Request.Path == "/agent")
            {
                var input = (await ctx.Request.ReadFromJsonAsync<AGUIInput>())!;
                children.Enqueue(input);
                await Emit(ctx, new { type = "RUN_STARTED", threadId = "worker-thread" });
                await Emit(ctx, new { type = "TEXT_MESSAGE_CONTENT", delta = "delegated answer" });
                await Emit(ctx, new { type = "RUN_FINISHED", usage = new { prompt_tokens = 110, completion_tokens = 13 } });
                return;
            }
            var request = await ctx.Request.ReadFromJsonAsync<JsonElement>();
            var step = Interlocked.Increment(ref stage);
            (string? tool, object? args, string? id) = step switch
            {
                1 => ("ListAgentTargets", new { query = "fixture-http" } as object, "catalog"),
                2 => ("Spawn", new { task = "first child", worker = "persistent", target }, "first"),
                3 => ("Wait", new { taskId = "first" }, "wait-first"),
                5 => ("Spawn", new { task = "second child", worker = "persistent" }, "second"),
                6 => ("Wait", new { taskId = "second" }, "wait-second"),
                _ => (null, null, null)
            };
            if (step == 2)
            {
                var value = request.GetProperty("messages").EnumerateArray().Last(m => m.GetProperty("role").GetString() == "tool");
                Assert.Contains(target!, value.GetProperty("content").GetString());
            }
            var delta = tool == null ? new { content = "done" } as object : new { tool_calls = new[] { new { index = 0,
                id, type = "function", function = new { name = tool, arguments = JsonSerializer.Serialize(args) } } } };
            Task Chunk(object data, string? reason = null) => Emit(ctx, new { id = "fixture", created = 1, model = "fixture",
                @object = "chat.completion.chunk", choices = new[] { new { index = 0, delta = data, finish_reason = reason } } });
            await Chunk(new { role = "assistant" });
            await Chunk(delta);
            await Chunk(new { }, tool == null ? "stop" : "tool_calls");
            await ctx.Response.WriteAsync("data: [DONE]\n\n");
        });
        var settings = new WebSettings { StateDir = state.Path, Workspace = state.Workspace };
        var child = Register(catalog, server, settings);
        target = child.ID;
        var directory = new WebModels(settings, catalog);
        var id = await directory.SaveAsync(new("fixture", server.Urls.Single(), "openai-completions", "fixture"), deadline.Token);
        var chat = Chat(settings, directory.Get(id), orchestrate: true);
        var workspaces = new Workspaces(settings);
        var requestContext = new DefaultHttpContext();
        requestContext.Connection.RemoteIpAddress = IPAddress.Loopback;
        foreach (var text in new[] { "delegate", "continue" })
        {
            var turn = new WebPrompt(Guid.NewGuid().ToString(), text);
            Task run;
            lock (workspaces.Sync)
            lock (chat.Sync)
            {
                workspaces.Start(chat, turn, directory, requestContext.Request);
                run = chat.Current(turn.ID, requestContext.Request).Completion;
            }
            await run.WaitAsync(deadline.Token);
            var round = chat.Document.Rounds[^1];
            Assert.Equal("completed", round.Status);
            Assert.Contains(round.Items, row => row.ToolOutput?.Contains("delegated answer", StringComparison.Ordinal) == true);
            Assert.Equal(123, round.Tokens);
            var chargeFile = Directory.GetFiles(settings.State, "usage", SearchOption.AllDirectories)
                .Single(file => Path.GetDirectoryName(file)!.EndsWith(TurnStore.Hash(new { session = chat.Document.SessionHash("fixture"), turnID = turn.ID })));
            using var charge = JsonDocument.Parse(File.ReadAllBytes(chargeFile));
            Assert.Equal(123, charge.RootElement.GetProperty("children").EnumerateObject().Single().Value.GetInt64());
        }
        var requests = children.ToArray();
        Assert.Equal(new[] { "first child", "second child" }, requests.Select(r => r.Message));
        Assert.Null(requests[0].ThreadID);
        Assert.Equal("worker-thread", requests[1].ThreadID);
    }

    private sealed record Call(AGUIInput Input, Task Disconnected);
    private sealed class Protocol(bool local) : IAGUIProtocol
    {
        public bool DrainAfterDone => true;
        public bool RequiresThreadID => true;
        public bool LocalHarness => local;
        public void Prepare(HttpRequestMessage request, AGUIInput input) => request.Content = local
            ? System.Net.Http.Json.JsonContent.Create(input.Run)
            : System.Net.Http.Json.JsonContent.Create(input);
        public JsonElement Parse(JsonElement frame, string? eventType) => frame;
    }

    private static ChannelModel Register(ProductAGUICatalog catalog, WebApplication server, WebSettings settings, bool local = false)
    {
        var provider = "fixture-http";
        catalog.Publish(provider, provider, [new(provider, "Fixture HTTP", "registered-route", "worker", "Worker",
            new(new Uri(server.Urls.Single()), "/agent"), new Protocol(local),
            Options: [new("toggle", "Toggle", "toggle", JsonSerializer.SerializeToElement(false))])]);
        return catalog.Options(settings).Single();
    }

    private static async Task<WebApplication> Listen(RequestDelegate serve)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.Run(serve);
        await app.StartAsync();
        return app;
    }

    private static async Task Emit(HttpContext ctx, object payload)
    {
        await ctx.Response.WriteAsync("data: " + JsonSerializer.Serialize(payload) + "\n\n", ctx.RequestAborted);
        await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
    }

    private static WebChat Chat(WebSettings settings, ChannelModel route, bool orchestrate = false) => new(
        new(Guid.NewGuid().ToString(), route.ID, settings.Workspace, true, settings.ChatScope(route, settings.Workspace), [], [])
        { Orchestrate = orchestrate, LocalExternal = route.Agent != null }, settings);

    private sealed class Scratch : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("agui-").FullName;
        public Scratch() => Directory.CreateDirectory(System.IO.Path.Combine(Path, "maf", "web", "chats"));
        public string Workspace => Directory.CreateDirectory(System.IO.Path.Combine(Path, "workspace")).FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }
}
