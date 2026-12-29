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

    [Theory]
    [InlineData("csharp", "var n = Console.WriteLine(42); // 语法", "WriteLine", "42")]
    [InlineData("python", "def hello(): return 42 # 语法", "hello", "42")]
    public void FencedCodeKeepsCallableAndNumberAsDistinctThemeRoles(string language, string code, string callable, string number)
    {
        var source = $"```{language}\r\n{code}\r\n```";
        var mark = Assert.Single(MarkdownLayout.ParseWithTables(source, false).Marks, m => m.Language is not null);
        var block = Assert.IsType<MarkdownCodeBlock>(MarkdownCodeBlock.Create(source, mark, allowNative: false));
        try
        {
            var runs = block.OnLine(mark.Start).ToArray();
            Assert.Contains(runs, run => run.Brush == "SyntaxCallableBrush" && source[run.Start..run.End].Trim() == callable);
            Assert.Contains(runs, run => run.Brush == "SyntaxNumberBrush" && source[run.Start..run.End] == number);
            Assert.Contains(runs, run => run.Brush == "SyntaxCommentBrush" && source[run.Start..run.End].Contains("语法"));
        }
        finally { block.Dispose(); }
    }

    [Theory]
    [InlineData("flowchart LR\nA[接收] -->|通过| B{完成}", 2)]
    [InlineData("stateDiagram-v2\n[*] --> Ready\nReady --> [*]", 3)]
    [Anchor("Docs/client-controls.md#mermaid")]
    public void MermaidParserProducesNativeLayoutCoordinates(string source, int nodes)
    {
        var preview = MarkdownMermaid.Build(source);
        Assert.Null(preview.Error);
        Assert.NotNull(preview.Graph);
        Assert.Equal(nodes, preview.Graph.Nodes.Count);
        Assert.All(preview.Graph.Edges, edge => Assert.True(edge.Points.Count >= 2));
    }

    [Fact]
    [Anchor("Docs/client-controls.md#mermaid")]
    public void MermaidUsesSameDocumentForPreviewEditingAndUndo()
    {
        HeadlessAppSupport.EnsureInitialized();
        const string markdown = "Before\r\n\r\n```mermaid\r\nflowchart LR\r\nA[Start] --> B[Done]\r\n```\r\n\r\nAfter";
        var control = new RenderAsEdit { Text = markdown };
        var editor = Assert.IsAssignableFrom<TextEditor>(control.Content);
        var window = new Window { Content = control, Width = 540, Height = 460 };
        window.Show();
        try
        {
            void Render() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
            void Click(string automationName)
            {
                Render();
                var button = Assert.Single(control.GetVisualDescendants().OfType<Button>(), b => AutomationProperties.GetName(b) == automationName);
                Assert.IsAssignableFrom<IInvokeProvider>(ControlAutomationPeer.CreatePeerForElement(button)).Invoke();
                Render();
            }
            Render();
            Assert.Single(control.GetVisualDescendants().OfType<MarkdownMermaid.Canvas>());
            Click("编辑 Mermaid 图表");
            Assert.Empty(control.GetVisualDescendants().OfType<MarkdownMermaid.Canvas>());
            Assert.Equal(markdown.IndexOf("flowchart", StringComparison.Ordinal), editor.CaretOffset);
            editor.Document.Replace(markdown.IndexOf("Start", StringComparison.Ordinal), 5, "开始");
            Click("预览 Mermaid 图表");
            Assert.Single(control.GetVisualDescendants().OfType<MarkdownMermaid.Canvas>());
            Assert.Equal(markdown.Replace("Start", "开始"), control.Text);
            control.Undo();
            Assert.Equal(markdown, control.Text);
            control.IsReadOnly = true;
            Click("查看 Mermaid 源码");
            Assert.True(editor.IsReadOnly);
            Assert.False(control.ShowSource);
            Click("预览 Mermaid 图表");
            var match = control.FindAll("Start").Single();
            control.HighlightMatch(match.Offset, match.Length);
            Render();
            Assert.Equal("Start", editor.SelectedText);
            Assert.Empty(control.GetVisualDescendants().OfType<MarkdownMermaid.Canvas>());
            Assert.Equal(markdown, control.Text);
        }
        finally { window.Close(); }
    }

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
    public void RevealingLineKeepsTheSelectedPresentation()
    {
        HeadlessAppSupport.EnsureInitialized();
        var control = new RenderAsEdit { Text = Markdown };
        var editor = Assert.IsAssignableFrom<TextEditor>(control.Content);
        var window = new Window { Content = control, Width = 700, Height = 500 };
        window.Show();
        try
        {
            control.RevealLine(5);
            Assert.False(control.ShowSource);
            Assert.Equal(editor.Document.GetLineByNumber(5).Offset, editor.CaretOffset);
            control.ShowSource = true;
            control.RevealLine(3);
            Assert.True(control.ShowSource);
            Assert.Equal(editor.Document.GetLineByNumber(3).Offset, editor.CaretOffset);
            Assert.Equal(Markdown, control.Text);
        }
        finally { window.Close(); }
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
    public void CompactWideTableScrollsInsideEditorAndKeepsOptionalDelimitersUnchanged()
    {
        HeadlessAppSupport.EnsureInitialized();
        const string markdown = "A | B | C | D\n--- | --- | --- | ---\nx | y | z | w\n";
        var control = new RenderAsEdit { Text = markdown, Compact = true, IsReadOnly = true };
        var window = new Window { Content = control, Width = 210, Height = 400 };
        window.Show();
        try
        {
            window.UpdateLayout();
            var table = Assert.Single(control.GetVisualDescendants().OfType<Grid>(), g => g.ColumnDefinitions.Count == 4);
            var scroller = table.FindAncestorOfType<ScrollViewer>();
            Assert.NotNull(scroller);
            Assert.True(scroller.Extent.Width > scroller.Viewport.Width);
            Assert.True(scroller.Bounds.Width <= control.Bounds.Width);
            control.ShowSource = true;
            Assert.Equal(markdown, control.Text);
        }
        finally { window.Close(); }
    }

    [Fact]
    public void ReadOnlySectionsKeepOneSelectionAndIsolateUnclosedFences()
    {
        HeadlessAppSupport.EnsureInitialized();
        const string first = "### 用户\n\n```text\n未关闭代码块\n\n";
        const string second = "### 助手\n\n| A | B |\n| --- | --- |\n| 后续 | 答复 |\n";
        var control = new RenderAsEdit { Compact = true };
        control.SetReadOnlyDocument(first + second, [first.Length]);
        var window = new Window { Content = control, Width = 360, Height = 500 };
        window.Show();
        try
        {
            window.UpdateLayout();
            Assert.Contains(control.GetVisualDescendants().OfType<Grid>(), g => g.ColumnDefinitions.Count == 2);
            var editor = Assert.IsAssignableFrom<TextEditor>(control.Content);
            Assert.True(editor.IsReadOnly);
            var start = first.IndexOf("代码块", StringComparison.Ordinal);
            var end = first.Length + second.IndexOf("答复", StringComparison.Ordinal) + "答复".Length;
            control.HighlightMatch(start, end - start);
            Assert.Equal((first + second)[start..end], editor.SelectedText);
            control.SetReadOnlyDocument(second, []);
            Assert.Empty(editor.SelectedText);
            Assert.Equal(second, control.Text);
        }
        finally { window.Close(); }
    }

    [Fact]
    public void LongReadOnlyDocumentCanJumpToTheLastSectionWithoutExpandingAllTables()
    {
        HeadlessAppSupport.EnsureInitialized();
        const string section = "### 助手\n\n| 工具 | 结果 |\n| --- | --- |\n| `text` | 结果 |\n\n";
        const int count = 700;
        var markdown = string.Concat(Enumerable.Repeat(section, count)) + "最终消息";
        var offsets = Enumerable.Range(1, count).Select(i => i * section.Length).ToArray();
        var control = new RenderAsEdit { Compact = true };
        control.SetReadOnlyDocument(markdown, offsets);
        var window = new Window { Content = control, Width = 420, Height = 400 };
        window.Show();
        try
        {
            window.UpdateLayout();
            var editor = Assert.IsAssignableFrom<TextEditor>(control.Content);
            control.HighlightMatch(offsets[^1], "最终消息".Length);
            window.UpdateLayout();
            Assert.Equal("最终消息", editor.SelectedText);
            Assert.True(editor.VerticalOffset > 0);
            Assert.InRange(control.GetVisualDescendants().OfType<Grid>().Count(g => g.ColumnDefinitions.Count == 2), 0, count - 1);
        }
        finally { window.Close(); }
    }

    [Fact]
    public void TableKeepsMarkdownColumnAlignment()
    {
        HeadlessAppSupport.EnsureInitialized();
        const string markdown = "| Left | Center | Right |\n| :--- | :---: | ---: |\n| a | b | c |\n";
        var control = new RenderAsEdit { Text = markdown, IsReadOnly = true };
        var window = new Window { Content = control, Width = 680, Height = 400 };
        window.Show();
        try
        {
            window.UpdateLayout();
            var table = Assert.Single(control.GetVisualDescendants().OfType<Grid>(), g => g.ColumnDefinitions.Count == 3);
            var cells = table.Children.OfType<Border>().Where(cell => Grid.GetRow(cell) == 1)
                .OrderBy(cell => Grid.GetColumn(cell)).Select(cell => Assert.IsType<TextBlock>(cell.Child).TextAlignment);
            Assert.Equal(new[] { Avalonia.Media.TextAlignment.Left, Avalonia.Media.TextAlignment.Center, Avalonia.Media.TextAlignment.Right }, cells);
        }
        finally { window.Close(); }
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

    [Fact]
    public void RendersCalloutAltTextAndAtlasIconWithoutRewritingMarkdown()
    {
        HeadlessAppSupport.EnsureInitialized();
        const string markdown = "> [!WARNING]\r\n> Be careful\r\n\r\n![Codex logo](heron-icon:Codex)\r\n\r\n![Diagram](sample.svg)";
        var requested = new List<string>();
        var control = new RenderAsEdit
        {
            Text = markdown, IsReadOnly = true,
            MediaResolver = url => { requested.Add(url); return ReadSvg("<svg viewBox='0 0 40 20'><rect width='40' height='20' fill='red'/></svg>"); }
        };
        var window = new Window { Content = control, Width = 420, Height = 320 };
        window.Show();
        try
        {
            window.UpdateLayout();
            Assert.Contains(control.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "警告");
            Assert.Contains(control.GetVisualDescendants().OfType<Border>(), b => AutomationProperties.GetName(b) == "Codex logo" && b.Child is Border { OpacityMask: not null });
            var image = Assert.Single(control.GetVisualDescendants().OfType<Image>());
            Assert.Equal("Diagram", AutomationProperties.GetName(image));
            Assert.IsType<Avalonia.Media.DrawingImage>(image.Source);
            Assert.Equal("sample.svg", Assert.Single(requested));
            control.ShowSource = true;
            window.UpdateLayout();
            Assert.Equal(markdown, control.Text);
            Assert.Empty(control.GetVisualDescendants().OfType<Image>());
        }
        finally { window.Close(); }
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

    [Fact]
    public void CodeFenceHasLanguageActionsAndKeepsCodeInTheDocument()
    {
        HeadlessAppSupport.EnsureInitialized();
        const string markdown = "~~~ csharp extra\r\nvar x = 1;\r\n~~~\r\n";
        var control = new RenderAsEdit { Text = markdown };
        var window = new Window { Content = control, Width = 520, Height = 320 };
        window.Show();
        try
        {
            window.UpdateLayout();
            Assert.Contains(control.GetVisualDescendants().OfType<Button>(), b => AutomationProperties.GetName(b) == "代码语言：csharp");
            Assert.Contains(control.GetVisualDescendants().OfType<Button>(), b => AutomationProperties.GetName(b) == "代码块操作");
            var editor = Assert.IsAssignableFrom<TextEditor>(control.Content);
            var document = editor.Document;
            document.Replace(markdown.IndexOf('1'), 1, "42");
            control.ShowSource = true;
            Assert.Same(document, editor.Document);
            Assert.Equal(markdown.Replace("1", "42", StringComparison.Ordinal), control.Text);
            control.Undo();
            Assert.Equal(markdown, control.Text);
            control.ShowSource = false;
            control.IsReadOnly = true;
            window.UpdateLayout();
            Assert.DoesNotContain(control.GetVisualDescendants().OfType<Button>(), b => AutomationProperties.GetName(b) == "代码语言：csharp");
            Assert.Contains(control.GetVisualDescendants().OfType<TextBlock>(), b => b.Text == "csharp");
        }
        finally { window.Close(); }
    }

    [Fact]
    public void ActiveLineRevealsMarkdownMarkersWithoutChangingTextOrUndo()
    {
        HeadlessAppSupport.EnsureInitialized();
        const string markdown = "Plain\r\n\r\n# **Heading** and [link](https://example.org)\r\n\r\nAfter";
        var control = new RenderAsEdit { Text = markdown };
        var editor = Assert.IsAssignableFrom<TextEditor>(control.Content);
        var window = new Window { Content = control, Width = 550, Height = 390 };
        window.Show();
        try
        {
            control.FocusEditor();
            var line = editor.Document.GetLineByOffset(markdown.IndexOf("Heading", StringComparison.Ordinal));
            int VisibleColumns()
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                return editor.TextArea.TextView.GetOrConstructVisualLine(line).VisualLength;
            }
            Assert.True(VisibleColumns() < line.Length);
            editor.CaretOffset = line.Offset + 4;
            Assert.Equal(line.Length, VisibleColumns());
            editor.CaretOffset = markdown.Length;
            Assert.True(VisibleColumns() < line.Length);
            editor.CaretOffset = line.Offset + 4;
            control.IsReadOnly = true;
            Assert.True(VisibleColumns() < line.Length);
            Assert.Equal(markdown, control.Text);
            Assert.False(editor.CanUndo);
        }
        finally { window.Close(); }
    }

    [Fact]
    public void TaskToggleUpdatesOnlyMarkerAndSharesDocumentUndo()
    {
        HeadlessAppSupport.EnsureInitialized();
        const string markdown = "- [ ] **Task**\r\n- [X] Other\r\n\r\n```text\r\n- [ ] Not a task\r\n```";
        var control = new RenderAsEdit { Text = markdown };
        var window = new Window { Content = control, Width = 550, Height = 390 };
        window.Show();
        try
        {
            window.UpdateLayout();
            CheckBox[] Tasks() => control.GetVisualDescendants().OfType<CheckBox>().ToArray();
            var toggles = Tasks();
            Assert.Equal(2, toggles.Length);
            Assert.False(toggles[0].IsChecked);
            Assert.True(toggles[1].IsChecked);
            var peer = Assert.IsAssignableFrom<IToggleProvider>(ControlAutomationPeer.CreatePeerForElement(toggles[0]));
            peer.Toggle();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(markdown.Remove(3, 1).Insert(3, "x"), control.Text);
            control.ShowSource = true;
            control.Undo();
            Assert.Equal(markdown, control.Text);
            control.ShowSource = false;
            control.IsReadOnly = true;
            window.UpdateLayout();
            Assert.All(Tasks(), t => Assert.False(t.IsEnabled));
        }
        finally { window.Close(); }
    }

    [Fact]
    public void SelectAllInCodeFirstSelectsBodyThenEntireMarkdown()
    {
        HeadlessAppSupport.EnsureInitialized();
        const string code = "var x = 1;\r\n";
        const string markdown = "Intro\r\n\r\n```csharp\r\n" + code + "```\r\n";
        var control = new RenderAsEdit { Text = markdown };
        var editor = Assert.IsAssignableFrom<TextEditor>(control.Content);
        var window = new Window { Content = control, Width = 520, Height = 320 };
        window.Show();
        try
        {
            control.FocusEditor();
            editor.CaretOffset = markdown.IndexOf("var", StringComparison.Ordinal);
            void SelectAll() => editor.TextArea.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent, Key = Key.A,
                KeyModifiers = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control
            });
            SelectAll();
            Assert.Equal(code, editor.SelectedText);
            SelectAll();
            Assert.Equal(markdown, editor.SelectedText);
        }
        finally { window.Close(); }
    }

    [Fact]
    public void FrontMatterOffsetPreservesClosingLineEnding()
    {
        const string yaml = "---\r\ntitle: 示例\r\n---\r\n";
        Assert.Equal(yaml.Length, RenderAsEdit.GetYamlFrontMatterLength(yaml + "# Title"));
        Assert.Equal(0, RenderAsEdit.GetYamlFrontMatterLength("---\ntitle: incomplete\n"));
    }

    [Fact]
    public void TaskItemOmitsBulletAndBlockquoteClosesFencedCode()
    {
        var taskDoc = MarkdownLayout.ParseWithTables("- [ ] Task\n- Bullet\n", false);
        Assert.Contains(taskDoc.Marks, m => m.Start == 0 && m.Replacement == "\u200B" && m.RevealOnCaret);
        Assert.DoesNotContain(taskDoc.Marks, m => m.Start == 0 && m.Replacement == "•");
        Assert.Contains(taskDoc.Marks, m => m.Start == 11 && m.Replacement == "•");

        const string quotedFence = "> ```csharp\n> var x = 1;\n> ```\n";
        var quoted = MarkdownLayout.ParseWithTables(quotedFence, false);
        var fenceMark = Assert.Single(quoted.Marks, m => m.CodeFence is not null);
        Assert.Equal(quotedFence.IndexOf("> ```\n", StringComparison.Ordinal), fenceMark.CodeFence!.BodyEnd);
        Assert.Contains(quoted.Marks, m => m.Replacement == "\u200B" && quotedFence[m.Start..m.End].Trim() == "```");
    }

    [Fact]
    public void TableCellTabAfterEditCommitsAndAdvancesToNextCell()
    {
        HeadlessAppSupport.EnsureInitialized();
        const string markdown = "| A | B |\r\n| --- | --- |\r\n| one | two |\r\n";
        var control = new RenderAsEdit { Text = markdown };
        var window = new Window { Content = control, Width = 520, Height = 320 };
        window.Show();
        try
        {
            window.UpdateLayout();
            var table = Assert.Single(control.GetVisualDescendants().OfType<MarkdownTableView.TableFrame>());
            var cells = table.GetVisualDescendants()
                .OfType<Border>()
                .Select(c => ControlAutomationPeer.CreatePeerForElement(c) as IInvokeProvider)
                .OfType<IInvokeProvider>()
                .ToArray();
            Assert.Equal(4, cells.Length);
            cells[2].Invoke();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var editBox = Assert.Single(control.GetVisualDescendants().OfType<TextBox>());
            Assert.Equal("one", editBox.Text);
            editBox.Text = "edited";
            editBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Tab });
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Contains("| edited | two |", control.Text);
            var nextBox = Assert.Single(control.GetVisualDescendants().OfType<TextBox>());
            Assert.Equal("two", nextBox.Text);
        }
        finally { window.Close(); }
    }

    [Fact]
    public void SelectableMarkdownTextBlockBindsThemeResourcesAndSupportsAutolinkAndStrike()
    {
        HeadlessAppSupport.EnsureInitialized();
        var block = new SelectableMarkdownTextBlock
        {
            Markdown = "> Quote\n\n- [x] Done\n- [ ] Todo\n\n`code` ~~old~~ https://example.com"
        };
        var window = new Window { Content = block, Width = 420, Height = 200 };
        window.Show();
        try
        {
            window.UpdateLayout();
            var spans = block.Inlines!.OfType<Avalonia.Controls.Documents.Span>().ToArray();
            var runs = block.Inlines!.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text).ToArray();
            Assert.Contains("☑ ", runs);
            Assert.Contains("☐ ", runs);
            Assert.Contains(spans, s => s.TextDecorations == TextDecorations.Strikethrough);
            Assert.Contains(spans, s => s.TextDecorations == TextDecorations.Underline);
            Assert.DoesNotContain(spans, s => s.Background is ISolidColorBrush b && b.Color == Color.Parse("#172033"));
            Assert.DoesNotContain(spans, s => s.Foreground is ISolidColorBrush b && b.Color == Color.Parse("#60A5FA"));
        }
        finally { window.Close(); }
    }
}
