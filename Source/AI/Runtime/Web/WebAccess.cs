using System.Net;
using Heron.AI.MAF;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

// The product is attached only after AcceptRemote succeeds. Relay headers can
// exclude a request from local access, but can never grant remote execution.
internal readonly struct WebAccess
{
    private readonly IWebProduct? _product;
    private readonly HttpContext? _context;
    internal bool Remote => _product != null;
    internal bool Personal => _product?.PersonalRemote == true;
    internal bool Shared => _product?.SharedRemote == true;
    internal bool RemoteAgents { get; }
    internal bool InteractiveRemote => (Personal || Shared) && RemoteAgents;
    internal bool CanUseConfirmed => Host || Personal;
    internal bool CanDiscover => !Remote || RemoteAgents;
    internal bool TabOnly => Shared && !InteractiveRemote;
    internal bool SharedMachine { get; }
    internal bool WorkspaceRelay { get; }
    internal bool ModelGrant { get; }
    internal bool LocalModel { get; }
    internal bool Host { get; }
    internal bool LoopbackHost { get; }
    internal bool Local => !Remote && LoopbackHost;
    internal bool Workspace => Local || InteractiveRemote;

    internal WebAccess(WebSettings settings, HttpContext? context)
    {
        bool Header(string name) => context?.Request.Headers.ContainsKey(name) == true;
        WorkspaceRelay = Header("x-heron-workspace");
        ModelGrant = Header("x-dsh-model-grant");
        if (settings.GatewayOnly) return;
        _context = context;
        _product = context?.Items[typeof(WebProductContext)] as IWebProduct;
        RemoteAgents = _product?.CanUseRemoteAgents(context!) == true;
        SharedMachine = Shared && settings.ModelGatewayUrl == null;
        LocalModel = !Remote && !Header("x-dsh-model-remote") && !ModelGrant;
        Host = InteractiveRemote || LocalModel && !WorkspaceRelay;
        LoopbackHost = Host && context?.Connection.RemoteIpAddress is { } peer && IPAddress.IsLoopback(peer) &&
            !Header("Forwarded") && !Header("X-Forwarded-For");
    }

    internal object ChatCapabilities() => new
    {
        interactive = Host, workspace = Workspace, remote = Remote, tabOnly = TabOnly,
        canConfirm = CanUseConfirmed || TabOnly
    };

    internal void RequireHost()
    {
        if (!Host) throw new UnauthorizedAccessException();
    }

    internal void RequireWorkspace()
    {
        if (!Workspace) throw new UnauthorizedAccessException();
    }

    internal Guid? Tab => Shared && Guid.TryParseExact(_context!.Request.Headers["X-Heron-Tab"].ToString(), "D", out var id)
        && id != Guid.Empty ? id : null;

    internal WebPrompt Admit(WebPrompt prompt) => prompt with
    {
        LocalOrigin = Local, LocalSkills = Workspace, RemoteDesktopAccess = RemoteAgents
    };

    internal Uri? RemoteModelGateway => _product?.RemoteModelGateway;
    internal bool RemoteLocalModels => Personal && _product!.CanUseRemoteLocalModels(_context!);
    internal string? LoginOwner(string provider) => _product?.RemoteLoginOwner(_context!, provider);

    // All models of a provider share the same login for this request.
    internal string? ReusableOwner(string provider, ProviderLogin login)
    {
        if (!Shared || LoginOwner(provider) is not { } owner) return null;
        if (!_context!.Items.TryGetValue(login, out var match)) _context.Items[login] = match = login.CanReuse(owner);
        return match is true ? owner : null;
    }
}

// Group endpoints by the resource they use. Chat routes that also serve
// model-only callers decide their per-session permissions separately.
internal sealed class WebRoutes(WebApplication app, WebSettings settings)
{
    public RouteGroupBuilder Host { get; } = Group(app, settings, a => a.Host);
    public RouteGroupBuilder Workspace { get; } = Group(app, settings, a => a.Workspace);
    public RouteGroupBuilder Local { get; } = Group(app, settings, a => a.Local);

    private static RouteGroupBuilder Group(WebApplication app, WebSettings settings, Func<WebAccess, bool> allowed) =>
        app.MapGroup("").AddEndpointFilter((context, next) => allowed(settings.Access(context.HttpContext))
            ? next(context) : throw new UnauthorizedAccessException());
}
