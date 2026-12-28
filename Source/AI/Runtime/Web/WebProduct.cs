using System.Runtime.Loader;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Heron.AI.MAF;

public sealed record WebProductContext(string StateDir, string? Integration, string? IdentityFile,
    string? ConfigurationFile, string? LocalRoot, string? Edition, CancellationToken Stopping)
{
    public Action<string, string, IReadOnlyList<AGUIModel>> PublishAGUIModels { get; internal init; } = (_, _, _) => { };
    public Func<string, bool> IsEnabledContent { get; internal init; } = _ => false;
    public ProductCredential Credential(string name) => new(StateDir, name);
}

public sealed class ProductCredential
{
    private readonly ProtectedStore _store;
    internal ProductCredential(string state, string name) => _store = new("web-product", TurnStore.Hash(new { state, name }));
    public T? Read<T>() where T : class => _store.Read<T>();
    public Task WriteAsync<T>(T value, CancellationToken token) => _store.WriteAsync(value, token);
}

public delegate Task<string> ProductTool(string server, string tool, object arguments);

public interface IWebProduct : IDisposable
{
    object? Features { get; }
    void Started(int loopbackPort) { }
    bool AcceptRemote(HttpRequest request) => false;
    bool PersonalRemote => false;
    bool SharedRemote => false;
    bool CanUseRemoteAgents(HttpContext context) => false;
    bool CanUseRemoteLocalModels(HttpContext context) => false;
    string? RemoteLoginOwner(HttpContext context, string provider) => null;
    Uri? RemoteModelGateway => null;
    string? LegacyQuotaToken(string provider, Uri endpoint) => null;
    Task<int> RunAsync(string[] args, ProductTool call) => throw new NotSupportedException();
    void Register(RouteGroupBuilder routes, WebProductContext context);
}

internal static class WebProduct
{
    // This is a single build-time product adapter. Never resolve executable
    // code from the user's state directory, plugin list, or a request.
    public static async Task<int> RunAsync(string state, string[] args)
    {
        var settings = new WebSettings { StateDir = Path.GetFullPath(state) };
        using var product = Load(settings) ?? throw new InvalidOperationException("Missing product adapter.");
        var clients = new Dictionary<string, McpClient>();
        async Task<string> Call(string server, string tool, object arguments)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            if (!clients.TryGetValue(server, out var client))
            {
                var endpoint = settings.Plugins.Servers().SingleOrDefault(s => s.ServerName == server && s.Transport != "stdio")
                    ?? throw new InvalidOperationException($"未启用 {server}");
                try { clients[server] = client = await McpClient.CreateAsync(endpoint.TransportFor(false), cancellationToken: timeout.Token); }
                catch (Exception ex) when (MCPServer.ConnectionIssue(ex) is { } reason)
                {
                    throw new InvalidDataException($"{server}：{reason}");
                }
            }
            var result = await client.CallToolAsync(tool, JsonSerializer.SerializeToElement(arguments)
                .Deserialize<Dictionary<string, object?>>()!, cancellationToken: timeout.Token);
            if (result.IsError == true) throw new InvalidOperationException($"{server} {tool} 调用失败");
            return JsonSerializer.Serialize(result);
        }
        try { return await product.RunAsync(args, Call); }
        finally { foreach (var client in clients.Values) await client.DisposeAsync(); }
    }

    private static IWebProduct? Load(WebSettings settings)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "product", "Heron.AI.Product.Web.dll");
        if (settings.GatewayOnly || !File.Exists(path)) return null;
        var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
        var type = assembly.ExportedTypes.Single(t => !t.IsAbstract && typeof(IWebProduct).IsAssignableFrom(t));
        return (IWebProduct)Activator.CreateInstance(type)!;
    }

    public static IWebProduct? Attach(WebApplication app, WebSettings settings, ProductAGUICatalog catalog)
    {
        var product = Load(settings);
        if (product == null) return null;
        var group = app.MapGroup("/api/team").AddEndpointFilter(async (context, next) =>
        {
            HostFeatures.Local(settings, context.HttpContext.Request);
            WorkspaceFiles.Local(context.HttpContext);
            return await next(context);
        });
        product.Register(group, new(settings.StateDir, settings.HostIntegration, settings.IdentityFile,
            settings.ConfigurationFile, settings.LocalRoot, settings.HostEdition, app.Lifetime.ApplicationStopping)
            { PublishAGUIModels = catalog.Publish, IsEnabledContent = settings.Plugins.IsActiveContent });
        return product;
    }
}
