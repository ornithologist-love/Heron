using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit;
using Heron.ClientControls.Text;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Collection(nameof(ShellWindowTests))]
[Anchor("Docs/client-controls.md#shared-syntax")]
public sealed class NativeSyntaxTests
{
    [Fact]
    public void NativeRangesIndexOriginalUtf16AcrossLineEndingsAndSurrogatePairs()
    {
        if (!RequireNativeWhenRequested()) return;
        const string source = "// 中文😀\r\nfn main() { let n = 42; }\r\n";
        var file = Assert.IsType<string>(TextSyntax.LanguageForPath("src/main.RS"));
        var fence = Assert.IsType<string>(TextSyntax.LanguageForFence("rs"));
        var fileSpans = Assert.IsType<SyntaxSpan[]>(TextSyntax.Highlight(file, source));
        Assert.Equal(fileSpans, TextSyntax.Highlight(fence, source));
        Assert.Contains(fileSpans, s => s.Kind == SyntaxTokenKind.Comment && source[s.Start..s.End].TrimEnd('\r') == "// 中文😀");
        Assert.Contains(fileSpans, s => s.Kind == SyntaxTokenKind.Function && source[s.Start..s.End] == "main");
        Assert.Contains(fileSpans, s => s.Kind == SyntaxTokenKind.Number && source[s.Start..s.End] == "42");
        Assert.Null(TextSyntax.LanguageForFence("unknown"));
        Assert.Null(TextSyntax.Highlight(fence, new string('中', 1024 * 1024)));
        Assert.Equal("cpp", TextSyntax.LanguageForPath("Shader.usf"));
        Assert.Equal("json", TextSyntax.LanguageForPath("ProjectH.uproject"));
        Assert.Equal("SyntaxKeywordBrush", TextSyntax.BrushKey(SyntaxTokenKind.Namespace));
    }

    [Fact]
    public void FileAndFencePaintNativeTokensWithTheSameHeronThemeRole()
    {
        if (!RequireNativeWhenRequested()) return;
        HeadlessAppSupport.EnsureInitialized();
        const string code = "fn main() { let n = 42; }";
        var file = new TextCanvas { Text = code, SyntaxFileName = "main.rs" };
        var markdown = new RenderAsEdit { Text = $"```rust\n{code}\n```" };
        var fence = Assert.IsAssignableFrom<TextEditor>(markdown.Content);
        var ink = new SolidColorBrush(Color.Parse("#1048FA"));
        var pane = new StackPanel { Children = { file, markdown } };
        pane.Resources["SyntaxCallableBrush"] = ink;
        var window = new Window { Content = pane, Width = 620, Height = 500 };
        window.Show();
        try
        {
            bool Painted(TextEditor editor, int lineNumber)
            {
                return Runs(editor, lineNumber).Any(run => run.Start <= "fn ".Length &&
                    run.End >= "fn main".Length && run.Color == ink.Color);
            }
            (int Start, int End, Color? Color)[] Runs(TextEditor editor, int lineNumber)
            {
                var line = editor.Document.GetLineByNumber(lineNumber);
                var formatted = editor.TextArea.TextView.GetOrConstructVisualLine(line);
                return formatted.Elements.Select(element => (element.RelativeTextOffset,
                    element.RelativeTextOffset + element.DocumentLength,
                    (element.TextRunProperties.ForegroundBrush as ISolidColorBrush)?.Color)).ToArray();
            }
            var passed = SpinWait.SpinUntil(() =>
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                return Painted(file, 1) && Painted(fence, 2);
            }, TimeSpan.FromSeconds(8));
            Assert.True(passed, $"file: {string.Join(", ", Runs(file, 1))}; fence: {string.Join(", ", Runs(fence, 2))}");
            Assert.Equal(code, file.Text);
            Assert.Equal($"```rust\n{code}\n```", markdown.Text);
            Assert.False(file.CanUndo);
            Assert.False(markdown.CanUndo);

            file.Document = new AvaloniaEdit.Document.TextDocument("fn swapped() { let x = 9; }");
            var swappedPassed = SpinWait.SpinUntil(() =>
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                return Runs(file, 1).Any(run => run.Start <= "fn ".Length &&
                    run.End >= "fn swapped".Length && run.Color == ink.Color);
            }, TimeSpan.FromSeconds(8));
            Assert.True(swappedPassed, $"swapped: {string.Join(", ", Runs(file, 1))}");
        }
        finally { window.Close(); }
    }

    private static bool RequireNativeWhenRequested()
    {
        if (Environment.GetEnvironmentVariable("HERON_REQUIRE_NATIVE_SYNTAX") == "1") Assert.True(NativeSyntax.IsAvailable);
        return NativeSyntax.IsAvailable;
    }
}
