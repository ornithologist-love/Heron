namespace Heron.Perforce;

/// <summary>
///     Snapshot of P4 sync progress at one point in time. Immutable; the tracker publishes a
///     new instance on every completed file so consumers never observe partially-updated state.
/// </summary>
public sealed record P4SyncProgress(
    int TotalFiles,
    long TotalBytes,
    int DoneFiles,
    long DoneBytes,
    string CurrentFile,
    double BytesPerSecond,
    TimeSpan? Eta,
    bool IsEstimateExceeded)
{
    public bool IsByteProgressAvailable { get; init; } = true;
    public double FilesFraction => TotalFiles <= 0 ? 0 : Math.Min(1.0, (double)DoneFiles / TotalFiles);

    /// <summary>
    ///     Byte-based completion fraction, capped at 0.99 once the live count exceeds the
    ///     preview estimate (new submits landed between preview and sync are common and must
    ///     not show 100% before the operation actually finishes).
    /// </summary>
    public double BytesFraction
    {
        get
        {
            var raw = !IsByteProgressAvailable || TotalBytes <= 0 ? FilesFraction : (double)DoneBytes / TotalBytes;
            return IsEstimateExceeded ? Math.Min(0.99, raw) : Math.Min(1.0, raw);
        }
    }

    public static P4SyncProgress Empty { get; } = new(0, 0, 0, 0, "", 0, null, false);
}

/// <summary>
///     Thread-safe aggregator fed by parsed "file completed" events from potentially many
///     concurrent --parallel transfer threads. P4 does not expose a per-thread progress
///     indicator (requesting -I progress disables --parallel entirely), so this tracker only
///     ever reports the aggregate — which is the finest grain P4 itself makes available.
/// </summary>
public sealed class P4SyncProgressTracker
{
    private const int SpeedWindowSize = 20;
    private readonly object _gate = new();
    private readonly Queue<(DateTime At, long Bytes)> _speedWindow = new();
    private readonly Dictionary<string, long> _fileSizes = new(StringComparer.OrdinalIgnoreCase);
    private long _totalBytes;
    private long _doneBytes;
    private int _doneFiles;
    private string _currentFile = "";
    private bool _estimateExceeded;
    private bool _byteProgressAvailable = true;

    public int TotalFiles { get; private set; }

    /// <summary>Register the estimate from a preview pass (`p4 -ztag sync -n`) before the real sync starts.</summary>
    public void SetEstimate(int totalFiles, long totalBytes, IReadOnlyDictionary<string, long>? fileSizes = null)
    {
        lock (_gate)
        {
            TotalFiles = totalFiles;
            _totalBytes = totalBytes;
            _fileSizes.Clear();
            _byteProgressAvailable = fileSizes != null && fileSizes.Count >= totalFiles;
            if (_byteProgressAvailable && fileSizes != null)
                foreach (var (path, size) in fileSizes)
                    _fileSizes[path] = size;
        }
    }

    /// <summary>Record one file as completed. <paramref name="knownSize"/> overrides the preview-mapped size when the parser already has it (e.g. tagged real-sync output).</summary>
    public P4SyncProgress ReportFileDone(string depotOrClientPath, long? knownSize = null)
    {
        lock (_gate)
        {
            var size = knownSize ?? (_fileSizes.TryGetValue(depotOrClientPath, out var mapped) ? mapped : 0);
            _doneFiles++;
            _doneBytes += size;
            _currentFile = depotOrClientPath;
            if (TotalFiles > 0 && _doneFiles > TotalFiles) _estimateExceeded = true;
            if (_totalBytes > 0 && _doneBytes > _totalBytes) _estimateExceeded = true;

            var now = DateTime.UtcNow;
            _speedWindow.Enqueue((now, _doneBytes));
            while (_speedWindow.Count > SpeedWindowSize) _speedWindow.Dequeue();

            return BuildSnapshot(now);
        }
    }

    public P4SyncProgress Snapshot()
    {
        lock (_gate) return BuildSnapshot(DateTime.UtcNow);
    }

    private P4SyncProgress BuildSnapshot(DateTime now)
    {
        double bytesPerSecond = 0;
        if (_byteProgressAvailable && _speedWindow.Count >= 2)
        {
            var (oldestAt, oldestBytes) = _speedWindow.Peek();
            var elapsed = (now - oldestAt).TotalSeconds;
            if (elapsed > 0.001) bytesPerSecond = (_doneBytes - oldestBytes) / elapsed;
        }

        TimeSpan? eta = null;
        if (bytesPerSecond > 1 && _totalBytes > _doneBytes && !_estimateExceeded)
            eta = TimeSpan.FromSeconds((_totalBytes - _doneBytes) / bytesPerSecond);

        return new P4SyncProgress(TotalFiles, _totalBytes, _doneFiles, _doneBytes, _currentFile,
            bytesPerSecond, eta, _estimateExceeded) { IsByteProgressAvailable = _byteProgressAvailable };
    }
}
