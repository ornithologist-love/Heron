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
    private sealed class Product(bool shared, bool granted) : IWebProduct
    {
        public object? Features => null;
        public bool PersonalRemote => !shared;
        public bool SharedRemote => shared;
        public bool CanUseRemoteAgents(HttpContext context) => granted;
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
    public void InteractiveChatAndQueueUseTheSelectedPermissionWithoutElevation(bool? shared)
    {
        var settings = new WebSettings();
        var access = settings.Access(Request(shared.HasValue ? new Product(shared.Value, true) : null));
        Assert.True(access.Workspace);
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
        Assert.Equal(!shared.HasValue, confirmed.Fork(Model, access).Confirmed);
        var scheduled = new TurnAccess(confirmed, access, Model, [input with { Schedule = new("task", "run") }], false);
        Assert.False(scheduled.FullAccess || scheduled.LocalAgents || scheduled.PersonalSkills);
    }

    [Fact]
    public void TargetCommandsAndDesktopRequireTheCurrentGrantAndTheWholeBatch()
    {
        var settings = new WebSettings { ModelGatewayUrl = "http://127.0.0.1/api/model-gateway/", ModelGatewayMode = "remote" };
        var granted = settings.Access(Request(new(true, true)));
        var denied = settings.Access(Request(new(true, false)));
        var agent = Model with { Agent = new("fixture", Protocol: "codex", Model: "pear") };
        Assert.True(agent.RemoteAvailable(granted));
        Assert.True(JsonSerializer.SerializeToElement(agent.DescribeRemote(granted)).GetProperty("agentCommands").GetBoolean());
        Assert.False(agent.RemoteAvailable(denied));
        Assert.Throws<UnauthorizedAccessException>(denied.RequireWorkspace);
        var prompt = granted.Admit(new("one", "pear"));
        var other = denied.Admit(prompt with { ID = "two" });
        Assert.False(new TurnAccess(new(false), granted, Model, [prompt, other], false).RemoteDesktop);
        Assert.False(new TurnAccess(new(true), granted, Model, [prompt], false).RemoteDesktop);
        Assert.False(JsonSerializer.Deserialize<WebPrompt>(JsonSerializer.Serialize(prompt))!.RemoteDesktopAccess);
        var relay = Request();
        relay.Request.Headers["X-Dsh-Model-Remote"] = "1";
        Assert.False(settings.Access(relay).Workspace);
        Assert.False((settings with { ModelGatewayMode = null }).Access(Request()).Host);
    }

    [Fact]
    public void SharedTabConfirmationNeverBecomesAStoredOrTransferableGrant()
    {
        var settings = new WebSettings();
        var request = Request(new(true, false));
        request.Request.Headers["X-Heron-Tab"] = Guid.NewGuid().ToString();
        var access = settings.Access(request);
        var session = new ChatPermission(true).Change(new(Permission: ChatPermission.FullAccess, ConfirmFullAccess: true),
            Model, access, active: false);
        Assert.Equal(ChatPermission.FullAccess, session.Effective(access));
        Assert.Equal("read-only", session.Name);
        Assert.Equal("read-only", session.Effective(settings.Access(Request(new(true, false)))));
        Assert.Equal("read-only", session.Fork(Model, access).Name);
    }
}
