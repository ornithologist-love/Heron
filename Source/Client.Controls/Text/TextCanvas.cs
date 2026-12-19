using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Highlighting;
using AvaloniaEdit.Rendering;
using EditorTextArea = AvaloniaEdit.Editing.TextArea;

namespace Heron.ClientControls.Text;

/// <summary>Shared, virtualized read-only text surface. Consumers own documents, wrapping and custom gutters.</summary>
public class TextCanvas : TextEditor
{
    protected override Type StyleKeyOverride => typeof(TextEditor);

    public TextCanvas()
    {
        IsReadOnly = true;
        var copy = new MenuItem { Header = "复制" };
        copy.Click += (_, _) => Copy();
        var selectAll = new MenuItem { Header = "全选" };
        selectAll.Click += (_, _) => SelectAll();
        ContextMenu = new ContextMenu { Items = { copy, selectAll } };
        ContextMenu.Opening += (_, _) => copy.IsEnabled = SelectionLength > 0;
        ShowLineNumbers = false;
        WordWrap = false;
        FontFamily = CodeFonts.Mono;
        FontSize = 13;
        Options.AllowScrollBelowDocument = false;
        Options.EnableHyperlinks = false;
        Options.EnableEmailHyperlinks = false;
        this.Bind(BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
        this.Bind(ForegroundProperty, new DynamicResourceExtension("TextDefaultBrush"));
        TextArea.Bind(EditorTextArea.SelectionBrushProperty, new DynamicResourceExtension("NavSelectedBgBrush"));
        TextArea.Bind(EditorTextArea.SelectionForegroundProperty, new DynamicResourceExtension("TextDefaultBrush"));

        TextArea.TextView.LineTransformers.Add(new ChineseFontTransformer());
        ActualThemeVariantChanged += (_, _) => TextArea.TextView.Redraw();
    }

    protected void SetSyntax(string? fileName) => SyntaxHighlighting = TextSyntaxHighlighting.GetDefinition(fileName);

    protected override IVisualLineTransformer CreateColorizer(IHighlightingDefinition definition) =>
        TextSyntaxHighlighting.CreateColorizer(this, definition);

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        // The package installs its search panel with the editor. Supply the host's
        // resources directly rather than importing a second application's theme.
        SearchPanel.Bind(BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
        SearchPanel.Bind(ForegroundProperty, new DynamicResourceExtension("TextDefaultBrush"));
        SearchPanel.Bind(BorderBrushProperty, new DynamicResourceExtension("BorderDefaultBrush"));
        SearchPanel.FontFamily = ChineseFontTransformer.ChineseTypeface.FontFamily;
        SearchPanel.FontSize = FontSize;
    }

    private sealed class ChineseFontTransformer : DocumentColorizingTransformer
    {
        internal static readonly Typeface ChineseTypeface = new(
            new FontFamily(OperatingSystem.IsMacOS() ? "PingFang SC,Heiti SC" : "Microsoft YaHei UI,Microsoft YaHei,Segoe UI"),
            FontStyle.Normal, FontWeight.Normal);

        protected override void ColorizeLine(DocumentLine line)
        {
            var text = CurrentContext.Document.GetText(line);
            var position = 0;
            while (position < text.Length)
            {
                if (char.IsAscii(text[position])) { position++; continue; }
                var start = position++;
                while (position < text.Length && !char.IsAscii(text[position])) position++;
                ChangeLinePart(line.Offset + start, line.Offset + position,
                    element => element.TextRunProperties.SetTypeface(ChineseTypeface));
            }
        }
    }
}
