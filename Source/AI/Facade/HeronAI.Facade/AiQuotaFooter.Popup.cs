using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace HeronAI.Facade;

public sealed partial class AiQuotaFooter
{
    private static readonly IBrush Tint = new SolidColorBrush(Color.Parse("#237F7F7F"));
    private static readonly IBrush Divider = new SolidColorBrush(Color.Parse("#427F7F7F"));
    private bool Dark => ActualThemeVariant == ThemeVariant.Dark;
    private IBrush Ink => Dark ? Brushes.WhiteSmoke : Brushes.Black;
    private TextBlock Label(string text, double size = 13, bool bold = false) => new()
    {
        Text = text, Foreground = Ink, FontSize = size, FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
    };

    private static Button Clickable(Control content, Action? click = null)
    {
        var b = new Button
        {
            Content = content, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 3), MinHeight = 0, MinWidth = 0, CornerRadius = new CornerRadius(5),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center, Cursor = new Cursor(StandardCursorType.Hand)
        };
        b.Classes.Add("buttonQuiet");
        if (click != null) b.Click += (_, _) => click();
        return b;
    }

    private static Grid Line(string columns, params Control[] parts)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(columns), ColumnSpacing = 6 };
        for (var i = 0; i < parts.Length; i++)
        {
            Grid.SetColumn(parts[i], i);
            grid.Children.Add(parts[i]);
        }
        return grid;
    }

    private TextBlock Note(string text, bool warning = false)
    {
        var note = Label(text, 12);
        note.TextWrapping = TextWrapping.Wrap;
        note.TextTrimming = TextTrimming.None;
        note.Opacity = .85;
        if (warning) note.Foreground = Brushes.OrangeRed;
        return note;
    }

    private void RenderPopup()
    {
        var surface = new SolidColorBrush(Color.Parse(Dark ? "#272625" : "#FAFAFA"));
        var page = new StackPanel { Spacing = 10, Margin = new Thickness(14, 12) };
        var selected = _items.FirstOrDefault(p => p.Id == _selected);
        var heading = selected == null
            ? (Control)Line("Auto,Auto", Label("使用量", 14, true), Label("· 所有渠道", 12))
            : Clickable(Label("‹  全部渠道", 13, true), () => { _selected = _message = null; RenderPopup(); });
        var refresh = Clickable(Label("↻", 16), () => _ = LoadAsync(true, selected?.Id));
        refresh.IsEnabled = !_busy;
        ToolTip.SetTip(refresh, selected == null ? "刷新所有渠道额度" : "刷新当前渠道");
        var body = new StackPanel();
        var mode = Label(_remaining ? "剩余 ⇅" : "已用 ⇅", 12);
        var toggle = Clickable(mode, () =>
        {
            _remaining = !_remaining;
            mode.Text = _remaining ? "剩余 ⇅" : "已用 ⇅";
            SavePreferences();
            RenderBody(body, selected);
        });
        page.Children.Add(Line("Auto,Auto,*,Auto", heading, refresh, new Border(), toggle));
        if (selected == null)
        {
            var detailed = Clickable(Label("详细", 12, true));
            var compact = Clickable(Label("精简", 12, true));
            detailed.Click += (_, _) => SelectDensity(false);
            compact.Click += (_, _) => SelectDensity(true);
            void SelectDensity(bool value)
            {
                if (_compact == value) return;
                _compact = value;
                detailed.Background = value ? Brushes.Transparent : surface;
                compact.Background = value ? surface : Brushes.Transparent;
                SavePreferences();
                RenderBody(body, null);
            }
            detailed.HorizontalContentAlignment = compact.HorizontalContentAlignment = HorizontalAlignment.Center;
            detailed.Height = compact.Height = 27;
            (_compact ? compact : detailed).Background = surface;
            page.Children.Add(new Border { Background = Tint, CornerRadius = new CornerRadius(7), Padding = new Thickness(4),
                Child = Line("*,*", detailed, compact) });
        }
        if (_message != null) page.Children.Add(Note(_message));
        RenderBody(body, selected);
        page.Children.Add(new ScrollViewer { Content = body, MaxHeight = selected == null ? 468 : 510,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        _frame.Background = surface;
        _frame.Child = page;
    }

    private void RenderBody(StackPanel body, QuotaProvider? selected)
    {
        body.Children.Clear();
        if (selected != null) Detail(body, selected);
        else
        {
            foreach (var item in _items.Where(p => p.Active)) ProviderRow(body, item);
            if (!_items.Any(p => p.Active))
                body.Children.Add(Note(_busy ? "正在读取各渠道额度…" : "当前暂无已接入的额度渠道。"));
            var inactive = _items.Where(p => !p.Active).ToArray();
            if (inactive.Length > 0)
            {
                body.Children.Add(Clickable(Label($"更多可接入渠道 ({inactive.Length})  {(_more ? "▴" : "▾")}", 12),
                    () => { _more = !_more; RenderPopup(); }));
                if (_more) foreach (var item in inactive) ProviderRow(body, item);
            }
        }
    }

    private Grid Heading(QuotaProvider item, bool detail)
    {
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        title.Children.Add(Icon(item, 17));
        title.Children.Add(Label(item.Name, 13, true));
        if (item.Plan is { Length: > 0 }) title.Children.Add(Label("· " + item.Plan, 11));
        var info = detail && item.UpdatedAt is long time
            ? $"更新于 {DateTimeOffset.FromUnixTimeMilliseconds(time).LocalDateTime:HH:mm}" : Reset(item.ResetsAt);
        var badge = Label(info, 11);
        badge.Opacity = .75;
        return Line("*,Auto", title, badge);
    }

    private void ProviderRow(Panel body, QuotaProvider item)
    {
        var row = new StackPanel { Spacing = 7 };
        row.Children.Add(Heading(item, false));
        if (item.State == "ready" && item.Metrics is { Length: > 0 } metrics)
        {
            var layout = new UniformGrid { Columns = !_compact && metrics.Length > 1 ? 2 : 1 };
            foreach (var m in _compact ? metrics.Take(1) : metrics)
                layout.Children.Add(Meter(m, _compact, _compact ? item.Summary : null));
            row.Children.Add(layout);
        }
        else if ((item.Summary ?? item.Note) is { } note) row.Children.Add(Note(note, item.State == "error"));
        if (item.Warning != null) row.Children.Add(Note(item.Warning, true));
        var button = Clickable(Line("*,Auto", row, Label("›", 17)), () =>
        {
            _selected = item.Id;
            _message = null;
            _management = false;
            RenderPopup();
        });
        button.Padding = new Thickness(2, 12);
        body.Children.Add(new Border { BorderBrush = Divider, BorderThickness = new Thickness(0, 1, 0, 0), Child = button });
    }

    private Control Meter(QuotaMetric m, bool compact = false, string? summary = null)
    {
        var used = m.Percent;
        var fill = used == null ? 0 : _remaining ? 100 - used.Value : used.Value;
        var bar = new Border { Background = Health(used), CornerRadius = new CornerRadius(3), HorizontalAlignment = HorizontalAlignment.Left };
        var track = new Border { Height = 6, Background = Tint, VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(3), Child = bar };
        track.SizeChanged += (_, e) => bar.Width = e.NewSize.Width * (fill > 0 ? Math.Max(3, fill) : 0) / 100;
        var number = Label(summary ?? m.Display(_remaining), 11, true);
        var label = Label(m.Label, 11);
        label.MaxWidth = 65;
        ToolTip.SetTip(label, m.Label);
        var line = compact ? Line("*,Auto", track, number) : Line("Auto,*,Auto", label, track, number);
        line.Margin = new Thickness(3, 2);
        return line;
    }

    private void Detail(StackPanel body, QuotaProvider item)
    {
        body.Spacing = 10;
        body.Children.Add(Heading(item, true));
        foreach (var metric in item.Metrics ?? [])
        {
            var row = new StackPanel { Spacing = 5 };
            row.Children.Add(Line("*,Auto", Label(metric.Label, 12, true), Label(Reset(metric.ResetsAt ?? item.ResetsAt), 11)));
            row.Children.Add(Meter(metric, true));
            body.Children.Add(new Border { Background = Tint, CornerRadius = new CornerRadius(8), Padding = new Thickness(10), Child = row });
        }
        if (item.Warning != null) body.Children.Add(Note(item.Warning, true));
        if (item.Note != null) body.Children.Add(Note(item.Note, item.State == "error"));
        if (item.Config is not { } config) return;
        if (item.Id == "agy" && !_management)
        {
            body.Children.Add(Clickable(Label(config.Title), () => { _management = true; RenderPopup(); }));
            return;
        }
        body.Children.Add(Label(config.Title, 13, true));
        body.Children.Add(Note(config.Description));
        var links = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var link in config.Links ?? [])
            links.Children.Add(Clickable(Label(link.Label, 12), () => _ = _runtime.OpenExternalUrlAsync(link.Url, "quota", "quota")));
        if (links.Children.Count > 0) body.Children.Add(links);
        if (!item.Billing || config.Fields.FirstOrDefault() is not { } field) return;
        body.Children.Add(Label(field.Label, 12));
        var input = new TextBox { PasswordChar = '●', MaxLength = 4096, Foreground = Ink, Background = Tint,
            PlaceholderText = item.Configured ? "已保存（粘贴新值可覆盖）" : field.Placeholder };
        body.Children.Add(input);
        body.Children.Add(Note(field.Hint));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        if (item.Configured && config.CanClear)
            actions.Children.Add(Clickable(Label("清除配置"), () => _ = LoadAsync(provider: item.Id, action: "clear")));
        var save = Clickable(Label("保存并刷新", 13, true), () => _ = LoadAsync(provider: item.Id, action: "save", value: input.Text?.Trim()));
        save.IsEnabled = false;
        input.TextChanged += (_, _) => save.IsEnabled = !_busy && !string.IsNullOrWhiteSpace(input.Text);
        actions.Children.Add(save);
        actions.IsEnabled = !_busy;
        body.Children.Add(actions);
    }
}
