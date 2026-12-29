using Heron.Pregel.Automation;
using HeronAI.Facade;
using HeronAI.Sidebar;
using Heron.ClientFramework.AI;
using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;
using Heron.Pregel.Avalonia.ViewModels;
using Heron.Pregel.Avalonia.Views;
using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CommunityToolkit.Mvvm.ComponentModel;
using FluentIcons.Common;
using Heron.ClientFramework.Abstractions;
using Heron.ClientFramework.Infrastructure;
using Heron.ClientFramework.Runtime;
using Heron.ClientFramework.Shell;

namespace Heron.ClientHost;

/// <summary>Launcher model: starts the assembled plugins and mirrors their pages and statuses into the shell.</summary>
internal sealed partial class HostModel : ObservableObject, IAsyncDisposable
{
    private readonly HostEnvironment _environment = new();
    private readonly ClientPluginRegistry _registry = new();
    private readonly ClientPluginHostCore _core;
    private readonly bool _pluginsAssembled = File.Exists(Path.Combine(AppContext.BaseDirectory, "edition.json"));
    private readonly AutomationHost _automation;
    private readonly Bitmap _userAvatar;
    private AutomationPageViewModel? _automationPage;
    private AutomationPageView? _automationView;
    private IDisposable? _automationActivity;
    private const string AIPageKey = "heron.ai";
    private readonly AIProductRuntime _ai;
    private readonly PluginPageViewModel _aiPage;
    private readonly AIChatTemplate _chatTemplate;
    private readonly IDisposable _aiRegistration;
    private readonly AIProductView _aiView;
    private readonly AINativeDock _aiDock;
    private readonly SidebarCommands _commands;
    public AISidebar WorkspaceSidebar { get; }
    public ClientSettingsGroup AISettings { get; }
    public ClientPluginCommand SidebarAction { get; }
    private Task? _shutdown;
    private const string AutomationPageKey = "heron.automation";
    private readonly Dictionary<string, PluginPageViewModel> _pages = new();

    public HostModel()
    {
        AutomationRuntime.DataRootProvider = () => Path.Combine(HostSettings.Root, "automation");
        _automation = new AutomationHost(new AutomationStore(AutomationRuntime.DataRoot),
            Path.Combine(AutomationRuntime.DataRoot, "evidence"), isActive: true);
        NavigationItems.Add(new NavigationItemViewModel
            { PageKey = AutomationPageKey, Title = "自动化", Icon = Icon.CalendarClock, Order = 0 });
        var options = Program.Options;
        var root = options.AIProductRoot ?? (File.Exists(Path.Combine(AppContext.BaseDirectory, "AIHost", "Heron.AI.MAF.dll"))
            ? AppContext.BaseDirectory : typeof(HostModel).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => a.Key == "AIProductRoot")?.Value);
        if (root == null || !File.Exists(Path.Combine(root, "AIHost", "Heron.AI.MAF.dll")))
            throw new DirectoryNotFoundException("未找到 MAF 运行包，请检查 --ai-root 或构建 Source/AI。");
        var state = options.DataDirectory != null ? Path.Combine(HostSettings.Root, "ai")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".heron-ai");
        _ai = new(new AIProductOptions(root, state, Theme: ThemeService.Current)
            { HostSource = "heron-app", ConfigurationFile = options.AIConfig, DesktopAutomation = true });
        _aiView = new AIProductView(_ai, "dock");
        _aiDock = new AINativeDock(_ai, _aiView);
        _aiDock.ConnectPluginTabs(_registry);
        _aiPage = new(new ClientPluginPage(AIPageKey, "AI", "Chat", 1, () => _aiDock, KeepMounted: true));
        var aiItem = new NavigationItemViewModel
            { PageKey = AIPageKey, Title = "AI", Icon = Icon.Chat, Order = 1, IsListed = false };
        NavigationItems.Add(aiItem);
        _commands = new SidebarCommands(_ai, _aiView, () => SelectedNavigationItem = aiItem);
        var quota = new AIQuotaFooter(_ai);
        WorkspaceSidebar = new AISidebar(_commands.Activate,
            row => row.IsWorkspace ? null : quota.ProviderIcon(row.Icon), _commands.Request);
        SidebarAction = new ClientPluginCommand("heron.ai.new-session", "新会话", _ => _commands.Create());
        AISettings = AISettingsGroup.Create(_ai, _aiView, _commands.Open, quota.ProviderIcon);
        _chatTemplate = new AIChatTemplate(_ai, _automation, _commands.Open);
        _aiRegistration = _chatTemplate.Register();
        ThemeService.ThemeChanged += OnThemeChanged;
        _core = new ClientPluginHostCore(new ClientPluginHostOptions
        {
            BaseDirectory = AppContext.BaseDirectory,
            PluginsRoot = Path.Combine(HostSettings.Root, "plugins"),
            HostAssemblyPath = typeof(HostModel).Assembly.Location,
            Log = text => Console.WriteLine("[host] " + text),
        }, _registry, manifest =>
        {
            var presentation = new PluginPresentation(manifest.Id, _registry, _environment, _environment);
            return new Dictionary<Type, object>
            {
                [typeof(IClientEnvironment)] = _environment,
                [typeof(IAutomationRegistry)] = _automation,
                [typeof(IClientAppPresence)] = presentation,
                [typeof(IClientPageNavigation)] = presentation,
            };
        });
        _registry.Changed += () => Avalonia.Threading.Dispatcher.UIThread.Post(Refresh);
        _environment.PageNavigationRequested += id =>
            SelectedNavigationItem = NavigationItems.FirstOrDefault(n => n.PageKey == id);
        var settings = HostSettings.Load();
        _navigationOrder = settings.NavigationOrder;
        State = new ShellState(new ShellText { NavigationGroupTitle = "工具集" }, pinned: settings.SidebarPinned,
            persistPinned: pinned => HostSettings.Update(s => s.SidebarPinned = pinned)) { ExpandedWidth = 280 };
        using var avatarAsset = AssetLoader.Open(new Uri("avares://Heron.App/Assets/heron-avatar.png"));
        _userAvatar = new Bitmap(avatarAsset);
        var name = Environment.UserName;
        User = new ShellUser
        {
            DisplayName = name, AccountName = name, Organization = Environment.MachineName, Description = name,
            Initials = name.Length > 0 ? name[..1].ToUpperInvariant() : "?",
            Avatar = _userAvatar,
        };
    }

    public ShellState State { get; }
    public ShellUser User { get; }
    public ObservableCollection<NavigationItemViewModel> NavigationItems { get; } = new();
    public ObservableCollection<PluginPageViewModel> MountedPages { get; } = new();
    public IReadOnlyList<ClientPluginStatus> Statuses => _registry.Statuses.Where(s => s.LeftContent == null).ToArray();
    public IReadOnlyList<ClientPluginStatus> LeftStatuses => _registry.Statuses.Where(s => s.LeftContent != null).ToArray();
    public IReadOnlyList<(string Owner, IClientDiagnosticsWindow Window)> DiagnosticsWindows => _registry.ImportVisible<IClientDiagnosticsWindow>();
    public event Action? DiagnosticsChanged;

    [ObservableProperty] private NavigationItemViewModel? _selectedNavigationItem;
    [ObservableProperty] private object? _pageContent;
    [ObservableProperty] private string? _error;

    public async Task InitializeAsync()
    {
        _commands.Attach(WorkspaceSidebar, NullLogger.Instance);
        if (_pluginsAssembled) await _core.InitializeAsync();
        await _automation.Scripts.RestoreAsync();
        foreach (var script in Program.Options.Scripts ?? [])
        {
            await _automation.Scripts.OpenDirectoryAsync(Path.GetDirectoryName(script)!);
            await _automation.Scripts.LoadAsync(script);
        }
        Error = _core.Error;
        Refresh();
        if (Program.Options.OpenAIPage) SelectedNavigationItem = NavigationItems.Single(i => i.PageKey == AIPageKey);
    }

    private void OnThemeChanged(string theme)
    {
        _ = _aiView.ApplyThemeAsync(theme);
    }

    private List<string> _navigationOrder;

    public void SaveNavigationOrder()
    {
        _navigationOrder = SidebarOrder.Merge(_navigationOrder, NavigationItems.Select(item => item.PageKey));
        try { HostSettings.Update(settings => settings.NavigationOrder = _navigationOrder); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Error = error.Message; }
    }

    partial void OnSelectedNavigationItemChanged(NavigationItemViewModel? value)
    {
        var active = value?.PageKey == AIPageKey ? _aiPage : value != null ? _pages.GetValueOrDefault(value.PageKey) : null;
        _aiPage.IsActive = active == _aiPage;
        if (_aiPage.IsActive && !MountedPages.Contains(_aiPage)) MountedPages.Add(_aiPage);
        foreach (var page in _pages.Values) page.IsActive = ReferenceEquals(page, active);
        var automationActive = value?.PageKey == AutomationPageKey;
        if (automationActive)
        {
            _automationPage ??= new AutomationPageViewModel(_automation);
            if (_automationView == null)
            {
                _automationView = new AutomationPageView { DataContext = _automationPage };
                _automationActivity = NativePageActivity.Bind(_automationView);
            }
        }
        // Kept-alive pages draw in the page host; others are shown as the current content.
        PageContent = automationActive ? _automationView : active is { KeepMounted: false } ? active.View : null;
        _environment.NotifyCurrentPage(value?.PageKey);
    }

    private void Refresh()
    {
        OnPropertyChanged(nameof(Statuses));
        OnPropertyChanged(nameof(LeftStatuses));
        DiagnosticsChanged?.Invoke();
        var visible = _registry.Pages;
        foreach (var id in _pages.Keys.Where(id => _registry.AllPages.All(p => p.Id != id)).ToArray())
        {
            MountedPages.Remove(_pages[id]);
            _pages[id].Dispose();
            _pages.Remove(id);
        }
        foreach (var page in _registry.AllPages.Where(p => !_pages.ContainsKey(p.Id)))
        {
            var model = new PluginPageViewModel(page);
            _pages.Add(page.Id, model);
            if (page.KeepMounted) MountedPages.Add(model);
        }
        foreach (var item in NavigationItems.Where(n => n.PageKey != AutomationPageKey && n.PageKey != AIPageKey && visible.All(p => p.Id != n.PageKey)).ToArray())
            NavigationItems.Remove(item);
        foreach (var page in visible.Where(p => NavigationItems.All(n => n.PageKey != p.Id)))
        {
            var masks = _registry.GetNavigationIcons(page.Id);
            NavigationItems.Add(new NavigationItemViewModel
            {
                PageKey = page.Id, Title = page.Title, Order = page.Order,
                Icon = Enum.TryParse<Icon>(page.Icon, out var icon) ? icon : Icon.Apps,
                IconMask = masks?.Regular, SelectedIconMask = masks?.Filled,
            });
        }
        SidebarOrder.Apply(NavigationItems, _navigationOrder);
        if (SelectedNavigationItem == null || !NavigationItems.Contains(SelectedNavigationItem))
            SelectedNavigationItem = NavigationItems.FirstOrDefault(item => item.IsListed);
    }

    /// <summary>Prints what started and returns the process exit code for <c>--smoke</c>.</summary>
    public async Task<int> ReportSmokeAsync()
    {
        try
        {
            var workspace = await _chatTemplate.ListFieldChoicesAsync(new AutomationTask(), "workspace", default);
            if (workspace?.Any(w => w.Value == "default") != true) return 1;
            SelectedNavigationItem = NavigationItems.Single(i => i.PageKey == AIPageKey);
            for (var i = 0; i < 250 && _aiView is not { IsReady: true } && _aiView?.HasLoadFailed != true; i++)
                await Task.Delay(100);
            if (_aiView?.IsReady != true) { Console.Error.WriteLine("[smoke] AI view not ready"); return 1; }
            SelectedNavigationItem = NavigationItems.Single(i => i.PageKey == AutomationPageKey);
            if (!_ai.IsRunning || !_automation.IsActive) return 1;
            Console.WriteLine("[smoke] AI ready, automation active");
        }
        catch (Exception e) { Console.Error.WriteLine("[smoke] AI " + e.GetType().Name); return 1; }
        foreach (var status in _core.Status)
            Console.WriteLine($"[smoke] plugin {status.Id}@{status.Version} {status.State} {status.Error}");
        foreach (var page in _registry.Pages) Console.WriteLine($"[smoke] page {page.Id} {page.Title}");
        if (Error != null) Console.WriteLine("[smoke] error " + Error);
        Console.WriteLine("[smoke] automation " + _automation.IsActive);
        return Error == null && (!_pluginsAssembled || _core.Started) && _automation.IsActive ? 0 : 1;
    }

    public ValueTask DisposeAsync() => new(_shutdown ??= ShutdownAsync());

    private async Task ShutdownAsync()
    {
        ThemeService.ThemeChanged -= OnThemeChanged;
        _commands.Detach();
        _aiPage.Dispose();
        _aiDock.Dispose();
        _aiView.Dispose();
        _automationActivity?.Dispose();
        _automationPage?.Dispose();
        foreach (var page in _pages.Values) page.Dispose();
        State.Dispose();
        await _core.DisposeAsync();
        _aiRegistration.Dispose();
        await _automation.DisposeAsync();
        await _ai.DisposeAsync();
        _userAvatar.Dispose();
    }
}
