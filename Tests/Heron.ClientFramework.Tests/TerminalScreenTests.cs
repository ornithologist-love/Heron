using Heron.ClientFramework.AI;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Anchor("Source/AI/Docs/architecture/HOST-INTEGRATION.md#h6-多窗口与生命周期")]
public sealed class TerminalScreenTests
{
    [Fact]
    public void NativeShellStripsHostEnvironmentAndKeepsGitBashStartupDirectory()
    {
        var inherited = new System.Collections.Hashtable { ["PATH"] = "shell-search-path", ["HOST_TOKEN"] = "example", ["MSYSTEM"] = "untrusted" };
        var powerShell = AILocalTerminal.ShellEnvironment("pwsh", inherited);
        Assert.False(powerShell.ContainsKey("PATH")); // Leave the platform's standard PATH intact.
        Assert.Equal("", powerShell["HOST_TOKEN"]);
        Assert.Equal("", powerShell["MSYSTEM"]);
        var bash = AILocalTerminal.ShellEnvironment("git-bash", inherited);
        Assert.Equal("", bash["HOST_TOKEN"]);
        Assert.Equal("MINGW64", bash["MSYSTEM"]);
        Assert.Equal("1", bash["CHERE_INVOKING"]);
    }

    [Fact]
    public void HandlesFragmentedCursorAndStyleAndIgnoresOsc()
    {
        var screen = new TerminalScreen(20, 4);
        screen.Write("hello\x1b[");
        screen.Write("3G\x1b[31mA\x1b]52;c;ignored");
        screen.Write("\x1b\\\x1b[0m!");
        Assert.Equal("heA!o", screen.CopyText());
        Assert.Equal(1, screen.Visible(0)[0][2].Ink);
        Assert.Equal(-1, screen.Visible(0)[0][3].Ink);
    }

    [Fact]
    public void AlternateScreenDoesNotOverwriteMainScreen()
    {
        var screen = new TerminalScreen(30, 6);
        screen.Write("prompt\x1b[?1049hfull screen");
        screen.Resize(25, 5);
        Assert.Equal("full screen", screen.CopyText());
        screen.Write("\x1b[?1049l!");
        Assert.Equal("prompt!", screen.CopyText());
    }

    [Fact]
    public void NewTerminalsKeepIndependentScreenState()
    {
        var first = new TerminalScreen(20, 4);
        var second = new TerminalScreen(20, 4);
        first.Write("first\r\n\x1b[?2004h");
        second.Write("second");
        Assert.True(first.BracketedPaste);
        Assert.False(second.BracketedPaste);
        Assert.Equal("first", first.CopyText());
        Assert.Equal("second", second.CopyText());
    }

    [Fact]
    public void TerminalDirectoryFollowsCurrentWorkspace()
    {
        var root = Path.Combine(Path.GetTempPath(), "heron-term-" + Guid.NewGuid().ToString("N"));
        var inside = Path.Combine(root, "src");
        var outside = Path.Combine(Path.GetTempPath(), "heron-term-out-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(inside);
        Directory.CreateDirectory(outside);
        try
        {
            Assert.True(TerminalWorkspace.Contains(root, root));
            Assert.True(TerminalWorkspace.Contains(root, inside));
            Assert.False(TerminalWorkspace.Contains(root, outside));
            Assert.Equal(Path.GetFullPath(root), TerminalWorkspace.Resolve(outside, root));
            Assert.Equal(Path.GetFullPath(inside), TerminalWorkspace.Resolve(inside, root));
            Assert.Equal(Path.GetFullPath(root), TerminalWorkspace.Resolve(null, root));
        }
        finally
        {
            Directory.Delete(root, true);
            Directory.Delete(outside, true);
        }
    }

    [Fact]
    public void ClearEmptiesScreenAndScrollbackAndResetsCursor()
    {
        var screen = new TerminalScreen(20, 2);
        screen.Write("line1\r\nline2\r\nline3");
        Assert.True(screen.Scrollback > 0);
        screen.Clear();
        Assert.Equal(0, screen.Scrollback);
        Assert.Equal(0, screen.X);
        Assert.Equal(0, screen.Y);
        Assert.Equal("", screen.CopyText());
    }
}
