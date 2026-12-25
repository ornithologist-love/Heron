using global::Avalonia.Controls;
using global::Avalonia.Threading;
using AvaloniaEdit;
using Heron.ClientControls.Text;
using Heron.Pregel.Avalonia.ViewModels;
using Heron.Pregel.Avalonia.Views;
using Xunit;

namespace Heron.Pregel.Avalonia.Tests;

[Collection("Pregel Avalonia UI")]
[Anchor("Docs/pregel-avalonia.md#artifact-markdown-preview")]
public sealed class AutomationArtifactsTests
{
    [Fact]
    public void MarkdownTogglesOnOneReadOnlyDocumentAndNonMarkdownKeepsItsSourcePreview()
    {
        AutomationWorkspaceTests.EnsureHeadlessApplication();
        const string markdown = "# Report\r\n\r\n| Metric | Value |\r\n| --- | ---: |\r\n| CPU | 42 |\r\n";
        using var model = new AutomationArtifactsViewModel { PreviewText = markdown, IsMarkdown = true };
        var view = new AutomationArtifactsView { DataContext = model };
        var window = new Window { Content = view, Width = 880, Height = 630 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var native = view.FindControl<RenderAsEdit>("MarkdownDocument")!;
            var source = view.FindControl<AutomationArtifactCodeView>("ArtifactSource")!;
            var editor = Assert.IsAssignableFrom<TextEditor>(native.Content);
            var document = editor.Document;
            Assert.True(native.IsVisible);
            Assert.True(native.IsReadOnly);
            Assert.False(source.IsVisible);
            native.HighlightMatch(2, 6);
            var selected = editor.SelectedText;
            model.ToggleMarkdownCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(native.IsVisible);
            Assert.True(native.ShowSource);
            Assert.False(source.IsVisible);
            Assert.Same(document, editor.Document);
            Assert.Equal(selected, editor.SelectedText);
            Assert.Equal(markdown, native.Text);
            Assert.False(editor.ShowLineNumbers);
            model.ShowLineNumbers = true;
            Assert.True(editor.ShowLineNumbers);

            model.IsJsonString = true;
            model.JsonSource = System.Text.Json.JsonSerializer.Serialize(markdown);
            Assert.True(native.IsVisible);
            Assert.False(native.ShowSource);
            model.ShowJsonSource = true;
            Dispatcher.UIThread.RunJobs();
            Assert.False(native.IsVisible);
            Assert.True(source.IsVisible);
            Assert.Equal(model.JsonSource, source.Text);

            model.IsMarkdown = false;
            model.IsText = true;
            model.ShowJsonSource = false;
            model.JsonSource = null;
            model.PreviewText = "plain text";
            Dispatcher.UIThread.RunJobs();
            Assert.False(native.IsVisible);
            Assert.Empty(native.Text);
            Assert.True(source.IsVisible);
            Assert.Equal("plain text", source.Text);
        }
        finally { window.Close(); }
    }
}
