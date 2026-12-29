using FluentAssertions;
using Xunit;

namespace Heron.Perforce.Tests;

[Anchor("Docs/perforce.md#environment-repair")]
public sealed class P4EnvironmentRepairTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "heron-p4-repair-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void MergingConfigPreservesUserSettingsAndLineEndings()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["P4USER"] = "sample", ["P4PORT"] = "ssl:mock.invalid:1666", ["P4CLIENT"] = "fixture"
        };
        const string text = "P4USER=old\r\nP4PORT=previous\r\nP4IGNORE=.p4ignore\r\n\r\n";
        var merged = Heron.Perforce.Net.P4NetTransport.MergeConfigText(text, values, "\r\n");
        var lines = merged.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        lines.Should().BeEquivalentTo(values.Select(pair => $"{pair.Key}={pair.Value}").Append("P4IGNORE=.p4ignore"));
        merged.Should().EndWith("\r\n");
    }

    [Theory]
    [InlineData("invalid\nP4PORT=other", true, false, typeof(ArgumentException))]
    [InlineData("sample", false, false, typeof(IOException))]
    [InlineData("sample", true, true, typeof(IOException))]
    public async Task InvalidEnvironmentIsRejectedBeforeContactingTheServer(
        string user, bool createWorkspace, bool includeSibling, Type failure)
    {
        using var transport = new Heron.Perforce.Net.P4NetTransport();
        var workspace = Path.Combine(_root, "workspace");
        if (createWorkspace) Directory.CreateDirectory(workspace);
        string[] dirs = includeSibling ? [Directory.CreateDirectory(Path.Combine(_root, "sibling")).FullName] : [];
        var exception = await Record.ExceptionAsync(() => transport.RepairEnvironment(
            user, "ssl:mock.invalid:1666", "fixture", workspace, dirs, CancellationToken.None, setDefault: false));
        Assert.IsAssignableFrom(failure, exception);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
