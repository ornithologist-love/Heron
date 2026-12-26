using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Metadata;
using Heron.ClientControls.Chrome;

namespace Heron.ClientFramework.Shell;

/// <summary>
/// Secondary desktop window. Body is the default XAML content. The shell owns the
/// frame so changing the body, caption or an optional overlay never replaces it.
/// </summary>
public class ShellToolWindow : ShellWindowBase
{
    public static readonly StyledProperty<string?> HeaderTitleProperty =
        AvaloniaProperty.Register<ShellToolWindow, string?>(nameof(HeaderTitle));
    public static readonly StyledProperty<IImage?> TitleIconProperty =
        AvaloniaProperty.Register<ShellToolWindow, IImage?>(nameof(TitleIcon));
    public static readonly StyledProperty<object?> BodyProperty =
        AvaloniaProperty.Register<ShellToolWindow, object?>(nameof(Body));
    public static readonly StyledProperty<Control?> OverlayContentProperty =
        AvaloniaProperty.Register<ShellToolWindow, Control?>(nameof(OverlayContent));

    private readonly ShellTitleBar? _header;
    private readonly ContentControl _bodyHost = new();
    private readonly Func<bool>? _isExiting;
    private Grid? _frame;

    public ShellToolWindow() : this(ShellWindowChrome.Current) { }

    /// <summary>Retain the tool and its content while the owner is running.</summary>
    protected ShellToolWindow(Func<bool> isExiting) : this(ShellWindowChrome.Current) => _isExiting = isExiting;

    internal ShellToolWindow(ShellWindowChrome chrome, bool detached = false)
    {
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        if (!detached)
        {
            ShowInTaskbar = false;
            Icon = ShellBranding.WindowIcon;
            this.Bind(BackgroundProperty, new DynamicResourceExtension("BgAppBrush"));
        }
        chrome.ConfigureWindow(this);
        if (!chrome.UseNativeTitleBar)
        {
            TitleIcon = ShellBranding.TitleIcon;
            _header = new ShellTitleBar(this, chrome);
            _frame = new Grid { RowDefinitions = RowDefinitions.Parse("Auto,*") };
            _frame.Bind(Layoutable.MarginProperty, this.GetObservable(OffScreenMarginProperty));
            _frame.Children.Add(_header);
            Grid.SetRow(_bodyHost, 1);
            _frame.Children.Add(_bodyHost);
            Content = _frame;
        }
        else Content = _bodyHost;
    }

    /// <summary>Override the caption without changing the native title. Null follows Title.</summary>
    public string? HeaderTitle { get => GetValue(HeaderTitleProperty); set => SetValue(HeaderTitleProperty, value); }
    public IImage? TitleIcon { get => GetValue(TitleIconProperty); set => SetValue(TitleIconProperty, value); }

    [Content]
    public object? Body { get => GetValue(BodyProperty); set => SetValue(BodyProperty, value); }

    /// <summary>Optional layer over the entire client area, including the custom caption.</summary>
    public Control? OverlayContent { get => GetValue(OverlayContentProperty); set => SetValue(OverlayContentProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TitleProperty || change.Property == HeaderTitleProperty || change.Property == TitleIconProperty)
            _header?.Update(this);
        else if (change.Property == BodyProperty)
            _bodyHost.Content = Body;
        else if (change.Property == OverlayContentProperty)
        {
            if (change.OldValue is Control previous) _frame?.Children.Remove(previous);
            if (OverlayContent is not { } overlay) return;
            if (_frame == null)
            {
                // A native window needs no extra layout until a host supplies an overlay.
                Content = null;
                _frame = new Grid { Children = { _bodyHost } };
                Content = _frame;
            }
            Grid.SetRowSpan(overlay, _header == null ? 1 : 2);
            _frame.Children.Add(overlay);
        }
    }

    private bool _closingForExit;

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_closingForExit && _isExiting?.Invoke() == false)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    public virtual void CloseForExit()
    {
        _closingForExit = true;
        Close();
    }

    protected void ReleaseContent()
    {
        OverlayContent = null;
        Body = null;
        Content = null;
    }
}
