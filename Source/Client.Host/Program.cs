using Avalonia;
using Heron.ClientFramework.Infrastructure;

namespace Heron.ClientHost;

internal static class Program
{
    internal static HostOptions Options { get; private set; } = new([], null, false);

#if DEBUG
    internal static bool Watching => !Options.Smoke && Options.Capture == null &&
        Environment.GetEnvironmentVariable("HeronWatchHost") == "true";
    internal static string? WatchDirectory { get; private set; }
#endif

    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            Options = HostOptions.Parse(args);
            if (Options.Assembles
#if DEBUG
                && !Watching
#endif
            ) HostAssembly.Run(Options, AppContext.BaseDirectory);
        }
        catch (Exception error) when (error is ArgumentException or IOException or InvalidDataException or InvalidOperationException)
        {
            Console.Error.WriteLine(error.Message);
            return 2;
        }
        if (Options.Capture != null) return HostCapture.Run(Options.Capture, Options.Width);

        SingleInstanceGuard? guard = null;
        if (!Options.Smoke)
        {
            var executablePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Heron.ClientHost");
            var instance = SingleInstanceOptions.Create(
                "Heron_ClientHost",
                executablePath,
                HostSettings.Root,
                isolateDebug: true,
                pidFileName: "heron-host.pid",
                mainWindowTitle: "Heron");
            if (!SingleInstanceGuard.TryAcquire(instance, out guard)) return 0;
        }

        App.InstanceGuard = guard;
        try
        {
#if DEBUG
            if (Watching && Options.Assembles)
            {
                try { WatchDirectory = HostAssembly.PrepareWatch(Options); }
                catch (Exception error)
                {
                    Console.Error.WriteLine($"Plugin watch setup failed: {error.Message}");
                    return 2;
                }
            }
#endif
            return AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace()
                .StartWithClassicDesktopLifetime([]);
        }
        finally
        {
            App.InstanceGuard = null;
            guard?.Dispose();
        }
    }
}
