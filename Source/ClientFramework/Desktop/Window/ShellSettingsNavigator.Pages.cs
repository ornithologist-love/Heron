using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Heron.ClientFramework.Abstractions;

namespace Heron.ClientFramework.Shell;

public sealed partial class ShellSettingsNavigator
{
    private readonly ScrollViewer _menuScroll = new();
    private readonly Dictionary<string, TextBlock?> _groups = new();
    private readonly HashSet<string> _unavailable = new();
    private readonly Dictionary<string, Page> _registered = new();
    private readonly Dictionary<string, SectionTab> _sectionTabs = new();
    private readonly Dictionary<string, string> _pageToSection = new();
    private readonly List<Task> _closing = new();
    private TextBlock? _currentGroup;
    private TextBox? _search;
    private bool _suspended;

    private sealed class Page(Func<ClientSettingsContent> create, Func<object?>? source)
    {
        public readonly ContentControl Body = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch, ClipToBounds = true };
        public readonly ContentControl Header = new() { VerticalContentAlignment = VerticalAlignment.Center };
        public readonly Func<ClientSettingsContent> Create = create;
        public readonly Func<object?>? Source = source;
        public object? Owner;
        public ClientSettingsContent? Content;
        public Task Closing = Task.CompletedTask;
    }

    private sealed class SectionEntry(string pageId, string title, Page page, bool selfScrolling)
    {
        public readonly string PageId = pageId;
        public readonly string Title = title;
        public readonly Page Page = page;
        public readonly bool SelfScrolling = selfScrolling;
        public readonly Border Divider = CreateDivider();
        public readonly Grid Container = CreateContainer(title, page, selfScrolling);

        private static Border CreateDivider()
        {
            var border = new Border { Height = 1, Margin = new Thickness(0, 4, 0, 4) };
            border.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BorderSubtleBrush"));
            return border;
        }

        private static Grid CreateContainer(string title, Page page, bool selfScrolling)
        {
            var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 10 };
            var heading = new TextBlock
            {
                Text = title,
                FontSize = 16,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
            Grid.SetColumn(page.Header, 1);
            header.Children.Add(heading);
            header.Children.Add(page.Header);
            grid.Children.Add(header);
            Grid.SetRow(page.Body, 1);
            grid.Children.Add(page.Body);
            if (selfScrolling) page.Body.MinHeight = 360;
            return grid;
        }
    }

    private sealed class SectionTab(string id, string title)
    {
        public readonly string Id = id;
        public readonly string Title = title;
        public readonly Grid Host = new();
        public readonly ScrollViewer Scroller = new() { Padding = new Thickness(0, 2, 12, 0) };
        public readonly StackPanel Stack = new() { Spacing = 16, Margin = new Thickness(0, 0, 0, 24) };
        public readonly List<SectionEntry> Entries = new();

        public SectionTab Initialize()
        {
            Scroller.Content = Stack;
            return this;
        }

        public void Rebuild(HashSet<string> unavailable)
        {
            var visible = Entries.Where(e => !unavailable.Contains(e.PageId)).ToList();
            Stack.Children.Clear();
            Host.Children.Clear();
            if (visible.Count == 1 && visible[0].SelfScrolling)
            {
                visible[0].Page.Body.Height = double.NaN;
                visible[0].Page.Body.MinHeight = 0;
                Host.Children.Add(visible[0].Container);
                return;
            }
            for (var i = 0; i < visible.Count; i++)
            {
                var entry = visible[i];
                entry.Page.Body.Height = entry.SelfScrolling ? 520 : double.NaN;
                if (i > 0) Stack.Children.Add(entry.Divider);
                Stack.Children.Add(entry.Container);
            }
            Host.Children.Add(Scroller);
        }
    }

    public void EnableSearch(string placeholder)
    {
        if (_search != null) return;
        _search = new TextBox { PlaceholderText = placeholder, Margin = new(0, 0, 0, 8) };
        Avalonia.Automation.AutomationProperties.SetName(_search, placeholder);
        _search.TextChanged += (_, _) => FilterMenu();
        _menuHost.Child = null;
        DockPanel.SetDock(_search, Dock.Top);
        _menuHost.Child = new DockPanel { Children = { _search, _menuScroll } };
    }

    private void FilterMenu()
    {
        var query = _search?.Text?.Trim() ?? "";
        foreach (var (id, item) in _items)
            item.Button.IsVisible = !_unavailable.Contains(id) &&
                (id.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 item.Button.Content?.ToString()?.Contains(query, StringComparison.OrdinalIgnoreCase) == true ||
                 _groups[id]?.Text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true ||
                 (_sectionTabs.TryGetValue(id, out var tab) &&
                  tab.Entries.Any(e => !_unavailable.Contains(e.PageId) &&
                      (e.PageId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                       e.Title.Contains(query, StringComparison.OrdinalIgnoreCase)))));
        foreach (var group in _groups.GroupBy(pair => pair.Value))
            if (group.Key != null) group.Key.IsVisible = group.Any(pair => _items[pair.Key].Button.IsVisible);
    }

    private void SelectFallback()
    {
        var next = _items.Keys.FirstOrDefault(id => !_unavailable.Contains(id));
        if (next != null) { Select(next); return; }
        _selection?.Dispose();
        _selection = null;
        if (Selected != null)
        {
            _items[Selected].Button.Background = Brushes.Transparent;
            _items[Selected].Button.FontWeight = FontWeight.Normal;
        }
        Selected = null;
    }

    public void AddSection(string id, string title)
    {
        var button = CreateNavButton(id, title);
        _menu.Children.Add(button);
        var tab = new SectionTab(id, title).Initialize();
        tab.Host.IsVisible = false;
        _pages.Children.Add(tab.Host);
        _items.Add(id, (button, tab.Host, true));
        _groups.Add(id, null);
        _sectionTabs.Add(id, tab);
    }

    public void AddPageToSection(string sectionId, string id, string title, Func<ClientSettingsContent> create,
        Func<object?>? source = null, bool selfScrolling = false)
    {
        if (!_sectionTabs.TryGetValue(sectionId, out var tab))
            throw new InvalidOperationException($"Unknown settings section '{sectionId}'.");
        var page = new Page(create, source);
        var entry = new SectionEntry(id, title, page, selfScrolling);
        tab.Entries.Add(entry);
        _registered.Add(id, page);
        _pageToSection.Add(id, sectionId);
        tab.Rebuild(_unavailable);
    }

    public void AddDiagnosticsToSection(string sectionId, string id, string title, Func<IClientDiagnosticsWindow?> source) =>
        AddPageToSection(sectionId, id, title, () =>
        {
            var owner = (IClientDiagnosticsWindow)_registered[id].Owner!;
            var panel = owner.OpenPanel();
            return new(panel.View, Release: () => owner.ClosePanelAsync(panel, CancellationToken.None));
        }, source, selfScrolling: true);

    private void ScrollToSectionPage(string sectionId, string pageId)
    {
        if (!_sectionTabs.TryGetValue(sectionId, out var tab)) return;
        var entry = tab.Entries.FirstOrDefault(e => e.PageId == pageId);
        if (entry == null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (Selected == sectionId && entry.Container.IsEffectivelyVisible)
                tab.Scroller.Offset = new Vector(0, Math.Max(0, entry.Container.Bounds.Y));
        }, DispatcherPriority.Loaded);
    }

    public void AddPage(string id, string title, Func<ClientSettingsContent> create,
        Func<object?>? source = null, bool selfScrolling = false)
    {
        var page = new Page(create, source);
        Add(id, title, selfScrolling ? page.Body : new ScrollViewer { Content = page.Body, Padding = new(0, 0, 12, 0) },
            separate: true, headerActions: page.Header);
        _registered.Add(id, page);
    }

    public void AddDiagnostics(string id, string title, Func<IClientDiagnosticsWindow?> source) =>
        AddPage(id, title, () =>
        {
            var owner = (IClientDiagnosticsWindow)_registered[id].Owner!;
            var panel = owner.OpenPanel();
            return new(panel.View, Release: () => owner.ClosePanelAsync(panel, CancellationToken.None));
        }, source, selfScrolling: true);

    // Reconcile all providers before changing selection so disappearing groups never open a stale page.
    public void RefreshPages()
    {
        foreach (var (id, page) in _registered)
        {
            if (page.Source == null) continue;
            var owner = page.Source();
            if (!ReferenceEquals(owner, page.Owner)) Release(page);
            page.Owner = owner;
            if (owner == null) _unavailable.Add(id);
            else _unavailable.Remove(id);
            if (_items.TryGetValue(id, out var item))
                item.Body.IsVisible = owner != null && Selected == id;
        }
        foreach (var (sectionId, tab) in _sectionTabs)
        {
            var hasVisible = tab.Entries.Any(e => !_unavailable.Contains(e.PageId));
            if (hasVisible) _unavailable.Remove(sectionId);
            else _unavailable.Add(sectionId);
            tab.Rebuild(_unavailable);
            _items[sectionId].Body.IsVisible = hasVisible && Selected == sectionId;
        }
        FilterMenu();
        if (Selected == null || _unavailable.Contains(Selected)) SelectFallback();
        else LoadSelectedPage();
    }

    private void LoadPage(Page page)
    {
        if (_suspended || page.Content != null || !page.Closing.IsCompleted ||
            (page.Source != null && page.Owner == null)) return;
        var content = page.Create();
        page.Content = content;
        page.Header.Content = content.Actions;
        page.Body.Content = content.Body;
    }

    private void LoadSelectedPage()
    {
        if (_suspended || Selected == null) return;
        if (_sectionTabs.TryGetValue(Selected, out var tab))
        {
            foreach (var entry in tab.Entries)
                if (!_unavailable.Contains(entry.PageId)) LoadPage(entry.Page);
            return;
        }
        if (_registered.TryGetValue(Selected, out var page)) LoadPage(page);
    }

    public void ResumePages()
    {
        _suspended = false;
        RefreshPages();
    }

    public Task SuspendPagesAsync()
    {
        _suspended = true;
        if (_search != null) _search.Text = "";
        foreach (var page in _registered.Values) Release(page);
        return Task.WhenAll(_closing);
    }

    private void Release(Page page)
    {
        var content = page.Content;
        if (content == null) return;
        page.Content = null;
        page.Header.Content = null;
        page.Body.Content = null;
        _closing.RemoveAll(task => task.IsCompleted);
        if (content.Release == null) return;
        page.Closing = CloseAsync(content.Release);
        if (page.Closing.IsCompleted) return;
        _closing.Add(page.Closing);
        _ = ReloadAfterCloseAsync(page.Closing);
    }

    private async Task ReloadAfterCloseAsync(Task closing)
    {
        await closing.ConfigureAwait(false);
        Avalonia.Threading.Dispatcher.UIThread.Post(LoadSelectedPage);
    }

    private static async Task CloseAsync(Func<ValueTask> release)
    {
        try { await release(); }
        catch (Exception error) { Serilog.Log.Warning(error, "Settings page release failed"); }
    }
}
