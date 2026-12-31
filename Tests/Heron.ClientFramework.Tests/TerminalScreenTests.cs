using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Heron.ClientFramework.AI;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Anchor("Source/AI/Docs/architecture/HOST-INTEGRATION.md#h6-multi-window-and-lifecycle")]
public sealed class TerminalScreenTests
{
    [Fact]
    public void SelectionFollowsScrollbackAndJoinsOnlySoftWraps()
    {
        var screen = new TerminalScreen(10, 2);
        screen.Write("abc 果子 12345\r\nmore");
        screen.Select(0, 5, clicks: 2);
        Assert.Equal("果子", screen.CopyText(selectionOnly: true));
        screen.Select(1, 1, clicks: 2);
        Assert.Equal("12345", screen.CopyText(selectionOnly: true));
        screen.Select(1, 1, clicks: 3);
        Assert.Equal("abc 果子 12345", screen.CopyText(selectionOnly: true));
        screen.Select(2, 2);
        screen.Select(0, 4, extend: true);
        Assert.Equal("果子 12345" + Environment.NewLine + "mo", screen.CopyText(selectionOnly: true));
        screen.Write("\r\nnext");
        Assert.Equal("果子 12345" + Environment.NewLine + "mo", screen.CopyText(selectionOnly: true));
        screen.Write("\u001b[?1049h");
        Assert.False(screen.HasSelection);
    }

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

[Collection(nameof(ShellWindowTests))]
[Anchor("Source/AI/Docs/architecture/HOST-INTEGRATION.md#h6-multi-window-and-lifecycle")]
public sealed class TerminalSelectionTests
{
    [Fact]
    public async Task DragAndCopyUseOnlySelectedTextWithoutStartingAPty()
    {
        HeadlessAppSupport.EnsureInitialized();
        using var terminal = new AILocalTerminal(autoStart: false);
        var window = new Window { Content = terminal, Width = 700, Height = 350 };
        window.Show();
        try
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            var surface = terminal.GetVisualDescendants().OfType<AILocalTerminal.Surface>().Single();
            surface.Screen.Write("pear\r\nplum");
            var start = surface.TranslatePoint(new Point(2, 12), window)!.Value;
            var end = start + new Vector(140, 0);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.True(surface.Screen.HasSelection);
            window.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.Control);
            window.KeyReleaseQwerty(PhysicalKey.C, RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();
            Assert.False(surface.Screen.HasSelection);
            Assert.Equal("pear", await window.Clipboard!.TryGetTextAsync());
        }
        finally { window.Close(); }
    }
}
