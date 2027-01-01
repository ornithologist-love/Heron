#if DEBUG
using Avalonia.Controls;
using Avalonia.Threading;
using Heron.ClientControls;
using Heron.ClientFramework.Shell;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Collection(nameof(ShellWindowTests))]
[Anchor("Docs/client-controls.md#view-hot-reload")]
public sealed class ViewHotReloadTests
{
    private sealed class Page : ContentControl, IDisposable
    {
        internal int Disposals;
        public void Dispose() => Disposals++;
    }

    [Fact]
    public void EditorSnapshotTransfersTextAndSelectionWithoutKeepingTheControl()
    {
        HeadlessAppSupport.EnsureInitialized();
        var source = new TextBox { Text = "draft", SelectionStart = 1, SelectionEnd = 4 };
        var target = new TextBox();
        EditorState.Read(source).Apply(target);
        Assert.Equal("draft", target.Text);
        Assert.Equal(1, target.SelectionStart);
        Assert.Equal(4, target.SelectionEnd);
    }

    private sealed class Dependency
    {
        public sealed class Nested { }
    }

    private sealed class Editor : Control, IViewHotReloadGuard
    {
        public bool CanRefreshView { get; set; }
    }

    [Fact]
    public void ContainerRefreshWaitsForItsEditor()
    {
        HeadlessAppSupport.EnsureInitialized();
        var editor = new Editor();
        var owner = new Page { Content = editor };
        var window = new Window { Content = owner };
        var changes = 0;
        ViewHotReload.ObserveWhenIdle(owner, () => changes++);
        window.Show();
        try
        {
            Apply(typeof(Page));
            Apply(typeof(Page));
            Assert.Equal(0, changes);
            editor.CanRefreshView = true;
            Apply(typeof(Page));
            Assert.Equal(1, changes);
        }
        finally { window.Close(); }
    }

    [Fact]
    public void ObserversMatchOncePerBatchAndStopWhileDetached()
    {
        HeadlessAppSupport.EnsureInitialized();
        var owner = new Page();
        var model = new object();
        owner.DataContext = model;
        var window = new Window { Content = owner };
        var matches = 0;
        var module = 0;
        ViewHotReload.Observe(owner, () => matches++, typeof(Dependency));
        ViewHotReload.ObserveAssembly(owner, () => module++, typeof(Guid).Assembly);
        window.Show();
        try
        {
            Apply(typeof(Guid));
            Assert.Equal((0, 1), (matches, module));
            ViewHotReload.UpdateApplication([typeof(Dependency.Nested), typeof(Dependency)]);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal((1, 1), (matches, module));
            window.Content = null;
            Apply(typeof(Page));
            Assert.Equal((1, 1), (matches, module));
            window.Content = owner;
            Apply(typeof(Page));
            Assert.Equal((2, 2), (matches, module));
            Assert.Same(model, owner.DataContext);
        }
        finally { window.Close(); }
    }

    private static void Apply(Type type)
    {
        ViewHotReload.UpdateApplication([type]);
        Dispatcher.UIThread.RunJobs();
    }

    [Fact]
    [Anchor("Docs/client-framework.md#desktop-hot-reload")]
    public void SecondaryHeaderRefreshKeepsTheEditorAttached()
    {
        HeadlessAppSupport.EnsureInitialized();
        var editor = new TextBox { Text = "draft" };
        var window = new ShellSettingsWindow(body: editor);
        window.Show();
        try
        {
            var layout = Assert.IsType<Grid>(window.Content);
            var header = layout.Children[0];
            var detached = 0;
            editor.DetachedFromVisualTree += (_, _) => detached++;
            Assert.Same(window, TopLevel.GetTopLevel(editor));
            Apply(typeof(ShellWindow));
            Assert.NotSame(header, layout.Children[0]);
            Assert.Same(window, TopLevel.GetTopLevel(editor));
            Assert.Equal(0, detached);
        }
        finally { window.Close(); }
    }

    [Fact]
    public void RefreshOnlyMatchingAttachedSlotsAndDisposeReplacedContentOnce()
    {
        HeadlessAppSupport.EnsureInitialized();
        var first = new Page { Content = "draft" };
        var slot = new ContentControl { Content = first };
        var window = new Window { Content = slot };
        var count = 0;
        ViewHotReload.Bind(slot, () => { count++; return new Page(); },
            (old, next) => ((Page)next).Content = ((Page)old).Content, typeof(Guid));
        window.Show();
        try
        {
            Apply(typeof(string));
            Assert.Same(first, slot.Content);
            Apply(typeof(Page));
            Assert.Equal(1, first.Disposals);
            Assert.Equal("draft", Assert.IsType<Page>(slot.Content).Content);
            window.Content = null;
            Apply(typeof(Guid));
            Assert.Equal(1, count);
            window.Content = slot;
            Apply(typeof(Guid));
            Assert.Equal(2, count);
        }
        finally { window.Close(); }
    }

    [Fact]
    public void FailedTransferKeepsOriginalAndDoesNotBlockAnotherPreviewOrRefreshClosedWindows()
    {
        HeadlessAppSupport.EnsureInitialized();
        var old = new Page();
        var candidate = new Page();
        var first = new Window { Content = old };
        var second = new Window { Content = new Page() };
        var count = 0;
        ViewHotReload.Bind(first, () => candidate, (_, _) => throw new InvalidOperationException("transfer"));
        ViewHotReload.Bind(second, () => { count++; return new Page(); });
        first.Show();
        second.Show();
        try
        {
            Apply(typeof(Page));
            Assert.Same(old, first.Content);
            Assert.Equal(0, old.Disposals);
            Assert.Equal(1, candidate.Disposals);
            Assert.Equal(1, count);
        }
        finally { first.Close(); second.Close(); }
        Apply(typeof(Page));
        Assert.Equal(1, count);
        Assert.Equal(1, candidate.Disposals);
    }
}
#endif
