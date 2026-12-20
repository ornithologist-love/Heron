using Heron.ClientFramework.Plugins;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Anchor("Docs/client-framework.md")]
public sealed class ComponentBuildTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private string Write(string name, string text)
    {
        var file = Path.GetFullPath(name, _root);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
        return file;
    }

    [Fact]
    public void EvaluatesConditionalImportedReferencesAndLinkedFilesWithoutCompiling()
    {
        const string empty = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>""";
        var root = Write("app/App.csproj", empty);
        Write("Directory.Build.targets", """
            <Project>
              <ItemGroup Condition="'$(MSBuildProjectName)' == 'App' and '$(Configuration)' == 'Release'">
                <ProjectReference Include="$(MSBuildThisFileDirectory)lib/Lib.csproj" />
              </ItemGroup>
            </Project>
            """);
        var lib = Write("lib/Lib.csproj", empty.Replace("</Project>",
            """<ItemGroup><Compile Include="../shared/Extra.cs" /></ItemGroup></Project>"""));
        var linked = Write("shared/Extra.cs", "");
        var inputs = ProjectBuildInputs.Discover(_root, [root], "Release").ToArray();
        Assert.Contains(lib, inputs);
        Assert.Contains(linked, inputs);
        Assert.DoesNotContain(lib, ProjectBuildInputs.Discover(_root, [root], "Debug"));
        Assert.False(Directory.Exists(Path.Combine(_root, "app", "bin")));
    }

    [Fact]
    public void ProductReceiptCoversRenamedExecutableAndExtraFiles()
    {
        var host = Path.Combine(_root, "host");
        Write("host/host-api.json", """{"host_api":"1","shared_assemblies":[],"shared_prefixes":[]}""");
        Write("host/Example.exe", "original");
        var extra = Write("tools/Helper.exe", "one");
        var output = Path.Combine(_root, "product");
        var plan = ClientProductAssembler.Prepare(new PluginEdition("sample", []) { PlatformAllowList = [PluginEdition.CurrentPlatform] }, host, []);
        void Assemble() => ClientProductAssembler.Assemble(plan, host, output, debug: true,
            debugExecutableName: "Example.exe", productExecutable: "Sample.exe", additionalHostFiles: [extra]);

        Assemble();
        var file = Path.Combine(output, "Sample.exe");
        Assert.False(File.Exists(Path.Combine(output, "Example.exe")));
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-2));
        var timestamp = File.GetLastWriteTimeUtc(file);
        Assemble();
        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(file));
        File.WriteAllText(extra, "two");
        Assemble();
        Assert.Equal("two", File.ReadAllText(Path.Combine(output, "Helper.exe")));
    }

    [Fact]
    public async Task ReusesOnlyVerifiedOutputsAndRecoversFromDamagedReceipts()
    {
        var source = Write("source", "abc");
        var receipt = Path.Combine(_root, "receipt.json");
        var count = 0;
        Task Run() => ComponentBuildCache.RunAsync(receipt, "sample", [source], [Path.Combine(_root, "out")], "", () =>
        {
            count++;
            Write("out/result", File.ReadAllText(source));
            return Task.CompletedTask;
        });

        await Run();
        await Run();
        Assert.Equal(1, count);
        Write("out/result", "xyz");
        await Run();
        Assert.Equal(2, count);
        Write("receipt.json", "{");
        await Run();
        Assert.Equal(3, count);
        Write("source", "xyz");
        await Run();
        Assert.Equal(4, count);
    }
}
