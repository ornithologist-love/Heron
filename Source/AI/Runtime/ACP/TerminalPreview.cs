using System.Text.Json;
using System.Text.RegularExpressions;

internal static class TerminalPreview
{
    private static readonly Regex ExitHeader = new(
        @"^Command exited with code (-?\d+)\.?(?:\r?\n+(?:Command output:\r?\n)?)?",
        RegexOptions.Compiled | RegexOptions.NonBacktracking);

    private static string? Text(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static int? Code(JsonElement value) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty("exitCode", out var code) &&
        code.ValueKind == JsonValueKind.Number && code.TryGetInt64(out var parsed) ? unchecked((int)parsed) : null;

    private static string? ContentText(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("content", out var entries) || entries.ValueKind != JsonValueKind.Array)
            return null;
        var parts = new List<string>();
        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            if (Text(entry, "text") is { Length: > 0 } direct) parts.Add(direct);
            else if (entry.TryGetProperty("content", out var inner) && Text(inner, "text") is { Length: > 0 } nested) parts.Add(nested);
        }
        return parts.Count == 0 ? null : string.Join("\n", parts);
    }

    public static TerminalActivity? ACP(JsonElement item, TerminalActivity? previous)
    {
        item.TryGetProperty("rawInput", out var input);
        item.TryGetProperty("rawOutput", out var result);
        var explicitCommand = Text(input, "command") ?? Text(input, "cmd") ?? Text(input, "CommandLine") ?? Text(input, "commandLine");
        var command = explicitCommand ?? (previous == null ? Text(item, "title") : null);
        var cwd = Text(input, "cwd") ?? Text(input, "workdir") ?? Text(input, "Cwd");
        string? output;
        int? exit;
        if (result.ValueKind == JsonValueKind.String)
        {
            var raw = result.GetString();
            var match = raw == null ? null : ExitHeader.Match(raw);
            exit = match is { Success: true } && long.TryParse(match.Groups[1].Value, out var parsed) ? unchecked((int)parsed) : null;
            var body = match is { Success: true } ? raw![match.Length..] : raw;
            output = string.IsNullOrWhiteSpace(body) ? null : body;
        }
        else
        {
            output = NonEmpty(Text(result, "output")) ?? Join(Text(result, "stdout"), Text(result, "stderr"));
            exit = Code(result);
        }
        output ??= ContentText(item);
        return Build(command, cwd, output, exit, previous);
    }

    public static TerminalActivity? Codex(JsonElement item, TerminalActivity? previous, string? buffered = null) =>
        Build(Text(item, "command"), Text(item, "cwd"), Text(item, "aggregatedOutput") is { Length: > 0 } output ? output : NonEmpty(buffered),
            Code(item), previous);

    private static TerminalActivity? Build(string? command, string? cwd, string? output, int? exit, TerminalActivity? previous)
    {
        if (string.IsNullOrWhiteSpace(command) && previous == null) return null;
        return new((string.IsNullOrWhiteSpace(command) ? null : Bounded(command, 4096)) ?? previous!.Command, Bounded(cwd, 512) ?? previous?.Cwd,
            Bounded(NonEmpty(output), 16384) ?? previous?.Output, exit ?? previous?.ExitCode);
    }

    private static string? Join(string? stdout, string? stderr) =>
        NonEmpty(stdout) is not { } o ? NonEmpty(stderr) : NonEmpty(stderr) is not { } e ? o : o + "\n" + e;

    // Strip terminal OSC/CSI escapes before enforcing the preview length limit, then redact secrets.
    private static string? Bounded(string? value, int limit)
    {
        if (value == null) return null;
        var rawCap = Math.Min(value.Length, limit * 4 + 256);
        if (rawCap < value.Length && rawCap > 0 && char.IsHighSurrogate(value[rawCap - 1])) rawCap--;
        var cleaned = Regex.Replace(value[..rawCap],
            @"\x1b(?:\][^\x07\x1b]*(?:\x07|\x1b\\|$)|\[[0-?]*[ -/]*[@-~])|[\x00-\x08\x0b-\x0c\x0e-\x1f]",
            "", RegexOptions.NonBacktracking);
        if (rawCap < value.Length && cleaned.Length <= limit) cleaned += "\n…（已截断）";
        return ToolActivity.RedactPreview(cleaned, limit);
    }
}
