using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;

internal static partial class DockingGit
{
    // All verbs are fixed. No shell, pager, index refresh, external diff
    // driver, lazy fetch, prompt, or caller-selected repository metadata.
    private static async Task<string> Git(string root, CancellationToken token, params string[] arguments)
    {
        var executable = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd", "git.exe")
            : "/usr/bin/git";
        if (!File.Exists(executable)) throw new InvalidOperationException("找不到本机 Git。");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        start.Environment.Clear();
        if (OperatingSystem.IsWindows()) start.Environment["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot");
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_NO_LAZY_FETCH"] = "1";
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        start.Environment["GIT_CEILING_DIRECTORIES"] = Path.GetDirectoryName(root)!;
        var remote = arguments[0] is "pull" or "push";
        foreach (var value in new[] { "--no-pager", "--no-optional-locks", "--no-replace-objects", "--literal-pathspecs",
            "-c", "core.fsmonitor=false", "-c", "core.hooksPath=/dev/null", "-c", "protocol.allow=never",
            "-c", remote ? "protocol.https.allow=always" : "protocol.https.allow=never",
            "-c", "http.followRedirects=false", "-c", "credential.helper=", "-c", "push.followTags=false",
            "-c", "gc.auto=0", "-c", "maintenance.auto=false", "-c", "commit.gpgSign=false",
            "-c", "core.protectNTFS=true", "-c", "submodule.recurse=false", "-c", "core.symlinks=false",
            "-c", "color.ui=false", "-c", "core.quotePath=false" }.Concat(arguments))
            start.ArgumentList.Add(value);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(remote ? 60 : 20));
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Git 启动失败。");
        process.StandardInput.Close();
        var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, limit.Token);
        try
        {
            var output = new StringBuilder();
            var block = new char[8192];
            while (await process.StandardOutput.ReadAsync(block.AsMemory(), limit.Token) is var count && count > 0)
            {
                if (output.Length + count > 4 * 1024 * 1024)
                    throw new InvalidOperationException("Git 输出过大，请按文件查看。");
                output.Append(block, 0, count);
            }
            await Task.WhenAll(drain, process.WaitForExitAsync(limit.Token));
            if (process.ExitCode == 1 && arguments[0] == "rev-parse") return "";
            if (process.ExitCode == 128 && arguments[0] == "cat-file") throw new FileNotFoundException();
            if (process.ExitCode != 0) throw new InvalidOperationException(arguments[0] switch
            {
                "push" or "pull" => "同步失败。请检查上游、快进条件及 HTTPS 访问权限。",
                "commit" => "提交失败。请检查暂存内容及仓库本地用户名和邮箱。",
                "switch" or "restore" => "操作失败。请检查本地修改和目标分支或文件。",
                "revert" or "cherry-pick" => "操作失败。请检查工作区状态、提交身份及冲突。",
                _ => "Git 操作失败。请检查仓库或版本。"
            });
            return output.ToString();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new InvalidOperationException("Git 操作超时。"); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }

    private sealed record Entry(string Path, string XY,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OriginalPath = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IsSubmodule = false);
    private sealed record Patch(string Diff);
    // GitLens distinguishes an absent tracking field from a measured zero.
    private sealed record Status(bool IsRepo, string? Root,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Branch,
        bool Detached,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Upstream,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Ahead,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Behind,
        List<Entry> Entries, bool Truncated);

    private static async Task<Status> ReadStatus(string root, CancellationToken token, bool listFiles = false)
    {
        var records = (await Git(root, token, "status", "--porcelain=v2", "-z", "--branch",
            listFiles ? "--ignore-submodules=dirty" : "--ignore-submodules=all",
            listFiles ? "--untracked-files=all" : "--untracked-files=normal")).Split('\0');
        string? branch = null, upstream = null;
        int? ahead = null, behind = null;
        var detached = false;
        var entries = new List<Entry>();
        for (var i = 0; i < records.Length; i++)
        {
            var line = records[i];
            if (line.Length < 3) continue;
            if (line.StartsWith("# branch.head "))
            {
                detached = line[14..] == "(detached)";
                if (!detached) branch = line[14..];
            }
            else if (line.StartsWith("# branch.upstream ")) upstream = line[18..];
            else if (line.StartsWith("# branch.ab "))
            {
                var counts = line[12..].Split(' ');
                if (counts.Length == 2 && int.TryParse(counts[0], out var a) && int.TryParse(counts[1], out var b))
                { ahead = a; behind = -b; }
            }
            else if (line[0] == '?') entries.Add(new(line[2..], "??"));
            else if (line[0] is '1' or '2' or 'u')
            {
                var fields = line.Split(' ', line[0] switch { '1' => 9, '2' => 10, _ => 11 });
                var original = line[0] == '2' ? records[++i] : null;
                entries.Add(new(fields[^1], fields[1].Replace('.', ' '), original, fields[2].StartsWith('S')));
            }
            if (entries.Count > 2000) break;
        }
        return new(true, root, branch, detached, upstream, ahead, behind, entries.Take(2000).ToList(), entries.Count > 2000);
    }

    private static async Task<object> Blame(string root, Docking.Request input, CancellationToken token)
    {
        var path = RelativePath(root, input.FilePath);
        var first = input.StartLine;
        var last = input.EndLine;
        var lines = new List<object>();
        if (first < 1 || last < first || last - first > 500) return new { lines };
        string output;
        try
        {
            output = await Git(root, token, "blame", "--line-porcelain", "--no-textconv", "-L", $"{first},{last}", "--", path);
        }
        catch (InvalidOperationException) { return new { lines }; }
        string hash = "", author = "", summary = "";
        var number = 0;
        var time = DateTimeOffset.UnixEpoch;
        foreach (var record in output.Split('\n'))
        {
            if (record.StartsWith("author ")) author = record[7..];
            else if (record.StartsWith("summary ")) summary = record[8..];
            else if (record.StartsWith("author-time ") && long.TryParse(record[12..], out var stamp) &&
                stamp is >= -62135596800 and <= 253402300799) time = DateTimeOffset.FromUnixTimeSeconds(stamp);
            else if (record.StartsWith("author-tz ") && record.Length == 15 &&
                int.TryParse(record[11..13], out var hours) && int.TryParse(record[13..], out var minutes) &&
                hours * 60 + minutes is >= 0 and <= 840)
                time = time.ToOffset(TimeSpan.FromMinutes((record[10] == '-' ? -1 : 1) * (hours * 60 + minutes)));
            else if (record.StartsWith('\t') && hash.Length > 0)
            {
                lines.Add(new { line = number, hash, author, summary, date = time.ToString("O") });
                hash = author = summary = "";
                time = DateTimeOffset.UnixEpoch;
            }
            else if (hash.Length == 0 && record.Split(' ', 4) is [var oid, _, var line, ..] &&
                oid.Length is 40 or 64 && int.TryParse(line, out number)) hash = oid;
        }
        return new { lines };
    }

    private sealed record Reference(string Ref, string Name, string HashFull);

    private static async Task<object> Graph(string root, bool graph, Docking.Request input, CancellationToken token)
    {
        // A cursor is meaningful only for one ref inventory. Never pass the
        // client's cursor or branch text to git as a revision expression.
        async Task<(string Refs, string Head)> Inventory()
        {
            var refs = await Git(root, token, "for-each-ref", "--sort=refname",
                "--format=%(refname)%00%(objectname)%00%(HEAD)", "refs/heads/", "refs/remotes/", "refs/tags/");
            var head = await Git(root, token, "rev-parse", "--verify", "--quiet", "HEAD");
            return (refs, head.Trim());
        }
        var before = await Inventory();
        if (before.Head.Length == 0 && before.Refs.Length == 0)
            return new { isRepo = true, root, entries = Array.Empty<object>(), branches = Array.Empty<object>(), hasMore = false };
        var branch = graph ? input.Branch : null;
        var snapshot = TurnStore.Hash(new { root, branch, graph, before.Refs, before.Head });
        var offset = 0;
        if (input.Cursor != null)
        {
            if (input.Cursor.Length > 64 || input.Cursor.Split(':') is not [var key, var position] ||
                !int.TryParse(position, out offset) || offset is < 0 or > 10000)
                throw new ArgumentException("Git 历史位置无效。");
            if (key != snapshot) throw new InvalidOperationException("graph-stale");
        }
        var limit = Math.Clamp(input.Count ?? 50, 1, 200);
        var branches = new List<Reference>();
        var args = new List<string> { "log", "--topo-order", "--no-show-signature", "--encoding=UTF-8", "-z",
            "--format=%H%x00%P%x00%an%x00%ai%x00%s%x00%B%x00%D", "--skip=" + offset, "-n", (limit + 1).ToString() };
        if (graph)
        {
            foreach (var line in before.Refs.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.Split('\0') is not [var name, var hash, _] || name.StartsWith("refs/tags/")) continue;
                if (branches.Count == 1000) throw new InvalidOperationException("graph-limit");
                branches.Add(new(name, name.Split('/', 3)[2], hash));
            }
        }
        if (branch != null)
        {
            var selected = branches.FirstOrDefault(r => r.Ref == branch) ?? throw new ArgumentException("Git 分支不存在。");
            args.Add(Revision(selected.HashFull));
        }
        else
        {
            args.Add("--branches");
            args.Add("--remotes");
            if (before.Head.Length > 0) args.Add(Revision(before.Head));
        }
        args.Add("--");
        var output = await Git(root, token, args.ToArray());
        if (await Inventory() != before) throw new InvalidOperationException("graph-stale");
        var rows = output.Split('\0').Chunk(7).Where(row => row.Length == 7).Select(row => new
        {
            hash = row[0][..7], hashFull = row[0], parents = row[1].Split(' ', StringSplitOptions.RemoveEmptyEntries),
            author = row[2], date = row[3], subject = row[4], message = row[5],
            refs = row[6].Replace("HEAD -> ", "HEAD, ").Split(", ", StringSplitOptions.RemoveEmptyEntries)
        }).ToArray();
        var hasMore = rows.Length > limit;
        if (hasMore && offset + limit > 10000) throw new InvalidOperationException("graph-limit");
        return new { isRepo = true, root, entries = rows.Take(limit), branches, hasMore,
            nextCursor = hasMore ? snapshot + ":" + (offset + limit) : null, snapshot };
    }

    private static string RelativePath(string root, string input)
    {
        var path = Path.GetRelativePath(root, Path.GetFullPath(input, root)).Replace('\\', '/');
        if (path is "." or ".." || path.StartsWith("../") || Path.IsPathRooted(path) ||
            path.Split('/').Any(DockingFiles.IsGitMetadata))
            throw new UnauthorizedAccessException();
        // A deleted tracked file is still a valid pathspec for a diff.
        try { WorkspaceFiles.Resolve(root, path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        return path;
    }

    public static async Task<object> Handle(string workspace, string method, Docking.Request input, CancellationToken token, Action? authorize = null)
    {
        var root = WorkspaceFiles.Resolve(workspace, method == "git.repositories" ? "." : input.Worktree ?? input.RepoRoot ?? ".");
        DockingFiles.CheckDestination(workspace, root);
        var marker = Path.Combine(root, ".git");
        var selected = input.Worktree == null && input.RepoRoot != null;
        var module = File.Exists(marker) && authorize == null && selected &&
            method is "git.status" or "git.graph" or "git.commit-files" or "git.commit-diff" or "git.show" or "git.diff";
        if (!module && !Directory.Exists(marker))
        {
            if (method == "git.repositories") return new { repositories = Array.Empty<object>() };
            if (method == "git.blame") return new { lines = Array.Empty<object>() };
            if (method is "git.graph" or "git.history")
                return new { isRepo = false, entries = Array.Empty<object>(), branches = Array.Empty<object>(), hasMore = false, snapshot = "" };
            if (method == "git.status") return new { isRepo = false, entries = Array.Empty<object>() };
            if (method == "git.worktrees") return Array.Empty<object>();
            if (method == "git.branch") return new { current = "", names = Array.Empty<string>() };
            throw new InvalidOperationException("当前工作区没有可用的 Git 仓库。");
        }
        if (module)
        {
            await ResolveSubmodule(workspace, root, token);
        }
        else
        {
            var local = await VerifyRoot(root, authorize != null, token);
            if (authorize != null) return await Edit(root, method, input, local, authorize, token);
        }
        switch (method)
        {
            case "git.repositories":
                return await Repositories(root, token);
            case "git.blame":
                return await Blame(root, input, token);
            case "git.graph":
            case "git.history":
                return await Graph(root, method == "git.graph", input, token);
            case "git.status":
                return await ReadStatus(root, token, selected);
            case "git.worktrees":
                var status = await ReadStatus(root, token);
                return new[] { new { path = root, branch = status.Branch ?? "", current = true, changes = status.Entries.Count } };
            case "git.branch":
                var branches = await Git(root, token, "branch", "--format=%(HEAD)%(refname:short)");
                var lines = branches.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                return new { current = lines.FirstOrDefault(l => l.StartsWith('*'))?[1..] ?? "",
                    names = lines.Select(l => l[1..]) };
            case "git.commit-files":
                var changedPaths = await Git(root, token, "diff-tree", "--root", "--no-commit-id", "--first-parent", "-m",
                    "-r", "--name-status", "--no-renames", "-z", Revision(input.Hash), "--");
                return new { entries = changedPaths.Split('\0', StringSplitOptions.RemoveEmptyEntries).Chunk(2)
                    .Where(pair => pair.Length == 2).Take(2000).Select(pair => new { status = pair[0], path = pair[1] }) };
            case "git.diff":
            case "git.diff-head":
            case "git.commit-diff":
                var args = new List<string> { method == "git.commit-diff" ? "show" : "diff",
                    "--no-ext-diff", "--no-textconv", selected ? "--ignore-submodules=dirty" : "--ignore-submodules=all",
                    "--submodule=short", "--no-color" };
                if (method == "git.commit-diff") { args.Add("--format="); args.Add("--first-parent"); args.Add("-m"); args.Add(Revision(input.Hash)); }
                else if (method == "git.diff-head") args.Add("HEAD");
                else if (input.Staged) args.Add("--cached");
                args.Add("--");
                if (input.Path != null) args.Add(RelativePath(root, input.FilePath));
                return new Patch(await Git(root, token, args.ToArray()));
            case "git.show":
                var version = input.Rev switch
                {
                    ":0" => ":0",
                    { } rev when rev.EndsWith('^') => Revision(rev[..^1]) + "^",
                    _ => Revision(input.Rev)
                };
                var spec = version + ":" + RelativePath(root, input.FilePath);
                try { return new { content = await Git(root, token, "cat-file", "blob", spec) }; }
                catch (FileNotFoundException) { return new { content = (string?)null }; }
            case "git.log":
                var log = await Git(root, token, "log", "--no-show-signature", "-z",
                    "--format=%h%x00%H%x00%P%x00%s%x00%an%x00%ai%x00%D",
                    "--skip=" + Math.Clamp(input.Skip, 0, 10000), "-n", Math.Clamp(input.Count ?? 50, 1, 200).ToString());
                return log.Split('\0').Chunk(7).Where(row => row.Length == 7).Select(row =>
                    new { hash = row[0], hashFull = row[1], parents = row[2].Split(' ', StringSplitOptions.RemoveEmptyEntries),
                        subject = row[3], author = row[4], date = row[5], refs = row[6] });
            default:
                throw new KeyNotFoundException();
        }
    }

    private static string Revision(string? rev) =>
        rev != null && Regex.IsMatch(rev, @"\A(?:HEAD|[a-fA-F0-9]{7,64})\z") ? rev : throw new ArgumentException("Git 版本无效。");
}
