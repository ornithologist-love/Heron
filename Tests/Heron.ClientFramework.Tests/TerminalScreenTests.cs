using Heron.ClientFramework.AI;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Anchor("Source/AI/Docs/architecture/HOST-INTEGRATION.md#h6-multi-window-and-lifecycle")]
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
    public void AlternateScreenAndPasteModeAreIsolatedBetweenTerminals()
    {
        var screen = new TerminalScreen(30, 6);
        var other = new TerminalScreen(30, 6);
        other.Write("other");
        screen.Write("prompt\x1b[?2004h\x1b[?1049hfull screen");
        screen.Resize(25, 5);
        Assert.Equal("full screen", screen.CopyText());
        screen.Write("\x1b[?1049l!");
        Assert.Equal("prompt!", screen.CopyText());
        Assert.True(screen.BracketedPaste);
        Assert.False(other.BracketedPaste);
        Assert.Equal("other", other.CopyText());
    }
}
