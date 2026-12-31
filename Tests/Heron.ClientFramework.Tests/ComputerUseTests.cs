using System.Text.Json;
using FluentAssertions;
using Heron.ClientFramework.Abstractions;
using Heron.AI.ComputerUse;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Anchor("Source/AI/Docs/architecture/computer-use.md")]
public sealed class ComputerUseTests
{

    [Fact]
    [Anchor("Source/AI/Docs/architecture/computer-use.md#双通道与前台门控")]
    public void CoordinateActionsRequireForegroundPermissionAndValidScaledBounds()
    {
        var blocked = () => ActionVerifier.RequireForeground(false, "coordinate click");
        blocked.Should().Throw<ComputerUseException>().Which.Code.Should().Be("background_unavailable");
        ActionVerifier.RequireForeground(true, "coordinate click");

        var bounds = new UiRect(100, 200, 1100, 800); // 1000 x 600
        var (sx, sy) = CoordinateMapper.ToScreenPoint(bounds, 250, 150, screenshotScale: 0.5);
        sx.Should().Be(600);
        sy.Should().Be(500);

        CoordinateMapper.FromImage(bounds, 200, 100, 400, 200).Should().Be((600, 500));
        CoordinateMapper.FromImage(bounds, 0.5, 0.5, 1, 1).Should().Be((600, 500));
        Action edge = () => CoordinateMapper.FromImage(bounds, 400, 10, 400, 200);
        edge.Should().Throw<ComputerUseException>().Which.Code.Should().Be("invalid_argument");

        Action outOfBounds = () => CoordinateMapper.ToScreenPoint(bounds, 600, 100, screenshotScale: 0.5);
        outOfBounds.Should().Throw<ComputerUseException>()
            .Which.Code.Should().Be("invalid_argument");

        Action badScale = () => CoordinateMapper.ToScreenPoint(bounds, 10, 10, screenshotScale: 0);
        badScale.Should().Throw<ComputerUseException>()
            .Which.Code.Should().Be("invalid_argument");

        Action emptyWindow = () => CoordinateMapper.ToScreenPoint(new UiRect(0, 0, 0, 0), 0, 0);
        emptyWindow.Should().Throw<ComputerUseException>()
            .Which.Code.Should().Be("window_stale");
    }

    [Theory]
    [Anchor("Source/AI/Docs/architecture/computer-use.md#动作校验与快捷键拦截")]
    [InlineData("Alt", "F4")]
    [InlineData("Win", "L")]
    [InlineData("Win", "R")]
    [InlineData("Win", "X")]
    [InlineData("Win", "D")]
    [InlineData("Ctrl+Alt", "Delete")]
    [InlineData("Ctrl+Shift", "Esc")]
    [InlineData("Alt", "Tab")]
    public void ShortcutGuardBlocksDangerousSystemShortcutsUnlessExplicitlyAllowed(string modifiers, string key)
    {
        Action blocked = () => ShortcutGuard.Validate(modifiers, key, allowSystemShortcut: false);
        blocked.Should().Throw<ComputerUseException>()
            .Which.Code.Should().Be("system_shortcut_blocked");

        Action allowed = () => ShortcutGuard.Validate(modifiers, key, allowSystemShortcut: true);
        allowed.Should().NotThrow();
    }

    [Fact]
    [Anchor("Source/AI/Docs/architecture/computer-use.md#双通道与前台门控")]
    public async Task ModuleRegistersToolAndEnforcesCapabilitiesAndGates()
    {
        var context = new FakePluginContext();
        var module = new ComputerUseModule();
        await module.StartAsync(context, CancellationToken.None);

        context.Tool.Should().NotBeNull();
        context.Tool!.Name.Should().Be("computer_use");

        var caps = await context.Tool.InvokeAsync("", JsonSerializer.SerializeToElement(new { op = "capabilities" }), CancellationToken.None);
        caps.GetProperty("ok").GetBoolean().Should().BeTrue();
        caps.GetProperty("background_first").GetBoolean().Should().BeTrue();
        caps.GetProperty("engine").GetString().Should().Be("heron-native-uia-win32");

        var badOp = await context.Tool.InvokeAsync("", JsonSerializer.SerializeToElement(new { op = "unknown_op" }), CancellationToken.None);
        badOp.GetProperty("ok").GetBoolean().Should().BeFalse();
        badOp.GetProperty("error").GetProperty("code").GetString().Should().Be("invalid_argument");

        // Dangerous hotkey must be blocked before any window lookup or foreground switch.
        var blockedKey = await context.Tool.InvokeAsync("", JsonSerializer.SerializeToElement(new
        {
            op = "hotkey",
            key = "Alt+F4",
            allow_foreground = true
        }), CancellationToken.None);
        blockedKey.GetProperty("ok").GetBoolean().Should().BeFalse();
        blockedKey.GetProperty("error").GetProperty("code").GetString().Should().Be("system_shortcut_blocked");

        // Foreground-only hotkey without allow_foreground must fail with background_unavailable.
        var gatedKey = await context.Tool.InvokeAsync("", JsonSerializer.SerializeToElement(new
        {
            op = "hotkey",
            key = "CmdOrCtrl+S"
        }), CancellationToken.None);
        gatedKey.GetProperty("ok").GetBoolean().Should().BeFalse();
        gatedKey.GetProperty("error").GetProperty("code").GetString().Should().Be("background_unavailable");

        await module.StopAsync(CancellationToken.None);
        context.Disposed.Should().BeTrue();
    }

    private sealed class FakePluginContext : IClientPluginContext, IClientToolRegistration
    {
        public ClientAgentTool? Tool { get; private set; }
        public bool Disposed { get; private set; }

        public IServiceProvider Services => throw new NotImplementedException();
        public IDisposable RegisterPage(ClientPluginPage page) => throw new NotImplementedException();
        public IDisposable RegisterCommand(ClientPluginCommand command) => throw new NotImplementedException();
        public IDisposable RegisterStatus(ClientPluginStatus status) => throw new NotImplementedException();
        public void Export<T>(T service) where T : class => throw new NotImplementedException();
        public IPluginService<T> ImportOptional<T>(string pluginId) where T : class => throw new NotImplementedException();

        public IDisposable RegisterTool(ClientAgentTool tool)
        {
            Tool = tool;
            return new ActionDisposable(() => Disposed = true);
        }

        private sealed class ActionDisposable(Action onDispose) : IDisposable
        {
            public void Dispose() => onDispose();
        }
    }
}
