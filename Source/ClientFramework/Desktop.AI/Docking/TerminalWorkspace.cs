namespace Heron.ClientFramework.AI;

internal static class TerminalWorkspace
{
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static bool Contains(string workspace, string directory)
    {
        if (string.IsNullOrWhiteSpace(workspace) || string.IsNullOrWhiteSpace(directory)) return false;
        try
        {
            var root = Normalize(workspace);
            var path = Normalize(directory);
            return path.Equals(root, Comparison) ||
                path.StartsWith(root + Path.DirectorySeparatorChar, Comparison);
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static string? Resolve(string? saved, string? workspace)
    {
        if (Existing(workspace) is { } root)
        {
            if (Existing(saved) is { } current && Contains(root, current)) return current;
            return root;
        }
        return Existing(saved);
    }

    public static bool Same(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        try { return Normalize(left).Equals(Normalize(right), Comparison); }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? Existing(string? path) =>
        path is { Length: > 0 } && Directory.Exists(path) ? Normalize(path) : null;

    private static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
