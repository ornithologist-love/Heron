using Avalonia.Markup.Xaml.MarkupExtensions;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;

namespace HeronAI.Facade;

public sealed partial class AIQuotaFooter : StackPanel
{
    private readonly AIProductRuntime _runtime;
    private readonly Bitmap? _billingIcon, _brand;
    private readonly StackPanel _strip = new() { Orientation = Orientation.Horizontal };
    private readonly Border _frame = new() { Width = 392, BorderBrush = Divider,
        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14) };
    private readonly Popup _popup = new()
    {
        Placement = PlacementMode.Top, VerticalOffset = -8, IsLightDismissEnabled = true,
        WindowManagerAddShadowHint = true
    };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMinutes(5) };
    private CancellationTokenSource? _lifetime;
    private QuotaProvider[] _items = [];
    private string? _selected, _message;
    private bool _busy, _more, _remaining, _compact, _management;
    private sealed record Preferences(bool Remaining, bool Compact);
    private string PreferencesPath => System.IO.Path.Combine(_runtime.LocalRootDirectory, "quota-display.json");
    private void SavePreferences()
    {
        try
        {
            Directory.CreateDirectory(_runtime.LocalRootDirectory);
            File.WriteAllText(PreferencesPath, JsonSerializer.Serialize(new Preferences(_remaining, _compact)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _message = "无法保存显示偏好"; }
    }

    private static readonly Dictionary<string, Bitmap> Logos = new()
    {
        ["codex"] = Logo("codex"), ["cursor"] = Logo("cursor"), ["agy"] = Logo("antigravity")
    };

    public AIQuotaFooter(AIProductRuntime runtime, Func<Stream>? openBillingIcon = null, Func<Stream>? openBrand = null)
    {
        _runtime = runtime;
        try
        {
            if (File.Exists(PreferencesPath) && JsonSerializer.Deserialize<Preferences>(File.ReadAllText(PreferencesPath)) is { } prefs)
                (_remaining, _compact) = (prefs.Remaining, prefs.Compact);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        _billingIcon = Load(openBillingIcon);
        _brand = Load(openBrand);
        ActualThemeVariantChanged += (_, _) =>
        {
            RenderStrip();
            if (_popup.IsOpen) RenderPopup();
        };
        VerticalAlignment = VerticalAlignment.Center;
        _popup.PlacementTarget = this;
        _popup.Child = _frame;
        _popup.Closed += (_, _) => { _frame.Child = null; _selected = _message = null; _more = _management = false; };
        _popup.KeyDown += (_, e) => { if (e.Key == Key.Escape) _popup.Close(); };
        Children.Add(_strip);
        Children.Add(_popup);
        _timer.Tick += (_, _) => { if (!_popup.IsOpen && runtime.IsRunning) _ = LoadAsync(); };
        AttachedToVisualTree += (_, _) =>
        {
            _lifetime = new();
            _timer.Start();
            _ = LoadAsync();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _timer.Stop();
            _popup.Close();
            _lifetime?.Cancel();
            _lifetime?.Dispose();
            _lifetime = null;
            _busy = false;
        };
    }

    private void Open()
    {
        if (_popup.IsOpen) return;
        RenderPopup();
        _popup.Open();
        _ = LoadAsync();
    }

    private async Task LoadAsync(bool refresh = false, string? provider = null, string? action = null, string? value = null)
    {
        if (_busy || _lifetime == null) return;
        var token = _lifetime.Token;
        _busy = true;
        _message = null;
        if (_popup.IsOpen && (refresh || action != null)) RenderPopup();
        try
        {
            var data = await _runtime.ReadQuotaAsync(token, !refresh && provider == null, refresh, provider, action, value);
            if (data.Refreshing)
            {
                if (!token.IsCancellationRequested && _items.Length == 0 && data.Providers is { Length: > 0 } cached)
                {
                    _items = cached;
                    RenderStrip();
                    if (_popup.IsOpen) RenderPopup();
                }
                data = await _runtime.ReadQuotaAsync(token);
            }
            if (token.IsCancellationRequested) return;
            if (data.Providers != null) _items = data.Providers;
            else if ((data.Snapshot ?? data.Provider) is { } item)
            {
                _items = _items.Select(p => p.Id == item.Id ? item : p).ToArray();
                if (_selected == item.Id && action != null) _message = action == "clear" ? "已清除配置" : "已保存并刷新";
            }
            RenderStrip();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (token.IsCancellationRequested) return;
            _runtime.Logger.LogDebug("Quota request failed: {ErrorType}", error.GetType().Name);
            _message = error is HttpRequestException { StatusCode: System.Net.HttpStatusCode.BadRequest }
                ? "请输入有效的个人访问令牌。" : "无法读取本机额度，请稍后刷新。";
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                _busy = false;
                if (_popup.IsOpen) RenderPopup();
            }
        }
    }

    private static Bitmap? Load(Func<Stream>? open)
    {
        if (open == null) return null;
        using var stream = open();
        return new Bitmap(stream);
    }

    private static Bitmap Logo(string name)
    {
        using var stream = typeof(AIQuotaFooter).Assembly.GetManifestResourceStream($"Quota.{name}.png")!;
        return new Bitmap(stream);
    }

    private static readonly Bitmap DeepSeek = Logo("deepseek");
    public static Stream OpenCodeBuddyIcon() => typeof(AIQuotaFooter).Assembly.GetManifestResourceStream("Quota.codebuddy.ico")!;
    private static readonly Lazy<Bitmap?> CodeBuddy = new(() => Load(OpenCodeBuddyIcon));
    internal static Control DeepSeekMark() => Mark(DeepSeek);

    private static Control Mark(Bitmap bitmap, IBrush? ink = null, double size = double.NaN)
    {
        var mask = new Border { Width = size, Height = size,
            OpacityMask = new ImageBrush(bitmap) { Stretch = Stretch.Uniform } };
        if (ink != null) mask.Background = ink;
        else mask.Bind(Border.BackgroundProperty, new DynamicResourceExtension("TextSecondaryBrush"));
        return mask;
    }

    public Control? ProviderIcon(string? id) => KnownProviderIcon(id);

    public static Control? KnownProviderIcon(string? id) => id switch
    {
        "codebuddy" => new Image { Source = CodeBuddy.Value },
        // The sidebar's centered content slot does not stretch a childless mask.
        "codex" or "codex-native" => Mark(Logos["codex"], size: 16),
        "cursor" or "acp-cursor" => Mark(Logos["cursor"], size: 16),
        "agy" or "acp-agy" or "antigravity" => Mark(Logos["agy"], Brushes.DodgerBlue, size: 16),
        _ => null
    };

    public static Control? SessionProviderIcon(string? id) => id switch
    {
        "deepseek" or "deepseek-account" or "account" => new Border
        {
            Width = 16, Height = 16, CornerRadius = new CornerRadius(8), Background = new SolidColorBrush(Color.Parse("#4D6BFE")),
            Child = Mark(DeepSeek, Brushes.White, size: 16),
        },
        _ => KnownProviderIcon(id),
    };

    private Control Icon(QuotaProvider item, int size)
    {
        Control icon;
        if (Logos.TryGetValue(item.Id, out var bitmap))
        {
            icon = Mark(bitmap, item.Id == "agy" ? Brushes.DodgerBlue : Ink);
        }
        else icon = new Image { Source = item.Billing ? _billingIcon : _brand };
        icon.Width = icon.Height = size;
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        return icon;
    }

    private static IBrush Health(double? used) => new SolidColorBrush(Color.Parse(used switch
    {
        null => "#64748b", <= 50 => "#22c55e", <= 80 => "#eab308", <= 90 => "#f97316", _ => "#ef4444"
    }));

    private static string Reset(DateTimeOffset? reset)
    {
        if (reset == null || reset <= DateTimeOffset.Now) return "";
        var left = reset.Value - DateTimeOffset.Now;
        return left.Days > 0 ? $"{left.Days}天{left.Hours}小时后重置"
            : left.Hours > 0 ? $"{left.Hours}小时{left.Minutes}分后重置" : $"{left.Minutes}分钟后重置";
    }

    private void RenderStrip()
    {
        ApplyStyles(_strip.Styles);
        _strip.Children.Clear();
        foreach (var item in _items)
        {
            if (item.Peak is not { Percent: double used } metric || (!item.Billing && !Logos.ContainsKey(item.Id))) continue;
            if (_strip.Children.Count == 0) _strip.Children.Add(Label("已用", 11));
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            if (item.Billing) row.Children.Add(Label(metric.Display(), 11));
            var ring = new Panel { Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Center };
            ring.Children.Add(new Ellipse { Stroke = Brushes.Gray, StrokeThickness = 2, Opacity = .38 });
            if (used > 0) ring.Children.Add(new Arc { StartAngle = -90, SweepAngle = Math.Min(359.99, used * 3.6),
                Stroke = Health(used), StrokeThickness = 2 });
            ring.Children.Add(Icon(item, 12));
            row.Children.Add(ring);
            row.Children.Add(Label($"{Math.Round(used, MidpointRounding.AwayFromZero)}%", 11));
            var button = Clickable(row, Open);
            button.Padding = new Thickness(5, 1);
            button.Height = 26;
            ToolTip.SetTip(button, item.Name + "\n" + string.Join("\n", item.Metrics!.Select(m =>
                $"{m.Label}  {m.Display()}  {Reset(m.ResetsAt ?? item.ResetsAt)}")));
            _strip.Children.Add(button);
        }
    }
}
