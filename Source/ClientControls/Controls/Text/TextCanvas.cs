using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Highlighting;
using AvaloniaEdit.Rendering;
using EditorTextArea = AvaloniaEdit.Editing.TextArea;

namespace Heron.ClientControls.Text;

/// <summary>Shared, virtualized read-only text surface. Consumers own documents, wrapping and custom gutters.</summary>
public class TextCanvas : TextEditor
{
    public static readonly StyledProperty<string?> SyntaxFileNameProperty =
        AvaloniaProperty.Register<TextCanvas, string?>(nameof(SyntaxFileName));

    private string? nativeLanguage;
    private IHighlightingDefinition? managedSyntax;
    private CancellationTokenSource? syntaxWork;
    private readonly SyntaxRuns syntaxRuns;

    protected override Type StyleKeyOverride => typeof(TextEditor);

    public string? SyntaxFileName
    {
        get => GetValue(SyntaxFileNameProperty);
        set => SetValue(SyntaxFileNameProperty, value);
    }

    public TextCanvas() : this(useCodeFontFallback: true) { }

    internal TextCanvas(bool useCodeFontFallback)
    {
        IsReadOnly = true;
        var copy = new MenuItem { Header = ControlText.Get("edit.copy") };
        copy.Click += (_, _) => Copy();
        var selectAll = new MenuItem { Header = ControlText.Get("edit.selectAll") };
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
        this.Bind(ForegroundProperty, new DynamicResourceExtension("FgDefaultBrush"));
        TextArea.Bind(EditorTextArea.SelectionBrushProperty, new DynamicResourceExtension("NavSelectedBgBrush"));
        TextArea.Bind(EditorTextArea.SelectionForegroundProperty, new DynamicResourceExtension("FgDefaultBrush"));

        if (useCodeFontFallback) TextArea.TextView.LineTransformers.Add(new ChineseFontTransformer());
        syntaxRuns = new SyntaxRuns(this);
        TextArea.TextView.LineTransformers.Add(syntaxRuns);
        TextChanged += (_, _) => { if (nativeLanguage is not null) RefreshSyntax(debounce: true); };
        AttachedToVisualTree += (_, _) => { if (nativeLanguage is not null) RefreshSyntax(debounce: false); };
        DetachedFromVisualTree += (_, _) => { CancelSyntax(); syntaxRuns.Spans = []; };
        ActualThemeVariantChanged += (_, _) => TextArea.TextView.Redraw();
    }

    public void OpenFind()
    {
        TextArea.Focus();
        SearchPanel.Open();
        SearchPanel.Reactivate();
    }

    protected void SetSyntax(string? fileName) => SyntaxFileName = fileName;

    internal void SetDocumentSyntax(string? fileName) => SyntaxFileName = fileName;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (syntaxRuns is null) return;
        if (change.Property == SyntaxFileNameProperty)
        {
            var fileName = SyntaxFileName;
            nativeLanguage = NativeSyntax.ForPath(fileName);
            managedSyntax = TextSyntaxHighlighting.GetDefinition(fileName);
            RefreshSyntax(debounce: false);
        }
        else if (change.Property == DocumentProperty && nativeLanguage is not null)
        {
            RefreshSyntax(debounce: false);
        }
    }

    private void CancelSyntax()
    {
        syntaxWork?.Cancel();
        syntaxWork?.Dispose();
        syntaxWork = null;
    }

    private void RefreshSyntax(bool debounce)
    {
        CancelSyntax();
        syntaxRuns.Spans = [];
        SyntaxHighlighting = managedSyntax;
        TextArea.TextView.Redraw();
        if (nativeLanguage is not { } language || !this.IsAttachedToVisualTree() || Document is not { TextLength: <= 2 * 1024 * 1024 } doc) return;
        var current = new CancellationTokenSource();
        syntaxWork = current;
        _ = NativeSyntax.ParseInBackground(language, doc.Text, current.Token, spans =>
        {
            if (!ReferenceEquals(syntaxWork, current) || spans is null) return;
            SyntaxHighlighting = null;
            syntaxRuns.Spans = spans;
            TextArea.TextView.Redraw();
        }, debounce ? 140 : 0);
    }

    private sealed class SyntaxRuns(TextCanvas owner) : DocumentColorizingTransformer
    {
        internal SyntaxSpan[] Spans = [];
        protected override void ColorizeLine(DocumentLine line)
        {
            foreach (var run in NativeSyntax.OnLine(Spans, line.Offset, line.EndOffset))
                if (TextSyntaxHighlighting.FindBrush(owner, run.Brush, owner.ActualThemeVariant) is { } brush)
                    ChangeLinePart(run.Start, run.End, part => part.TextRunProperties.SetForegroundBrush(brush));
        }
    }

    protected override IVisualLineTransformer CreateColorizer(IHighlightingDefinition definition) =>
        TextSyntaxHighlighting.CreateColorizer(this, definition);

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        // The package installs its search panel with the editor. Supply the host's
        // resources directly rather than importing a second application's theme.
        SearchPanel.Bind(BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
        SearchPanel.Bind(ForegroundProperty, new DynamicResourceExtension("FgDefaultBrush"));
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
