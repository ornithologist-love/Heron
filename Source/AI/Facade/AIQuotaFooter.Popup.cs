using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using VectorPath = Avalonia.Controls.Shapes.Path;

namespace HeronAI.Facade;

public sealed partial class AIQuotaFooter
{
    private const string RefreshGlyph = "M21 12a9 9 0 1 1-2.64-6.36 M21 3v6h-6";
    private const string SwapGlyph = "M7 20V4 M3 8l4-4 4 4 M17 4v16 M13 16l4 4 4-4";
    private const string ChevronLeftGlyph = "M15 6l-6 6 6 6";
    private const string ChevronRightGlyph = "M9 6l6 6-6 6";
    private const string ChevronDownGlyph = "M6 9l6 6 6-6";
    private const string ChevronUpGlyph = "M6 15l6-6 6 6";

    private static readonly IBrush Divider = new SolidColorBrush(Color.Parse("#427F7F7F"));
    private bool Dark => (_frame.ActualThemeVariant != ThemeVariant.Default ? _frame.ActualThemeVariant : ActualThemeVariant) == ThemeVariant.Dark;
    private IBrush Surface => new SolidColorBrush(Color.Parse(Dark ? "#272625" : "#FAFAFA"));
    private IBrush BorderLine => new SolidColorBrush(Color.Parse(Dark ? "#3B3B38" : "#E3E7E0"));
    private IBrush DividerLine => new SolidColorBrush(Color.Parse(Dark ? "#373734" : "#E6E9E4"));
    private IBrush Ink => new SolidColorBrush(Color.Parse(Dark ? "#EEEEEC" : "#172033"));
    private IBrush SecondaryInk => new SolidColorBrush(Color.Parse(Dark ? "#A8A8A2" : "#64748B"));
    private IBrush DangerInk => new SolidColorBrush(Color.Parse(Dark ? "#F87171" : "#DC2626"));
    private IBrush TrackFill => new SolidColorBrush(Color.Parse(Dark ? "#383835" : "#E4E7E1"));
    private IBrush CardFill => new SolidColorBrush(Color.Parse(Dark ? "#30302D" : "#F2F4F0"));
    private IBrush HoverFill => new SolidColorBrush(Color.Parse(Dark ? "#3A3A37" : "#ECEEE9"));
    private IBrush RowHoverFill => new SolidColorBrush(Color.Parse(Dark ? "#323230" : "#F0F2EE"));
    private IBrush PressedFill => new SolidColorBrush(Color.Parse(Dark ? "#454541" : "#E0E3DC"));
    private IBrush SegTrackFill => new SolidColorBrush(Color.Parse(Dark ? "#1D1D1C" : "#ECEEE9"));
    private IBrush SegHoverFill => new SolidColorBrush(Color.Parse(Dark ? "#2B2B29" : "#E3E6E0"));
    private IBrush SegSelectedFill => new SolidColorBrush(Color.Parse(Dark ? "#40403D" : "#FFFFFF"));
    private IBrush SegSelectedBorder => new SolidColorBrush(Color.Parse(Dark ? "#52524E" : "#D5D9D2"));
    private IBrush PrimaryFill => new SolidColorBrush(Color.Parse(Dark ? "#198F4F" : "#28745B"));
    private IBrush PrimaryHoverFill => new SolidColorBrush(Color.Parse(Dark ? "#168046" : "#22664F"));
    private IBrush PrimaryPressedFill => new SolidColorBrush(Color.Parse(Dark ? "#14763F" : "#1C5542"));

    private TextBlock Label(string text, double size = 13, bool bold = false, bool secondary = false) => new()
    {
        Text = text, Foreground = secondary ? SecondaryInk : Ink, FontSize = size,
        FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
    };

    private static Control Glyph(string data, double size, IBrush stroke, double thickness = 2)
    {
        var path = new VectorPath
        {
            Data = Geometry.Parse(data),
            Stroke = stroke,
            StrokeThickness = thickness,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
        };
        return new Viewbox
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Canvas { Width = 24, Height = 24, Children = { path } },
        };
    }

    private static Button Clickable(Control content, Action? click = null, string role = "quota-ghost")
    {
        var b = new Button
        {
            Content = content, Background = Brushes.Transparent, BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0), Padding = new Thickness(6, 3), MinHeight = 0, MinWidth = 0,
            CornerRadius = new CornerRadius(6), HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center, Cursor = new Cursor(StandardCursorType.Hand)
        };
        b.Classes.Add(role);
        if (click != null) b.Click += (_, _) => click();
        return b;
    }

    private static Button SegmentButton(string label, bool selected, Action click)
    {
        var b = new Button
        {
            Content = label,
            Height = 26,
            MinHeight = 0,
            MinWidth = 0,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        b.Classes.Add("quota-seg");
        b.Classes.Set("selected", selected);
        b.Click += (_, _) => click();
        return b;
    }

    private void ApplyStyles(Styles target)
    {
        target.Clear();
        AddButtonState(target, "quota-ghost", null, Brushes.Transparent, Brushes.Transparent);
        AddButtonState(target, "quota-ghost", ":pointerover", HoverFill, Brushes.Transparent);
        AddButtonState(target, "quota-ghost", ":pressed", PressedFill, Brushes.Transparent);
        AddButtonState(target, "quota-ghost", ":disabled", Brushes.Transparent, Brushes.Transparent, opacity: 0.45);

        AddButtonState(target, "quota-row", null, Brushes.Transparent, Brushes.Transparent);
        AddButtonState(target, "quota-row", ":pointerover", RowHoverFill, Brushes.Transparent);
        AddButtonState(target, "quota-row", ":pressed", PressedFill, Brushes.Transparent);

        AddButtonState(target, "quota-seg", null, Brushes.Transparent, Brushes.Transparent, SecondaryInk, FontWeight.Normal);
        AddButtonState(target, "quota-seg", ":pointerover", SegHoverFill, Brushes.Transparent, Ink, FontWeight.Normal);
        AddButtonState(target, "quota-seg", ":pressed", PressedFill, Brushes.Transparent, Ink, FontWeight.Normal);
        AddSegmentSelectedState(target, null);
        AddSegmentSelectedState(target, ":pointerover");
        AddSegmentSelectedState(target, ":pressed");

        AddButtonState(target, "quota-secondary", null, CardFill, BorderLine, Ink);
        AddButtonState(target, "quota-secondary", ":pointerover", HoverFill, BorderLine, Ink);
        AddButtonState(target, "quota-secondary", ":pressed", PressedFill, BorderLine, Ink);
        AddButtonState(target, "quota-secondary", ":disabled", CardFill, BorderLine, SecondaryInk, opacity: 0.45);

        AddButtonState(target, "quota-primary", null, PrimaryFill, Brushes.Transparent, Brushes.White);
        AddButtonState(target, "quota-primary", ":pointerover", PrimaryHoverFill, Brushes.Transparent, Brushes.White);
        AddButtonState(target, "quota-primary", ":pressed", PrimaryPressedFill, Brushes.Transparent, Brushes.White);
        AddButtonState(target, "quota-primary", ":disabled", PrimaryFill, Brushes.Transparent, Brushes.White, opacity: 0.45);
    }

    private void AddSegmentSelectedState(Styles target, string? pseudo)
    {
        var buttonStyle = new Style(x =>
        {
            var s = x.OfType<Button>().Class("quota-seg").Class("selected");
            return pseudo != null ? s.Class(pseudo) : s;
        })
        {
            Setters =
            {
                new Setter(TemplatedControl.BackgroundProperty, SegSelectedFill),
                new Setter(TemplatedControl.BorderBrushProperty, SegSelectedBorder),
                new Setter(TemplatedControl.ForegroundProperty, Ink),
                new Setter(TemplatedControl.FontWeightProperty, FontWeight.SemiBold),
            }
        };
        var presenterStyle = new Style(x =>
        {
            var s = x.OfType<Button>().Class("quota-seg").Class("selected");
            return (pseudo != null ? s.Class(pseudo) : s).Template().OfType<ContentPresenter>();
        })
        {
            Setters =
            {
                new Setter(ContentPresenter.BackgroundProperty, SegSelectedFill),
                new Setter(ContentPresenter.BorderBrushProperty, SegSelectedBorder),
                new Setter(ContentPresenter.ForegroundProperty, Ink),
            }
        };
        target.Add(buttonStyle);
        target.Add(presenterStyle);
    }

    private static void AddButtonState(Styles target, string role, string? pseudo, IBrush background, IBrush border,
        IBrush? foreground = null, FontWeight? fontWeight = null, double? opacity = null)
    {
        var buttonStyle = new Style(x =>
        {
            var s = x.OfType<Button>().Class(role);
            return pseudo != null ? s.Class(pseudo) : s;
        });
        buttonStyle.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, background));
        buttonStyle.Setters.Add(new Setter(TemplatedControl.BorderBrushProperty, border));
        if (foreground != null) buttonStyle.Setters.Add(new Setter(TemplatedControl.ForegroundProperty, foreground));
        if (fontWeight != null) buttonStyle.Setters.Add(new Setter(TemplatedControl.FontWeightProperty, fontWeight.Value));
        if (opacity != null) buttonStyle.Setters.Add(new Setter(Visual.OpacityProperty, opacity.Value));

        var presenterStyle = new Style(x =>
        {
            var s = x.OfType<Button>().Class(role);
            return (pseudo != null ? s.Class(pseudo) : s).Template().OfType<ContentPresenter>();
        });
        presenterStyle.Setters.Add(new Setter(ContentPresenter.BackgroundProperty, background));
        presenterStyle.Setters.Add(new Setter(ContentPresenter.BorderBrushProperty, border));
        if (foreground != null) presenterStyle.Setters.Add(new Setter(ContentPresenter.ForegroundProperty, foreground));

        target.Add(buttonStyle);
        target.Add(presenterStyle);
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
        var note = Label(text, 12, secondary: !warning);
        note.TextWrapping = TextWrapping.Wrap;
        note.TextTrimming = TextTrimming.None;
        if (warning) note.Foreground = DangerInk;
        return note;
    }

    private void RenderPopup()
    {
        ApplyStyles(_frame.Styles);
        var page = new StackPanel { Spacing = 10, Margin = new Thickness(14, 12) };
        var selected = _items.FirstOrDefault(p => p.Id == _selected);
        Control heading;
        if (selected == null)
        {
            heading = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { Label("使用量", 14, true), Label("· 所有渠道", 12, secondary: true) }
            };
        }
        else
        {
            var back = Clickable(new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { Glyph(ChevronLeftGlyph, 14, SecondaryInk), Label("全部渠道", 13, true) }
            }, () => { _selected = _message = null; RenderPopup(); });
            back.Height = 26;
            back.Padding = new Thickness(4, 0, 8, 0);
            back.HorizontalAlignment = HorizontalAlignment.Left;
            back.HorizontalContentAlignment = HorizontalAlignment.Center;
            heading = back;
        }
        var refresh = Clickable(Glyph(RefreshGlyph, 13, SecondaryInk, thickness: 2.1), () => _ = LoadAsync(true, selected?.Id));
        refresh.Width = 26;
        refresh.Height = 26;
        refresh.Padding = new Thickness(0);
        refresh.HorizontalAlignment = HorizontalAlignment.Center;
        refresh.VerticalAlignment = VerticalAlignment.Center;
        refresh.HorizontalContentAlignment = HorizontalAlignment.Center;
        refresh.VerticalContentAlignment = VerticalAlignment.Center;
        refresh.IsEnabled = !_busy;
        ToolTip.SetTip(refresh, selected == null ? "刷新所有渠道额度" : "刷新当前渠道");
        var body = new StackPanel();
        var modeText = Label(_remaining ? "剩余" : "已用", 12, secondary: true);
        var toggle = Clickable(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { modeText, Glyph(SwapGlyph, 12, SecondaryInk, thickness: 2.1) }
        }, () =>
        {
            _remaining = !_remaining;
            modeText.Text = _remaining ? "剩余" : "已用";
            SavePreferences();
            RenderBody(body, selected);
        });
        toggle.Height = 26;
        toggle.Padding = new Thickness(8, 0);
        toggle.HorizontalAlignment = HorizontalAlignment.Right;
        toggle.VerticalAlignment = VerticalAlignment.Center;
        toggle.HorizontalContentAlignment = HorizontalAlignment.Center;
        ToolTip.SetTip(toggle, "切换「已用」与「剩余」显示");
        page.Children.Add(Line("Auto,Auto,*,Auto", heading, refresh, new Border(), toggle));
        if (selected == null)
        {
            Button? detailed = null;
            Button? compact = null;
            void SelectDensity(bool value)
            {
                if (_compact == value) return;
                _compact = value;
                detailed!.Classes.Set("selected", !value);
                compact!.Classes.Set("selected", value);
                SavePreferences();
                RenderBody(body, null);
            }
            detailed = SegmentButton("详细", !_compact, () => SelectDensity(false));
            compact = SegmentButton("精简", _compact, () => SelectDensity(true));
            var segGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 3 };
            Grid.SetColumn(detailed, 0);
            Grid.SetColumn(compact, 1);
            segGrid.Children.Add(detailed);
            segGrid.Children.Add(compact);
            page.Children.Add(new Border
            {
                Background = SegTrackFill,
                BorderBrush = BorderLine,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(3),
                Child = segGrid
            });
        }
        if (_message != null) page.Children.Add(Note(_message));
        RenderBody(body, selected);
        page.Children.Add(new ScrollViewer { Content = body, MaxHeight = selected == null ? 468 : 510,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        _frame.Background = Surface;
        _frame.BorderBrush = BorderLine;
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
                var more = Clickable(
                    Line("*,Auto",
                        Label($"更多可接入渠道 ({inactive.Length})", 12, secondary: true),
                        Glyph(_more ? ChevronUpGlyph : ChevronDownGlyph, 13, SecondaryInk)),
                    () => { _more = !_more; RenderPopup(); });
                more.Padding = new Thickness(6, 7);
                body.Children.Add(new Border
                {
                    BorderBrush = DividerLine,
                    BorderThickness = new Thickness(0, 1, 0, 0),
                    Padding = new Thickness(0, 4, 0, 0),
                    Child = more
                });
                if (_more) foreach (var item in inactive) ProviderRow(body, item);
            }
        }
    }

    private Grid Heading(QuotaProvider item, bool detail)
    {
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        title.Children.Add(Icon(item, 17));
        title.Children.Add(Label(item.Name, 13, true));
        if (item.Plan is { Length: > 0 }) title.Children.Add(Label("· " + item.Plan, 11, secondary: true));
        var info = item.AgyUpdated ?? (detail && item.UpdatedAt is long time
            ? $"更新于 {DateTimeOffset.FromUnixTimeMilliseconds(time).LocalDateTime:HH:mm}" : Reset(item.ResetsAt));
        var badge = Label(info, 11, secondary: true);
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
                layout.Children.Add(Meter(m, _compact, _compact && (m.Percent == null || !_remaining) ? item.Summary : null));
            row.Children.Add(layout);
        }
        else if ((item.Summary ?? item.Note) is { } note) row.Children.Add(Note(note, item.State == "error"));
        if (item.Warning != null) row.Children.Add(Note(item.Warning, true));
        var button = Clickable(Line("*,Auto", row, Glyph(ChevronRightGlyph, 14, SecondaryInk)), () =>
        {
            _selected = item.Id;
            _message = null;
            _management = false;
            RenderPopup();
        }, role: "quota-row");
        button.Padding = new Thickness(6, 10);
        body.Children.Add(new Border { BorderBrush = DividerLine, BorderThickness = new Thickness(0, 1, 0, 0), Child = button });
    }

    private Control Meter(QuotaMetric m, bool compact = false, string? summary = null)
    {
        var used = m.Percent;
        var fill = used == null ? 0 : _remaining ? 100 - used.Value : used.Value;
        var bar = new Border { Background = Health(used), CornerRadius = new CornerRadius(3), HorizontalAlignment = HorizontalAlignment.Left };
        var track = new Border { Height = 6, Background = TrackFill, VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(3), Child = bar };
        track.SizeChanged += (_, e) => bar.Width = e.NewSize.Width * (fill > 0 ? Math.Max(3, fill) : 0) / 100;
        var number = Label(summary ?? m.Display(_remaining), 11, true);
        var label = Label(m.Label, 11, secondary: true);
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
            row.Children.Add(Line("*,Auto", Label(metric.Label, 12, true), Label(Reset(metric.ResetsAt ?? item.ResetsAt), 11, secondary: true)));
            row.Children.Add(Meter(metric, true));
            body.Children.Add(new Border
            {
                Background = CardFill, BorderBrush = BorderLine, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(10), Child = row
            });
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
        var links = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var link in config.Links ?? [])
            links.Children.Add(Clickable(Label(link.Label, 12), () => _ = _runtime.OpenExternalUrlAsync(link.Url, "quota", "quota")));
        if (links.Children.Count > 0) body.Children.Add(links);
        if (!item.Billing || config.Fields.FirstOrDefault() is not { } field) return;
        body.Children.Add(Label(field.Label, 12));
        var input = new TextBox { PasswordChar = '●', MaxLength = 4096, Foreground = Ink, Background = CardFill,
            PlaceholderText = item.Configured ? "已保存（粘贴新值可覆盖）" : field.Placeholder };
        body.Children.Add(input);
        body.Children.Add(Note(field.Hint));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        if (item.Configured && config.CanClear)
        {
            var clear = Clickable(Label("清除配置", 12), () => _ = LoadAsync(provider: item.Id, action: "clear"), role: "quota-secondary");
            clear.Height = 30;
            clear.Padding = new Thickness(12, 0);
            clear.BorderThickness = new Thickness(1);
            clear.HorizontalContentAlignment = HorizontalAlignment.Center;
            actions.Children.Add(clear);
        }
        var save = Clickable(new TextBlock
        {
            Text = "保存并刷新", FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center
        }, () => _ = LoadAsync(provider: item.Id, action: "save", value: input.Text?.Trim()), role: "quota-primary");
        save.Height = 30;
        save.Padding = new Thickness(12, 0);
        save.HorizontalContentAlignment = HorizontalAlignment.Center;
        save.IsEnabled = false;
        input.TextChanged += (_, _) => save.IsEnabled = !_busy && !string.IsNullOrWhiteSpace(input.Text);
        actions.Children.Add(save);
        actions.IsEnabled = !_busy;
        body.Children.Add(actions);
    }
}
