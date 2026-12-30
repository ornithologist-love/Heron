using System.Text;

// Optional checkout evidence; never infer a historical branch from chat text.
internal static class CheckoutBranch
{
    private const string RefPrefix = "ref: refs/heads/";

    public static string? Read(string workspace)
    {
        try
        {
            var headPath = ResolveHeadPath(workspace);
            if (headPath == null || !File.Exists(headPath)) return null;
            using var stream = new FileStream(headPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 4096) return null;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var line = reader.ReadLine()?.Trim();
            if (line == null || !line.StartsWith(RefPrefix, StringComparison.Ordinal)) return null;
            var branch = line[RefPrefix.Length..].Trim();
            return branch.Length is > 0 and <= 200 && !branch.Any(char.IsWhiteSpace) ? branch : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        { return null; }
    }

    private static string? ResolveHeadPath(string workspace)
    {
        var dotGit = Path.Combine(workspace, ".git");
        if (Directory.Exists(dotGit)) return Path.Combine(dotGit, "HEAD");
        if (!File.Exists(dotGit)) return null;
        using var stream = new FileStream(dotGit, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > 4096) return null;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var line = reader.ReadLine()?.Trim();
        const string gitDirPrefix = "gitdir:";
        if (line == null || !line.StartsWith(gitDirPrefix, StringComparison.OrdinalIgnoreCase)) return null;
        var target = line[gitDirPrefix.Length..].Trim();
        if (target.Length == 0) return null;
        var gitDir = Path.IsPathRooted(target) ? target : Path.GetFullPath(Path.Combine(workspace, target));
        return Path.Combine(gitDir, "HEAD");
    }
}
