using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Heron.ClientControls.Text;

internal sealed class MarkdownLayout
{
    internal enum Alert { Note, Tip, Important, Warning, Caution }
    internal record TableRowSpec(int Start, int End, int[] Pipes);
    internal record TableSpec(int Start, int End, int ColumnCount, TableColumnAlign?[] Alignments, List<TableRowSpec> Rows);
    internal record Fence(int LanguageStart, int LanguageEnd, int BodyStart, int BodyEnd, string Language, int DiagramEnd = -1);

    internal record Mark(int Start, int End, string? Replacement = null, int Heading = 0,
        bool Bold = false, bool Italic = false, bool Code = false, bool Link = false, bool Strike = false,
        string? Language = null, string? Image = null,
        bool Quote = false, bool HorizontalRule = false,
        bool FrontMatter = false, bool FrontMatterKey = false, bool FrontMatterLabel = false,
        int TableIndex = -1, Alert? Callout = null, bool CalloutHeader = false, string? Alt = null, Fence? CodeFence = null, bool CodeBlock = false,
        bool RevealOnCaret = false, bool? TaskChecked = null);

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().UseEmphasisExtras().UseTaskLists().Build();

    internal static (IReadOnlyList<Mark> Marks, IReadOnlyList<TableSpec> Tables) ParseSections(string text, bool yamlFrontMatter, int[] starts)
    {
        var marks = new List<Mark>();
        var tables = new List<TableSpec>();
        var start = 0;
        foreach (var end in starts.Append(text.Length))
        {
            var (sectionMarks, sectionTables) = ParseWithTables(text[start..end], yamlFrontMatter && start == 0);
            foreach (var mark in sectionMarks)
                marks.Add(mark with { Start = mark.Start + start, End = mark.End + start,
                    TableIndex = mark.TableIndex < 0 ? -1 : mark.TableIndex + tables.Count,
                    CodeFence = mark.CodeFence is { } f ? f with { LanguageStart = f.LanguageStart + start,
                        LanguageEnd = f.LanguageEnd + start, BodyStart = f.BodyStart + start, BodyEnd = f.BodyEnd + start,
                        DiagramEnd = f.DiagramEnd < 0 ? -1 : f.DiagramEnd + start } : null });
            foreach (var table in sectionTables)
                tables.Add(table with { Start = table.Start + start, End = table.End + start, Rows =
                    table.Rows.Select(row => new TableRowSpec(row.Start + start, row.End + start,
                        row.Pipes.Select(pipe => pipe + start).ToArray())).ToList() });
            start = end;
        }
        return (marks, tables);
    }

    internal static int FrontMatterEnd(string text)
    {
        var offset = 0;
        string NextLine()
        {
            var end = text.IndexOf('\n', offset);
            if (end < 0) end = text.Length;
            var line = text[offset..end].Trim();
            offset = Math.Min(text.Length, end + 1);
            return line;
        }
        if (NextLine() != "---") return 0;
        while (offset < text.Length)
            if (NextLine() is "---" or "...") return offset;
        return 0;
    }

    internal static (IReadOnlyList<Mark> Marks, IReadOnlyList<TableSpec> Tables) ParseWithTables(string text, bool yamlFrontMatter)
    {
        List<Mark> marks = [];
        List<TableSpec> tables = [];
        var bodyStart = yamlFrontMatter ? FrontMatterEnd(text) : 0;
        if (bodyStart > 0) ParseFrontMatter(bodyStart);
        var body = bodyStart > 0 ? text[bodyStart..] : text;
        var tree = Markdown.Parse(body, Pipeline);
        foreach (var block in tree) Visit(block);
        return (marks.OrderBy(mark => mark.Start).ToArray(), tables);

        void ParseFrontMatter(int endOffset)
        {
            var openEnd = LineEnd(0);
            Hide(0, openEnd, "YAML");
            marks.Add(new(0, openEnd, FrontMatterLabel: true));

            var closeLineStart = LineStart(text[endOffset - 1] == '\n' ?
                endOffset - (endOffset >= 2 && text[endOffset - 2] == '\r' ? 2 : 1) : endOffset);
            var closeLineEnd = Math.Min(endOffset, LineEnd(closeLineStart));

            var pos = openEnd;
            if (pos < endOffset && text[pos] == '\r') pos++;
            if (pos < endOffset && text[pos] == '\n') pos++;

            while (pos < closeLineStart)
            {
                var le = Math.Min(closeLineStart, LineEnd(pos));
                if (le > pos)
                {
                    marks.Add(new(pos, le, FrontMatter: true));
                    var lineSpan = text.AsSpan(pos, le - pos);
                    if (lineSpan.Length > 0 && !char.IsWhiteSpace(lineSpan[0]))
                    {
                        var colon = lineSpan.IndexOf(':');
                        if (colon > 0)
                            marks.Add(new(pos, pos + colon + 1, FrontMatterKey: true));
                    }
                }
                pos = le;
                if (pos < closeLineStart && text[pos] == '\r') pos++;
                if (pos < closeLineStart && text[pos] == '\n') pos++;
            }

            if (closeLineStart > openEnd && closeLineEnd > closeLineStart)
            {
                Hide(closeLineStart, closeLineEnd, "────────────────────────────────────────");
                marks.Add(new(closeLineStart, closeLineEnd, HorizontalRule: true));
            }
        }

        void Hide(int a, int b, string replacement = "\u200B", bool revealOnCaret = false)
        {
            if (a >= 0 && b > a && b <= text.Length && text.AsSpan(a, b - a).IndexOfAny('\r', '\n') < 0)
                marks.Add(new(a, b, replacement, RevealOnCaret: revealOnCaret));
        }
        int LineEnd(int p) { while (p < text.Length && text[p] is not ('\r' or '\n')) p++; return p; }
        int LineStart(int p) { while (p > 0 && text[p - 1] is not ('\r' or '\n')) p--; return p; }
        void Visit(Block block)
        {
            var a = Math.Clamp(bodyStart + block.Span.Start, bodyStart, text.Length);
            var b = Math.Clamp(bodyStart + block.Span.End + 1, a, text.Length);
            switch (block)
            {
                case HeadingBlock heading:
                    marks.Add(new(a, b, Heading: heading.Level, Bold: true));
                    if (heading.Inline?.FirstChild is { } first && heading.Inline.LastChild is { } last)
                    {
                        if (!heading.IsSetext) Hide(a, bodyStart + first.Span.Start, revealOnCaret: true);
                        else { var marker = LineStart(b); if (marker > a) Hide(marker, b); }
                        if (!heading.IsSetext) Hide(bodyStart + last.Span.End + 1, b, revealOnCaret: true);
                    }
                    break;
                case ListItemBlock item:
                    var isTaskItem = item.FirstOrDefault() is ParagraphBlock { Inline.FirstChild: TaskList };
                    var p = a;
                    while (p < b && char.IsAsciiDigit(text[p])) p++;
                    if (p < b && text[p] is '.' or ')' or '-' or '*' or '+')
                    {
                        if (isTaskItem)
                        {
                            var markerEnd = p + 1;
                            if (markerEnd < b && text[markerEnd] == ' ') markerEnd++;
                            Hide(a, markerEnd, "\u200B", revealOnCaret: true);
                        }
                        else
                            Hide(a, p + 1, p == a ? "•" : text[a..p] + ".", revealOnCaret: true);
                    }
                    break;
                case QuoteBlock:
                    var firstLineEnd = Math.Min(b, LineEnd(a));
                    var firstLine = text.AsSpan(a, firstLineEnd - a).Trim();
                    var callout = firstLine.Length > 0 && firstLine[0] == '>' ? ParseAlert(firstLine[1..].Trim()) : null;
                    marks.Add(new(a, b, Quote: true, Callout: callout));
                    if (callout is not null)
                        marks.Add(new(a, firstLineEnd, Replacement: "", Callout: callout, CalloutHeader: true));
                    for (var line = LineStart(a); line < b;)
                    {
                        var end = LineEnd(line);
                        var prefix = line;
                        while (prefix < end && text[prefix] is ' ' or '\t') prefix++;
                        if (prefix < end && text[prefix] == '>' && (callout is null || end != firstLineEnd))
                            Hide(prefix, prefix + 1, callout is null ? "▎" : " ");
                        line = end + (end + 1 < text.Length && text[end] == '\r' && text[end + 1] == '\n' ? 2 : 1);
                    }
                    break;
                case ThematicBreakBlock:
                    Hide(a, Math.Min(b, LineEnd(a)), "────────────────────────────────────────");
                    marks.Add(new(a, Math.Min(b, LineEnd(a)), HorizontalRule: true));
                    break;
                case CodeBlock code:
                    if (code.Lines.Count > 0)
                    {
                        var final = code.Lines.Lines[code.Lines.Count - 1].Slice;
                        b = Math.Clamp(Math.Max(b, bodyStart + final.End + 1), a, text.Length);
                    }
                    marks.Add(new(a, b, Code: true, CodeBlock: true));
                    if (code is FencedCodeBlock fence)
                    {
                        var openEnd = Math.Min(b, LineEnd(a));
                        var codeStart = openEnd;
                        if (codeStart < b && text[codeStart] == '\r') codeStart++;
                        if (codeStart < b && text[codeStart] == '\n') codeStart++;
                        var lastLine = LineStart(b);
                        var fenceStart = lastLine;
                        while (fenceStart < b && text[fenceStart] is ' ' or '\t' or '>') fenceStart++;
                        var fenceCandidate = text.AsSpan(fenceStart, b - fenceStart).TrimEnd();
                        var closed = lastLine >= codeStart && lastLine > a && fenceCandidate.Length >= fence.OpeningFencedCharCount;
                        foreach (var c in fenceCandidate) closed &= c == fence.FencedChar;
                        var codeEnd = closed ? lastLine : b;
                        var languageStart = a;
                        while (languageStart < openEnd && char.IsWhiteSpace(text[languageStart])) languageStart++;
                        while (languageStart < openEnd && text[languageStart] == fence.FencedChar) languageStart++;
                        while (languageStart < openEnd && char.IsWhiteSpace(text[languageStart])) languageStart++;
                        var languageEnd = languageStart;
                        while (languageEnd < openEnd && !char.IsWhiteSpace(text[languageEnd])) languageEnd++;
                        var language = text[languageStart..languageEnd];
                        // Only collapse standalone, closed fences. A nested fence can share a line with another projection.
                        var diagramEnd = closed && block.Parent is MarkdownDocument &&
                            language.Equals("mermaid", StringComparison.OrdinalIgnoreCase) ? LineEnd(codeEnd) : -1;
                        if (openEnd > a)
                            marks.Add(new(a, openEnd, Replacement: "", CodeFence: new(languageStart, languageEnd,
                                codeStart, codeEnd, language, diagramEnd)));
                        if (codeEnd > codeStart && !string.IsNullOrWhiteSpace(fence.Info))
                            marks.Add(new(codeStart, codeEnd, Language: fence.Info));
                        if (closed) Hide(fenceStart, b);
                    }
                    break;
                case Table table:
                    TableRows(a, b, table);
                    break;
            }
            if (block is LeafBlock { Inline: { } inline }) Inlines(inline);
            if (block is ContainerBlock container) foreach (var child in container) Visit(child);
        }
        void TableRows(int a, int b, Table table)
        {
            var rows = new List<TableRowSpec>();
            for (var start = LineStart(a); start < b;)
            {
                var end = Math.Min(LineEnd(start), b);
                var pipes = Enumerable.Range(start, end - start).Where(p => text[p] == '|' && !IsEscaped(text, p, start)).ToArray();
                rows.Add(new TableRowSpec(start, end, pipes));
                start = end + 1;
                if (start < b && text[start] == '\n') start++;
            }
            if (rows.Count < 2) return;
            for (var r = 0; r < rows.Count; r++)
            {
                var row = rows[r];
                var pipes = row.Pipes;
                if (pipes.Length == 0 || text.AsSpan(row.Start, pipes[0] - row.Start).Trim().Length > 0)
                    pipes = [row.Start - 1, ..pipes];
                if (pipes[^1] < row.Start || text.AsSpan(pipes[^1] + 1, row.End - pipes[^1] - 1).Trim().Length > 0)
                    pipes = [..pipes, row.End];
                rows[r] = row with { Pipes = pipes };
            }
            var columns = rows[0].Pipes.Length - 1;
            if (columns <= 0 || rows.Any(r => r.Pipes.Length != columns + 1)) return;
            var tableIndex = tables.Count;
            tables.Add(new TableSpec(a, b, columns, table.ColumnDefinitions.Select(c => c.Alignment).ToArray(), rows));
            // Project row 0 into a native Grid table element; rows 1..N are collapsed by RenderAsEdit.
            marks.Add(new(rows[0].Start, rows[^1].End, Replacement: "\u200B", TableIndex: tableIndex));
        }
        void Inlines(ContainerInline container)
        {
            foreach (var inline in container)
            {
                var a = bodyStart + inline.Span.Start;
                var b = bodyStart + inline.Span.End + 1;
                if (a < bodyStart || b > text.Length || a >= b) continue;
                switch (inline)
                {
                    case EmphasisInline emphasis:
                        Hide(a, a + emphasis.DelimiterCount, revealOnCaret: true);
                        Hide(b - emphasis.DelimiterCount, b, revealOnCaret: true);
                        marks.Add(new(a, b, Bold: emphasis.DelimiterChar != '~' && emphasis.DelimiterCount >= 2,
                            Italic: emphasis.DelimiterChar != '~' && emphasis.DelimiterCount % 2 == 1, Strike: emphasis.DelimiterChar == '~'));
                        break;
                    case CodeInline code:
                        Hide(a, a + code.DelimiterCount, revealOnCaret: true);
                        Hide(b - code.DelimiterCount, b, revealOnCaret: true);
                        marks.Add(new(a, b, Code: true));
                        break;
                    case LinkInline { IsImage: true, Url: { Length: > 0 } url } image:
                        if (text.AsSpan(a, b - a).IndexOfAny('\r', '\n') < 0)
                            marks.Add(new(a, b, Replacement: ControlText.Get("markdown.imagePlaceholder"), Image: url, Alt: ImageAlt(image)));
                        continue;
                    case LinkInline { FirstChild: { } first, LastChild: { } last }:
                        Hide(a, bodyStart + first.Span.Start, revealOnCaret: true);
                        Hide(bodyStart + last.Span.End + 1, b, revealOnCaret: true);
                        marks.Add(new(a, b, Link: true));
                        break;
                    case TaskList task when b >= a + 3 && text[a] == '[' && text[a + 2] == ']' && text[a + 1] is ' ' or 'x' or 'X':
                        marks.Add(new(a, a + 3, Replacement: "", TaskChecked: task.Checked));
                        break;
                }
                if (inline is ContainerInline nested) Inlines(nested);
            }
        }
    }

    private static Alert? ParseAlert(ReadOnlySpan<char> value)
    {
        if (value.Equals("[!NOTE]", StringComparison.OrdinalIgnoreCase)) return Alert.Note;
        if (value.Equals("[!TIP]", StringComparison.OrdinalIgnoreCase)) return Alert.Tip;
        if (value.Equals("[!IMPORTANT]", StringComparison.OrdinalIgnoreCase)) return Alert.Important;
        if (value.Equals("[!WARNING]", StringComparison.OrdinalIgnoreCase)) return Alert.Warning;
        if (value.Equals("[!CAUTION]", StringComparison.OrdinalIgnoreCase)) return Alert.Caution;
        return null;
    }

    private static string ImageAlt(ContainerInline image)
    {
        var alt = new System.Text.StringBuilder();
        Append(image);
        return alt.ToString().Trim();

        void Append(ContainerInline container)
        {
            foreach (var inline in container)
            {
                if (inline is LiteralInline literal) alt.Append(literal.Content.ToString());
                else if (inline is CodeInline code) alt.Append(code.Content);
                else if (inline is ContainerInline nested) Append(nested);
            }
        }
    }

    internal static bool IsEscaped(string text, int offset, int lineStart = 0)
    {
        var backslashes = 0;
        while (offset > lineStart && text[--offset] == '\\') backslashes++;
        return backslashes % 2 != 0;
    }
}
