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

    [Fact]
    [Anchor("Docs/client-framework.md")]
    public void Install_root_holders_parses_json_and_excludes_query_pid()
    {
        const string json = """
        {
          "processes": [
            { "pid": 123, "name": "FileLocksmithCLI.exe", "files": ["C:\\App\\foo.dll"] },
            { "pid": 456, "name": "Code.exe", "files": ["C:\\App\\bar.dll", "C:\\App\\baz.dll"] }
          ]
        }
        """;

        var holders = InstallRootHolders.ParseFileLocksmithJson(json, excludePid: 123);
        holders.Should().ContainSingle().Which.Should().Be(new InstallRootHolder(456, "Code.exe", "C:\\App\\bar.dll"));

        Assert.Throws<JsonException>(() => InstallRootHolders.ParseFileLocksmithJson("{}", 0));
    }

    [Theory]
    [InlineData("/updates/Setup.exe", "https://updates.example/updates/Setup.exe")]
    [InlineData("updates/Setup.exe", "https://updates.example/updates/Setup.exe")]
    [InlineData("https://cdn.example/Setup.exe?build=42", "https://cdn.example/Setup.exe?build=42")]
    [Anchor("Docs/client-framework.md")]
    public async Task Velopack_updater_parses_versions_and_checks_http_fallback(string downloadUrl, string expectedUrl)
    {
        VelopackClientUpdater.TryParseVersion("v2.3.93-agent.1+abc", out var v).Should().BeTrue();
        v.Should().Be(new Version(2, 3, 93));

        var payload = JsonSerializer.Serialize(new { version = "2.5.0", downloadUrl, fileSize = 1024, releaseNotes = "notes" });
        using var http = new HttpClient(new StubHandler(payload)) { BaseAddress = new Uri("https://updates.example/") };

        using var skipped = new VelopackClientUpdater(new ClientUpdateOptions
        {
            FeedUrl = "https://updates.example/updates",
            InstallerDownloadUrl = "https://updates.example/Setup.exe",
            LatestVersionApiPath = "api/version/latest",
            GetCurrentVersion = () => "2.4.0",
            SkipCheck = true,
            HttpClient = http,
        });
        (await skipped.CheckForUpdateAsync()).Should().BeNull();

        using var updater = new VelopackClientUpdater(new ClientUpdateOptions
        {
            FeedUrl = "https://updates.example/updates",
            InstallerDownloadUrl = "https://updates.example/Setup.exe",
            LatestVersionApiPath = "api/version/latest",
            GetCurrentVersion = () => "2.4.0",
            HttpClient = http,
        });
        var newer = await updater.CheckForUpdateAsync();
        newer.Should().NotBeNull();
        newer!.Version.Should().Be("2.5.0");
        newer.DownloadUrl.Should().Be(expectedUrl);
        newer.FileSize.Should().Be(1024);
        newer.IsAutomaticUpdate.Should().BeFalse();

        (await updater.CheckForUpdateAsync("2.5.0")).Should().BeNull();
    }

    [Fact]
    [Anchor("Docs/client-framework.md")]
    public void Product_assembly_cli_parses_options_and_builds_mac_plist()
    {
        ClientProductAssemblyCli.NormalizeTargetPlatform("win-x64").Should().Be("Win64");
        ClientProductAssemblyCli.NormalizeTargetPlatform("osx-arm64").Should().Be("Mac");
        ClientProductAssemblyCli.NormalizeTargetPlatform("linux-x64").Should().Be("Linux");

        var parsed = ClientProductAssemblyCli.ParseOptions([
            "--repository", "R",
            "--edition", "E",
            "--plugin-package", "P1",
            "--plugin-package", "P2",
        ]);
        parsed["--plugin-package"].Should().Equal("P1", "P2");

        Assert.Throws<ArgumentException>(() => ClientProductAssemblyCli.ParseOptions(["--edition", "A", "--edition", "B"]));

        var options = new MacDevelopmentBundleOptions(
            "com.example.debug.",
            "Example",
            "Example",
            "Example.Client",
            "Example.icns");
        var plistA = MacDevelopmentBundle.BuildInfoPlist("/tmp/out", options);
        var plistB = MacDevelopmentBundle.BuildInfoPlist("/tmp/out", options);
        plistA.Should().Be(plistB);
        plistA.Should().Contain("com.example.debug.");
        plistA.Should().Contain("<string>Example.icns</string>");
        using var plistBytes = new MemoryStream(Encoding.UTF8.GetBytes(plistA));
        XDocument.Load(plistBytes).Root!.Name.LocalName.Should().Be("plist");
    }

    private sealed class StubHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
    }
}
