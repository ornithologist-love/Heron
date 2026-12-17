using System.Diagnostics;
using System.Text;

// Owned by one local chat, never serialized into its transcript or inherited by forks.
internal sealed class ShellJobs(string workspace)
{
    private readonly Dictionary<string, Job> _jobs = new();
    private bool _closed;

    internal async Task<string> Run(string command, bool background, string turn, CancellationToken token)
    {
        Job job;
        lock (_jobs)
        {
            token.ThrowIfCancellationRequested();
            if (_closed) throw new UnauthorizedAccessException();
            if (_jobs.Values.Count(j => !j.Done.IsCompleted) >= 8)
                return "Too many running shell jobs. Use shell_job to list or cancel.";
            job = new Job(new LocalShell(workspace).Start(command), turn);
            _jobs.Add(job.ID, job);
        }
        try
        {
            if (!background) await job.Wait(30, token);
            var result = job.Report(out var finished);
            lock (_jobs)
            {
                if (finished) _jobs.Remove(job.ID);
                foreach (var old in _jobs.Values.Where(j => j.Done.IsCompleted).OrderByDescending(j => j.CompletedAt).Skip(8).ToArray())
                    _jobs.Remove(old.ID);
            }
            return result;
        }
        catch (OperationCanceledException) { job.Stop(); throw; }
    }

    internal async Task<string> Manage(string id = "", bool cancel = false, int waitSeconds = 0,
        CancellationToken cancellationToken = default)
    {
        Job job;
        lock (_jobs)
        {
            if (_closed) throw new UnauthorizedAccessException();
            if (string.IsNullOrEmpty(id)) return string.Join("\n", _jobs.Values.Select(j => j.Status));
            if (!_jobs.TryGetValue(id, out job!)) return "Unknown shell job.";
        }
        if (cancel) job.Stop();
        await job.Wait(cancel ? 5 : Math.Clamp(waitSeconds, 0, 30), cancellationToken);
        return job.Report(out _);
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
        private readonly StringBuilder _output = new();
        private bool _truncated, _cancelled;
        private string? _exit;
        public string ID { get; } = Guid.NewGuid().ToString("N");
        public string Turn { get; }
        public Task Done { get; }
        public long CompletedAt { get; private set; }
        public string Status { get { lock (_output) return $"job_id={ID} {_exit ?? "running"}"; } }

        public Job(Process process, string turn)
        {
            _process = process;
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

        public async Task Wait(int seconds, CancellationToken token)
        {
            if (seconds == 0) return;
            try { await Done.WaitAsync(TimeSpan.FromSeconds(seconds), token); }
            catch (TimeoutException) { }
        }

        public string Report(out bool finished)
        {
            lock (_output)
            {
                finished = _exit != null;
                return (_exit ?? Status) + "\n" + (_truncated ? "[truncated]\n" : "") + _output;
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
                    _truncated = true;
                }
            }
        }

        private async Task Observe()
        {
            string result;
            try
            {
                _process.StandardInput.Close();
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
                _process.Dispose();
            }
        }
    }
}
