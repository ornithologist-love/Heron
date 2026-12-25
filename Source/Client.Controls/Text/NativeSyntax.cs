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

    internal enum Kind : uint
    {
        Keyword = 1, String, StringSpecial, Escape, Comment, Number, Constant, Function,
        Type, Parameter, Property, Operator, Punctuation, Tag, Attribute, Namespace, Label, Heading
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Span(int Start, int End, Kind Kind);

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
    private static extern unsafe Span* Highlight(byte* language, nuint languageLength, byte* source, nuint sourceLength, out nuint count);

    [DllImport(Library, EntryPoint = "heron_syntax_free", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
    private static extern unsafe void Free(Span* spans, nuint count);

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

    internal static unsafe Span[]? Parse(string language, string source)
    {
        if (source.Length == 0) return [];
        if (source.Length > MaxBytes || Encoding.UTF8.GetByteCount(source) > MaxBytes || !IsAvailable) return null;
        return Probe<Span[]?>(() =>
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
                    var spans = new ReadOnlySpan<Span>(result, (int)count).ToArray();
                    var previous = 0;
                    foreach (var span in spans)
                    {
                        if (span.Start < previous || span.End <= span.Start || span.End > source.Length ||
                            span.Kind is < Kind.Keyword or > Kind.Heading) return null;
                        previous = span.End;
                    }
                    return spans;
                }
                finally { Free(result, count); }
            }
        }, null);
    }

    internal static async Task ParseInBackground(string language, string source, CancellationToken cancel,
        Action<Span[]?> publish, int debounceMilliseconds = 0)
    {
        // This method is the only worker entry point. No grammar compilation runs on Avalonia's UI thread.
        try
        {
            if (debounceMilliseconds > 0) await Task.Delay(debounceMilliseconds, cancel).ConfigureAwait(false);
            await Workers.WaitAsync(cancel).ConfigureAwait(false);
            Span[]? spans;
            try { spans = await Task.Run(() => Parse(language, source), cancel).ConfigureAwait(false); }
            finally { Workers.Release(); }
            if (!cancel.IsCancellationRequested)
                Dispatcher.UIThread.Post(() => { if (!cancel.IsCancellationRequested) publish(spans); }, DispatcherPriority.Background);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    }

    internal static IEnumerable<(int Start, int End, string Brush)> OnLine(Span[] spans, int start, int end)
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
            var brush = token.Kind switch
            {
                Kind.Keyword or Kind.Constant or Kind.Escape => "SyntaxKeywordBrush",
                Kind.Comment => "SyntaxCommentBrush",
                Kind.String or Kind.StringSpecial => "SyntaxStringBrush",
                Kind.Number => "SyntaxNumberBrush",
                Kind.Function => "SyntaxCallableBrush",
                Kind.Type => "SyntaxTypeBrush",
                Kind.Property or Kind.Tag or Kind.Attribute => "SyntaxFieldBrush",
                Kind.Label or Kind.Heading => "SyntaxFlowBrush",
                _ => null
            };
            if (brush is not null) yield return (Math.Max(start, token.Start), Math.Min(end, token.End), brush);
        }
    }
}
