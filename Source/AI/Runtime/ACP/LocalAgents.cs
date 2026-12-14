using System.Runtime.InteropServices;

// Discovery only locates installed launchers. Never spawn a CLI on startup, scan a
// workspace for binaries, or interpolate model / user input into a shell command.
internal static class LocalAgents
{
    internal static IEnumerable<ExternalAgent> Resolve(WebSettings settings)
    {
        foreach (var agent in settings.ExternalAgents) yield return agent;
        if (!settings.DiscoverLocalAgents) yield break;

        bool Missing(string id) => !settings.ExternalAgents.Any(a => string.Equals(a.ID, id, StringComparison.OrdinalIgnoreCase));
        var codexExe = Missing("codex") ? FindCodex() : null;
        var cursorBase = Missing("cursor") ? FindCursor() : null;
        var agyExe = Missing("agy") ? FindAgy() : null;

        var codexTask = codexExe != null ? Task.Run(() => CodexAgent.ListModels(codexExe)) : Task.FromResult(Array.Empty<CodexAgent.CodexModelInfo>());
        var cursorTemplate = cursorBase != null ? cursorBase with { Installed = true, ProviderGroup = "cursor" } : null;
        var cursorTask = cursorTemplate != null ? Task.Run(() => ExternalAgent.ListAcpModels(cursorTemplate)) : Task.FromResult(Array.Empty<CodexAgent.CodexModelInfo>());
        var agyTemplate = agyExe != null
            ? new ExternalAgent("agy", agyExe, ["acp"], Env: new() { ["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true" }, ProviderGroup: "agy") { Installed = true }
            : null;
        var agyTask = agyTemplate != null ? Task.Run(() => ExternalAgent.ListAcpModels(agyTemplate)) : Task.FromResult(Array.Empty<CodexAgent.CodexModelInfo>());

        Task.WaitAll(codexTask, cursorTask, agyTask);

        if (codexExe != null)
        {
            var catalog = codexTask.Result;
            if (catalog.Length > 0)
            {
                foreach (var entry in catalog)
                    yield return new ExternalAgent(entry.Id, codexExe, ["app-server", "--stdio"],
                        Protocol: "codex", Model: entry.Id, Effort: entry.DefaultEffort ?? "medium",
                        DisplayLabel: entry.DisplayName, Efforts: entry.Efforts, FastServiceTier: entry.FastServiceTier,
                        ProviderGroup: "codex") { Installed = true };
            }
            else
            {
                yield return new ExternalAgent("codex", codexExe, ["app-server", "--stdio"],
                    Protocol: "codex", Model: "gpt-6-luna", Effort: "medium", ProviderGroup: "codex") { Installed = true };
            }
        }
        if (cursorTemplate != null)
        {
            var catalog = cursorTask.Result;
            if (catalog.Length > 0)
            {
                foreach (var entry in catalog)
                    yield return cursorTemplate with
                    {
                        ID = entry.Id, Model = entry.Id, DisplayLabel = entry.DisplayName,
                        Effort = entry.DefaultEffort, Efforts = entry.Efforts
                    };
            }
            else
            {
                yield return cursorTemplate with { Model = "grok-4.7", DisplayLabel = "grok-4.7" };
            }
        }
        if (agyTemplate != null)
        {
            var catalog = agyTask.Result;
            if (catalog.Length > 0)
            {
                foreach (var entry in catalog)
                    yield return agyTemplate with
                    {
                        ID = entry.Id, Model = entry.Id, DisplayLabel = entry.DisplayName,
                        Effort = entry.DefaultEffort, Efforts = entry.Efforts
                    };
            }
            else
            {
                yield return agyTemplate with { DisplayLabel = "Antigravity" };
            }
        }
    }

    private static IEnumerable<string> Folders()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (Path.IsPathFullyQualified(home)) yield return Path.Join(home, ".local", "bin");
        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (Path.IsPathFullyQualified(appData)) yield return Path.Join(appData, "npm");
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (Path.IsPathFullyQualified(local)) yield return Path.Join(local, "Programs", "OpenAI", "Codex", "bin");
        }
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var path = folder.Trim('"');
            if (Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal)) yield return path;
        }
    }

    internal static string? FindCodex()
    {
        var windows = OperatingSystem.IsWindows();
        foreach (var folder in Folders().Distinct())
        {
            var exe = Path.Join(folder, windows ? "codex.exe" : "codex");
            if (File.Exists(exe)) return exe;
            if (!windows || !File.Exists(Path.Join(folder, "codex.cmd"))) continue;
            var scope = Path.Join(folder, "node_modules", "@openai");
            var arm = RuntimeInformation.OSArchitecture == Architecture.Arm64;
            var package = "codex-win32-" + (arm ? "arm64" : "x64");
            var target = (arm ? "aarch64" : "x86_64") + "-pc-windows-msvc";
            foreach (var root in new[] { Path.Join(scope, "codex", "node_modules", "@openai", package),
                Path.Join(scope, package), Path.Join(scope, "codex") })
            foreach (var bin in new[] { "bin", "codex" })
            {
                exe = Path.Join(root, "vendor", target, bin, "codex.exe");
                if (File.Exists(exe)) return exe;
            }
        }
        return null;
    }

    private static ExternalAgent? FindCursor()
    {
        if (!OperatingSystem.IsWindows())
        {
            var path = Folders().Select(f => Path.Join(f, "cursor-agent")).FirstOrDefault(File.Exists);
            return path == null ? null : new("cursor", path, ["acp"]);
        }
        // Same layout as Cursor's Windows launcher. Use its bundled runtime directly
        // so ACP owns stdin/stdout, including cancellation, without cmd.exe or profile scripts.
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(local)) return null;
        var root = Path.Join(local, "cursor-agent");
        static ExternalAgent? Launcher(string folder)
        {
            var node = Path.Join(folder, "node.exe");
            var script = Path.Join(folder, "index.js");
            return File.Exists(node) && File.Exists(script) ? new("cursor", node, [script, "acp"]) : null;
        }
        if (Launcher(root) is { } direct) return direct;
        var versions = Path.Join(root, "versions");
        if (!Directory.Exists(versions)) return null;
        try
        {
            return Directory.EnumerateDirectories(versions)
                .Where(path => Version.TryParse(Path.GetFileName(path).Split('-')[0], out _))
                .OrderByDescending(path => Version.Parse(Path.GetFileName(path).Split('-')[0]))
                .ThenByDescending(path => path, StringComparer.Ordinal)
                .Select(Launcher).FirstOrDefault(agent => agent != null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static string? FindAgy()
    {
        var windows = OperatingSystem.IsWindows();
        var name = windows ? "agy.exe" : "agy";
        var candidates = new List<string>();
        if (windows)
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (Path.IsPathFullyQualified(local))
            {
                candidates.Add(Path.Join(local, "agy", "bin"));
                candidates.Add(Path.Join(local, "Google", "antigravity-cli"));
            }
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (Path.IsPathFullyQualified(programFiles))
                candidates.Add(Path.Join(programFiles, "Google", "antigravity-cli"));
        }
        candidates.AddRange(Folders());
        foreach (var folder in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var exe = Path.Join(folder, name);
            if (File.Exists(exe)) return exe;
        }
        return null;
    }
}
