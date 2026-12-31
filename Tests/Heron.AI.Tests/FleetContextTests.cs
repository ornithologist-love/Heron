using System.Collections.Concurrent;
using System.Text.Json;
using Xunit;

namespace Heron.AI.Tests;

[Anchor("Source/AI/Docs/architecture/ARCHITECTURE.md#会话连续性和恢复")]
public sealed class FleetContextTests
{
    private static (FleetDirectory Directory, ConcurrentDictionary<string, WebChat> Chats, string Root, WebSettings Settings) CreateDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "heron-fleet-test-" + Guid.NewGuid().ToString("N"));
        var settings = new WebSettings { StateDir = root };
        Directory.CreateDirectory(settings.WebState);
        var workspaces = new Workspaces(settings);
        var chats = new ConcurrentDictionary<string, WebChat>();
        var models = new WebModels(settings);
        var directory = new FleetDirectory(settings, workspaces, chats, () => models);
        return (directory, chats, root, settings);
    }

    private static WebChat AddChat(ConcurrentDictionary<string, WebChat> chats, string id, string title,
        long updated, List<WebItem>? seed = null, List<WebRound>? rounds = null,
        bool archived = false, bool deleted = false, string? parentSessionId = null, string? dshSource = null)
    {
        var doc = new ChatDocument(id, "test-model", "/ws", true, "scope", seed ?? [], rounds ?? [])
        {
            Title = title,
            Updated = updated,
            Archived = archived,
            Deleted = deleted,
            ParentSessionId = parentSessionId,
            DSHSource = dshSource
        };
        var chat = new WebChat(doc, new WebSettings());
        chats[id] = chat;
        return chat;
    }

    [Fact]
    public void ReadScopeOnlyContainsExplicitReferencesAndCurrentMembers()
    {
        var (directory, chats, root, settings) = CreateDirectory();
        try
        {
            var leader = Guid.NewGuid().ToString("D");
            var member = Guid.NewGuid().ToString("D");
            var other = Guid.NewGuid().ToString("D");
            var archived = Guid.NewGuid().ToString("D");
            var blank = Guid.NewGuid().ToString("D");
            var deleted = Guid.NewGuid().ToString("D");
            var child = Guid.NewGuid().ToString("D");

            AddChat(chats, leader, "Lead Chat", 100, rounds: [new("r1", 100, [new("user", "hi")]) { Status = "completed" }]);
            AddChat(chats, member, "Member Chat", 110, rounds: [new("r1", 110, [new("user", "hi")]) { Status = "completed" }]);
            AddChat(chats, other, "Other Chat", 500, rounds: [new("r1", 500, [new("user", "hi")]) { Status = "completed" }]);
            AddChat(chats, archived, "Old Archived", 600, rounds: [new("r1", 600, [new("user", "hi")]) { Status = "completed" }], archived: true);
            AddChat(chats, blank, "Blank Chat", 700);
            AddChat(chats, deleted, "Deleted Chat", 800, rounds: [new("r1", 800, [new("user", "hi")]) { Status = "completed" }], deleted: true);
            AddChat(chats, child, "Subagent", 900, rounds: [new("r1", 900, [new("user", "hi")]) { Status = "completed" }], parentSessionId: leader);

            var fleet = new Fleet(Guid.NewGuid().ToString("D"), "Alpha Fleet", leader, [member]);
            TurnStore.Write(Path.Combine(settings.WebState, "fleets.json"), new[] { fleet });
            var plan = new FleetPlan(fleet.ID, fleet.Name, leader, "turn", false,
                [new(member, "Member", "model", "/ws", "read-only", fleet.ID)], default, directory);
            var scope = new FleetReadScope(leader, directory.ResolveRefs(leader, [other]), plan);
            var sessions = directory.ListSessions(scope);
            Assert.Equal<string>([other, member], sessions.Select(s => s.ID));
            Assert.Null(sessions[0].Permission);
            Assert.Equal(chats[member].Permission, sessions[1].Permission);
            Assert.Equal(member, Assert.Single(directory.ListSessions(scope, "Member")).ID);
            Assert.Empty(directory.ListSessions(new(member, [])));
            foreach (var id in new[] { leader, archived, blank, deleted, child })
                Assert.Throws<InvalidOperationException>(() => directory.ReadSession(scope, id));

            directory.Edit(new("move", SessionID: member, From: fleet.ID));
            Assert.Throws<InvalidOperationException>(() => directory.ReadSession(scope, member));
            Assert.Equal(other, Assert.Single(directory.ListSessions(scope)).ID);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ReadSessionReturnsDialogueForArchivedAndLegacySessionsWithoutToolNoise()
    {
        var (directory, chats, root, settings) = CreateDirectory();
        try
        {
            var self = Guid.NewGuid().ToString("D");
            var target = Guid.NewGuid().ToString("D");
            AddChat(chats, self, "Self", 100);
            AddChat(chats, target, "Research", 200,
                seed: [new("user", "seed question"), new("assistant", "seed answer")],
                rounds: [
                    new("r1", 150, [
                        new("user", "check perf"),
                        new("tool", "grep", "t1", Status: "completed", ToolOutput: "secret tool output"),
                        new("assistant", "thinking...") { Phase = "commentary" },
                        new("assistant", "GPU pass is the bottleneck.") { Phase = "final_answer" }
                    ]) { Status = "completed" }
                ],
                archived: true, dshSource: "legacy-1");

            var scope = new FleetReadScope(self, directory.ResolveRefs(self, [target]));
            var snapshot = directory.ReadSession(scope, target, lastTurns: 5, maxChars: 10000);
            Assert.True(snapshot.Archived);
            Assert.Equal(2, snapshot.TotalRounds);
            Assert.Equal(4, snapshot.Messages.Length);
            Assert.Equal("seed question", snapshot.Messages[0].Text);
            Assert.Equal("seed answer", snapshot.Messages[1].Text);
            Assert.Equal("check perf", snapshot.Messages[2].Text);
            Assert.Equal("GPU pass is the bottleneck.", snapshot.Messages[3].Text);
            Assert.DoesNotContain(snapshot.Messages, m => m.Text.Contains("secret tool output") || m.Text.Contains("thinking..."));

            Assert.Throws<InvalidOperationException>(() => directory.ReadSession(scope, self));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ReadSessionRespectsLastTurnsAndCharacterBudget()
    {
        var (directory, chats, root, settings) = CreateDirectory();
        try
        {
            var self = Guid.NewGuid().ToString("D");
            var target = Guid.NewGuid().ToString("D");
            AddChat(chats, self, "Self", 100);
            AddChat(chats, target, "Long", 200, rounds: [
                new("r1", 100, [new("user", "q1"), new("assistant", "a1")]) { Status = "completed" },
                new("r2", 150, [new("user", "q2"), new("assistant", new string('x', 2000))]) { Status = "completed" },
                new("r3", 200, [new("user", "q3"), new("assistant", "latest answer")]) { Status = "completed" }
            ]);

            var scope = new FleetReadScope(self, directory.ResolveRefs(self, [target]));
            var snapshot = directory.ReadSession(scope, target, lastTurns: 2, maxChars: 1000);
            Assert.Equal(3, snapshot.TotalRounds);
            Assert.True(snapshot.Truncated);
            Assert.Equal("latest answer", snapshot.Messages[^1].Text);
            Assert.Contains(snapshot.Messages, m => m.Text.Contains("[truncated]"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ResolveRefsAndReadRefsSupportMultipleAndArchivedSessionsWithoutMutatingTargets()
    {
        var (directory, chats, root, _) = CreateDirectory();
        try
        {
            var gameplay = Guid.NewGuid().ToString("D");
            var engine = Guid.NewGuid().ToString("D");
            var archived = Guid.NewGuid().ToString("D");
            AddChat(chats, gameplay, "Gameplay", 100);
            AddChat(chats, engine, "Engine Feature", 200, rounds: [
                new("r1", 200, [new("user", "implement hook"), new("assistant", "Hook API is ready in EngineHook.h")]) { Status = "completed" }
            ]);
            AddChat(chats, archived, "Old Design", 150, rounds: [
                new("r1", 150, [new("user", "spec"), new("assistant", "Use event bus")]) { Status = "completed" }
            ], archived: true);

            var refs = directory.ResolveRefs(gameplay, [engine, archived]);
            Assert.Equal(2, refs.Length);
            Assert.Equal("Engine Feature", refs[0].Name);
            Assert.Equal("Old Design", refs[1].Name);

            var snapshots = directory.ReadRefs(gameplay, refs);
            Assert.Equal(2, snapshots.Length);
            Assert.Equal("Hook API is ready in EngineHook.h", snapshots[0].Messages[^1].Text);
            Assert.Equal("Use event bus", snapshots[1].Messages[^1].Text);
            // Reading refs must never mutate or inject rounds into the referenced sessions.
            Assert.Single(chats[engine].Document.Rounds);
            Assert.Single(chats[archived].Document.Rounds);

            Assert.Throws<ArgumentException>(() => directory.ResolveRefs(gameplay, [gameplay]));
            Assert.Throws<ArgumentException>(() => directory.ResolveRefs(gameplay, [engine, engine]));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void NameLookupDoesNotGrantHistoryOrSelectAmbiguousOrChangedRecipients()
    {
        var (directory, chats, root, settings) = CreateDirectory();
        try
        {
            foreach (var id in new[] { "lead", "source", "fern", "peer", "remote", "private" })
                AddChat(chats, id, id == "peer" ? "Fern" : id, 1);
            TurnStore.Write(Path.Combine(settings.WebState, "fleets.json"), new Fleet[] {
                new("one", "Coral", "lead", ["source", "fern", "peer"]),
                new("two", "Art", "remote", ["private"])
            });
            var access = new WebAccess(settings, null);
            var request = new WebPrompt("turn", "Contact Art");
            var route = directory.Routing("source", request, access)!;
            Assert.Equal("remote", Assert.Single(route.Find("Art").Candidates).SessionID);
            Assert.Empty(route.Find("private").Candidates);
            Assert.Empty(directory.ListSessions(new("source", [])));
            Assert.Equal("ambiguous", route.Find("fern").Status);
            Assert.False(route.Find("fern").CanAskLeader);
            Assert.True(route.Find("unknown").CanAskLeader);
            Assert.Empty(directory.Routing("source", request with { Text = "chart" }, access)!.Find("Art").Candidates);
            Assert.Null(directory.Routing("source", request with { FleetRefs = ["fern"] }, access));
            Assert.Null(directory.Routing("source", request with { Origin = new("lead", "id", "Coral", true) }, access));
            var discovery = directory.Routing("source", request with { Text = "/fleet-skill" }, access)!;
            Assert.True(discovery.Prompt.DiscoveryOnly);
            Assert.Contains("discovery_only", JsonSerializer.Serialize(discovery.Send("Coral", "message", default)));
            chats["peer"].Document.Title = "Spruce";
            Assert.Equal("changed", route.Find("fern").Status);
            Assert.Equal("exact", directory.Routing("source", request, access)!.Find("fern").Status);
            var lookup = new FleetLookup("one", "Spr", "peer");
            var incoming = request with { Origin = new("source", "original", "Sender", false, Async: true, Lookup: lookup) };
            var via = directory.Routing("lead", incoming, access)!;
            Assert.Contains("unconfirmed", JsonSerializer.Serialize(via.Send("Fern", null, default)));
            Assert.Contains("not_addressed", JsonSerializer.Serialize(
                directory.Routing("source", request, access)!.Send("Spruce", "message", default)));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void OnlyNewSuccessfulRepliesAreCarriedIntoTheNextModelTurn()
    {
        var delivered = new FleetDelivery("b", "reply", "other", "question", "completed", "answer", Manual: true);
        var round = new WebRound("sent", 1, [new("user", "question")])
        {
            Status = "completed", Deliveries =
            [
                delivered,
                delivered with { Manual = false, Result = "worker" },
                delivered with { Status = "failed", Result = "error" },
                delivered with { Status = "queued", Result = null }
            ]
        };
        var doc = new ChatDocument("a", "model", "/ws", true, "scope", [], [round]);
        var restored = JsonSerializer.Deserialize<ChatDocument>(JsonSerializer.Serialize(doc, Bridge.Json), Bridge.Json)!;
        var pending = FleetDelivery.Pending(restored);
        var reply = Assert.Single(pending);
        var context = FleetDelivery.Context(pending, null, "reference");
        Assert.Contains("question", context);
        Assert.Contains("answer", context);
        Assert.Contains("reference", context);
        Assert.DoesNotContain("worker", context);
        Assert.DoesNotContain("error", context);
        reply.Remembered = true;
        Assert.Empty(FleetDelivery.Pending(restored));
    }

    [Fact]
    public void RecoveryMatchesBothTurnIDsAndDoesNotReplayQueuedMessages()
    {
        var (directory, chats, root, settings) = CreateDirectory();
        try
        {
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(settings.WebState, "chats")).FullName, "a.json");
            var origin = new FleetOrigin("a", "sent", "source", true);
            var message = new FleetDelivery("b", "reply", "destination", "question", "running", Manual: true);
            var sent = new WebRound("sent", 1, [new("user", "question")])
            {
                Status = "completed", Deliveries = [message, message with { TurnID = "wrong" },
                    message with { TurnID = "pending", Status = "queued" },
                    message with { TurnID = "lookup", Manual = false, Async = true, Lookup = "unknown" }]
            };
            TurnStore.Write(path, new ChatDocument("a", "model", "/ws", true, "scope", [], [sent]));
            var doc = ChatTranscript.ReadSummary(path);
            chats["a"] = new WebChat(doc, settings);
            var recipient = AddChat(chats, "b", "other", 2, rounds: [
                new("reply", 2, [new("assistant", "value")]) { Status = "completed", Origin = origin },
                new("lookup", 2, [new("assistant", "Please clarify")]) { Status = "completed",
                    Origin = origin with { Manual = false, Async = true, Lookup = new("g", "unknown") } },
                new("wrong", 3, [new("assistant", "unrelated")]) { Status = "completed", Origin = origin with { TurnID = "other" } }
            ]);
            recipient.Document.Queue = [new("pending", "waiting") { Origin = origin }];
            directory.RecoverMessages();
            Assert.False(doc.Transcript.Loaded);
            using var reader = doc.Transcript.Open();
            Assert.Equal("value", Assert.Single(FleetDelivery.Pending(doc)).Result);
            Assert.Equal<string>(["completed", "failed", "queued", "failed"], doc.Rounds[0].Deliveries!.Select(d => d.Status));
            Assert.Contains("Please clarify", doc.Rounds[0].Deliveries![3].Result);
            Assert.DoesNotContain("Please clarify", doc.Rounds[0].VisibleAnswer());
            var nodes = DockingOrchestration.Project(doc, active: false).Where(r => r.Summary.Kind == "fleet").ToArray();
            Assert.Equal("queued", nodes.Single(n => n.Summary.ID.EndsWith("/pending")).Summary.Status);
            Assert.Equal("failed", nodes.Single(n => n.Summary.Operation == "FleetLookup").Summary.Status);
            Assert.Single(recipient.Document.Queue);
            Assert.Equal(3, recipient.Document.Rounds.Count);
        }
        finally { Directory.Delete(root, true); }
    }
}
