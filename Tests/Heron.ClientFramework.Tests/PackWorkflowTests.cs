using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Heron.Core.Process;
using Xunit;

namespace Heron.ClientFramework.Tests;

public sealed class PackWorkflowTests
{
    [Theory]
    [InlineData("7.3", "item", false)]
    [InlineData("7.3", "default", false)]
    [InlineData("7.3", null, true)]
    [InlineData("8.0", "item", true)]
    [InlineData("8.0", "default", true)]
    [Anchor("Docs/client-framework.md#host-interface-identity")]
    public async Task SuppressionFileRequiresANewerHostMajor(string hostApi, string? suppressionLocation, bool allowed)
    {
        using var fixture = new PackFixture(hostApi);
        if (suppressionLocation != null) fixture.WriteSuppression(useDefaultPath: suppressionLocation == "default");

        var result = await fixture.RunAsync("-List");

        if (allowed)
        {
            Assert.True(result.ExitCode == 0, result.StandardError);
            using var plan = JsonDocument.Parse(result.StandardOutput);
            Assert.Equal(hostApi, plan.RootElement.GetProperty("HostApi").GetString());
        }
        else
        {
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("API compatibility suppressions require a new host_api major", result.StandardError);
            Assert.Contains("Heron.ClientControls", result.StandardError);
            Assert.Empty(result.StandardOutput.Trim());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Anchor("Docs/package-workflow.md#build-and-deliver")]
    public async Task SameVersionArchiveCanOnlyBeReusedWithIdenticalBytes(bool sameBytes)
    {
        using var fixture = new PackFixture("7.3");
        var destination = Directory.CreateDirectory(fixture.Output).FullName;
        var archives = fixture.PrepareArchives();
        var incoming = archives[^1];
        var existing = Path.Combine(destination, Path.GetFileName(incoming));
        if (sameBytes) File.Copy(incoming, existing);
        else PackFixture.WriteArchive(existing, "existing payload");
        var oldBytes = File.ReadAllBytes(existing);
        Assert.Equal(sameBytes, SHA256.HashData(oldBytes).SequenceEqual(SHA256.HashData(File.ReadAllBytes(incoming))));

        var result = await fixture.RunAsync();

        Assert.Equal(oldBytes, File.ReadAllBytes(existing));
        if (sameBytes)
        {
            Assert.True(result.ExitCode == 0, $"{result.StandardOutput}\n{result.StandardError}");
            Assert.Equal(archives.Length, Directory.GetFiles(destination, "*.nupkg").Length);
        }
        else
        {
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("Package version already contains different bytes", result.StandardError);
            Assert.Contains(Path.GetFileName(existing), result.StandardError);
            Assert.Equal(existing, Assert.Single(Directory.GetFiles(destination, "*.nupkg")));
        }
    }

    private sealed class PackFixture : IDisposable
    {
        private const string Version = "3.4.5";
        private const string BaselineVersion = "2.3.4";
        private const string BaselineMajor = "7";
        private static readonly string[] PackageIds =
        [
            "Heron.AutomationTenants", "Heron.ClientControls", "Heron.ClientFramework.Abstractions",
            "Heron.ClientFramework.Desktop", "Heron.ClientFramework.Desktop.AI", "Heron.ClientFramework.Packaging", "Heron.ClientFramework.Plugins", "Heron.Core",
            "Heron.Perforce", "Heron.Pregel", "Heron.Pregel.Automation", "Heron.Pregel.Avalonia"
        ];
        private readonly FrameworkTestDirectory _fixture = new();
        private string Repository => Path.Combine(_fixture.Path, "repository");
        private string Input => Path.Combine(Repository, "archives");
        public string Output => Path.Combine(_fixture.Path, "delivery");

        public PackFixture(string hostApi)
        {
            Write("Version.props", $"<Project><PropertyGroup><Version>{Version}</Version></PropertyGroup></Project>");
            Write("Compatibility/Baseline.props", $"""
                <Project><PropertyGroup>
                  <HeronContractBaselinePackageVersion>{BaselineVersion}</HeronContractBaselinePackageVersion>
                  <HeronContractBaselineHostApiMajor>{BaselineMajor}</HeronContractBaselineHostApiMajor>
                </PropertyGroup></Project>
                """);
            Write("Source/Client.Host/host-api.json", JsonSerializer.Serialize(new { host_api = hostApi }));
            foreach (var id in PackageIds)
                Write($"Source/{id}/{id}.csproj", "<Project />");

            // Run the unmodified public script. The shims simulate MSBuild evaluation, successful packing and a clean worktree.
            File.Copy(Path.Combine(FrameworkBuild.RepositoryRoot, "Pack.ps1"), Path.Combine(Repository, "Pack.ps1"));
            Write("Run-Pack.ps1", $$"""
                param([string]$OutputDirectory, [switch]$List)
                function git {
                    if (($args[-4..-1] -join ' ') -ne 'status --porcelain . :(exclude)Source/AI') {
                        throw "Unexpected git arguments: $args"
                    }
                    $global:LASTEXITCODE = 0
                }
                function dotnet {
                    $global:LASTEXITCODE = 0
                    $id = [IO.Path]::GetFileNameWithoutExtension($args[1])
                    switch ($args[0]) {
                        'msbuild' {
                            $contract = $id -in @('Heron.ClientControls', 'Heron.ClientFramework.Abstractions')
                            $items = @()
                            if ($id -eq 'Heron.ClientControls') {
                                $items = @(@{ FullPath = Join-Path $PSScriptRoot 'fixture-suppressions.xml' })
                            }
                            @{
                                Properties = @{
                                    IsPackable = 'true'; PackageId = $id; PackageVersion = '{{Version}}'
                                    EnablePackageValidation = if ($contract) { 'true' } else { 'false' }
                                    PackageValidationBaselineVersion = if ($contract) { '{{BaselineVersion}}' } else { '' }
                                }
                                Items = @{ ApiCompatSuppressionFile = $items }
                            } | ConvertTo-Json -Depth 5
                        }
                        'pack' {
                            if ($args[-2] -ne '-o') { throw "Missing fixture archive destination: $args" }
                            Copy-Item -LiteralPath (Join-Path $PSScriptRoot "archives/$id.{{Version}}.nupkg") -Destination $args[-1]
                        }
                        default { throw "Unexpected dotnet arguments: $args" }
                    }
                }
                & (Join-Path $PSScriptRoot 'Pack.ps1') -Output $OutputDirectory -NuGetOnly -List:$List
                """);
        }

        public void WriteSuppression(bool useDefaultPath) => Write(useDefaultPath
            ? "Source/Heron.ClientControls/CompatibilitySuppressions.xml"
            : "fixture-suppressions.xml", "<Suppressions />");

        public string[] PrepareArchives()
        {
            Directory.CreateDirectory(Input);
            return PackageIds.Select(id =>
            {
                var path = Path.Combine(Input, $"{id}.{Version}.nupkg");
                WriteArchive(path, "incoming payload", desktop: id == "Heron.ClientFramework.Desktop",
                    desktopAI: id == "Heron.ClientFramework.Desktop.AI");
                return path;
            }).ToArray();
        }

        public static void WriteArchive(string path, string payload, bool desktop = false, bool desktopAI = false)
        {
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            if (desktop)
            {
                CreateEntry("lib/net11.0/Microsoft.Web.WebView2.Core.dll");
                CreateEntry("licenses/Microsoft.Web.WebView2.LICENSE.txt");
            }
            if (desktopAI) CreateEntry("lib/net11.0/HeronAI.Facade.dll");
            using var writer = new StreamWriter(CreateEntry("payload.txt").Open());
            writer.Write(payload);

            ZipArchiveEntry CreateEntry(string name)
            {
                var entry = zip.CreateEntry(name);
                entry.LastWriteTime = new DateTimeOffset(2020, 1, 2, 3, 4, 0, TimeSpan.Zero);
                return entry;
            }
        }

        public async Task<ProcessResult> RunAsync(params string[] arguments)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            return await new DefaultProcessRunner().RunAsync("pwsh",
                ["-NoProfile", "-NonInteractive", "-File", Path.Combine(Repository, "Run-Pack.ps1"),
                    "-OutputDirectory", Output, .. arguments], Repository, cancellationToken: timeout.Token);
        }

        private void Write(string relativePath, string contents)
        {
            var path = Path.Combine(Repository, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, contents);
        }

        public void Dispose() => _fixture.Dispose();
    }
}
