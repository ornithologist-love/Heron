using System.Runtime.InteropServices;

// Only model metadata is cached. Launch commands always come from the installed launcher.
internal static class LocalAgents
{
    internal sealed record Source(string Name, ExternalAgent Template)
    {
        // Starting AGY for session/new may open a browser even without an auth request.
        public CodexAgent.CodexModelInfo[] Probe() => Name == "agy" ? [] : Name == "codex"
            ? CodexAgent.ListModels(Template.Command!) : ExternalAgent.ListAcpModels(Template);

        public IEnumerable<ExternalAgent> Bind(CodexAgent.CodexModelInfo[] catalog)
        {
            // Keep the default route usable for chats created before the first live catalog arrived.
            if (catalog.Length == 0 || Name == "agy" && !catalog.Any(model => model.Id == Template.ID))
                yield return Name switch
                {
                    "cursor" => Template with { Model = "grok-4.7", DisplayLabel = "grok-4.7" },
                    "agy" => Template with { DisplayLabel = "Antigravity" },
                    _ => Template
                };
            foreach (var entry in catalog)
                yield return Template with
                {
                    ID = entry.Id, Model = entry.Id, DisplayLabel = entry.DisplayName,
                    Effort = entry.DefaultEffort ?? (Name == "codex" ? "medium" : null),
                    Efforts = entry.Efforts, FastServiceTier = entry.FastServiceTier
                };
        }
    }

    internal static IEnumerable<Source> Sources(WebSettings settings)
    {
        if (!settings.DiscoverLocalAgents || settings.GatewayOnly) yield break;
        bool Missing(string id) => !settings.ExternalAgents.Any(a => string.Equals(a.ID, id, StringComparison.OrdinalIgnoreCase));
        if (Missing("codex") && FindCodex() is { } codex)
            yield return new("codex", new ExternalAgent("codex", codex, ["app-server", "--stdio"],
                Protocol: "codex", Model: "gpt-6-luna", Effort: "medium", ProviderGroup: "codex") { Installed = true });
        if (Missing("cursor") && FindCursor() is { } cursor)
            yield return new("cursor", cursor with { Installed = true, ProviderGroup = "cursor" });
        if (Missing("agy") && FindAgy() is { } agy)
            yield return new("agy", new ExternalAgent("agy", agy, ["acp"],
                Env: new() { ["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true" }, ProviderGroup: "agy")
                { Installed = true, AgyCatalog = new(Path.Combine(settings.WebState, "local-models-agy.json")) });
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
