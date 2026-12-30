using System.Reflection;
using System.Runtime.Loader;
using System.Threading.Channels;

namespace HeronAI.Hosting;

// Headless hosts load the Runtime directory once for the process lifetime while keeping
// module dependencies isolated from the host CLI's default load context.
internal sealed class RuntimeHost(string directory) : AssemblyLoadContext(isCollectible: false)
{
    private readonly AssemblyDependencyResolver _resolver = new(Path.Combine(directory, "Heron.AI.MAF.dll"));

    protected override Assembly? Load(AssemblyName name)
    {
        var id = name.Name!;
        if (id is "netstandard" or "mscorlib" or "System" or "Microsoft.CSharp"
            || id.StartsWith("System.", StringComparison.Ordinal)
            || id.StartsWith("Microsoft.Win32.", StringComparison.Ordinal))
        {
            try { return Default.LoadFromAssemblyName(name); }
            catch (FileNotFoundException) { }
        }
        var file = Path.Combine(directory, id + ".dll");
        return File.Exists(file) ? LoadFromAssemblyPath(file) : null;
    }

    protected override nint LoadUnmanagedDll(string name)
    {
        var file = _resolver.ResolveUnmanagedDllToPath(name);
        return file == null ? 0 : LoadUnmanagedDllFromPath(file);
    }

    private delegate Task Run(string[] args, IReadOnlyDictionary<string, string?> options,
        ChannelReader<string>? input, ChannelWriter<string>? output, CancellationToken stop);

    internal Task RunAsync(string[] args, IReadOnlyDictionary<string, string?> options,
        ChannelReader<string>? input, ChannelWriter<string>? output, CancellationToken stop)
    {
        var assembly = LoadFromAssemblyPath(Path.Combine(directory, "Heron.AI.MAF.dll"));
        var entry = assembly.GetType("Heron.AI.MAF.Hosting", throwOnError: true)!.GetMethod("RunAsync")!;
        return entry.CreateDelegate<Run>()(args, options, input, output, stop);
    }
}
