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

    private static bool RequireNativeWhenRequested()
    {
        if (Environment.GetEnvironmentVariable("HERON_REQUIRE_NATIVE_SYNTAX") == "1") Assert.True(NativeSyntax.IsAvailable);
        return NativeSyntax.IsAvailable;
    }
}
