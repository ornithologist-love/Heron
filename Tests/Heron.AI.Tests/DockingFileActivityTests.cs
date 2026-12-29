using Xunit;

public sealed class DockingFileActivityTests
{
    [Fact]
    [Anchor("Source/AI/Docs/architecture/HOST-INTEGRATION.md#h6-多窗口与生命周期")]
    public void ProjectsRecordedTextAndDoesNotTreatEndedRoundsAsRunning()
    {
        var doc = new ChatDocument("chat", "model", Path.GetTempPath(), false, "workspace", [],
        [
            new WebRound("old", 100, [new WebItem("tool", "read", Status: "running", ToolInput: "{\"path\":\"old.txt\"}")]),
            new WebRound("current", 200,
            [
                new WebItem("tool", "file_access_edit", Status: "completed",
                    ToolInput: "{\"fileName\":\"doc.txt\",\"old_string\":\"old\",\"new_string\":\"new\"}"),
                new WebItem("tool", "read", Status: "failed", ToolInput: "{\"path\":\"error.txt\"}", ToolOutput: "unavailable"),
            ]),
        ]);
        var rows = DockingFileActivity.Project(doc, active: true);
        Assert.Equal("interrupted", Assert.Single(rows, row => row.ID == "old/0").Status);
        var edit = Assert.Single(rows, row => row.Kind == "edit");
        Assert.Equal(Path.Join(doc.Workspace, "doc.txt"), edit.Path);
        Assert.Equal("old", edit.Before);
        Assert.Equal("new", edit.Preview);
        var failed = Assert.Single(rows, row => row.Status == "failed");
        Assert.Equal("unavailable", failed.Error);
        Assert.Null(failed.Preview);
    }

    [Fact]
    [Anchor("Source/AI/Docs/architecture/HOST-INTEGRATION.md#h6-多窗口与生命周期")]
    public void OneAppliedPatchProjectsOneOperationPerFile()
    {
        var patch = new AppliedPatch([
            new("a.txt", null, 1, 1, ["-old", "+new"]), new("a.txt", null, 5, 5, ["+extra"]),
            new("b.txt", null, 2, 2, ["-before", "+after"]),
        ], 3, 2, false);
        var doc = new ChatDocument("chat", "model", Path.GetTempPath(), false, "workspace", [],
            [new WebRound("round", 10, [new WebItem("tool", "apply_patch", Status: "completed") { Patch = patch }])]);
        var rows = DockingFileActivity.Project(doc, active: false);
        Assert.Equal(2, rows.Count);
        Assert.Equal(2, rows.Select(row => row.ID).Distinct().Count());
        Assert.Contains("+extra", Assert.Single(rows, row => row.Path.EndsWith("a.txt")).Preview);
    }
}
