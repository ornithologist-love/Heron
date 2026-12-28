using System.Diagnostics;
using System.Xml.Linq;

namespace Heron.ClientFramework.Plugins;

/// <summary>Ask the installed SDK to evaluate imports, conditions and project references without building.</summary>
public static class ProjectBuildInputs
{
    private static readonly HashSet<string> Generated = new(StringComparer.OrdinalIgnoreCase)
        { "bin", "obj", "node_modules", ".git", ".cache", "dist", "artifacts" };


    public static IEnumerable<string> Discover(string repository, IEnumerable<string> projects,
        string configuration, string? runtime = null, string? artifactsPath = null)
    {
        var roots = projects.Select(Path.GetFullPath).Distinct().ToArray();
        if (roots.Length == 0) return [];
        var targets = Path.Combine(Path.GetTempPath(), $"heron-inputs-{Guid.NewGuid():N}.targets");
        var output = targets + ".txt";
        try
        {
            var document = XDocument.Parse(Targets);
            document.Root!.Element("ItemGroup")!.Add(roots.Select(path =>
                new XElement("_HeronRoot", new XAttribute("Include", path))));
            document.Save(targets);
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = repository, CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardOutput = true,
                ArgumentList = { "msbuild", targets, "-nologo", "-v:q", "-t:HeronRoots",
                    "-p:CustomAfterMicrosoftCommonTargets=" + targets, "-p:Configuration=" + configuration }
            };
            if (!string.IsNullOrEmpty(runtime)) start.ArgumentList.Add("-p:RuntimeIdentifier=" + runtime);
            if (!string.IsNullOrEmpty(artifactsPath)) start.ArgumentList.Add("-p:ArtifactsPath=" + Path.GetFullPath(artifactsPath));
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot evaluate project inputs.");
            var messages = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0) throw new InvalidDataException("MSBuild project evaluation failed: " + messages);
            var files = File.ReadAllLines(output).Where(File.Exists).Select(Path.GetFullPath)
                .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            files.Remove(targets);
            foreach (var project in files.Where(p => p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)).ToArray())
            {
                var directory = Path.GetDirectoryName(project)!;
                files.UnionWith(SourceFiles(directory));
                for (var parent = new DirectoryInfo(directory); parent != null; parent = parent.Parent)
                    foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "Version.props", "NuGet.Config", "NuGet.config", "nuget.config", "global.json" })
                        if (File.Exists(Path.Combine(parent.FullName, name))) files.Add(Path.Combine(parent.FullName, name));
            }
            return files;
        }
        finally
        {
            File.Delete(output);
            File.Delete(targets);
        }
    }

    private static IEnumerable<string> SourceFiles(string root)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
        {
            var attributes = File.GetAttributes(entry);
            if (attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (attributes.HasFlag(FileAttributes.Directory))
            {
                if (!Generated.Contains(Path.GetFileName(entry)))
                    foreach (var file in SourceFiles(entry)) yield return file;
            }
            else yield return entry;
        }
    }

    private const string Targets = """
        <Project>
          <ItemGroup />
          <Target Name="HeronRoots">
            <MSBuild Projects="@(_HeronRoot)" Targets="HeronInputs">
              <Output TaskParameter="TargetOutputs" ItemName="_HeronFiles" />
            </MSBuild>
            <WriteLinesToFile File="$(MSBuildThisFileFullPath).txt" Lines="@(_HeronFiles->Distinct())" Overwrite="true" />
          </Target>
          <Target Name="HeronInputs" Returns="@(_HeronFiles)">
            <MSBuild Projects="@(ProjectReference)" Targets="HeronInputs" RemoveProperties="%(ProjectReference.GlobalPropertiesToRemove)">
              <Output TaskParameter="TargetOutputs" ItemName="_HeronFiles" />
            </MSBuild>
            <ItemGroup>
              <_HeronFiles Include="$(MSBuildProjectFullPath);@(Compile->'%(FullPath)');@(AvaloniaResource->'%(FullPath)');@(EmbeddedResource->'%(FullPath)');@(AdditionalFiles->'%(FullPath)');@(Content->'%(FullPath)')" />
            </ItemGroup>
          </Target>
        </Project>
        """;
}
