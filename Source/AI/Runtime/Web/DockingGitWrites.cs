using System.Text.RegularExpressions;

internal static partial class DockingGit
{
    public static bool IsMutation(string method) => method is "git.stage" or "git.unstage" or "git.commit" or
        "git.checkout" or "git.discard" or "git.revert" or "git.cherry-pick" or "git.pull" or "git.push";

    // Only ordinary, self-contained repositories. No gitdir indirection,
    // shared object directories, or reparse points in writable metadata.
    private static void VerifyRepository(string root, bool writable)
    {
        var metadata = WorkspaceFiles.Resolve(root, ".git");
        foreach (var name in new[] { "HEAD", "config" })
            using (WorkspaceFiles.OpenRegularFile(WorkspaceFiles.Resolve(metadata, name))) { }
        foreach (var name in new[] { "objects", "refs" })
            if (!Directory.Exists(WorkspaceFiles.Resolve(metadata, name))) throw new UnauthorizedAccessException();
        foreach (var name in new[] { "commondir", "objects/info/alternates", "objects/info/http-alternates",
            "config.worktree" })
            if (Path.Exists(Path.Join(metadata, name))) throw new InvalidOperationException("工作台不支持外部仓库元数据。");
        if (!writable) return;
        foreach (var name in new[] { "MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "rebase-merge", "rebase-apply", "sequencer" })
            if (Path.Exists(Path.Join(metadata, name))) throw new InvalidOperationException("仓库有未完成的 Git 操作。");

        var pending = new Stack<string>();
        pending.Push(metadata);
        while (pending.TryPop(out var folder))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(folder))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    throw new UnauthorizedAccessException();
                if ((attributes & FileAttributes.Directory) == 0)
                {
                    // Logs and commit message files can be opened in place.
                    // Reject hard links as well as reparse points before Git writes.
                    using var handle = WorkspaceFiles.OpenRegularFile(path);
                    continue;
                }
                var relative = Path.GetRelativePath(metadata, path).Replace('\\', '/');
                if (relative is "objects" or "objects/info" or "refs" or "logs" or "info" ||
                    relative.StartsWith("refs/") || relative.StartsWith("logs/")) pending.Push(path);
            }
        }
    }

    // Git can run commands from local config (filters, helpers, drivers).
    // Permit ordinary repository and tracking keys only, in addition to
    // clearing the system/global configuration and disabling hooks in Git().
    private static readonly Regex AllowedKey = new(
        @"\A(?:core\.(?:repositoryformatversion|filemode|bare|logallrefupdates|symlinks|ignorecase|autocrlf|eol|safecrlf|precomposeunicode|longpaths|quotepath|protectntfs|protecthfs|untrackedcache|fsmonitor|hookspath)|" +
        @"user\.(?:name|email|signingkey)|commit\.gpgsign|extensions\.objectformat|remote\.[\w.-]+\.(?:url|fetch|pushurl|tagopt)|" +
        @"branch\..+\.(?:remote|merge|rebase|pushremote|vscode-merge-base)|submodule\..+\.(?:url|active)|pull\.(?:rebase|ff)|push\.default)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static async Task<object> Edit(string root, string method, Docking.Request input, string local,
        Action authorize, CancellationToken token)
    {
        if (local.Split('\n', StringSplitOptions.RemoveEmptyEntries).Any(key => !AllowedKey.IsMatch(key)))
            throw new InvalidOperationException("仓库含有未获工作台允许的 Git 配置。");
        var actual = (await Git(root, token, "rev-parse", "--show-toplevel")).TrimEnd('\r', '\n');
        if (Path.GetRelativePath(root, actual) != ".") throw new UnauthorizedAccessException();

        string[] args;
        switch (method)
        {
            case "git.stage":
            case "git.unstage":
            {
                var path = input.Path == null ? "." : RelativePath(root, input.FilePath);
                if (method == "git.stage")
                {
                    // Match the same literal selection as add, including an
                    // untracked directory. Do not index links to external data.
                    var files = await Git(root, token, "ls-files", "-z", "--modified", "--others", "--exclude-standard", "--", path);
                    foreach (var file in files.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var relative = RelativePath(root, file);
                        if (Directory.Exists(Path.Join(root, relative)) && Path.Exists(Path.Join(root, relative, ".git")))
                            throw new InvalidOperationException("请单独处理嵌套仓库或子模块。");
                        if (File.Exists(Path.Join(root, relative)))
                            using (WorkspaceFiles.OpenRegularFile(WorkspaceFiles.Resolve(root, relative))) { }
                    }
                    args = ["add", "-A", "--", path];
                }
                else args = ["reset", "-q", "--", path];
                break;
            }
            case "git.commit":
                if (input.Message is not { Length: > 0 and <= 8192 } message ||
                    string.IsNullOrWhiteSpace(message) || message.Contains('\0')) throw new ArgumentException("请填写有效提交消息。");
                args = ["commit", "--no-gpg-sign", "-m", message];
                break;
            case "git.checkout":
                if (input.Branch is not { Length: > 0 and <= 512 } branch || branch.StartsWith('-') ||
                    !(await Git(root, token, "for-each-ref", "--format=%(refname:strip=2)", "refs/heads")).Split('\n').Contains(branch))
                    throw new ArgumentException("请选择已有本地分支。");
                args = ["switch", "--no-guess", "--no-recurse-submodules", branch];
                break;
            case "git.discard":
            {
                var path = RelativePath(root, input.FilePath);
                if (Directory.Exists(Path.Join(root, path)) ||
                    await Git(root, token, "ls-files", "-z", "--", path) != path + "\0")
                    throw new ArgumentException("只能放弃单个已跟踪文件的未暂存修改。");
                args = ["restore", "--worktree", "--", path];
                break;
            }
            case "git.revert":
            case "git.cherry-pick":
                if (input.Hash == null || !Regex.IsMatch(input.Hash, @"\A(?:[0-9a-f]{40}|[0-9a-f]{64})\z"))
                    throw new ArgumentException("请选择有效提交。");
                args = [method == "git.revert" ? "revert" : "cherry-pick", "--no-edit", "--no-gpg-sign", input.Hash];
                break;
            case "git.push":
            case "git.pull":
                args = await Upstream(root, method, token);
                break;
            default:
                throw new KeyNotFoundException();
        }
        token.ThrowIfCancellationRequested();
        authorize();
        await Git(root, token, args);
        return new { ok = true };
    }

    private static async Task<string[]> Upstream(string root, string method, CancellationToken token)
    {
        // Resolve tracking data locally. Never accept a URL or a refspec from
        // the request. Use a direct HTTPS URL to avoid configured push rules.
        var refs = await Git(root, token, "for-each-ref",
            "--format=%(HEAD)%00%(upstream:remotename)%00%(upstream:remoteref)", "refs/heads");
        var upstream = refs.Split('\n').FirstOrDefault(line => line.StartsWith("*\0", StringComparison.Ordinal))?.Split('\0');
        if (upstream is not [_, var remote, var target] || !Regex.IsMatch(remote, @"\A[\w][\w.-]*\z") ||
            !Regex.IsMatch(target, @"\Arefs/heads/[\w./-]+\z") || target.Contains(".."))
            throw new InvalidOperationException("请先在本地配置当前分支的 HTTPS 上游。");
        var url = (await Git(root, token, "remote", "get-url", "--all", remote)).TrimEnd('\r', '\n');
        var push = (await Git(root, token, "remote", "get-url", "--push", "--all", remote)).TrimEnd('\r', '\n');
        if (push != url || url.Any(char.IsWhiteSpace) || url.Contains('\\') || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "" || !uri.IsDefaultPort)
            throw new InvalidOperationException("仅支持单一、无内嵌凭据的 HTTPS 上游。");
        return method == "git.push"
            ? ["push", "--porcelain", "--no-signed", "--recurse-submodules=no", "--", url, "HEAD:" + target]
            : ["pull", "--ff-only", "--no-rebase", "--no-edit", "--no-tags", "--recurse-submodules=no", "--", url, target];
    }
}
