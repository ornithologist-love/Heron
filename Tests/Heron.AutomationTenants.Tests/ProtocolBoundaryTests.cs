using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Heron.AutomationTenants;
using Heron.Pregel;
using Heron.Pregel.Automation;
using Heron.Pregel.Tooling;
using Graph = Heron.Pregel.Pregel;
using Xunit;

namespace Heron.AutomationTenants.Tests;

[Anchor("Docs/automation-tenants.md")]
public sealed class ProtocolBoundaryTests
{
    private static readonly JsonSerializerOptions WireJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
    };

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Log_cursor_counts_original_utf8_bytes_and_holds_a_partial_tail(string newline)
    {
        using var temporary = new TempDirectory();
        var first = "{\"fruit\":\"梨🍐\"}" + newline;
        var second = "{\"fruit\":\"李\"}" + newline;
        var partial = "{\"fruit\":\"未完";
        var path = Path.Combine(temporary.Path, "events.jsonl");
        File.WriteAllText(path, first + second + partial, new UTF8Encoding(false));

        var batch = Utf8EventLog.Read(path, 0);
        var acknowledged = Encoding.UTF8.GetBytes(string.Join('\n', batch.Lines) + "\n");
        acknowledged.Should().Equal(Encoding.UTF8.GetBytes(first + second));
        Utf8EventLog.Read(path, acknowledged.Length).Lines.Should().BeEmpty();

        File.AppendAllText(path, "\"}" + newline, new UTF8Encoding(false));
        var resumed = Utf8EventLog.Read(path, acknowledged.Length);
        var remaining = Encoding.UTF8.GetBytes(string.Join('\n', resumed.Lines) + "\n");
        acknowledged.Concat(remaining).Should().Equal(File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("root", "subgraph_root_mismatch")]
    [InlineData("child", "subgraph_fingerprint_mismatch")]
    [InlineData("path", "subgraph_path_missing")]
    [InlineData("codec", "mutation_input_codec")]
    public void Mutations_reject_a_different_root_path_fingerprint_or_input_codec(string changed, string code)
    {
        var (graph, request) = Invocation(new());
        var invalid = changed switch
        {
            "root" => request with { RootGraphFingerprint = "unregistered-root" },
            "child" => request with { GraphFingerprint = "another-child" },
            "path" => request with { MutationPath = ["unregistered-child"] },
            _ => request with { Input = request.Input with { CodecId = "another-codec" } }
        };
        var wire = JsonSerializer.Serialize(invalid, WireJson);
        var received = JsonSerializer.Deserialize<PregelMutationExecutionRequest>(wire, WireJson)!;
        var resolve = () => PregelMutations.Resolve(graph.Compiled, received);
        resolve.Should().Throw<PregelException>().Which.Code.Should().Be(code);
    }

    [Fact]
    public void A_source_path_in_the_wire_payload_does_not_select_executable_code()
    {
        var (graph, request) = Invocation(new());
        var node = JsonSerializer.SerializeToNode(request, WireJson)!.AsObject();
        node["script_path"] = "unregistered/foreign.csx";
        var received = node.Deserialize<PregelMutationExecutionRequest>(WireJson)!;
        var resolved = PregelMutations.Resolve(graph.Compiled, received);
        resolved.Definition.Should().BeSameAs(graph.Compiled.Definition.Mutations.Single().Template);
        received.Should().BeEquivalentTo(request);
    }

    [Fact]
    public void Mutation_request_result_and_interrupt_keep_the_existing_wire_fields()
    {
        var (_, request) = Invocation(new());
        var payload = JsonSerializer.SerializeToElement(request with
        {
            ParentResourceContext = new("mock-coordinator", "mock-lease"),
            ResourceAdmission = new("mock-admission")
        }, WireJson);
        Fields(payload).Should().BeEquivalentTo(new[]
        {
            "parent_run_id", "node_id", "invocation_id", "child_run_id", "mutation_path", "input",
            "target", "root_graph_fingerprint", "graph_fingerprint", "resume_value", "resume_interrupt_id",
            "parent_resource_context", "resource_queue_timeout", "resource_admission"
        });
        Fields(payload.GetProperty("input")).Should().BeEquivalentTo(new[] { "codec_id", "data" });
        Fields(payload.GetProperty("parent_resource_context")).Should().BeEquivalentTo(new[] { "coordinator_id", "lease_id" });
        Fields(payload.GetProperty("resource_admission")).Should().BeEquivalentTo(new[] { "request_id", "queue_deadline_utc" });
        var result = new PregelMutationExecutionResult(request.ChildRunId, PregelRunStatus.Interrupted,
            Interrupt: new("mock-interrupt", "waiting", request.Input));
        var resultPayload = JsonSerializer.SerializeToElement(result, WireJson);
        Fields(resultPayload).Should().BeEquivalentTo(new[] { "child_run_id", "status", "output", "error", "interrupt" });
        Fields(resultPayload.GetProperty("interrupt")).Should().BeEquivalentTo(new[] { "interrupt_id", "reason", "payload" });
        resultPayload.GetProperty("status").GetString().Should().Be("interrupted");
        resultPayload.Deserialize<PregelMutationExecutionResult>(WireJson).Should().BeEquivalentTo(result);
    }

    [Fact]
    public void Independent_task_binding_preserves_the_invocation_and_checks_the_installed_leaf()
    {
        var steps = new MockSteps();
        var (_, original) = Invocation(steps);
        var leaf = Graph.Define<MockInput>("mock-child").Then(steps.Transform).Compile();
        var worker = Graph.Define<MockInput>("mock-worker").Graph("local", leaf).Compile();
        var binding = new AutomationSubgraphTask("MockWorker", worker.Compiled, ["local"], new Dictionary<string, string>());
        var rebound = RemoteSubgraphExecutor.BindTask(original, binding);
        rebound.Should().BeEquivalentTo(original with
        {
            MutationPath = ["local"], RootGraphFingerprint = worker.Compiled.Definition.Fingerprint
        });
        PregelMutations.Resolve(worker.Compiled, rebound).Definition.Fingerprint.Should().Be(original.GraphFingerprint);
        var invalid = () => RemoteSubgraphExecutor.BindTask(original with { GraphFingerprint = "different" }, binding);
        invalid.Should().Throw<PregelException>().Which.Code.Should().Be("subgraph_fingerprint_mismatch");
        steps.TransformCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_pool_delivery_runs_on_its_bound_target_and_replays_its_typed_output()
    {
        using var temporary = new TempDirectory();
        var steps = new MockSteps();
        var (graph, request) = Invocation(steps);
        var script = new AutomationGraphScript("mock-script", "script.csx", temporary.Path, graph);
        var task = new AutomationTask { TemplateId = script.Id };
        var context = new AutomationRunContext(task, "mock-delivery", "remote",
            new FilePregelRunObserver(Path.Combine(temporary.Path, "logs")), _ => { });
        var unbound = script.BindSubgraph(request with { Target = "pool:workers" });
        unbound.Validate(task).Should().Contain("pool:workers");
        var execute = () => unbound.RunAsync(context, CancellationToken.None);
        (await execute.Should().ThrowAsync<PregelException>()).Which.Code.Should().Be("subgraph_target_mismatch");
        steps.TransformCalls.Should().Be(0);

        var bound = script.BindSubgraph(request with { Target = Environment.MachineName });
        bound.Validate(task).Should().BeNull();
        var result = await bound.RunAsync(context, CancellationToken.None);
        result.Status.Should().Be(AutomationRunStatus.Succeeded, result.Summary);
        CheckpointCodecs.Json<string>(allowNull: true).Decode(result.EncodedOutput!.Data)
            .Should().Be(new MockInput().Value.ToUpperInvariant());
        var replay = await bound.RunAsync(context, CancellationToken.None);
        replay.SubgraphResult.Should().BeEquivalentTo(result.SubgraphResult);
        steps.TransformCalls.Should().Be(1);
    }

    [Fact]
    [Anchor("Docs/pregel-engine.md#mutation预编译规则与运行拓扑")]
    public async Task Host_routes_nested_machine_targets_with_inherited_resources_and_child_logs()
    {
        using var temporary = new TempDirectory();
        var steps = new MockSteps();
        var leaf = Graph.Define<MockInput>("mock-leaf").Then(steps.Transform).MutexRules(typeof(MockMutex)).Compile();
        var child = Graph.Define<MockInput>("mock-child").Graph("leaf", leaf, _ => Environment.MachineName).Compile();
        var root = Graph.Define<MockInput>("mock-root").Graph("child", child, _ => Environment.MachineName)
            .MutexRules(typeof(MockMutex)).Compile();
        var script = new AutomationGraphScript("mock-script", "script.csx", temporary.Path,
            DynamicPregelGraph.Adapt(root), _ => new MockInput());
        var task = new AutomationTask { TemplateId = script.Id };
        var logs = Path.Combine(temporary.Path, "logs");
        var context = new AutomationRunContext(task, "mock-run", "manual", new FilePregelRunObserver(logs), _ => { });
        using var scope = PregelResourceScope.Enter(new PregelLocalResourceCoordinator(), TimeSpan.FromSeconds(2));
        var result = await script.RunAsync(context, CancellationToken.None);

        result.Status.Should().Be(AutomationRunStatus.Succeeded, result.Summary);
        steps.TransformCalls.Should().Be(1);
        var runDirectory = Directory.GetDirectories(logs).Should().ContainSingle().Which;
        File.ReadLines(Path.Combine(runDirectory, "events.jsonl")).Select(line => JsonSerializer.Deserialize<PregelRunEvent>(line))
            .Should().Contain(value => value!.Kind == "subgraph.event");
        Directory.GetFiles(Path.Combine(runDirectory, "instances"), "events.jsonl", SearchOption.AllDirectories).Should().HaveCount(2);
    }

    private static IEnumerable<string> Fields(JsonElement value) => value.EnumerateObject().Select(property => property.Name);

    private static (DynamicPregelGraph Graph, PregelMutationExecutionRequest Request) Invocation(MockSteps steps)
    {
        var child = Graph.Define<MockInput>("mock-child").Then(steps.Transform).Compile();
        var root = Graph.Define<MockInput>("mock-root").Then(Pass)
            .Graph("branch", child, target: _ => "pool:workers").Compile();
        var mutation = root.Compiled.Definition.Mutations.Single();
        var codec = CheckpointCodecs.Json<MockInput>();
        return (DynamicPregelGraph.Adapt(root), new("mock-parent", mutation.Entry.Value, "mock-invocation", "mock-child-run",
            [mutation.Id], new(codec.CodecId, codec.Encode(new())), "pool:workers", root.Compiled.Definition.Fingerprint,
            mutation.Template.Fingerprint));
    }

    private static void Pass(MockInput input, PregelNodeContext context, CancellationToken token) { }
    private sealed class MockSteps
    {
        public int TransformCalls { get; private set; }
        public string Transform(MockInput input, PregelNodeContext context, CancellationToken token)
        {
            TransformCalls++;
            return input.Value.ToUpperInvariant();
        }
    }
    [MutexRule("mock:exclusive")]
    private sealed class MockMutex;
    private sealed class MockInput { public string Value { get; init; } = "apricot"; }
}

internal sealed class TempDirectory : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "heron-tenants-" + Guid.NewGuid().ToString("N"));
    public TempDirectory() => Directory.CreateDirectory(Path);
    public void Dispose() => Directory.Delete(Path, recursive: true);
}
