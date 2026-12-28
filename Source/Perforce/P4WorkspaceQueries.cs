namespace Heron.Perforce;

/// <summary>A login route and the server facts observed on that route, not the workspace Owner.</summary>
public sealed record P4WorkspaceConnectionFacts(P4CallContext Context, P4ServerFacts Server)
{
    public string ServerIdentity => string.IsNullOrWhiteSpace(Server.ServerAddress) ? Context.Port ?? "" : Server.ServerAddress;
}

/// <summary>Read-only workspace queries. Each caller decides which clients to display.</summary>
public sealed class P4WorkspaceQueries(IP4Transport transport)
{
    public async Task<P4Query<P4WorkspaceConnectionFacts>> ReadConnectionAsync(P4CallContext context, CancellationToken token)
    {
        var query = await transport.GetServerFacts(context, token).ConfigureAwait(false);
        if (!query.Success) return P4Query<P4WorkspaceConnectionFacts>.Fail(query.Kind, query.Detail);

        var facts = query.Value;
        var port = context.Port;
        if (string.IsNullOrWhiteSpace(port))
        {
            var setting = await transport.ReadSetting("P4PORT", token).ConfigureAwait(false);
            port = setting.Success && !string.IsNullOrWhiteSpace(setting.Value)
                ? setting.Value
                : string.IsNullOrWhiteSpace(facts.ProxyAddress) ? facts.ServerAddress : facts.ProxyAddress;
        }
        return P4Query<P4WorkspaceConnectionFacts>.Ok(new(context with { Port = port, User = context.User ?? facts.UserName }, facts));
    }

    public Task<P4Query<IReadOnlyList<P4ClientRecord>>> ListClientsAsync(P4WorkspaceConnectionFacts connection,
        string? nameFilter, string? owner, CancellationToken token) =>
        owner is null
            ? transport.Clients(connection.Context with { Client = null }, nameFilter, null, token)
            : transport.ClientsOwnedBy(connection.Context with { Client = null }, owner, nameFilter, token);

    public Task<P4Query<P4ClientSpecRecord>> ReadClientSpecAsync(P4CallContext context, string client, CancellationToken token) =>
        transport.ReadClientSpec(context, client, token);

    public async Task<P4Query<IReadOnlyList<P4ClientViewEntry>>> ReadClientViewAsync(P4CallContext context, string client, CancellationToken token)
    {
        var spec = await ReadClientSpecAsync(context, client, token).ConfigureAwait(false);
        return spec.Success
            ? P4Query<IReadOnlyList<P4ClientViewEntry>>.Ok(P4ClientViewEntry.Parse(spec.Value.Fields))
            : P4Query<IReadOnlyList<P4ClientViewEntry>>.Fail(spec.Kind, spec.Detail);
    }

    public async Task<P4Query<P4StreamSpec>> ReadStreamSpecAsync(P4CallContext context, string stream, CancellationToken token)
    {
        var spec = await transport.ReadStreamSpec(context, stream, token).ConfigureAwait(false);
        return spec.Success
            ? P4Query<P4StreamSpec>.Ok(P4StreamSpec.FromFields(stream, spec.Value))
            : P4Query<P4StreamSpec>.Fail(spec.Kind, spec.Detail);
    }

    public Task<P4Query<IReadOnlyList<P4Mapping>>> ResolvePathsAsync(P4CallContext context, IReadOnlyList<string> fileSpecs, CancellationToken token) =>
        transport.Where(context, fileSpecs, token);
}
