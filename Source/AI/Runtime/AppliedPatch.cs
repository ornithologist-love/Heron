internal sealed record AppliedPatch(AppliedPatchHunk[] Diffs, int Added, int Removed, bool Truncated);
internal sealed record AppliedPatchHunk(string Path, string? From, int OldStart, int NewStart, string[] Lines);

// Presentation data only: keep exact totals even when the stored preview is bounded.
internal sealed class AppliedPatchBuilder
{
    private readonly List<AppliedPatchHunk> _diffs = [];
    private int _chars = 48 * 1024, _lines = 1200, _added, _removed;
    private bool _truncated;

    public void Add(string path, string? from, int oldStart, int newStart, IEnumerable<string> lines)
    {
        var record = _diffs.Count < 128 && _chars >= path.Length + (from?.Length ?? 0);
        if (record) _chars -= path.Length + (from?.Length ?? 0);
        else _truncated = true;
        var preview = new List<string>();
        foreach (var line in lines)
        {
            if (line[0] == '+') _added++;
            if (line[0] == '-') _removed++;
            if (!record || _lines == 0 || _chars < 2) { _truncated = true; continue; }
            var limit = Math.Min(_chars, 2048);
            _truncated |= line.Length > limit;
            var text = ToolActivity.RedactPreview(line, limit);
            preview.Add(text);
            _chars -= Math.Min(text.Length, _chars);
            _lines--;
        }
        if (record) _diffs.Add(new(path, from, oldStart, newStart, preview.ToArray()));
    }

    public AppliedPatch Build() => new(_diffs.ToArray(), _added, _removed, _truncated);
}
