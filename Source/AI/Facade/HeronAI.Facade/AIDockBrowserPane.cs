using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using FluentIcons.Common;
using Heron.ClientControls.Tabs;
using Microsoft.Web.WebView2.Core;

namespace HeronAI.Facade;

[SupportedOSPlatform("windows")]
internal sealed class AIDockBrowserPane : Grid
{
    private readonly Button _back = WorkspaceHeaderTab.Tool(Icon.ArrowLeft, "后退");
    private readonly Button _forward = WorkspaceHeaderTab.Tool(Icon.ArrowRight, "前进");
    private readonly Button _reload = WorkspaceHeaderTab.Tool(Icon.ArrowClockwise, "刷新");
    private readonly Button _stop = WorkspaceHeaderTab.Tool(Icon.Dismiss, "停止加载");
    private readonly TextBox _address = new()
    {
        PlaceholderText = "输入网址", MinWidth = 0, MinHeight = 28, FontSize = 13,
        Padding = new Thickness(9, 4), VerticalContentAlignment = VerticalAlignment.Center,
    };
    private readonly TextBlock _error = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        IsVisible = false,
    };
    private string _location;
    internal AINativeBrowserTab Browser { get; }

    internal AIDockBrowserPane(Uri initial, Func<Task<CoreWebView2Environment>> environment, Action close)
    {
        _location = initial.AbsoluteUri;
        Browser = new AINativeBrowserTab(environment, AIDockTabFactory.TryGuestUri, Update, close, dockHosted: true)
        {
            Focusable = true,
        };
        RowDefinitions = new RowDefinitions("Auto,*");
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center,
            Children = { _back, _forward, _reload, _stop },
        };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
        row.Children.Add(actions);
        SetColumn(_address, 1);
        row.Children.Add(_address);
        var toolbar = new Border
        {
            Child = row, Padding = new Thickness(8, 4), BorderThickness = new Thickness(0, 0, 0, 1),
        };
        toolbar.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BgSurfaceSubtleBrush"));
        toolbar.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("BorderDefaultBrush"));
        Children.Add(toolbar);
        SetRow(_error, 1);
        SetRow(Browser, 1);
        Children.Add(_error);
        Children.Add(Browser);

        _back.Click += (_, _) => Browser.Command("goBack");
        _forward.Click += (_, _) => Browser.Command("goForward");
        _reload.Click += (_, _) => Browser.Command("reload");
        _stop.Click += (_, _) => Browser.Command("stop");
        AutomationProperties.SetName(_address, "网址");
        _address.GotFocus += (_, _) => _address.SelectAll();
        _address.LostFocus += (_, _) => ShowLocation();
        _address.KeyDown += OnAddressKeyDown;
        ShowLocation();
        Browser.Navigate(initial);
    }

    private void ShowLocation()
    {
        _address.Text = _location;
        _address.CaretIndex = 0;
        DataValidationErrors.ClearErrors(_address);
    }

    private void OnAddressKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape)) return;
        e.Handled = true;
        if (e.Key == Key.Escape)
        {
            ShowLocation();
            return;
        }
        var input = _address.Text?.Trim() ?? "";
        if (!input.Contains("://")) input = "https://" + input;
        if (!AIDockTabFactory.TryGuestUri(input, out var uri) || uri == null)
        {
            DataValidationErrors.SetErrors(_address, new[] { "请输入有效的 HTTP 或 HTTPS 网址" });
            return;
        }
        _location = uri.AbsoluteUri;
        ShowLocation();
        Browser.Navigate(uri);
        Browser.Focus();
    }

    private void Update(string url, string title, bool loading, bool back, bool forward, AINativeBrowserTab.LoadError? error)
    {
        _back.IsEnabled = back;
        _forward.IsEnabled = forward;
        _reload.IsVisible = !loading;
        _stop.IsVisible = loading;
        _error.IsVisible = error != null;
        _error.Text = error == null ? null : $"网页加载失败（{error.Description}）";
        if (url.Length == 0 || url == _location) return;
        _location = url;
        if (!_address.IsFocused) ShowLocation();
    }
}
