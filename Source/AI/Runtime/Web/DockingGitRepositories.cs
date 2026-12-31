using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

internal static partial class DockingGit
{
    private static readonly Regex UnsafeConfig = new(
        @"^(?:include(?:if)?\.|core\.(?:worktree|alternaterefscommand)|filter\.|extensions\.worktreeconfig)",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static async Task<string> VerifyRoot(string root, bool writable, CancellationToken token)
    {
        var metadata = WorkspaceFiles.Resolve(root, ".git");
        if (!Directory.Exists(metadata)) throw new UnauthorizedAccessException();
        VerifyRepository(metadata, writable);
        var local = await Git(root, token, "config", "--local", "--no-includes", "--name-only", "--list");
        if (UnsafeConfig.IsMatch(local)) throw new UnauthorizedAccessException();
        return local;
    }

    private sealed record Repository(string Root, string Metadata);

    private static async Task<object> Repositories(string workspace, CancellationToken token)
    {
        var repositories = new List<object> { new { path = ".", name = Path.GetFileName(workspace) } };
        await foreach (var child in Submodules(workspace, null, token))
        {
            var path = Path.GetRelativePath(workspace, child.Root).Replace('\\', '/');
            repositories.Add(new { path, name = path });
        }
        return new { repositories };
    }

    // Revalidate every hop for each read. A previously listed checkout can
    // have been deinitialized or retargeted in the meantime.
    private static async Task ResolveSubmodule(string workspace, string root, CancellationToken token)
    {
        await VerifyRoot(workspace, false, token);
        await foreach (var child in Submodules(workspace, root, token))
            if (Path.GetRelativePath(child.Root, root) == ".") return;
        throw new UnauthorizedAccessException();
    }

    private static async IAsyncEnumerable<Repository> Submodules(string workspace, string? target,
        [EnumeratorCancellation] CancellationToken token)
    {
        var pending = new Queue<Repository>();
        pending.Enqueue(new(workspace, Path.Join(workspace, ".git")));
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        while (pending.TryDequeue(out var parent))
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(Path.Join(parent.Root, ".gitmodules"))) continue;
            string modules;
            try
            {
                var file = WorkspaceFiles.Resolve(parent.Root, ".gitmodules");
                using var handle = WorkspaceFiles.OpenRegularFile(file);
                modules = await Git(parent.Root, token, "config", "--file", file, "--no-includes", "-z", "--list");
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
            { continue; }
            foreach (var item in modules.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                token.ThrowIfCancellationRequested();
                if (item.Split('\n', 2) is not [var key, var path] || !key.StartsWith("submodule.", StringComparison.Ordinal) ||
                    !key.EndsWith(".path", StringComparison.Ordinal) || key.Length <= 15) continue;
                Repository child;
                try
                {
                    var root = WorkspaceFiles.Resolve(parent.Root, path);
                    DockingFiles.CheckDestination(parent.Root, root);
                    if (root == parent.Root || !Path.Exists(Path.Join(root, ".git")) || seen.Contains(root)) continue;
                    if (target != null && Path.GetRelativePath(root, target).Split(Path.DirectorySeparatorChar)[0] == "..") continue;
                    child = await VerifySubmodule(parent, key[10..^5], root, token);
                }
                catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
                { continue; }
                seen.Add(child.Root);
                yield return child;
                pending.Enqueue(child);
            }
        }
    }

    private static async Task<Repository> VerifySubmodule(Repository parent, string name, string root, CancellationToken token)
    {
        var path = Path.GetRelativePath(parent.Root, root).Replace('\\', '/');
        var index = await Git(parent.Root, token, "ls-files", "--stage", "-z", "--", path);
        if (!index.StartsWith("160000 ", StringComparison.Ordinal) || !index.EndsWith(" 0\t" + path + "\0", StringComparison.Ordinal))
            throw new UnauthorizedAccessException();

        var marker = WorkspaceFiles.Resolve(root, ".git");
        if (Directory.Exists(marker))
        {
            await VerifyRoot(root, false, token);
            return new(root, marker);
        }

        // Resolve the expected metadata from the parent, never from a
        // checkout-supplied pointer. Custom module names may contain slashes.
        var modules = WorkspaceFiles.Resolve(parent.Metadata, "modules");
        var metadata = WorkspaceFiles.Resolve(modules, name);
        if (metadata == modules) throw new UnauthorizedAccessException();
        using var handle = WorkspaceFiles.OpenRegularFile(marker);
        if (RandomAccess.GetLength(handle) > 8192) throw new UnauthorizedAccessException();
        using var reader = new StreamReader(new FileStream(handle, FileAccess.Read), new UTF8Encoding(false, true), false);
        var pointer = (await reader.ReadToEndAsync(token)).TrimEnd('\r', '\n');
        if (!pointer.StartsWith("gitdir: ", StringComparison.Ordinal) || !PointsTo(root, pointer[8..], metadata))
            throw new UnauthorizedAccessException();

        VerifyRepository(metadata, false);
        // Parse the config from the verified parent before running Git in
        // this checkout. Only the matching reverse link is allowed.
        var config = await Git(parent.Root, token, "config", "--file", Path.Join(metadata, "config"), "--no-includes", "-z", "--list");
        var linked = false;
        foreach (var item in config.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = item.Split('\n', 2);
            if (pair[0].Equals("core.worktree", StringComparison.OrdinalIgnoreCase))
            {
                if (linked || pair.Length != 2 || !PointsTo(metadata, pair[1], root)) throw new UnauthorizedAccessException();
                linked = true;
            }
            else if (UnsafeConfig.IsMatch(pair[0])) throw new UnauthorizedAccessException();
        }
        if (!linked) throw new UnauthorizedAccessException();
        return new(root, metadata);
    }

    private static bool PointsTo(string from, string value, string expected)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var pointer = OperatingSystem.IsWindows() ? value.Replace('/', '\\') : value;
        return pointer.Equals(expected, comparison) || pointer.Equals(Path.GetRelativePath(from, expected), comparison);
    }
}
