using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Heron.Perforce;
using Perforce.P4;
using PerforceException = Perforce.P4.P4Exception;

namespace Heron.Perforce.Net;

internal sealed record P4NetRun(bool Success, P4FailureKind Kind, string Detail,
    IReadOnlyList<string> Info, string Text, IReadOnlyList<TaggedObject> Tagged)
{
    public static P4NetRun Ok(IReadOnlyList<string> info, string text, IReadOnlyList<TaggedObject> tagged) =>
        new(true, P4FailureKind.None, "", info, text, tagged);
    public static P4NetRun Fail(P4FailureKind kind, string detail, IReadOnlyList<string> info) =>
        new(false, kind, detail, info, "", []);
    public IReadOnlyList<string> Lines(params string[] ignored) => Info.Concat(Split(Text))
        .Where(line => line.Length > 0 && !ignored.Any(ignore => line.Contains(ignore, StringComparison.OrdinalIgnoreCase))).ToArray();
    public static IReadOnlyList<string> Split(string text) =>
        text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
/// <summary>Owns creation, execution and disposal of one SDK connection on one thread.</summary>
internal sealed class P4NetSession : IDisposable
{
    private const int StreamingInfoCharacters = 64 * 1024;
    private const int StreamingInfoLines = 256;
    private readonly BlockingCollection<PumpItem> _queue = new();
    private readonly Thread _pump;
    private readonly TimeSpan _timeout;
    private readonly CancellationTokenSource _shutdown = new();
    private P4Server? _server;
    private int _reconnectRequested;
    private int _disposed;
    private sealed class PumpItem(Func<CancellationToken, P4NetRun> work, CancellationToken token)
    {
        internal Func<CancellationToken, P4NetRun> Work { get; } = work;
        internal CancellationToken Token { get; } = token;
        internal TaskCompletionSource<P4NetRun> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationTokenRegistration Registration;
        internal int State; // 0 queued, 1 executing, 2 cancelled before execution
        internal void CancelQueued()
        {
            if (Interlocked.CompareExchange(ref State, 2, 0) == 0) Completion.TrySetCanceled(Token);
        }
    }

    private P4NetSession(TimeSpan timeout)
    {
        _timeout = timeout;
        _pump = new Thread(Pump) { IsBackground = true, Name = "P4.NET session" };
        _pump.Start();
    }

    public static P4NetSession Open(TimeSpan timeout) => new(timeout);

    public void Invalidate() => Interlocked.Exchange(ref _reconnectRequested, 1);

    private P4Server Server(P4CallContext context)
    {
        if (Interlocked.Exchange(ref _reconnectRequested, 0) != 0) ResetServer();
        if (_server is not null)
        {
            _server.CurrentWorkingDirectory = context.WorkingDirectory;
            return _server;
        }
        // Native configuration resolution is read-only; never persist settings during a probe.
        // The seven-argument overload performs an explicit trust connection, not
        // environment/config resolution. Repair probes use an explicit endpoint/user;
        // ordinary calls still resolve the environment. Never pass null trust parameters.
        _server = context.User is not null && context.Port is not null
            ? new P4Server(context.Port, context.User, null, context.Client)
            : new P4Server(context.WorkingDirectory);
        if (context.User is not null && context.Port is not null)
        {
            _server.CurrentWorkingDirectory = context.WorkingDirectory;
            _server.User = context.User;
            _server.Port = context.Port;
        }
        if (context.Client is { Length: > 0 } client)
            _server.Client = client;
#pragma warning disable CS0618
        _server.RunCmdTimout = _timeout;
#pragma warning restore CS0618
        // Never accept credentials/fingerprints or launch an interactive prompt.
        _server.PromptHandler = (_, _, _) => "";
        return _server;
    }

    public Task<P4NetRun> RunAsync(P4CallContext context, string command, IReadOnlyList<string> arguments, Action<string>? onInfo,
        CancellationToken token, bool tagged = true, Action<TaggedObject>? onTagged = null, bool captureResults = true,
        bool requireExistingFiles = false) =>
        Enqueue(active => Execute(context, command, arguments, onInfo, active, tagged, onTagged,
            captureResults: captureResults, requireExistingFiles: requireExistingFiles), token);

    public Task<P4NetRun> CreateClientAsync(P4CallContext context, string specForm, CancellationToken token) =>
        Enqueue(active => Execute(context, "client", ["-i"], null, active, true, null, specForm), token);

    public Task<P4NetRun> ReconnectAsync(CancellationToken token) => Enqueue(active =>
    {
        active.ThrowIfCancellationRequested();
        ResetServer();
        return P4NetRun.Ok([], "", []);
    }, token);

    private Task<P4NetRun> Enqueue(Func<CancellationToken, P4NetRun> work, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var item = new PumpItem(work, token);
        item.Registration = token.Register(item.CancelQueued);
        try { _queue.Add(item, token); }
        catch { item.Registration.Dispose(); throw; }
        return item.Completion.Task;
    }

    private void Pump()
    {
        try
        {
            // TryTake clears the previous item before blocking; a consuming iterator retains its Current.
            while (_queue.TryTake(out var item, Timeout.Infinite))
                ExecuteQueued(item);
        }
        finally
        {
            ResetServer();
        }
    }

    // Completed commands and their result graphs must leave the worker stack before it waits again.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ExecuteQueued(PumpItem item)
    {
        var execute = Interlocked.CompareExchange(ref item.State, 1, 0) == 0;
        item.Registration.Dispose();
        if (!execute) return;
        using var active = CancellationTokenSource.CreateLinkedTokenSource(item.Token, _shutdown.Token);
        try
        {
            active.Token.ThrowIfCancellationRequested();
            var result = item.Work(active.Token);
            active.Token.ThrowIfCancellationRequested();
            // A failed native command can leave the bridge unusable even after the
            // network recovers. Keep the serial queue, but rebuild its connection.
            if (!result.Success) ResetServer();
            item.Completion.TrySetResult(result);
        }
        catch (OperationCanceledException) when (active.IsCancellationRequested)
        {
            ResetServer();
            item.Completion.TrySetCanceled(item.Token.IsCancellationRequested ? item.Token : _shutdown.Token);
        }
        catch (PerforceException ex)
        {
            ResetServer();
            if (active.IsCancellationRequested)
                item.Completion.TrySetCanceled(item.Token.IsCancellationRequested ? item.Token : _shutdown.Token);
            else
                item.Completion.TrySetResult(P4NetRun.Fail(P4Failure.Classify(1, "", ex.Message), ex.Message, []));
        }
        catch (Exception ex) { ResetServer(); item.Completion.TrySetException(ex); }
    }

    // Only called by the owning worker, after command callbacks have been detached.
    private void ResetServer()
    {
        var previous = _server;
        _server = null;
        try { previous?.Dispose(); }
        catch (PerforceException) { }
    }

    private P4NetRun Execute(P4CallContext context, string command, IReadOnlyList<string> arguments, Action<string>? onInfo,
        CancellationToken token, bool tagged, Action<TaggedObject>? onTagged, string? input = null, bool captureResults = true,
        bool requireExistingFiles = false)
    {
        bool IsBenign(string errors) =>
            !(requireExistingFiles && errors.Contains("no such file(s)", StringComparison.OrdinalIgnoreCase))
            && P4ProtocolTolerance.IsBenign(errors);
        token.ThrowIfCancellationRequested();
        var server = Server(context);
        var commandId = server.getCmdId();
        var info = new Queue<string>();
        var infoCharacters = 0;
        var outputGate = new object();
        P4Server.InfoResultsDelegate infoHandler = (id, _, _, message) =>
        {
            if (id != commandId || string.IsNullOrWhiteSpace(message)) return;
            lock (outputGate)
            {
                var retained = !captureResults && message.Length > StreamingInfoCharacters
                    ? message[^StreamingInfoCharacters..] : message;
                info.Enqueue(retained);
                if (!captureResults)
                {
                    infoCharacters += retained.Length;
                    while (info.Count > StreamingInfoLines || infoCharacters > StreamingInfoCharacters)
                        infoCharacters -= info.Dequeue().Length;
                }
                onInfo?.Invoke(message);
            }
        };
        P4Server.TaggedOutputDelegate taggedHandler = (id, _, record) =>
        {
            if (id == commandId)
                lock (outputGate) onTagged?.Invoke(record);
        };
        server.InfoResultsReceived += infoHandler;
        server.TaggedOutputReceived += taggedHandler;
        // Registration belongs only to this active command; queued cancellation never touches another request.
        using var cancellation = token.Register(() =>
        {
            try { server.CancelCommand(commandId); }
            catch (PerforceException) { }
            catch (InvalidOperationException) { }
        });
        try
        {
            if (input is not null) server.SetDataSet(commandId, input);
            token.ThrowIfCancellationRequested();
            var args = arguments.ToArray();
            var success = server.RunCommand(command, commandId, tagged, args, args.Length);
            token.ThrowIfCancellationRequested();
            var errors = Join(server.GetErrorResults(commandId));
            // Streaming consumers already retained their typed result. Do not materialize another full SDK copy.
            var text = captureResults ? server.GetTextResults(commandId) ?? "" : "";
            var records = captureResults ? server.GetTaggedOutput(commandId)?.Cast<TaggedObject>().ToArray() ?? [] : [];
            if ((success && errors.Length == 0) || IsBenign(errors))
                return P4NetRun.Ok(info.ToArray(), text, records);
            return P4NetRun.Fail(P4Failure.Classify(1, string.Join("\n", info), errors), errors, info.ToArray());
        }
        catch (PerforceException ex)
        {
            token.ThrowIfCancellationRequested();
            var errors = ex.Message + "\n" + Join(ex.Details);
            if (IsBenign(errors)) return P4NetRun.Ok(info.ToArray(), "", []);
            return P4NetRun.Fail(P4Failure.Classify(1, string.Join("\n", info), errors), errors.Trim(), info.ToArray());
        }
        finally
        {
            // Finish any cancellation callback before releasing the native connection.
            cancellation.Dispose();
            server.InfoResultsReceived -= infoHandler;
            server.TaggedOutputReceived -= taggedHandler;
            // The bridge itself buffers native results. Do not keep a large completed command alive until the next call.
            if (!captureResults) ResetServer();
        }
    }

    private static string Join(P4ClientErrorList? errors) => errors is null ? "" :
        string.Join("\n", errors.Select(error => error.ErrorMessage).Where(message => !string.IsNullOrWhiteSpace(message)));
    private static string Join(P4ClientInfoMessageList? details) => details is null ? "" :
        string.Join("\n", details.Select(detail => detail.Message).Where(message => !string.IsNullOrWhiteSpace(message)));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _queue.CompleteAdding();
        foreach (var item in _queue.ToArray()) item.CancelQueued();
        _shutdown.Cancel();
        // Native objects and the queue remain alive until the pump has acknowledged cancellation.
        if (Thread.CurrentThread != _pump)
        {
            _pump.Join();
            _queue.Dispose();
            _shutdown.Dispose();
        }
    }
}
