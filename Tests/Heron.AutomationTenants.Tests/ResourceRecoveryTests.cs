using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using FluentAssertions;
using Heron.Pregel;
using Heron.Pregel.Automation;
using Heron.Pregel.Tooling;
using Xunit;
using PregelDsl = Heron.Pregel.Pregel;

namespace Heron.AutomationTenants.Tests;

[Collection("Tenant runtime")]
[Anchor("Docs/automation-tenants.md#resources-and-recovery")]
public sealed class ResourceRecoveryTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManualAndServerGrantsExcludeEachOtherInBoundDirectory(bool manualFirst)
    {
        using var temporary = new TempDirectory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var peer = new ResourcePeer((action, message) => action == "acquire"
            ? (200, new("granted") { Context = new("mock", message.Request!.RequestId) })
            : (200, new("released")));
        var previous = RemoteAutomationEnvironment.CurrentOrNull;
        try
        {
            ConfigureEnvironment(temporary.Path, peer.Address);
            var directory = RemotePregelResourceCoordinator.ResourceDomainDirectory;
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, PregelLocalResourceCoordinator.ExternalBindingFileName), "{}");
            IPregelResourceCoordinator manual = PregelLocalResourceCoordinator.ForManualRun(directory);
            IPregelResourceCoordinator remote = RemotePregelResourceCoordinator.ForInstance(peer.Address)!;
            var request = new PregelResourceRequest("first", "mock", [new("mock-exclusive")], null, null);
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var first = await (manualFirst ? manual : remote).AcquireAsync(request, _ => { }, timeout.Token);
            if (manualFirst) peer.Messages.Should().BeEmpty();
            var pending = (manualFirst ? remote : manual).AcquireAsync(request with { RequestId = "second" },
                _ => waiting.TrySetResult(), timeout.Token).AsTask();
            await waiting.Task.WaitAsync(timeout.Token);
            pending.IsCompleted.Should().BeFalse();
            if (!manualFirst)
            {
                await using var child = await remote.AcquireAsync(request with { RequestId = "child", ParentContext = first.Context },
                    _ => { }, timeout.Token);
            }
            await first.DisposeAsync();
            await using var second = await pending;
        }
        finally { RemoteAutomationEnvironment.Restore(previous); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResourceReleaseRetainsTenantAndRunIdentityAcrossCancellationAndRetry(bool granted)
    {
        using var temporary = new TempDirectory();
        var available = 0;
        await using var peer = new ResourcePeer((action, message) => !granted
            ? action == "acquire" ? (200, new("pending"))
                : Volatile.Read(ref available) == 0 ? (503, new("failed")) : (200, new("cancelled"))
            : action == "acquire"
            ? (200, new("granted") { Context = new(message.TenantId, message.Request!.RequestId) })
            : (200, new("released")));
        var previous = RemoteAutomationEnvironment.CurrentOrNull;
        var originalTenant = Environment.GetEnvironmentVariable(RemotePregelResourceCoordinator.TenantVariable);
        try
        {
            ConfigureEnvironment(temporary.Path, peer.Address);
            Environment.SetEnvironmentVariable(RemotePregelResourceCoordinator.TenantVariable, "mock-process-tenant");
            var request = new PregelResourceRequest("mock-request", "mock-graph", [new("mock-slot", 1)], null, null);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var coordinator = RemotePregelResourceCoordinator.ForInstance(peer.Address, "mock-explicit-tenant",
                "mock-delivery", "mock-record", taskId: "mock-task")!;
            if (granted)
            {
                await using var lease = await coordinator.AcquireAsync(request, _ => { }, timeout.Token);
                lease.Context.Should().Be(new PregelResourceContext("mock-explicit-tenant", request.RequestId));
            }
            else
            {
                var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var cancellation = new CancellationTokenSource();
                var acquisition = coordinator.AcquireAsync(request, _ => waiting.TrySetResult(), cancellation.Token).AsTask();
                try { await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
                finally { cancellation.Cancel(); }
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                {
                    await acquisition.WaitAsync(TimeSpan.FromSeconds(15));
                });

                peer.Messages.Count(call => call.Action == "release").Should().BeGreaterThan(1);
                var path = Directory.GetFiles(temporary.Path, "*.json", SearchOption.AllDirectories).Should().ContainSingle().Which;
                var saved = JsonSerializer.Deserialize<PregelResourceMessage>(File.ReadAllText(path), RemotePregelResourceCoordinator.Json);
                saved.Should().NotBeNull();
                saved!.TenantId.Should().Be("mock-explicit-tenant");
                saved.RequestId.Should().Be(request.RequestId);

                Volatile.Write(ref available, 1);
                using var retryTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await RemotePregelResourceCoordinator.FlushReleasesAsync(peer.Address, retryTimeout.Token);
                peer.Messages.Last().Message.Should().Be(saved);
                File.Exists(path).Should().BeFalse();
            }

            var calls = peer.Messages.ToArray();
            if (granted) calls.Select(call => call.Action).Should().Equal("acquire", "release");
            calls.Should().OnlyContain(call => call.Message.TenantId == "mock-explicit-tenant"
                && call.Message.RemoteRunId == "mock-delivery" && call.Message.LocalRunId == "mock-record");
            calls.Select(call => call.Json.GetProperty("task_id").GetString()).Should().OnlyContain(id => id == "mock-task");
            calls.Last(call => call.Action == "release").Message.RunId.Should().Be(request.RunId);
        }
        finally
        {
            Environment.SetEnvironmentVariable(RemotePregelResourceCoordinator.TenantVariable, originalTenant);
            RemoteAutomationEnvironment.Restore(previous);
        }
    }

    [Theory]
    [InlineData("recovery-mock", true)]
    [InlineData("review-mock", false)]
    [Anchor("Docs/pregel.md#身份与宿主边界")]
    public async Task GraphReview_OnlyClosesLegacyRecoveryWhenThereIsNoInterrupt(string reviewId, bool legacy)
    {
        using var temporary = new TempDirectory();
        var calls = 0;
        var graph = PregelDsl.Define<PregelUnit>("mock-review").Then(new ReviewBody(() => calls++).Run).Compile();
        const string templateId = "mock-template";
        var context = new AutomationRunContext(new AutomationTask { Id = "mock-task", TemplateId = templateId },
            "mock-record", "manual", new FilePregelRunObserver(Path.Combine(temporary.Path, "logs")), _ => { });
        var root = Path.Combine(temporary.Path, "script-runs", templateId);
        var engine = new PregelEngine(new FilePregelCheckpointStore(Path.Combine(root, "checkpoints")));
        var run = graph.Prepare(PregelUnit.Value,
            new PregelRunOptions { Engine = engine, Observer = context.Observer, ResourceCoordinator = new CrashBeforeAdmission() });
        var graphRunId = run.Id;
        var start = () => run.RunAsync();
        await start.Should().ThrowAsync<IOException>();
        var initial = (await engine.GetStateAsync(graphRunId))!;
        initial.Status.Should().Be(PregelRunStatus.Running);
        initial.Interrupt.Should().BeNull();
        var recordDirectory = Path.Combine(root, context.RunId);
        Directory.CreateDirectory(recordDirectory);
        await File.WriteAllTextAsync(Path.Combine(recordDirectory, "run.json"),
            JsonSerializer.Serialize(new { RunId = graphRunId.Value, Revision = 1 }));
        var script = new AutomationGraphScript(templateId, "mock.csx", temporary.Path, DynamicPregelGraph.Adapt(graph));
        var review = new AutomationReview(reviewId, 1, "Mock review", "Mock stopped owner", "mock-hash", DateTimeOffset.UnixEpoch);
        var decision = new AutomationReviewDecision(review.Id, review.ContentHash, AutomationReviewAction.Approve);

        if (legacy)
        {
            var result = await script.ReviewAsync(context, review, decision, CancellationToken.None);
            result.Status.Should().Be(AutomationRunStatus.Failed);
            result.Summary.Should().Be(review.Content);
            var closed = (await engine.GetStateAsync(graphRunId))!;
            closed.Status.Should().Be(PregelRunStatus.Failed);
            closed.Error!.Code.Should().Be("run_stopped");
        }
        else
        {
            var approve = () => script.ReviewAsync(context, review, decision, CancellationToken.None);
            await approve.Should().ThrowAsync<InvalidOperationException>();
            (await engine.GetStateAsync(graphRunId))!.CheckpointId.Should().Be(initial.CheckpointId);
        }
        calls.Should().Be(0);
    }

    private sealed class ReviewBody(Action record)
    {
        public void Run(PregelUnit _, PregelNodeContext context, CancellationToken token) => record();
    }

    private sealed class CrashBeforeAdmission : IPregelResourceCoordinator
    {
        public ValueTask<IPregelResourceLease> AcquireAsync(PregelResourceRequest request,
            Action<IReadOnlyList<PregelResourceWaitState>> waiting, CancellationToken cancellationToken) =>
            throw new IOException("mock owner exit before admission");
    }

    private static void ConfigureEnvironment(string root, string address) =>
        RemoteAutomationEnvironment.Configure(new()
        {
            LocalRoot = () => root,
            ScriptsRoot = () => Path.Combine(root, "scripts"),
            SharedRoot = () => Path.Combine(root, "scripts", "Shared"),
            ClientInstance = () => "mock",
            AgentConfig = () => new(true, address),
            DefaultServerUrl = () => address,
            ResourceServerUrl = () => address,
            ResourceDomainDirectory = () => Path.Combine(root, "resource-domain"),
            SharesManualLock = key => key == "mock-exclusive",
            ResourceQueueTimeout = () => null,
            OfficialSourceUrl = address + "source/",
            StartProcess = (_, _, _) => throw new InvalidOperationException("Unexpected process launch"),
            QueryPublishedSource = (_, _, _) => Task.FromResult(new RemoteAutomationPublishedSource("", null))
        });

    private sealed class ResourcePeer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _lifetime = new();
        private readonly Task _loop;
        public string Address { get; } = LocalEndpoint.Address();
        public System.Collections.Concurrent.ConcurrentQueue<(string Action, PregelResourceMessage Message, JsonElement Json)> Messages { get; } = new();

        public ResourcePeer(Func<string, PregelResourceMessage, (int Status, PregelResourceReply Reply)> respond)
        {
            _listener.Prefixes.Add(Address);
            _listener.Start();
            _loop = ListenAsync(respond);
        }

        private async Task ListenAsync(Func<string, PregelResourceMessage, (int Status, PregelResourceReply Reply)> respond)
        {
            try
            {
                while (true)
                {
                    var request = await _listener.GetContextAsync().WaitAsync(_lifetime.Token);
                    var action = request.Request.Url!.Segments[^1];
                    var json = await JsonSerializer.DeserializeAsync<JsonElement>(request.Request.InputStream,
                        cancellationToken: _lifetime.Token);
                    var message = json.Deserialize<PregelResourceMessage>(RemotePregelResourceCoordinator.Json)!;
                    Messages.Enqueue((action, message, json));
                    var (status, reply) = respond(action, message);
                    using var response = request.Response;
                    response.StatusCode = status;
                    response.ContentType = "application/json";
                    await JsonSerializer.SerializeAsync(response.OutputStream, reply, RemotePregelResourceCoordinator.Json, _lifetime.Token);
                }
            }
            catch (Exception error) when (_lifetime.IsCancellationRequested
                && error is OperationCanceledException or HttpListenerException or ObjectDisposedException) { }
        }

        public async ValueTask DisposeAsync()
        {
            _lifetime.Cancel();
            _listener.Close();
            await _loop;
            _lifetime.Dispose();
        }
    }
}

internal static class LocalEndpoint
{
    internal static string Address()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
    }
}
