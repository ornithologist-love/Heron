using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

// The built-in workbench goes through the authenticated MAF API. Session IDs
// select a live registration, never a path or a permission supplied by a tab.
internal static class Docking
{
    private sealed record Preferences(long Revision, Dictionary<string, JsonElement> Value);
    internal sealed record Request(
        string? SessionId, string? Cwd, string? Id, string? Message, bool Confirmed, string? Path, string[]? Paths, string[]? Exclude, string? Query,
        long Offset, string? Name, string? Content, double? ExpectedMtimeMs, string? RepoRoot,
        string? Worktree, string? Language, string? Branch, string? Cursor, bool Staged, string? Rev, string? Hash, int? Count, int Skip, int StartLine, int EndLine,
        Dictionary<string, JsonElement>? Patch, long? ExpectedRevision)
    {
        public string FilePath => Path is { Length: > 0 and <= 4096 } ? Path : throw new ArgumentException(Tr("web.invalidPath"));
    }

    public static void Register(RouteGroupBuilder app, CancellationToken stopping, WebSettings settings, Func<string, WebChat> openChat,
        Workspaces workspaces, Func<WebModels> models)
    {
        DockingFiles.RegisterTransfers(app, openChat, workspaces);
        var archives = new DockingArchive(settings, stopping);
        var gitEdits = new SemaphoreSlim(1);
        var preferences = Path.Combine(settings.WebState, "side-cards.json");
        var gate = new object();

        DockingGit.CommitRoute CommitRoute(string? model)
        {
            Dictionary<string, JsonElement>? saved;
            lock (gate) saved = TurnStore.Read<Preferences>(preferences)?.Value;
            return DockingGit.SelectCommitModel(models(), model, saved);
        }

        object Settings(string method, Request input)
        {
            lock (gate)
            {
                var saved = TurnStore.Read<Preferences>(preferences) ?? new(0, []);
                if (method == "settings.update")
                {
                    if (input.ExpectedRevision is { } revision && revision != saved.Revision)
                        throw new InvalidOperationException("settings-conflict");
                    if (input.Patch == null) throw new ArgumentException(Tr("web.missingCardSettings"));
                    foreach (var (key, value) in input.Patch)
                    {
                        if (key is "__proto__" or "prototype" or "constructor") throw new ArgumentException(Tr("web.invalidSetting"));
                        saved.Value[key] = value;
                    }
                    if (JsonSerializer.SerializeToUtf8Bytes(saved.Value).Length > 1024 * 1024)
                        throw new ArgumentException(Tr("web.cardSettingsLimit"));
                    saved = saved with { Revision = checked(saved.Revision + 1) };
                    TurnStore.Write(preferences, saved);
                }
                return new { saved.Revision, saved.Value, externalDisable = false };
            }
        }

        app.MapPost("/api/sidebar/{method}", async (string method, Request input,
            CancellationToken token) =>
        {
            if (method is "settings.get" or "settings.update") return Settings(method, input);
            if (string.IsNullOrEmpty(input.SessionId))
            {
                if (method == "git.models") return DockingGit.CommitModels(models(), null, false);
                if (method == "git.commit-model") return CommitRoute(null).Describe();
            }
            var chat = openChat(input.SessionId ?? throw new ArgumentException(Tr("web.selectChat")));
            ChatDocument doc;
            lock (chat.Sync)
            {
                doc = chat.Document;
                if (doc.Deleted) throw new KeyNotFoundException();
                if (method == "session.phase")
                    return (object)new { blank = !doc.Transcript.HasSeed && doc.Transcript.RoundCount == 0 };
            }
            var root = doc.Workspace;
            if (!workspaces.List().Any(workspace => workspace.Path == root)) throw new UnauthorizedAccessException();
            WorkspaceFiles.Resolve(root, ".");
            if (method == "session.cwd")
                return (object)new { sessionId = doc.ID, cwd = root, root = Path.GetFileName(root), parent = (string?)null,
                    canWrite = chat.Permission != "read-only" && !doc.Archived };

            // A remembered working directory can become stale when a session
            // switches workspaces. Do not silently resolve its relative paths.
            if (!string.IsNullOrEmpty(input.Cwd) && WorkspaceFiles.Resolve(root, input.Cwd) != root)
                throw new UnauthorizedAccessException();
            try
            {
                if (method == "git.models")
                {
                    bool used;
                    lock (chat.Sync) used = doc.Transcript.RoundCount > 0;
                    return DockingGit.CommitModels(models(), doc.Model, used);
                }
                if (method == "git.commit-model") return CommitRoute(doc.Model).Describe();
                if (method == "git.suggest-message")
                {
                    ChannelModel SelectModel()
                    {
                        var route = CommitRoute(doc.Model);
                        lock (workspaces.Sync)
                        lock (chat.Sync)
                            if (doc.Deleted || doc.Archived || !ReferenceEquals(doc, chat.Document) ||
                                !workspaces.List().Any(w => w.Path == root))
                                throw new UnauthorizedAccessException();
                        return route.Model ?? throw new InvalidOperationException(Tr("web.selectCommitModel"));
                    }
                    return await DockingGit.SuggestMessage(root, input, SelectModel, token);
                }
                if (method is "archive.build" or "archive.status" or "archive.download")
                    return archives.Handle(doc, method, input, () => !chat.Deleted &&
                        workspaces.List().Any(w => w.Path == root));
                if (DockingGit.IsMutation(method))
                {
                    await gitEdits.WaitAsync(token);
                    try
                    {
                        void Authorize()
                        {
                            lock (workspaces.Sync)
                            lock (chat.Sync)
                                if (!input.Confirmed || chat.Permission == "read-only" || chat.Deleted || doc.Archived ||
                                    !ReferenceEquals(doc, chat.Document) || !workspaces.List().Any(w => w.Path == root) ||
                                    (method is "git.pull" or "git.push") && !chat.Permissions.Confirmed)
                                    throw new UnauthorizedAccessException();
                        }
                        Authorize();
                        return await DockingGit.Handle(root, method, input, token, Authorize);
                    }
                    finally { gitEdits.Release(); }
                }
                if (method.StartsWith("git.", StringComparison.Ordinal))
                    return await DockingGit.Handle(root, method, input, token);
                if (method is "fs.write" or "fs.createFile" or "fs.mkdir" or "fs.rename" or "fs.remove")
                {
                    lock (workspaces.Sync)
                    lock (chat.Sync)
                    {
                        if (chat.Permission == "read-only" || doc.Archived || !ReferenceEquals(doc, chat.Document))
                            throw new UnauthorizedAccessException();
                        var registered = workspaces.List();
                        if (!registered.Any(w => w.Path == root)) throw new UnauthorizedAccessException();
                        if (method is "fs.remove" or "fs.rename")
                        {
                            var target = Path.GetFullPath(WorkspaceFiles.Resolve(root, input.FilePath));
                            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                            if ((method == "fs.remove" && !input.Confirmed) ||
                                registered.Any(w => w.Path.Equals(target, comparison) ||
                                    w.Path.StartsWith(target + Path.DirectorySeparatorChar, comparison)))
                                throw new UnauthorizedAccessException();
                        }
                        return DockingFiles.Edit(root, method, input);
                    }
                }
                return await DockingFiles.Read(root, method, input, token);
            }
            catch (FileNotFoundException) when (method == "fs.stat") { return new { kind = "missing" }; }
            catch (DirectoryNotFoundException) when (method == "fs.stat") { return new { kind = "missing" }; }
            catch (FileNotFoundException) when (method == "fs.write") { throw new InvalidOperationException("fs-conflict"); }
            catch (IOException) { throw new InvalidOperationException(Tr("web.workspaceFileMissing")); }
        });
    }
}
