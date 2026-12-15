using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Mxc.Sdk.V1;

// Policy comes from the host. The tool exposes only the command.
internal sealed class MXCSandbox(string workspace, bool readOnly, string[]? additionalRoots = null)
{
    public static bool ReadOnly(string mode) => mode switch
    {
        "read-only" => true,
        "workspace-write" => false,
        _ => throw new ArgumentException("Expected read-only or workspace-write.")
    };

    private static readonly Lazy<IReadOnlyList<AvailableBackend>> Backends = new(MxcPlatform.GetAvailableBackends);
    private static readonly bool Windows = OperatingSystem.IsWindows();
    private static readonly string WindowsRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static readonly string PowerShell = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");

    internal static string[] Arguments(string command)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        if (command.Contains('\0')) throw new ArgumentException("Invalid shell command.");
        return Windows
            ? [File.Exists(PowerShell) ? PowerShell : Path.Combine(WindowsRoot, @"System32\WindowsPowerShell\v1.0\powershell.exe"),
                "-NoLogo", "-NoProfile", "-NonInteractive", "-OutputFormat", "Text", "-EncodedCommand",
                Convert.ToBase64String(Encoding.Unicode.GetBytes("[Console]::OutputEncoding=[Text.Encoding]::UTF8; " + command))]
            : ["/bin/bash", "-c", command];
    }

    public async Task<string> RunShellAsync(string command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await ExecuteAsync(Arguments(command), workspace, SpawnStdio.Pipes, async child =>
        {
            // Headless stdin carries live approvals and steering, never forward it to a command.
            child.StandardInput?.Dispose();
            using var cancellation = cancellationToken.Register(() =>
            {
                try { child.Kill(); }
                catch (MxcException) when (child.TryGetExitCode(out _)) { }
            });
            var stdout = Task.Run(() => CaptureAsync(child.StandardOutput));
            var stderr = Task.Run(() => CaptureAsync(child.StandardError));
            var result = await child.WaitAsync();
            var captured = await Task.WhenAll(stdout, stderr);
            cancellationToken.ThrowIfCancellationRequested();
            return $"exit_code={result.ExitCode} timed_out={result.TimedOut}\n{captured[0]}" +
                (captured[1].Length == 0 ? "" : "\nstderr:\n" + captured[1]);
        });
    }

    internal static async Task<string> CaptureAsync(Stream? source, CancellationToken token = default)
    {
        if (source == null) return "";
        const int limit = 64 * 1024;
        var bytes = new byte[limit + 1];
        var read = await source.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken: token);
        if (read <= limit) return Encoding.UTF8.GetString(bytes, 0, read);
        await source.CopyToAsync(Stream.Null, token);
        return Encoding.UTF8.GetString(bytes, 0, limit) + "\n[truncated]";
    }

    // Preserve the host's argument boundaries across the SDK's command-line API.
    private static string Quote(string argument)
    {
        if (!Windows) return "'" + argument.Replace("'", "'\\''") + "'";
        return "\"" + Regex.Replace(argument, """(\\*)("|$)""",
            match => match.Groups[1].Value + match.Groups[1].Value + (match.Groups[2].Length == 0 ? "" : "\\\"")) + "\"";
    }

    private ContainerRequest Request(string[] argv, string cwd, string? scratch)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        var relative = Path.GetRelativePath(root, cwd);
        if (!Path.IsPathFullyQualified(workspace) || !Directory.Exists(root) || Path.GetPathRoot(root) == root ||
            Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar))
            throw new ArgumentException("Expected a workspace directory containing the working directory.");

        var files = new FilesystemPolicy();
        var roots = new[] { root }.Concat(additionalRoots ?? []).ToArray();
        foreach (var directory in roots)
        {
            (readOnly ? files.ReadonlyPaths : files.ReadwritePaths).Add(directory);
            foreach (var name in new[] { ".git", ".agents", ".codex" })
            {
                var path = Path.Combine(directory, name);
                if (Path.Exists(path)) files.DeniedPaths.Add(path);
            }
        }
        var env = new Dictionary<string, string>();
        Containment backend;
        ContainmentBackend required;
        if (Windows)
        {
            if (Path.GetFileName(argv[0]).Equals("pwsh", StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(argv[0]).Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase))
                argv[0] = PowerShell;
            required = ContainmentBackend.ProcessContainer;
            // PowerShell's FileSystem provider initializes drives by enumerating the volume root.
            var drives = new ProcessContainerFilesystemPolicy();
            drives.EnumeratePaths.AddRange(roots.Append(WindowsRoot).Select(path => Path.GetPathRoot(path)!)
                .Distinct(StringComparer.OrdinalIgnoreCase));
            backend = new Containment.ProcessContainer
            {
                Filesystem = drives,
                Ui = new ProcessContainerUiPolicy
                {
                    Isolation = ProcessContainerUiIsolation.Desktop, SystemSettings = ProcessContainerSystemSettings.None,
                    DesktopSystemControl = false, Ime = false
                }
            };
            files.ReadonlyPaths.Add(WindowsRoot);
            files.ReadwritePaths.Add(scratch!);
            var paths = new List<string> { Environment.SystemDirectory, WindowsRoot };
            if (File.Exists(PowerShell))
            {
                var dir = Path.GetDirectoryName(PowerShell)!;
                paths.Add(dir);
                files.ReadonlyPaths.Add(dir);
            }
            env["PATH"] = string.Join(Path.PathSeparator, paths);
            env["SystemRoot"] = WindowsRoot;
            env["LOCALAPPDATA"] = scratch!;
            env["USERPROFILE"] = scratch!;
            env["PATHEXT"] = ".COM;.EXE;.BAT;.CMD";
            env["ProgramFiles"] = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            env["ComSpec"] = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            env["POWERSHELL_TELEMETRY_OPTOUT"] = "1";
            env["POWERSHELL_UPDATECHECK"] = "Off";
        }
        else
        {
            if (OperatingSystem.IsLinux())
                (required, backend) = (ContainmentBackend.Bubblewrap, new Containment.Bubblewrap());
            else if (OperatingSystem.IsMacOS())
                (required, backend) = (ContainmentBackend.Seatbelt, new Containment.Seatbelt());
            else throw new PlatformNotSupportedException("No MXC sandbox for this platform.");
            foreach (var path in new[] { "/usr", "/bin", "/lib", "/lib64", "/etc/ld.so.cache", "/System" })
                if (Directory.Exists(path) || File.Exists(path)) files.ReadonlyPaths.Add(path);
            env["PATH"] = "/usr/bin:/bin";
            env["HOME"] = root;
            env["LANG"] = "C.UTF-8";
        }
        if (!Backends.Value.Any(b => b.Backend == required &&
            (!Windows || b.Tier == IsolationTier.BaseContainer)))
            throw new PlatformNotSupportedException($"MXC {required} is unavailable.");
        return new ContainerRequest(string.Join(" ", argv.Select(Quote)))
        {
            WorkingDirectory = cwd, InheritDefaultEnvironment = false, Environment = env, TimeoutMs = 30_000,
            Containment = backend, Filesystem = files, Ui = new UiPolicy { Disable = !Windows, AllowInputInjection = false },
            Network = new NetworkPolicy
            {
                Ingress = new NetworkIngressPolicy { Default = NetworkAction.Deny, HostLoopback = NetworkAction.Deny },
                Egress = new NetworkEgressPolicy { Default = NetworkAction.Deny }
            }
        };
    }

    private async Task<T> ExecuteAsync<T>(string[] argv, string cwd, SpawnStdio stdio, Func<MxcProcess, Task<T>> run)
    {
        // PSEC derives AppContainer temporary files from LOCALAPPDATA.
        var scratch = Windows ? Directory.CreateTempSubdirectory("heron-mxc-") : null;
        try
        {
            var request = Request(argv, cwd, scratch?.FullName);
            using var child = MxcContainer.SpawnWithExtendedOptions(request, new SpawnExtendedOptions { Stdio = stdio });
            return await run(child);
        }
        finally
        {
            scratch?.Delete(recursive: true);
        }
    }

    public static async Task<int> RunHostAsync(string[] args)
    {
        try
        {
            if (args.Length < 5 || args[3] != "--") throw new ArgumentException("Expected mode, workspace and argv.");
            var sandbox = new MXCSandbox(args[2], ReadOnly(args[1]));
            // Same ownership as codex-rs/mxc-sandbox/src/native.rs. The host already owns these pipes.
            var result = await sandbox.ExecuteAsync(args[4..], Environment.CurrentDirectory,
                SpawnStdio.Inherit, child => child.WaitAsync());
            if (!result.TimedOut) return result.ExitCode;
            Console.Error.WriteLine("MXC command timed out.");
            return 124;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("[heron-mxc] " + error.Message);
            return 125;
        }
    }
}
