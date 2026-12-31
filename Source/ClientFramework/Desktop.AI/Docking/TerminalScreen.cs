using System.Text;

namespace Heron.ClientFramework.AI;

// A bounded VT screen. OSC/DCS strings are ignored, including remote title,
// hyperlink and clipboard requests. Only C# user input is written to the PTY.
internal sealed partial class TerminalScreen
{
    internal readonly record struct Cell(string? Text, int Ink, int Paper, bool Bold, bool Reverse, bool Wrap = false);
    private enum State { Text, Escape, Parameters, String, StringEscape, Charset }
    private static readonly Cell Empty = new(null, -1, -1, false, false);
    private readonly Queue<Cell[]> _history = new();
    private Cell[][] _screen = [];
    private Cell[][]? _normal;
    private int _normalX, _normalY, _savedX, _savedY;
    private int _ink = -1, _paper = -1;
    private bool _bold, _reverse, _wrap;
    private int _top, _bottom;
    private State _state;
    private readonly StringBuilder _sequence = new();
    private char _high;
    internal int X { get; private set; }
    internal int Y { get; private set; }
    internal int Columns { get; private set; }
    internal int Rows => _screen.Length;
    internal int Scrollback => _normal == null ? _history.Count : 0;
    internal bool CursorVisible { get; private set; } = true;
    internal bool ApplicationCursor { get; private set; }
    internal bool BracketedPaste { get; private set; }

    public TerminalScreen(int columns, int rows) => Resize(columns, rows);

    internal void Resize(int cols, int rows)
    {
        cols = Math.Clamp(cols, 10, 300);
        rows = Math.Clamp(rows, 2, 140);
        if (cols == Columns && rows == Rows) return;
        ClearSelection();
        var skipped = Math.Max(0, Y - rows + 1);
        if (_normal == null)
            for (var i = 0; i < skipped; i++) Remember(_screen[i]);
        _screen = ResizeBuffer(_screen, skipped);
        if (_normal != null) _normal = ResizeBuffer(_normal, 0);
        Columns = cols;
        X = Math.Min(X, cols - 1);
        Y = Math.Clamp(Y - skipped, 0, rows - 1);
        _top = 0; _bottom = rows - 1; _wrap = false;

        Cell[][] ResizeBuffer(Cell[][] old, int skip)
        {
            var result = new Cell[rows][];
            for (var r = 0; r < rows; r++)
            {
                result[r] = Blank(cols);
                if (r + skip < old.Length) Array.Copy(old[r + skip], result[r], Math.Min(old[r + skip].Length, cols));
            }
            return result;
        }
    }

    internal Cell[][] Visible(int offset) => offset <= 0 || _normal != null ? _screen :
        _history.Concat(_screen).Skip(Math.Max(0, _history.Count - offset)).Take(Rows).ToArray();

    internal void Clear()
    {
        ClearSelection();
        _history.Clear();
        for (var r = 0; r < _screen.Length; r++) _screen[r] = Blank(Columns);
        X = 0;
        Y = 0;
        _wrap = false;
    }

    internal void Write(ReadOnlySpan<char> data)
    {
        foreach (var c in data)
        {
            switch (_state)
            {
                case State.String: if (c == '\a') _state = State.Text; else if (c == '\x1b') _state = State.StringEscape; break;
                case State.StringEscape: _state = c == '\\' ? State.Text : State.String; break;
                case State.Charset: _state = State.Text; break;
                case State.Parameters:
                    if (c is >= '@' and <= '~') { Execute(c, _sequence.ToString()); _state = State.Text; }
                    else if (c == '\x1b') _state = State.Escape;
                    else if (_sequence.Length < 96) _sequence.Append(c);
                    break;
                case State.Escape:
                    _state = State.Text;
                    switch (c)
                    {
                        case '[': _sequence.Clear(); _state = State.Parameters; break;
                        case ']' or 'P' or '^' or '_': _state = State.String; break;
                        case '(' or ')' or '#' or '%': _state = State.Charset; break;
                        case '7': (_savedX, _savedY) = (X, Y); break;
                        case '8': Move(_savedX, _savedY); break;
                        case 'D': LineFeed(); break;
                        case 'E': X = 0; LineFeed(); break;
                        case 'M': if (Y == _top) ScrollDown(1); else Move(X, Y - 1); break;
                        case 'c': Reset(); break;
                    }
                    break;
                default:
                    if (char.IsHighSurrogate(c)) { _high = c; break; }
                    if (_high != 0)
                    {
                        var high = _high; _high = '\0';
                        if (char.IsLowSurrogate(c)) { Put(new string([high, c]), 2); break; }
                        Put("�", 1);
                    }
                    switch (c)
                    {
                        case '\x1b': _state = State.Escape; break;
                        case '\r': Move(0, Y); break;
                        case '\n' or '\v' or '\f': LineFeed(); break;
                        case '\b': Move(X - 1, Y); break;
                        case '\t': Move((X / 8 + 1) * 8, Y); break;
                        default:
                            if (!char.IsControl(c)) Put(c.ToString(), c is >= '\u2e80' and <= '\ud7a3' or >= '\uf900' and <= '\ufaff'
                                or >= '\uff01' and <= '\uff60' ? 2 : 1);
                            break;
                    }
                    break;
            }
        }
    }

    private void Put(string text, int width)
    {
        if (_wrap || X + width > Columns)
        {
            _screen[Y][^1] = _screen[Y][^1] with { Wrap = true };
            X = 0;
            LineFeed();
        }
        _screen[Y][X] = new Cell(text, _ink, _paper, _bold, _reverse);
        if (width == 2) _screen[Y][X + 1] = new Cell("", _ink, _paper, _bold, _reverse);
        _wrap = X + width >= Columns;
        X = Math.Min(Columns - 1, X + width);
    }

    private void Move(int x, int y) { X = Math.Clamp(x, 0, Columns - 1); Y = Math.Clamp(y, 0, Rows - 1); _wrap = false; }
    private void LineFeed() { _wrap = false; if (Y == _bottom) ScrollUp(1); else Y = Math.Min(Y + 1, Rows - 1); }
    private void Remember(Cell[] line)
    {
        _history.Enqueue(line);
        if (_history.Count <= 500) return;
        _history.Dequeue();
        if (_anchor.Row == 0 || _active.Row == 0) ClearSelection();
        else { _anchor.Row--; _active.Row--; }
    }
    private static Cell[] Blank(int columns) { var line = new Cell[columns]; Array.Fill(line, Empty); return line; }
    private void ScrollUp(int n)
    {
        if (_top != 0 || _bottom != Rows - 1 || _normal != null) ClearSelection();
        for (var i = 0; i < Math.Min(n, _bottom - _top + 1); i++)
        {
            if (_top == 0 && _bottom == Rows - 1 && _normal == null) Remember(_screen[0]);
            Array.Copy(_screen, _top + 1, _screen, _top, _bottom - _top);
            _screen[_bottom] = Blank(Columns);
        }
    }
    private void ScrollDown(int n)
    {
        ClearSelection();
        for (var i = 0; i < Math.Min(n, _bottom - _top + 1); i++)
        {
            Array.Copy(_screen, _top, _screen, _top + 1, _bottom - _top);
            _screen[_top] = Blank(Columns);
        }
    }

    private void Execute(char command, string sequence)
    {
        var privateMode = sequence.StartsWith('?');
        if (privateMode) sequence = sequence[1..];
        if (sequence.Any(c => !char.IsAsciiDigit(c) && c != ';')) return;
        var args = sequence.Split(';').Select(s => int.TryParse(s, out var n) ? Math.Clamp(n, 0, 9999) : 0).ToArray();
        int At(int i, int fallback = 1) => i < args.Length && args[i] != 0 ? args[i] : fallback;
        var n = At(0);
        if (privateMode)
        {
            if (command is not ('h' or 'l')) return;
            var enabled = command == 'h';
            foreach (var mode in args)
                switch (mode)
                {
                    case 1: ApplicationCursor = enabled; break;
                    case 25: CursorVisible = enabled; break;
                    case 47 or 1047 or 1049: Alternate(enabled); break;
                    case 2004: BracketedPaste = enabled; break;
                }
            return;
        }
        switch (command)
        {
            case 'A': Move(X, Y - n); break;
            case 'B' or 'e': Move(X, Y + n); break;
            case 'C' or 'a': Move(X + n, Y); break;
            case 'D': Move(X - n, Y); break;
            case 'E': Move(0, Y + n); break;
            case 'F': Move(0, Y - n); break;
            case 'G' or '`': Move(n - 1, Y); break;
            case 'd': Move(X, n - 1); break;
            case 'H' or 'f': Move(At(1) - 1, n - 1); break;
            case 's': (_savedX, _savedY) = (X, Y); break;
            case 'u': Move(_savedX, _savedY); break;
            case 'm': Style(args); break;
            case 'S': ScrollUp(n); break;
            case 'T': ScrollDown(n); break;
            case 'r':
                var bottom = Math.Min(Rows, At(1, Rows)) - 1;
                if (n - 1 < bottom) { _top = n - 1; _bottom = bottom; Move(0, 0); }
                break;
            case 'J':
                ClearSelection();
                if (args[0] == 3) _history.Clear();
                else if (args[0] == 2) foreach (var row in _screen) Array.Fill(row, Empty);
                else if (args[0] == 0) { Array.Fill(_screen[Y], Empty, X, Columns - X); for (var y = Y + 1; y < Rows; y++) Array.Fill(_screen[y], Empty); }
                else if (args[0] == 1) { Array.Fill(_screen[Y], Empty, 0, X + 1); for (var y = 0; y < Y; y++) Array.Fill(_screen[y], Empty); }
                _wrap = false;
                break;
            case 'K':
                if (args[0] == 0) Array.Fill(_screen[Y], Empty, X, Columns - X);
                else if (args[0] == 1) Array.Fill(_screen[Y], Empty, 0, X + 1);
                else if (args[0] == 2) Array.Fill(_screen[Y], Empty);
                _wrap = false;
                break;
            case 'X': Array.Fill(_screen[Y], Empty, X, Math.Min(n, Columns - X)); break;
            case '@' or 'P':
                n = Math.Min(n, Columns - X);
                if (command == '@') { Array.Copy(_screen[Y], X, _screen[Y], X + n, Columns - X - n); Array.Fill(_screen[Y], Empty, X, n); }
                else { Array.Copy(_screen[Y], X + n, _screen[Y], X, Columns - X - n); Array.Fill(_screen[Y], Empty, Columns - n, n); }
                break;
            case 'L' or 'M':
                if (Y < _top || Y > _bottom) break;
                var top = _top; _top = Y;
                if (command == 'L') ScrollDown(n); else ScrollUp(n);
                _top = top;
                break;
        }
    }

    private void Style(int[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var code = args[i];
            switch (code)
            {
                case 0: _ink = _paper = -1; _bold = _reverse = false; break;
                case 1: _bold = true; break;
                case 22: _bold = false; break;
                case 7: _reverse = true; break;
                case 27: _reverse = false; break;
                case >= 30 and <= 37: _ink = code - 30; break;
                case >= 40 and <= 47: _paper = code - 40; break;
                case >= 90 and <= 97: _ink = code - 82; break;
                case >= 100 and <= 107: _paper = code - 92; break;
                case 39: _ink = -1; break;
                case 49: _paper = -1; break;
                case 38 or 48:
                    if (i + 2 < args.Length && args[i + 1] == 5) { var color = Math.Min(255, args[i + 2]); if (code == 38) _ink = color; else _paper = color; i += 2; }
                    else if (i + 4 < args.Length && args[i + 1] == 2)
                    {
                        var color = 0x1000000 | (Math.Min(255, args[i + 2]) << 16) | (Math.Min(255, args[i + 3]) << 8) | Math.Min(255, args[i + 4]);
                        if (code == 38) _ink = color; else _paper = color;
                        i += 4;
                    }
                    break;
            }
        }
    }

    private void Alternate(bool enabled)
    {
        ClearSelection();
        if (enabled && _normal == null) { _normal = _screen; (_normalX, _normalY) = (X, Y); _screen = Enumerable.Range(0, Rows).Select(_ => Blank(Columns)).ToArray(); Move(0, 0); }
        else if (!enabled && _normal != null) { _screen = _normal; _normal = null; Move(_normalX, _normalY); }
    }

    private void Reset()
    {
        Alternate(false);
        foreach (var row in _screen) Array.Fill(row, Empty);
        _top = 0; _bottom = Rows - 1; _ink = _paper = -1;
        _bold = _reverse = ApplicationCursor = BracketedPaste = false;
        CursorVisible = true; Move(0, 0);
    }
}
