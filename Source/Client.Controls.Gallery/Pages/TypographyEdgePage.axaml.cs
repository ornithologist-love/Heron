using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Media;
using System.Globalization;

namespace Heron.ClientControls.Gallery.Pages;

public sealed partial class TypographyEdgePage : UserControl
{
    private const string AssetPath =
        "//ProjectH/Mainline/Client/Content/Maps/OrkneyIslands/Sublevels/Landscape_StreamingProxy_LOD0_Section_12_34_VeryLongAssetName.uasset";
    private const string Command =
        "--output=Artifacts/Windows/Shipping/Preview/OrkneyIslands/Build_2026_11_29_x64_WithDebugSymbols_AndContentManifest";
    private const string AddressAndSerial =
        "[2001:db8:abcd:1234:5678:9abc:def0:1234]/ORCHARD-QA-DEVICE-20261129-00000000000000004812";

    public TypographyEdgePage()
    {
        InitializeComponent();
        ShowMetrics(PageTitleSample, PageTitleMetrics, "textPageTitle · ");
        AddLevel("textSectionTitle", "构建产物");
        AddLevel("textBody", "当前已生成 24 个文件");
        AddLevel("textFieldLabel", "产物目录");
        AddLevel("textSecondary", "最近更新于 14:32");
        AddLevel("textMeta", "已完成");
        AddLevel("textCode", "Build_2026_11_29");

        foreach (var value in new[] { AssetPath, Command, AddressAndSerial })
        {
            AddTruncation(NarrowValues, value);
            AddTruncation(WideValues, value);
            AddTruncation(FluidValues, value);
            var copyable = new SelectableTextBlock { Text = value, TextWrapping = TextWrapping.Wrap };
            copyable.Classes.Add("textCode");
            CopyableValues.Children.Add(copyable);
        }

        ToolTip.SetTip(MixedDescription, MixedDescription.Text);
        MarkdownSample.Markdown = $"""
            ```text
            {Command}
            ```

            > Build 2026.11.29 完成后请核对预览文件。窄视口仍应显示完整引用内容，并允许选择文本。
            """;
        GalleryCatalog.ApplyMarkdownPalette(MarkdownSample.Inlines);
    }

    private void AddLevel(string style, string value)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("150,*,Auto"), ColumnSpacing = 10 };
        var name = new TextBlock { Text = style };
        name.Classes.Add("textCode");
        var sample = new TextBlock { Text = value, TextTrimming = TextTrimming.CharacterEllipsis };
        sample.Classes.Add(style);
        var metrics = new TextBlock();
        metrics.Classes.Add("textMeta");
        ShowMetrics(sample, metrics);
        Grid.SetColumn(sample, 1);
        Grid.SetColumn(metrics, 2);
        row.Children.Add(name);
        row.Children.Add(sample);
        row.Children.Add(metrics);
        Levels.Children.Add(row);
    }

    private static void ShowMetrics(TextBlock sample, TextBlock metrics, string prefix = "")
    {
        metrics.Bind(TextBlock.TextProperty, new MultiBinding
        {
            Converter = FontMetricsConverter.Instance,
            ConverterParameter = prefix,
            Bindings =
            {
                new Binding(nameof(TextBlock.FontSize)) { Source = sample },
                new Binding(nameof(TextBlock.LineHeight)) { Source = sample },
                new Binding(nameof(TextBlock.FontWeight)) { Source = sample }
            }
        });
    }

    private void ReflowSamples(object? sender, SizeChangedEventArgs args)
    {
        if (!args.WidthChanged) return;
        var columns = args.NewSize.Width >= 820 ? 3 : args.NewSize.Width >= 616 ? 2 : 1;
        TruncationGrid.ColumnDefinitions[0].Width = columns switch
        {
            1 => GridLength.Star,
            2 => new GridLength(256),
            _ => new GridLength(240)
        };
        TruncationGrid.ColumnDefinitions[1].Width = new GridLength(columns >= 2 ? 360 : 0);
        TruncationGrid.ColumnDefinitions[2].Width = columns == 3 ? GridLength.Star : new GridLength(0);
        TruncationGrid.ColumnSpacing = columns == 3 ? 16 : 0;
        TruncationGrid.RowSpacing = columns < 3 ? 8 : 0;
        Grid.SetColumn(WideValues, columns >= 2 ? 1 : 0);
        Grid.SetRow(WideValues, columns >= 2 ? 0 : 1);
        Grid.SetColumn(FluidValues, columns == 3 ? 2 : 0);
        Grid.SetColumnSpan(FluidValues, columns == 2 ? 2 : 1);
        Grid.SetRow(FluidValues, 3 - columns);
    }

    private static void AddTruncation(Panel column, string value)
    {
        var sample = new TextBlock { Text = value, TextTrimming = TextTrimming.CharacterEllipsis };
        sample.Classes.Add("textCode");
        ToolTip.SetTip(sample, new TextBlock { Text = value, MaxWidth = 480, TextWrapping = TextWrapping.Wrap });
        column.Children.Add(sample);
    }

    private sealed class FontMetricsConverter : Avalonia.Data.Converters.IMultiValueConverter
    {
        internal static readonly FontMetricsConverter Instance = new();

        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture) =>
            values is [double size, double lineHeight, FontWeight weight]
                ? (string?)parameter + string.Format(culture, "{0:0} / {1:0} px · {2}", size, lineHeight, weight switch
                {
                    FontWeight.Normal => "Regular",
                    FontWeight.SemiBold => "SemiBold",
                    _ => weight.ToString()
                })
                : string.Empty;
    }
}
