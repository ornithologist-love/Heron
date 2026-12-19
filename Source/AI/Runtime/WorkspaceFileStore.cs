using Microsoft.Agents.AI;
#pragma warning disable MAAI001 // MAF file store extension API

// Route each call to an SDK store scoped to one approved directory. Never grant their common parent.
internal sealed class WorkspaceFileStore(string workspace, string[] members) : AgentFileStore
{
    private readonly FileSystemAgentFileStore _primary = new(workspace);
    private readonly FileSystemAgentFileStore[] _stores = members.Select(p => new FileSystemAgentFileStore(p)).ToArray();
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // The MAF provider validates relative paths before calling the store.
    internal static string Prefix(string root) => "@root-" + TurnStore.Hash(root)[..12];

    public static string Describe(string workspace, string[] members) =>
        "Workspace root: " + workspace + ". Use absolute paths in shell commands. For workspace file tools and apply_patch use these relative prefixes for additional directories:\n"
        + string.Join("\n", members.Select(p => Prefix(p) + "/ = " + p));

    private FileSystemAgentFileStore Route(ref string path)
    {
        if (string.IsNullOrEmpty(path) || !path.StartsWith("@root-", Comparison)) return _primary;
        var parts = path.Split(['/', '\\'], 2);
        for (var i = 0; i < members.Length; i++)
        {
            if (!parts[0].Equals(Prefix(members[i]), Comparison)) continue;
            path = parts.Length == 1 ? "" : parts[1];
            return _stores[i];
        }
        throw new UnauthorizedAccessException("Path is outside the workspace.");
    }

    public override Task WriteAsync(string path, string content, CancellationToken cancellationToken = default) =>
        Route(ref path).WriteAsync(path, content, cancellationToken);
    public override Task<string?> ReadAsync(string path, CancellationToken cancellationToken = default) =>
        Route(ref path).ReadAsync(path, cancellationToken);
    public override Task<bool> DeleteAsync(string path, CancellationToken cancellationToken = default) =>
        Route(ref path).DeleteAsync(path, cancellationToken);
    public override Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default) =>
        Route(ref path).FileExistsAsync(path, cancellationToken);
    public override Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) =>
        Route(ref path).CreateDirectoryAsync(path, cancellationToken);
    public override Task<IReadOnlyList<FileStoreEntry>> ListChildrenAsync(string? directory, CancellationToken cancellationToken = default)
    {
        var path = directory ?? "";
        return Route(ref path).ListChildrenAsync(path, cancellationToken);
    }
}
