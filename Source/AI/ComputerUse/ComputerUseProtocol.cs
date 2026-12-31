using System.Text;
using System.Text.Json;

namespace Heron.AI.ComputerUse;

public sealed record UiRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Math.Max(0, Right - Left);
    public int Height => Math.Max(0, Bottom - Top);
    public bool IsEmpty => Width <= 0 || Height <= 0;
    public (int X, int Y) Center => (Left + Width / 2, Top + Height / 2);
}

public sealed record UiNode(
    int Index,
    int Depth,
    string ControlType,
    string Name,
    string? Value,
    bool IsEnabled,
    bool IsFocused,
    bool IsOffscreen,
    UiRect Bounds,
    IReadOnlyList<string> Patterns,
    int ParentIndex = -1,
    int TruncatedChildren = 0);

public sealed record UiTreeResult(
    string TreeText,
    bool IsDiff,
    int ElementCount,
    bool Truncated,
    int? FocusedIndex,
    string Signature);

public sealed record WindowSummary(
    long Hwnd,
    int Pid,
    string ProcessName,
    string Title,
    string ClassName,
    UiRect Bounds,
    int Dpi,
    bool IsMinimized,
    bool IsForeground,
    bool IsGame);

public sealed class ComputerUseException : Exception
{
    public string Code { get; }
    public object? Details { get; }

    public ComputerUseException(string code, string message, object? details = null) : base(message)
    {
        Code = code;
        Details = details;
    }
}

public static class ShortcutGuard
{
    public static void Validate(string? modifiers, string key, bool allowSystemShortcut)
    {
        if (allowSystemShortcut) return;
        var normKey = NormalizeKeyName(key);
        var mods = ParseModifiers(modifiers);

        if (mods.Alt && normKey == "F4")
            throw new ComputerUseException("system_shortcut_blocked",
                "Alt+F4 blocked because it closes the target window or system dialog. Use the semantic Close button, or pass allow_system_shortcut=true if explicitly requested by the user.");

        if (mods.Win && normKey is "L" or "R" or "X" or "D")
            throw new ComputerUseException("system_shortcut_blocked",
                $"Blocked system shortcut Win+{normKey} (affects the desktop session or locks the screen). To proceed, obtain user confirmation and pass allow_system_shortcut=true.");

        if (mods.Ctrl && mods.Alt && normKey is "DELETE" or "DEL")
            throw new ComputerUseException("system_shortcut_blocked",
                "System security shortcut Ctrl+Alt+Delete blocked.");

        if (mods.Ctrl && mods.Shift && normKey is "ESC" or "ESCAPE")
            throw new ComputerUseException("system_shortcut_blocked",
                "System shortcut Ctrl+Shift+Esc (Task Manager) blocked.");

        if (mods.Alt && normKey is "TAB")
            throw new ComputerUseException("system_shortcut_blocked",
                "Alt+Tab blocked. Use the explicit focus operation to switch windows.");
    }

    public static (bool Ctrl, bool Alt, bool Shift, bool Win) ParseModifiers(string? modifiers)
    {
        if (string.IsNullOrWhiteSpace(modifiers)) return default;
        bool ctrl = false, alt = false, shift = false, win = false;
        foreach (var raw in modifiers.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToUpperInvariant())
            {
                case "CTRL":
                case "CONTROL":
                case "CMDORCTRL":
                case "COMMANDORCONTROL":
                    ctrl = true;
                    break;
                case "ALT":
                case "OPTION":
                    alt = true;
                    break;
                case "SHIFT":
                    shift = true;
                    break;
                case "WIN":
                case "META":
                case "SUPER":
                case "CMD":
                case "COMMAND":
                    win = true;
                    break;
                default:
                    throw new ComputerUseException("invalid_argument", $"Unknown modifier key: {raw}");
            }
        }
        return (ctrl, alt, shift, win);
    }

    public static (string? Modifiers, string Key) SplitChord(string chord)
    {
        if (string.IsNullOrWhiteSpace(chord))
            throw new ComputerUseException("invalid_argument", "Shortcut cannot be empty.");
        var parts = chord.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            throw new ComputerUseException("invalid_argument", "Shortcut cannot be empty.");
        if (parts.Length == 1)
            return (null, parts[0]);
        return (string.Join('+', parts[..^1]), parts[^1]);
    }

    public static string NormalizeKeyName(string key) => key.Trim().ToUpperInvariant() switch
    {
        "ENTER" => "RETURN",
        "ESC" => "ESCAPE",
        "DEL" => "DELETE",
        "BS" => "BACKSPACE",
        "SPACEBAR" => "SPACE",
        var other => other
    };
}

public static class CoordinateMapper
{
    public static (int ScreenX, int ScreenY) FromImage(UiRect bounds, double x, double y, int width, int height)
    {
        if (width <= 0 || height <= 0 || !double.IsFinite(x) || !double.IsFinite(y) ||
            x < 0 || y < 0 || x >= width || y >= height)
            throw new ComputerUseException("invalid_argument", $"Coordinates are outside the screenshot bounds ({width}×{height}).");
        return ToScreenPoint(bounds, x / width * bounds.Width, y / height * bounds.Height);
    }

    public static (int ScreenX, int ScreenY) ToScreenPoint(UiRect windowBounds, double localX, double localY, double screenshotScale = 1.0)
    {
        if (windowBounds.IsEmpty)
            throw new ComputerUseException("window_stale", "The target window has invalid dimensions or is hidden.");
        if (screenshotScale <= 0 || double.IsNaN(screenshotScale) || double.IsInfinity(screenshotScale))
            throw new ComputerUseException("invalid_argument", "screenshot_scale must be positive.");

        var logicalX = localX / screenshotScale;
        var logicalY = localY / screenshotScale;
        if (!double.IsFinite(logicalX) || !double.IsFinite(logicalY) || logicalX < 0 || logicalY < 0 || logicalX >= windowBounds.Width || logicalY >= windowBounds.Height)
            throw new ComputerUseException("invalid_argument",
                $"Window-local coordinates ({logicalX:0.#}, {logicalY:0.#}) are outside the target window bounds ({windowBounds.Width}x{windowBounds.Height}).");

        var sx = windowBounds.Left + Math.Min(windowBounds.Width - 1, (int)Math.Round(logicalX));
        var sy = windowBounds.Top + Math.Min(windowBounds.Height - 1, (int)Math.Round(logicalY));
        return (sx, sy);
    }
}

public static class AccessibilityTreeFormatter
{
    public static string FormatNodeLine(UiNode node, UiRect? windowBounds = null)
    {
        var sb = new StringBuilder();
        sb.Append(' ', Math.Max(0, node.Depth) * 2);
        sb.Append('[').Append(node.Index).Append("] ").Append(node.ControlType);
        if (!string.IsNullOrWhiteSpace(node.Name))
            sb.Append(" \"").Append(Sanitize(node.Name, 96)).Append('"');
        if (!string.IsNullOrEmpty(node.Value))
            sb.Append(" val=\"").Append(Sanitize(node.Value, 96)).Append('"');

        var flags = new List<string>();
        if (!node.IsEnabled) flags.Add("disabled");
        if (node.IsFocused) flags.Add("focused");
        if (node.IsOffscreen) flags.Add("offscreen");
        foreach (var p in node.Patterns) flags.Add(p);
        if (flags.Count > 0)
            sb.Append(" (").Append(string.Join(", ", flags)).Append(')');

        if (!node.Bounds.IsEmpty)
        {
            var lx = windowBounds is null ? node.Bounds.Left : node.Bounds.Left - windowBounds.Left;
            var ly = windowBounds is null ? node.Bounds.Top : node.Bounds.Top - windowBounds.Top;
            sb.Append($" @({lx},{ly},{node.Bounds.Width}x{node.Bounds.Height})");
        }
        return sb.ToString();
    }

    public static UiTreeResult Format(
        IReadOnlyList<UiNode> nodes,
        UiRect? windowBounds,
        IReadOnlyList<UiNode>? previousNodes = null,
        string? query = null,
        int? maxElements = null,
        bool fullTree = false,
        bool truncatedBySnapshot = false)
    {
        var focusedIndex = nodes.FirstOrDefault(n => n.IsFocused)?.Index;
        var signature = ComputeSignature(nodes);

        // Filtered query mode: keep only matching lines plus their ancestor chain.
        if (!string.IsNullOrWhiteSpace(query))
        {
            var byIndex = nodes.ToDictionary(n => n.Index);
            var keep = new HashSet<int>();
            foreach (var node in nodes)
            {
                var line = FormatNodeLine(node, windowBounds);
                if (!line.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                var cur = node;
                while (cur is not null && keep.Add(cur.Index))
                    cur = cur.ParentIndex >= 0 && byIndex.TryGetValue(cur.ParentIndex, out var p) ? p : null;
            }
            var filtered = nodes.Where(n => keep.Contains(n.Index)).ToArray();
            return BuildFull(filtered, windowBounds, maxElements, truncatedBySnapshot, focusedIndex, signature);
        }

        // Incremental diff mode when previous snapshot exists and caller didn't force full tree.
        if (!fullTree && previousNodes is not null && previousNodes.Count > 0)
        {
            if (TryBuildDiff(previousNodes, nodes, windowBounds, focusedIndex, signature, out var diffResult))
                return diffResult;
        }

        return BuildFull(nodes, windowBounds, maxElements, truncatedBySnapshot, focusedIndex, signature);
    }

    private static UiTreeResult BuildFull(
        IReadOnlyList<UiNode> nodes,
        UiRect? windowBounds,
        int? maxElements,
        bool truncatedBySnapshot,
        int? focusedIndex,
        string signature)
    {
        var limit = maxElements is > 0 ? maxElements.Value : int.MaxValue;
        var sb = new StringBuilder();
        var emitted = 0;
        var truncated = truncatedBySnapshot;

        for (var i = 0; i < nodes.Count; i++)
        {
            if (emitted >= limit)
            {
                truncated = true;
                sb.AppendLine($"... {nodes.Count - i} more not shown (max_elements limit)");
                break;
            }
            var node = nodes[i];
            sb.AppendLine(FormatNodeLine(node, windowBounds));
            emitted++;
            if (node.TruncatedChildren > 0)
            {
                truncated = true;
                sb.Append(' ', (node.Depth + 1) * 2)
                  .AppendLine($"... {node.TruncatedChildren} more not shown (snapshot limit)");
            }
        }

        return new UiTreeResult(
            sb.ToString().TrimEnd(),
            IsDiff: false,
            ElementCount: nodes.Count,
            Truncated: truncated,
            FocusedIndex: focusedIndex,
            Signature: signature);
    }

    private static bool TryBuildDiff(
        IReadOnlyList<UiNode> previous,
        IReadOnlyList<UiNode> current,
        UiRect? windowBounds,
        int? focusedIndex,
        string signature,
        out UiTreeResult result)
    {
        result = null!;
        var prevByIndex = previous.ToDictionary(n => n.Index);
        var currByIndex = current.ToDictionary(n => n.Index);

        // Additions or parent/structure changes fall back to full tree so control locations stay unambiguous.
        foreach (var node in current)
        {
            if (!prevByIndex.TryGetValue(node.Index, out var old))
                return false;
            if (old.ParentIndex != node.ParentIndex || old.ControlType != node.ControlType)
                return false;
        }

        var changed = new List<string>();
        foreach (var node in current)
        {
            var old = prevByIndex[node.Index];
            var oldLine = FormatNodeLine(old, windowBounds);
            var newLine = FormatNodeLine(node, windowBounds);
            if (!string.Equals(oldLine, newLine, StringComparison.Ordinal))
                changed.Add("~ " + newLine.TrimStart());
        }

        var removed = previous.Where(p => !currByIndex.ContainsKey(p.Index)).Select(p => p.Index).OrderBy(x => x).ToArray();
        // If diff is huge relative to tree size, full tree is clearer.
        if (changed.Count > Math.Max(20, current.Count / 2))
            return false;

        var sb = new StringBuilder();
        if (changed.Count == 0 && removed.Length == 0)
        {
            sb.AppendLine("No change in the accessibility tree");
        }
        else
        {
            foreach (var line in changed) sb.AppendLine(line);
            if (removed.Length > 0)
                sb.AppendLine("- " + FormatRanges(removed));
        }

        if (focusedIndex is { } fi && currByIndex.TryGetValue(fi, out var focusedNode))
            sb.AppendLine("focused: " + FormatNodeLine(focusedNode, windowBounds).TrimStart());

        result = new UiTreeResult(
            sb.ToString().TrimEnd(),
            IsDiff: true,
            ElementCount: current.Count,
            Truncated: false,
            FocusedIndex: focusedIndex,
            Signature: signature);
        return true;
    }

    internal static string FormatRanges(IReadOnlyList<int> sorted)
    {
        if (sorted.Count == 0) return "";
        var parts = new List<string>();
        var start = sorted[0];
        var prev = sorted[0];
        for (var i = 1; i < sorted.Count; i++)
        {
            if (sorted[i] == prev + 1) { prev = sorted[i]; continue; }
            parts.Add(start == prev ? $"{start}" : $"{start}..{prev}");
            start = prev = sorted[i];
        }
        parts.Add(start == prev ? $"{start}" : $"{start}..{prev}");
        return string.Join(", ", parts);
    }

    internal static string ComputeSignature(IReadOnlyList<UiNode> nodes)
    {
        var sb = new StringBuilder(nodes.Count * 24);
        foreach (var n in nodes)
            sb.Append(n.Index).Append('|').Append(n.ControlType).Append('|').Append(n.Name).Append('|')
              .Append(n.Value).Append('|').Append(n.IsEnabled).Append('|').Append(n.IsFocused).Append('\n');
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..16];
    }

    private static string Sanitize(string input, int maxLen)
    {
        var cleaned = input.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();
        return cleaned.Length > maxLen ? cleaned[..maxLen] + "…" : cleaned;
    }
}

public static class ActionVerifier
{
    public static (string Status, string? Detail) VerifyTextWrite(string? expected, string? readback)
    {
        if (readback is null)
            return ("unverified", "accessibility action unasserted");
        if (string.Equals(readback, expected ?? "", StringComparison.Ordinal))
            return ("verified", null);
        return ("unverified", "text mismatch");
    }

    public static (string Status, string? Detail) VerifyTextInsertion(string inserted, string? before, string? after)
    {
        if (after is null)
            return ("unverified", "accessibility action unasserted");
        if (after.Contains(inserted, StringComparison.Ordinal) && (before is null || after != before))
            return ("verified", null);
        return ("unverified", "text mismatch");
    }

    public static (string Status, string? Detail) VerifyTreeChange(string? beforeSig, string? afterSig, bool isSyntheticInput)
    {
        if (isSyntheticInput)
            return ("unverified", "synthetic input");
        if (beforeSig is null || afterSig is null)
            return ("unverified", "accessibility action unasserted");
        return string.Equals(beforeSig, afterSig, StringComparison.Ordinal)
            ? ("unverified", "suspected noop")
            : ("verified", null);
    }

    public static void RequireForeground(bool allowForeground, string reason)
    {
        if (!allowForeground)
            throw new ComputerUseException("background_unavailable",
                $"{reason} requires the target window to be in the foreground and takes over keyboard and mouse focus. Execution denied. No input was sent. Prefer background actions (set_value / click(element_index) / secondary_action), or pass allow_foreground=true after user confirmation.");
    }
}
