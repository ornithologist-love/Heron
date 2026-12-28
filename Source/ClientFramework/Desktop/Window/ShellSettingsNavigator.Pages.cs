using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Heron.ClientFramework.Abstractions;

namespace Heron.ClientFramework.Shell;

public sealed partial class ShellSettingsNavigator
{
    private readonly ScrollViewer _menuScroll = new();
    private readonly Dictionary<string, TextBlock?> _groups = new();
    private readonly HashSet<string> _unavailable = new();
    private readonly Dictionary<string, Page> _registered = new();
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

    public void EnableSearch(string placeholder)
    {
        if (_search != null) return;
        _search = new TextBox { PlaceholderText = placeholder, Margin = new(0, 0, 12, 8) };
        Avalonia.Automation.AutomationProperties.SetName(_search, placeholder);
        _search.TextChanged += (_, _) => FilterMenu();
        Children.Remove(_menuScroll);
        DockPanel.SetDock(_search, Dock.Top);
        Children.Add(new DockPanel { Children = { _search, _menuScroll } });
    }

    private void FilterMenu()
    {
        var query = _search?.Text?.Trim() ?? "";
        foreach (var (id, item) in _items)
            item.Button.IsVisible = !_unavailable.Contains(id) &&
                (id.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 item.Button.Content?.ToString()?.Contains(query, StringComparison.OrdinalIgnoreCase) == true ||
                 _groups[id]?.Text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
        foreach (var group in _groups.GroupBy(pair => pair.Value))
            if (group.Key != null) group.Key.IsVisible = group.Any(pair => _items[pair.Key].Button.IsVisible);
    }

    private void SelectFallback()
    {
        var next = _items.Keys.FirstOrDefault(id => !_unavailable.Contains(id));
        if (next != null) { Select(next); return; }
        _selection?.Dispose();
        _selection = null;
        if (Selected != null) _items[Selected].Button.Background = Brushes.Transparent;
        Selected = null;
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
            _items[id].Body.IsVisible = owner != null && Selected == id;
        }
        FilterMenu();
        if (Selected == null || _unavailable.Contains(Selected)) SelectFallback();
        else LoadSelectedPage();
    }

    private void LoadSelectedPage()
    {
        if (_suspended || Selected == null || !_registered.TryGetValue(Selected, out var page) ||
            page.Content != null || !page.Closing.IsCompleted || (page.Source != null && page.Owner == null)) return;
        var content = page.Create();
        page.Content = content;
        page.Header.Content = content.Actions;
        page.Body.Content = content.Body;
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
