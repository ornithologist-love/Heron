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
