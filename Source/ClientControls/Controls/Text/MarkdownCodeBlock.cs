using AvaloniaEdit.Document;
using AvaloniaEdit.Highlighting;

namespace Heron.ClientControls.Text;

internal sealed class MarkdownCodeBlock
{
    private readonly DocumentHighlighter? highlighter;
    private readonly TextDocument? document;
    private readonly string? nativeLanguage;
    private readonly string source;
    private CancellationTokenSource? nativeWork;
    private bool requested;
    private bool disposed;
    private SyntaxSpan[]? spans;
    internal int Start { get; }
    internal int End { get; }

    private MarkdownCodeBlock(string source, int start, int end, IHighlightingDefinition? grammar, string? nativeLanguage)
    {
        Start = start;
        End = end;
        this.source = source;
        this.nativeLanguage = nativeLanguage;
        if (grammar is not null)
        {
            document = new TextDocument(source);
            highlighter = new DocumentHighlighter(document, grammar);
        }
    }

    internal static MarkdownCodeBlock? Create(string text, MarkdownLayout.Mark mark, bool allowNative = true)
    {
        var language = mark.Language?.Trim();
        if (mark.End - mark.Start > 128 * 1024) return null;
        var native = allowNative ? NativeSyntax.ForFence(language) : null;
        var grammar = TextSyntaxHighlighting.GetDefinitionForFence(language);
        return native is null && grammar is null ? null : new(text[mark.Start..mark.End], mark.Start, mark.End, grammar, native);
    }

    internal void RequestNative(Func<string, string, SyntaxSpan[]?> getCached,
        Action<string, string, SyntaxSpan[], int, int> publish)
    {
        if (disposed || requested || nativeLanguage is not { } language) return;
        requested = true;
        spans = getCached(language, source);
        if (spans is not null) return;
        nativeWork = new CancellationTokenSource();
        _ = NativeSyntax.ParseInBackground(language, source, nativeWork.Token, result =>
        {
            if (result is null || disposed) return;
            spans = result;
            publish(language, source, result, Start, End);
        }, 80);
    }

    internal IEnumerable<(int Start, int End, string Brush)> OnLine(int beginning)
    {
        var local = beginning - Start;
        if (local < 0 || beginning >= End) yield break;
        if (spans is { } native)
        {
            var last = source.AsSpan(local).IndexOfAny('\r', '\n');
            foreach (var run in NativeSyntax.OnLine(native, local, last < 0 ? source.Length : local + last))
                yield return (Start + run.Start, Start + run.End, run.Brush);
            yield break;
        }
        if (document is null || highlighter is null) yield break;
        var line = document.GetLineByOffset(local);
        foreach (var section in highlighter.HighlightLine(line.LineNumber).Sections)
        {
            var brush = TextSyntaxHighlighting.BrushKey(section.Color.Name);
            if (brush is not null) yield return (Start + section.Offset, Start + section.Offset + section.Length, brush);
        }
    }

    internal void Dispose()
    {
        disposed = true;
        nativeWork?.Cancel();
        nativeWork?.Dispose();
        highlighter?.Dispose();
    }
}
