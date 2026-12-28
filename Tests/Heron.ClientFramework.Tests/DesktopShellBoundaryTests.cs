using System.Text.Json;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Anchor("Docs/client-framework.md#heron-client-launcher")]
public sealed class DesktopShellBoundaryTests
{
    [Fact]
    public async Task DesktopShellDoesNotReferencePregelOrAIFacade()
    {
        using var project = await FrameworkBuild.EvaluateAsync(
            "Source/ClientFramework/Desktop/Heron.ClientFramework.Desktop.csproj",
            FrameworkBuild.CurrentConfiguration, "TargetPath", "-getItem:ProjectReference");
        foreach (var reference in project.RootElement.GetProperty("Items").GetProperty("ProjectReference").EnumerateArray())
        {
            var name = Path.GetFileNameWithoutExtension(reference.GetProperty("FullPath").GetString() ?? "");
            Assert.False(
                name.Contains("Pregel", StringComparison.OrdinalIgnoreCase)
                || name.Contains("HeronAI", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Desktop.AI", StringComparison.OrdinalIgnoreCase),
                $"Desktop shell depends on {name}.");
        }

        var assembly = project.RootElement.GetProperty("Properties").GetProperty("TargetPath").GetString()!;
        using var deps = JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(assembly, ".deps.json")));
        foreach (var library in deps.RootElement.GetProperty("libraries").EnumerateObject())
        {
            var name = library.Name.Split('/')[0];
            Assert.False(
                name.Contains("Pregel", StringComparison.OrdinalIgnoreCase)
                || name.Equals("HeronAI.Facade", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Heron.ClientFramework.Desktop.AI", StringComparison.OrdinalIgnoreCase),
                $"Desktop shell runtime depends on {name}.");
        }
    }
}
