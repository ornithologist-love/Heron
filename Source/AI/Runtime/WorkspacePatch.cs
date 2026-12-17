using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
#pragma warning disable MAAI001

// Reuse MAF's scoped store, including the routing for additional workspace roots.
internal sealed class WorkspacePatch(AgentFileStore files)
{
    public AIFunction Tool() => new ApprovalRequiredAIFunction(AIFunctionFactory.Create(ApplyAsync,
        name: "apply_patch", description:
        "Edit UTF-8 workspace files. Pass input as a multiline patch, using relative paths. Example:\n" +
        "*** Begin Patch\n*** Add File: a.txt\n+hello\n*** Update File: b.txt\n@@\n context\n-old\n+new\n*** Delete File: c.txt\n*** End Patch\n" +
        "Use unique exact context. Optional *** Move to: path follows Update File. No line numbers."));

    private static string Safe(string path)
    {
        path = path.Trim().Replace('\\', '/');
        if (path.Length == 0 || Path.IsPathRooted(path) || path.Contains(':') ||
            path.Split('/').Any(p => p.TrimEnd(' ', '.').ToLowerInvariant() is "" or ".git" or ".codex" or ".agents"))
            throw new UnauthorizedAccessException("Use a workspace-relative file path.");
        return path;
    }

    private async Task<string> ApplyAsync(string input, CancellationToken token)
    {
        var lines = input.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        if (lines.Length < 3 || lines[0] != "*** Begin Patch" || lines[^1] != "*** End Patch")
            throw new ArgumentException("Expected *** Begin Patch and *** End Patch.");
        var changes = new Dictionary<string, (string? Before, string? After)>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        async Task<string?> Read(string path) =>
            await files.FileExistsAsync(path, token) ? await files.ReadAsync(path, token) : null;

        for (var i = 1; i < lines.Length - 1;)
        {
            var header = lines[i++].Split(": ", 2);
            if (header.Length != 2) throw new ArgumentException("Invalid file header.");
            var path = Safe(header[1]);
            var before = await Read(path);
            var target = path;
            if (header[0] == "*** Update File" && lines[i].StartsWith("*** Move to: ", StringComparison.Ordinal))
                target = Safe(lines[i++]["*** Move to: ".Length..]);
            var start = i;
            while (i < lines.Length - 1 && (!lines[i].StartsWith("*** ", StringComparison.Ordinal) || lines[i] == "*** End of File")) i++;
            var body = lines[start..i];
            if (header[0] == "*** Add File" && before == null && body.All(l => l.StartsWith('+')))
                changes.Add(path, (null, string.Concat(body.Select(l => l[1..] + "\n"))));
            else if (header[0] == "*** Delete File" && before != null && body.Length == 0)
                changes.Add(path, (before, null));
            else if (header[0] == "*** Update File" && before != null)
            {
                var after = Update(before, body);
                if (path == target) changes.Add(path, (before, after));
                else
                {
                    if (await Read(target) != null) throw new IOException("Destination already exists.");
                    changes.Add(target, (null, after));
                    changes.Add(path, (before, null));
                }
            }
            else throw new ArgumentException($"Check patch operation and file existence: {path}");
        }

        // Validate all hunks before writing. Create move destinations before deleting sources.
        foreach (var (path, change) in changes.OrderBy(kv => kv.Value.After == null))
        {
            if (await Read(path) != change.Before) throw new IOException($"File changed: {path}");
            if (change.After is { } content) await files.WriteAsync(path, content, token);
            else if (!await files.DeleteAsync(path, token)) throw new IOException($"Delete failed: {path}");
        }
        return "Applied: " + string.Join(", ", changes.Keys);
    }

    private static string Update(string original, string[] body)
    {
        if (original.IndexOfAny(['\0', '\uFFFD']) >= 0) throw new IOException("Expected UTF-8 text.");
        if (body.Length == 0) return original;
        var newline = original.Contains("\r\n") ? "\r\n" : "\n";
        var lines = original.ReplaceLineEndings("\n").Split('\n').ToList();
        if (lines[^1] == "") lines.RemoveAt(lines.Count - 1);
        var cursor = 0;
        for (var i = 0; i < body.Length;)
        {
            if (body[i] == "@@" || body[i].StartsWith("@@ ", StringComparison.Ordinal))
            {
                var anchor = body[i++][2..].Trim();
                if (anchor.Length > 0)
                {
                    cursor = lines.FindIndex(cursor, l => l.Trim() == anchor) + 1;
                    if (cursor == 0) throw new ArgumentException("Patch anchor not found.");
                }
            }
            var old = new List<string>();
            var replacement = new List<string>();
            while (i < body.Length && !body[i].StartsWith("@@", StringComparison.Ordinal) && body[i] != "*** End of File")
            {
                var line = body[i++];
                if (line.Length == 0 || line[0] is not (' ' or '+' or '-')) throw new ArgumentException("Invalid patch line.");
                if (line[0] != '+') old.Add(line[1..]);
                if (line[0] != '-') replacement.Add(line[1..]);
            }
            if (old.Count + replacement.Count == 0) throw new ArgumentException("Empty hunk.");
            var end = i < body.Length && body[i] == "*** End of File";
            if (end) i++;
            var at = end || old.Count == 0 ? lines.Count - old.Count : cursor;
            if (at < cursor) throw new ArgumentException("Overlapping patch hunks.");
            while (at <= lines.Count - old.Count && !lines.Skip(at).Take(old.Count).SequenceEqual(old)) at++;
            if (at > lines.Count - old.Count) throw new ArgumentException("Patch context not found.");
            lines.RemoveRange(at, old.Count);
            lines.InsertRange(at, replacement);
            cursor = at + replacement.Count;
        }
        return string.Join(newline, lines) + (lines.Count > 0 && (original.Length == 0 || original.EndsWith('\n')) ? newline : "");
    }
}
