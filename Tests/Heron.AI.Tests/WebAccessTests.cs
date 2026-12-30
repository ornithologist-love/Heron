using System.Net;
using System.Text.Json;
using Heron.AI.MAF;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace Heron.AI.Tests;

[Anchor("Source/AI/Docs/architecture/HOST-INTEGRATION.md#远程交互权限")]
public sealed class WebAccessTests
{
    private sealed class Product(bool shared) : IWebProduct
    {
        public object? Features => null;
        public bool PersonalRemote => !shared;
        public bool SharedRemote => shared;
        public void Register(RouteGroupBuilder routes, WebProductContext context) { }
        public void Dispose() { }
    }

    private static DefaultHttpContext Request(Product? product = null)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        if (product != null)
        {
            context.Items[typeof(WebProductContext)] = product;
            context.Request.Headers["X-Dsh-Model-Remote"] = "1";
        }
        return context;
    }

    private static readonly ChannelModel Model = new(
        new("fixture", new Uri("http://127.0.0.1/"), "openai-completions", "pear"), false, false);

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public void AuthenticatedLocalAndRemoteRequestsShareFullHostCapabilities(bool? shared)
    {
        var settings = new WebSettings();
        var access = settings.Access(Request(shared.HasValue ? new Product(shared.Value) : null));
        Assert.True(access.Host && access.Workspace && access.CanUseConfirmed);
        Assert.False(access.TabOnly);
        Assert.Equal(shared.HasValue, access.Remote && access.InteractiveRemote && access.RemoteAgents);

        var create = new CreateChat(Model.ID, "default", UseDefaultPermission: true);
        var session = ChatPermission.Create(create, Model, access, () => "workspace-write");
        var input = access.Admit(new(Guid.NewGuid().ToString(), "plum", Permission: session.Name, Mode: "queue"));
        session.ValidateTurn(access, Model, input, busy: true, queued: false);
        var turn = new TurnAccess(session, settings.Access(null), Model, [input], queued: shared.HasValue);
        Assert.True(turn.LocalAgents && turn.PersonalSkills);
        Assert.False(turn.FullAccess || turn.ReadOnly || turn.Jobs);
        Assert.Equal(shared.HasValue, turn.RemoteDesktop);
        Assert.Equal(session, session.Change(new(Effort: "low"), Model, access, active: true));
        Assert.Throws<UnauthorizedAccessException>(() => session.Change(new(Permission: ChatPermission.FullAccess), Model, access, false));
        var confirmed = session.Change(new(Permission: ChatPermission.FullAccess, ConfirmFullAccess: true), Model, access, false);
        Assert.True(confirmed.Fork(Model, access).Confirmed);
        var scheduled = new TurnAccess(confirmed, access, Model, [input with { Schedule = new("task", "run") }], false);
        Assert.False(scheduled.FullAccess || scheduled.LocalAgents || scheduled.PersonalSkills);
    }

    [Fact]
    public void GatewayOnlyDisablesHostWorkspaceAndKeepsModelCredentialRoutingSeparate()
    {
        var gatewayOnly = new WebSettings { ModelGatewayUrl = "http://127.0.0.1/api/model-gateway/", ModelGatewayMode = null };
        var access = gatewayOnly.Access(Request(new(true)));
        Assert.False(access.Host || access.Workspace || access.CanUseConfirmed || access.RemoteAgents);
        Assert.Throws<UnauthorizedAccessException>(access.RequireHost);
        Assert.Throws<UnauthorizedAccessException>(access.RequireWorkspace);

        var normal = new WebSettings { ModelGatewayUrl = "http://127.0.0.1/api/model-gateway/", ModelGatewayMode = "remote" };
        var remote = normal.Access(Request(new(true)));
        var agent = Model with { Agent = new("fixture", Protocol: "codex", Model: "pear") };
        Assert.True(agent.RemoteAvailable(remote));
        Assert.True(JsonSerializer.SerializeToElement(agent.DescribeRemote(remote)).GetProperty("agentCommands").GetBoolean());
        Assert.False(remote.LocalModel);
        Assert.False(JsonSerializer.Deserialize<WebPrompt>(JsonSerializer.Serialize(remote.Admit(new("one", "pear"))))!.RemoteDesktopAccess);
    }
}
