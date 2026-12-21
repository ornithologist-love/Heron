using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;

namespace HeronAI.Facade;

public partial class AISettingsView
{
    private Control ToolList(string name, JsonNode inventory, TextBlock status)
    {
        var prefix = $"mcp__{name}__";
        var names = Items(inventory, "tools").Select(item => item.GetValue<string>()[prefix.Length..]).ToArray();
        var rule = inventory["rule"]!;
        var exceptions = Items(rule, "exceptions").Select(n => n.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        var allowNew = Flag(rule, "allowNew");
        var enabled = names.Where(n => allowNew != exceptions.Contains(n)).ToHashSet(StringComparer.Ordinal);
        var search = new TextBox { PlaceholderText = "搜索工具名称" };
        var defaults = new CheckBox { Content = "默认启用新增工具", IsChecked = allowNew };
        var rows = new StackPanel();
        var count = Hint("");
        var save = SmallButton("保存");
        var all = SmallButton("全部启用");
        var none = SmallButton("全部禁用");
        var shown = names;

        string Summary() => $"已启用 {enabled.Count}/{names.Length}";
        status.Text = Summary();
        void Changed()
        {
            count.Text = Summary();
            save.Content = "保存";
            save.IsEnabled = true;
        }
        void Render()
        {
            var query = search.Text?.Trim() ?? "";
            shown = names.Where(n => n.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
            all.Content = query.Length == 0 ? "全部启用" : "启用匹配项";
            none.Content = query.Length == 0 ? "全部禁用" : "禁用匹配项";
            all.IsEnabled = none.IsEnabled = shown.Length > 0;
            rows.Children.Clear();
            foreach (var tool in shown)
            {
                var box = new CheckBox { Content = tool, IsChecked = enabled.Contains(tool), MinHeight = 28 };
                box.Click += (_, _) =>
                {
                    if (box.IsChecked == true) enabled.Add(tool); else enabled.Remove(tool);
                    Changed();
                };
                var row = new Border { Child = box, Padding = new Thickness(8, 1), CornerRadius = new CornerRadius(4) };
                if (rows.Children.Count % 2 == 0)
                    row.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
                rows.Children.Add(row);
            }
            if (shown.Length == 0) rows.Children.Add(Hint(names.Length == 0 ? "服务未提供工具" : "没有匹配的工具"));
        }
        search.TextChanged += (_, _) => Render();
        all.Click += (_, _) => { enabled.UnionWith(shown); Changed(); Render(); };
        none.Click += (_, _) => { enabled.ExceptWith(shown); Changed(); Render(); };
        defaults.Click += (_, _) => Changed();
        save.Click += async (_, _) => await Run(async () =>
        {
            var nextDefault = defaults.IsChecked == true;
            var next = names.Where(n => enabled.Contains(n) != nextDefault).ToHashSet(StringComparer.Ordinal);
            if (nextDefault == allowNew) next.UnionWith(exceptions.Except(names));
            await Request("capabilities/mcp/tools", new { name, rule = new { allowNew = nextDefault, exceptions = next } });
            exceptions = next;
            allowNew = nextDefault;
            status.Text = Summary();
            save.Content = "已保存";
            save.IsEnabled = false;
        });
        count.Text = Summary();
        save.IsEnabled = false;
        Render();
        return new StackPanel
        {
            Spacing = 6, Margin = new Thickness(8, 0, 0, 6),
            Children =
            {
                Line(search, Bar(all, none)),
                new ScrollViewer { MaxHeight = 280, Content = rows },
                Line(defaults, Bar(count, save))
            }
        };
    }
}
