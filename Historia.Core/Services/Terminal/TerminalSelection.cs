namespace Historia.Services.Terminal;

/// <summary>How a selection grows: one cell at a time, by word, or by whole logical line.</summary>
public enum TerminalSelectionUnit { Cell, Word, Line }

/// <summary>
/// A text selection over the terminal buffer, kept in stable line numbers: the absolute line
/// index plus the lines the scrollback has dropped, so the selection stays on the same text
/// while output scrolls the buffer or the user scrolls the viewport.
/// <para>
/// Word and line expansion read cells, so <see cref="Begin"/> and <see cref="Extend"/> take the
/// buffer view (call them inside <c>ReadBuffer</c>) and store the expanded, ordered range as
/// concrete positions. Nothing re-expands per frame.
/// </para>
/// </summary>
public sealed class TerminalSelection
{
    // A word is a run of cells that are neither whitespace nor one of these, so a path, a URL
    // or a file:line:col reference selects whole.
    private const string WordDelimiters = "\"'`()[]{}<>|,;";

    private enum CellClass { Word, Space, Delimiter }

    private bool _active;
    private TerminalSelectionUnit _unit;
    // The buffer the selection was made in; its stable lines mean nothing in the other one.
    private bool _alternate;
    private (long Line, int Col) _anchor;
    private (long Line, int Col) _head;
    private (long Line, int Col) _anchorStart;
    private (long Line, int Col) _anchorEnd;
    private (long Line, int Col) _start;
    private (long Line, int Col) _end;

    /// <summary>True when nothing is selected: cleared, or a cell selection whose anchor and
    /// head are the same cell (a click that never moved).</summary>
    public bool IsEmpty => !_active || (_unit == TerminalSelectionUnit.Cell && _anchor == _head);

    /// <summary>First selected cell in stable line numbers (inclusive). Meaningful when
    /// <see cref="IsEmpty"/> is false.</summary>
    public (long Line, int Col) Start => _start;

    /// <summary>Last selected cell in stable line numbers (inclusive). Meaningful when
    /// <see cref="IsEmpty"/> is false.</summary>
    public (long Line, int Col) End => _end;

    public void Clear() => _active = false;

    /// <summary>Starts a selection at <paramref name="pos"/>, expanded by <paramref name="unit"/>.</summary>
    public void Begin((long Line, int Col) pos, TerminalSelectionUnit unit, ITerminalBufferView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        _unit = unit;
        _alternate = view.IsAlternateBuffer;
        _anchor = pos;
        _head = pos;
        (_anchorStart, _anchorEnd) = Expand(pos, unit, view);
        _start = _anchorStart;
        _end = _anchorEnd;
        _active = true;
        Normalise(view);
    }

    /// <summary>Moves the head to <paramref name="pos"/>. Ignored when nothing was begun.</summary>
    public void Extend((long Line, int Col) pos, ITerminalBufferView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        if (!_active)
            return;

        _head = pos;
        var (headStart, headEnd) = Expand(pos, _unit, view);
        if (Compare(headStart, _anchorStart) < 0)
        {
            _start = headStart;
            _end = _anchorEnd;
        }
        else
        {
            _start = _anchorStart;
            _end = headEnd;
        }
        Normalise(view);
    }

    /// <summary>True when <paramref name="pos"/> lies inside the selected range.</summary>
    public bool Contains((long Line, int Col) pos)
        => !IsEmpty && Compare(pos, _start) >= 0 && Compare(pos, _end) <= 0;

    /// <summary>
    /// The selected range as absolute lines, inclusive at both ends. False when the selection is
    /// empty or its start has been trimmed out of the buffer. An end beyond the buffer is
    /// clamped to the last line.
    /// </summary>
    public bool TryGetAbsoluteRange(
        long trimmedLines,
        int totalLines,
        out (int Line, int Col) start,
        out (int Line, int Col) end)
    {
        start = default;
        end = default;
        if (IsEmpty || totalLines <= 0)
            return false;

        var startLine = _start.Line - trimmedLines;
        var endLine = _end.Line - trimmedLines;
        if (startLine < 0 || startLine >= totalLines)
            return false;

        start = ((int)startLine, _start.Col);
        end = endLine >= totalLines ? (totalLines - 1, int.MaxValue) : ((int)endLine, _end.Col);
        return true;
    }

    /// <summary>
    /// The selected columns of one row, inclusive. The first row starts at the range's start
    /// column, the last row ends at its end column, and rows in between span the full width.
    /// False when the row is outside the range.
    /// </summary>
    public static bool RowSpan(
        (int Line, int Col) start,
        (int Line, int Col) end,
        int absLine,
        int cols,
        out int fromCol,
        out int toCol)
    {
        fromCol = 0;
        toCol = -1;
        if (cols <= 0 || absLine < start.Line || absLine > end.Line)
            return false;

        fromCol = absLine == start.Line ? Math.Max(0, start.Col) : 0;
        toCol = absLine == end.Line ? Math.Min(cols - 1, end.Col) : cols - 1;
        return fromCol <= toCol;
    }

    /// <summary>
    /// The selected text. A wide character counts once and a multi-unit cell stays whole; each
    /// row loses its trailing whitespace; rows join with <c>\n</c> unless the next row is a soft
    /// wrap of the previous one, in which case they join with nothing.
    /// </summary>
    public string GetText(ITerminalBufferView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        if (view.IsAlternateBuffer != _alternate
            || !TryGetAbsoluteRange(view.TrimmedLines, view.TotalLines, out var start, out var end))
            return string.Empty;

        var sb = new StringBuilder();
        for (var line = start.Line; line <= end.Line; line++)
        {
            if (!RowSpan(start, end, line, view.Columns, out var from, out var to))
                continue;

            var row = new StringBuilder();
            for (var col = from; col <= to; col++)
            {
                var cell = view.GetCell(line, col);
                if (cell.Width == 0)
                    continue;
                row.Append(CellText(cell));
            }

            var continues = line < end.Line && view.IsWrapped(line + 1);
            if (continues)
            {
                // A wrapped row's trailing spaces separate words across the wrap.
                sb.Append(row);
            }
            else
            {
                sb.Append(row.ToString().TrimEnd());
                if (line < end.Line)
                    sb.Append('\n');
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// The foreground for a selected cell. The translucent selection colour is first composited
    /// over the cell's own background (the surface the highlight is actually drawn on, which for
    /// inverse video or an SGR background is not the terminal background); the cell's own
    /// foreground is kept when it still contrasts with that result by at least 4.5:1, otherwise
    /// the terminal foreground or background, whichever contrasts more.
    /// </summary>
    public static Rgb SelectedForeground(Rgb cellFg, Rgb selectionBg, Rgb cellBg, Rgb termBg, Rgb termFg)
    {
        var surface = Composite(selectionBg, cellBg);
        if (Rgb.ContrastRatio(cellFg, surface) >= 4.5)
            return cellFg;

        return Rgb.ContrastRatio(termFg, surface) >= Rgb.ContrastRatio(termBg, surface) ? termFg : termBg;
    }

    /// <summary>Composites <paramref name="over"/> on <paramref name="under"/> by
    /// <paramref name="over"/>'s alpha. The result is opaque.</summary>
    public static Rgb Composite(Rgb over, Rgb under)
    {
        var a = over.A / 255.0;
        byte Mix(byte o, byte u) => (byte)Math.Round(o * a + u * (1 - a));
        return Rgb.FromRgb(Mix(over.R, under.R), Mix(over.G, under.G), Mix(over.B, under.B));
    }

    // ── expansion ───────────────────────────────────────────────────────────────────────────

    private static ((long Line, int Col) Start, (long Line, int Col) End) Expand(
        (long Line, int Col) pos, TerminalSelectionUnit unit, ITerminalBufferView view)
    {
        if (unit == TerminalSelectionUnit.Cell)
            return (pos, pos);

        var trimmed = view.TrimmedLines;
        var abs = pos.Line - trimmed;
        if (abs < 0 || abs >= view.TotalLines || view.Columns <= 0)
            return (pos, pos);

        var line = (int)abs;
        var col = Math.Clamp(pos.Col, 0, view.Columns - 1);

        return unit == TerminalSelectionUnit.Line
            ? ExpandLine(line, trimmed, view)
            : ExpandWord(line, col, trimmed, view);
    }

    private static ((long Line, int Col) Start, (long Line, int Col) End) ExpandLine(
        int line, long trimmed, ITerminalBufferView view)
    {
        var first = line;
        while (first > 0 && view.IsWrapped(first))
            first--;
        var last = line;
        while (last + 1 < view.TotalLines && view.IsWrapped(last + 1))
            last++;
        return ((first + trimmed, 0), (last + trimmed, view.Columns - 1));
    }

    private static ((long Line, int Col) Start, (long Line, int Col) End) ExpandWord(
        int line, int col, long trimmed, ITerminalBufferView view)
    {
        var cls = ClassAt(view, line, col);
        if (cls == CellClass.Delimiter)
            return ((line + trimmed, col), (line + trimmed, col));

        var cols = view.Columns;

        // Walk left across soft wraps while the neighbouring cell has the same class.
        var sLine = line;
        var sCol = col;
        while (true)
        {
            int pLine = sLine, pCol = sCol - 1;
            if (pCol < 0)
            {
                if (sLine == 0 || !view.IsWrapped(sLine))
                    break;
                pLine = sLine - 1;
                pCol = cols - 1;
            }
            if (ClassAt(view, pLine, pCol) != cls)
                break;
            sLine = pLine;
            sCol = pCol;
        }

        // And right.
        var eLine = line;
        var eCol = col;
        while (true)
        {
            int nLine = eLine, nCol = eCol + 1;
            if (nCol >= cols)
            {
                if (eLine + 1 >= view.TotalLines || !view.IsWrapped(eLine + 1))
                    break;
                nLine = eLine + 1;
                nCol = 0;
            }
            if (ClassAt(view, nLine, nCol) != cls)
                break;
            eLine = nLine;
            eCol = nCol;
        }

        return ((sLine + trimmed, sCol), (eLine + trimmed, eCol));
    }

    // A continuation cell of a wide character takes the class of the cell that owns it.
    private static CellClass ClassAt(ITerminalBufferView view, int line, int col)
    {
        var cell = view.GetCell(line, col);
        while (cell.Width == 0 && col > 0)
            cell = view.GetCell(line, --col);

        var text = CellText(cell);
        if (string.IsNullOrWhiteSpace(text))
            return CellClass.Space;
        return text.Length == 1 && WordDelimiters.Contains(text[0]) ? CellClass.Delimiter : CellClass.Word;
    }

    private static string CellText(TerminalCellSnapshot cell)
    {
        if (!string.IsNullOrEmpty(cell.Content))
            return cell.Content;
        var cp = cell.CodePoint;
        if (cp > 32 && cp <= 0x10FFFF && (cp < 0xD800 || cp > 0xDFFF))
            return char.ConvertFromUtf32(cp);
        return " ";
    }

    // Makes the stored range cover whole wide characters: the start moves onto the leading cell
    // and the end onto the last continuation cell.
    private void Normalise(ITerminalBufferView view)
    {
        var trimmed = view.TrimmedLines;
        var cols = view.Columns;

        var sAbs = _start.Line - trimmed;
        if (sAbs >= 0 && sAbs < view.TotalLines)
        {
            var col = Math.Clamp(_start.Col, 0, Math.Max(0, cols - 1));
            while (col > 0 && view.GetCell((int)sAbs, col).Width == 0)
                col--;
            _start = (_start.Line, col);
        }

        var eAbs = _end.Line - trimmed;
        if (eAbs >= 0 && eAbs < view.TotalLines)
        {
            var col = Math.Clamp(_end.Col, 0, Math.Max(0, cols - 1));
            while (col + 1 < cols && view.GetCell((int)eAbs, col + 1).Width == 0)
                col++;
            _end = (_end.Line, col);
        }
    }

    private static int Compare((long Line, int Col) a, (long Line, int Col) b)
        => a.Line != b.Line ? a.Line.CompareTo(b.Line) : a.Col.CompareTo(b.Col);
}
