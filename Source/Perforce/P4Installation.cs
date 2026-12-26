using Microsoft.Extensions.Logging;

namespace Heron.Perforce;

public sealed record P4SavedConnectionRemoval(int RemovedCount, string BackupPath);

public static class P4Installation
{
    public static IReadOnlyList<(string Port, string User)> ReadSavedConnections() => ReadSavedConnections(out _);

    public static IReadOnlyList<(string Port, string User)> ReadSavedConnections(out string error)
    {
        error = "";
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".p4qt", "connectionmap.xml");
        if (!File.Exists(path)) return [];
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var document = System.Xml.Linq.XDocument.Load(file);
            return document.Descendants().Where(node => node.Element("P4Port") != null && node.Element("User") != null)
                .Select(node => (Port: node.Element("P4Port")!.Value.Trim(), User: node.Element("User")!.Value.Trim()))
                .Where(connection => connection.Port.Length > 0 && connection.User.Length > 0)
                .DistinctBy(connection => (connection.Port.ToUpperInvariant(), connection.User.ToUpperInvariant())).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            P4Logging.CreateLogger("Heron.Perforce.P4Installation").LogWarning(ex, "[P4] 无法读取 P4V 已保存连接");
            error = ex.Message;
            return [];
        }
    }

    /// <summary>Remove only the selected local P4V connection; preserve the original file as a backup.</summary>
    public static P4SavedConnectionRemoval RemoveSavedConnection(string port, string user)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(port);
        ArgumentException.ThrowIfNullOrWhiteSpace(user);
        RequireP4VClosed();
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".p4qt", "connectionmap.xml");
        if (!File.Exists(path)) return new(0, "");
        // Cooperating Client instances cannot overwrite one another's edits.
        using var editLock = new FileStream(path + ".heron.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        // Permit the atomic replacement, but refuse competing writes to the original.
        using var original = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var document = System.Xml.Linq.XDocument.Load(original, System.Xml.Linq.LoadOptions.PreserveWhitespace);
        var matches = document.Descendants("ConnectionMap")
            .Where(node => node.Parent?.Name == "ConnectionMapList"
                && string.Equals(node.Element("P4Port")?.Value.Trim(), port, StringComparison.OrdinalIgnoreCase)
                && string.Equals(node.Element("User")?.Value.Trim(), user, StringComparison.Ordinal)).ToArray();
        if (matches.Length == 0) return new(0, "");
        foreach (var match in matches) match.Remove();
        var id = Guid.NewGuid().ToString("N");
        var temporary = path + ".heron-" + id + ".tmp";
        var backup = path + ".backup-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + id;
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                document.Save(output, System.Xml.Linq.SaveOptions.DisableFormatting);
                output.Flush(true);
            }
            RequireP4VClosed();
            File.Replace(temporary, path, backup);
            return new(matches.Length, backup);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { P4Logging.CreateLogger("Heron.Perforce.P4Installation").LogWarning(ex, "[P4] 清理保存连接临时文件失败"); }
        }
    }

    private static void RequireP4VClosed()
    {
        var processes = System.Diagnostics.Process.GetProcessesByName("p4v");
        try
        {
            if (processes.Any(process => !process.HasExited))
                throw new InvalidOperationException("请先关闭 P4V，再删除保存记录，避免 P4V 将旧记录写回。");
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    public static string ResolveCli() => InstalledToolLocator.Resolve("p4", "Perforce");
    public static string ResolveP4V() => InstalledToolLocator.Resolve("p4v", "Perforce");
    public static IReadOnlyDictionary<string, string> ReadUpdatedEnvironment() => InstalledToolLocator.ReadUpdatedEnvironment(
        ["P4PORT", "P4USER", "P4CLIENT", "P4CONFIG", "P4TICKETS", "P4TRUST", "P4CHARSET", "P4HOST"]);
}

/// <summary>
///     P4 专用执行入口，把“绝不进入交互提示”的约定固化在 P4 业务侧，通用 ProcessRunner 保持不动：
///     1. 除调用方显式提供的输入外，stdin 一律重定向并立即关闭，让登录/信任/交互式 resolve
///        这类意外提示以 EOF 立即失败，而不是永久等待；
///     2. 幂等的 sync 命令自动注入 -rN 与 -vnet.maxwait，让断连后的客户端像 P4V 一样自动重连
///        继续（可在属性上调整或置 0 关闭）。
/// </summary>
public sealed class P4ProcessRunner : IProcessRunner
{
    private readonly IProcessRunner _inner = new DefaultProcessRunner(OwnedProcessDomains.P4);

    /// <summary>sync 自动重连次数（全局选项 -rN）；0 表示不注入。</summary>
    public int SyncRetryCount { get; init; } = 3;

    /// <summary>sync 单次网络读写超时秒数（全局选项 -vnet.maxwait=N）；0 表示不注入。</summary>
    public int SyncNetworkTimeoutSeconds { get; init; } = 60;

    public Task<ProcessResult> RunAsync(string executable, IReadOnlyList<string> arguments,
        string workingDirectory, IReadOnlyDictionary<string, string>? environment = null,
        string? standardInput = null, Action<string, string>? output = null,
        CancellationToken cancellationToken = default, ProcessOutputCapture? capture = null)
    {
        if (executable is not ("p4" or "p4.exe"))
            return _inner.RunAsync(executable, arguments, workingDirectory, environment, standardInput, output, cancellationToken, capture);
        var resolved = P4Installation.ResolveCli();
        var updated = new Dictionary<string, string>(P4Installation.ReadUpdatedEnvironment(), StringComparer.OrdinalIgnoreCase);
        if (environment != null) foreach (var pair in environment) updated[pair.Key] = pair.Value;
        var hardened = P4ArgumentPolicy.ApplySyncResilience(arguments, SyncRetryCount, SyncNetworkTimeoutSeconds);
        return _inner.RunAsync(resolved, hardened, workingDirectory, updated, standardInput ?? string.Empty, output, cancellationToken, capture);
    }
}

/// <summary>
///     p4 参数策略：识别全局选项之后的子命令名，并只为幂等 sync 命令补充断连重连选项。
///     “读 stdin 的 spec 命令（change -i 等）绝不加 -r”是官方明确约束（见 p4 sync 帮助的网络重试说明）。
/// </summary>
internal static class P4ArgumentPolicy
{
    private static readonly HashSet<string> ValueTakingGlobals = new(StringComparer.Ordinal)
        { "-c", "-C", "-u", "-p", "-H", "-Q", "-x", "-v" };

    private static readonly HashSet<string> ResilientCommands = new(StringComparer.Ordinal) { "sync" };

    /// <summary>返回全局选项之后的第一个非选项 token（即 p4 子命令名）；无法判定时返回 null。</summary>
    public static string? CommandName(IReadOnlyList<string> arguments)
    {
        for (var index = 0; index < arguments.Count; index++)
        {
            var token = arguments[index];
            if (token.StartsWith("-", StringComparison.Ordinal))
            {
                if (ValueTakingGlobals.Contains(token) && index + 1 < arguments.Count) index++;
                continue;
            }
            return token;
        }
        return null;
    }

    public static IReadOnlyList<string> ApplySyncResilience(IReadOnlyList<string> arguments, int retryCount, int networkTimeoutSeconds)
    {
        if (retryCount <= 0 && networkTimeoutSeconds <= 0) return arguments;
        var command = CommandName(arguments);
        if (command is null || !ResilientCommands.Contains(command)) return arguments;
        var injected = new List<string>();
        if (retryCount > 0 && !arguments.Any(HasRetryOption)) injected.Add($"-r{retryCount}");
        if (networkTimeoutSeconds > 0 && !arguments.Any(HasNetworkTimeoutOption)) injected.Add($"-vnet.maxwait={networkTimeoutSeconds}");
        if (injected.Count == 0) return arguments;
        return injected.Concat(arguments).ToArray();
    }

    private static bool HasRetryOption(string token) =>
        token.Equals("-r", StringComparison.Ordinal) ||
        (token.Length > 2 && token[0] == '-' && token[1] == 'r' && char.IsDigit(token[2]));

    private static bool HasNetworkTimeoutOption(string token) =>
        token.Contains("net.maxwait", StringComparison.OrdinalIgnoreCase);
}
