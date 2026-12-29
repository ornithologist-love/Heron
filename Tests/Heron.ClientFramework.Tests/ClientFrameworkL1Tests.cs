using System.Text.Json;
using FluentAssertions;
using Heron.ClientFramework.Infrastructure;
using Heron.ClientFramework.Plugins;
using Heron.ClientFramework.Runtime;
using Heron.ClientFramework.Shell;
using Xunit;

namespace Heron.ClientFramework.Tests;

public sealed class ClientFrameworkL1Tests
{
    [Fact]
    [Anchor("Docs/client-framework.md")]
    [Anchor("Docs/client-framework.md#install-root-check")]
    public void UpdateOnlyWaitsForLiveExternalProcessesOutsideTheHostTree()
    {
        var snapshot = new WebView2ProcessLifetime.ProcessEntry[]
        {
            new(100, 1, "Host.exe"),
            new(200, 100, "msedgewebview2.exe"),
            new(201, 200, "msedgewebview2.exe"),
            new(202, 100, "helper.exe"),
            new(203, 202, "msedgewebview2.exe"),
            new(999, 500, "msedgewebview2.exe"),
        };

        var descendants = WebView2ProcessLifetime.FindDescendantProcessIds([100], snapshot);
        descendants.Should().BeEquivalentTo([200, 201, 202, 203]);

        var webviews = WebView2ProcessLifetime.FindOwnedWebViewProcessIds(100, snapshot);
        webviews.Should().BeEquivalentTo([200, 201, 203]);

        var pending = new InstallRootHolder(11, "reader.exe", "file");
        var external = pending with { Pid = 999 };
        var exited = pending with { Pid = 33 };
        InstallRootHolder[] holders = [pending with { Pid = 100 }, pending with { Pid = 203 }, pending, external, exited];
        bool IsRunning(int pid) => pid != exited.Pid;
        var owned = descendants.ToHashSet();
        InstallRootHolders.BlockingHolders(holders, 100, owned, new HashSet<int> { pending.Pid }, IsRunning)
            .Should().Equal(external);
        InstallRootHolders.BlockingHolders(holders, 100, owned, null, IsRunning)
            .Should().Equal(pending, external);
    }

    [Fact]
    [Anchor("Docs/client-framework.md")]
    public void Client_smoke_run_parses_argument_and_writes_ready_and_failure_json()
    {
        var root = Path.Combine(Path.GetTempPath(), "heron-smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var resultPath = Path.Combine(root, "nested", "smoke.json");
            ClientSmokeRun.ReadResultPath(["--foo", "--smoke-result", resultPath]).Should().Be(Path.GetFullPath(resultPath));
            ClientSmokeRun.ReadResultPath(["--smoke-result"]).Should().BeNull();

            var plugins = new[]
            {
                new PluginStatus("heron.alpha", PluginState.Running, null, "1.0.0", DisplayName: "Alpha") { Description = "desc" },
            };
            ClientSmokeRun.WriteReady("local", null, "recovered", plugins, ["alpha.main"], resultPath);
            using (var doc = JsonDocument.Parse(File.ReadAllText(resultPath)))
            {
                doc.RootElement.GetProperty("ready").GetBoolean().Should().BeTrue();
                doc.RootElement.GetProperty("edition").GetString().Should().Be("local");
                doc.RootElement.GetProperty("recovery_message").GetString().Should().Be("recovered");
                doc.RootElement.GetProperty("plugins").GetArrayLength().Should().Be(1);
                doc.RootElement.GetProperty("pages").EnumerateArray().Select(e => e.GetString()).Should().Equal("alpha.main");
            }

            ClientSmokeRun.WriteStartupFailure(new InvalidOperationException("boom"), resultPath);
            using (var doc = JsonDocument.Parse(File.ReadAllText(resultPath)))
            {
                doc.RootElement.GetProperty("ready").GetBoolean().Should().BeFalse();
                doc.RootElement.GetProperty("startup_error").GetString().Should().Contain("boom");
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
