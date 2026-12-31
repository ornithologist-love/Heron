using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace Heron.AI.Tests;

[Anchor("Source/AI/Docs/architecture/HOST-INTEGRATION.md#h6-multi-window-and-lifecycle")]
public sealed class DockingGitTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private readonly Docking.Request _request = JsonSerializer.Deserialize<Docking.Request>("{}")!;

    private static string Git(string root, params string[] arguments)
    {
        var git = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd", "git.exe")
            : "/usr/bin/git";
        var start = new ProcessStartInfo(git)
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment.Clear();
        if (OperatingSystem.IsWindows()) start.Environment["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot");
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        foreach (var arg in new[] { "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid" }.Concat(arguments))
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return output.Trim();
    }

    private static string AddModule(string parent, string path)
    {
        var metadata = Path.Combine(Git(parent, "rev-parse", "--absolute-git-dir"), "modules", "sample");
        var child = Directory.CreateDirectory(Path.Combine(parent, path)).FullName;
        Directory.CreateDirectory(Path.GetDirectoryName(metadata)!);
        Git(child, "init", "--separate-git-dir", metadata);
        File.SetAttributes(Path.Join(child, ".git"), FileAttributes.Normal);
        File.WriteAllText(Path.Join(child, ".git"), "gitdir: " + Path.GetRelativePath(child, metadata).Replace('\\', '/') + "\n");
        Git(child, "config", "core.worktree", Path.GetRelativePath(metadata, child).Replace('\\', '/'));
        File.WriteAllText(Path.Join(child, "item"), "test");
        File.WriteAllText(Path.Join(child, "fruit"), "pear");
        Git(child, "add", "item", "fruit");
        Git(child, "commit", "-m", "fruit");
        Git(parent, "config", "--file", ".gitmodules", "submodule.sample.path", path);
        Git(parent, "add", ".gitmodules");
        Git(parent, "update-index", "--add", "--cacheinfo", "160000", Git(child, "rev-parse", "HEAD"), path);
        Git(parent, "commit", "-m", "orchard");
        return child;
    }

    private async Task<JsonElement> Read(string method, string path = ".") => JsonSerializer.SerializeToElement(
        await DockingGit.Handle(_root, method, _request with { RepoRoot = path }, CancellationToken.None), JsonSerializerOptions.Web);

    [Fact]
    public async Task NestedReadsFollowValidatedGitlinksAndKeepPointerChangesVisible()
    {
        Git(_root, "init");
        var child = AddModule(_root, "tree");
        var leaf = AddModule(child, "red pear");
        var repositories = (await Read("git.repositories")).GetProperty("repositories");
        Assert.Contains(repositories.EnumerateArray(), row => row.GetProperty("path").GetString() == "tree/red pear");
        Assert.True((await Read("git.status")).GetProperty("entries")[0].GetProperty("isSubmodule").GetBoolean());
        Assert.Contains("Subproject commit", (await Read("git.diff")).GetProperty("diff").GetString());
        Git(leaf, "mv", "item", "renamed");
        File.WriteAllText(Path.Join(leaf, "fruit"), "apple");
        Git(leaf, "add", "fruit");
        File.WriteAllText(Path.Join(leaf, "fruit"), "orange");
        Directory.CreateDirectory(Path.Join(leaf, "loose"));
        File.WriteAllText(Path.Join(leaf, "loose", "file"), "test");
        var entries = (await Read("git.status", "tree/red pear")).GetProperty("entries");
        Assert.Contains(entries.EnumerateArray(), row => row.GetProperty("xy").GetString() == "R " &&
            row.GetProperty("originalPath").GetString() == "item" && row.GetProperty("path").GetString() == "renamed");
        Assert.Contains(entries.EnumerateArray(), row => row.GetProperty("path").GetString() == "loose/file");
        Assert.Contains(entries.EnumerateArray(), row => row.GetProperty("path").GetString() == "fruit" &&
            row.GetProperty("xy").GetString() == "MM");

        async Task<string?> Show(string rev) => JsonSerializer.SerializeToElement(await DockingGit.Handle(_root,
            "git.show", _request with { RepoRoot = "tree/red pear", Path = "fruit", Rev = rev }, CancellationToken.None),
            JsonSerializerOptions.Web).GetProperty("content").GetString();
        Assert.Equal("pear", await Show("HEAD"));
        Assert.Equal("apple", await Show(":0"));
        Assert.Equal("orange", File.ReadAllText(Path.Join(leaf, "fruit")));
    }

    [Fact]
    public async Task ReadsRecheckBothLinksAndNeverGrantWritesToAGitfile()
    {
        Git(_root, "init");
        var child = AddModule(_root, "tree");
        Assert.True((await Read("git.graph", "tree")).GetProperty("isRepo").GetBoolean());
        await Assert.ThrowsAsync<InvalidOperationException>(() => DockingGit.Handle(_root, "git.stage",
            _request with { RepoRoot = "tree" }, CancellationToken.None, () => Assert.Fail("unexpected write")));
        Git(child, "config", "core.worktree", _root);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Read("git.status", "tree"));
        Git(_root, "config", "--file", ".git/modules/sample/config", "core.worktree", child);
        File.WriteAllText(Path.Join(child, ".git"), "gitdir: ../.git\n");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Read("git.graph", "tree"));
        Assert.Single((await Read("git.repositories")).GetProperty("repositories").EnumerateArray());
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, true);
    }
}
