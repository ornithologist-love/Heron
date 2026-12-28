using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Threading;

namespace Heron.ClientControls.Text;

// No file I/O or UI objects cross this ABI. In particular, the returned offsets index the
// original .NET string, not the UTF-8 buffer we send across the boundary.
internal static class NativeSyntax
{
    private const string Library = "heron_syntax";
    private const int MaxBytes = 2 * 1024 * 1024;
    private static readonly Lazy<bool> Available = new(() => Probe(() => Abi() == 1, false));
    private static readonly SemaphoreSlim Workers = new(2);

    internal static bool IsAvailable => Available.Value;

    [DllImport(Library, EntryPoint = "heron_syntax_abi", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
    private static extern uint Abi();

    [DllImport(Library, EntryPoint = "heron_syntax_supports", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
    private static extern unsafe uint Supports(byte* input, nuint length);

    [DllImport(Library, EntryPoint = "heron_syntax_language_for_path", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
    private static extern unsafe nuint LanguageForPath(byte* input, nuint length, byte* output, nuint capacity);

    [DllImport(Library, EntryPoint = "heron_syntax_highlight", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
    private static extern unsafe SyntaxSpan* Highlight(byte* language, nuint languageLength, byte* source, nuint sourceLength, out nuint count);

    [DllImport(Library, EntryPoint = "heron_syntax_free", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
    private static extern unsafe void Free(SyntaxSpan* spans, nuint count);

    private static T Probe<T>(Func<T> action, T fallback)
    {
        try { return action(); }
        catch (Exception error) when (error is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            return fallback;
        }
    }

    internal static unsafe string? ForFence(string? language)
    {
        if (language is not { Length: > 0 and <= 32 } || !IsAvailable) return null;
        var lowered = language.ToLowerInvariant();
        return Probe<string?>(() =>
        {
            System.Span<byte> bytes = stackalloc byte[128];
            var count = Encoding.UTF8.GetBytes(lowered.AsSpan(), bytes);
            fixed (byte* start = bytes) return Supports(start, (nuint)count) == 1 ? lowered : null;
        }, null);
    }

    internal static unsafe string? ForPath(string? path)
    {
        if (path is not { Length: > 0 and <= 1024 } || !IsAvailable) return null;
        // A preview may pass ".json" rather than "result.json". Both reach the same Rust table.
        return Probe<string?>(() =>
        {
            System.Span<byte> bytes = stackalloc byte[4096];
            System.Span<byte> output = stackalloc byte[32];
            var count = Encoding.UTF8.GetBytes(path.AsSpan(), bytes);
            fixed (byte* start = bytes, end = output)
            {
                var length = LanguageForPath(start, (nuint)count, end, (nuint)output.Length);
                return length is > 0 and <= 32 ? Encoding.UTF8.GetString(output[..(int)length]) : null;
            }
        }, null);
    }

    internal static unsafe SyntaxSpan[]? Parse(string language, string source)
    {
        if (source.Length == 0) return [];
        if (source.Length > MaxBytes || Encoding.UTF8.GetByteCount(source) > MaxBytes || !IsAvailable) return null;
        return Probe<SyntaxSpan[]?>(() =>
        {
            var lang = Encoding.UTF8.GetBytes(language);
            var bytes = Encoding.UTF8.GetBytes(source);
            fixed (byte* input = lang, text = bytes)
            {
                var result = Highlight(input, (nuint)lang.Length, text, (nuint)bytes.Length, out var count);
                if (result is null) return null;
                try
                {
                    if (count > (nuint)source.Length) return null;
                    var spans = new ReadOnlySpan<SyntaxSpan>(result, (int)count).ToArray();
                    var previous = 0;
                    foreach (var span in spans)
                    {
                        if (span.Start < previous || span.End <= span.Start || span.End > source.Length ||
                            span.Kind is < SyntaxTokenKind.Keyword or > SyntaxTokenKind.Heading) return null;
                        previous = span.End;
                    }
                    return spans;
                }
                finally { Free(result, count); }
            }
        }, null);
    }

    internal static async Task ParseInBackground(string language, string source, CancellationToken cancel,
        Action<SyntaxSpan[]?> publish, int debounceMilliseconds = 0)
    {
        // This method is the only worker entry point. No grammar compilation runs on Avalonia's UI thread.
        try
        {
            if (debounceMilliseconds > 0) await Task.Delay(debounceMilliseconds, cancel).ConfigureAwait(false);
            await Workers.WaitAsync(cancel).ConfigureAwait(false);
            SyntaxSpan[]? spans;
            try { spans = await Task.Run(() => Parse(language, source), cancel).ConfigureAwait(false); }
            finally { Workers.Release(); }
            if (!cancel.IsCancellationRequested)
                Dispatcher.UIThread.Post(() => { if (!cancel.IsCancellationRequested) publish(spans); }, DispatcherPriority.Background);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    }

    internal static string? BrushKey(SyntaxTokenKind kind) => kind switch
    {
        SyntaxTokenKind.Keyword or SyntaxTokenKind.Constant or SyntaxTokenKind.Escape or SyntaxTokenKind.Namespace => "SyntaxKeywordBrush",
        SyntaxTokenKind.Comment => "SyntaxCommentBrush",
        SyntaxTokenKind.String or SyntaxTokenKind.StringSpecial => "SyntaxStringBrush",
        SyntaxTokenKind.Number => "SyntaxNumberBrush",
        SyntaxTokenKind.Function => "SyntaxCallableBrush",
        SyntaxTokenKind.Type => "SyntaxTypeBrush",
        SyntaxTokenKind.Property or SyntaxTokenKind.Tag or SyntaxTokenKind.Attribute => "SyntaxFieldBrush",
        SyntaxTokenKind.Label or SyntaxTokenKind.Heading => "SyntaxFlowBrush",
        _ => null
    };

    internal static IEnumerable<(int Start, int End, string Brush)> OnLine(SyntaxSpan[] spans, int start, int end)
    {
        var lo = 0;
        var hi = spans.Length;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (spans[mid].End <= start) lo = mid + 1;
            else hi = mid;
        }
        for (var i = lo; i < spans.Length && spans[i].Start < end; i++)
        {
            var token = spans[i];
            if (BrushKey(token.Kind) is { } brush)
                yield return (Math.Max(start, token.Start), Math.Min(end, token.End), brush);
        }
    }
}
