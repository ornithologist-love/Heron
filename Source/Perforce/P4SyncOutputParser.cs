using System.Text.RegularExpressions;

namespace Heron.Perforce;

/// <summary>
///     Parses stdout lines from `p4 -ztag sync -n` (preview) and real `p4 sync`
///     (streamed, possibly --parallel-interleaved) into structured events for
///     <see cref="P4SyncProgressTracker"/>. All parsing is line-local; --parallel output
///     interleaves multiple files' lines but never splits a single line across threads, so
///     line-by-line parsing is safe without any buffering or reordering.
/// </summary>
public static class P4SyncOutputParser
{
    // Real sync, non-tagged: "//depot/path/file#3 - updating C:\local\path\file"
    // Also covers "added as", "deleted as", "refreshing" — the verb differs, the shape doesn't.
    private static readonly Regex RealSyncLine = new(
        @"^(?<depot>//\S+)#\d+\s+-\s+(?:updating|added as|deleted as|refreshing)\s+(?<local>.+)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Parsed preview totals from the first tagged record of `p4 -ztag sync -n`.</summary>
    public static bool TryParsePreviewTotals(IReadOnlyList<string> lines, out int totalFiles, out long totalBytes)
    {
        totalFiles = 0;
        totalBytes = 0;
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("... totalFileCount ", StringComparison.Ordinal)
                && int.TryParse(trimmed["... totalFileCount ".Length..], out var count))
                totalFiles = count;
            else if (trimmed.StartsWith("... totalFileSize ", StringComparison.Ordinal)
                     && long.TryParse(trimmed["... totalFileSize ".Length..], out var bytes))
                totalBytes = bytes;
        }
        return totalFiles > 0 || totalBytes > 0;
    }

    /// <summary>Per-file depotFile -&gt; fileSize map from `p4 -ztag sync -n` tagged output.</summary>
    public static IReadOnlyDictionary<string, long> ParsePreviewFileSizes(IReadOnlyList<string> lines)
    {
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        string? currentDepotFile = null;
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("... depotFile ", StringComparison.Ordinal))
                currentDepotFile = trimmed["... depotFile ".Length..];
            else if (trimmed.StartsWith("... fileSize ", StringComparison.Ordinal)
                     && currentDepotFile != null
                     && long.TryParse(trimmed["... fileSize ".Length..], out var size))
            {
                result[currentDepotFile] = size;
                currentDepotFile = null;
            }
        }
        return result;
    }

    /// <summary>
    ///     Total file count from `p4 -ztag sync -n` when the server didn't emit totalFileCount
    ///     (older servers) — falls back to counting distinct depotFile records.
    /// </summary>
    public static int CountPreviewFiles(IReadOnlyList<string> lines) =>
        lines.Count(line => line.Trim().StartsWith("... depotFile ", StringComparison.Ordinal));

    /// <summary>
    ///     Try to extract the depot path from one real-sync stdout line. Returns false for
    ///     lines that are not file-completion lines (headers, "up-to-date", parallel's stray
    ///     "exit: 0" garbage on older 2016.2-2018.1 clients, etc.) — callers should ignore a
    ///     false return rather than treat it as an error.
    /// </summary>
    public static bool TryParseCompletedFile(string line, out string depotPath)
    {
        depotPath = "";
        var match = RealSyncLine.Match(line.Trim());
        if (!match.Success) return false;
        depotPath = match.Groups["depot"].Value;
        return true;
    }
}

/// <summary>Incrementally parses large tagged previews without retaining their raw output.</summary>
public sealed class P4SyncPreviewAccumulator
{
    private const int MaxFileSizeEntries = 20_000;
    private const int MaxFilePathCharacters = 2 * 1024 * 1024;
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _fileSizes = new(StringComparer.OrdinalIgnoreCase);
    private string? _currentDepotFile;
    private int _fallbackFileCount;
    private long _fallbackTotalBytes;
    private int _filePathCharacters;
    private bool _retainFileSizes = true;

    public int TotalFiles { get; private set; }
    public long TotalBytes { get; private set; }
    // A partial size map must not produce misleading byte percentages or ETA.
    public IReadOnlyDictionary<string, long> FileSizes => _retainFileSizes && _fileSizes.Count == ResolvedFileCount
        ? _fileSizes : System.Collections.Frozen.FrozenDictionary<string, long>.Empty;

    public void Accept(string line)
    {
        lock (_gate)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("... depotFile ", StringComparison.Ordinal))
            {
                _currentDepotFile = trimmed["... depotFile ".Length..];
                _fallbackFileCount++;
            }
            else if (trimmed.StartsWith("... fileSize ", StringComparison.Ordinal)
                     && _currentDepotFile != null
                     && long.TryParse(trimmed["... fileSize ".Length..], out var size))
            {
                _fallbackTotalBytes += size;
                RetainFileSize(_currentDepotFile, size);
                _currentDepotFile = null;
            }
            else if (trimmed.StartsWith("... totalFileCount ", StringComparison.Ordinal)
                     && int.TryParse(trimmed["... totalFileCount ".Length..], out var count))
                TotalFiles = count;
            else if (trimmed.StartsWith("... totalFileSize ", StringComparison.Ordinal)
                     && long.TryParse(trimmed["... totalFileSize ".Length..], out var bytes))
                TotalBytes = bytes;
        }
    }

    /// <summary>Consumes one SDK callback without retaining its tagged record.</summary>
    public void Accept(IReadOnlyDictionary<string, string> record)
    {
        lock (_gate)
        {
            if (record.TryGetValue("totalFileCount", out var countText) && int.TryParse(countText, out var count))
                TotalFiles = count;
            if (record.TryGetValue("totalFileSize", out var bytesText) && long.TryParse(bytesText, out var bytes))
                TotalBytes = bytes;
            if (!record.TryGetValue("depotFile", out var path) || path.Length == 0) return;
            _fallbackFileCount++;
            if (!record.TryGetValue("fileSize", out var sizeText) || !long.TryParse(sizeText, out var size)) return;
            _fallbackTotalBytes += size;
            RetainFileSize(path, size);
        }
    }

    /// <summary>Combines graph scopes under the same size-map budget as an individual preview.</summary>
    public void AddEstimate(P4SyncEstimate estimate)
    {
        lock (_gate)
        {
            TotalFiles += estimate.Files;
            TotalBytes += estimate.Bytes;
            if (estimate.FileSizes.Count != estimate.Files) StopRetainingFileSizes();
            foreach (var (path, size) in estimate.FileSizes) RetainFileSize(path, size);
        }
    }

    private void RetainFileSize(string path, long size)
    {
        if (!_retainFileSizes) return;
        if (!_fileSizes.ContainsKey(path))
        {
            if (_fileSizes.Count >= MaxFileSizeEntries || path.Length > MaxFilePathCharacters - _filePathCharacters)
            {
                StopRetainingFileSizes();
                return;
            }
            _filePathCharacters += path.Length;
        }
        _fileSizes[path] = size;
    }

    private void StopRetainingFileSizes()
    {
        _retainFileSizes = false;
        _fileSizes.Clear();
    }

    public int ResolvedFileCount => TotalFiles > 0 ? TotalFiles : _fallbackFileCount;
    public long ResolvedTotalBytes => TotalBytes > 0 ? TotalBytes : _fallbackTotalBytes;
}
