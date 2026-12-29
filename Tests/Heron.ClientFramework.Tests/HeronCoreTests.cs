using System.Diagnostics;
using FluentAssertions;
using Heron.Core.Config;
using Heron.Core.Process;
using Heron.Core.Scheduling;
using Heron.Core.Utils;
using Xunit;

namespace Heron.ClientFramework.Tests;

public sealed class HeronCoreTests
{

    [Fact]
    [Anchor("Docs/core.md")]
    public void PathSafety_neutralizes_traversal_and_invalid_characters()
    {
        PathSafety.SanitizePathSegment("../../secret:name").Should().Be("____secret_name");
        PathSafety.SanitizePathSegment("   ...   ").Should().Be("_");
        PathSafety.SanitizePathSegment("   .   ", "fallback").Should().Be("fallback");
        PathSafety.SanitizeFileName(@"C:\dir\sub\report?.json").Should().Be("report_.json");
    }

    [Fact]
    [Anchor("Docs/core.md#scope")]
    public async Task LineCaptureKeepsAnIndependentTailForEachStream()
    {
        const int limit = 3;
        const int lineCount = 8;
        var script = $$"""
            foreach ($i in 1..{{lineCount}}) {
                [Console]::Out.WriteLine("out-$i")
                [Console]::Error.WriteLine("err-$i")
            }
            """;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var result = await new DefaultProcessRunner().RunAsync("pwsh",
            ["-NoProfile", "-NonInteractive", "-Command", script], AppContext.BaseDirectory,
            cancellationToken: timeout.Token, capture: new ProcessOutputCapture(4096, limit));

        Assert.True(result.ExitCode == 0, result.StandardError);
        AssertTail("out", result.StandardOutput);
        AssertTail("err", result.StandardError);

        static void AssertTail(string stream, string output)
        {
            var expected = Enumerable.Range(lineCount - limit + 1, limit).Select(i => $"{stream}-{i}");
            var retained = output.Split(Environment.NewLine).Where(line => line.StartsWith("out-", StringComparison.Ordinal)
                || line.StartsWith("err-", StringComparison.Ordinal));
            Assert.Equal(expected, retained);
        }
    }
}
