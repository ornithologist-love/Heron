using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Documents;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using FluentIcons.Avalonia;
using Heron.ClientControls.Icons;

namespace Heron.ClientControls.Text;

/// <summary>Native Markdown projection on a single editable AvaloniaEdit document, including inline YAML front matter and editable Grid tables.</summary>
public sealed class RenderAsEdit : UserControl
{
    public static readonly StyledProperty<string> TextProperty =
        AvaloniaProperty.Register<RenderAsEdit, string>(nameof(Text), "", defaultBindingMode: BindingMode.TwoWay);
    public static readonly StyledProperty<bool> ShowSourceProperty =
        AvaloniaProperty.Register<RenderAsEdit, bool>(nameof(ShowSource));
    public static readonly StyledProperty<bool> ShowSourceLineNumbersProperty =
        AvaloniaProperty.Register<RenderAsEdit, bool>(nameof(ShowSourceLineNumbers), true);
    public static readonly StyledProperty<bool> IsReadOnlyProperty =
        AvaloniaProperty.Register<RenderAsEdit, bool>(nameof(IsReadOnly));
    public static readonly StyledProperty<bool> ShowYamlFrontMatterProperty =
        AvaloniaProperty.Register<RenderAsEdit, bool>(nameof(ShowYamlFrontMatter));
    public static readonly StyledProperty<bool> CompactProperty =
        AvaloniaProperty.Register<RenderAsEdit, bool>(nameof(Compact));

    private readonly TextCanvas editor;
    private readonly Dictionary<string, IImage?> pictures = new(StringComparer.Ordinal);
    private readonly Dictionary<int, Control> tableViews = [];
    private readonly List<CollapsedLineSection> collapsedBlocks = [];
    private readonly Dictionary<string, MarkdownMermaid.Preview> diagramCache = new(StringComparer.Ordinal);
    private TextAnchor? editingDiagram;
    private IReadOnlyList<MarkdownLayout.Mark> styled = [];
    private int[] styledEndPrefix = [];
    private MarkdownLayout.Mark[] replacements = [];
    private MarkdownCodeBlock[] snippets = [];
    private readonly Dictionary<(string Language, string Text), SyntaxSpan[]> codeCache = [];
    private int codeCacheWeight;
    private IReadOnlyList<MarkdownLayout.TableSpec> tableSpecs = [];
    private bool publishingText;
    private bool loadingText;
    private double lastLayoutWidth;
    private int revision;
    private Func<string, Bitmap?>? imageResolver;
    private Func<string, IImage?>? mediaResolver;
    private Action? commitPendingEdit;
    private (int TableIndex, int CellIndex)? pendingTableCell;
    private int[] sectionStarts = [];
    private bool loadingSections;
    private int revealLine;
    private bool revealQueued;

    public event Action? SaveRequested;
    public event Action? FindRequested;
    public event Action? StateChanged;

    protected override AutomationPeer OnCreateAutomationPeer() => new MarkdownDocumentPeer(this);

    public bool CanUndo => !IsReadOnly && editor.CanUndo;
    public bool CanRedo => !IsReadOnly && editor.CanRedo;
    public string Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public bool ShowSource { get => GetValue(ShowSourceProperty); set => SetValue(ShowSourceProperty, value); }
    public bool ShowSourceLineNumbers { get => GetValue(ShowSourceLineNumbersProperty); set => SetValue(ShowSourceLineNumbersProperty, value); }
    public bool IsReadOnly { get => GetValue(IsReadOnlyProperty); set => SetValue(IsReadOnlyProperty, value); }
    public bool ShowYamlFrontMatter { get => GetValue(ShowYamlFrontMatterProperty); set => SetValue(ShowYamlFrontMatterProperty, value); }
    public bool Compact { get => GetValue(CompactProperty); set => SetValue(CompactProperty, value); }

    /// <summary>Optional host-supplied image loader. The control owns and disposes returned bitmaps. With no loader, no I/O is performed.</summary>
    public Func<string, Bitmap?>? ImageResolver
    {
        get => imageResolver;
        set
        {
            if (imageResolver == value) return;
            imageResolver = value;
            ClearImages();
            editor.TextArea.TextView.Redraw();
        }
    }

    /// <summary>Optional host image source, including native vector DrawingImage. Returned disposable images are owned by the editor.</summary>
    public Func<string, IImage?>? MediaResolver
    {
        get => mediaResolver;
        set
        {
            if (mediaResolver == value) return;
            mediaResolver = value;
            ClearImages();
            editor.TextArea.TextView.Redraw();
        }
    }

    public RenderAsEdit()
    {
        editor = new TextCanvas(useCodeFontFallback: false)
        {
            IsReadOnly = false,
            ShowLineNumbers = false,
            FontSize = 14,
            WordWrap = true,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(18, 12, 18, 20)
        };
        editor.Bind(AvaloniaEdit.TextEditor.FontFamilyProperty, this.GetObservable(TextElement.FontFamilyProperty));
        var view = editor.TextArea.TextView;
        view.ElementGenerators.Add(new Markers(this));
        view.LineTransformers.Add(new Appearance(this));
        view.BackgroundRenderers.Add(new BlockBackground(this));
        editor.TextArea.Caret.PositionChanged += (_, _) => QueueRevealUpdate();
        editor.TextArea.PropertyChanged += (_, change) =>
        {
            if (change.Property == IsKeyboardFocusWithinProperty) QueueRevealUpdate();
        };
        editor.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (commitPendingEdit is not null && e.Source is Visual source
                && source is not MarkdownTableView.TableFrame
                && source.FindAncestorOfType<MarkdownTableView.TableFrame>() is null)
                CommitPendingEdit();
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        editor.TextChanged += (_, _) =>
        {
            if (loadingText) return;
            RefreshProjection();
            publishingText = true;
            try { SetCurrentValue(TextProperty, editor.Text); }
            finally { publishingText = false; }
            StateChanged?.Invoke();
        };
        var menu = new ContextMenu();
        AddMenuItem(ControlText.Get("edit.undo"), Undo, () => CanUndo);
        AddMenuItem(ControlText.Get("edit.redo"), Redo, () => CanRedo);
        AddMenuItem(ControlText.Get("edit.cut"), editor.Cut, () => !IsReadOnly && editor.SelectionLength > 0);
        AddMenuItem(ControlText.Get("edit.copy"), editor.Copy, () => editor.SelectionLength > 0);
        AddMenuItem(ControlText.Get("edit.paste"), editor.Paste, () => !IsReadOnly);
        AddMenuItem(ControlText.Get("edit.selectAll"), editor.SelectAll, () => true);
        editor.ContextMenu = menu;

        void AddMenuItem(string label, Action execute, Func<bool> enabled)
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => execute();
            menu.Opening += (_, _) => item.IsEnabled = enabled();
            menu.Items.Add(item);
        }

        SizeChanged += (_, e) =>
        {
            if (!ShowSource && (tableSpecs.Count > 0 || pictures.Count > 0 || replacements.Any(mark => mark.CodeFence is { DiagramEnd: >= 0 })) &&
                Math.Abs(e.NewSize.Width - lastLayoutWidth) > 8)
            {
                CommitPendingEdit();
                lastLayoutWidth = e.NewSize.Width;
                tableViews.Clear();
                view.Redraw();
            }
        };
        AddHandler(KeyDownEvent, (_, args) =>
        {
            var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            if (args.KeyModifiers != modifier) return;
            if (args.Key == Key.A && !ShowSource && args.Source is Visual textSource
                && (textSource == editor.TextArea || editor.TextArea.IsVisualAncestorOf(textSource))
                && textSource is not TextBox && textSource.FindAncestorOfType<TextBox>() is null
                && TrySelectCodeBody())
            {
                args.Handled = true;
            }
            else if (args.Key == Key.S && !IsReadOnly && SaveRequested is not null)
            {
                args.Handled = true;
                CommitPendingEdit();
                SaveRequested?.Invoke();
            }
            else if (args.Key == Key.F && FindRequested is not null)
            {
                args.Handled = true;
                FindRequested?.Invoke();
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        ActualThemeVariantChanged += (_, _) => { CommitPendingEdit(); pendingTableCell = null; tableViews.Clear(); view.Redraw(); };
        AttachedToVisualTree += (_, _) =>
        {
            lastLayoutWidth = Bounds.Width;
            RefreshProjection();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            revealLine = 0;
            commitPendingEdit = null;
            pendingTableCell = null;
            revision++;
            ClearBlockCollapses();
            diagramCache.Clear();
            ClearImages();
            tableViews.Clear();
            foreach (var block in snippets) block.Dispose();
            snippets = [];
            codeCache.Clear();
            codeCacheWeight = 0;
        };
        Content = editor;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (editor is null) return;
        if (change.Property == TextProperty && !publishingText)
        {
            if (!loadingSections) sectionStarts = [];
            var value = Text ?? "";
            if (editor.Text == value) return;
            commitPendingEdit = null;
            pendingTableCell = null;
            editingDiagram = null;
            diagramCache.Clear();
            codeCache.Clear();
            codeCacheWeight = 0;
            revision++;
            loadingText = true;
            try { editor.Text = value; }
            finally { loadingText = false; }
            RefreshProjection();
            if (IsReadOnly && !loadingSections)
            {
                editor.Select(0, 0);
                editor.ScrollToHome();
            }
            StateChanged?.Invoke();
        }
        else if (change.Property == ShowSourceLineNumbersProperty)
        {
            editor.ShowLineNumbers = ShowSource && ShowSourceLineNumbers;
        }
        else if (change.Property == ShowSourceProperty || change.Property == IsReadOnlyProperty || change.Property == ShowYamlFrontMatterProperty || change.Property == CompactProperty)
        {
            CommitPendingEdit();
            pendingTableCell = null;
            if (change.Property == IsReadOnlyProperty && IsReadOnly) editingDiagram = null;
            editor.Padding = Compact ? new Thickness(6, 4, 6, 6) : new Thickness(18, 12, 18, 20);
            editor.FontSize = Compact ? 13 : 14;
            editor.IsReadOnly = IsReadOnly;
            editor.ShowLineNumbers = ShowSource && ShowSourceLineNumbers;
            editor.SetDocumentSyntax(ShowSource ? "document.md" : null);
            RefreshProjection();
            StateChanged?.Invoke();
        }
    }

#if DEBUG
    public bool HasPendingEdit => commitPendingEdit != null;
#endif
    public void CommitPendingEdit() => commitPendingEdit?.Invoke();
    public void Undo() { if (!IsReadOnly) { CommitPendingEdit(); if (editor.CanUndo) editor.Undo(); } }
    public void Redo() { if (!IsReadOnly) { CommitPendingEdit(); if (editor.CanRedo) editor.Redo(); } }
    public void FocusEditor() => editor.TextArea.Focus();
    public void OpenFind() { CommitPendingEdit(); editor.OpenFind(); }

    /// <summary>Moves to a line in the shared document without changing the selected presentation.</summary>
    public void RevealLine(int line)
    {
        line = Math.Clamp(line, 1, editor.Document.LineCount);
        var offset = editor.Document.GetLineByNumber(line).Offset;
        HighlightMatch(offset, 0);
        editor.CaretOffset = offset;
    }

    private bool TrySelectCodeBody()
    {
        var caret = editor.CaretOffset;
        var fence = replacements.Select(mark => mark.CodeFence).FirstOrDefault(block => block is not null &&
            block.BodyStart < block.BodyEnd && block.BodyStart <= caret && caret <= block.BodyEnd);
        if (fence is null) return false;
        if (replacements.Any(mark => mark.CodeFence == fence && mark.End == fence.DiagramEnd)) return false;
        var length = fence.BodyEnd - fence.BodyStart;
        if (editor.SelectionStart == fence.BodyStart && editor.SelectionLength == length)
            return false; // Repeated Select All falls through to the entire document.
        editor.Select(fence.BodyStart, length);
        return true;
    }

    /// <summary>Loads one selectable read-only document. Each section is parsed independently at a line boundary.</summary>
    public void SetReadOnlyDocument(string text, IReadOnlyList<int> sectionOffsets)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(sectionOffsets);
        var starts = sectionOffsets.ToArray();
        var previous = 0;
        foreach (var start in starts)
        {
            if (start <= previous || start >= text.Length || text[start - 1] != '\n')
                throw new ArgumentException("Section offsets must be increasing starts of noninitial lines.", nameof(sectionOffsets));
            previous = start;
        }
        IsReadOnly = true;
        editingDiagram = null;
        sectionStarts = starts;
        loadingSections = true;
        try
        {
            if (Text == text) RefreshProjection();
            else SetCurrentValue(TextProperty, text);
        }
        finally { loadingSections = false; }
        editor.Select(0, 0);
        editor.ScrollToHome();
    }

    /// <summary>Get the length of the optional leading YAML block, including its closing line ending.</summary>
    public static int GetYamlFrontMatterLength(string text) => MarkdownLayout.FrontMatterEnd(text);

    public IReadOnlyList<(int Offset, int Length)> FindAll(string query)
    {
        if (string.IsNullOrEmpty(query)) return [];
        var text = editor.Text;
        var results = new List<(int, int)>();
        var idx = 0;
        while ((idx = text.IndexOf(query, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            results.Add((idx, query.Length));
            idx += Math.Max(1, query.Length);
        }
        return results;
    }

    public void HighlightMatch(int offset, int length)
    {
        if (offset < 0 || length < 0 || offset > editor.Document.TextLength - length) return;
        // A document match can point inside collapsed lines, including in a read-only transcript.
        // Reveal just that diagram before asking AvaloniaEdit to scroll to the source offset.
        if (!ShowSource && replacements.FirstOrDefault(mark => IsDiagramPreview(mark) &&
            offset >= mark.Start && offset < mark.End) is { } diagram)
        {
            editingDiagram = editor.Document.CreateAnchor(diagram.Start);
            RefreshProjection();
        }
        editor.Select(offset, length);
        var loc = editor.Document.GetLocation(offset);
        editor.ScrollTo(loc.Line, loc.Column);
    }

    private void RefreshProjection()
    {
        revision++;
        commitPendingEdit = null;
        tableViews.Clear();
        ClearBlockCollapses();
        Rebuild();
        ApplyBlockCollapses();
        editor.TextArea.TextView.Redraw();
        QueueRevealUpdate();
    }

    private void QueueRevealUpdate()
    {
        if (revealQueued) return;
        revealQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            revealQueued = false;
            if (!this.IsAttachedToVisualTree()) return;
            var next = !ShowSource && !IsReadOnly && editor.TextArea.IsKeyboardFocusWithin
                ? editor.Document.GetLineByOffset(editor.CaretOffset).LineNumber : 0;
            if (next == revealLine) return;
            var previous = revealLine;
            revealLine = next;
            RedrawLine(previous);
            RedrawLine(next);
        }, DispatcherPriority.Input);

        void RedrawLine(int lineNumber)
        {
            if (lineNumber <= 0 || lineNumber > editor.Document.LineCount) return;
            var line = editor.Document.GetLineByNumber(lineNumber);
            editor.TextArea.TextView.Redraw(line.Offset, line.TotalLength);
        }
    }

    private void ClearImages()
    {
        var disposed = new HashSet<IDisposable>(ReferenceEqualityComparer.Instance);
        foreach (var image in pictures.Values)
            if (image is IDisposable resource && disposed.Add(resource)) resource.Dispose();
        pictures.Clear();
    }

    private void ClearBlockCollapses()
    {
        foreach (var section in collapsedBlocks)
        {
            try { section.Uncollapse(); }
            catch { }
        }
        collapsedBlocks.Clear();
    }

    private static bool IsDiagramPreview(MarkdownLayout.Mark mark) =>
        mark.CodeFence is { DiagramEnd: >= 0 } fence && mark.End == fence.DiagramEnd;

    private void ApplyBlockCollapses()
    {
        var doc = editor.Document;
        var view = editor.TextArea.TextView;
        if (doc is null || doc.TextLength == 0) return;

        foreach (var spec in tableSpecs)
        {
            if (spec.Rows.Count < 2) continue;
            var secondOffset = Math.Clamp(spec.Rows[1].Start, 0, doc.TextLength);
            var lastOffset = Math.Clamp(spec.Rows[^1].Start, 0, doc.TextLength);
            var startLine = doc.GetLineByOffset(secondOffset);
            var endLine = doc.GetLineByOffset(lastOffset);
            if (endLine.LineNumber >= startLine.LineNumber)
                collapsedBlocks.Add(view.CollapseLines(startLine, endLine));
        }
        foreach (var marker in replacements)
        {
            if (!IsDiagramPreview(marker) || marker.CodeFence is not { } fence) continue;
            var startLine = doc.GetLineByOffset(fence.BodyStart);
            var endLine = doc.GetLineByOffset(fence.DiagramEnd);
            if (startLine.LineNumber <= endLine.LineNumber)
                collapsedBlocks.Add(view.CollapseLines(startLine, endLine));
        }
    }

    private void Rebuild()
    {
        var text = editor.Text;
        foreach (var block in snippets) block.Dispose();
        if (ShowSource)
        {
            snippets = [];
            styled = [];
            styledEndPrefix = [];
            replacements = [];
            tableSpecs = [];
            return;
        }
        var (layout, specs) = sectionStarts.Length == 0
            ? MarkdownLayout.ParseWithTables(text, ShowYamlFrontMatter)
            : MarkdownLayout.ParseSections(text, ShowYamlFrontMatter, sectionStarts);
        tableSpecs = specs;
        var editingOffset = editingDiagram is { IsDeleted: false } anchor ? anchor.Offset : -1;
        var caret = editor.CaretOffset;
        var activeDiagram = layout.FirstOrDefault(mark => mark.CodeFence is { DiagramEnd: >= 0 } fence &&
            (mark.Start == editingOffset || !IsReadOnly && caret >= fence.BodyStart && caret < fence.DiagramEnd));
        if (activeDiagram is not null && activeDiagram.Start != editingOffset)
            editingDiagram = editor.Document.CreateAnchor(activeDiagram.Start);
        else if (activeDiagram is null) editingDiagram = null;
        snippets = layout.Where(mark => mark.Language is not null)
            .Select(mark => MarkdownCodeBlock.Create(text, mark)).OfType<MarkdownCodeBlock>().ToArray();
        styled = layout.Where(mark => mark.Replacement is null).ToArray();
        styledEndPrefix = new int[styled.Count];
        var furthestEnd = 0;
        for (var i = 0; i < styled.Count; i++)
            styledEndPrefix[i] = furthestEnd = Math.Max(furthestEnd, styled[i].End);
        var end = -1;
        replacements = layout.Where(mark => mark.Replacement is not null).Select(mark =>
            mark.CodeFence is { DiagramEnd: >= 0 } fence && mark != activeDiagram ? mark with { End = fence.DiagramEnd } : mark).Where(mark =>
        {
            if (mark.Start < end) return false;
            end = mark.End;
            return true;
        }).ToArray();
    }

    private int FirstStyleAfter(int offset)
    {
        var lo = 0;
        var hi = styledEndPrefix.Length;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (styledEndPrefix[mid] <= offset) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    private SyntaxSpan[]? CachedCode(string language, string text) => codeCache.GetValueOrDefault((language, text));

    private void PublishCode(string language, string text, SyntaxSpan[] spans, int start, int end)
    {
        // Reuse unchanged snippet results after a Markdown reparse, with a bounded per-document cache.
        var weight = text.Length * sizeof(char) + spans.Length * 12;
        if (weight <= 512 * 1024 && !codeCache.ContainsKey((language, text)))
        {
            if (codeCache.Count >= 64 || codeCacheWeight + weight > 1024 * 1024)
            {
                codeCache.Clear();
                codeCacheWeight = 0;
            }
            codeCache.Add((language, text), spans);
            codeCacheWeight += weight;
        }
        editor.TextArea.TextView.Redraw(start, end - start);
    }

    private MarkdownLayout.Mark? Marker(int at)
    {
        var lo = 0;
        var hi = replacements.Length;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (replacements[mid].Start < at) lo = mid + 1; else hi = mid;
        }
        while (lo < replacements.Length)
        {
            var mark = replacements[lo++];
            if (mark.RevealOnCaret && revealLine != 0 && !ShowSource && !IsReadOnly &&
                editor.Document.GetLineByOffset(mark.Start).LineNumber == revealLine) continue;
            return mark;
        }
        return null;
    }

    private IBrush Brush(string key, IBrush fallback) => this.TryFindResource(key, ActualThemeVariant, out var resource)
        && resource is IBrush brush ? brush : fallback;

    private static (string Role, string Label, FluentIcons.Common.Icon Icon) AlertStyle(MarkdownLayout.Alert alert) => alert switch
    {
        MarkdownLayout.Alert.Tip => ("Success", ControlText.Get("alert.tip"), FluentIcons.Common.Icon.Lightbulb),
        MarkdownLayout.Alert.Important => ("Info", ControlText.Get("alert.important"), FluentIcons.Common.Icon.Important),
        MarkdownLayout.Alert.Warning => ("Warning", ControlText.Get("alert.warning"), FluentIcons.Common.Icon.Warning),
        MarkdownLayout.Alert.Caution => ("Danger", ControlText.Get("alert.caution"), FluentIcons.Common.Icon.Warning),
        _ => ("Info", ControlText.Get("alert.note"), FluentIcons.Common.Icon.Info)
    };

    private static Border CalloutHeader(MarkdownLayout.Alert alert)
    {
        var (role, label, glyph) = AlertStyle(alert);
        var icon = new FluentIcon { Icon = glyph, FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
        icon.Bind(ForegroundProperty, new DynamicResourceExtension(role + "IconBrush"));
        var text = new TextBlock { Text = label, FontWeight = FontWeight.SemiBold, FontSize = 12 };
        text.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(role + "FgBrush"));
        var header = new Border { Padding = new Thickness(8, 2, 6, 2),
            IsHitTestVisible = false, Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { icon, text } } };
        return header;
    }

    private Control CreateFenceHeader(MarkdownLayout.Fence fence)
    {
        var label = fence.Language.Length == 0 ? ControlText.Get("code.plainText") : fence.Language;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        if (IsReadOnly)
        {
            var languageLabel = new TextBlock { Text = label, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0) };
            languageLabel.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("FgSecondaryBrush"));
            row.Children.Add(languageLabel);
        }
        else
        {
            var language = FenceButton(label, ControlText.Format("code.language", label));
            var input = new TextBox { Text = fence.Language, PlaceholderText = ControlText.Get("code.languagePlaceholder"), MinWidth = 150, MaxLength = 80,
                CornerRadius = new CornerRadius(0) };
            AutomationProperties.SetName(input, ControlText.Get("code.languageId"));
            var apply = FenceButton(ControlText.Get("code.apply"), ControlText.Get("code.applyLanguage"));
            var flyout = new Flyout { Placement = PlacementMode.BottomEdgeAlignedLeft,
                Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { input, apply } } };
            var currentRevision = revision;
            void Validate() => apply.IsEnabled = ValidFenceLanguage(input.Text?.Trim() ?? "");
            void Apply()
            {
                var next = input.Text?.Trim() ?? "";
                if (!ValidFenceLanguage(next)) return;
                flyout.Hide();
                if (revision == currentRevision && !IsReadOnly && !ShowSource && next != fence.Language)
                    editor.Document.Replace(fence.LanguageStart, fence.LanguageEnd - fence.LanguageStart, next);
            }
            flyout.Opened += (_, _) => { input.Text = fence.Language; Validate(); input.Focus(); input.SelectAll(); };
            input.TextChanged += (_, _) => Validate();
            input.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) { e.Handled = true; Apply(); }
                else if (e.Key == Key.Escape) { e.Handled = true; flyout.Hide(); }
            };
            apply.Click += (_, _) => Apply();
            language.Flyout = flyout;
            row.Children.Add(language);
        }

        var actions = FenceButton("⋯", ControlText.Get("code.actions"));
        var copy = FenceButton(ControlText.Get("code.copy"), ControlText.Get("code.copy"));
        var edit = FenceButton(ControlText.Get("code.edit"), ControlText.Get("code.edit"));
        var commands = new StackPanel { Spacing = 2, Children = { copy } };
        if (!IsReadOnly) commands.Children.Add(edit);
        var menu = new Flyout { Placement = PlacementMode.BottomEdgeAlignedLeft, Content = commands };
        var actionRevision = revision;
        copy.Click += async (_, _) =>
        {
            if (revision != actionRevision || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
            menu.Hide();
            await clipboard.SetTextAsync(editor.Document.GetText(fence.BodyStart, fence.BodyEnd - fence.BodyStart));
        };
        edit.Click += (_, _) =>
        {
            if (revision != actionRevision || IsReadOnly) return;
            menu.Hide();
            editor.TextArea.Focus();
            editor.Select(fence.BodyStart, 0);
            editor.CaretOffset = fence.BodyStart;
        };
        actions.Flyout = menu;
        row.Children.Add(actions);
        if (fence.DiagramEnd >= 0)
        {
            var preview = FenceButton(ControlText.Get("mermaid.preview"), ControlText.Get("mermaid.previewName"));
            preview.Click += (_, _) =>
            {
                if (revision != actionRevision || ShowSource) return;
                editingDiagram = null;
                editor.Select(fence.LanguageStart, 0);
                editor.CaretOffset = fence.LanguageStart;
                RefreshProjection();
                KeepDiagramInView(fence.LanguageStart);
            };
            row.Children.Add(preview);
        }
        return new Border { Padding = new Thickness(2, 1), Child = row };
    }

    private Control CreateDiagram(MarkdownLayout.Mark marker, MarkdownLayout.Fence fence)
    {
        var currentRevision = revision;
        var length = fence.BodyEnd - fence.BodyStart;
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children =
        {
            new TextBlock { Text = "Mermaid", FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 0) }
        } };
        var toggle = FenceButton(IsReadOnly ? ControlText.Get("mermaid.viewSource") : ControlText.Get("mermaid.edit"), IsReadOnly ? ControlText.Get("mermaid.viewSourceName") : ControlText.Get("mermaid.editName"));
        toggle.Click += (_, _) =>
        {
            if (currentRevision != revision || ShowSource) return;
            editingDiagram = editor.Document.CreateAnchor(marker.Start);
            RefreshProjection();
            editor.TextArea.Focus();
            editor.Select(fence.BodyStart, 0);
            editor.CaretOffset = fence.BodyStart;
            KeepDiagramInView(fence.BodyStart);
        };
        header.Children.Add(toggle);

        MarkdownMermaid.Preview preview;
        if (length > MarkdownMermaid.MaxSourceLength) preview = new(null, ControlText.Get("mermaid.tooLarge"));
        else
        {
            var source = editor.Document.GetText(fence.BodyStart, length);
            if (!diagramCache.TryGetValue(source, out preview!))
            {
                preview = MarkdownMermaid.Build(source);
                if (diagramCache.Count >= 32) diagramCache.Clear();
                diagramCache.Add(source, preview);
            }
        }
        var foreground = Brush("FgDefaultBrush", editor.Foreground ?? Brushes.Gray);
        var secondary = Brush("FgSecondaryBrush", foreground);
        var border = Brush("BorderDefaultBrush", Brushes.Gray);
        var surface = Brush("BgSurfaceBrush", editor.Background ?? Brushes.Transparent);
        var groupFill = Brush("BgSurfaceSubtleBrush", surface);
        var accent = Brush("AccentBrush", Brushes.SteelBlue);
        Control body;
        if (preview.Graph is { } graph)
        {
            var canvas = new MarkdownMermaid.Canvas(preview, editor.FontFamily, foreground, secondary, surface,
                groupFill, secondary, accent) { Width = graph.Width, Height = graph.Height };
            AutomationProperties.SetName(canvas, ControlText.Format("mermaid.summary", (preview.StateDiagram ? ControlText.Get("mermaid.stateDiagram") : ControlText.Get("mermaid.flowchart")), graph.Nodes.Count, graph.Edges.Count));
            body = new ScrollViewer { Content = canvas, MaxHeight = 360, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        }
        else
        {
            body = new TextBlock { Text = preview.Error, Foreground = secondary, FontSize = 12,
                Margin = new Thickness(6, 3), TextWrapping = TextWrapping.Wrap };
        }
        var width = Bounds.Width > 0 ? Bounds.Width : 520;
        return new Border { Width = Math.Max(1, width - editor.Padding.Left - editor.Padding.Right - 23), BorderBrush = border,
            BorderThickness = new Thickness(1), Child = new StackPanel { Children = { header, body } } };
    }

    private void KeepDiagramInView(int offset)
    {
        var location = editor.Document.GetLocation(offset);
        editor.ScrollTo(location.Line, location.Column);
    }

    private static Button FenceButton(string text, string accessibleName)
    {
        var button = new Button { Content = text, Height = 23, MinHeight = 0, MinWidth = 0,
            FontSize = 11, Padding = new Thickness(6, 1), CornerRadius = new CornerRadius(0),
            Classes = { "contentButton", "buttonQuiet", "flat" } };
        AutomationProperties.SetName(button, accessibleName);
        return button;
    }

    private static bool ValidFenceLanguage(string text) => text.Length <= 80 &&
        text.All(c => char.IsAsciiLetterOrDigit(c) || c is '#' or '+' or '.' or '_' or '-');

    private Control CreateTaskToggle(int offset, bool isChecked)
    {
        var toggle = new CheckBox
        {
            IsChecked = isChecked, IsEnabled = !IsReadOnly, MinWidth = 0, MinHeight = 0,
            Height = 19, Padding = new Thickness(0), Margin = new Thickness(0, 0, 3, 0), CornerRadius = new CornerRadius(0)
        };
        var line = editor.Document.GetLineByOffset(offset);
        var label = editor.Document.GetText(offset + 3, Math.Min(line.EndOffset - offset - 3, 100)).Trim();
        AutomationProperties.SetName(toggle, label.Length == 0 ? ControlText.Get("markdown.task") : ControlText.Format("markdown.taskNamed", label));
        var currentRevision = revision;
        toggle.IsCheckedChanged += (_, _) =>
        {
            if (revision != currentRevision || IsReadOnly || ShowSource) return;
            var document = editor.Document;
            var marker = document.GetCharAt(offset + 1);
            var next = toggle.IsChecked == true ? "x" : " ";
            if (marker != next[0]) document.Replace(offset + 1, 1, next);
        };
        return toggle;
    }

    private sealed class MarkdownDocumentPeer : ControlAutomationPeer, IValueProvider
    {
        private readonly RenderAsEdit owner;

        internal MarkdownDocumentPeer(RenderAsEdit owner) : base(owner)
        {
            this.owner = owner;
            owner.PropertyChanged += (_, e) =>
            {
                if (e.Property == TextProperty)
                    RaisePropertyChangedEvent(ValuePatternIdentifiers.ValueProperty, e.OldValue, e.NewValue);
                else if (e.Property == IsReadOnlyProperty)
                    RaisePropertyChangedEvent(ValuePatternIdentifiers.IsReadOnlyProperty, e.OldValue, e.NewValue);
            };
        }

        protected override string GetClassNameCore() => nameof(RenderAsEdit);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Document;
        protected override string GetNameCore() => base.GetNameCore() is { Length: > 0 } name ? name : "Markdown";
        public bool IsReadOnly => owner.IsReadOnly;
        public string Value => owner.Text;
        public void SetValue(string? value)
        {
            if (IsReadOnly || !owner.IsEffectivelyEnabled) throw new InvalidOperationException("The Markdown document is read-only or disabled.");
            owner.CommitPendingEdit();
            var document = owner.editor.Document;
            document.Replace(0, document.TextLength, value ?? "");
        }
    }

    private sealed class Markers(RenderAsEdit owner) : VisualLineElementGenerator
    {
        public override int GetFirstInterestedOffset(int startOffset) => owner.Marker(startOffset)?.Start ?? -1;
        public override VisualLineElement? ConstructElement(int offset)
        {
            var marker = owner.Marker(offset);
            if (marker is null || marker.Start != offset) return null;
            if (marker.TableIndex >= 0 && marker.TableIndex < owner.tableSpecs.Count)
            {
                var width = owner.Bounds.Width > 0 ? owner.Bounds.Width : 520;
                var revision = owner.revision;
                var initialEditCell = -1;
                if (owner.pendingTableCell is { } pending && pending.TableIndex == marker.TableIndex)
                {
                    initialEditCell = pending.CellIndex;
                    owner.pendingTableCell = null;
                }
                if (initialEditCell >= 0 || !owner.tableViews.TryGetValue(marker.TableIndex, out var tableControl))
                {
                    tableControl = MarkdownTableView.Build(
                        owner.editor.Text,
                        owner.tableSpecs[marker.TableIndex],
                        Math.Max(1, width - owner.editor.Padding.Left - owner.editor.Padding.Right - 18),
                        owner.Compact,
                        owner.IsReadOnly ? null : (start, end, text, nextCell) =>
                        {
                            if (owner.revision == revision)
                            {
                                if (nextCell >= 0) owner.pendingTableCell = (marker.TableIndex, nextCell);
                                owner.editor.Document.Replace(start, end - start, text);
                            }
                        },
                        commit => { if (owner.revision == revision) owner.commitPendingEdit = commit; },
                        owner.CommitPendingEdit,
                        initialEditCell);
                    if (!owner.IsReadOnly) owner.tableViews[marker.TableIndex] = tableControl;
                }
                return new InlineObjectElement(marker.End - marker.Start, tableControl);
            }
            if (IsDiagramPreview(marker) && marker.CodeFence is { } diagram)
                return new InlineObjectElement(marker.End - marker.Start, owner.CreateDiagram(marker, diagram));
            if (marker.End > CurrentContext.VisualLine.LastDocumentLine.EndOffset) return null;
            if (marker.TaskChecked is { } isChecked)
                return new InlineObjectElement(marker.End - marker.Start, owner.CreateTaskToggle(marker.Start, isChecked));
            if (marker.CodeFence is { } fence)
                return new InlineObjectElement(marker.End - marker.Start, owner.CreateFenceHeader(fence));
            if (marker.CalloutHeader && marker.Callout is { } callout)
                return new InlineObjectElement(marker.End - marker.Start, CalloutHeader(callout));
            if (marker.Image is { } url)
            {
                var alt = string.IsNullOrWhiteSpace(marker.Alt) ? ControlText.Get("markdown.image") : marker.Alt;
                if (url.StartsWith("heron-icon:", StringComparison.OrdinalIgnoreCase))
                {
                    var id = url["heron-icon:".Length..];
                    if (Enum.GetNames<AIToolIconKind>().Any(name => name.Equals(id, StringComparison.OrdinalIgnoreCase))
                        && Enum.TryParse<AIToolIconKind>(id, true, out var kind))
                    {
                        var icon = new MarkdownIcon { Child = AIToolIcons.Create(AIToolIcons.Get(kind), 16), IsHitTestVisible = false };
                        AutomationProperties.SetName(icon, alt);
                        return new InlineObjectElement(marker.End - marker.Start, icon);
                    }
                    return new FormattedTextElement(ControlText.Format("markdown.iconMissing", alt), marker.End - marker.Start);
                }
                if (!owner.pictures.TryGetValue(url, out var picture) && owner.pictures.Count < 24)
                    owner.pictures[url] = picture = owner.mediaResolver?.Invoke(url) ?? owner.imageResolver?.Invoke(url);
                if (picture is not null)
                {
                    var available = owner.Bounds.Width > 0
                        ? Math.Max(1, owner.Bounds.Width - owner.editor.Padding.Left - owner.editor.Padding.Right - 18) : 420;
                    var image = new Image
                    {
                        Source = picture,
                        MaxWidth = Math.Min(560, available), MaxHeight = 340,
                        Stretch = Stretch.Uniform,
                        StretchDirection = StretchDirection.DownOnly, IsHitTestVisible = false
                    };
                    AutomationProperties.SetName(image, alt);
                    return new InlineObjectElement(marker.End - marker.Start, image);
                }
                return new FormattedTextElement(ControlText.Format("markdown.imageNotLoaded", alt), marker.End - marker.Start);
            }
            return new FormattedTextElement(marker.Replacement!, marker.End - marker.Start);
        }
    }

    private sealed class MarkdownIcon : Border
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new IconPeer(this);

        private sealed class IconPeer(MarkdownIcon owner) : ControlAutomationPeer(owner)
        {
            protected override string GetClassNameCore() => nameof(MarkdownIcon);
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
        }
    }

    private sealed class BlockBackground(RenderAsEdit owner) : IBackgroundRenderer
    {
        public KnownLayer Layer => KnownLayer.Background;

        public void Draw(TextView view, DrawingContext drawing)
        {
            if (!view.VisualLinesValid) return;
            foreach (var line in view.VisualLines)
            {
                var start = line.FirstDocumentLine.Offset;
                var end = line.LastDocumentLine.EndOffset;
                MarkdownLayout.Alert? alert = null;
                var code = false;
                for (var i = owner.FirstStyleAfter(start); i < owner.styled.Count && owner.styled[i].Start <= end; i++)
                {
                    var mark = owner.styled[i];
                    if (mark.Callout is { } value) alert = value;
                    code |= mark.CodeBlock;
                }
                if (alert is null && !code) continue;
                var top = line.VisualTop - view.VerticalOffset;
                var width = Math.Max(0, view.Bounds.Width - 2);
                if (code)
                {
                    drawing.FillRectangle(owner.Brush("BgSurfaceSubtleBrush", Brushes.Transparent), new Rect(0, top, width, line.Height));
                    continue;
                }
                if (alert is not { } callout) continue;
                var (role, _, _) = AlertStyle(callout);
                drawing.FillRectangle(owner.Brush(role + "BgBrush", Brushes.Transparent), new Rect(0, top, width, line.Height));
                drawing.FillRectangle(owner.Brush(role + "IconBrush", Brushes.Transparent), new Rect(0, top, 2, line.Height));
            }
        }
    }

    private sealed class Appearance(RenderAsEdit owner) : DocumentColorizingTransformer
    {
        protected override void ColorizeLine(DocumentLine line)
        {
            for (var i = owner.FirstStyleAfter(line.Offset); i < owner.styled.Count; i++)
            {
                var mark = owner.styled[i];
                if (mark.Start >= line.EndOffset) break;
                var start = Math.Max(mark.Start, line.Offset);
                var end = Math.Min(mark.End, line.EndOffset);
                if (end <= start) continue;
                ChangeLinePart(start, end, element =>
                {
                    var props = element.TextRunProperties;
                    var font = props.Typeface;
                    if (mark.FrontMatterLabel)
                    {
                        props.SetFontRenderingEmSize(11.5);
                        props.SetTypeface(new Typeface(CodeFonts.Mono, FontStyle.Normal, FontWeight.SemiBold, font.Stretch));
                        props.SetForegroundBrush(owner.Brush("FgMetaBrush", Brushes.Gray));
                    }
                    if (mark.FrontMatter)
                    {
                        props.SetFontRenderingEmSize(12.5);
                        props.SetForegroundBrush(owner.Brush("FgSecondaryBrush", Brushes.Gray));
                        props.SetBackgroundBrush(owner.Brush("BgSurfaceSubtleBrush", Brushes.Transparent));
                    }
                    if (mark.FrontMatterKey)
                    {
                        props.SetFontRenderingEmSize(12.5);
                        props.SetTypeface(new Typeface(CodeFonts.Mono, FontStyle.Normal, FontWeight.SemiBold, font.Stretch));
                        props.SetForegroundBrush(owner.Brush("FgLinkBrush", Brushes.Teal));
                        props.SetBackgroundBrush(owner.Brush("BgSurfaceSubtleBrush", Brushes.Transparent));
                    }
                    if (mark.Heading > 0)
                    {
                        props.SetFontRenderingEmSize(mark.Heading switch { 1 => 24, 2 => 20, 3 => 17, _ => 15.5 });
                        props.SetForegroundBrush(owner.Brush("FgPrimaryBrush", Brushes.Black));
                    }
                    if (mark.Bold || mark.Italic || mark.Code)
                        props.SetTypeface(new Typeface(mark.Code ? CodeFonts.Mono : font.FontFamily,
                            mark.Italic ? FontStyle.Italic : font.Style,
                            mark.Bold ? FontWeight.SemiBold : font.Weight,
                            font.Stretch));
                    if (mark.Quote)
                        props.SetForegroundBrush(owner.Brush("FgSecondaryBrush", Brushes.Gray));
                    if (mark.Callout is { } alert)
                    {
                        var (role, _, _) = AlertStyle(alert);
                        props.SetForegroundBrush(owner.Brush(role + "FgBrush", Brushes.Gray));
                    }
                    if (mark.HorizontalRule)
                        props.SetForegroundBrush(owner.Brush("DividerBrush", Brushes.Gray));
                    if (mark.Code && !mark.CodeBlock)
                        props.SetBackgroundBrush(owner.Brush("BgSurfaceSubtleBrush", Brushes.Transparent));
                    if (mark.Link)
                        props.SetForegroundBrush(owner.Brush("FgLinkBrush", Brushes.Teal));
                    if (mark.Link || mark.Strike)
                        props.SetTextDecorations(mark.Strike ? TextDecorations.Strikethrough : TextDecorations.Underline);
                });
            }

            var lo = 0;
            var hi = owner.snippets.Length;
            while (lo < hi)
            {
                var mid = (lo + hi) / 2;
                if (owner.snippets[mid].Start <= line.Offset) lo = mid + 1;
                else hi = mid;
            }
            if (lo > 0 && owner.snippets[lo - 1] is { } snippet && snippet.End > line.Offset)
            {
                snippet.RequestNative(owner.CachedCode, owner.PublishCode);
                foreach (var token in snippet.OnLine(line.Offset))
                {
                    var start = Math.Max(token.Start, line.Offset);
                    var end = Math.Min(token.End, line.EndOffset);
                    if (end > start && TextSyntaxHighlighting.FindBrush(owner.editor, token.Brush, owner.ActualThemeVariant) is { } brush)
                        ChangeLinePart(start, end, element => element.TextRunProperties.SetForegroundBrush(brush));
                }
            }
        }

    }
}
