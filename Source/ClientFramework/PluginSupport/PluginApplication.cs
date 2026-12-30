using System.Diagnostics;
using Avalonia.Media.Imaging;
using Heron.ClientFramework.Abstractions;

namespace Heron.ClientFramework.PluginSupport;

// Compiled into the plugin so the host needs only the existing module contract.
internal sealed class PluginApplication(string id, string name) : IDisposable
{
    private readonly List<IDisposable> registrations = [];
    private Bitmap? logo;
    public string MissingPackageMessage { get; init; } = $"请重新导入完整的 {name} 插件包。";
    public string LaunchFailedMessage { get; init; } = $"无法启动 {name}。";
    private static string DirectoryPath => Path.GetDirectoryName(typeof(PluginApplication).Assembly.Location)!;
    private string Executable => Path.Combine(DirectoryPath, "App", name + ".exe");

    public void Register(IClientPluginContext context, string title, string icon, int order,
        Func<IClientPluginContext, ClientPluginCommand> registerCommands, Action<PluginActionPage> buildPage)
    {
        if (!File.Exists(Executable)) throw new FileNotFoundException(MissingPackageMessage, Executable);
        try
        {
            var primary = registerCommands(context);
            registrations.Add(context.RegisterPage(new ClientPluginPage(id, title, icon, order, () =>
            {
                logo ??= new Bitmap(Path.Combine(DirectoryPath, "icon.png"));
                var page = new PluginActionPage(name, logo);
                buildPage(page);
                return page.View;
            }) { SidebarAction = primary }));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public ClientPluginCommand Command(IClientPluginContext context, string key, string title, params string[] args)
    {
        var command = new ClientPluginCommand(id + "." + key, title, token =>
        {
            token.ThrowIfCancellationRequested();
            return Run(args);
        });
        registrations.Add(context.RegisterCommand(command));
        return command;
    }

    public Task Run(params string[] args)
    {
        Launch(args);
        return Task.CompletedTask;
    }

    public void Launch(params string[] args)
    {
        var start = new ProcessStartInfo(Executable)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(Executable)!
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var child = Process.Start(start) ?? throw new InvalidOperationException(LaunchFailedMessage);
    }

    public void Dispose()
    {
        for (var i = registrations.Count - 1; i >= 0; --i) registrations[i].Dispose();
        registrations.Clear();
        logo?.Dispose();
        logo = null;
    }
}
