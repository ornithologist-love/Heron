using FluentAssertions;
using Xunit;

namespace Heron.Perforce.Tests;

/// <summary>
///     P4 环境修正流程的离线单元测试：只覆盖不依赖 P4 服务器的纯逻辑
///     （配置文本合并、备份清理、参数前置校验）。涉及服务器验证/回滚的完整链路
///     依赖真实票据与工作区，由人工拉新流程覆盖。
/// </summary>
[Anchor("Docs/perforce.md#environment-repair")]
public sealed class P4EnvironmentRepairTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "heron-p4-repair-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void MergeConfigText_ReplacesManagedKeysAndKeepsCrlf()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["P4USER"] = "alice", ["P4PORT"] = "ssl:proxy:9666", ["P4CLIENT"] = "ws_a"
        };
        var text = "P4USER=client\r\nP4PORT=old:1666\r\nP4IGNORE=.p4ignore\r\n\r\n";

        var merged = Heron.Perforce.Net.P4NetTransport.MergeConfigText(text, values, "\r\n");

        merged.Should().Be("P4IGNORE=.p4ignore\r\nP4USER=alice\r\nP4PORT=ssl:proxy:9666\r\nP4CLIENT=ws_a\r\n");
    }

    [Fact]
    public void MergeConfigText_EmptyConfig_ContainsOnlyManagedKeys()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["P4USER"] = "alice" };

        var merged = Heron.Perforce.Net.P4NetTransport.MergeConfigText("", values, "\n");

        merged.Should().Be("P4USER=alice\n");
    }

    [Fact]
    public void MergeConfigText_TrimsTrailingBlankLinesBeforeAppending()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["P4CLIENT"] = "ws_a" };

        var merged = Heron.Perforce.Net.P4NetTransport.MergeConfigText("P4USER=alice\n\n\n", values, "\n");

        merged.Should().Be("P4USER=alice\nP4CLIENT=ws_a\n");
    }

    [Fact]
    public void MergeConfigText_KeepsUserKeysWithoutEqualsSign()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["P4USER"] = "alice" };

        var merged = Heron.Perforce.Net.P4NetTransport.MergeConfigText("# comment\nP4USER=client\n", values, "\n");

        merged.Should().Be("# comment\nP4USER=alice\n");
    }

    [Fact]
    public void DeleteBackups_RemovesExistingFilesAndIgnoresMissing()
    {
        Directory.CreateDirectory(_root);
        var first = Path.Combine(_root, "p4.txt.ksf-backup-1");
        var missing = Path.Combine(_root, "p4.txt.ksf-backup-2");
        File.WriteAllText(first, "original");

        Heron.Perforce.Net.P4NetTransport.DeleteBackups([first, missing], null);

        File.Exists(first).Should().BeFalse();
    }

    [Fact]
    public void DeleteBackups_ReportsFailuresInsteadOfThrowing()
    {
        Directory.CreateDirectory(_root);
        var locked = Path.Combine(_root, "p4.txt.ksf-backup-readonly");
        File.WriteAllText(locked, "original");
        var attributes = File.GetAttributes(locked);
        File.SetAttributes(locked, attributes | FileAttributes.ReadOnly);
        var errors = new List<string>();
        try
        {
            var act = () => Heron.Perforce.Net.P4NetTransport.DeleteBackups([locked], errors);
            act.Should().NotThrow();
            errors.Should().ContainSingle().Which.Should().Contain(locked);
        }
        finally
        {
            File.SetAttributes(locked, attributes);
        }
    }

    [Fact]
    public async Task RepairEnvironment_RejectsIdentityWithLineBreaks()
    {
        using var transport = new Heron.Perforce.Net.P4NetTransport();
        Directory.CreateDirectory(_root);

        var act = () => transport.RepairEnvironment("alice\nP4PORT=evil", "ssl:proxy:9666", "ws_a",
            _root, [], CancellationToken.None, setDefault: false);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task RepairEnvironment_RejectsMissingRoot()
    {
        using var transport = new Heron.Perforce.Net.P4NetTransport();

        var act = () => transport.RepairEnvironment("alice", "ssl:proxy:9666", "ws_a",
            Path.Combine(_root, "missing"), [], CancellationToken.None, setDefault: false);

        await act.Should().ThrowAsync<IOException>();
    }

    [Fact]
    public async Task RepairEnvironment_RejectsDirectoryOutsideRoot()
    {
        using var transport = new Heron.Perforce.Net.P4NetTransport();
        Directory.CreateDirectory(_root);
        var outside = Path.Combine(Path.GetTempPath(), "heron-p4-repair-outside", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            var act = () => transport.RepairEnvironment("alice", "ssl:proxy:9666", "ws_a",
                _root, [outside], CancellationToken.None, setDefault: false);

            await act.Should().ThrowAsync<IOException>().WithMessage("*工作区内*");
        }
        finally
        {
            Directory.Delete(outside, true);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
