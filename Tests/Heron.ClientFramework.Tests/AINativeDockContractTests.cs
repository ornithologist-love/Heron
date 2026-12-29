using System.Text.Json;
using HeronAI.Facade;
using Xunit;

namespace Heron.ClientFramework.Tests;

public sealed class AINativeDockContractTests
{
    [Fact]
    [Anchor("Source/AI/Docs/architecture/HOST-INTEGRATION.md#h6-多窗口与生命周期")]
    public void DockOpenRequestKeepsTypeAndOptionalFileTarget()
    {
        var request = new AIDockOpenRequest("editor", "readme.md", "E:/ws/readme.md", null, "editor:E:/ws/readme.md", "session-1", 12);
        Assert.Equal("editor", request.Type);
        Assert.Equal("E:/ws/readme.md", request.Path);
        Assert.Equal(12, request.Line);
        var json = JsonSerializer.Serialize(new { toolWidth = 420, activeId = request.Id });
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
    }
}
