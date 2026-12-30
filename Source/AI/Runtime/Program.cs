using System.Text;
using System.Text.Json;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
if (args is ["--workflow-mcp", var pipeName])
{
    await WorkflowMCP.RelayAsync(pipeName);
    return;
}
if (args.FirstOrDefault() == "--agent-plugin")
{
    Environment.ExitCode = await PluginCommand.RunAsync(args[1..]);
    return;
}
if (args.FirstOrDefault() == "--acp")
{
    try { await ACPHost.RunAsync(args[1..]); }
    catch (Exception error)
    {
        Console.Error.WriteLine($"[ACP] Startup failed ({error.GetType().Name}).");
        Environment.ExitCode = 1;
    }
    return;
}
if (args is ["--product-command", var productState, .. var command])
{
    try { Environment.ExitCode = await Heron.AI.MAF.WebProduct.RunAsync(productState, command); }
    catch (Exception e)
    {
        Console.Error.WriteLine(e is InvalidDataException or InvalidOperationException ? e.Message : e.GetType().Name);
        Environment.ExitCode = 1;
    }
    return;
}
if (args.FirstOrDefault() == "--automation")
{
    Environment.ExitCode = await AutomationHost.RunAsync(args[1..]);
    return;
}
if (args is ["--migrate-history", "--dry-run", "--state-dir", var profile])
{
    var state = Path.GetFullPath(profile);
    Environment.ExitCode = new HistoryImport(new WebSettings { StateDir = state, Workspace = Path.Combine(state, "workspace") }).DryRun();
    return;
}
if (args is ["--read-transcript", var transcript])
{
    try { Console.WriteLine(JsonSerializer.Serialize(HistoryImport.ReadFile(transcript).Items, Bridge.Json)); }
    catch (Exception e) { Console.Error.WriteLine(e.GetType().Name); Environment.ExitCode = 1; }
    return;
}
if (args.FirstOrDefault() == "--web" || args is ["--headless", "serve", ..])
{
    try { await WebHost.RunAsync(args[0] == "--web" ? args[1..] : args[2..], headless: args[0] == "--headless"); }
    catch (Exception error)
    {
        Console.Error.WriteLine($"[Heron Web] {error.GetType().Name}: {error.Message}");
        Environment.ExitCode = 1;
    }
    return;
}
if (args.FirstOrDefault() == "--mxc-exec")
{
    Environment.ExitCode = await MXCSandbox.RunHostAsync(args);
    return;
}
using var lifetime = new CancellationTokenSource();
var bridge = new Bridge();
var hosted = args.Length == 0;
RunBudget? budget = null;
try
{
    if (args is ["--mcp-login", var pluginServer, "--state-dir", var stateRoot])
    {
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; lifetime.Cancel(); };
        var plugins = new PluginCatalog(Path.GetFullPath(stateRoot));
        var target = plugins.ForLogin(pluginServer);
        await MCPServer.LoginAsync(target, lifetime.Token);
        plugins.MarkConnected(target.ServerName);
        return;
    }
    if (args is ["--mcp-login", var server])
    {
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; lifetime.Cancel(); };
        await MCPServer.LoginAsync(server, lifetime.Token);
        return;
    }
    if (args is ["--provider-key", var providerId])
    {
        var channel = await ModelProvider.ResolveAsync(providerId, "default", lifetime.Token);
        await channel.SetKeyAsync(lifetime.Token);
        Console.Error.WriteLine($"[MAF] Key saved for {channel.ID}.");
        return;
    }
    var direct = hosted ? null : await Headless.ParseAsync(args, lifetime.Token);
    string model, state, prompt, provider, sessionID, turnID;
    string? promptHash = null;
    HostTool[] native;
    WebTurn? web = null;
    var orchestrate = true;
    if (direct != null)
    {
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; lifetime.Cancel(); };
        (model, state, provider, sessionID, turnID) =
            (direct.Provider.Model, direct.State, direct.Provider.Endpoint.AbsoluteUri, direct.SessionID, direct.TurnID);
        provider = TurnStore.Hash(new { provider, direct.Provider.ID, direct.Provider.API, direct.Workspace,
            direct.Skills, direct.ExtraSkills, mcp = direct.MCP.Select(s => s with { OAuth = s.OAuth is { } auth ? auth with { Tokens = null } : null }),
            direct.Sandbox, direct.ReadOnly });
        prompt = direct.Interactive ? Console.ReadLine() ?? "" : await Console.In.ReadToEndAsync(lifetime.Token);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        native = [];
    }
    else
    {
        var input = JsonSerializer.Deserialize<JsonElement>(Console.ReadLine() ?? throw new EndOfStreamException());
        string Field(string name) => input.GetProperty(name).GetString()!;
        (model, state, provider, sessionID, turnID) =
            (Field("model"), Field("state"), Field("provider"), Field("sessionId"), Field("turnId"));
        prompt = Field("prompt");
        promptHash = Field("promptHash");
        orchestrate = input.GetProperty("orchestrate").GetBoolean();
        _ = Task.Run(() => bridge.PumpAsync(lifetime));
        if (input.TryGetProperty("web", out var config))
        {
            web = config.Deserialize<WebTurn>(Bridge.Json)!;
            await web.InitializeAsync(provider, model, bridge, lifetime.Token);
            provider = TurnStore.Hash(new { provider, web.Route, web.Memory, web.SkillsRoot,
                web.Workspace, mcp = web.Servers.Select(s => s with { OAuth = s.OAuth is { } auth ? auth with { Tokens = null } : null }) });
        }
        native = input.GetProperty("tools").EnumerateArray().Select(s => new HostTool(bridge, s)).ToArray();
    }

    using var store = new TurnStore(state, provider, model, sessionID, turnID, new
    {
        prompt, promptHash, orchestrate, direct?.Window, direct?.Output, direct?.Interactive,
        webInput = web == null ? null : new { web.Messages, web.Window, web.Output, web.Endpoint, web.API },
        tools = native.OrderBy(t => t.Name, StringComparer.Ordinal).Select(t => new { t.Name, t.JsonSchema })
    });
    budget = RunBudget.FromEnvironment(lifetime, store);
    var runtime = new TurnRuntime(direct, web, bridge, model, native, store, budget);
    if (!hosted) Console.Error.WriteLine($"[Pregel] {store.ID} owner={store.Previous.Owner}");
    var committed = await TurnEngine.RunAsync(runtime, store, state, prompt, orchestrate, lifetime.Token);
    if (hosted) Bridge.Send(new { kind = "done" });
    else
    {
        Console.WriteLine();
        Console.Error.WriteLine($"[Pregel] {store.ID} completed owner={committed.Owner}");
    }
}
catch (Exception error)
{
    var message = budget?.Failure ?? error.Message;
    if (hosted) Bridge.Send(new { kind = "error", message });
    else Console.Error.WriteLine(message);
    Environment.ExitCode = error is ArgumentException ? 2 : 1;
}
finally { budget?.Dispose(); }
