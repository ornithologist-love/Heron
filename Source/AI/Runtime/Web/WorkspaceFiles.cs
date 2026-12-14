using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Win32.SafeHandles;

internal static class WorkspaceFiles
{
    private const int MaxBytes = 1024 * 1024;
    private const int MaxEntries = 1000;
    private const FileAttributes Blocked = FileAttributes.ReparsePoint | FileAttributes.Device;
    internal static readonly Regex UnsafeName = new(
        @"[<>:""\\|?*\x00-\x1f\x7f]|[. ]\z|\A(?:con|prn|aux|nul|conin\$|conout\$|com[0-9¹²³]|lpt[0-9¹²³]) *(?:\.|\z)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal sealed record NewDirectory(string Path, string Name);
    internal sealed record Query(string Path, int Offset = 1, int Limit = 500);

    internal static void Local(HttpContext context)
    {
        var headers = context.Request.Headers;
        if (context.Connection.RemoteIpAddress is not { } peer || !IPAddress.IsLoopback(peer) ||
            headers.ContainsKey("x-heron-workspace") || headers.ContainsKey("x-dsh-model-remote") || headers.ContainsKey("x-dsh-model-grant") ||
            headers.ContainsKey("Forwarded") || headers.ContainsKey("X-Forwarded-For"))
            throw new UnauthorizedAccessException();
    }

    public static void Register(WebApplication app, Workspaces workspaces, ConcurrentDictionary<string, WebChat> chats)
    {
        app.MapPost("/api/workspaces", (HttpContext context, WorkspaceSelection request) =>
        {
            Local(context);
            return workspaces.Add(request.Path);
        });
        app.MapPatch("/api/workspaces/{id}", (HttpContext context, string id, WorkspaceRename request) =>
        {
            Local(context);
            workspaces.Rename(id, request.Title);
            return Results.NoContent();
        });
        app.MapDelete("/api/workspaces/{id}", (HttpContext context, string id) =>
        {
            Local(context);
            workspaces.Remove(id, chats.Values);
            return Results.NoContent();
        });
        app.MapPost("/api/directories/create", (HttpContext context, NewDirectory request) =>
        {
            Local(context);
            var (root, parent) = workspaces.Resolve(request.Path);
            var name = request.Name;
            if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.Contains('/') || UnsafeName.IsMatch(name))
                throw new ArgumentException("请输入有效的单个目录名。");
            var path = Path.Combine(parent, name);
            if (Path.Exists(path)) throw new InvalidOperationException("该名称已存在。");
            Resolve(root.Path, parent);
            Directory.CreateDirectory(path);
            return new { path = Resolve(root.Path, path) };
        });
        app.MapPost("/api/directories", (HttpContext context, WorkspaceSelection request, CancellationToken token) =>
        {
            Local(context);
            var (root, target) = workspaces.Resolve(request.Path);
            return List(root.Path, target, true, token);
        });
        app.MapDelete("/api/chats/{id:guid}", (HttpContext context, string id) =>
        {
            Local(context);
            if (!chats.TryGetValue(id, out var chat)) return Results.NotFound();
            chat.DeleteArchived();
            return Results.NoContent();
        });
        app.MapPost("/api/chats/{id:guid}/stop-and-archive", async (HttpContext context, string id) =>
        {
            Local(context);
            if (!chats.TryGetValue(id, out var chat)) throw new KeyNotFoundException();
            await chat.Stop();
            return chat.Edit(new(null, true));
        });
        app.MapPost("/api/chats/{id:guid}/files/{operation}",
            async (HttpContext context, string id, string operation, Query query, CancellationToken token) =>
        {
            Local(context);
            if (!chats.TryGetValue(id, out var chat) || chat.Deleted || operation is not ("list" or "directories" or "stat" or "read"))
                return Results.NotFound();
            var root = chat.Document.Workspace;
            if (!workspaces.List().Any(w => w.Path == root)) return Results.StatusCode(403);
            if (query.Path is not { Length: <= 4096 } || query.Offset < 1 || query.Limit is < 1 or > 1000)
                return Results.BadRequest();
            try
            {
                var path = Resolve(root, query.Path);
                if (operation is "list" or "directories")
                    return List(root, path, operation == "directories", token);
                return await FileResult(path, query, operation == "read", token);
            }
            catch (DecoderFallbackException) { return Results.BadRequest(new { error = "workspace-file/not-text" }); }
            catch (UnauthorizedAccessException) { return Results.StatusCode(403); }
            catch (IOException) { return Results.NotFound(new { error = "workspace-file/not-found" }); }
        });
    }

    // An absolute DSH resource address is accepted only under the chat's current
    // workspace. Rebuild the path from that trusted root, rejecting device names,
    // streams, traversal, symlinks and junctions (including the root's ancestors).
    internal static string Resolve(string workspace, string input)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        var prefix = root.Replace('\\', '/');
        if (prefix.StartsWith("//", StringComparison.Ordinal) || Path.GetPathRoot(root) == root)
            throw new UnauthorizedAccessException();
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var supplied = input.Replace('\\', '/');
        if (supplied == "/" || supplied.StartsWith("//", StringComparison.Ordinal)) throw new UnauthorizedAccessException();
        var relative = supplied.TrimEnd('/');
        if (relative.Equals(prefix, comparison)) relative = "";
        else if (relative.StartsWith(prefix + "/", comparison)) relative = relative[(prefix.Length + 1)..];
        if (relative.StartsWith('/')) throw new UnauthorizedAccessException();
        for (DirectoryInfo? dir = new(root); dir != null; dir = dir.Parent)
            if ((dir.Attributes & (Blocked | FileAttributes.Directory)) != FileAttributes.Directory)
                throw new UnauthorizedAccessException();
        var path = root;
        if (relative is "" or ".") return path;
        foreach (var name in relative.Split('/'))
        {
            if (name.Length is 0 or > 255 || UnsafeName.IsMatch(name)) throw new UnauthorizedAccessException();
            path = Path.Join(path, name);
            if ((File.GetAttributes(path) & Blocked) != 0) throw new UnauthorizedAccessException();
        }
        return path;
    }

    private static IResult List(string root, string path, bool directories, CancellationToken token)
    {
        if (!Directory.Exists(path)) return Results.BadRequest(new { error = "workspace-file/not-directory" });
        var rows = new List<FileSystemInfo>();
        foreach (var item in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            if ((item.Attributes & Blocked) != 0 || UnsafeName.IsMatch(item.Name) || directories && item is not DirectoryInfo)
                continue;
            rows.Add(item);
            if (rows.Count > MaxEntries) break;
        }
        Resolve(root, path);
        var entries = rows.OrderBy(i => i.Name, StringComparer.Ordinal).Take(MaxEntries);
        var truncated = rows.Count > MaxEntries;
        var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
        if (!directories)
            return Results.Ok(new { path = relative == "." ? "" : relative, truncated,
                entries = entries.Select(i => new { i.Name, type = i is DirectoryInfo ? "directory" : "file" }) });
        var crumbs = new List<object>();
        var current = Path.TrimEndingDirectorySeparator(root);
        crumbs.Add(new { name = Path.GetFileName(current), path = current, hidden = false });
        if (relative != ".")
            foreach (var name in relative.Split('/'))
            {
                current = Path.Join(current, name);
                crumbs.Add(new { name, path = current, hidden = false });
            }
        return Results.Ok(new { path, home = root, crumbs, truncated,
            entries = entries.Select(i => new { i.Name, path = i.FullName,
                hidden = i.Name.StartsWith('.') || (i.Attributes & FileAttributes.Hidden) != 0 }) });
    }

    private static async Task<IResult> FileResult(string path, Query query, bool read, CancellationToken token)
    {
        if (Directory.Exists(path)) return Results.BadRequest(new { error = "workspace-file/not-regular-file" });
        using var handle = OpenRegularFile(path);
        var bytes = RandomAccess.GetLength(handle);
        var version = $"{File.GetLastWriteTimeUtc(handle).Ticks:x}-{bytes:x}";
        if (!read) return Results.Ok(new { absolutePath = path, bytes, version });
        if (bytes > MaxBytes) return Results.BadRequest(new { error = "workspace-file/too-large" });
        var data = new byte[(int)bytes];
        var offset = 0;
        while (offset < data.Length)
        {
            var count = await RandomAccess.ReadAsync(handle, data.AsMemory(offset), offset, token);
            if (count == 0) throw new IOException();
            offset += count;
        }
        if (data.Contains((byte)0)) return Results.BadRequest(new { error = "workspace-file/not-text" });
        var text = new UTF8Encoding(false, true).GetString(data).TrimStart('\ufeff');
        using var reader = new StringReader(text);
        for (var i = 1; i < query.Offset && reader.ReadLine() != null; i++) { }
        var lines = new List<string>();
        while (lines.Count < query.Limit && reader.ReadLine() is { } line) lines.Add(line);
        return Results.Ok(new { absolutePath = path, bytes, version, query.Offset, text = string.Join('\n', lines),
            lines = lines.Count, eof = reader.Peek() < 0 });
    }

    // Verify the object that was opened, not only the path inspected before open.
    internal static SafeFileHandle OpenRegularFile(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            // O_CLOEXEC | O_NOFOLLOW | O_NONBLOCK keeps a FIFO from blocking the host.
            var fd = open(path, 0x80000 | 0x20000 | 0x800);
            if (fd < 0) throw new UnauthorizedAccessException();
            var file = new SafeFileHandle((nint)fd, true);
            if (statx(fd, "", 0x1000, 0x5, out var stat) == 0 && (stat.Mode & 0xf000) == 0x8000 && stat.Links == 1 &&
                new FileInfo("/proc/self/fd/" + fd).LinkTarget == path) return file;
            file.Dispose();
            throw new UnauthorizedAccessException();
        }
        if (!OperatingSystem.IsWindows()) throw new UnauthorizedAccessException();
        var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous);
        var final = new StringBuilder(path.Length + 8);
        var length = GetFinalPathNameByHandleW(handle, final, (uint)final.Capacity, 0);
        if (length > 0 && length < final.Capacity && final.ToString().Equals(@"\\?\" + path, StringComparison.OrdinalIgnoreCase)
            && GetFileInformationByHandle(handle, out var info) && info.Links == 1) return handle;
        handle.Dispose();
        throw new UnauthorizedAccessException();
    }

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct FileInfoWindows { [FieldOffset(40)] public uint Links; }
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct StatX { [FieldOffset(16)] public uint Links; [FieldOffset(28)] public ushort Mode; }
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint size, uint flags);
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfoWindows info);
    [DllImport("libc")]
    private static extern int open(string path, int flags);
    [DllImport("libc")]
    private static extern int statx(int fd, string path, int flags, uint mask, out StatX info);
}
