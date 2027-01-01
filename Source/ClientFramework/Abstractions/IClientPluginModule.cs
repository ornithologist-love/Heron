using Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Heron.ClientFramework.Abstractions;

public interface IClientPluginModule
{
#if DEBUG
    /// <summary>Opt in to development module replacement when no operation owns this module.</summary>
    bool CanReloadForDevelopment => false;
#endif
    void ConfigureServices(IServiceCollection services);
    Task StartAsync(IClientPluginContext context, CancellationToken cancellationToken);
    Task StopAsync(CancellationToken cancellationToken);
}

public interface IClientPluginContext
{
    IServiceProvider Services { get; }
    IDisposable RegisterPage(ClientPluginPage page);
    IDisposable RegisterCommand(ClientPluginCommand command);
    IDisposable RegisterStatus(ClientPluginStatus status);
    void Export<T>(T service) where T : class;
    IPluginService<T> ImportOptional<T>(string pluginId) where T : class;
}

/// <summary>Resolve when starting an operation; never cache an optional provider across operations.</summary>
public interface IPluginService<out T> where T : class { T? Value { get; } }

public sealed record ClientPluginPage(string Id, string Title, string Icon, int Order,
    Func<Control> CreateView, bool KeepMounted = false)
{
    /// <summary>Optional primary action offered to the host sidebar, independent of page activation.</summary>
    public ClientPluginCommand? SidebarAction { get; init; }

    /// <summary>Release only the inactive view; keep models/services alive. False pins a view still in use.</summary>
    public Func<Control, bool>? TryReleaseView { get; init; }

#if DEBUG
    /// <summary>Rebuild a module-owned view after a managed edit. Return null to defer while busy.</summary>
    public Func<Control, Control?>? RecreateView { get; init; }
#endif
}
public sealed record ClientPluginCommand(string Id, string Title, Func<CancellationToken, Task> Execute);

/// <summary>Page-only work; deactivation must not cancel user-owned background operations.</summary>
public interface IClientPageActivity
{
    void SetPageActive(bool active);
}
