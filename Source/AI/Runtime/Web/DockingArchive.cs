using System.Collections.Concurrent;
using System.IO.Compression;
using Microsoft.AspNetCore.Http;

// ZIP jobs have a short lifetime and are consumed once by their owning chat.
// The backing handle is deleted by the OS even if the process exits early.
internal sealed class DockingArchive(WebSettings settings, CancellationToken shutdown)
{
    private const long MaxBytes = 128 * 1024 * 1024;
    private readonly ConcurrentDictionary<string, Job> _jobs = new();
    private readonly SemaphoreSlim _capacity = new(3);

    private sealed class Job(string session, string root, FileStream stream)
    {
        public readonly string Session = session;
        public readonly string Root = root;
        public readonly FileStream Stream = stream;
        public volatile string State = "building";
        public long Written;
    }

    public object Handle(ChatDocument doc, string method, Docking.Request request, Func<bool> authorized)
    {
        if (method == "archive.build")
        {
            if (!_capacity.Wait(0)) throw new InvalidOperationException("请先完成其他压缩任务。");
            try
            {
                var tree = DockingFiles.Collect(doc.Workspace, request.Paths ?? []);
                var total = 0L;
                foreach (var item in tree)
                {
                    if (item.Size > MaxBytes - total) throw new ArgumentException("所选文件总大小超过 128 MB。");
                    total += item.Size;
                }
                var name = request.Name is { Length: > 0 and <= 180 } stem &&
                    !stem.Contains('/') && !WorkspaceFiles.UnsafeName.IsMatch(stem) ? stem : "archive";
                var id = Guid.NewGuid().ToString("N");
                var stream = new FileStream(Path.Combine(settings.WebState, "download-" + id), FileMode.CreateNew,
                    FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
                var job = new Job(doc.ID, doc.Workspace, stream);
                _jobs[id] = job;
                _ = Run(id, job, tree, authorized);
                return new { id, name = name + ".zip", entries = tree.Count };
            }
            catch { _capacity.Release(); throw; }
        }

        if (request.Id == null || !_jobs.TryGetValue(request.Id, out var current) ||
            current.Session != doc.ID || current.Root != doc.Workspace) throw new KeyNotFoundException();
        if (method == "archive.status")
            return new { state = current.State, bytes = Interlocked.Read(ref current.Written),
                error = current.State == "error" ? "所选内容已变化或无法读取，请重试。" : null };
        if (current.State != "ready" || !_jobs.TryRemove(request.Id, out _)) throw new KeyNotFoundException();
        _capacity.Release();
        return Results.Stream(current.Stream, "application/octet-stream");
    }

    private async Task Run(string id, Job job, List<DockingFiles.Item> items, Func<bool> authorized)
    {
        await Task.Yield();
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            limit.CancelAfter(TimeSpan.FromMinutes(2));
            var token = limit.Token;
            using (var zip = new ZipArchive(job.Stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                var buffer = new byte[81920];
                foreach (var item in items)
                {
                    token.ThrowIfCancellationRequested();
                    if (!authorized()) throw new UnauthorizedAccessException();
                    var path = WorkspaceFiles.Resolve(job.Root, item.Path);
                    var relative = Path.GetRelativePath(job.Root, path).Replace('\\', '/');
                    var entry = zip.CreateEntry(item.Directory ? relative + "/" : relative, CompressionLevel.Fastest);
                    if (item.Directory) continue;
                    using var file = WorkspaceFiles.OpenRegularFile(path);
                    if (RandomAccess.GetLength(file) != item.Size) throw new IOException();
                    await using var output = entry.Open();
                    for (long offset = 0; offset < item.Size;)
                    {
                        var n = await RandomAccess.ReadAsync(file,
                            buffer.AsMemory(0, (int)Math.Min(item.Size - offset, buffer.Length)), offset, token);
                        if (n == 0) throw new IOException();
                        await output.WriteAsync(buffer.AsMemory(0, n), token);
                        offset += n;
                    }
                    Interlocked.Exchange(ref job.Written, job.Stream.Position);
                }
            }
            await job.Stream.FlushAsync(token);
            Interlocked.Exchange(ref job.Written, job.Stream.Length);
            job.Stream.Position = 0;
            job.State = "ready";
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or OperationCanceledException or InvalidOperationException)
        {
            job.Stream.Dispose();
            job.State = "error";
        }
        try { await Task.Delay(TimeSpan.FromMinutes(2), shutdown); }
        catch (OperationCanceledException) { }
        if (_jobs.TryRemove(id, out _))
        {
            job.Stream.Dispose();
            _capacity.Release();
        }
    }
}
