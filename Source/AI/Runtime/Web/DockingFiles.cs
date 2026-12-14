using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Win32.SafeHandles;
using System.Text;
using System.Text.RegularExpressions;

internal static class DockingFiles
{
    // Mirrors packages/dsh-web/clients/docking/editor-limits.ts.
    private const int EditLimit = 5 * 1024 * 1024;
    private const int LongLine = 20_000;
    private const int Page = 128 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly object Changes = new();

    public static void RegisterTransfers(WebApplication app, WebSettings settings, Func<string, WebChat> openChat,
        Workspaces workspaces)
    {
        WebChat Session(HttpContext context, string sessionId)
        {
            HostFeatures.Local(settings, context.Request);
            WorkspaceFiles.Local(context);
            var chat = openChat(sessionId);
            if (chat.Deleted || !workspaces.List().Any(w => w.Path == chat.Document.Workspace))
                throw new UnauthorizedAccessException();
            return chat;
        }

        app.MapPost("/api/sidebar/fs.upload", async (HttpContext context, string sessionId, string dir,
            string relativePath, CancellationToken token) =>
        {
            var chat = Session(context, sessionId);
            if (context.Request.ContentLength is not (>= 0 and <= 14 * 1024 * 1024) ||
                context.Request.ContentType != "application/octet-stream")
                throw new ArgumentException("单次上传不能超过 14 MB。");
            var bytes = new byte[(int)context.Request.ContentLength.Value];
            await context.Request.Body.ReadExactlyAsync(bytes, token);
            lock (workspaces.Sync)
            lock (chat.Sync)
            {
                var doc = chat.Document;
                if (chat.Permission == "read-only" || doc.Archived || doc.Deleted ||
                    !workspaces.List().Any(w => w.Path == doc.Workspace)) throw new UnauthorizedAccessException();
                lock (Changes) return Upload(doc.Workspace, dir, relativePath, bytes);
            }
        });

        app.MapPost("/api/sidebar/fs.download", (HttpContext context, Docking.Request request) =>
        {
            var doc = Session(context, request.SessionId ?? throw new ArgumentException("请选择会话。")).Document;
            var path = WorkspaceFiles.Resolve(doc.Workspace, request.FilePath);
            var stream = new FileStream(WorkspaceFiles.OpenRegularFile(path), FileAccess.Read);
            if (stream.Length <= 256 * 1024 * 1024)
                return Results.Stream(stream, "application/octet-stream", Path.GetFileName(path));
            stream.Dispose();
            throw new ArgumentException("文件超过 256 MB，请在本地文件管理器中打开。");
        });
    }

    private static object Upload(string root, string directory, string relative, byte[] data)
    {
        var parts = relative.Replace('\\', '/').Split('/');
        if (parts.Length > 64 || relative.Length > 4096 ||
            parts.Any(name => name.Length is 0 or > 255 || WorkspaceFiles.UnsafeName.IsMatch(name)))
            throw new ArgumentException("上传路径无效。");
        var parent = WorkspaceFiles.Resolve(root, directory);
        CheckDestination(root, Path.Join(parent, relative.Replace('\\', '/')));
        for (var i = 0; i < parts.Length - 1; i++)
        {
            var child = Path.Join(parent, parts[i]);
            if (!Path.Exists(child)) Directory.CreateDirectory(child);
            parent = WorkspaceFiles.Resolve(root, child);
        }
        var path = Path.Join(parent, parts[^1]);
        if (Path.Exists(path)) throw new InvalidOperationException("同名文件已存在。");
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(data);
        return new { path, size = data.Length };
    }

    public static async Task<object> Read(string root, string method, Docking.Request request, CancellationToken token)
    {
        switch (method)
        {
            case "fs.tree":
                return Tree(root, request.Path ?? root, Excludes(request.Exclude), token);
            case "fs.trees":
                var paths = request.Paths ?? [];
                if (paths.Length > 256) throw new ArgumentException("展开的目录过多。");
                var excludes = Excludes(request.Exclude);
                var levels = new List<object>();
                foreach (var path in paths)
                {
                    try { levels.Add(Tree(root, path, excludes, token)); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
                    { levels.Add(new { path, entries = Array.Empty<object>(), truncated = false, error = "无法访问此目录。" }); }
                }
                return new { levels };
            case "fs.search":
                return Search(root, request.Query?.Trim() ?? "", Excludes(request.Exclude), token);
            case "fs.stat":
                var target = WorkspaceFiles.Resolve(root, request.FilePath);
                return new { path = target, kind = Directory.Exists(target) ? "directory" : "file" };
            case "fs.read":
            case "fs.readPage":
                return await ReadText(WorkspaceFiles.Resolve(root, request.FilePath), method == "fs.readPage",
                    request.Offset, token);
            default:
                throw new KeyNotFoundException();
        }
    }

    private static Regex[] Excludes(string[]? patterns)
    {
        var result = new List<Regex>();
        foreach (var item in (patterns ?? []).Take(64))
        {
            if (item is not { Length: > 0 and <= 256 }) continue;
            var glob = item.Replace('\\', '/').Trim('/');
            if (glob.StartsWith("**/")) glob = glob[3..];
            var pattern = Regex.Escape(glob).Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]");
            try
            {
                result.Add(new Regex((glob.Contains('/') ? @"\A" : @"(?:\A|/)") + pattern + @"\z",
                    RegexOptions.CultureInvariant | RegexOptions.NonBacktracking |
                    (OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None)));
            }
            catch (NotSupportedException) { } // Skip globs exceeding the linear engine's automaton budget.
        }
        return [.. result];
    }

    private static IEnumerable<FileSystemInfo> Children(string root, string path, Regex[] excludes, CancellationToken token)
    {
        if (path is not { Length: <= 4096 }) throw new ArgumentException("路径无效。");
        var directory = WorkspaceFiles.Resolve(root, path);
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            if ((entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                WorkspaceFiles.UnsafeName.IsMatch(entry.Name)) continue;
            var relative = Path.GetRelativePath(root, entry.FullName).Replace('\\', '/');
            if (!excludes.Any(re => re.IsMatch(relative))) yield return entry;
        }
    }

    private static object Tree(string root, string path, Regex[] excludes, CancellationToken token)
    {
        var items = Children(root, path, excludes, token).Take(1001).ToArray();
        WorkspaceFiles.Resolve(root, path);
        return new
        {
            path, truncated = items.Length > 1000,
            entries = items.Take(1000).OrderByDescending(i => i is DirectoryInfo)
                .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).Select(i => new
                {
                    i.Name, path = i.FullName, isDir = i is DirectoryInfo, isSymlink = false, broken = false,
                    hidden = i.Name.StartsWith('.') || i.Attributes.HasFlag(FileAttributes.Hidden)
                })
        };
    }

    private static object Search(string root, string query, Regex[] excludes, CancellationToken token)
    {
        var matches = new List<string>();
        var dirs = new List<string>();
        if (query.Length is 0 or > 4096) throw new ArgumentException("搜索内容无效。");
        if (Path.IsPathFullyQualified(query) || query.StartsWith("./") || query.StartsWith(@".\"))
        {
            var file = WorkspaceFiles.Resolve(root, query.StartsWith('.') ? query[2..] : query);
            matches.Add(file);
            if (Directory.Exists(file)) dirs.Add(file);
            return new { matches, dirs, truncated = false };
        }
        var pending = new Queue<string>();
        pending.Enqueue(root);
        var seen = 0;
        var needle = query.Replace('\\', '/');
        while (pending.TryDequeue(out var directory))
        {
            try
            {
                foreach (var item in Children(root, directory, excludes, token))
                {
                    if (++seen > 50000) return new { matches, dirs, truncated = true };
                    if (item is DirectoryInfo && item.Name != ".git") pending.Enqueue(item.FullName);
                    if (!Path.GetRelativePath(root, item.FullName).Replace('\\', '/')
                        .Contains(needle, StringComparison.OrdinalIgnoreCase)) continue;
                    matches.Add(item.FullName);
                    if (item is DirectoryInfo) dirs.Add(item.FullName);
                    if (matches.Count == 500) return new { matches, dirs, truncated = true };
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return new { matches, dirs, truncated = false };
    }

    private static double Timestamp(SafeFileHandle handle) =>
        (File.GetLastWriteTimeUtc(handle).Ticks - DateTime.UnixEpoch.Ticks) / (double)TimeSpan.TicksPerMillisecond;

    private static async Task<object> ReadText(string path, bool page, long offset, CancellationToken token)
    {
        using var file = WorkspaceFiles.OpenRegularFile(path);
        var size = RandomAccess.GetLength(file);
        var mtimeMs = Timestamp(file);
        if (!page) offset = 0;
        if (offset < 0 || offset > size) throw new ArgumentException("文件位置无效。");
        var data = new byte[(int)Math.Min(size - offset, page ? Page : size > EditLimit ? 4096 : EditLimit)];
        var read = 0;
        while (read < data.Length)
        {
            var count = await RandomAccess.ReadAsync(file, data.AsMemory(read), offset + read, token);
            if (count == 0) throw new IOException();
            read += count;
        }
        if (page && offset + read < size)
        {
            var end = Array.LastIndexOf(data, (byte)'\n');
            if (end >= 0) read = end + 1;
            else
            {
                var start = read - 1;
                while (start > 0 && (data[start] & 0xC0) == 0x80) start--;
                if (data[start] >= 0x80) read = start;
            }
        }
        string Head() => Convert.ToBase64String(data, 0, Math.Min(data.Length, 4096));
        if (!page && size > EditLimit && !data.Contains((byte)0))
            return new { kind = "too-large", size, mtimeMs, head = Head(), reason = "size" };
        string text;
        try
        {
            if (data.Contains((byte)0)) throw new DecoderFallbackException();
            text = Utf8.GetString(data, 0, read);
        }
        catch (DecoderFallbackException)
        {
            if (page) throw new ArgumentException("文件不是 UTF-8 文本。");
            return new { kind = "binary", size, mtimeMs, head = Head() };
        }
        if (offset == 0 && text.StartsWith('\ufeff')) text = text[1..];
        if (page) return new { kind = "text", text, size, mtimeMs, encoding = "utf-8", offset,
            nextOffset = offset + read, eof = offset + read == size };
        var length = 0;
        foreach (var ch in text)
        {
            if (ch is '\r' or '\n') length = 0;
            else if (++length > LongLine) return new { kind = "too-large", size, mtimeMs, head = Head(), reason = "line" };
        }
        return new { kind = "text", content = text, size, mtimeMs };
    }

    public static object Edit(string root, string method, Docking.Request request)
    {
        lock (Changes)
        {
            var path = WorkspaceFiles.Resolve(root, request.FilePath);
            CheckDestination(root, path);
            if (method == "fs.remove")
            {
                var tree = Collect(root, [path]);
                foreach (var entry in tree.OrderByDescending(item => item.Path.Length))
                {
                    var target = WorkspaceFiles.Resolve(root, entry.Path);
                    if (entry.Directory) Directory.Delete(target, recursive: false);
                    else File.Delete(target);
                }
                return new { path };
            }
            if (method == "fs.write") return Save(root, path, request);
            if (request.Name is not { Length: > 0 and <= 255 } name || name.Contains('/') ||
                WorkspaceFiles.UnsafeName.IsMatch(name)) throw new ArgumentException("名称无效。");
            if (method == "fs.rename" && path == root) throw new UnauthorizedAccessException();
            var parent = method == "fs.rename" ? Path.GetDirectoryName(path)! : path;
            if (!Directory.Exists(parent)) throw new IOException();
            var destination = Path.Join(parent, name);
            CheckDestination(root, destination);
            if (Path.Exists(destination)) throw new InvalidOperationException("目标名称已存在。");
            WorkspaceFiles.Resolve(root, parent);
            if (method == "fs.createFile")
            {
                using var created = File.OpenHandle(destination, FileMode.CreateNew, FileAccess.Write);
            }
            else if (method == "fs.mkdir") Directory.CreateDirectory(destination);
            else if (method == "fs.rename")
            {
                if (Directory.Exists(path)) Directory.Move(path, destination);
                else File.Move(path, destination);
            }
            else throw new KeyNotFoundException();
            return new { path = destination };
        }
    }

    // Preflight the entire selection before deleting anything or returning
    // file names to the archiver. Never recurse through a reparse point or
    // let a later file-system change expand the set of files to remove.
    internal sealed record Item(string Path, bool Directory, long Size);
    internal static List<Item> Collect(string root, string[] paths)
    {
        if (paths.Length is 0 or > 1000) throw new ArgumentException("请选择 1 到 1000 项。");
        var result = new List<Item>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var pending = new Queue<string>(paths);
        while (pending.TryDequeue(out var raw))
        {
            if (raw is not { Length: > 0 and <= 4096 }) throw new ArgumentException("路径无效。");
            var path = WorkspaceFiles.Resolve(root, raw);
            if (path == root) throw new UnauthorizedAccessException();
            CheckDestination(root, path);
            if (!seen.Add(path)) continue;
            if (Directory.Exists(path))
            {
                result.Add(new(path, true, 0));
                foreach (var child in Directory.EnumerateFileSystemEntries(path))
                {
                    if (seen.Count + pending.Count >= 10000) throw new InvalidOperationException("所选文件超过 10000 项。");
                    pending.Enqueue(child);
                }
            }
            else
            {
                using var handle = WorkspaceFiles.OpenRegularFile(path);
                result.Add(new(path, false, RandomAccess.GetLength(handle)));
            }
        }
        return result;
    }

    // A Windows directory can also be addressed by its DOS short name.
    // Apply the same metadata fence to mutations, ZIP selections and Git paths.
    internal static bool IsGitMetadata(string part) =>
        part.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
        OperatingSystem.IsWindows() && Regex.IsMatch(part, @"\Agit~[0-9]{1,4}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static void CheckDestination(string root, string path)
    {
        if (Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar)
            .Any(part => part == ".." || IsGitMetadata(part)))
            throw new UnauthorizedAccessException();
    }

    private static object Save(string root, string path, Docking.Request request)
    {
        if (request.ExpectedMtimeMs is not { } baseline) throw new InvalidOperationException("fs-conflict");
        if (request.Content is not { Length: <= EditLimit } text || text.Contains('\0'))
            throw new ArgumentException("文件过大或含有二进制数据。");

        // Preserve the original UTF-8 marker and line ending. Never overwrite
        // an undecodable file with a lossy conversion from an editor buffer.
        string original;
        using (var file = WorkspaceFiles.OpenRegularFile(path))
        {
            var length = RandomAccess.GetLength(file);
            if (Timestamp(file) != baseline) throw new InvalidOperationException("fs-conflict");
            if (length > EditLimit) throw new ArgumentException("文件过大。");
            using var stream = new FileStream(file, FileAccess.Read);
            var bytes = new byte[(int)length];
            stream.ReadExactly(bytes);
            if (bytes.Contains((byte)0)) throw new ArgumentException("无法保存二进制文件。");
            original = Utf8.GetString(bytes);
        }
        if (original.Contains("\r\n")) text = text.ReplaceLineEndings("\r\n");
        else if (original.Contains('\r') && !original.Contains('\n')) text = text.ReplaceLineEndings("\r");
        if (original.StartsWith('\ufeff')) text = "\ufeff" + text;
        var encoded = Utf8.GetBytes(text);
        if (encoded.Length > EditLimit) throw new ArgumentException("文件过大。");

        // Write beside the destination and replace only an existing file.
        // A deleted source or concurrent save must not resurrect stale text.
        var temp = Path.Join(Path.GetDirectoryName(path), ".heron-" + Guid.NewGuid().ToString("N"));
        using (var pending = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            try
            {
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(pending.SafeFileHandle, File.GetUnixFileMode(path));
                pending.Write(encoded);
                pending.Flush(true);
            }
            catch
            {
                pending.Dispose();
                File.Delete(temp);
                throw;
            }
        }
        try
        {
            WorkspaceFiles.Resolve(root, path);
            using (var live = WorkspaceFiles.OpenRegularFile(path))
                if (Timestamp(live) != baseline) throw new InvalidOperationException("fs-conflict");
            File.Replace(temp, path, null);
        }
        finally { File.Delete(temp); }
        using var saved = WorkspaceFiles.OpenRegularFile(path);
        return new { ok = true, mtimeMs = Timestamp(saved) };
    }
}
