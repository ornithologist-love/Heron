using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using HeronAI.Sidebar;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Avalonia.Data;
using Avalonia.Layout;
using Heron.ClientControls.Chrome;
using Heron.ClientFramework.Shell;

namespace Heron.ClientHost;

/// <summary>The launcher's window: the framework shell with a neutral title and no product areas.</summary>
internal sealed class HostWindow : ShellWindow
{
    private readonly HostModel _model;
    private readonly ShellDiagnosticsManager _diagnostics;
    private readonly MenuCardItem _exitItem;
    private bool _isExiting;
    private ShellSettingsWindow? _settings;
    private readonly ShellSettingsNavigator _navigator = new();

    public HostWindow(HostModel model)
    {
        _model = model;
        _diagnostics = new ShellDiagnosticsManager(() => _isExiting);
        DataContext = model;
        Title = "Heron";
        Width = 1280;
        Height = 840;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        State = model.State;
        User = model.User;
        SidebarAction = model.SidebarAction;
        var sidebar = new WorkspaceSidebarView { DataContext = model.WorkspaceSidebar };
        sidebar.ConnectorsRequested += (_, _) => ShowSettings("plugins");
        SidebarContent = sidebar;
        var settings = new Button
        {
            Classes = { "user-chip" }, Width = 34, Height = 34, Padding = new Thickness(0),
            MinWidth = 0, MinHeight = 0, CornerRadius = new CornerRadius(17),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = new FluentIcon { Icon = FluentIcons.Common.Icon.Settings, IconSize = IconSize.Size16, FontSize = 16 }
        };
        AutomationProperties.SetName(settings, "设置");
        ToolTip.SetTip(settings, "设置");
        settings.Click += (_, _) => ShowSettings("general");
        UserChipAccessory = settings;
        Bind(NavigationItemsProperty, new Binding(nameof(HostModel.NavigationItems)));
        Bind(SelectedNavigationItemProperty, new Binding(nameof(HostModel.SelectedNavigationItem)) { Mode = BindingMode.TwoWay });
        Bind(MountedPagesProperty, new Binding(nameof(HostModel.MountedPages)));
        Bind(PageContentProperty, new Binding(nameof(HostModel.PageContent)));
        Bind(StatusesProperty, new Binding(nameof(HostModel.Statuses)));
        Bind(LeftStatusesProperty, new Binding(nameof(HostModel.LeftStatuses)));
        Bind(FooterContentProperty, new Binding(nameof(HostModel.Error)));
        NavigationReordered += model.SaveNavigationOrder;
        _exitItem = new MenuCardItem { Icon = FluentIcons.Common.Icon.ArrowExit, Text = "退出" };
        _exitItem.Click += (_, _) => Close();
        model.DiagnosticsChanged += RefreshUserMenu;
        RefreshUserMenu();
    }

    private void ShowSettings(string section)
    {
        if (_settings == null)
        {
            _navigator.Group(_model.AISettings.Title);
            foreach (var page in _model.AISettings.Pages)
                _navigator.AddPage(page.Id, page.Title, page.Create, selfScrolling: page.SelfScrolling);
            _settings = new ShellSettingsWindow("设置 · Heron", "设置", _navigator, () => _isExiting);
            _settings.PropertyChanged += (_, change) =>
            {
                if (change.Property != IsVisibleProperty) return;
                if (_settings.IsVisible) _navigator.ResumePages();
                else _ = _navigator.SuspendPagesAsync();
            };
        }
        _navigator.Select(section);
        if (!_settings.IsVisible) _settings.Show(this);
        _settings.Activate();
    }

    internal async Task CloseDiagnosticsAsync()
    {
        _isExiting = true;
        _settings?.CloseForExit();
        await _navigator.SuspendPagesAsync();
        await _diagnostics.CloseAndReleaseAllAsync();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _closed || Program.Options.Smoke || Program.Options.Capture != null) return;
        e.Cancel = true;
        if (!_isExiting) _ = FinishCloseAsync();
    }

    private bool _closed;
    private async Task FinishCloseAsync()
    {
        _isExiting = true;
        _model.DiagnosticsChanged -= RefreshUserMenu;
        await Task.Yield();
        try
        {
            await CloseDiagnosticsAsync();
            await _model.DisposeAsync();
        }
        finally
        {
            _closed = true;
            Close();
        }
    }

    private void RefreshUserMenu()
    {
        UserMenuItems.Clear();
        foreach (var (owner, window) in _model.DiagnosticsWindows)
        {
            var entryOwner = owner;
            var entrySource = window;
            var item = new MenuCardItem { Icon = FluentIcons.Common.Icon.Bug, Text = entrySource.Title };
            item.Click += (_, _) =>
            {
                CloseUserMenu();
                _diagnostics.OpenOrShow(entryOwner, entrySource, this);
            };
            UserMenuItems.Add(item);
        }
        UserMenuItems.Add(_exitItem);
    }
}
