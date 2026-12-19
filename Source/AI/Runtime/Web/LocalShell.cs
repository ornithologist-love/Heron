using System.Diagnostics;

// Only selected explicitly for a confirmed local Web session. A failed MXC
// launch always fails the restricted command and never reaches this executor.
internal sealed class LocalShell(string workspace)
{
    internal static readonly HashSet<string> EnvironmentKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "SystemRoot",
        "TEMP", "TMP", "TMPDIR", "LANG", "ProgramFiles", "ComSpec", "PATHEXT", "WINDIR", "SystemDrive"
    };

    internal Process Start(string command, string? workdir = null)
    {
        var argv = MXCSandbox.Arguments(command, pipedInput: true);
        var start = new ProcessStartInfo(argv[0])
        {
            WorkingDirectory = string.IsNullOrWhiteSpace(workdir) ? workspace : Path.GetFullPath(workdir, workspace),
            UseShellExecute = false, CreateNoWindow = true,
            StandardInputEncoding = new System.Text.UTF8Encoding(false),
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in argv.Skip(1)) start.ArgumentList.Add(arg);
        // Keep model credentials, runtime grants and the host control token out of child environments.
        start.Environment.Clear();
        foreach (var key in EnvironmentKeys)
            if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
        return Process.Start(start) ?? throw new InvalidOperationException("本机命令启动失败。");
    }

    public async Task<string> RunShellAsync(string command, CancellationToken cancellationToken, string? workdir = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var child = Start(command, workdir);
        try
        {
            child.StandardInput.Close();
            var stdout = Task.Run(() => MXCSandbox.CaptureAsync(child.StandardOutput.BaseStream, timeout.Token));
            var stderr = Task.Run(() => MXCSandbox.CaptureAsync(child.StandardError.BaseStream, timeout.Token));
            await Task.WhenAll(child.WaitForExitAsync(timeout.Token), stdout, stderr).WaitAsync(timeout.Token);
            return $"exit_code={child.ExitCode} timed_out=False\n{stdout.Result}" +
                (stderr.Result.Length == 0 ? "" : "\nstderr:\n" + stderr.Result);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return "exit_code=-1 timed_out=True";
        }
        finally
        {
            if (!child.HasExited)
            {
                try { child.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (child.HasExited) { }
            }
        }
    }
}
