using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Heron.ClientFramework.Infrastructure;
using Heron.ClientFramework.Plugins;
using Xunit;

namespace Heron.ClientFramework.Tests;

public sealed class ClientFrameworkL2Tests
{
    [Fact]
    [Anchor("Docs/client-framework.md#install-root-check")]
    public void Only_the_preliminary_scan_defers_pending_processes_and_exited_holders_do_not_block()
    {
        var pending = new InstallRootHolder(11, "reader.exe", "file");
        var external = pending with { Pid = 22 };
        var exited = pending with { Pid = 33 };
        InstallRootHolder[] holders = [pending, external, exited];
        var descendants = new HashSet<int>();
        bool IsRunning(int pid) => pid != exited.Pid;

        InstallRootHolders.BlockingHolders(holders, 1, descendants, new HashSet<int> { pending.Pid }, IsRunning)
            .Should().Equal(external);
        InstallRootHolders.BlockingHolders(holders, 1, descendants, null, IsRunning)
            .Should().Equal(pending, external);
    }
}
