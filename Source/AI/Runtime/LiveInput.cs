using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using System.Security.Cryptography;
using System.Text.Json;

// Only the foreground agent owns the interactive input stream. A fresh challenge
// keeps a queued steering line from being interpreted as consent to a future call.
internal sealed class LiveInput(TurnStore store, CancellationToken token, ITurnChannel? browser = null)
{
    private sealed record Target(MessageInjectingChatClient Queue, AgentSession Session);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Target> _targets = new();
    private readonly object _sync = new();
    private readonly Dictionary<string, TaskCompletionSource<bool>> _decisions = [];
    private bool _closed;
    private Exception? _failure;

    public IDisposable Register(string id, string name, AIAgent agent, AgentSession session)
    {
        var queue = agent.GetService<MessageInjectingChatClient>()
            ?? throw new InvalidOperationException("MAF message injection unavailable.");
        if (!_targets.TryAdd(id, new(queue, session)))
            throw new InvalidOperationException("Duplicate live agent.");
        if (browser != null) browser.Register(id, name, this);
        else if (id == "main") Start();
        else Console.Error.WriteLine($"[MAF] {name} /steer {id} <message>");
        return new Registration(() =>
        {
            _targets.TryRemove(id, out _);
            browser?.Unregister(id);
        });
    }

    private sealed class Registration(Action remove) : IDisposable
    {
        public void Dispose() => remove();
    }

    public async Task<bool> HasPendingAsync(string id) =>
        _targets.TryGetValue(id, out var target) &&
        (await target.Queue.GetPendingMessagesAsync(target.Session, token)).Count > 0;

    public async Task<bool> SteerAsync(string id, ChatMessage message)
    {
        if (!_targets.TryGetValue(id, out var target)) return false;
        store.MarkInteractive();
        await target.Queue.EnqueueMessagesAsync(target.Session, [message], token);
        return true;
    }

    private void Start()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                while (Console.ReadLine() is { } line)
                {
                    token.ThrowIfCancellationRequested();
                    if (line.StartsWith("/approve ") || line.StartsWith("/deny "))
                    {
                        lock (_sync)
                        {
                            if (_decisions.TryGetValue(line[(line.IndexOf(' ') + 1)..], out var decision))
                                decision.TrySetResult(line.StartsWith("/approve ", StringComparison.Ordinal));
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(line))
                    {
                        var id = "main";
                        var text = line;
                        if (line == "/steer" || line.StartsWith("/steer ", StringComparison.Ordinal))
                        {
                            var parts = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length != 3) { Console.Error.WriteLine("[MAF] /steer <id> <message>"); continue; }
                            (id, text) = (parts[1], parts[2]);
                        }
                        if (!await SteerAsync(id, new(ChatRole.User, text)))
                        {
                            Console.Error.WriteLine("[MAF] unknown or finished agent");
                            continue;
                        }
                        Console.Error.WriteLine($"[MAF] instruction queued {id}");
                    }
                }
            }
            catch (Exception error) { _failure = error; }
            finally
            {
                lock (_sync)
                {
                    _closed = true;
                    foreach (var pending in _decisions.Values) pending.TrySetResult(false);
                }
            }
        });
    }

    public async Task<bool> Decide(ToolApprovalRequestContent request, TargetAgent? child, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.ToolCall is not FunctionCallContent call ||
            call.Name == "run_skill_script" && browser is not BrowserRun { FullAccess: true }) return false;
        if (browser != null)
        {
            var granted = await browser.ApproveAsync(call, child, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (granted) store.MarkInteractive();
            return granted;
        }
        var challenge = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync)
        {
            if (_failure != null) throw new InvalidOperationException("Input failed.", _failure);
            if (_closed) return false;
            _decisions.Add(challenge, decision);
            Console.Error.WriteLine($"[MAF] {JsonSerializer.Serialize(new { child, call.Name, call.Arguments })}");
            Console.Error.WriteLine($"[MAF] /approve {challenge} | /deny {challenge}");
        }
        try
        {
            var approved = await decision.Task.WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (approved) store.MarkInteractive();
            return approved;
        }
        finally { lock (_sync) _decisions.Remove(challenge); }
    }
}
