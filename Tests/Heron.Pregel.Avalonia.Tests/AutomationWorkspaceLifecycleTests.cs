using global::Avalonia.Headless;
using Heron.Pregel.Automation;
using Heron.Pregel.Avalonia.ViewModels;
using Xunit;

namespace Heron.Pregel.Avalonia.Tests;

[CollectionDefinition(nameof(AutomationWorkspaceLifecycleTests), DisableParallelization = true)]
public sealed class AutomationWorkspaceLifecycleCollection;

[Collection(nameof(AutomationWorkspaceLifecycleTests))]
public sealed class AutomationWorkspaceLifecycleTests
{
    [Fact]
    [Anchor("Docs/pregel-avalonia.md#执行与页面生命周期")]
    public async Task DeactivatingPageCancelsFieldDiscoveryAndDiscardsLateChoices()
    {
        var root = Path.Combine(Path.GetTempPath(), $"pregel-field-discovery-{Guid.NewGuid():N}");
        try
        {
            using var session = HeadlessUnitTestSession.StartNew(typeof(global::Avalonia.Application));
            await session.Dispatch(async () =>
            {
                await using var host = new AutomationHost(new AutomationStore(root), Path.Combine(root, "evidence"), isActive: false);
                var template = new DynamicChoicesTemplate();
                using var registration = host.RegisterTemplate(template);
                using var page = new AutomationPageViewModel(host);
                page.SetPageActive(true);
                page.NewTaskCommand.Execute(Assert.Single(page.Templates));
                var editor = Assert.IsType<AutomationEditorViewModel>(page.Editor);
                var field = Assert.Single(editor.Fields);
                var originalChoice = Assert.Single(field.Choices);
                var originalValue = field.Value;
                var response = new TaskCompletionSource<IReadOnlyList<AutomationChoice>?>(TaskCreationOptions.RunContinuationsAsynchronously);
                template.NextChoices = response.Task;

                var refresh = editor.RefreshFieldChoicesCommand.ExecuteAsync(null);
                try
                {
                    Assert.False(refresh.IsCompleted);
                    Assert.False(template.DiscoveryToken.IsCancellationRequested);
                    page.SetPageActive(false);
                    Assert.True(template.DiscoveryToken.IsCancellationRequested);
                }
                finally
                {
                    response.SetResult([new AutomationChoice("late", "Late choice")]);
                }
                await refresh;

                Assert.Equal(originalChoice, Assert.Single(field.Choices));
                Assert.Equal(originalChoice, field.SelectedChoice);
                Assert.Equal(originalValue, field.Value);
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    [Anchor("Docs/pregel.md#脚本重新加载")]
    public async Task ExplicitReloadRecompilesSharedDependencyWithUnchangedEntry()
    {
        const string original = "original helper";
        const string updated = "updated helper";
        var root = Path.Combine(Path.GetTempPath(), $"pregel-script-reload-{Guid.NewGuid():N}");
        var scripts = Path.Combine(root, "scripts");
        var shared = Path.Combine(scripts, "Shared");
        Directory.CreateDirectory(shared);
        try
        {
            var entry = Path.Combine(scripts, "Entry.csx");
            var helper = Path.Combine(shared, "helper.csx");
            await File.WriteAllTextAsync(entry, """
                #load "Shared/helper.csx"
                return new MockTemplate();

                sealed class MockInput { }
                [TemplateId("mock.shared-reload")]
                sealed class MockTemplate : AutomationTemplate<MockInput>
                {
                    protected override IReadOnlyList<AutomationStep> PlanSteps(AutomationTask task, MockInput input) => [];
                    protected override Task<AutomationRunResult> RunAsync(AutomationRunContext context, MockInput input, CancellationToken token)
                        => Task.FromResult(AutomationRunResult.Succeeded(Helper.Value()));
                }
                """);
            await File.WriteAllTextAsync(helper, HelperSource(original));
            var entryBytes = await File.ReadAllBytesAsync(entry);
            var entryTimestamp = File.GetLastWriteTimeUtc(entry);
            var evidence = Path.Combine(root, "evidence");
            await using var host = new AutomationHost(new AutomationStore(Path.Combine(root, "store")), evidence,
                true, null, null, null, schedulingEnabled: false);
            await host.Scripts.OpenDirectoryAsync(scripts);
            var templateId = await host.Scripts.LoadAsync(entry);
            await RunLoadedTemplateAsync(original);

            await File.WriteAllTextAsync(helper, HelperSource(updated));
            await RunLoadedTemplateAsync(original);
            Assert.Equal(templateId, await host.Scripts.LoadAsync(entry));
            await RunLoadedTemplateAsync(updated);

            Assert.Equal(entryBytes, await File.ReadAllBytesAsync(entry));
            Assert.Equal(entryTimestamp, File.GetLastWriteTimeUtc(entry));

            async Task RunLoadedTemplateAsync(string expected)
            {
                var template = Assert.Single(host.Templates);
                var task = new AutomationTask { Id = "mock-task", TemplateId = template.Id };
                var context = new AutomationRunContext(task, Guid.NewGuid().ToString("N"), "manual",
                    new FilePregelRunObserver(evidence), _ => { });
                var result = await template.RunAsync(context, CancellationToken.None);
                Assert.Equal(AutomationRunStatus.Succeeded, result.Status);
                Assert.Equal(expected, result.Summary);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        static string HelperSource(string value) => $$"""
            static class Helper { public static string Value() => "{{value}}"; }
            """;
    }

    private sealed class DynamicChoicesTemplate : IAutomationTemplate
    {
        public string Id => "mock.dynamic-choices";
        public IReadOnlyList<AutomationField> Fields { get; } = [new("choice", "Choice", DisplayFieldKind.Choice, "initial")];
        public Task<IReadOnlyList<AutomationChoice>?> NextChoices { get; set; } =
            Task.FromResult<IReadOnlyList<AutomationChoice>?>([new AutomationChoice("initial", "Initial choice")]);
        public CancellationToken DiscoveryToken { get; private set; }

        public Task<IReadOnlyList<AutomationChoice>?> ListFieldChoicesAsync(AutomationTask task, string fieldKey, CancellationToken token)
        {
            DiscoveryToken = token;
            return NextChoices;
        }

        public IReadOnlyList<AutomationStep> PlanSteps(AutomationTask task) => [];
        public Task<AutomationRunResult> RunAsync(AutomationRunContext context, CancellationToken token) =>
            Task.FromResult(AutomationRunResult.Succeeded("done"));
    }
}
