using System.Text;

namespace Heron.ClientFramework.AI;

internal sealed partial class TerminalScreen
{
    // Positions are cell boundaries in the combined history and screen buffer.
    private (int Row, int Column) _anchor, _active;
    internal bool HasSelection => _anchor != _active;
    internal void ClearSelection() => _anchor = _active = default;

    internal void Select(int row, double column, int clicks = 1, bool extend = false)
    {
        row = Math.Clamp(row, 0, Scrollback + Rows - 1);
        var line = row < Scrollback ? _history.ElementAt(row) : _screen[row - Scrollback];
        var length = Math.Min(Columns, line.Length);
        var x = Math.Clamp((int)Math.Floor(column), 0, length - 1);
        if (x > 0 && line[x].Text == "") x--;
        if (clicks >= 2)
        {
            var lines = _normal == null ? _history.Concat(_screen).ToArray() : _screen;
            var first = row;
            var last = row;
            while (first > 0 && lines[first - 1][^1].Wrap) first--;
            while (last + 1 < lines.Length && lines[last][^1].Wrap) last++;
            if (clicks >= 3)
            {
                _anchor = (first, 0);
                _active = (last, lines[last].Length);
                return;
            }
            var kind = Kind(line, x);
            _anchor = (row, x);
            _active = (row, x + 1);
            while (_anchor.Column > 0 || _anchor.Row > first)
            {
                var r = _anchor.Column > 0 ? _anchor.Row : _anchor.Row - 1;
                var c = r == _anchor.Row ? _anchor.Column - 1 : lines[r].Length - 1;
                if (Kind(lines[r], c) != kind) break;
                _anchor = (r, c);
            }
            while (_active.Column < lines[_active.Row].Length || _active.Row < last)
            {
                var r = _active.Column < lines[_active.Row].Length ? _active.Row : _active.Row + 1;
                var c = r == _active.Row ? _active.Column : 0;
                if (Kind(lines[r], c) != kind) break;
                _active = (r, c + 1);
            }
        }
        else
        {
            var width = x + 1 < length && line[x + 1].Text == "" ? 2 : 1;
            _active = (row, column < x + width * .5 ? x : x + width);
            if (!extend) _anchor = _active;
        }

        static int Kind(Cell[] line, int index)
        {
            if (index > 0 && line[index].Text == "") index--;
            var text = line[index].Text;
            if (string.IsNullOrWhiteSpace(text)) return 0;
            return char.IsLetterOrDigit(text, 0) || text == "_" ? 1 : 2;
        }
    }

    internal (int Start, int End) SelectionAt(int row, int length)
    {
        var (first, last) = _anchor.CompareTo(_active) <= 0 ? (_anchor, _active) : (_active, _anchor);
        if (row < first.Row || row > last.Row) return default;
        return (row == first.Row ? Math.Min(first.Column, length) : 0,
            row == last.Row ? Math.Min(last.Column, length) : length);
    }

    internal string CopyText(bool selectionOnly = false)
    {
        var result = new StringBuilder();
        var row = 0;
        var newLine = false;
        foreach (var line in _normal == null ? _history.Concat(_screen) : _screen)
        {
            var (start, end) = selectionOnly ? SelectionAt(row, line.Length) : (0, line.Length);
            row++;
            if (end <= start) continue;
            if (newLine) result.AppendLine();
            newLine = !line[^1].Wrap;
            while (end > start && line[end - 1].Text == null) end--;
            for (var i = start; i < end; i++) result.Append(line[i].Text ?? " ");
        }
        return selectionOnly ? result.ToString() : result.ToString().TrimEnd();
    }
}
