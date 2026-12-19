using System.Net;
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Heron.Pregel.Automation;
using Xunit;

namespace Heron.AutomationTenants.Tests;

[CollectionDefinition("Tenant runtime", DisableParallelization = true)]
public sealed class TenantRuntimeCollection { }

[Collection("Tenant runtime")]
[Anchor("Docs/automation-tenants.md")]
public sealed class WorkerReconnectTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_lost_log_acknowledgement_survives_worker_restart_without_duplicates_or_gaps(bool dispatched, bool deltaReports)
    {
        using var temporary = new TempDirectory();
        var evidence = Path.Combine(temporary.Path, "evidence");
        Directory.CreateDirectory(evidence);
        var original = Encoding.UTF8.GetBytes("{\"message\":\"pear🍐\"}\r\n{\"message\":\"plum李\"}\n");
        File.WriteAllBytes(Path.Combine(evidence, "events.jsonl"), original);
        var store = new AutomationStore(Path.Combine(temporary.Path, "automation"));
        await using var host = new AutomationHost(store, evidence, true, null, null, null, schedulingEnabled: false);
        using var registration = host.RegisterTemplate(new MockTemplate());
        var task = new AutomationTask { Id = "mock-task", TemplateId = "mock-template", Name = "Mock" };
        host.Save(task);
        await using var peer = new WorkerPeer(task, store, evidence, dispatched, deltaReports);
        var previous = RemoteAutomationEnvironment.CurrentOrNull;
        RemoteAutomationEnvironment.Configure(new()
        {
            LocalRoot = () => temporary.Path, ScriptsRoot = () => Path.Combine(temporary.Path, "scripts"),
            SharedRoot = () => Path.Combine(temporary.Path, "scripts", "Shared"), ClientInstance = () => "mock",
            AgentConfig = () => new(true, peer.Address), DefaultServerUrl = () => peer.Address,
            ResourceServerUrl = () => null, ResourceDomainDirectory = () => Path.Combine(temporary.Path, "resource-domain"),
            ResourceQueueTimeout = () => null, OfficialSourceUrl = peer.Address + "source/",
            StartProcess = (_, _, _) => throw new InvalidOperationException("An existing run must not start another process"),
            QueryPublishedSource = (_, _, _) => Task.FromResult(new RemoteAutomationPublishedSource("", null))
        });
        try
        {
            using var firstLifetime = new CancellationTokenSource();
            var first = new RemoteAutomationAgent(host, new(peer.Address, "mock", "missing-cli"), RemoteAutomationEnvironment.Current)
                .RunAsync(firstLifetime.Token);
            await peer.LostAcknowledgement.Task.WaitAsync(TimeSpan.FromSeconds(20));
            firstLifetime.Cancel();
            await first.WaitAsync(TimeSpan.FromSeconds(10));

            using var secondLifetime = new CancellationTokenSource();
            var second = new RemoteAutomationAgent(host, new(peer.Address, "mock", "missing-cli"), RemoteAutomationEnvironment.Current)
                .RunAsync(secondLifetime.Token);
            await peer.Completed.Task.WaitAsync(TimeSpan.FromSeconds(20));
            secondLifetime.Cancel();
            await second.WaitAsync(TimeSpan.FromSeconds(10));

            peer.Received.ToArray().Should().Equal(original);
            peer.ReportedFingerprint.Should().Be("mock-revision");
            peer.UploadOffsets.Count.Should().BeGreaterThanOrEqualTo(2);
            peer.UploadOffsets.Take(2).Should().OnlyContain(offset => offset == 0, "the first acknowledgement was lost before persistence");
            if (deltaReports)
            {
                peer.RejectedReports.Should().BePositive("a rejected older report must not block the following delivery");
                peer.SnapshotReports.Should().Be(1, "a log acknowledgement must not repeat the terminal graph");
                peer.ConfirmedRevision.Should().Be(1);
            }
            else
                peer.SnapshotReports.Should().Be(dispatched ? 2 : 1,
                    "a legacy peer requires a full snapshot with its final log confirmation");
        }
        finally { RemoteAutomationEnvironment.Restore(previous); }
    }

    [Fact]
    public void Progress_contains_only_changed_nodes_until_the_final_record()
    {
        var leaf = new AutomationStepRecord { Key = "leaf", State = AutomationStepState.Running };
        var stage = new AutomationStepRecord { Key = "stage", Children = [leaf, new() { Key = "other" }] };
        var first = new AutomationRunRecord
        {
            RunId = "mock", Revision = 3, Status = AutomationRunStatus.Running, Steps = [stage],
            Artifacts = [new() { Id = "attachment", Name = "sample.txt" }], EvidenceDirectories = ["mock-folder"]
        };
        RunProgress.View(first).Artifacts.Should().BeEmpty();
        RunProgress.View(first).EvidenceDirectories.Should().BeEmpty();
        var baseline = RunProgress.Capture(first)!;
        var next = first with { Revision = 7, Steps = [stage with { Children = [leaf with { Progress = .5 }, stage.Children[1]] }] };
        var change = baseline.Diff(next)!.Steps.Should().ContainSingle().Subject;
        change.Path.Should().Equal(0, 0);
        change.Step.Progress.Should().Be(.5);
        baseline.Diff(first with { Revision = 8, Steps = [] }).Should().BeNull();
        var final = next with { Status = AutomationRunStatus.Succeeded, Revision = 9 };
        RunProgress.View(final).Should().BeSameAs(final);
        baseline.Diff(final).Should().BeNull();
    }

    private sealed class MockInput { public MockInput() { } }
    [TemplateId("mock-template"), DisplayName("Mock")]
    private sealed class MockTemplate : AutomationTemplate<MockInput>
    {
        protected override IReadOnlyList<AutomationStep> PlanSteps(AutomationTask task, MockInput input) => [];
        protected override Task<AutomationRunResult> RunAsync(AutomationRunContext context, MockInput input, CancellationToken token) =>
            throw new InvalidOperationException("The observation fixture must never execute");
    }

    private sealed class WorkerPeer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _lifetime = new();
        private readonly Task _loop;
        private readonly AutomationTask _task;
        private readonly AutomationStore _store;
        private readonly string _evidence;
        private readonly bool _dispatched;
        private readonly bool _deltaReports;
        public int RejectedReports { get; private set; }
        public long? ConfirmedRevision { get; private set; }
        private const string RemoteId = "mock-remote-run";
        private bool _created;
        public string Address { get; } = LocalEndpoint.Address();
        public MemoryStream Received { get; } = new();
        public List<long> UploadOffsets { get; } = [];
        public string? ReportedFingerprint { get; private set; }
        public int SnapshotReports { get; private set; }
        public TaskCompletionSource LostAcknowledgement { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public WorkerPeer(AutomationTask task, AutomationStore store, string evidence, bool dispatched, bool deltaReports)
        {
            _deltaReports = deltaReports;
            _task = task; _store = store; _evidence = evidence; _dispatched = dispatched;
            _listener.Prefixes.Add(Address); _listener.Start();
            _loop = Listen();
        }

        private async Task Listen()
        {
            try
            {
                while (!_lifetime.IsCancellationRequested)
                {
                    var context = await _listener.GetContextAsync().WaitAsync(_lifetime.Token);
                    await Handle(context);
                }
            }
            catch (Exception error) when (_lifetime.IsCancellationRequested && error is OperationCanceledException or HttpListenerException or ObjectDisposedException) { }
        }

        private async Task Handle(HttpListenerContext context)
        {
            try
            {
                var path = context.Request.Url!.AbsolutePath;
                object response;
                if (path == "/source/catalog.json") response = new
                {
                    shared = new { id = "Shared", revision = "1", sha256 = new string('0', 64), archive = "Shared.zip" },
                    scripts = Array.Empty<object>()
                };
                else if (path.EndsWith("/poll", StringComparison.Ordinal))
                {
                    if (!_created)
                    {
                        _created = true;
                        if (_deltaReports)
                            _store.Upsert(new()
                            {
                                TaskId = _task.Id, RunId = "older", TaskSnapshot = _task, RemoteRequestId = "blocked",
                                QueuedAt = DateTimeOffset.UtcNow, Status = AutomationRunStatus.Failed, Revision = 4
                            });
                        _store.Upsert(new()
                        {
                            TaskId = _task.Id, RunId = "mock-local-run", TaskSnapshot = _task,
                            RemoteRequestId = _dispatched ? RemoteId : null,
                            QueuedAt = DateTimeOffset.UtcNow, Status = AutomationRunStatus.Succeeded,
                            Revision = 1, EvidenceDirectories = [_evidence],
                            EnvironmentFingerprint = new Dictionary<string, string> { ["config_revision"] = "mock-revision" }
                        });
                    }
                    response = new
                    {
                        task_catalog = new[] { new { id = _task.Id, name = "Mock", definition_ids = new[] { _task.TemplateId } } },
                        delta_reports = _deltaReports,
                        requests = _dispatched && !Completed.Task.IsCompleted
                            ? (_deltaReports ? new[] { "blocked", RemoteId } : new[] { RemoteId })
                                .Select(id => new { id, task_id = _task.Id, state = "accepted" }).ToArray()
                            : []
                    };
                }
                else
                {
                    using var body = await JsonDocument.ParseAsync(context.Request.InputStream);
                    if (path.EndsWith("/observations", StringComparison.Ordinal)) response = new { id = RemoteId };
                    else if (path.EndsWith("/logs", StringComparison.Ordinal))
                    {
                        var offset = body.RootElement.GetProperty("offset").GetInt64();
                        UploadOffsets.Add(offset);
                        var bytes = Encoding.UTF8.GetBytes(string.Join('\n', body.RootElement.GetProperty("lines")
                            .EnumerateArray().Select(line => line.GetString())) + "\n");
                        if (offset == Received.Length) Received.Write(bytes);
                        if (!LostAcknowledgement.Task.IsCompleted)
                        {
                            context.Response.Abort();
                            LostAcknowledgement.TrySetResult();
                            return;
                        }
                        response = new { next_offset = Received.Length };
                    }
                    else
                    {
                        if (path.EndsWith("/blocked/report", StringComparison.Ordinal))
                        {
                            RejectedReports++;
                            context.Response.StatusCode = 413;
                            context.Response.Close();
                            return;
                        }
                        if (body.RootElement.TryGetProperty("snapshot", out var snapshot))
                        {
                            SnapshotReports++;
                            ReportedFingerprint = snapshot.GetProperty("environment_fingerprint").GetProperty("config_revision").GetString();
                        }
                        if (body.RootElement.TryGetProperty("logs_complete", out var complete) && complete.GetBoolean())
                        {
                            if (body.RootElement.TryGetProperty("completed_revision", out var revision))
                                ConfirmedRevision = revision.GetInt64();
                            Completed.TrySetResult();
                        }
                        response = new { };
                    }
                }
                var result = JsonSerializer.SerializeToUtf8Bytes(response);
                context.Response.ContentType = "application/json"; context.Response.ContentLength64 = result.Length;
                await context.Response.OutputStream.WriteAsync(result);
            }
            catch (Exception error) when (error is IOException or HttpListenerException or ObjectDisposedException) { }
            finally { context.Response.Close(); }
        }

        public async ValueTask DisposeAsync()
        {
            _lifetime.Cancel(); _listener.Close();
            await _loop;
            Received.Dispose(); _lifetime.Dispose();
        }
    }
}
