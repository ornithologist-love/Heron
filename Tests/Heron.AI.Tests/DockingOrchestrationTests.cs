using System.Text.Json;
using Xunit;

[Anchor("Source/AI/Docs/architecture/HOST-INTEGRATION.md#h6-多窗口与生命周期")]
public sealed class DockingOrchestrationTests
{
    [Fact]
    public void KeepsNestedRunsAndPhasesAttachedToTheirRecordedOwner()
    {
        var round = new WebRound("turn", 0,
        [
            new WebItem("tool", "GroupChat", "outer", Status: "running"),
            Member("speaker-1", "outer", "GroupChat", 1, "completed"),
            new WebItem("tool", "Spawn", "inner", "speaker-1", "completed"),
            Member("helper", "inner", "Spawn", 1, "completed"),
            Member("speaker-2", "outer", "GroupChat", 2, "running"),
            new WebItem("tool", "ordinary-tool", "unrelated", "speaker-2", "running"),
        ]);
        var nodes = DockingOrchestration.Project(Document(round), true).Select(row => row.Summary).ToArray();
        var speaker = Assert.Single(nodes, n => n.ID.EndsWith("/member/1"));
        var nested = Assert.Single(nodes, n => n.Title == "Spawn");
        Assert.Equal(speaker.ID, nested.ParentID);
        Assert.Equal(speaker.ParentID, Assert.Single(nodes, n => n.Title == "第 1 轮").ID);
        Assert.Equal(2, nodes.Count(n => n.Kind == "phase"));
        Assert.Equal(3, nodes.Count(n => n.Kind == "agent"));
        Assert.DoesNotContain(nodes, n => n.Title == "ordinary-tool");
    }

    [Fact]
    public void OlderTurnsCannotStayRunningAndDetailsAreSeparateAndBounded()
    {
        var child = Member("work", "outer", "Spawn", 1, "waiting") with { Detail = new string('x', 70_000) };
        var old = new WebRound("old", 0, [child]);
        var current = new WebRound("current", 1, [child]);
        var rows = DockingOrchestration.Project(Document(old, current), true);
        var stale = Assert.Single(rows, row => row.Summary.ID.StartsWith("old/") && row.Summary.Kind == "agent");
        Assert.Equal("interrupted", stale.Summary.Status);
        Assert.Equal("waiting", Assert.Single(rows, row => row.Summary.ID.StartsWith("current/") && row.Summary.Kind == "agent").Summary.Status);
        Assert.DoesNotContain("example assignment", JsonSerializer.Serialize(stale.Summary));
        var detail = JsonSerializer.SerializeToElement(DockingOrchestration.Detail(stale));
        Assert.Equal("example assignment", detail.GetProperty("assignment").GetString());
        Assert.Equal(65_537, detail.GetProperty("output").GetString()!.Length);
    }

    private static WebItem Member(string id, string parent, string operation, int round, string status) =>
        new("tool", "worker", id, parent, status) { Agent = new(id, operation, "example assignment", 1, round, 2) };
    private static ChatDocument Document(params WebRound[] rounds) => new("session", "model", "workspace", false, "scope", [], [.. rounds]);
}
