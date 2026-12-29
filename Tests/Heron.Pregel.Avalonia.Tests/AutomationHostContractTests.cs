using Heron.Pregel.Automation;
using Xunit;

namespace Heron.Pregel.Avalonia.Tests;

[Anchor("Docs/pregel.md#身份与宿主边界")]
public sealed class AutomationHostContractTests
{
    [Fact]
    [Anchor("Docs/pregel.md#脚本重新加载")]
    public async Task ScriptReloadHonorsTemplateCapabilitiesAndRecompilesSharedDependencies()
    {
        var root = Path.Combine(Path.GetTempPath(), "heron-script-contract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            const string original = "original helper";
            const string updated = "updated helper";
            var shared = Directory.CreateDirectory(Path.Combine(root, "Shared"));
            var helper = Path.Combine(shared.FullName, "helper.csx");
            await File.WriteAllTextAsync(helper, HelperSource(original));
            var plainPath = Path.Combine(root, "Plain.csx");
            await File.WriteAllTextAsync(plainPath, """
                #load "Shared/helper.csx"
                return new Plain();
                sealed class MockInput { }
                [TemplateId("mock.plain")]
                sealed class Plain : AutomationTemplate<MockInput>
                {
                    protected override IReadOnlyList<AutomationStep> PlanSteps(AutomationTask task, MockInput input) => [];
                    protected override Task<AutomationRunResult> RunAsync(AutomationRunContext context, MockInput input, CancellationToken token) =>
                        Task.FromResult(AutomationRunResult.Succeeded(Helper.Value()));
                }
                """);
            var entryBytes = await File.ReadAllBytesAsync(plainPath);
            var entryTimestamp = File.GetLastWriteTimeUtc(plainPath);
            var graphPath = Path.Combine(root, "Graph.csx");
            await File.WriteAllTextAsync(graphPath, """
                return Pregel.Define<string>("mock-graph").Then(new MockStep().Pass).Compile();
                sealed class MockStep
                {
                    public string Pass(string input, PregelNodeContext context, CancellationToken token) => input;
                }
                """);

            var store = new AutomationStore(Path.Combine(root, "store"));
            var evidence = Path.Combine(root, "evidence");
            await using var host = new AutomationHost(store, evidence, true, null, null, null, schedulingEnabled: false);
            await host.Scripts.OpenDirectoryAsync(root);
            var plainId = await host.Scripts.LoadAsync(plainPath);
            var graphId = await host.Scripts.LoadAsync(graphPath);
            var plain = Assert.IsType<AutomationScriptTemplate>(host.Templates.Single(template => template.Id == plainId));
            var graph = Assert.IsType<AutomationScriptTemplate>(host.Templates.Single(template => template.Id == graphId));
            Assert.False(plain.SupportsGraph);
            Assert.False(plain.SupportsReview);
            Assert.False(plain.SupportsReexecution);
            Assert.True(graph.SupportsGraph);
            Assert.True(graph.SupportsReview);
            Assert.True(graph.SupportsReexecution);

            var task = new AutomationTask { Id = "mock-task", Name = "Mock task", TemplateId = plainId };
            host.Save(task);
            var official = task with { Id = "official.0123456789abcdef01234567" };
            Assert.Equal(official.Id, host.RegisterInvocationTask(official, new Dictionary<string, string>()).Id);
            Assert.Equal(official.Id, host.GetOrCreateTask(official).Id);
            Assert.Equal(task.Id, host.GetOrCreateTask(task).Id);
            Assert.Throws<AutomationValidationException>(() => host.Save(task with { Id = "another-local" }));
            var failure = Assert.Throws<InvalidOperationException>(() => host.StartSelectedRun(task.Id, new HashSet<string> { "mock-step" }));
            Assert.Contains("只有 Graph 流程", failure.Message);
            Assert.Empty(host.History(task.Id));

            await RunLoadedTemplateAsync(original);

            await File.WriteAllTextAsync(helper, HelperSource(updated));
            await RunLoadedTemplateAsync(original);
            Assert.Equal(plainId, await host.Scripts.LoadAsync(plainPath));
            await RunLoadedTemplateAsync(updated);

            Assert.Equal(entryBytes, await File.ReadAllBytesAsync(plainPath));
            Assert.Equal(entryTimestamp, File.GetLastWriteTimeUtc(plainPath));

            async Task RunLoadedTemplateAsync(string expected)
            {
                var template = host.Templates.Single(t => t.Id == plainId);
                var context = new AutomationRunContext(task, Guid.NewGuid().ToString("N"), "manual",
                    new FilePregelRunObserver(evidence), _ => { });
                var result = await template.RunAsync(context, CancellationToken.None);
                Assert.Equal(AutomationRunStatus.Succeeded, result.Status);
                Assert.Equal(expected, result.Summary);
            }
        }
        finally { Directory.Delete(root, true); }

        static string HelperSource(string value) => $$"""
            static class Helper { public static string Value() => "{{value}}"; }
            """;
    }
}
