using System.Collections;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Heron.ClientControls.Tabs;
using Heron.ClientControls.Text;
using Porta.Pty;

namespace Heron.ClientFramework.AI;

internal sealed class AILocalTerminal : DockPanel, IDisposable
{
    internal sealed record Shell(string ID, string Name, string Path, string[] Args)
    {
        private readonly Lazy<Avalonia.Media.Imaging.Bitmap?> _icon = new(() => TerminalShellIcon.Load(ID, Path));
        public Control CreateIcon() => TerminalShellIcon.Create(_icon.Value, ID);
    }
    private readonly Shell[] _profiles;
    private readonly ComboBox _shells;
    private readonly Button _directory;
    private readonly TextBlock _directoryLabel;
    private readonly Button _restart = WorkspaceHeaderTab.Tool(Icon.Play, "启动终端");
    private readonly Button _stop = WorkspaceHeaderTab.Tool(Icon.Stop, "停止终端");
    private readonly Button _clear = WorkspaceHeaderTab.Tool(Icon.Broom, "清空终端输出");
    private readonly Button _newSame = WorkspaceHeaderTab.Tool(Icon.Add, "新建终端");
    private readonly Button _newPick = WorkspaceHeaderTab.Tool(Icon.ChevronDown, "选择 Shell 新建终端", 12);
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _statusStart = DockChrome.ActionButton("重新启动", Icon.Play, "buttonSecondary");
    private readonly Border _statusBar;
    private readonly Surface _surface = new() { Focusable = true, ClipToBounds = true };
    private string _cwd;
    private Run? _run;
#if DEBUG
    internal bool IsRunning => _run != null;
#endif
    private bool _autoStartPending;
    private bool _suppressShellChange;
    private bool _disposed;

    public AILocalTerminal(string? profileID = null, string? directory = null, bool autoStart = true)
    {
        this.Bind(BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
        _status.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("FgSecondaryBrush"));
        _cwd = directory != null && Directory.Exists(directory) ? Path.GetFullPath(directory) : "";
        _profiles = Discover();
        _autoStartPending = autoStart && _profiles.Length != 0 && Directory.Exists(_cwd);
        var index = Array.FindIndex(_profiles, shell => shell.ID == profileID);
        _suppressShellChange = true;
        _shells = new ComboBox
        {
            Classes = { "workspaceDropDown" },
            ItemsSource = _profiles,
            SelectedIndex = _profiles.Length == 0 ? -1 : Math.Max(0, index),
            ItemTemplate = new FuncDataTemplate<Shell>((shell, _) =>
            {
                if (shell == null) return null;
                return new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        shell.CreateIcon(),
                        new TextBlock { Text = shell.Name, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 },
                    },
                };
            }),
            MinWidth = 152,
            MinHeight = 28,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _suppressShellChange = false;
        AutomationProperties.SetName(_shells, "Shell 类型");

        _directoryLabel = new TextBlock
        {
            MaxWidth = 160,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12,
        };
        var directoryContent = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 5 };
        directoryContent.Children.Add(DockChrome.Glyph(Icon.FolderOpen, 14));
        Grid.SetColumn(_directoryLabel, 1);
        directoryContent.Children.Add(_directoryLabel);
        _directory = new Button
        {
            Classes = { "contentButton", "buttonQuiet", "buttonSmall" },
            MinWidth = 0,
            MinHeight = 28,
            Padding = new Thickness(8, 3),
            Cursor = new Cursor(StandardCursorType.Hand),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Content = directoryContent,
        };
        AutomationProperties.SetName(_directory, "切换终端目录");
        UpdateDirectoryLabel();

        _newPick.Width = 22;
        if (_profiles.Length > 0) _newPick.Flyout = BuildNewTerminalFlyout();
        _newSame.IsEnabled = _newPick.IsEnabled = _profiles.Length != 0;

        var rightGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _restart, _stop, _clear, DockChrome.VerticalDivider(), _newSame, _newPick },
        };
        var barRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            ColumnSpacing = 6,
            Children = { _shells, _directory, rightGroup },
        };
        Grid.SetColumn(_directory, 1);
        Grid.SetColumn(rightGroup, 2);
        rightGroup.HorizontalAlignment = HorizontalAlignment.Right;
        barRow.SizeChanged += (_, e) =>
        {
            // Keep the folder and every action reachable even in a narrow split.
            var stack = e.NewSize.Width < _shells.DesiredSize.Width + rightGroup.DesiredSize.Width + 48;
            Grid.SetRow(rightGroup, stack ? 1 : 0);
            Grid.SetColumn(rightGroup, stack ? 0 : 2);
            Grid.SetColumnSpan(rightGroup, stack ? 3 : 1);
            Grid.SetColumnSpan(_directory, stack ? 2 : 1);
        };
        var actions = DockChrome.Toolbar(barRow, new Thickness(8, 4, 6, 4));

        _statusStart.MinHeight = 24;
        _statusStart.Padding = new Thickness(8, 2);
        var statusRow = new DockPanel { Children = { _statusStart, _status } };
        SetDock(_statusStart, Dock.Right);
        _statusBar = DockChrome.StatusBar(statusRow, top: false);

        SetDock(actions, Dock.Top);
        SetDock(_statusBar, Dock.Top);
        Children.Add(actions);
        Children.Add(_statusBar);
        Children.Add(_surface);

        if (_profiles.Length == 0) ShowStatus("未找到已安装的 Shell。", canStart: false);
        else if (!Directory.Exists(_cwd)) ShowStatus("正在定位工作区…", canStart: false);
        else HideStatus();
        UpdateActions();

        _shells.SelectionChanged += (_, _) =>
        {
            if (_suppressShellChange) return;
            ProfileChanged?.Invoke();
            if (Profile is { } next) _ = RestartWithAsync(next);
        };
        _newSame.Click += (_, _) => NewTerminalRequested?.Invoke(ProfileID, null);
        _restart.Click += async (_, _) =>
        {
            if (Profile is { } shell) await RestartWithAsync(shell);
        };
        _statusStart.Click += async (_, _) =>
        {
            if (Profile is { } shell) await RestartWithAsync(shell);
        };
        _stop.Click += (_, _) => { if (_run is { } run) Finish(run, "终端已停止"); };
        _clear.Click += (_, _) => ClearOutput();
        _directory.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not { } top) return;
            var selected = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "选择终端启动目录" });
            if (_disposed || selected.FirstOrDefault()?.TryGetLocalPath() is not { } folder || !Directory.Exists(folder)) return;
            await MoveToDirectoryAsync(folder);
        };

        _surface.TextInput += (_, e) => { if (e.Text is { Length: > 0 } text) Send(text); };
        _surface.KeyDown += OnKey;
        _surface.SizeChanged += (_, _) =>
        {
            Resize();
            TryAutoStart();
        };
        AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(TryAutoStart, DispatcherPriority.Loaded);
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && IsVisible)
                Dispatcher.UIThread.Post(TryAutoStart, DispatcherPriority.Loaded);
        };
        AutomationProperties.SetName(_surface, "本机终端输出");
#if DEBUG
        Heron.ClientControls.ViewHotReload.Observe(this, () =>
        {
            if (!_disposed) _surface.InvalidateVisual();
        }, typeof(TerminalScreen));
#endif
    }

    internal Shell? Profile => _shells.SelectedIndex is var index && index >= 0 && index < _profiles.Length ? _profiles[index] : null;
    internal string? ProfileID => Profile?.ID;
    internal string WorkingDirectory => _cwd;
    internal string TabTitle => Profile?.Name ?? "终端";
    internal event Action? ProfileChanged;
    internal event Action<string>? DirectoryChanged;
    internal event Action<string?, string?>? NewTerminalRequested;

    private MenuFlyout BuildNewTerminalFlyout()
    {
        var flyout = new MenuFlyout { Placement = PlacementMode.Bottom };
        flyout.Popup.ShouldUseOverlayLayer = true;
        flyout.Popup.WindowManagerAddShadowHint = false;
        foreach (var shell in _profiles)
        {
            var id = shell.ID;
            var item = new MenuItem
            {
                Header = shell.Name,
                Icon = shell.CreateIcon(),
            };
            item.Click += (_, _) => NewTerminalRequested?.Invoke(id, null);
            flyout.Items.Add(item);
        }
        return flyout;
    }

    private void UpdateDirectoryLabel()
    {
        if (!Directory.Exists(_cwd))
        {
            _directoryLabel.Text = "工作区";
            ToolTip.SetTip(_directory, "正在定位工作区（点击切换）");
            return;
        }
        var trimmed = Path.TrimEndingDirectorySeparator(_cwd);
        var leaf = Path.GetFileName(trimmed);
        _directoryLabel.Text = string.IsNullOrEmpty(leaf) ? _cwd : leaf;
        ToolTip.SetTip(_directory, "目录：" + _cwd + "（点击切换）");
    }

    internal async Task MoveToDirectoryAsync(string directory)
    {
        if (_disposed || !Directory.Exists(directory)) return;
        var next = Path.GetFullPath(directory);
        if (TerminalWorkspace.Same(_cwd, next))
        {
            EnsureStarted();
            return;
        }
        _cwd = next;
        UpdateDirectoryLabel();
        DirectoryChanged?.Invoke(_cwd);
        if (Profile is { } shell)
        {
            if (_run != null) await RestartWithAsync(shell);
            else EnsureStarted();
        }
    }

    internal void EnsureStarted()
    {
        if (_disposed || _profiles.Length == 0 || !Directory.Exists(_cwd) || _run != null) return;
        _autoStartPending = true;
        TryAutoStart();
    }

    private void TryAutoStart()
    {
        if (_disposed || !_autoStartPending || _run != null || !IsEffectivelyVisible || !this.IsAttachedToVisualTree()) return;
        if (_surface.Bounds.Width <= 0 || _surface.Bounds.Height <= 0) return;
        if (!Directory.Exists(_cwd) || Profile is not { } shell) return;
        _autoStartPending = false;
        _ = StartAsync(shell);
    }

    private async Task RestartWithAsync(Shell shell)
    {
        _autoStartPending = false;
        if (_run is { } existing) StopRun(existing);
        await StartAsync(shell);
    }

    private void ClearOutput()
    {
        _surface.Screen.Clear();
        _surface.Offset = 0;
        _surface.InvalidateVisual();
        if (_run != null && ProfileID != "cmd") Send("\x0c");
    }

    private void ShowStatus(string message, bool canStart)
    {
        _status.Text = message;
        _statusStart.IsVisible = canStart && _profiles.Length != 0;
        _statusBar.IsVisible = true;
    }

    private void HideStatus()
    {
        _status.Text = "";
        _statusStart.IsVisible = false;
        _statusBar.IsVisible = false;
    }

    private void Resize()
    {
        var (cols, rows) = _surface.Dimensions;
        _surface.Screen.Resize(cols, rows);
        _surface.InvalidateVisual();
        try { _run?.Pty?.Resize(cols, rows); }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private async Task StartAsync(Shell shell)
    {
        if (_disposed || _run != null) return;
        if (!Directory.Exists(_cwd))
        {
            ShowStatus("正在定位工作区…", canStart: false);
            return;
        }
        var run = _run = new Run();
        var (initCols, initRows) = _surface.Dimensions;
        _surface.Screen = new(initCols, initRows);
        _surface.Offset = 0;
        _surface.InvalidateVisual();
        UpdateActions();
        ShowStatus("正在启动 " + shell.Name + "…", canStart: false);
        var token = run.Lifetime.Token;
        try
        {
            var (cols, rows) = _surface.Dimensions;
            var options = new PtyOptions
            {
                App = shell.Path, Name = shell.Name, CommandLine = shell.Args,
                Cwd = _cwd,
                Cols = cols, Rows = rows, Environment = ShellEnvironment(shell.ID),
            };
            var pty = await Task.Run(() => PtyProvider.SpawnAsync(options, token), token);
            if (_run != run) { Release(pty); return; }
            run.Pty = pty;
            HideStatus();
            UpdateActions();
            if (IsEffectivelyVisible && TopLevel.GetTopLevel(this) is Window { IsActive: true }) _surface.Focus();
            Resize();
            _ = Task.Run(() => PumpAsync(run, pty, token));
            _ = Task.Run(() => WriteAsync(run, pty, token));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { Finish(run, "启动失败：" + error.Message); }
    }

    private async Task PumpAsync(Run run, IPtyConnection pty, CancellationToken token)
    {
        var message = "终端已退出";
        try
        {
            using var reader = new StreamReader(pty.ReaderStream, Encoding.UTF8, leaveOpen: true);
            var buffer = new char[8192];
            while (await reader.ReadAsync(buffer.AsMemory(), token) is var n && n > 0)
            {
                var count = n;
                // Await the dispatch: a noisy program cannot queue unbounded UI output.
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_run != run) return;
                    _surface.Screen.Write(buffer.AsSpan(0, count));
                    _surface.InvalidateVisual();
                }, DispatcherPriority.Background, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { message = "终端连接已结束：" + error.Message; }
        finally { Dispatcher.UIThread.Post(() => Finish(run, message)); }
    }

    private async Task WriteAsync(Run run, IPtyConnection pty, CancellationToken token)
    {
        try
        {
            await foreach (var input in run.Input.Reader.ReadAllAsync(token))
            {
                await pty.WriterStream.WriteAsync(Encoding.UTF8.GetBytes(input), token);
                await pty.WriterStream.FlushAsync(token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { Dispatcher.UIThread.Post(() => Finish(run, "终端输入已结束：" + error.Message)); }
    }

    private void Send(string text)
    {
        if (_run is not { Pty: not null } run || text.Length > 32768) return;
        _surface.Screen.ClearSelection();
        _surface.Offset = 0;
        _surface.InvalidateVisual();
        if (!run.Input.Writer.TryWrite(text)) ShowStatus("终端输入队列已满，请稍后重试。", canStart: false);
    }

    private async void OnKey(object? sender, KeyEventArgs args)
    {
        var screen = _surface.Screen;
        if (screen.HasSelection && args.Key == Key.Escape && args.KeyModifiers == KeyModifiers.None)
        {
            screen.ClearSelection();
            _surface.InvalidateVisual();
            args.Handled = true;
            return;
        }
        var copySelection = screen.HasSelection && args.KeyModifiers == KeyModifiers.Control && args.Key is Key.C or Key.Insert;
        if (copySelection || args.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && args.Key is Key.C or Key.V)
        {
            args.Handled = true;
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard == null) return;
            try
            {
                if (args.Key != Key.V)
                {
                    var textToCopy = screen.CopyText(selectionOnly: screen.HasSelection);
                    if (textToCopy.Length == 0) return;
                    screen.ClearSelection();
                    _surface.InvalidateVisual();
                    await clipboard.SetTextAsync(textToCopy);
                }
                else if (_run is { } run && await clipboard.TryGetTextAsync() is { Length: > 0 and <= 32000 } text && _run == run)
                {
                    if (text.Contains('\n') || text.Contains('\r'))
                    {
                        // Do not execute pasted lines without a distinct confirmation.
                        ShowStatus("不直接粘贴多行命令，请逐行输入。", canStart: false);
                    }
                    else
                    {
                        text = string.Concat(text.Where(c => !char.IsControl(c)));
                        Send(_surface.Screen.BracketedPaste ? "\x1b[200~" + text + "\x1b[201~" : text);
                    }
                }
            }
            catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
            { ShowStatus("无法访问剪贴板。", canStart: false); }
            return;
        }
        if (args.KeyModifiers == KeyModifiers.Shift && args.Key is Key.PageUp or Key.PageDown)
        { _surface.Scroll(args.Key == Key.PageUp ? _surface.Screen.Rows : -_surface.Screen.Rows); args.Handled = true; return; }
        string? data;
        if (args.KeyModifiers == KeyModifiers.Control && args.Key is >= Key.A and <= Key.Z)
            data = ((char)((int)args.Key - (int)Key.A + 1)).ToString();
        else if (args.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift)
        {
            var cursor = _surface.Screen.ApplicationCursor ? "\x1bO" : "\x1b[";
            data = args.Key switch
            {
                Key.Enter => "\r", Key.Back => "\x7f", Key.Tab => args.KeyModifiers == KeyModifiers.Shift ? "\x1b[Z" : "\t",
                Key.Escape => "\x1b", Key.Up => cursor + "A", Key.Down => cursor + "B", Key.Right => cursor + "C", Key.Left => cursor + "D",
                Key.Home => cursor + "H", Key.End => cursor + "F", Key.Insert => "\x1b[2~", Key.Delete => "\x1b[3~",
                Key.PageUp => "\x1b[5~", Key.PageDown => "\x1b[6~", _ => null,
            };
        }
        else data = null;
        if (data == null) return;
        args.Handled = true;
        Send(data);
    }

    private void StopRun(Run run)
    {
        if (_run != run) return;
        _run = null;
        run.Input.Writer.TryComplete();
        // Do not synchronously Dispose run.Lifetime while background pump/write tasks may still observe its token.
        run.Lifetime.Cancel();
        if (run.Pty is { } pty) Release(pty);
    }

    private void Finish(Run run, string status)
    {
        if (_run != run) return;
        StopRun(run);
        ShowStatus(status, canStart: true);
        UpdateActions();
    }

    private static void Release(IPtyConnection pty) => _ = Task.Run(() =>
    {
        try { pty.Kill(); } catch (Exception error) when (error is not OutOfMemoryException) { }
        try { pty.Dispose(); } catch (Exception error) when (error is not OutOfMemoryException) { }
    });

    private void UpdateActions()
    {
        var running = _run != null;
        _shells.IsEnabled = _profiles.Length != 0;
        _directory.IsEnabled = _profiles.Length != 0;
        _restart.IsEnabled = _profiles.Length != 0;
        if (_restart.Content is FluentIcon icon) icon.Icon = running ? Icon.ArrowClockwise : Icon.Play;
        var tip = running ? "重启终端" : "启动终端";
        ToolTip.SetTip(_restart, tip);
        AutomationProperties.SetName(_restart, tip);
        _stop.IsEnabled = running;
        _clear.IsEnabled = _profiles.Length != 0;
    }

    public void Dispose() { _disposed = true; if (_run is { } run) StopRun(run); }

    private static (string Path, Shell[] Shells)? _discoveredShells;

    internal static Shell[] Discover()
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        if (_discoveredShells is { } cached && cached.Path == pathEnv) return cached.Shells;
        var result = new List<Shell>();
        void Add(string id, string name, IEnumerable<string> candidates, params string[] args)
        {
            if (candidates.FirstOrDefault(path => Path.IsPathFullyQualified(path) && File.Exists(path)) is { } path)
                result.Add(new(id, name, path, args));
        }
        var folders = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs") }.Where(Path.IsPathFullyQualified).ToArray();
        var pathDirs = pathEnv.Split(Path.PathSeparator, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim('"')).Where(Path.IsPathFullyQualified).ToArray();
        if (OperatingSystem.IsWindows())
        {
            Add("pwsh", "PowerShell 7", folders.Select(p => Path.Combine(p, "PowerShell", "7", "pwsh.exe")).Concat(pathDirs.Select(p => Path.Combine(p, "pwsh.exe"))), "-NoLogo");
            Add("windows-powershell", "Windows PowerShell", [Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")], "-NoLogo");
            var gitRoots = folders.Select(p => Path.Combine(p, "Git")).Concat(pathDirs.Where(p => File.Exists(Path.Combine(p, "git.exe")))
                .Select(p => Path.GetDirectoryName(p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))!).Where(p => p != null));
            Add("git-bash", "Git Bash", gitRoots.Select(p => Path.Combine(p, "bin", "bash.exe")), "--login", "-i");
            Add("cmd", "命令提示符", [Path.Combine(Environment.SystemDirectory, "cmd.exe")], "/d");
        }
        else
        {
            Add("pwsh", "PowerShell 7", pathDirs.Select(p => Path.Combine(p, "pwsh")), "-NoLogo");
            Add("bash", "Bash", ["/bin/bash", "/usr/bin/bash"], "-i");
            Add("zsh", "Zsh", ["/bin/zsh", "/usr/bin/zsh"], "-i");
        }
        var shells = result.ToArray();
        _discoveredShells = (pathEnv, shells);
        return shells;
    }

    internal static Dictionary<string, string> ShellEnvironment(string profileID, IDictionary? inherited = null)
    {
        var keep = new HashSet<string>("PATH HOME USERPROFILE APPDATA LOCALAPPDATA SystemRoot TEMP TMP TMPDIR LANG LC_ALL ProgramFiles ProgramW6432 ProgramFiles(x86) ComSpec PATHEXT WINDIR SystemDrive ProgramData PSModulePath USERNAME COMPUTERNAME HOMEDRIVE HOMEPATH USER LOGNAME".Split(' '),
            StringComparer.OrdinalIgnoreCase);
        var environment = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (string key in (inherited ?? Environment.GetEnvironmentVariables()).Keys)
            if (!keep.Contains(key)) environment[key] = "";
        environment["TERM"] = "xterm-256color";
        environment["COLORTERM"] = "truecolor";
        if (profileID == "git-bash")
        {
            // Git for Windows normally launches a MinTTY window and its login
            // profile may switch back to HOME. Use the embedded PTY and keep Cwd.
            environment["CHERE_INVOKING"] = "1";
            environment["MSYSTEM"] = "MINGW64";
        }
        return environment;
    }

    private sealed class Run
    {
        internal readonly CancellationTokenSource Lifetime = new();
        internal readonly Channel<string> Input = Channel.CreateBounded<string>(128);
        internal IPtyConnection? Pty;
    }

    internal sealed class Surface : Control
    {
        private const double FontSize = 13, CellHeight = 18, Padding = 8;
        private static readonly IBrush DarkPaper = new SolidColorBrush(Color.Parse("#1C1C1B"));
        private static readonly IBrush DarkInk = new SolidColorBrush(Color.Parse("#E6E6E4"));
        private static readonly IBrush LightPaper = new SolidColorBrush(Color.Parse("#F8F9F6"));
        private static readonly IBrush LightInk = new SolidColorBrush(Color.Parse("#181B19"));
        private static readonly string[] DarkPalette = ["#202124", "#E26B71", "#91CA87", "#E1C47B", "#7AA7EE", "#D2A1E7", "#7FCAD4", "#CBD1D8",
            "#9EA6B0", "#FF959A", "#AFE3A5", "#FFE599", "#A3C7FC", "#E7BDF4", "#A6E4EC", "#FFFFFF"];
        private static readonly string[] LightPalette = ["#181B19", "#C4343A", "#2F7D32", "#8A6A12", "#2B5FBF", "#8A3FA8", "#1F7A84", "#5C635C",
            "#6B726A", "#D64545", "#3D9A40", "#B08920", "#3B73D6", "#A44FBF", "#2A8F99", "#FFFFFF"];
        private static readonly IBrush[] DarkColors = DarkPalette.Select(hex => new SolidColorBrush(Color.Parse(hex))).ToArray();
        private static readonly IBrush[] LightColors = LightPalette.Select(hex => new SolidColorBrush(Color.Parse(hex))).ToArray();
        private static readonly Typeface Mono = new(CodeFonts.Mono);
        private static readonly Typeface Bold = new(CodeFonts.Mono, weight: FontWeight.Bold);
        // A style change starts a new text run. Its origin must match the preceding run's advance.
        private static readonly FormattedText Metrics = new("0", CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight, Mono, FontSize, Brushes.White);
        private static readonly double CellWidth = Metrics.Width;
        private static readonly double Baseline = (CellHeight - Metrics.Height) / 2 + Metrics.Baseline;
        internal TerminalScreen Screen = new(80, 24);
        internal int Offset;
        internal (int Columns, int Rows) Dimensions => (Math.Clamp((int)((Bounds.Width - 2 * Padding) / CellWidth), 10, 300),
            Math.Clamp((int)((Bounds.Height - 2 * Padding) / CellHeight), 2, 140));
        private IPointer? _drag;
        private Point _pointer;
        private readonly DispatcherTimer _scrollTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
        private int FirstRow => Math.Max(0, Screen.Scrollback - Offset);

        internal void Scroll(int lines)
        {
            Offset = Math.Clamp(Offset + lines, 0, Screen.Scrollback);
            if (_drag != null) SelectAt(_pointer, extend: true);
            InvalidateVisual();
        }

        public Surface()
        {
            Cursor = new Cursor(StandardCursorType.Ibeam);
            ActualThemeVariantChanged += (_, _) => InvalidateVisual();
            _scrollTimer.Tick += (_, _) => Scroll(_pointer.Y < 0 ? 1 : -1);
            DetachedFromVisualTree += (_, _) => StopDragging();
        }
        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            InvalidateVisual();
        }
        private void SelectAt(Point point, int clicks = 1, bool extend = false)
        {
            var row = Math.Clamp((int)Math.Floor((point.Y - Padding) / CellHeight), 0, Screen.Rows - 1);
            Screen.Select(FirstRow + row, (point.X - Padding) / CellWidth, clicks, extend);
            InvalidateVisual();
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            Focus();
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            _pointer = e.GetPosition(this);
            SelectAt(_pointer, e.ClickCount, Screen.HasSelection && e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            if (e.ClickCount == 1)
            {
                _drag = e.Pointer;
                e.Pointer.Capture(this);
            }
            e.Handled = true;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (_drag != e.Pointer) return;
            _pointer = e.GetPosition(this);
            SelectAt(_pointer, extend: true);
            _scrollTimer.IsEnabled = _pointer.Y < 0 || _pointer.Y >= Bounds.Height;
            e.Handled = true;
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (_drag != e.Pointer || e.InitialPressMouseButton != MouseButton.Left) return;
            SelectAt(e.GetPosition(this), extend: true);
            StopDragging();
            e.Handled = true;
        }

        private void StopDragging()
        {
            _scrollTimer.Stop();
            var pointer = _drag;
            _drag = null;
            if (pointer?.Captured == this) pointer.Capture(null);
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            base.OnPointerCaptureLost(e);
            StopDragging();
        }
        protected override void OnPointerWheelChanged(PointerWheelEventArgs e) { Scroll((int)Math.Sign(e.Delta.Y) * 3); e.Handled = true; }
        protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);
        private bool Light => ActualThemeVariant == ThemeVariant.Light;
        private IBrush Paper => Token("BgSurfaceBrush", Light ? LightPaper : DarkPaper);
        private IBrush Ink => Token("FgPrimaryBrush", Light ? LightInk : DarkInk);
        private IBrush[] Colors => Light ? LightColors : DarkColors;
        private IBrush Token(string key, IBrush fallback) =>
            this.TryFindResource(key, ActualThemeVariant, out var value) && value is IBrush brush ? brush : fallback;
        public override void Render(DrawingContext context)
        {
            var paper = Paper;
            var ink = Ink;
            context.FillRectangle(paper, new Rect(Bounds.Size));
            var lines = Screen.Visible(Offset);
            var selection = Token("AccentBrush", Light ? LightColors[4] : DarkColors[4]);
            for (var y = 0; y < lines.Length; y++)
            {
                var row = lines[y];
                for (var x = 0; x < Math.Min(row.Length, Screen.Columns);)
                {
                    var c = row[x];
                    var end = x + 1;
                    while (end < Math.Min(row.Length, Screen.Columns) && (row[end] with { Text = c.Text }) == c) end++;
                    var at = new Point(Padding + x * CellWidth, Padding + y * CellHeight);
                    var bg = Brush(c.Paper, paper);
                    // Bright white needs contrast on default light paper, but stays white on ANSI black.
                    var fg = Light && c.Ink == 15 && c.Paper < 0 ? ink : Brush(c.Ink, ink);
                    if (c.Reverse) (fg, bg) = (bg, fg);
                    if (!ReferenceEquals(bg, paper)) context.FillRectangle(bg, new Rect(at, new Size((end - x) * CellWidth, CellHeight)));
                    // ASCII runs keep rendering cheap. Wide glyphs use explicit cell origins.
                    var text = new StringBuilder(end - x);
                    var start = x;
                    for (var i = x; i < end; i++)
                    {
                        if (row[i].Text is { } glyph && (glyph.Length != 1 || glyph[0] > 127))
                        {
                            Draw(text.ToString(), start); text.Clear(); Draw(glyph, i); start = i + 1;
                        }
                        else text.Append(row[i].Text ?? " ");
                    }
                    Draw(text.ToString(), start);
                    x = end;

                    void Draw(string value, int atColumn)
                    {
                        if (string.IsNullOrWhiteSpace(value)) return;
                        var run = new FormattedText(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                            c.Bold ? Bold : Mono, FontSize, fg);
                        context.DrawText(run, new Point(Padding + atColumn * CellWidth, at.Y + Baseline - run.Baseline));
                    }
                }
                var (from, to) = Screen.SelectionAt(FirstRow + y, Math.Min(Screen.Columns, row.Length));
                if (to > from)
                {
                    using var highlight = context.PushOpacity(.38);
                    context.FillRectangle(selection, new Rect(Padding + from * CellWidth, Padding + y * CellHeight,
                        (to - from) * CellWidth, CellHeight));
                }
            }
            if (Offset == 0 && Screen.CursorVisible)
                context.FillRectangle(ink, new Rect(Padding + Screen.X * CellWidth, Padding + (Screen.Y + 1) * CellHeight - 2, CellWidth, 2));
        }

        private IBrush Brush(int color, IBrush fallback)
        {
            if (color < 0) return fallback;
            if (color < 16) return Colors[color];
            if (color >= 0x1000000) return new SolidColorBrush(Color.FromUInt32(0xff000000 | ((uint)color & 0xffffff)));
            if (color >= 232) { var gray = (byte)(8 + (color - 232) * 10); return new SolidColorBrush(Color.FromRgb(gray, gray, gray)); }
            color -= 16;
            static byte Level(int n) => n == 0 ? (byte)0 : (byte)(55 + n * 40);
            return new SolidColorBrush(Color.FromRgb(Level(color / 36), Level(color / 6 % 6), Level(color % 6)));
        }

        private sealed class Peer(Surface owner) : ControlAutomationPeer(owner), IValueProvider
        {
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Document;
            public bool IsReadOnly => true;
            public string Value => owner.Screen.CopyText();
            public void SetValue(string? value) => throw new InvalidOperationException();
        }
    }
}
