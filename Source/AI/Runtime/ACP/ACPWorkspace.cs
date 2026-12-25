using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

// ACP peers without a read-only shell still get workspace exploration, without process execution.
internal sealed class ACPWorkspace(string workspace, string[] members)
{
    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
        { ".git", "node_modules", "bin", "obj" };

    public AIFunction[] Tools() =>
    [
        AIFunctionFactory.Create(List, name: "list_directory", description: "List entries in an approved workspace directory. Use '.' for the root."),
        AIFunctionFactory.Create(Read, name: "read_file", description: "Read a bounded UTF-8 text file or line range inside the approved workspace."),
        AIFunctionFactory.Create(Grep, name: "grep_files", description: "Search UTF-8 text files inside an approved workspace path for a substring or regular expression.")
    ];

    private (string Root, string Prefix, string Target) ResolveTarget(string path)
    {
        var input = path.Replace('\\', '/');
        if (input.StartsWith("./", StringComparison.Ordinal)) input = input[2..];
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var parts = input.Split('/', 2);
        foreach (var root in members)
        {
            var prefix = WorkspaceFileStore.Prefix(root);
            if (string.Equals(prefix, parts[0], comparison))
                return (root, prefix, WorkspaceFiles.Resolve(root, parts.Length == 1 ? "." : parts[1]));
            var normalized = Path.TrimEndingDirectorySeparator(root).Replace('\\', '/');
            if (string.Equals(input, normalized, comparison) || input.StartsWith(normalized + "/", comparison))
                return (root, prefix, WorkspaceFiles.Resolve(root, input));
        }
        return (workspace, "", WorkspaceFiles.Resolve(workspace, input));
    }

    private string Resolve(string path) => ResolveTarget(path).Target;

    private object List(string path, CancellationToken token)
    {
        var directory = Resolve(path);
        var entries = new List<object>();
        var scanned = 0;
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            if (++scanned > 500 || entries.Count == 100) return new { entries, truncated = true };
            if ((entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 || WorkspaceFiles.UnsafeName.IsMatch(entry.Name)) continue;
            entries.Add(new { entry.Name, directory = entry is DirectoryInfo });
        }
        return new { entries, truncated = false };
    }

    private async Task<string> Read(string path, CancellationToken token, int offset = 1, int limit = 120)
    {
        if (offset < 1 || limit is < 1 or > 500) throw new ArgumentException("Invalid line range.");
        using var handle = WorkspaceFiles.OpenRegularFile(Resolve(path));
        var size = RandomAccess.GetLength(handle);
        if (size > 1024 * 1024) throw new ArgumentException("File exceeds the 1 MiB read limit.");
        var data = new byte[(int)size];
        using var stream = new FileStream(handle, FileAccess.Read);
        await stream.ReadExactlyAsync(data, token);
        if (data.Contains((byte)0)) throw new ArgumentException("Expected a UTF-8 text file.");
        using var reader = new StringReader(new UTF8Encoding(false, true).GetString(data).TrimStart('\ufeff'));
        for (var i = 1; i < offset && reader.ReadLine() != null; i++) token.ThrowIfCancellationRequested();
        var lines = new List<string>();
        for (var i = 0; i < limit && reader.ReadLine() is { } line; i++) lines.Add(line);
        return ToolActivity.RedactPreview(string.Join('\n', lines), 16384);
    }

    private async Task<object> Grep(string query, CancellationToken token, string path = ".", bool regex = false, int maxResults = 40)
    {
        if (string.IsNullOrWhiteSpace(query)) throw new ArgumentException("Query is required.");
        if (maxResults is < 1 or > 100) throw new ArgumentException("maxResults must be between 1 and 100.");
        Regex? pattern = null;
        if (regex)
        {
            try { pattern = new Regex(query, RegexOptions.IgnoreCase | RegexOptions.NonBacktracking); }
            catch (ArgumentException error) { throw new ArgumentException("Invalid regular expression: " + error.Message); }
        }
        var (root, prefix, target) = ResolveTarget(path);
        var matches = new List<object>();
        var truncated = false;
        var scannedFiles = 0;
        var utf8 = new UTF8Encoding(false, true);

        string DisplayPath(string fullPath)
        {
            var rel = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
            return string.IsNullOrEmpty(prefix) ? rel : prefix + "/" + rel;
        }

        async Task ScanFileAsync(string fullPath)
        {
            token.ThrowIfCancellationRequested();
            if (++scannedFiles > 2000) { truncated = true; return; }
            byte[] data;
            try
            {
                using var handle = WorkspaceFiles.OpenRegularFile(fullPath);
                var size = RandomAccess.GetLength(handle);
                if (size is <= 0 or > 1024 * 1024) return;
                data = new byte[(int)size];
                using var stream = new FileStream(handle, FileAccess.Read);
                await stream.ReadExactlyAsync(data, token);
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                return;
            }
            if (data.Contains((byte)0)) return;
            string text;
            try { text = utf8.GetString(data).TrimStart('\ufeff'); }
            catch (DecoderFallbackException) { return; }
            using var reader = new StringReader(text);
            var display = DisplayPath(fullPath);
            for (var lineNumber = 1; reader.ReadLine() is { } line; lineNumber++)
            {
                token.ThrowIfCancellationRequested();
                var hit = pattern != null ? pattern.IsMatch(line) : line.Contains(query, StringComparison.OrdinalIgnoreCase);
                if (!hit) continue;
                matches.Add(new { path = display, line = lineNumber, text = ToolActivity.RedactPreview(line, 240) });
                if (matches.Count >= maxResults) { truncated = true; return; }
            }
        }

        if (File.Exists(target))
        {
            await ScanFileAsync(target);
        }
        else if (Directory.Exists(target))
        {
            var dirs = new Queue<DirectoryInfo>();
            dirs.Enqueue(new DirectoryInfo(target));
            while (dirs.Count > 0 && !truncated)
            {
                token.ThrowIfCancellationRequested();
                var current = dirs.Dequeue();
                IEnumerable<FileSystemInfo> entries;
                try { entries = current.EnumerateFileSystemInfos(); }
                catch (Exception) when (!token.IsCancellationRequested) { continue; }
                foreach (var entry in entries)
                {
                    token.ThrowIfCancellationRequested();
                    if ((entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 || WorkspaceFiles.UnsafeName.IsMatch(entry.Name))
                        continue;
                    if (entry is DirectoryInfo dir)
                    {
                        if (!SkippedDirectories.Contains(dir.Name)) dirs.Enqueue(dir);
                        continue;
                    }
                    await ScanFileAsync(entry.FullName);
                    if (truncated) break;
                }
            }
        }
        else throw new FileNotFoundException("Path not found inside workspace.");

        return new { matches, truncated };
    }
}
