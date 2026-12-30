using Heron.AI.Workflow;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

internal sealed record Headless(ModelProvider Provider, string State, string SessionID, string TurnID,
    bool Interactive, bool Sandbox, bool ReadOnly, string? Workspace, string? Skills, MCPServer[] MCP, int Window, int Output)
{
    public DelegationDefaults Delegation { get; init; } = new();
    public string[] PluginRoles { get; init; } = [];
    public string[] ExtraSkills { get; init; } = [];
    public string[]? SelectedSkills { get; init; }
    public bool Restricted { get; init; }
    public string[] AdditionalRoots { get; init; } = [];
    public bool FullAccess { get; init; }
    public ShellJobs? Jobs { get; init; }
    public string? ReasoningEffort { get; init; }
    public bool ExplicitOffEffort { get; init; }
    public bool Scheduled { get; init; }
    public bool UnattendedChildren { get; init; }
    public bool NoTools { get; init; }
    internal MCPHost.Persistent? PersistentMCP { get; init; }
    internal static string? Root(string variable)
    {
        var path = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (!Directory.Exists(path)) throw new ArgumentException($"{variable} must name an existing directory.");
        return Path.GetFullPath(path);
    }

    public static async Task<Headless> ParseAsync(string[] args, CancellationToken token)
    {
        const string usage = "Usage: --headless [--interactive [--sandbox]] [--state-dir <profile>] (<OpenAI base URL> | --provider <id>) <model> [state directory [session ID [turn ID]]]";
        if (args[0] != "--headless") throw new ArgumentException(usage);
        var live = args.ElementAtOrDefault(1) == "--interactive";
        var shell = live && args.ElementAtOrDefault(2) == "--sandbox";
        args = args[(shell ? 3 : live ? 2 : 1)..];
        WebSettings? profile = null;
        if (args.FirstOrDefault() == "--state-dir")
        {
            if (args.Length < 4 || string.IsNullOrWhiteSpace(args[1])) throw new ArgumentException(usage);
            profile = new WebSettings { StateDir = Path.GetFullPath(args[1]) };
            args = args[2..];
        }
        var catalog = args.FirstOrDefault() == "--provider";
        if (catalog) args = args[1..];
        if (args.Length is < 2 or > 5 || args.Any(string.IsNullOrWhiteSpace)) throw new ArgumentException(usage);

        if (profile != null && args.Length > 2) throw new ArgumentException("Select one state directory.");
        ModelProvider provider;
        if (!catalog) provider = new("", ModelProvider.Server(args[0]), "openai-completions", args[1]);
        else if (profile != null && Environment.GetEnvironmentVariable("HERON_MAF_PROVIDER_CATALOG") == null &&
            profile.Plugins.Files("provider-catalog.json").SingleOrDefault() is { } file)
        {
            using var directory = System.Text.Json.JsonDocument.Parse(await File.ReadAllBytesAsync(file, token));
            provider = ModelProvider.Resolve(directory.RootElement, args[0], args[1]);
        }
        else provider = await ModelProvider.ResolveAsync(args[0], args[1], token);
        static int? Limit(string name) => Environment.GetEnvironmentVariable(name) is { } value
            ? int.TryParse(value, out var n) && n > 0 ? n : throw new ArgumentException($"Invalid {name}.") : null;
        var workspace = Root("HERON_MAF_WORKSPACE");
        if (shell && workspace == null) throw new ArgumentException("--sandbox requires HERON_MAF_WORKSPACE.");
        var mcp = live ? MCPServer.Load(workspace).Concat(profile?.Plugins.Servers() ?? [])
            .DistinctBy(s => s.ServerName, StringComparer.OrdinalIgnoreCase).ToArray() : [];
        var (window, output) = provider.Limits(Limit("HERON_MAF_CONTEXT_TOKENS"), Limit("HERON_MAF_OUTPUT_TOKENS"));
        var state = profile?.State ?? args.ElementAtOrDefault(2) ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Heron.AI", "maf");
        if (mcp.Length > 0)
        {
            var policies = new MCPToolPolicies(Path.Combine(state, "web", "mcp-tools.json"));
            mcp = mcp.Select(s => s with { ToolPolicies = policies }).ToArray();
        }
        return new(provider, Path.GetFullPath(state),
            args.ElementAtOrDefault(3) ?? Guid.NewGuid().ToString("N"), args.ElementAtOrDefault(4) ?? Guid.NewGuid().ToString("N"),
            live, shell, workspace != null && MXCSandbox.ReadOnly(Environment.GetEnvironmentVariable("HERON_MAF_ACCESS") ?? "workspace-write"),
            workspace, Root("HERON_MAF_SKILLS"), mcp, window, output)
        {
            PluginRoles = profile?.Plugins.RoleFiles ?? [], ExtraSkills = profile?.SkillRoots ?? []
        };
    }
}

#pragma warning disable MAAI001 // Experimental Harness providers in the pinned SDK.
// The role limits the session grant. A foreground handoff must not bypass the same limit.
internal readonly record struct CapabilityProfile(bool Root, bool WritableRole, bool Unattended, bool HostAuthority, bool LocalShell)
{
    public static CapabilityProfile Resolve(AgentDefinition role, AgentDefinition owner, bool root, bool builtIn, bool hostOwner, Headless? config)
    {
        var unattended = !root && (config is { Interactive: false } or { UnattendedChildren: true });
        var writer = role.Writable && owner.Writable && !unattended && (root || config?.Delegation.ReadOnly != true) && (root && config?.Scheduled != true || config?.ReadOnly != true);
        var host = root && writer && builtIn;
        return new(root, writer, unattended, host, host || writer && (builtIn || role.Access == AgentAccess.FullAccess) && (hostOwner || owner.Access == AgentAccess.FullAccess));
    }
}

internal static class RuntimeTools
{
    public static void Configure(Headless? config, WebTurn? web, HarnessAgentOptions options,
        MCPHost mcp, bool browser, CapabilityProfile profile, Action<string, AppliedPatch>? patchApplied = null,
        ToolActivity? activity = null)
    {
        if (config?.NoTools == true) return;
        var root = profile.HostAuthority;
        var unrestricted = root && config is { Restricted: false };
        options.DisableTodoProvider = !unrestricted;
        var roots = new[] { config?.Skills ?? web?.SkillsRoot }.OfType<string>().Concat(config?.ExtraSkills ?? []).Distinct().ToArray();
        if (roots.Length > 0 && config?.SelectedSkills is not { Length: 0 })
        {
            options.DisableAgentSkillsProvider = false;
            options.AgentSkillsSource = Skills(roots, config?.SelectedSkills);
        }
        var foreground = browser && config?.Scheduled == false && !profile.Unattended;
        // Other approval requests use the active conversation's permission in BrowserRun.
        options.ToolApprovalAgentOptions = new()
        {
            AutoApprovalRules = browser && (root || (!profile.Root && profile.WritableRole && !profile.Unattended)) && config is { FullAccess: true, Scheduled: false, ReadOnly: false }
                ? [AgentSkillsProvider.ReadOnlyToolsAutoApprovalRule, FileAccessProvider.AllToolsAutoApprovalRule]
                : foreground && !profile.WritableRole
                ? [AgentSkillsProvider.ReadOnlyToolsAutoApprovalRule, ReadOnlyWorkspace.ApproveRead]
                : !profile.WritableRole
                ? [AgentSkillsProvider.ReadOnlyToolsAutoApprovalRule, FileAccessProvider.ReadOnlyToolsAutoApprovalRule]
                : [AgentSkillsProvider.ReadOnlyToolsAutoApprovalRule]
        };
        if (config?.Workspace != null && (!profile.Root || config.Interactive))
        {
            AgentFileStore files = config.AdditionalRoots.Length == 0
                ? new FileSystemAgentFileStore(config.Workspace)
                : new WorkspaceFileStore(config.Workspace, config.AdditionalRoots);
            if (!foreground)
            {
                options.FileAccessStore = files;
                options.FileAccessProviderOptions = new() { DisableWriteTools = !profile.WritableRole || config.ReadOnly };
            }
            else if (!profile.WritableRole)
                options.AIContextProviders = [new ReadOnlyWorkspace(files)];
            else if (!config.ReadOnly)
                options.ChatOptions!.Tools!.Add(new WorkspacePatch(files, patchApplied).Tool());
        }
        if (profile.Unattended) return;

        var tools = options.ChatOptions!.Tools!;
        if (profile.WritableRole && config is { Workspace: not null } && (config.Sandbox || config.FullAccess && profile.LocalShell))
        {
            if (config.FullAccess && (!browser || config.Sandbox || config.ReadOnly)) throw new UnauthorizedAccessException();
            var shell = OperatingSystem.IsWindows() ? "PowerShell" : "bash";
            var local = config.FullAccess && profile.LocalShell;
            var description = local
                ? $"Run a local {shell} command as the current user, starting in the workspace. No sandbox. Timeout 30 seconds."
                : $"Run a sandboxed {shell} command in the {(config.ReadOnly ? "read-only" : "writable")} workspace. No network. Timeout 30 seconds.";
            if (local && foreground && profile.Root && config.Jobs is { } jobs)
            {
                Task<string> Exec(string cmd, string? workdir = null, int yield_time_ms = 10000, int? max_output_tokens = null,
                    CancellationToken cancellationToken = default)
                    => jobs.Run(cmd, workdir, yield_time_ms, max_output_tokens, config.TurnID, cancellationToken);
                tools.Add(new ApprovalRequiredAIFunction(Track(AIFunctionFactory.Create(Exec, name: "exec_command",
                    description: $"Run a local {shell} command in workdir (defaults to the workspace). No sandbox. " +
                    "After yield_time_ms (0-30000), use write_stdin with the returned session_id for more output or input. " +
                    "max_output_tokens is approximate. Pipes only. Run directly, never detach via WMI, Start-Process or another terminal."))));
                tools.Add(new ApprovalRequiredAIFunction(AIFunctionFactory.Create(jobs.WriteStdin, name: "write_stdin",
                    description: "Write chars to a command's stdin and read new output. Use empty chars to poll, a newline to submit a line, " +
                    "U+0003 to stop the process tree or U+0004 to close stdin. Poll session_id 0 to list this chat's sessions.")));
            }
            else
            {
                Task<string> Run(string command, string? workdir, CancellationToken token) => local
                    ? new LocalShell(config.Workspace).RunShellAsync(command, token, workdir)
                    : new MXCSandbox(config.Workspace, config.ReadOnly, config.AdditionalRoots).RunShellAsync(command, token, workdir);
                async Task<string> Once(string cmd, string? workdir = null, int? max_output_tokens = null,
                    CancellationToken cancellationToken = default)
                {
                    var result = await Run(cmd, workdir, cancellationToken);
                    return ShellJobs.Limit(result, max_output_tokens);
                }
                Task<string> Legacy(string command, CancellationToken cancellationToken) => Run(command, null, cancellationToken);
                tools.Add(new ApprovalRequiredAIFunction(Track(foreground
                    ? AIFunctionFactory.Create(Once, name: "exec_command", description: description +
                        " Use cmd for reading files and searching. Optional workdir and approximate max_output_tokens. No stdin or background jobs.")
                    : AIFunctionFactory.Create(Legacy, name: "run_shell", description: description))));
            }
            AIFunction Track(AIFunction tool) => activity == null ? tool : activity.Interruptible(tool);
        }
        if ((config?.MCP ?? web?.Servers) is { Length: > 0 } || mcp.DesktopTools.Length > 0)
        {
            options.AIContextProviders = [.. options.AIContextProviders ?? [], mcp];
        }
        if (browser)
        {
            mcp.Exposure = new ToolExposure { Scheduled = config?.Scheduled == true };
            mcp.Exposure.Show(mcp.DirectDesktop);
            tools.Add(mcp.Exposure.SearchTool);
        }
    }

    public static AgentSkillsSource Skills(string[] roots, string[]? selected)
    {
        AgentSkillsSource source = new DeduplicatingAgentSkillsSource(new AgentFileSkillsSource(roots));
        return selected == null ? source :
            new FilteringAgentSkillsSource(source, (skill, _) => selected.Contains(skill.Frontmatter.Name));
    }
}
#pragma warning restore MAAI001
