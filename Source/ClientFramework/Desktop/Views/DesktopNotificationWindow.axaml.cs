using Avalonia.Controls;
using Heron.ClientControls.Notifications;

namespace Heron.ClientFramework.Infrastructure;

public partial class DesktopNotificationWindow : Window
{
    private readonly bool _isAutomationTest = Array.Exists(
        Environment.GetCommandLineArgs(),
        argument => argument == "--test-download-notification-stack");
    private readonly ToastManager _toastManager = new();
    private readonly Action? _bodyAction;
    private ToastNotification? _notification;
    private bool _closing;

    public DesktopNotificationWindow()
    {
        InitializeComponent();
        InitializeComponentState();
        _toastManager.ToastDismissed += OnToastDismissed;
    }

    private void InitializeComponentState()
    {
        Title = ClientHostProfile.DisplayName + "通知";
        ShowInTaskbar = _isAutomationTest;
        Toasts.Manager = _toastManager;
    }

    public DesktopNotificationWindow(
        string title,
        string message,
        DesktopNotificationKind kind,
        Action? bodyAction = null) : this()
    {
        _bodyAction = bodyAction;
        // Measure the card in the first layout pass, before the native window is shown.
        _notification = _toastManager.Show(new ToastOptions
        {
            Title = title,
            Message = message,
            Kind = MapKind(kind),
            Duration = ToastTiming.RecommendedDuration(title, message),
            PauseOnPointerOver = true,
            ShowCloseButton = true,
            DismissOnBodyClick = bodyAction != null,
            BodyAction = _ => InvokeBodyAction()
        });
    }

    public event EventHandler? ActivateRequested;

    public void CloseAnimated()
    {
        if (_closing)
            return;
        if (_notification is null || !_toastManager.Dismiss(_notification))
            CloseImmediately();
    }

    public void CloseImmediately()
    {
        _closing = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _toastManager.ToastDismissed -= OnToastDismissed;
        base.OnClosed(e);
    }

    private void InvokeBodyAction()
    {
        if (_bodyAction != null)
        {
            try
            {
                _bodyAction();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine($"Desktop notification action failed: {ex}");
            }

            return;
        }

        ActivateRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnToastDismissed(object? sender, ToastDismissedEventArgs e)
    {
        if (_notification?.Id != e.Notification.Id || _closing)
            return;

        CloseImmediately();
    }

    private static ToastKind MapKind(DesktopNotificationKind kind) => kind switch
    {
        DesktopNotificationKind.Information => ToastKind.Information,
        DesktopNotificationKind.Warning => ToastKind.Warning,
        DesktopNotificationKind.Error => ToastKind.Error,
        _ => ToastKind.Success
    };
}
