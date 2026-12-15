using Microsoft.Extensions.AI;
using System.Text.RegularExpressions;

// Some DeepSeek tool steps emit long padding tokens around a short status
// sentence or instead of one. Keep normal streams and tool arguments intact.
internal static class DeepSeekPadding
{
    public static async IAsyncEnumerable<ChatResponseUpdate> Filter(IAsyncEnumerable<ChatResponseUpdate> source)
    {
        List<ChatResponseUpdate>? pending = null;
        var started = false;
        await foreach (var frame in source)
        {
            if (!started && frame.Text.Length > 0)
            {
                started = true;
                if (frame.ModelId?.StartsWith("deepseek-", StringComparison.OrdinalIgnoreCase) == true &&
                    frame.Text.Length >= 16 && frame.Text.All(c => c == ' '))
                    pending = [];
            }
            if (pending == null) { yield return frame; continue; }
            pending.Add(frame);
            var tool = frame.Contents.Any(c => c is FunctionCallContent);
            if (!tool && pending.Count < 1024 && frame.Text.IndexOfAny(['\r','\n']) < 0) continue;
            if (tool) Clean(pending);
            foreach (var item in pending) yield return item;
            pending = null;
        }
        if (pending != null)
            foreach (var item in pending) yield return item;
    }

    private static void Clean(List<ChatResponseUpdate> frames)
    {
        var parts = frames.SelectMany(f => f.Contents).OfType<TextContent>().ToArray();
        var value = string.Concat(parts.Select(p => p.Text));
        var line = value.Trim(' ');
        if (line.Length != 0)
        {
            // Only touch heavily padded Chinese prose with isolated space deltas.
            if (!value.EndsWith(new string(' ', 16), StringComparison.Ordinal) ||
                !Regex.IsMatch(line, @"^[\u4e00-\u9fff].*[。！？]$") ||
                parts.Count(p => p.Text == " ") < 8) return;
            line = Regex.Replace(line, @"(?<=[\u4e00-\u9fff，。：！？]) +(?=[\u4e00-\u9fff，。：！？])", "");
            line = Regex.Replace(line, @" +(?=[，。：！？])", "");
            // Recover split hexadecimal revision IDs only inside inline backticks.
            line = Regex.Replace(line, "\x60 *([a-fA-F0-9](?: *[a-fA-F0-9]){6,39}) *\x60",
                m => m.Value.Replace(" ", ""));
        }
        foreach (var part in parts) part.Text = "";
        if (parts.Length > 0) parts[0].Text = line;
    }
}
