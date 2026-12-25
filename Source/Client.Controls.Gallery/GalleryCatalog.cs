using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Heron.ClientControls.Text;

namespace Heron.ClientControls.Gallery;

internal sealed record GalleryScene(string Id, string Group, string Title);

internal static class GalleryCatalog
{
    internal static readonly GalleryScene[] Scenes =
    [
        new("components", "基础控件", "输入与表格"),
        new("icons", "基础控件", "图标按钮"),
        new("colors", "基础控件", "颜色 Token"),
        new("markdown", "基础控件", "Markdown"),
        new("chrome", "基础控件", "窗口外壳"),
        new("toasts", "反馈与弹层", "Toast"),
        new("dialogs", "反馈与弹层", "模态框"),
        new("side-peek", "反馈与弹层", "侧边浮层"),
        new("popups", "反馈与弹层", "Popup"),
        new("automation-mock", "自动化 Mock", "任务与执行流程"),
        new("typography-edge", "边界与压力", "文本与长路径"),
        new("button-matrix", "边界与压力", "按钮与状态矩阵"),
        new("layout-stress", "边界与压力", "布局与尺寸压力")
    ];

    internal static Control Create(string scene) => scene switch
    {
        "components" => new Pages.ComponentsPreviewPage(),
        "icons" => new Pages.IconButtonPage(),
        "colors" => new Pages.ColorSystemPage(),
        "toasts" => new Pages.ToastThemesPage(),
        "dialogs" => new Pages.ModalDialogPage(),
        "side-peek" => new Pages.SidePeekPage(),
        "popups" => new Pages.PopupComparisonPage(),
        "automation-mock" => new Pages.AutomationMockPage(),
        "markdown" => Markdown(),
        "chrome" => new Pages.ChromePage(),
        "typography-edge" => new Pages.TypographyEdgePage(),
        "button-matrix" => new Pages.ButtonMatrixPage(),
        "layout-stress" => new Pages.LayoutStressPage(),
        _ => throw new ArgumentException("未知的控件展示页。", nameof(scene))
    };

    private static Control Markdown()
    {
        var editor = new RenderAsEdit
        {
            ShowYamlFrontMatter = true,
            MediaResolver = url => url switch
            {
                "sample.svg" => MarkdownSvg.Load(new MemoryStream("""
                    <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 112 48">
                      <rect width="112" height="48" fill="#19738A"/><circle cx="28" cy="24" r="14" fill="#FFF4BE"/>
                      <path d="M51 35 L70 11 L91 35 Z" fill="none" stroke="#FFFFFF" stroke-width="2"/>
                    </svg>
                    """u8.ToArray())),
                "sample.png" => LoadSampleBitmap(),
                _ => null
            },
            Text = """
                ---
                title: Markdown 示例
                ---

                # 原生 Markdown 编辑

                支持 **粗体**、*斜体*、`行内代码`与 [链接样式](https://example.org)。

                - [ ] 点选任务，原地写回 Markdown
                - [x] 光标移开时重新隐藏语法标记

                ```rust
                // 中文 😀：原始字符偏移不变
                fn main() { println!("Heron: {}", 42); }
                ```

                ```mermaid
                flowchart LR
                    A[接收请求] --> B{校验通过?}
                    B -->|通过| C[进入队列]
                    B -.->|失败| D[返回错误]
                ```

                ```csharp
                var greeting = "点进代码即可修改";
                Console.WriteLine(greeting);
                ```

                > 点语言标签修改高亮，或用 `⋯` 复制代码。切到源码后仍可撤销。

                > [!TIP]
                > 这些提示块使用 Heron 的主题色和 Fluent 图标。

                > [!WARNING]
                > 文档里的外链图片不会自动联网加载。

                ![Heron](heron-icon:HeronFilled) ![Codex](heron-icon:Codex) ![Claude Code](heron-icon:ClaudeCode) ![AGY](heron-icon:AGY)

                ![原生矢量示例](sample.svg)  ![位图示例](sample.png)

                | 功能 | 示例 |
                | --- | --- |
                | 表格 | **中文**、English 与 `code` 混排 |
                | 转义 | A\|B |

                ```python
                print("你好，Heron")
                ```

                """
        };
        var source = new CheckBox { Content = "源码" };
        var readOnly = new CheckBox { Content = "只读" };
        source.IsCheckedChanged += (_, _) => editor.ShowSource = source.IsChecked == true;
        readOnly.IsCheckedChanged += (_, _) => editor.IsReadOnly = readOnly.IsChecked == true;
        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 12,
            Margin = new Avalonia.Thickness(16, 0), Children = { source, readOnly }
        };
        var layout = new Grid { RowDefinitions = new("Auto,*"), Children = { toolbar, editor } };
        Grid.SetRow(editor, 1);
        return layout;
    }

    private static Avalonia.Media.Imaging.Bitmap LoadSampleBitmap()
    {
        using var source = new SkiaSharp.SKBitmap(76, 40);
        using var canvas = new SkiaSharp.SKCanvas(source);
        canvas.Clear(new SkiaSharp.SKColor(43, 62, 105));
        using var paint = new SkiaSharp.SKPaint { Color = new SkiaSharp.SKColor(252, 199, 117), IsAntialias = true };
        canvas.DrawCircle(23, 20, 12, paint);
        canvas.DrawRect(43, 11, 20, 18, paint);
        using var encoded = source.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        using var stream = encoded.AsStream();
        return new Avalonia.Media.Imaging.Bitmap(stream);
    }

    // The renderer supplies inline brushes for code, quotes and links. Use Gallery's theme for those roles.
    internal static void ApplyMarkdownPalette(InlineCollection? inlines)
    {
        if (inlines is null) return;
        foreach (var span in inlines.OfType<Span>())
        {
            if (span.Background is not null)
                span.Bind(TextElement.BackgroundProperty, new DynamicResourceExtension("BgSurfaceSubtleBrush"));
            if (span.IsSet(TextElement.ForegroundProperty))
                span.Bind(TextElement.ForegroundProperty,
                    new DynamicResourceExtension(span.TextDecorations is null ? "FgSecondaryBrush" : "TextLinkBrush"));
            ApplyMarkdownPalette(span.Inlines);
        }
    }
}
