using System;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using global::Avalonia.Controls;
using global::Avalonia.Input;
using global::Avalonia.Interactivity;
using global::Avalonia.Platform.Storage;
using global::Avalonia.Threading;
using global::Avalonia.VisualTree;
using Heron.ClientControls.Layout;
using Heron.Pregel.Avalonia.ViewModels;

namespace Heron.Pregel.Avalonia.Views;

public partial class AutomationPageView : UserControl
{
    private AutomationPageViewModel? _viewModel;
    private AutomationPagePanel? _settingsPanel;
    private bool _compactLayout;
    private bool _initialized;
    private string? _parameterTaskId;
    public bool CanReleaseView =>
#if DEBUG
        Content is AutomationPageView page ? page.CanReleaseView :
#endif
        !GlobalSettingsDialog.IsOpen && !HistoryDialog.IsOpen &&
        _viewModel is not ({ HasUnsavedChanges: true } or { IsScriptBusy: true });

    public AutomationPageView() : this(watch: true) { }

    private AutomationPageView(bool watch)
    {
#if DEBUG
        if (watch && System.Reflection.Metadata.MetadataUpdater.IsSupported && !Design.IsDesignMode)
        {
            // The host owns the outer view, its activity binding and its data context.
            Content = new AutomationPageView(watch: false);
            Heron.ClientControls.ViewHotReload.ObserveAssembly(this, RefreshPage, typeof(AutomationPageView).Assembly);
            return;
        }
#endif
        InitializeComponent();
        _initialized = true;
        ActualThemeVariantChanged += (_, _) => _viewModel?.RefreshTheme();
        DetachedFromVisualTree += (_, _) => ResetTaskDrag("view-detached");
        AddHandler(KeyDownEvent, OnPageKeyDown, RoutingStrategies.Tunnel);
        InitializeComponentState();
    }

    private void InitializeComponentState()
    {
        if (!_initialized) return;
        InitializeTaskReorder();
        RunDetailArea.PropertyChanged += (_, e) =>
        {
            if (e.Property == BoundsProperty)
                UpdateRunLogHeight();
        };
        // The container width of ResponsivePage determines the layout of the task list and history.
        PageRoot.PropertyChanged += (_, e) =>
        {
            if (e.Property == ResponsivePage.SizeModeProperty || e.Property == BoundsProperty)
                UpdateNarrowLayout();
        };
        if (_viewModel != null)
        {
            _compactLayout = false;
            ResetTaskDrag();
            UpdateNarrowLayout();
            UpdateModalState();
        }
    }

#if DEBUG
    private void RefreshPage()
    {
        if (Content is not AutomationPageView current) return;

        // Host-provided panels can own an unsaved edit or be mounted only once.
        var modal = current.GetVisualDescendants().OfType<Heron.ClientControls.Dialogs.ModalDialog>()
            .FirstOrDefault(dialog => dialog.IsOpen);
        if (modal != null)
        {
            modal.Closed -= RefreshAfterDialog;
            modal.Closed += RefreshAfterDialog;
            return;
        }

        var offset = current.SettingsScroll?.Offset;
        var next = new AutomationPageView(watch: false);
        Content = next;
        // Disconnect the outgoing view's model event handlers without disposing the shared model.
        current.DataContext = null;
        if (offset is { } position)
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(Content, next) && next.SettingsScroll is { } scroll)
                    scroll.Offset = position;
            }, DispatcherPriority.Background);
    }

    private void RefreshAfterDialog(object? sender, EventArgs e)
    {
        if (sender is Heron.ClientControls.Dialogs.ModalDialog dialog)
            dialog.Closed -= RefreshAfterDialog;
        Dispatcher.UIThread.Post(() =>
        {
            if (!this.IsAttachedToVisualTree()) return;
            try { RefreshPage(); }
            catch (Exception error) { Console.Error.WriteLine($"Deferred automation view refresh failed: {error}"); }
        }, DispatcherPriority.Background);
    }
#endif

    protected override void OnDataContextChanged(EventArgs e)
    {
        if (!_initialized) { base.OnDataContextChanged(e); return; }
        ResetTaskDrag();
        if (_viewModel != null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.ReviewFocusRequested -= OnReviewFocusRequested;
        }
        _viewModel = DataContext as AutomationPageViewModel;
        if (_viewModel != null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.ReviewFocusRequested += OnReviewFocusRequested;
        }
        base.OnDataContextChanged(e);
        _viewModel?.RefreshTheme();
        UpdateNarrowLayout();
        UpdateModalState();
    }

    private void UpdateNarrowLayout()
    {
        if (Bounds.Width <= 0) return;
        var mode = PageRoot.SizeMode;
        var compact = mode == LayoutSizeMode.Compact;
        var wide = mode == LayoutSizeMode.Wide;
        var historyWidth = wide ? 210 : 188;
        RunGrid.ColumnDefinitions[0].Width = new GridLength(!compact && _viewModel?.IsRunsTab == true ? historyWidth : 0);
        RunHistoryPanel.IsVisible = _viewModel?.IsRunsTab == true;
        TaskCard.Width = compact ? Math.Clamp(Bounds.Width - 32, 0, 340) : double.NaN;
        CompactHistoryPopup.Width = Math.Min(300, Math.Max(220, Bounds.Width - 32));
        CompactHistoryPopup.Height = Math.Max(160, Math.Min(520, Bounds.Height - 64));
        if (!compact) PageLayout.ColumnDefinitions[0].Width = new GridLength(wide ? 300 : 264);
        if (compact == _compactLayout) return;
        _compactLayout = compact;
        CompactTasksOpen = CompactHistoryPopup.IsOpen = false;
        Grid.SetColumn(TaskCard, compact ? 2 : 0);
        TaskCard.Classes.Set("drawer", compact);
        if (compact)
        {
            RunGrid.Children.Remove(RunHistoryPanel);
            CompactHistoryPopup.Child = RunHistoryPanel;
        }
        else
        {
            CompactHistoryPopup.Child = null;
            RunGrid.Children.Add(RunHistoryPanel);
        }
        PageLayout.ColumnDefinitions[0].Width = new GridLength(compact ? 0 : (wide ? 300 : 264));
        PageLayout.ColumnDefinitions[1].Width = new GridLength(compact ? 0 : 1);
        PageLayout.Margin = new Thickness(0);
        RunHistoryPanel.BorderThickness = compact ? new Thickness(1) : new Thickness(0, 0, 1, 0);
        RunHistoryPanel.CornerRadius = new CornerRadius(compact ? 8 : 0);
        CompactNavigation.IsVisible = compact;
        Grid.SetColumn(TaskHeaderActions, compact ? 0 : 2);
        Grid.SetRow(TaskHeaderActions, compact ? 2 : 0);
        Grid.SetRowSpan(TaskHeaderActions, compact ? 1 : 2);
        Grid.SetColumnSpan(TaskHeaderActions, compact ? 3 : 1);
        TaskHeaderActions.Margin = new Thickness(0, compact ? 12 : 0, 0, 0);
        Grid.SetColumnSpan(TaskHeaderIdentity, compact ? 2 : 1);
    }

    private bool CompactTasksOpen
    {
        get => TaskDismissArea.IsVisible;
        set
        {
            TaskDismissArea.IsVisible = value;
            TaskCard.Classes.Set("open", value);
            TaskCard.IsEnabled = TaskCard.IsHitTestVisible = !_compactLayout || value;
        }
    }

    private void DismissCompactTasks(object? sender, PointerPressedEventArgs e)
    {
        CompactTasksOpen = false;
        e.Handled = true;
    }

    private void OpenCompactTasks(object? sender, RoutedEventArgs e)
    {
        CompactHistoryPopup.IsOpen = false;
        CompactTasksOpen = !CompactTasksOpen;
    }

    private void OpenCompactHistory(object? sender, RoutedEventArgs e)
    {
        _viewModel?.ViewHistoryCommand.Execute(null);
        CompactTasksOpen = false;
        CompactHistoryPopup.IsOpen = !CompactHistoryPopup.IsOpen;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AutomationPageViewModel.PageTabIndex)) UpdateNarrowLayout();
        if (e.PropertyName == nameof(AutomationPageViewModel.SelectedParameterSection))
            Dispatcher.UIThread.Post(FocusParameterSection, DispatcherPriority.Loaded);
        if (e.PropertyName == nameof(AutomationPageViewModel.SelectedTask)
            && _parameterTaskId != _viewModel?.SelectedTask?.Id)
        {
            _parameterTaskId = _viewModel?.SelectedTask?.Id;
            if (SettingsScroll is { } scroll) scroll.Offset = default;
        }
        if (e.PropertyName is nameof(AutomationPageViewModel.IsTemplateMenuOpen) or nameof(AutomationPageViewModel.ShowScriptBrowser))
        {
            UpdateModalState();
            if (_viewModel is not { IsTemplateMenuOpen: true } and not { ShowScriptBrowser: true })
                RestoreTaskActionFocus(e.PropertyName == nameof(AutomationPageViewModel.IsTemplateMenuOpen)
                    ? NewTaskButton : ScriptBrowserButton);
        }
        if (e.PropertyName == nameof(AutomationPageViewModel.SelectedTask))
            CompactTasksOpen = CompactHistoryPopup.IsOpen = false;
        else if (e.PropertyName == nameof(AutomationPageViewModel.SelectedRun))
            CompactHistoryPopup.IsOpen = false;
        if (e.PropertyName != nameof(AutomationPageViewModel.SettingsFocusGroup)
            || _viewModel?.SettingsFocusGroup is not { } group) return;
        // Wait for the expand animation to start and layout to finish before scrolling. Otherwise, the target position still reflects the collapsed state.
        DispatcherTimer.RunOnce(() => FocusSettingsGroup(group), TimeSpan.FromMilliseconds(200));
    }

    private void ParameterNavigation_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initialized) Dispatcher.UIThread.Post(FocusParameterSection, DispatcherPriority.Loaded);
    }

    private void FocusParameterSection()
    {
        if (!_initialized || _viewModel?.SelectedParameterSection is not { } item) return;
        Control? target = item.Key switch
        {
            AutomationPageViewModel.GroupSchedule => GroupSchedule,
            AutomationPageViewModel.GroupTask => GroupTask,
            "behavior" => GroupBehavior,
            "notification" => GroupNotification,
            _ => ParameterGroups?.GetVisualDescendants().OfType<Border>().FirstOrDefault(border =>
                border.Classes.Contains("parameterSection") && border.DataContext is AutomationParameterGroupViewModel group
                && item.Key == "parameter:" + group.Title)
        };
        if (SettingsScroll is not { } scroll || ParameterContent is not { } content
            || target?.TranslatePoint(default, content) is not { } point) return;
        scroll.Offset = new Vector(0, Math.Clamp(point.Y, 0,
            Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height)));
    }

    private void OnReviewFocusRequested(object? sender, EventArgs e)
    {
        // The main graph becomes visible again only after the subgraph closes. Wait for layout to finish before scrolling.
        DispatcherTimer.RunOnce(() => ReviewPanel?.BringIntoView(), TimeSpan.FromMilliseconds(100));
    }

    private void FocusSettingsGroup(string group)
    {
        var target = group switch
        {
            AutomationPageViewModel.GroupTask => GroupTask,
            AutomationPageViewModel.GroupSchedule => GroupSchedule,
            _ => GroupOptions
        };
        if (_viewModel != null) _viewModel.SettingsFocusGroup = null;
        if (target == null) return;
        target.BringIntoView();
        target.Classes.Add("focused");
        DispatcherTimer.RunOnce(() => target.Classes.Remove("focused"), TimeSpan.FromMilliseconds(900));
    }

    private void OnPageKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        // Embedded dialogs handle Esc themselves so shortcuts on the underlying task page do not fire.
        if (HistoryDialog.IsOpen || GlobalSettingsDialog.IsOpen || _viewModel is { IsTemplateMenuOpen: true } or { ShowScriptBrowser: true }) return;
        if (CompactTasksOpen || CompactHistoryPopup.IsOpen)
        {
            CompactTasksOpen = CompactHistoryPopup.IsOpen = false;
            CompactTaskButton.Focus();
            e.Handled = true;
            return;
        }
        if (RunLogs is { IsKeyboardFocusWithin: true } logs && logs.ClearSearch())
        {
            e.Handled = true;
            return;
        }
        if (_viewModel is { IsRunReportExpanded: true, ShowRunLogs: true })
        {
            _viewModel.CloseLogsCommand.Execute(null);
            e.Handled = true;
            return;
        }
    }

    private void NewTaskButton_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not AutomationPageViewModel vm) return;
        vm.IsTemplateMenuOpen = !vm.IsTemplateMenuOpen;
    }

    private void UpdateModalState()
    {
        var hasModal = HistoryDialog.IsOpen || GlobalSettingsDialog.IsOpen || _viewModel is { IsTemplateMenuOpen: true } or { ShowScriptBrowser: true };
        if (hasModal) CompactTasksOpen = CompactHistoryPopup.IsOpen = false;
        PageLayout.IsEnabled = !hasModal;
    }

    private void RestoreTaskActionFocus(Control button)
    {
        if (_compactLayout) CompactTaskButton.Focus();
        else button.Focus();
    }

    private void TemplatePicker_KeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel is not { } vm) return;
        if (e.Key == Key.Enter && vm.SelectedTemplate is { } template)
        {
            vm.NewTaskCommand.Execute(template);
            e.Handled = true;
        }
        else if (e.Key == Key.Down && ReferenceEquals(sender, TemplateSearchBox))
        {
            TemplateList.Focus();
            e.Handled = true;
        }
    }

    private void TemplateList_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Control { DataContext: AutomationTemplateOption template } && _viewModel is { } vm)
            vm.NewTaskCommand.Execute(template);
    }

    private void TaskList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_viewModel is not { IsUpdatingTaskList: false } vm) return;
        if (e.AddedItems.OfType<AutomationTaskItemViewModel>().FirstOrDefault() is { } task)
            vm.SelectedTask = task;
    }

    private async void ExpandParameterPreview_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: AutomationEditorViewModel editor }
            || TopLevel.GetTopLevel(this) is not Window owner) return;
        await new AutomationParameterPreviewWindow { DataContext = editor }.ShowDialog(owner);
    }

    private void History_Click(object? sender, RoutedEventArgs e)
    {
        if (HistoryDialog.IsOpen || _viewModel?.Extensions.CreateHistoryPanel is not { } create) return;
        CompactTasksOpen = CompactHistoryPopup.IsOpen = false;
        HistoryDialog.Content = create();
        HistoryDialog.IsOpen = true;
        UpdateModalState();
    }

    private void History_Closed(object? sender, EventArgs e)
    {
        HistoryDialog.Content = null;
        UpdateModalState();
        RestoreTaskActionFocus(HistoryButton);
    }

    private void GlobalSettings_Click(object? sender, RoutedEventArgs e)
    {
        if (GlobalSettingsDialog.IsOpen || _viewModel?.Extensions.CreateSettingsPanel is not { } create) return;
        CompactTasksOpen = CompactHistoryPopup.IsOpen = false;
        var settings = _settingsPanel = create();
        settings.CloseRequested += CloseGlobalSettings;
        GlobalSettingsDialog.Content = settings.Content;
        GlobalSettingsDialog.InitialFocus = settings.InitialFocus;
        GlobalSettingsDialog.IsOpen = true;
        UpdateModalState();
    }

    private void CloseGlobalSettings(bool saved)
    {
        if (saved) _viewModel?.RefreshGlobalSettings();
        GlobalSettingsDialog.Close();
    }

    private void GlobalSettingsDialog_Closed(object? sender, EventArgs e)
    {
        if (_settingsPanel is { } settings) settings.CloseRequested -= CloseGlobalSettings;
        _settingsPanel = null;
        GlobalSettingsDialog.Content = null;
        GlobalSettingsDialog.InitialFocus = null;
        UpdateModalState();
        RestoreTaskActionFocus(GlobalSettingsButton);
    }

    private async void BrowseFolder_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not AutomationFieldViewModel field
            || TopLevel.GetTopLevel(this) is not { } topLevel) return;
        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = field.Label,
            AllowMultiple = false
        });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path) field.Value = path;
    }
}
