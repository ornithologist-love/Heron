using System.Diagnostics;
using System.Text;

// Owned by one local chat, never serialized into its transcript or inherited by forks.
internal sealed class ShellJobs(string workspace)
{
    private readonly Dictionary<int, Job> _jobs = new();
    private bool _closed;

    internal async Task<string> Run(string cmd, string? workdir, int yieldMs, int? maxTokens, string turn, CancellationToken token)
    {
        Job job;
        lock (_jobs)
        {
            token.ThrowIfCancellationRequested();
            if (_closed) throw new UnauthorizedAccessException();
            if (_jobs.Values.Count(j => !j.Done.IsCompleted) >= 8)
                return "Too many running commands. Poll session_id 0 with write_stdin to list sessions.";
            int id;
            do { id = Random.Shared.Next(10000, 100000000); } while (_jobs.ContainsKey(id));
            job = new Job(id, new LocalShell(workspace).Start(cmd, workdir), turn);
            _jobs.Add(job.ID, job);
        }
        try
        {
            return await Read(job, yieldMs, maxTokens, token);
        }
        catch (OperationCanceledException) { job.Stop(); throw; }
    }

    internal async Task<string> WriteStdin(int session_id, string chars, int yield_time_ms = 1000,
        int? max_output_tokens = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Job job;
        lock (_jobs)
        {
            if (_closed) throw new UnauthorizedAccessException();
            if (session_id == 0 && chars == "") return string.Join("\n", _jobs.Values.Select(j => j.Status));
            if (!_jobs.TryGetValue(session_id, out job!)) return "Unknown shell session.";
        }
        if (chars == "\u0003")
        {
            job.Stop();
            yield_time_ms = 5000;
        }
        else if (chars.Length > 0)
        {
            if (chars.Length > 65536) return "Input exceeds 65536 characters. Send smaller chunks.";
            await job.Write(chars, cancellationToken);
        }
        return await Read(job, yield_time_ms, max_output_tokens, cancellationToken);
    }

    private async Task<string> Read(Job job, int yieldMs, int? maxTokens, CancellationToken token)
    {
        if (yieldMs > 0)
        {
            try { await job.Done.WaitAsync(TimeSpan.FromMilliseconds(Math.Min(yieldMs, 30000)), token); }
            catch (TimeoutException) { }
        }
        token.ThrowIfCancellationRequested();
        lock (_jobs)
        {
            if (_closed) throw new UnauthorizedAccessException();
            var result = job.Report(maxTokens, out var finished);
            if (finished) _jobs.Remove(job.ID);
            foreach (var old in _jobs.Values.Where(j => j.Done.IsCompleted).OrderByDescending(j => j.CompletedAt).Skip(8).ToArray())
                _jobs.Remove(old.ID);
            return result;
        }
    }

    // Approximate the requested output budget without splitting a UTF-8 character.
    private static int ChunkLength(ReadOnlySpan<char> text, int? maxTokens)
    {
        int remaining = Math.Clamp(maxTokens ?? 4096, 1, 16384) * 4, length = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            remaining -= rune.Utf8SequenceLength;
            if (remaining < 0) break;
            length += rune.Utf16SequenceLength;
        }
        return length;
    }

    internal static string Limit(string result, int? maxTokens)
    {
        var start = result.IndexOf('\n') + 1;
        if (start == 0) return result;
        var end = start + ChunkLength(result.AsSpan(start), maxTokens);
        return end == result.Length ? result : result[..end] + "\n[truncated]";
    }

    internal void Stop(string? turn = null)
    {
        lock (_jobs)
        {
            if (turn == null) _closed = true;
            foreach (var job in _jobs.Values)
                if (turn == null || job.Turn == turn) job.Stop();
        }
    }

    private sealed class Job
    {
        private readonly Process _process;
        private readonly Stream _input;
        private readonly SemaphoreSlim _writer = new(1, 1);
        private readonly StringBuilder _output = new();
        private bool _truncated, _cancelled;
        private string? _exit;
        public int ID { get; }
        public string Turn { get; }
        public Task Done { get; }
        public long CompletedAt { get; private set; }
        public string Status { get { lock (_output) return $"session_id={ID} {_exit ?? "running"}"; } }

        public Job(int id, Process process, string turn)
        {
            ID = id;
            _process = process;
            _input = process.StandardInput.BaseStream;
            Turn = turn;
            Done = Task.Run(Observe);
        }

        public void Stop()
        {
            lock (_output)
            {
                if (_exit != null || _cancelled) return;
                try
                {
                    if (!_process.HasExited) _process.Kill(entireProcessTree: true);
                    _cancelled = true;
                }
                catch (InvalidOperationException) when (_process.HasExited) { }
            }
        }

        public async Task Write(string chars, CancellationToken token)
        {
            await _writer.WaitAsync(token);
            try
            {
                if (chars == "\u0004") _input.Close();
                else
                {
                    // A child that never reads must not block the agent indefinitely.
                    await WriteAndFlush(chars, token).WaitAsync(TimeSpan.FromSeconds(5), token);
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                lock (_output) _output.AppendLine("[stdin closed]");
            }
            catch (TimeoutException)
            {
                Stop();
                lock (_output) _output.AppendLine("[stdin blocked; command stopped]");
            }
            catch (OperationCanceledException) { Stop(); throw; }
            finally { _writer.Release(); }
        }

        private async Task WriteAndFlush(string chars, CancellationToken token)
        {
            await _input.WriteAsync(Encoding.UTF8.GetBytes(chars).AsMemory(), token);
            await _input.FlushAsync(token);
        }

        public string Report(int? maxTokens, out bool finished)
        {
            lock (_output)
            {
                var text = _output.ToString();
                var length = ChunkLength(text, maxTokens);
                _output.Remove(0, length);
                finished = _exit != null && _output.Length == 0;
                var status = finished ? _exit : Status + (_output.Length > 0 ? " more_output=True" : "");
                var skipped = _truncated ? "[truncated]\n" : "";
                _truncated = false;
                return status + "\n" + skipped + text[..length];
            }
        }

        private async Task Drain(Stream stream, bool error)
        {
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var buffer = new char[4096];
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory())) > 0)
            {
                lock (_output)
                {
                    if (error) _output.Append("\nstderr:\n");
                    _output.Append(buffer, 0, count);
                    if (_output.Length <= 65536) continue;
                    _output.Remove(0, _output.Length - 65536);
                    if (char.IsLowSurrogate(_output[0])) _output.Remove(0, 1);
                    _truncated = true;
                }
            }
        }

        private async Task Observe()
        {
            string result;
            try
            {
                await Task.WhenAll(Task.Run(() => Drain(_process.StandardOutput.BaseStream, false)),
                    Task.Run(() => Drain(_process.StandardError.BaseStream, true)), _process.WaitForExitAsync());
                result = $"exit_code={_process.ExitCode} timed_out=False";
            }
            catch (Exception ex)
            {
                Stop();
                result = $"exit_code=-1 error={ex.GetType().Name}";
            }
            lock (_output)
            {
                _exit = _cancelled ? result + " cancelled=True" : result;
                CompletedAt = Stopwatch.GetTimestamp();
                _input.Dispose();
                _process.Dispose();
            }
        }
    }
}
