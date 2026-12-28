namespace Heron.ClientFramework.Abstractions;

public sealed record ClientAIUpdateProgress(string Stage, long Completed = 0, long Total = 0, string Detail = "");

public sealed record ClientAIUpdatePlan(
    string Mode = "host",
    string? CurrentVersion = null,
    string? AvailableVersion = null,
    string? ReleaseNotes = null,
    long? PackageSize = null,
    string? Error = null,
    bool HasUpdate = false,
    bool CanPrepareAll = false,
    bool CanUpdateHostOnly = false,
    bool IsInstalled = false);

/// <summary>The host downloads the selected release; the AI plugin safely activates it.</summary>
public interface IClientAIUpdater
{
    Task ApplyPreparedAsync(string version, CancellationToken cancellationToken);

    ClientAIUpdatePlan UpdatePlan => new();
    string PreviewHint => "AI 功能由独立产品插件提供。";

    Task<ClientAIUpdatePlan> CheckUpdatePlanAsync(string? targetHostVersion, CancellationToken cancellationToken) =>
        Task.FromResult(UpdatePlan);

    Task<string> PrepareAIOnlyAsync(IProgress<ClientAIUpdateProgress>? progress, CancellationToken cancellationToken) =>
        throw new NotSupportedException("AI 包更新由当前插件版本处理。");

    Task PrepareAIForHostAsync(string targetHostVersion, string hostPackagePath,
        IProgress<ClientAIUpdateProgress>? progress, CancellationToken cancellationToken) =>
        throw new NotSupportedException("AI 联合更新由当前插件版本处理。");

    void RefreshAIState() { }

    void PreserveCurrentHostPackage() { }

    Task InstallPreviewAsync(string archivePath, CancellationToken cancellationToken) =>
        throw new NotSupportedException("AI 预览包安装由当前插件版本处理。");
}
