using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Rendering;
using Heron.ClientControls.Text;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Collection(nameof(ShellWindowTests))]
[Anchor("Docs/client-controls.md#render-as-edit")]
public sealed class RenderAsEditTests
{
    private const string Markdown = "---\r\ntitle: 示例\r\n---\r\n\r\n# 原文 **bold**\r\n\r\n| A | B |\r\n| --- | --- |\r\n| A\\|B | `text` |\r\n\r\n```python\r\nprint('你好')\r\n```\r\n";

    [Fact]
    [Anchor("Docs/client-controls.md#mermaid")]
    public void MermaidFallbackDoesNotDiscardUnsupportedOrOversizedSource()
    {
        Assert.NotNull(MarkdownMermaid.Build("sequenceDiagram\nA->>B: test").Error);
        Assert.NotNull(MarkdownMermaid.Build(new string('x', MarkdownMermaid.MaxSourceLength + 1)).Error);
        Assert.NotNull(MarkdownMermaid.Build("flowchart LR\nA -->").Error);
        var source = "```mermaid\nflowchart LR\nA --> B\n";
        Assert.Contains(MarkdownLayout.ParseWithTables(source, false).Marks, mark => mark.CodeFence is { DiagramEnd: -1 });
    }

    [Fact]
    public void SourceSwitchPreservesDocumentTextAndUndoAndPublishesThroughBinding()
    {
        HeadlessAppSupport.EnsureInitialized();
        var model = new TextBox { Text = Markdown };
        var control = new RenderAsEdit { ShowYamlFrontMatter = true };
        control.Bind(RenderAsEdit.TextProperty, new Binding(nameof(TextBox.Text)) { Source = model });
        var editor = Assert.IsAssignableFrom<TextEditor>(control.Content);
        var document = editor.Document;
        var window = new Window { Content = control, Width = 700, Height = 500 };
        window.Show();
        try
        {
            window.UpdateLayout();
            Assert.Equal(Markdown, control.Text);
            var headingStart = Markdown.IndexOf("原文", StringComparison.Ordinal);
            var edited = Markdown.Replace("原文", "修改", StringComparison.Ordinal);
            document.Replace(headingStart, "原文".Length, "修改");
            Assert.Equal(edited, model.Text);
            control.ShowSource = true;
            Assert.Same(document, editor.Document);
            Assert.Equal(edited, control.Text);
            control.Undo();
            Assert.Equal(Markdown, model.Text);
            control.ShowSource = false;
            Assert.Same(document, editor.Document);
            control.Redo();
            Assert.Equal(edited, model.Text);
        }
        finally { window.Close(); }
    }

    [Fact]
    public void ReadOnlyModeDoesNotTurnRenderedTableCellsIntoEditableInputs()
    {
        HeadlessAppSupport.EnsureInitialized();
        var control = new RenderAsEdit { Text = Markdown, IsReadOnly = true, ShowYamlFrontMatter = true };
        var editor = Assert.IsAssignableFrom<TextEditor>(control.Content);
        var window = new Window { Content = control, Width = 700, Height = 500 };
        window.Show();
        try
        {
            window.UpdateLayout();
            Assert.True(editor.IsReadOnly);
            ClickTableCell(control, window);
            Assert.Empty(control.GetVisualDescendants().OfType<TextBox>());
            control.ShowSource = true;
            Assert.True(editor.IsReadOnly);
            Assert.False(control.CanUndo);
            Assert.Equal(Markdown, control.Text);
        }
        finally { window.Close(); }
    }

    [Fact]
    public void TableEditEscapesOnlyUnescapedPipesAndIsUndoableInSourceMode()
    {
        HeadlessAppSupport.EnsureInitialized();
        var control = new RenderAsEdit { Text = Markdown, ShowYamlFrontMatter = true };
        var window = new Window { Content = control, Width = 700, Height = 500 };
        window.Show();
        try
        {
            window.UpdateLayout();
            ClickTableCell(control, window);
            var input = Assert.Single(control.GetVisualDescendants().OfType<TextBox>());
            Assert.Equal(@"A\|B", input.Text);
            input.Text = @"A\|B|C";
            control.ShowSource = true;
            Assert.Equal(Markdown.Replace(@"A\|B", @"A\|B\|C", StringComparison.Ordinal), control.Text);
            control.Undo();
            Assert.Equal(Markdown, control.Text);
        }
        finally { window.Close(); }
    }

    private static void ClickTableCell(RenderAsEdit control, Window window)
    {
        var cell = control.GetVisualDescendants().OfType<Border>()
            .First(b => b.Child is TextBlock && Grid.GetRow(b) == 1 && b.Parent is Grid g && g.ColumnDefinitions.Count == 2);
        Assert.True(cell.Bounds.Width > 0 && cell.Bounds.Height > 0, $"Cell bounds: {cell.Bounds}");
        var point = cell.TranslatePoint(new Rect(cell.Bounds.Size).Center, window)!.Value;
        Assert.True(new Rect(window.ClientSize).Contains(point), $"Point: {point}; window: {window.ClientSize}");
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.True(window.GetVisualsAt(point).Contains(cell), string.Join(", ", window.GetVisualsAt(point).Select(v => v.GetType().Name)));
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    [Fact]
    public void AutomationValueEditsTheDocumentAndCannotBypassReadOnly()
    {
        HeadlessAppSupport.EnsureInitialized();
        var control = new RenderAsEdit { Text = Markdown };
        AutomationProperties.SetName(control, "Report");
        var peer = ControlAutomationPeer.CreatePeerForElement(control);
        var value = Assert.IsAssignableFrom<IValueProvider>(peer);
        Assert.Equal("Report", peer.GetName());
        Assert.Equal(Markdown, value.Value);
        value.SetValue("# Updated");
        Assert.Equal("# Updated", control.Text);
        control.Undo();
        Assert.Equal(Markdown, value.Value);
        control.IsReadOnly = true;
        Assert.True(value.IsReadOnly);
        Assert.Throws<InvalidOperationException>(() => value.SetValue("must not write"));
        Assert.Equal(Markdown, value.Value);
    }

    [Theory]
    [InlineData("<!DOCTYPE svg [<!ENTITY x SYSTEM 'file:///missing'>]><svg viewBox='0 0 40 20'><title>&x;</title><rect width='40' height='20'/></svg>")]
    [InlineData("<svg viewBox='0 0 40 20'><script>example</script><rect width='40' height='20'/></svg>")]
    [InlineData("<svg viewBox='0 0 40 20'><image href='https://example.org/logo.png'/></svg>")]
    [InlineData("<svg viewBox='0 0 40 20'><rect width='40' height='20' fill='url(https://example.org/color)'/></svg>")]
    public void RejectsActiveAndExternalSvgContent(string svg)
    {
        HeadlessAppSupport.EnsureInitialized();
        Assert.Null(ReadSvg(svg));
    }

    private static Avalonia.Media.DrawingImage? ReadSvg(string svg)
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(svg));
        return MarkdownSvg.Load(stream);
    }
}
