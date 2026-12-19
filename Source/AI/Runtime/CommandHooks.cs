using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

// Codex command hook wire format. Only the host chooses the trusted configuration.
// Never discover executable hooks from a workspace or from another agent's home.
internal sealed class CommandHooks
{
    private sealed record Handler(string Type, string Command, int Timeout = 10);
    private sealed record Group(Handler[] Hooks, string? Matcher);
    private readonly Dictionary<string, Group[]> _events;
    private readonly string _directory;
    private readonly Headless _run;
    private readonly TurnStore _store;

    private CommandHooks(string path, Headless run, TurnStore store)
    {
        _directory = Path.GetDirectoryName(path)!;
        _run = run;
        _store = store;
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        _events = doc.RootElement.GetProperty("hooks").Deserialize<Dictionary<string, Group[]>>(Bridge.Json)
            ?? throw new JsonException("Invalid hooks.json");
    }

    public static CommandHooks? Load(Headless? run, TurnStore store)
    {
        var path = Environment.GetEnvironmentVariable("HERON_MAF_HOOKS");
        if (run == null || string.IsNullOrWhiteSpace(path)) return null;
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("HERON_MAF_HOOKS requires an absolute path.");
        return new(path, run, store);
    }

    public AIAgent Attach(AIAgent agent, string id, string role) =>
        agent.AsBuilder().Use(async (AIAgent _, FunctionInvocationContext context,
            Func<FunctionInvocationContext, CancellationToken, ValueTask<object?>> next, CancellationToken token) =>
        {
            var call = context.CallContent;
            if (!await Emit("PreToolUse", token, id, role, call))
                return "Tool denied by PreToolUse hook.";
            var result = await next(context, token);
            await Emit("PostToolUse", token, id, role, call, response: result);
            return result;
        }).Build();

    public async Task<bool> Emit(string name, CancellationToken token, string id = "main", string? role = null,
        FunctionCallContent? call = null, string? prompt = null, string? answer = null, object? response = null,
        string? source = null)
    {
        if (!_events.TryGetValue(name, out var groups)) return true;
        var tool = call?.Name is "run_shell" or "exec_command" or "write_stdin" ? "Bash" : call?.Name;
        var arguments = call?.Arguments;
        if (call?.Name == "exec_command" && arguments?.TryGetValue("cmd", out var command) == true)
            arguments = new Dictionary<string, object?>(arguments) { ["command"] = command };
        var match = tool ?? source ?? (id == "main" ? null : role);
        var blocking = name is "UserPromptSubmit" or "PreToolUse" or "PermissionRequest";
        string? input = null;
        foreach (var group in groups)
        {
            if (match != null && group.Matcher is { Length: > 0 } pattern && pattern != "*" &&
                !Regex.IsMatch(match, pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))) continue;
            foreach (var hook in group.Hooks)
            {
                if (hook.Type != "command") continue;
                // A command can have side effects. Do not re-run it after an interrupted turn.
                _store.MarkInteractive();
                try
                {
                    input ??= JsonSerializer.Serialize(new
                    {
                        hook_event_name = name, session_id = _run.SessionID, turn_id = _run.TurnID,
                        cwd = _run.Workspace, model = _run.Provider.Model, transcript_path = (string?)null,
                        agent_id = id, agent_type = role, source, prompt, last_assistant_message = answer,
                        tool_name = tool, tool_use_id = call?.CallId, tool_input = arguments, tool_response = response
                    }, Bridge.Json);
                    var (code, output) = await Execute(hook, input, token);
                    if (blocking && code == 2) return false;
                    if (code != 0 || string.IsNullOrWhiteSpace(output) || !blocking) continue;
                    using var doc = JsonDocument.Parse(output);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("decision", out var decision) && decision.GetString() == "block") return false;
                    if (root.TryGetProperty("hookSpecificOutput", out var specific) &&
                        specific.TryGetProperty("hookEventName", out var kind) && kind.GetString() == name &&
                        (specific.TryGetProperty("permissionDecision", out var permission) && permission.GetString() == "deny" ||
                         specific.TryGetProperty("decision", out var d) && d.TryGetProperty("behavior", out var behavior) &&
                         behavior.GetString() == "deny")) return false;
                }
                catch (Exception e) when (!token.IsCancellationRequested &&
                    e is IOException or JsonException or InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception)
                {
                    Console.Error.WriteLine($"Hook {name} failed ({e.GetType().Name}).");
                }
            }
        }
        return true;
    }

    private async Task<(int Code, string Output)> Execute(Handler hook, string input, CancellationToken token)
    {
        var windows = OperatingSystem.IsWindows();
        var start = new ProcessStartInfo(windows ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh")
        {
            WorkingDirectory = _directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        if (windows) start.Arguments = "/d /s /c \"" + hook.Command + "\"";
        else { start.ArgumentList.Add("-c"); start.ArgumentList.Add(hook.Command); }
        start.Environment.Clear();
        foreach (var key in LocalShell.EnvironmentKeys)
            if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(hook.Timeout, 1, 60)));
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Hook did not start.");
        try
        {
            var output = MXCSandbox.CaptureAsync(process.StandardOutput.BaseStream, deadline.Token);
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, deadline.Token);
            try { await process.StandardInput.WriteLineAsync(input.AsMemory(), deadline.Token); process.StandardInput.Close(); }
            catch (IOException) { /* A handler may exit without reading stdin. */ }
            await Task.WhenAll(output, errors, process.WaitForExitAsync(deadline.Token)).WaitAsync(deadline.Token);
            return (process.ExitCode, await output);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }
}
