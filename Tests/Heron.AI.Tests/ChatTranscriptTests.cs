using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Heron.AI.Tests;

[Anchor("Source/AI/Docs/architecture/ARCHITECTURE.md#会话连续性和恢复")]
public sealed class ChatTranscriptTests
{
    [Fact]
    public async Task LargeImageResponsePreservesEscapedBase64AndAttachmentIndices()
    {
        var path = Path.GetTempFileName();
        try
        {
            var bytes = new byte[70_003];
            Array.Fill(bytes, (byte)0xfb);
            var encoded = Convert.ToBase64String(bytes);
            TurnStore.Write(path, new Upload[] { new("note", "text/plain", "YQ=="), new("photo", "image/jpeg", encoded) });
            var image = StoredAttachment.Read(path)[1];
            Assert.Equal(bytes.Length, image.Bytes);
            var context = new DefaultHttpContext();
            using var output = new MemoryStream();
            context.Response.Body = output;
            await image.ImageResult().ExecuteAsync(context);
            output.Position = 0;
            using var json = JsonDocument.Parse(output);
            Assert.Equal(encoded, json.RootElement.GetProperty("data").GetString());
            Assert.Equal("image/jpeg", json.RootElement.GetProperty("mediaType").GetString());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ListingPreservesUsageAndChildCatalogWithoutHoldingMessages()
    {
        var path = Path.GetTempFileName();
        try
        {
            var doc = new ChatDocument(Guid.NewGuid().ToString(), "model", "workspace", true, "scope",
                [new("user", "seed")],
                [new("inherited", 10, []) { Status = "completed", Tokens = 13 },
                 new("own", 20, [new("tool", "batch", "op", Status: "completed"),
                     new("tool", "worker", "child", "op", "completed", ToolInput: new string('x', 65536), ToolOutput: "result")
                     { Agent = new("thread", "Fanout", "task", 1, 1, 1) }]) { Status = "completed", Tokens = 7 }])
            { Archived = true, ForkRounds = 1, InputTokens = 4, OutputTokens = 3 };
            string Summary(ChatDocument item) => JsonSerializer.Serialize(new WebChat(item, new()).Summary(), Bridge.Json);
            TurnStore.Write(path, doc);
            var cold = ChatTranscript.ReadSummary(path);
            Assert.Equal(Summary(doc), Summary(cold));
            Assert.False(cold.Transcript.Loaded);
            var renamed = cold with { Title = "renamed" };
            renamed.Transcript.Save(path, renamed);
            Assert.False(renamed.Transcript.Loaded);
            var saved = TurnStore.Read<ChatDocument>(path)!;
            Assert.Equal("seed", Assert.Single(saved.Seed).Text);
            Assert.Equal("result", saved.Rounds[^1].Items[^1].ToolOutput);
            Assert.Equal("renamed", saved.Title);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LastReaderReleasesOnlyDurableHistoryAndReopenLoadsLatestTurn()
    {
        var path = Path.GetTempFileName();
        try
        {
            var doc = new ChatDocument(Guid.NewGuid().ToString(), "model", "workspace", true, "scope",
                [new("user", "preview")], []);
            using (doc.Transcript.Open()) { }
            Assert.True(doc.Transcript.Loaded);
            doc.Transcript.Save(path, doc);
            Assert.False(doc.Transcript.Loaded);
            using (doc.Transcript.Open())
            {
                var rounds = doc.Rounds;
                using (doc.Transcript.Open())
                {
                    Assert.Same(rounds, doc.Rounds);
                    rounds.Add(new("turn", 1, [new("assistant", "reply")]) { Status = "completed" });
                    doc.Transcript.Save(path, doc);
                }
                Assert.Same(rounds, doc.Rounds);
            }
            Assert.False(doc.Transcript.Loaded);
            Assert.True(doc.Transcript.Completed);
            using (doc.Transcript.Open())
                Assert.Equal("reply", Assert.Single(Assert.Single(doc.Rounds).Items).Text);
            Assert.False(doc.Transcript.Loaded);
        }
        finally { File.Delete(path); }
    }
}
