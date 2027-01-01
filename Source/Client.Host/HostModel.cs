using Heron.Pregel.Automation;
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
    private readonly bool _pluginsAssembled =
#if DEBUG
        Program.Watching ? Program.WatchDirectory != null :
#endif
        File.Exists(Path.Combine(AppContext.BaseDirectory, "edition.json"));
    private readonly AutomationHost _automation;
    private readonly Bitmap _userAvatar;
    private AutomationPageViewModel? _automationPage;
    private AutomationPageView? _automationView;
    private IDisposable? _automationActivity;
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
        _core = new ClientPluginHostCore(new ClientPluginHostOptions
        {
            BaseDirectory = AppContext.BaseDirectory,
#if DEBUG
            DevelopmentEditionDirectory = Program.WatchDirectory,
            PluginsRoot = Path.Combine(Program.WatchDirectory ?? HostSettings.Root, "plugins"),
#else
            PluginsRoot = Path.Combine(HostSettings.Root, "plugins"),
#endif
            HostAssemblyPath = typeof(HostModel).Assembly.Location,
            Log = text => Console.WriteLine("[host] " + text),
        }, _registry, manifest =>
        {
            var presentation = new PluginPresentation(manifest.Id, _registry, _environment);
            return new Dictionary<Type, object>
            {
                [typeof(IClientEnvironment)] = _environment,
                [typeof(IAutomationRegistry)] = _automation,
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
        if (_pluginsAssembled) await _core.InitializeAsync();
        await _automation.Scripts.RestoreAsync();
        foreach (var script in Program.Options.Scripts ?? [])
        {
            await _automation.Scripts.OpenDirectoryAsync(Path.GetDirectoryName(script)!);
            await _automation.Scripts.LoadAsync(script);
        }
#if DEBUG
        await StartPluginWatchAsync();
#endif
        Error = _core.Error;
        Refresh();
#if DEBUG
        if (Program.WatchDirectory != null && _registry.Pages is [var page])
            SelectedNavigationItem = NavigationItems.FirstOrDefault(n => n.PageKey == page.Id);
#endif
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
        var active = value == null ? null : _pages.GetValueOrDefault(value.PageKey);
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
#if DEBUG
        if (Program.WatchDirectory != null && !automationActive && PageContent != null)
        {
            _cachedViews.RemoveAll(reference => !reference.TryGetTarget(out _));
            if (!_cachedViews.Any(reference => reference.TryGetTarget(out var view) && ReferenceEquals(view, PageContent)))
                _cachedViews.Add(new(PageContent));
        }
#endif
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
        foreach (var item in NavigationItems.Where(n => n.PageKey != AutomationPageKey && visible.All(p => p.Id != n.PageKey)).ToArray())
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
    public int ReportSmoke()
    {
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
#if DEBUG
        await _core.StopWatchingDevelopmentBuildsAsync();
#endif
        _automationActivity?.Dispose();
        _automationPage?.Dispose();
        foreach (var page in _pages.Values) page.Dispose();
        State.Dispose();
        await _core.DisposeAsync();
        await _automation.DisposeAsync();
        _userAvatar.Dispose();
    }
}
