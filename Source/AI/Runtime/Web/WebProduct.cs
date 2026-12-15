using System.Runtime.Loader;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Heron.AI.MAF;

public sealed record WebProductContext(string StateDir, string? Integration, string? IdentityFile,
    string? ConfigurationFile, string? LocalRoot, string? Edition, CancellationToken Stopping);

public interface IWebProduct : IDisposable
{
    object? Features { get; }
    string? LegacyQuotaToken(string provider, Uri endpoint) => null;
    void Register(RouteGroupBuilder routes, WebProductContext context);
}

internal static class WebProduct
{
    // This is a single build-time product adapter. Never resolve executable
    // code from the user's state directory, plugin list, or a request.
    public static IWebProduct? Attach(WebApplication app, WebSettings settings)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "product", "Heron.AI.Product.Web.dll");
        if (settings.GatewayOnly || !File.Exists(path)) return null;
        var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
        var type = assembly.ExportedTypes.Single(t => !t.IsAbstract && typeof(IWebProduct).IsAssignableFrom(t));
        var product = (IWebProduct)Activator.CreateInstance(type)!;
        var group = app.MapGroup("/api/team").AddEndpointFilter(async (context, next) =>
        {
            HostFeatures.Local(settings, context.HttpContext.Request);
            WorkspaceFiles.Local(context.HttpContext);
            return await next(context);
        });
        product.Register(group, new(settings.StateDir, settings.HostIntegration, settings.IdentityFile,
            settings.ConfigurationFile, settings.LocalRoot, settings.HostEdition, app.Lifetime.ApplicationStopping));
        return product;
    }
}
