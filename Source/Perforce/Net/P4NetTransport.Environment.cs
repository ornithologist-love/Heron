using Microsoft.Win32;
using Perforce.P4;
using System.Text;
using Microsoft.Extensions.Logging;
using File = System.IO.File;

namespace Heron.Perforce.Net;

public sealed partial class P4NetTransport
{
    private static readonly SemaphoreSlim EnvironmentRepairGate = new(1, 1);

    /// <summary>Shared by default-environment setup and sync admission; healthy sync environments are read-only.</summary>
    public async Task<string> RepairEnvironment(string user, string port, string client, string root,
        IReadOnlyList<string> directories, CancellationToken token, bool setDefault = true)
    {
        await EnvironmentRepairGate.WaitAsync(token).ConfigureAwait(false);
        try { return await RepairEnvironmentCore(user, port, client, root, directories, token, setDefault).ConfigureAwait(false); }
        finally { EnvironmentRepairGate.Release(); }
    }

    private async Task<string> RepairEnvironmentCore(string user, string port, string client, string root,
        IReadOnlyList<string> directories, CancellationToken token, bool setDefault)
    {
        foreach (var value in new[] { user, port, client })
            if (string.IsNullOrWhiteSpace(value) || value.IndexOfAny(['\r', '\n', '\0']) >= 0)
                throw new ArgumentException("P4 用户、服务器或工作区无效。");
        if (!Path.IsPathFullyQualified(root) || !Directory.Exists(root))
            throw new IOException("工作区根目录不存在，无法修正环境。");
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var targets = directories.Prepend(root).Where(Directory.Exists)
            .Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (targets.Any(path => !InsideRoot(path, root)))
            throw new IOException("环境修正目录必须位于所选工作区内。");

        var verificationTargets = (setDefault ? targets.Append(Environment.CurrentDirectory) : targets)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!setDefault)
        {
            using var current = new P4NetTransport();
            if (await current.EnvironmentMatches(verificationTargets, user, port, client, false, token).ConfigureAwait(false))
            {
                RefreshEnvironmentSessions(root, false);
                return $"P4 环境正常：{user}，{client}。";
            }
        }
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("环境自动修正仅支持 Windows。");

        var expected = new P4CallContext(client, root) { User = user, Port = port };
        using (var probe = new P4NetTransport())
        {
            var ticket = await probe.InspectTicket(expected, token).ConfigureAwait(false);
            if (!ticket.LoggedIn)
                throw new InvalidOperationException($"无法验证 {user} 在 {port} 的已有登录，未修改环境。请在 P4V 中确认该账号的登录状态。{ticket.Detail}");
            var facts = (await probe.GetServerFacts(expected, token).ConfigureAwait(false)).Require("验证 P4 身份");
            if (!facts.UserName.Equals(user, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("P4 返回的用户与待验证的 P4 连接用户不一致，未修改环境。");
            var spec = (await probe.ReadClientSpec(expected, client, token).ConfigureAwait(false)).Require("验证工作区根目录");
            var roots = spec.Fields.Where(pair => pair.Key == "Root" || pair.Key.StartsWith("AltRoots", StringComparison.Ordinal))
                .Select(pair => pair.Value).Where(Path.IsPathFullyQualified);
            if (!roots.Any(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).Equals(root, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("服务器上的工作区根目录与本地记录不一致，未修改环境。请刷新工作区列表。");
            (await probe.Where(expected, [$"//{client}/..."], token).ConfigureAwait(false)).Require("验证所选工作区映射");
        }

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["P4USER"] = user, ["P4PORT"] = port, ["P4CLIENT"] = client
        };
        // A workspace-local config overrides ancestors without editing another workspace's settings.
        var configName = P4Server.Get("P4CONFIG");
        var files = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(configName))
        {
            if (configName is "." or ".." || configName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || Path.GetFileName(configName) != configName)
                throw new IOException("P4CONFIG 不是普通文件名，无法安全自动修正；环境未修改。");
            files[Path.Combine(root, configName)] = null;
            foreach (var target in targets)
            for (var directory = new DirectoryInfo(target); directory != null && InsideRoot(directory.FullName, root); directory = directory.Parent)
            {
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("工作区路径包含目录链接，环境未修改。");
                var path = Path.Combine(directory.FullName, configName);
                if (File.Exists(path)) files[path] = null;
            }
            foreach (var path in files.Keys.ToArray())
            {
                if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("P4 配置是文件链接，环境未修改。");
                files[path] = File.Exists(path) ? File.ReadAllBytes(path) : null;
            }
        }

        // Sync does not change the user's default workspace/server. A local config is sufficient
        // when P4CONFIG is enabled; otherwise only the incorrect default user needs correcting.
        var globalValues = setDefault ? values : files.Count == 0
            ? new Dictionary<string, string> { ["P4USER"] = user }
            : new Dictionary<string, string>();
        using var registry = Registry.CurrentUser.OpenSubKey(@"Software\Perforce\Environment");
        var previous = globalValues.Keys.ToDictionary(key => key, key => (
            Registry: OperatingSystem.IsWindows() ? registry?.GetValue(key) as string : null,
            Process: Environment.GetEnvironmentVariable(key),
            User: Environment.GetEnvironmentVariable(key, EnvironmentVariableTarget.User)));
        var written = new List<string>();
        var backupFiles = new List<string>();
        var settingsChanged = false;
        var backupSuffix = ".heron-backup-" + Guid.NewGuid().ToString("N");
        try
        {
            token.ThrowIfCancellationRequested();
            foreach (var (path, original) in files)
            {
                // Preserve the original bytes, including encoding, for crash recovery;
                // removed again once the repair or rollback completes.
                if (original != null)
                {
                    var backup = path + backupSuffix;
                    File.WriteAllBytes(backup, original);
                    backupFiles.Add(backup);
                }
                using var reader = new StreamReader(new MemoryStream(original ?? []), new UTF8Encoding(false, true), true);
                var text = reader.ReadToEnd();
                var encoding = reader.CurrentEncoding;
                var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
                written.Add(path);
                File.WriteAllText(path, MergeConfigText(text, values, newline), encoding);
            }
            settingsChanged = true;
            foreach (var (key, value) in globalValues)
            {
                P4Server.Set(key, value);
                Environment.SetEnvironmentVariable(key, value, EnvironmentVariableTarget.User);
                Environment.SetEnvironmentVariable(key, value);
            }
            RefreshEnvironmentSessions(root, globalValues.Count > 0);
            using var verify = new P4NetTransport();
            if (!await verify.EnvironmentMatches(verificationTargets, user, port, client, setDefault, token).ConfigureAwait(false))
                throw new InvalidOperationException("修正后的用户、服务器、工作区或已有登录验证未通过。");
            DeleteBackups(backupFiles, rollbackErrors: null);
            return $"用户 {user}，工作区 {client}；环境和已有登录已验证。";
        }
        catch (Exception failure)
        {
            var rollbackErrors = new List<string>();
            foreach (var path in written)
            {
                try
                {
                    if (files[path] is { } original) File.WriteAllBytes(path, original);
                    else File.Delete(path);
                }
                catch (Exception ex) { rollbackErrors.Add(path + "：" + ex.Message); }
            }
            // The originals are already restored from memory; leftover backups are garbage.
            DeleteBackups(backupFiles, rollbackErrors);
            if (settingsChanged)
                foreach (var (key, old) in previous)
                {
                    try { P4Server.Set(key, old.Registry); }
                    catch (Exception ex) { rollbackErrors.Add(key + " 注册表：" + ex.Message); }
                    try { Environment.SetEnvironmentVariable(key, old.User, EnvironmentVariableTarget.User); }
                    catch (Exception ex) { rollbackErrors.Add(key + " 用户环境：" + ex.Message); }
                    try { Environment.SetEnvironmentVariable(key, old.Process); }
                    catch (Exception ex) { rollbackErrors.Add(key + " 进程环境：" + ex.Message); }
                }
            RefreshEnvironmentSessions(root, globalValues.Count > 0);
            var rollback = rollbackErrors.Count == 0 ? "原环境已恢复。" : "部分恢复失败：" + string.Join("；", rollbackErrors);
            if (failure is OperationCanceledException && rollbackErrors.Count == 0) throw;
            throw new InvalidOperationException($"环境修正未完成，{rollback} {failure.Message}", failure);
        }
    }

    private static bool InsideRoot(string path, string root) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    /// <summary>合并 P4CONFIG 文本：删除旧的同名键、结尾空行，追加目标键值；保留原换行风格。</summary>
    internal static string MergeConfigText(string text, IReadOnlyDictionary<string, string> values, string newline)
    {
        var lines = text.Split(["\r\n", "\n", "\r"], StringSplitOptions.None)
            .Where(line => !values.ContainsKey(line.Split('=', 2)[0].Trim())).ToList();
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        lines.AddRange(values.Select(pair => pair.Key + "=" + pair.Value));
        return string.Join(newline, lines) + newline;
    }

    /// <summary>删除修正过程中产生的备份文件；失败仅上报不抛出，避免掩盖原始异常。</summary>
    internal static void DeleteBackups(IReadOnlyList<string> backupFiles, List<string>? rollbackErrors)
    {
        foreach (var backup in backupFiles)
        {
            try { if (File.Exists(backup)) File.Delete(backup); }
            catch (Exception ex) { rollbackErrors?.Add(backup + " 备份清理：" + ex.Message); }
        }
    }

    private async Task<bool> EnvironmentMatches(IEnumerable<string> directories, string user, string port,
        string client, bool defaultClient, CancellationToken token)
    {
        foreach (var directory in directories)
        {
            token.ThrowIfCancellationRequested();
            // Read the locally selected endpoint rather than comparing with p4 info's canonical server address.
            P4Server.ConnectionInfoFromPath(directory, out var actualPort, out var actualUser, out _);
            if (!string.Equals(actualPort, port, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(actualUser, user, StringComparison.OrdinalIgnoreCase))
            {
                Logger.LogWarning(
                    "[P4] 环境身份不一致：directory={Directory} user={ActualUser} port={ActualPort} expected_user={User} expected_port={Port}",
                    directory, actualUser, actualPort, user, port);
                return false;
            }
            var context = new P4CallContext(defaultClient ? null : client, directory);
            var facts = await GetServerFacts(context, token).ConfigureAwait(false);
            if (!facts.Success || !facts.Value.UserName.Equals(user, StringComparison.OrdinalIgnoreCase)
                || !facts.Value.ClientName.Equals(client, StringComparison.OrdinalIgnoreCase)) return false;
            if (!(await InspectTicket(context, token).ConfigureAwait(false)).LoggedIn) return false;
            if (!(await Where(context, [$"//{client}/..."], token).ConfigureAwait(false)).Success) return false;
        }
        return true;
    }

    private void RefreshEnvironmentSessions(string root, bool all)
    {
        _sessions.Visit((context, session) =>
        {
            // Explicit identities may have been used from several roots. Invalidate them
            // conservatively; the next command retains its own explicit identity and cwd.
            if (all || (context.User != null && context.Port != null && !string.IsNullOrEmpty(context.Client))
                    || InsideRoot(context.WorkingDirectory, root))
                session.Invalidate();
        });
    }
}
