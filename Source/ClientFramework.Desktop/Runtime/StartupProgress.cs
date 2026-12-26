using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace Heron.ClientFramework.Runtime;

/// <summary>One measured step or plugin during desktop host startup.</summary>
public readonly record struct StartupTimingEntry(
    string Category,
    string Id,
    string Name,
    long ElapsedMs,
    bool Succeeded = true,
    string? Error = null);

/// <summary>Receives live startup stage updates and per-item timing measurements.</summary>
public interface IStartupProgress
{
    void Report(string status, double progress, string? detail = null);
    void RecordTiming(StartupTimingEntry entry);
}

/// <summary>Aggregated timing breakdown produced at the end of host startup.</summary>
public sealed class StartupTimingReport(long totalElapsedMs, IReadOnlyList<StartupTimingEntry> entries)
{
    public long TotalElapsedMs { get; } = totalElapsedMs;
    public IReadOnlyList<StartupTimingEntry> Entries { get; } = entries;

    public string FormatSummary()
    {
        var plugins = Entries
            .Where(e => string.Equals(e.Category, "plugin", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.ElapsedMs)
            .ToArray();
        var stages = Entries
            .Where(e => !string.Equals(e.Category, "plugin", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var stageText = stages.Length == 0
            ? "none"
            : string.Join(", ", stages.Select(s => $"{s.Id}={s.ElapsedMs}ms"));
        var pluginText = plugins.Length == 0
            ? "none"
            : string.Join(", ", plugins.Select(p => p.Succeeded ? $"{p.Id}={p.ElapsedMs}ms" : $"{p.Id}={p.ElapsedMs}ms(failed)"));
        return $"Startup completed in {TotalElapsedMs}ms | stages=[{stageText}] | plugins(desc)=[{pluginText}]";
    }
}

public static class StartupProgressExtensions
{
    /// <summary>Reports progress and yields one UI render pass so the splash window repaints before synchronous work.</summary>
    public static async Task ReportAndYieldAsync(this IStartupProgress? progress, string status, double value, string? detail = null)
    {
        if (progress is null) return;
        progress.Report(status, value, detail);
        if (Dispatcher.UIThread.CheckAccess())
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        else
            await Task.Yield();
    }
}
