using FluentAssertions;
using Xunit;

namespace Heron.Perforce.Tests;

[Anchor("Docs/perforce.md#workspace-queries")]
public sealed class P4WorkspaceSpecTests
{
    [Fact]
    public void ParseViewEntries_ParsesNormalQuotedAndExclusionMappingsInOrder()
    {
        var fields = new Dictionary<string, string>
        {
            ["View10"] = "-//depot/main/Temp/... //ws_a/Temp/...",
            ["View0"] = "//depot/main/... //ws_a/...",
            ["View2"] = "\"//depot/main/My Assets/...\" \"//ws_a/My Assets/...\"",
            ["Root"] = @"D:\ws_a",
        };

        var entries = P4ClientViewEntry.Parse(fields);

        entries.Should().HaveCount(3);
        entries[0].Should().Be(new P4ClientViewEntry("//depot/main/...", "//ws_a/...", IsExclusion: false));
        entries[1].Should().Be(new P4ClientViewEntry("//depot/main/My Assets/...", "//ws_a/My Assets/...", IsExclusion: false));
        entries[2].Should().Be(new P4ClientViewEntry("//depot/main/Temp/...", "//ws_a/Temp/...", IsExclusion: true));
    }

    [Fact]
    public void StreamSpec_FromFields_ReadsNumericIndexedPathsRemappedAndIgnored()
    {
        var fields = new Dictionary<string, string>
        {
            ["Stream"] = "//proj/main",
            ["Name"] = "main",
            ["Parent"] = "none",
            ["Type"] = "mainline",
            ["Paths2"] = "exclude Saved/...",
            ["Paths0"] = "share ...",
            ["Paths1"] = "import Engine/...",
            ["Remapped0"] = "ThirdParty/... External/...",
            ["Ignored0"] = ".git",
            ["Ignored1"] = "Intermediate/",
        };

        var spec = P4StreamSpec.FromFields("//proj/main", fields);

        spec.Stream.Should().Be("//proj/main");
        spec.Type.Should().Be("mainline");
        spec.Paths.Should().Equal("share ...", "import Engine/...", "exclude Saved/...");
        spec.Remapped.Should().Equal("ThirdParty/... External/...");
        spec.Ignored.Should().Equal(".git", "Intermediate/");
    }
}
