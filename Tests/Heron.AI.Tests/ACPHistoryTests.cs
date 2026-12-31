using System.Text.Json;
using Xunit;

namespace Heron.AI.Tests;

public sealed class ACPHistoryTests
{
    [Fact]
    [Anchor("Source/AI/Docs/architecture/HOST-INTEGRATION.md#H10 ACP")]
    public async Task ReplayAcceptsOnlySelectedSessionTextAndNeverRequestsATurn()
    {
        var cwd = OperatingSystem.IsWindows() ? "/C:/sample" : "/sample";
        var input = new StringReader("""
            {"id":1,"result":{"protocolVersion":1,"agentCapabilities":{"loadSession":true,"sessionCapabilities":{"list":{}}}}}
            {"id":2,"result":{"sessions":[{"sessionId":"b","cwd":"$cwd"}],"nextCursor":"next"}}
            {"id":3,"result":{"sessions":[{"sessionId":"a","cwd":"$cwd","title":"example","updatedAt":"2025-01-01T00:00:00Z"}]}}
            {"method":"session/update","params":{"sessionId":"a","update":{"sessionUpdate":"user_message_chunk","content":{"type":"text","text":"hello"}}}}
            {"method":"session/update","params":{"sessionId":"b","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"unrelated"}}}}
            {"method":"session/update","params":{"sessionId":"a","update":{"sessionUpdate":"agent_thought_chunk","content":{"type":"text","text":"private"}}}}
            {"method":"session/request_permission","id":"tool","params":{}}
            {"method":"session/update","params":{"sessionId":"a","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"a "}}}}
            {"method":"session/update","params":{"sessionId":"a","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"reply"}}}}
            {"id":4,"result":{"models":{"currentModelId":"demo"}}}
            {"id":5,"result":{}}
            """.Replace("$cwd", cwd));
        var output = new StringWriter();
        var rpc = new ACPHistory.Connection(input, output, default);
        await rpc.ListAsync();
        var messages = await rpc.ReadAsync("a");
        Assert.Equal(new[] { ("user", "hello"), ("assistant", "a reply") }, messages.Select(m => (m.Role, m.Text)));
        Assert.Equal("demo", rpc.Threads["a"].Model);
        await Assert.ThrowsAsync<ExternalAgentException>(() => rpc.ReadAsync("b"));
        var frames = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        Assert.Equal(6, frames.Length);
        Assert.Equal("next", frames[2].GetProperty("params").GetProperty("cursor").GetString());
        Assert.Equal("session/load", frames[3].GetProperty("method").GetString());
        Assert.Equal(OperatingSystem.IsWindows() ? @"C:\sample" : cwd, frames[3].GetProperty("params").GetProperty("cwd").GetString());
        Assert.Empty(frames[3].GetProperty("params").GetProperty("mcpServers").EnumerateArray());
        Assert.True(frames[4].TryGetProperty("error", out _));
        Assert.Equal("session/load", frames[5].GetProperty("method").GetString());
    }
}
