using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Porta.Pty;

// One inventory per live chat. Only the local interactive workbench can use it.
// Tab switches retain a process, while revoking full access tears it down.
internal sealed class WebTerminals
{
    private const int MaxInput = 32 * 1024, MaxBuffer = 256 * 1024, MaxCols = 500, MaxRows = 200;
    private sealed record Request(string? Id, int Cols, int Rows, string? ShellPath, string? Data, long Offset, string? Title);
    private sealed record Shell(string Path, string Name, string[] Args);
    private static readonly HashSet<string> TerminalEnvironmentKeys = new(LocalShell.EnvironmentKeys, StringComparer.OrdinalIgnoreCase)
    {
        "ProgramFiles(x86)", "ProgramData", "PSModulePath", "USERNAME", "COMPUTERNAME", "HOMEDRIVE", "HOMEPATH"
    };
    private readonly Dictionary<string, Terminal> _items = [];

    private static Shell[] DiscoverShells()
    {
        var result = new List<Shell>(3);
        if (FindPowerShell7() is { } pwsh) result.Add(new Shell(pwsh, "PowerShell 7", ["-NoLogo"]));
        if (FindWindowsPowerShell() is { } powershell) result.Add(new Shell(powershell, "PowerShell", ["-NoLogo"]));
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        if (File.Exists(cmd)) result.Add(new Shell(cmd, "cmd", ["/d"]));
        if (result.Count == 0) result.Add(new Shell(cmd, "cmd", ["/d"]));
        return [.. result];
    }

    private static string? FindPowerShell7()
    {
        var candidates = new List<string>();
        foreach (var root in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        })
        {
            if (!string.IsNullOrWhiteSpace(root))
                candidates.Add(Path.Combine(root, "PowerShell", "7", "pwsh.exe"));
        }
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
            candidates.Add(Path.Combine(localAppData, "Microsoft", "WindowsApps", "pwsh.exe"));
        return FirstExistingExecutable(candidates, "pwsh.exe");
    }

    private static string? FindWindowsPowerShell()
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(Environment.SystemDirectory))
            candidates.Add(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"));
        return FirstExistingExecutable(candidates, "powershell.exe");
    }

    private static string? FirstExistingExecutable(IEnumerable<string> preferred, string fileName)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in preferred)
        {
            if (TryResolveFile(candidate, seen) is { } resolved) return resolved;
        }
        var pathVar = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathVar)) return null;
        foreach (var entry in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var trimmed = entry.Trim('"');
            if (string.IsNullOrWhiteSpace(trimmed)) continue;
            if (TryResolveFile(Path.Combine(trimmed, fileName), seen) is { } resolved) return resolved;
        }
        return null;
    }

    private static string? TryResolveFile(string candidate, HashSet<string> seen)
    {
        try
        {
            var full = Path.GetFullPath(candidate);
            if (!seen.Add(full)) return null;
            return File.Exists(full) ? full : null;
        }
        catch (Exception) { return null; }
    }

    public void CloseAll()
    {
        foreach (var terminal in _items.Values) terminal.Dispose();
        _items.Clear();
    }

    public static void Register(WebApplication app, WebSettings settings, Func<string, WebChat> open, Workspaces workspaces)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763) || settings.GatewayOnly) return;
        app.MapPost("/api/terminals/{sessionId}/{method}", (HttpContext context, string sessionId, string method,
            Request input, CancellationToken token) =>
        {
            HostFeatures.Local(settings, context.Request);
            WorkspaceFiles.Local(context);
            var chat = open(sessionId);
            lock (workspaces.Sync)
            lock (chat.Sync)
            {
                var doc = chat.Document;
                if (doc.Archived || doc.Deleted || chat.RequestPermission(context.Request) != WebChat.FullAccess ||
                    !workspaces.List().Any(w => w.Path == doc.Workspace)) throw new UnauthorizedAccessException();
                return chat.Terminals.Invoke(method, input, doc.Workspace, token);
            }
        });
    }

    private async Task<IResult> Invoke(string method, Request input, string cwd, CancellationToken token)
    {
        var shells = DiscoverShells();
        switch (method)
        {
            case "environment": return Results.Json(new { cwd, maxCols = MaxCols, maxRows = MaxRows,
                maxInputBytes = MaxInput, maxBufferedBytes = MaxBuffer, scrollback = 2000 });
            case "shells": return Results.Json(shells);
            case "list": return Results.Json(_items.Values.Select(t => t.Info()).ToArray());
        }
        if (!Guid.TryParseExact(input.Id, "D", out _)) throw new ArgumentException("终端 ID 无效。");
        var id = input.Id;
        if (method is "create" or "resize" && (input.Cols is < 1 or > MaxCols || input.Rows is < 1 or > MaxRows))
            throw new ArgumentException("终端尺寸无效。");
        if (method == "close")
        {
            if (_items.Remove(id, out var closed)) closed.Dispose();
            return Results.NoContent();
        }
        if (!_items.TryGetValue(id, out var terminal))
        {
            if (method != "create") throw new KeyNotFoundException();
            if (_items.Count >= 8) throw new InvalidOperationException("当前会话已有 8 个终端。");
            var shell = string.IsNullOrWhiteSpace(input.ShellPath)
                ? shells[0]
                : shells.FirstOrDefault(s => string.Equals(s.Path, input.ShellPath, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ArgumentException("未知终端。");
            terminal = new Terminal(id, shell, WorkspaceFiles.Resolve(cwd, "."), input.Cols, input.Rows);
            _items.Add(id, terminal);
        }
        switch (method)
        {
            case "create": return Results.Json(terminal.Info());
            case "rename":
                if (string.IsNullOrWhiteSpace(input.Title) || input.Title.Length > 100 || input.Title.Any(char.IsControl))
                    throw new ArgumentException("终端标题无效。");
                terminal.Rename(input.Title);
                break;
            case "read": return Results.Json(await terminal.Read(input.Offset, token));
            case "write":
                if (input.Data == null || Encoding.UTF8.GetByteCount(input.Data) > MaxInput)
                    throw new ArgumentException("终端输入无效。");
                await terminal.Write(input.Data);
                break;
            case "resize": terminal.Resize(input.Cols, input.Rows); break;
            default: throw new KeyNotFoundException();
        }
        return Results.NoContent();
    }

    private sealed class Terminal : IDisposable
    {
        private readonly string _id, _cwd;
        private readonly Shell _shell;
        private readonly IPtyConnection _pty;
        private readonly StringBuilder _buffer = new();
        private long _offset;
        private bool _closed;
        private int? _exitCode;
        private int _cols, _rows;
        private string _title;
        private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Terminal(string id, Shell shell, string cwd, int cols, int rows)
        {
            (_id, _shell, _cwd, _title, _cols, _rows) = (id, shell, cwd, shell.Name, cols, rows);
            var options = new PtyOptions
            {
                Name = shell.Name, App = shell.Path, CommandLine = shell.Args, Cwd = cwd, Cols = cols, Rows = rows,
                Environment = Environment.GetEnvironmentVariables().Keys.Cast<string>()
                    .Where(k => !TerminalEnvironmentKeys.Contains(k))
                    .ToDictionary(k => k, _ => "")
            };
            _pty = PtyProvider.SpawnAsync(options, CancellationToken.None).GetAwaiter().GetResult();
            _pty.ProcessExited += (_, e) => { lock (_buffer) { _exitCode = e.ExitCode; Notify(); } };
            _ = Task.Run(Pump);
        }

        private async Task Pump()
        {
            try
            {
                using var reader = new StreamReader(_pty.ReaderStream, Encoding.UTF8, leaveOpen: true);
                var chunk = new char[4096];
                int n;
                while ((n = await reader.ReadAsync(chunk)) > 0)
                {
                    lock (_buffer)
                    {
                        if (_closed) return;
                        _offset += n;
                        _buffer.Append(chunk, 0, n);
                        if (_buffer.Length > MaxBuffer) _buffer.Remove(0, _buffer.Length - MaxBuffer);
                        Notify();
                    }
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
            finally { lock (_buffer) { _closed = true; Notify(); } }
        }

        private void Notify()
        {
            _changed.TrySetResult();
            _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public object Info()
        {
            lock (_buffer) return new { id = _id, cwd = _cwd, title = _title, shell = _shell,
                cols = _cols, rows = _rows, state = _closed ? "exited" : "running", exitCode = _exitCode,
                origin = "user", control = "user" };
        }

        public async Task<object> Read(long offset, CancellationToken token)
        {
            Task? wait;
            lock (_buffer) wait = !_closed && offset == _offset ? _changed.Task : null;
            if (wait != null)
                try { await wait.WaitAsync(TimeSpan.FromSeconds(12), token); }
                catch (TimeoutException) { }
            lock (_buffer)
            {
                var count = (int)Math.Clamp(_offset - Math.Max(offset, 0), 0, _buffer.Length);
                return new { offset = _offset, data = _buffer.ToString(_buffer.Length - count, count),
                    closed = _closed, cols = _cols, rows = _rows, info = Info() };
            }
        }

        public void Rename(string title) { lock (_buffer) { _title = title; Notify(); } }
        public async Task Write(string data)
        {
            var bytes = Encoding.UTF8.GetBytes(data);
            await _pty.WriterStream.WriteAsync(bytes);
            await _pty.WriterStream.FlushAsync();
        }
        public void Resize(int cols, int rows)
        {
            _pty.Resize(cols, rows);
            lock (_buffer) { _cols = cols; _rows = rows; Notify(); }
        }

        public void Dispose()
        {
            lock (_buffer) { _closed = true; _buffer.Clear(); Notify(); }
            try { if (_exitCode == null) _pty.Kill(); }
            catch (InvalidOperationException) { }
            finally { _pty.Dispose(); }
        }
    }
}
