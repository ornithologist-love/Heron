using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Heron.ClientFramework.Abstractions;
using Heron.ClientFramework.Plugins;
using Heron.ClientFramework.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Anchor("Docs/client-framework.md#boundaries")]
public sealed class PluginActivationRollbackTests
{
    [Fact]
    public void FailedModuleStartRevokesAllRegistrationsBeforeReturningTheError()
    {
        using var fixture = new FrameworkTestDirectory();
        var package = WritePackage(fixture.Path);
        var (unload, errorType, message, observedRegistrations, remainingRegistrations, moduleStopped) =
            ActivateFailingModule(package);

        // Collect before the assertions so Windows can delete the fixture DLL even when a snapshot shows a leak.
        Assert.NotNull(unload);
        PluginLoadingTests.AssertCollected(unload);

        Assert.Equal(typeof(InvalidOperationException), errorType);
        Assert.Equal(FailingModule.Error, message);
        Assert.True(observedRegistrations, "The module must register a command, page, status and service before failing.");
        Assert.Empty(remainingRegistrations);
        Assert.True(moduleStopped, "The partially started module must stop before the activation error is returned.");
    }

    // Leave the stack that activated the module before collecting its ALC and deleting the fixture DLL.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference? Unload, Type? ErrorType, string? Message, bool ObservedRegistrations,
        string[] RemainingRegistrations, bool ModuleStopped)
        ActivateFailingModule(PluginPackage package)
    {
        var registry = new ClientPluginRegistry();
        var moduleStopped = false;
        Action recordStop = () => moduleStopped = true;
        var instance = new ClientPluginInstance(package, [typeof(Control).Assembly], registry,
            imports: new Dictionary<Type, object> { [typeof(Action)] = recordStop });
        var lifecycle = new PluginLifecycle(Resolve(package), _ => instance);
        var service = registry.ImportOptional<Action>(package.Manifest.Id, package.Manifest.Version);
        var observedRegistrations = false;
        WeakReference? unload = null;
        void Observe()
        {
            unload ??= instance.UnloadReference;
            observedRegistrations |= registry.Commands.Count == 1
                && registry.AllPages.Count == 1 && registry.Statuses.Count == 1 && service.Value != null;
        }
        registry.Changed += Observe;
        try
        {
            var error = Record.Exception(() => lifecycle.EnableAsync(package.Manifest.Id).GetAwaiter().GetResult());
            var remaining = registry.Commands.Select(command => command.Id)
                .Concat(registry.AllPages.Select(page => page.Id))
                .Concat(registry.Statuses.Select(status => status.Id)).ToList();
            if (service.Value != null) remaining.Add("fixture service export");
            return (unload ?? instance.UnloadReference, error?.GetType(), error?.Message,
                observedRegistrations, remaining.ToArray(), moduleStopped);
        }
        finally
        {
            registry.Changed -= Observe;
            lifecycle.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    [Fact]
    public async Task DisabledRestartRequiredPackageCannotBeEnabledAgainInTheSameProcess()
    {
        using var fixture = new FrameworkTestDirectory();
        var package = WritePackage(fixture.Path);
        var id = package.Manifest.Id;
        var instance = new ReloadableInstance();
        await using var lifecycle = new PluginLifecycle(Resolve(package), _ => instance, disabled: [id]);

        await lifecycle.EnableAsync(id);
        Assert.Equal(PluginState.Running, Assert.Single(lifecycle.GetStatus()).State);
        await lifecycle.DisableAsync(id);

        Assert.True(instance.Stopped);
        Assert.Equal(PluginState.RestartRequired, Assert.Single(lifecycle.GetStatus()).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => lifecycle.EnableAsync(id));
        Assert.Equal(PluginState.RestartRequired, Assert.Single(lifecycle.GetStatus()).State);
        Assert.Equal(1, instance.Starts);
    }

    [Fact]
    public async Task HotReloadFailureInTabFactoryRollsBackToPreviousPluginAndStopFailureThrowsPluginStopFailed()
    {
        var v1 = new PluginManifest { Id = "fixture.hot", Version = "1.0.0", HostApi = "1", UpdateMode = "hot_reload", Modules = [new("main", "a.dll", "A")] };
        var v2 = new PluginManifest { Id = "fixture.hot", Version = "2.0.0", HostApi = "1", UpdateMode = "hot_reload", Modules = [new("main", "b.dll", "B")] };
        var registry = new ClientPluginRegistry();
        var activeTabTitle = "";
        registry.Changed += () =>
        {
            var tab = ((IClientTabCatalog)registry).Tabs.FirstOrDefault(item => item.Owner == "fixture.hot").Tab;
            if (tab == null) { activeTabTitle = ""; return; }
            _ = tab.Create(() => { });
            activeTabTitle = tab.Title;
        };

        var v1Instance = new TabReloadInstance(registry, "fixture.hot", "1.0.0", "V1", throwOnCreate: false);
        var v2Instance = new TabReloadInstance(registry, "fixture.hot", "2.0.0", "V2", throwOnCreate: true);
        var res1 = PluginDependencyGraph.Resolve([v1], [v1.Id], "1");
        var res2 = PluginDependencyGraph.Resolve([v2], [v2.Id], "1");
        await using var lifecycle = new PluginLifecycle(res1, _ => v1Instance);
        await lifecycle.EnableAsync(v1.Id);
        Assert.Equal("V1", activeTabTitle);

        var committed = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            lifecycle.TryApplyAsync(res2, _ => v2Instance, new HashSet<string>(), () => committed = true));
        Assert.False(committed);
        Assert.Equal("V1", activeTabTitle);
        Assert.Equal(PluginState.Running, Assert.Single(lifecycle.GetStatus()).State);

        v1Instance.FailOnStop = true;
        await Assert.ThrowsAsync<PluginStopFailedException>(() =>
            lifecycle.TryApplyAsync(res2, _ => v2Instance, new HashSet<string>(), () => committed = true));
        Assert.False(committed);
        v1Instance.FailOnStop = false;
    }

    private sealed class TabReloadInstance(ClientPluginRegistry registry, string owner, string version, string title, bool throwOnCreate) : IPluginInstance
    {
        private IDisposable? _registration;
        public bool CanReload => true;
        public bool FailOnStop { get; set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _registration = registry.Export(owner, version, new ClientPluginTab(title, "Apps", _ =>
                throwOnCreate ? throw new InvalidOperationException("tab create failed") : new ClientPluginTabView(null!)));
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            if (FailOnStop) throw new IOException("stop failed");
            _registration?.Dispose();
            _registration = null;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static PluginResolution Resolve(PluginPackage package) =>
        PluginDependencyGraph.Resolve([package.Manifest], [package.Manifest.Id], package.Manifest.HostApi);

    private static PluginPackage WritePackage(string directory)
    {
        var assembly = typeof(FailingModule).Assembly.Location;
        var assemblyName = Path.GetFileName(assembly);
        File.Copy(assembly, Path.Combine(directory, assemblyName));
        var manifest = Path.Combine(directory, "plugin.json");
        File.WriteAllText(manifest, $$"""
            {"id":"fixture.activation","version":"1.0.0","host_api":"1","update_mode":"restart_required",
             "modules":[{"name":"main","assembly":"{{assemblyName}}","entry_type":"{{typeof(FailingModule).FullName}}"}]}
            """);
        return PluginPackage.Read(manifest);
    }

    public sealed class FailingModule : IClientPluginModule
    {
        internal const string Error = "Fixture failed after registering contributions.";
        private Action? _recordStop;

        public void ConfigureServices(IServiceCollection services) { }

        public Task StartAsync(IClientPluginContext context, CancellationToken cancellationToken)
        {
            _recordStop = context.Services.GetRequiredService<Action>();
            context.RegisterCommand(new("fixture.command", "Fixture", _ => Task.CompletedTask));
            context.RegisterPage(new("fixture.page", "Fixture", "", 0, () => new Control()));
            context.RegisterStatus(new("fixture.status", () => Task.CompletedTask));
            context.Export<Action>(static () => { });
            throw new InvalidOperationException(Error);
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _recordStop?.Invoke();
            return Task.CompletedTask;
        }
    }

    private sealed class ReloadableInstance : IPluginInstance
    {
        public bool CanReload => true;
        public int Starts { get; private set; }
        public bool Stopped { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Starts++;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Stopped = true;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
