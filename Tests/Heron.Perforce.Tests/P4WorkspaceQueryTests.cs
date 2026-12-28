using FluentAssertions;
using Heron.Core.Process;
using Xunit;

namespace Heron.Perforce.Tests;

[Anchor("Docs/perforce.md#workspace-queries")]
public sealed class P4WorkspaceQueryTests
{
    [Fact]
    public async Task Explicit_route_survives_owner_filter_and_keeps_server_identity_separate()
    {
        var runner = new TaggedRunner();
        using var transport = new P4CliTransport(runner);
        var queries = new P4WorkspaceQueries(transport);
        var route = P4CallContext.ForConnection(null, ".", "login", "ssl:proxy:1666");

        var connection = await queries.ReadConnectionAsync(route, default);

        connection.Success.Should().BeTrue();
        connection.Value.Context.Should().Be(route);
        connection.Value.ServerIdentity.Should().Be("origin:1666");
        var clients = await queries.ListClientsAsync(connection.Value, null, "owner", default);
        clients.Value.Should().ContainSingle().Which.Owner.Should().Be("owner");
        runner.ClientArguments.Should().ContainInOrder("-u", "login", "-p", "ssl:proxy:1666", "clients", "-u", "owner");
    }

    private sealed class TaggedRunner : IProcessRunner
    {
        public IReadOnlyList<string> ClientArguments { get; private set; } = [];

        public Task<ProcessResult> RunAsync(string executable, IReadOnlyList<string> arguments, string workingDirectory,
            IReadOnlyDictionary<string, string>? environment = null, string? standardInput = null,
            Action<string, string>? output = null, CancellationToken cancellationToken = default, ProcessOutputCapture? capture = null)
        {
            if (arguments.Contains("info"))
                return Task.FromResult(new ProcessResult(0, "... userName login\n... serverAddress origin:1666", ""));
            if (!arguments.Contains("clients")) throw new InvalidOperationException("Unexpected P4 command");
            ClientArguments = arguments;
            return Task.FromResult(new ProcessResult(0, "... client workspace\n... Owner owner", ""));
        }
    }
}
