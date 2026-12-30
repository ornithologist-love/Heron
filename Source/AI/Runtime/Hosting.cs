using System.Threading.Channels;

namespace Heron.AI.MAF;

// The host passes only BCL types across the product assembly boundary.
public static class Hosting
{
    internal static string Root => Path.GetDirectoryName(typeof(Hosting).Assembly.Location)!;
    internal static IReadOnlyDictionary<string, string?>? Options { get; private set; }
    internal static ChannelReader<string>? Input { get; private set; }
    internal static ChannelWriter<string>? Output { get; private set; }
    internal static string? Setting(string key) => Options == null
        ? Environment.GetEnvironmentVariable(key) : Options.GetValueOrDefault(key);

    public static async Task RunAsync(string[] args, IReadOnlyDictionary<string, string?> options,
        ChannelReader<string>? input, ChannelWriter<string>? output, CancellationToken stop)
    {
        Options = options;
        Input = input;
        Output = output;
        try { await WebHost.RunAsync(args, headless: input == null, stop); }
        finally
        {
            output?.TryComplete();
            Options = null;
            Input = null;
            Output = null;
        }
    }
}
