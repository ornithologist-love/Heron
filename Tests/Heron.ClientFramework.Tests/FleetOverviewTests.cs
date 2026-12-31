using Heron.ClientFramework.AI;
using Xunit;

namespace Heron.ClientFramework.Tests;

public sealed class FleetOverviewTests
{
    [Fact]
    [Anchor("Source/AI/Docs/architecture/HOST-INTEGRATION.md#h6-multi-window-and-lifecycle")]
    public void SameDeliveryIsShownOnceAndDetailsBelongToTheRecordingSession()
    {
        var sent = new AIOrchestrationNode("x", "root", "fleet", "Beta", "running", "FleetSend", "b") { DeliveryID = "t" };
        var received = new AIOrchestrationNode("y", "root", "fleet", "Alpha", "running", "FleetReceive", "a") { DeliveryID = "t" };
        var child = new AIOrchestrationNode("x", "root", "agent", "Worker", "completed", "Spawn");
        var lane = new AIFleetOverview.Lane("one", "Group", null, null, [
            new("a", "Alpha", true, "completed", [sent]),
            new("b", "Beta", false, "running", [received, child]),
            new("c", "Gamma", false, null, [])
        ]);
        var sessions = AIFleetOverview.Project(lane, null, AIOrchestrationFilter.All, AIOrchestrationSource.All);
        Assert.Equal(3, sessions.Length);
        var rows = sessions.SelectMany(s => s.Tasks).ToArray();
        Assert.Equal(2, rows.Length);
        Assert.NotEqual(rows[0].ID, rows[1].ID);
        Assert.Equal("a", rows[0].OwnerID);
        Assert.Equal("b", rows[0].SessionID);
        Assert.Equal("b", rows[1].OwnerID);
        Assert.All(rows, n => Assert.Equal("x", n.DetailID));
        var active = AIFleetOverview.Project(lane, "group", AIOrchestrationFilter.Active, AIOrchestrationSource.Fleet);
        Assert.Equal("a", Assert.Single(active).ID);
    }
}
