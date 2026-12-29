using System.Text.Json;

// Project the managed transcript, not the WebView's transient event cache.
internal static class DockingFileActivity
{
    private const int MaxItems = 2000;
    internal sealed record Operation(string ID, string Kind, string Path, long Time, string Status,
        string? Before, string? After, string? Error, AppliedPatchHunk[]? Hunks = null, bool Truncated = false)
    {
        internal string? Preview => Hunks == null ? After : string.Join('\n', Hunks.SelectMany(hunk =>
            new[] { $"@@ -{hunk.OldStart} +{hunk.NewStart} @@" }.Concat(hunk.Lines))) + (Truncated ? "\n…（补丁记录已截断）" : "");
    }

    internal static IReadOnlyList<Operation> Project(ChatDocument document, bool active)
    {
        var rows = new List<Operation>();
        foreach (var round in document.Rounds.AsEnumerable().Reverse())
        {
            Add(round.ID, round.Items, round.Started, active && ReferenceEquals(round, document.Rounds[^1]) && round.Status == "running");
            if (rows.Count >= MaxItems) break;
        }
        if (rows.Count < MaxItems) Add("seed", document.Seed, document.Rounds.FirstOrDefault()?.Started ?? document.Updated, false);
        return rows.OrderByDescending(op => op.Time).ToArray();

        void Add(string roundID, List<WebItem> items, long started, bool running)
        {
            for (var index = items.Count - 1; index >= 0 && rows.Count < MaxItems; index--)
            {
                var item = items[index];
                if (item.Role != "tool") continue;
                var id = item.ID is { Length: > 0 } key ? $"{roundID}/tool/{key}" : $"{roundID}/{index}";
                var time = item.Started ?? item.Ended ?? started;
                var status = item.Status switch
                {
                    "failed" or "error" or "denied" => "failed",
                    "interrupted" or "cancelled" => "interrupted",
                    "waiting" or "running" => running ? "running" : "interrupted",
                    null when running && item.Ended == null && item.ToolOutput == null => "running",
                    _ => "completed",
                };
                if (item.Patch is { } patch)
                {
                    var fileIndex = 0;
                    foreach (var file in patch.Diffs.GroupBy(hunk => hunk.Path, StringComparer.Ordinal))
                    {
                        if (rows.Count == MaxItems) break;
                        rows.Add(new($"{id}/{fileIndex++}", "edit", Resolve(document.Workspace, file.Key), time, status,
                            null, null, null, file.ToArray(), patch.Truncated));
                    }
                    continue;
                }

                var kind = item.Text switch
                {
                    "read" or "read_lines" or "view" or "see" or "file_access_read" or "file_access_read_lines" => "read",
                    "write" or "create" or "file_access_write" => "write",
                    "edit" or "str_replace" or "str-replace-editor" or "multi-edit" or "file_access_edit" => "edit",
                    _ => null,
                };
                if (kind == null) continue;
                using var args = Parse(item.ToolInput);
                var path = Text(args, "file_path", "path", "filePath", "fileName");
                if (string.IsNullOrWhiteSpace(path) && item.Text.StartsWith("file_access_", StringComparison.Ordinal)) path = item.Detail;
                if (string.IsNullOrWhiteSpace(path) || path.Length > 4096) continue;
                var before = kind == "edit" ? Text(args, "old_string", "oldString", "oldText") : null;
                var after = status is "failed" or "interrupted" ? null : kind switch
                {
                    "read" => item.ToolOutput,
                    "write" => Text(args, "content", "text"),
                    _ => Text(args, "new_string", "newString", "newText") ?? item.ToolOutput,
                };
                rows.Add(new(id, kind, Resolve(document.Workspace, path), time, status, before, after,
                    status is "failed" or "interrupted" ? item.ToolOutput ?? item.Detail : null));
            }
        }
    }

    private static JsonDocument? Parse(string? value)
    {
        try { return value == null ? null : JsonDocument.Parse(value); }
        catch (JsonException) { return null; }
    }

    private static string? Text(JsonDocument? doc, params string[] keys)
    {
        if (doc?.RootElement is not { ValueKind: JsonValueKind.Object } obj) return null;
        foreach (var key in keys)
            if (obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String) return value.GetString();
        return null;
    }

    private static string Resolve(string root, string path) =>
        Path.IsPathRooted(path) || path.StartsWith('~') ? path : Path.Join(root, path);
}
