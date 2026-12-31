using Heron.AI.MAF;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

// Host authentication (local bearer or TOF/carrier relay) is the access boundary.
// WebAccess only distinguishes GatewayOnly from normal host operation and routes model credentials.
internal readonly struct WebAccess
{
    private readonly IWebProduct? _product;
    private readonly HttpContext? _context;
    internal bool Remote => _product != null;
    internal bool Personal => _product?.PersonalRemote == true;
    internal bool Shared => _product?.SharedRemote == true;
    internal bool RemoteAgents => Remote && Host;
    internal bool InteractiveRemote => Remote && Host;
    internal bool CanUseConfirmed => Host;
    internal bool CanDiscover => Host;
    internal bool TabOnly => false;
    internal bool SharedMachine { get; }
    internal bool WorkspaceRelay { get; }
    internal bool ModelGrant { get; }
    internal bool LocalModel { get; }
    internal bool Host { get; }
    internal bool Local => !Remote && Host;
    internal bool Workspace => Host;

    internal WebAccess(WebSettings settings, HttpContext? context)
    {
        bool Header(string name) => context?.Request.Headers.ContainsKey(name) == true;
        WorkspaceRelay = Header("x-heron-workspace");
        ModelGrant = Header("x-dsh-model-grant");
        if (settings.GatewayOnly) return;
        _context = context;
        _product = context?.Items[typeof(WebProductContext)] as IWebProduct;
        Host = true;
        SharedMachine = Shared && settings.ModelGatewayUrl == null;
        LocalModel = !Remote && !Header("x-dsh-model-remote") && !ModelGrant;
    }

    // The initiating HTTP request ends before the model chooses a member. Retain
    // the authenticated identity, never a disposed request or a per-turn grant.
    private readonly Dictionary<string, string>? _owners;

    private WebAccess(WebAccess access, Dictionary<string, string> owners)
    {
        _product = access._product;
        _owners = owners;
        Host = access.Host;
        SharedMachine = access.SharedMachine;
        LocalModel = access.LocalModel;
        WorkspaceRelay = access.WorkspaceRelay;
        ModelGrant = access.ModelGrant;
    }

    internal WebAccess ForDelegation(ChannelModel[] routes)
    {
        var owners = new Dictionary<string, string>();
        if (SharedMachine && !ModelGrant)
            foreach (var route in routes)
                if (route.RemoteOwner(this) is { } owner) owners[route.Provider.ID] = owner;
        return new(this, owners);
    }

    internal object ChatCapabilities() => new
    {
        interactive = Host, workspace = Workspace, remote = Remote, tabOnly = false,
        canConfirm = CanUseConfirmed
    };

    internal void RequireHost()
    {
        if (!Host) throw new UnauthorizedAccessException();
    }

    internal void RequireWorkspace()
    {
        if (!Workspace) throw new UnauthorizedAccessException();
    }

    internal WebPrompt Admit(WebPrompt prompt) => prompt with
    {
        LocalOrigin = Local, LocalSkills = Host, RemoteDesktopAccess = RemoteAgents
    };

    internal Uri? RemoteModelGateway => _product?.RemoteModelGateway;
    internal bool RemoteLocalModels => Personal && Host;
    internal string? LoginOwner(string provider) => _context == null ? _owners?.GetValueOrDefault(provider) :
        _product?.RemoteLoginOwner(_context, provider);

    // All models of a provider share the same login for this request.
    internal string? ReusableOwner(string provider, ProviderLogin login)
    {
        if (!Shared || LoginOwner(provider) is not { } owner) return null;
        if (_context == null) return login.CanReuse(owner) ? owner : null;
        if (!_context.Items.TryGetValue(login, out var match)) _context.Items[login] = match = login.CanReuse(owner);
        return match is true ? owner : null;
    }
}

// Non-gateway endpoints share one host gate; authentication happens at the transport/relay boundary.
internal sealed class WebRoutes(WebApplication app, WebSettings settings)
{
    private readonly RouteGroupBuilder _enabled = app.MapGroup("").AddEndpointFilter((context, next) =>
        settings.Access(context.HttpContext).Host ? next(context) : throw new UnauthorizedAccessException());
    public RouteGroupBuilder Host => _enabled;
    public RouteGroupBuilder Workspace => _enabled;
    public RouteGroupBuilder Local => _enabled;
}
