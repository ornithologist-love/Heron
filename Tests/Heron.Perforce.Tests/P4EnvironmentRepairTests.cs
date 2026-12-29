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
