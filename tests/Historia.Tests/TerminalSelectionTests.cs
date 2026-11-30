namespace Historia.Tests;

/// <summary>The stable-line selection model: ranges, word and line expansion, copy text and the
/// selected-text foreground, against a fake buffer built from string rows.</summary>
[Trait("tier", "unit")]
public class TerminalSelectionTests
{
    /// <summary>A buffer view over string rows. A character in the CJK or emoji range takes two
    /// cells (the second is a width-0 continuation); a surrogate pair is one cell's Content.</summary>
    private sealed class FakeView : ITerminalBufferView
    {
        private readonly List<TerminalCellSnapshot[]> _rows = [];
        private readonly List<bool> _wrapped = [];

        public FakeView(int columns, params string[] rows)
        {
            Columns = columns;
            foreach (var r in rows)
                AddRow(r, wrapped: false);
        }

        public FakeView AddRow(string text, bool wrapped)
        {
            var cells = new TerminalCellSnapshot[Columns];
            var col = 0;
            foreach (var rune in text.EnumerateRunes())
            {
                var wide = rune.Value >= 0x4E00 && rune.Value <= 0x9FFF || rune.Value >= 0x1F300;
                cells[col++] = Cell(rune.ToString(), wide ? 2 : 1);
                if (wide)
                    cells[col++] = Cell(string.Empty, 0);
            }
            for (; col < Columns; col++)
                cells[col] = Cell(" ", 1);
            _rows.Add(cells);
            _wrapped.Add(wrapped);
            return this;
        }

        private static TerminalCellSnapshot Cell(string content, int width)
            => new(content.Length == 0 ? 0 : char.ConvertToUtf32(content, 0), content, width,
                TerminalColor.DefaultForeground, TerminalColor.DefaultBackground, TerminalCellFlags.None);

        public int Columns { get; }
        public int Rows => _rows.Count;
        public int CursorColumn => 0;
        public int CursorRow => 0;
        public bool CursorVisible => false;
        public bool IsAlternateBuffer { get; set; }
        public int TotalLines => _rows.Count;
        public int ViewportTop => 0;
        public long TrimmedLines { get; set; }

        public TerminalCellSnapshot GetCell(int line, int column)
            => line < 0 || line >= _rows.Count || column < 0 || column >= Columns
                ? Cell(" ", 1)
                : _rows[line][column];

        public string GetLineText(int line) => string.Empty;
        public bool IsWrapped(int line) => line > 0 && line < _wrapped.Count && _wrapped[line];
    }

    private static TerminalSelection Drag(FakeView v, (long, int) from, (long, int) to,
        TerminalSelectionUnit unit = TerminalSelectionUnit.Cell)
    {
        var sel = new TerminalSelection();
        sel.Begin(from, unit, v);
        sel.Extend(to, v);
        return sel;
    }

    [Fact]
    public void CellSelection_ClickWithoutDrag_IsEmpty()
    {
        var v = new FakeView(20, "hello world");
        var sel = new TerminalSelection();
        sel.Begin((0, 3), TerminalSelectionUnit.Cell, v);
        Assert.True(sel.IsEmpty);
        sel.Extend((0, 3), v);
        Assert.True(sel.IsEmpty);
        Assert.Equal(string.Empty, sel.GetText(v));
        sel.Extend((0, 4), v);
        Assert.False(sel.IsEmpty);
    }

    [Fact]
    public void Clear_EmptiesTheSelection()
    {
        var v = new FakeView(20, "hello world");
        var sel = Drag(v, (0, 0), (0, 4));
        Assert.False(sel.IsEmpty);
        sel.Clear();
        Assert.True(sel.IsEmpty);
        Assert.False(sel.Contains((0, 2)));
    }

    [Fact]
    public void RowSpan_IsInclusiveAtBothEnds_AndFullWidthInBetween()
    {
        (int, int) s = (2, 5), e = (4, 3);
        Assert.True(TerminalSelection.RowSpan(s, e, 2, 10, out var f, out var t));
        Assert.Equal((5, 9), (f, t));
        Assert.True(TerminalSelection.RowSpan(s, e, 3, 10, out f, out t));
        Assert.Equal((0, 9), (f, t));
        Assert.True(TerminalSelection.RowSpan(s, e, 4, 10, out f, out t));
        Assert.Equal((0, 3), (f, t));
        Assert.False(TerminalSelection.RowSpan(s, e, 1, 10, out _, out _));
        Assert.False(TerminalSelection.RowSpan(s, e, 5, 10, out _, out _));

        Assert.True(TerminalSelection.RowSpan((1, 2), (1, 2), 1, 10, out f, out t));
        Assert.Equal((2, 2), (f, t));
    }

    [Fact]
    public void Range_IsOrdered_WhenDraggedBackwards()
    {
        var v = new FakeView(20, "aaaa", "bbbb", "cccc");
        var sel = Drag(v, (2, 3), (0, 1));
        Assert.True(sel.TryGetAbsoluteRange(0, v.TotalLines, out var s, out var e));
        Assert.Equal((0, 1), s);
        Assert.Equal((2, 3), e);
        Assert.True(sel.Contains((1, 0)));
        Assert.False(sel.Contains((2, 4)));
    }

    [Fact]
    public void GetText_IncludesLastSelectedColumn()
    {
        var v = new FakeView(20, "hello world");
        Assert.Equal("hello", Drag(v, (0, 0), (0, 4)).GetText(v));
        Assert.Equal("world", Drag(v, (0, 10), (0, 6)).GetText(v));
    }

    [Fact]
    public void GetText_IsEmpty_AfterTheBufferSwitches()
    {
        var v = new FakeView(20, "hello world");
        var sel = Drag(v, (0, 0), (0, 4));

        v.IsAlternateBuffer = true;

        Assert.Equal("", sel.GetText(v));
    }

    [Fact]
    public void GetText_WideCharacter_CountsOnce()
    {
        var v = new FakeView(20, "a全b");
        // Columns: a=0, 全=1-2, b=3. Selecting from the continuation cell still takes the whole character.
        Assert.Equal("a全b", Drag(v, (0, 0), (0, 3)).GetText(v));
        var one = new TerminalSelection();
        one.Begin((0, 1), TerminalSelectionUnit.Cell, v);
        one.Extend((0, 2), v);
        Assert.Equal("全", one.GetText(v));
        Assert.Equal((0, 1), ((int)one.Start.Line, one.Start.Col));
        Assert.Equal((0, 2), ((int)one.End.Line, one.End.Col));
    }

    [Fact]
    public void GetText_SurrogatePair_StaysWhole()
    {
        var v = new FakeView(20, "x😀y");
        Assert.Equal("x😀y", Drag(v, (0, 0), (0, 3)).GetText(v));
    }

    [Fact]
    public void GetText_JoinsSoftWrappedRows_WithoutNewline()
    {
        var v = new FakeView(11, "error: the ");
        v.AddRow("long text", wrapped: true);
        v.AddRow("next line", wrapped: false);
        Assert.Equal("error: the long text\nnext line", Drag(v, (0, 0), (2, 8)).GetText(v));
    }

    [Fact]
    public void GetText_TrimsTrailingWhitespacePerRow()
    {
        var v = new FakeView(12, "one   ", "two   ", "three ");
        Assert.Equal("one\ntwo\nthree", Drag(v, (0, 0), (2, 11)).GetText(v));
    }

    [Fact]
    public void WordUnit_SelectsWindowsPath_AndFileLineCol()
    {
        var v = new FakeView(40, @"at C:\src\a.cs:12:5 in run");
        var sel = new TerminalSelection();
        sel.Begin((0, 8), TerminalSelectionUnit.Word, v);
        Assert.Equal(@"C:\src\a.cs:12:5", sel.GetText(v));
        sel.Begin((0, 17), TerminalSelectionUnit.Word, v);
        Assert.Equal(@"C:\src\a.cs:12:5", sel.GetText(v));
    }

    [Fact]
    public void WordUnit_StopsAtQuotesAndBrackets()
    {
        var v = new FakeView(40, "run(\"a/b.txt\") [x,y]");
        var sel = new TerminalSelection();
        sel.Begin((0, 7), TerminalSelectionUnit.Word, v);
        Assert.Equal("a/b.txt", sel.GetText(v));
        sel.Begin((0, 4), TerminalSelectionUnit.Word, v);
        Assert.Equal("\"", sel.GetText(v));
        sel.Begin((0, 16), TerminalSelectionUnit.Word, v);
        Assert.Equal("x", sel.GetText(v));
    }

    [Fact]
    public void WordUnit_DragExtendsByWholeWords()
    {
        var v = new FakeView(40, "alpha beta gamma delta");
        var sel = Drag(v, (0, 1), (0, 12), TerminalSelectionUnit.Word);
        Assert.Equal("alpha beta gamma", sel.GetText(v));
        sel.Extend((0, 2), v);
        Assert.Equal("alpha", sel.GetText(v));
    }

    [Fact]
    public void WordUnit_FollowsSoftWrap()
    {
        var v = new FakeView(12, "see /usr/loc");
        v.AddRow("al/bin end", wrapped: true);
        var sel = new TerminalSelection();
        sel.Begin((0, 6), TerminalSelectionUnit.Word, v);
        Assert.Equal("/usr/local/bin", sel.GetText(v));
    }

    [Fact]
    public void LineUnit_SpansWrappedContinuationRows()
    {
        var v = new FakeView(10, "first line");
        v.AddRow("part one--", wrapped: false);
        v.AddRow("part two--", wrapped: true);
        v.AddRow("part 3", wrapped: true);
        v.AddRow("last", wrapped: false);
        var sel = new TerminalSelection();
        sel.Begin((2, 4), TerminalSelectionUnit.Line, v);
        Assert.Equal("part one--part two--part 3", sel.GetText(v));
        Assert.Equal((1L, 0), sel.Start);
        Assert.Equal((3L, 9), sel.End);
    }

    [Fact]
    public void StableLines_SurviveTrim_RangeShiftsByTrimmedCount()
    {
        var v = new FakeView(20, "aaaa", "bbbb", "cccc");
        v.TrimmedLines = 100;
        var sel = Drag(v, (102, 0), (102, 3));
        Assert.True(sel.TryGetAbsoluteRange(v.TrimmedLines, v.TotalLines, out var s, out var e));
        Assert.Equal((2, 0), s);
        Assert.Equal((2, 3), e);
        Assert.Equal("cccc", sel.GetText(v));

        // One more line is trimmed: the same text now sits one line higher.
        v.TrimmedLines = 101;
        Assert.True(sel.TryGetAbsoluteRange(v.TrimmedLines, v.TotalLines, out s, out e));
        Assert.Equal((1, 0), s);
        Assert.Equal((1, 3), e);
        Assert.Equal("bbbb", sel.GetText(v));
    }

    [Fact]
    public void Range_FalseWhenStartTrimmedAway()
    {
        var v = new FakeView(20, "aaaa", "bbbb", "cccc");
        v.TrimmedLines = 100;
        var sel = Drag(v, (100, 0), (101, 3));
        Assert.True(sel.TryGetAbsoluteRange(100, 3, out _, out _));
        Assert.False(sel.TryGetAbsoluteRange(101, 3, out _, out _));
    }

    [Fact]
    public void Range_ClampsEndBeyondBuffer()
    {
        var v = new FakeView(20, "aaaa", "bbbb");
        var sel = Drag(v, (0, 0), (1, 3));
        Assert.True(sel.TryGetAbsoluteRange(0, 1, out var s, out var e));
        Assert.Equal(0, s.Line);
        Assert.Equal(0, e.Line);
    }

    [Theory]
    [InlineData(EffectiveTheme.Light)]
    [InlineData(EffectiveTheme.Dark)]
    [InlineData(EffectiveTheme.HighContrast)]
    public void SelectedForeground_KeepsCellFg_WhenContrastOk(EffectiveTheme theme)
    {
        var p = HistoriaPalette.For(theme);
        var surface = TerminalSelection.Composite(p["term-selection"], p["term-bg"]);
        var fg = TerminalSelection.SelectedForeground(p["term-fg"], p["term-selection"], p["term-bg"], p["term-bg"], p["term-fg"]);

        Assert.True(Rgb.ContrastRatio(fg, surface) >= 4.5, $"{theme}: {fg.ToHex()} on {surface.ToHex()}");
        if (Rgb.ContrastRatio(p["term-fg"], surface) >= 4.5)
            Assert.Equal(p["term-fg"], fg);
    }

    [Fact]
    public void SelectedForeground_KeepsCellFg_WhenItAlreadyContrasts()
    {
        var p = HistoriaPalette.For(EffectiveTheme.Dark);
        var cellFg = Rgb.FromRgb(0xFF, 0xFF, 0xFF);
        Assert.Equal(cellFg, TerminalSelection.SelectedForeground(cellFg, p["term-selection"], p["term-bg"], p["term-bg"], p["term-fg"]));
    }

    [Theory]
    [InlineData(EffectiveTheme.Light)]
    [InlineData(EffectiveTheme.Dark)]
    [InlineData(EffectiveTheme.HighContrast)]
    public void SelectedForeground_HighContrastYellow_PicksReadableFg(EffectiveTheme theme)
    {
        var p = HistoriaPalette.For(theme);
        var surface = TerminalSelection.Composite(p["term-selection"], p["term-bg"]);
        // A foreground that matches the selected surface cannot be kept.
        var fg = TerminalSelection.SelectedForeground(surface, p["term-selection"], p["term-bg"], p["term-bg"], p["term-fg"]);

        Assert.True(Rgb.ContrastRatio(fg, surface) >= 4.5, $"{theme}: {fg.ToHex()} on {surface.ToHex()}");
    }

    [Theory]
    [InlineData(EffectiveTheme.Light)]
    [InlineData(EffectiveTheme.Dark)]
    [InlineData(EffectiveTheme.HighContrast)]
    public void SelectedForeground_InverseCell_PicksReadableFgOnItsOwnBackground(EffectiveTheme theme)
    {
        var p = HistoriaPalette.For(theme);
        // Inverse video: the cell draws term-bg text on a term-fg background.
        var cellFg = p["term-bg"];
        var cellBg = p["term-fg"];
        var surface = TerminalSelection.Composite(p["term-selection"], cellBg);
        var fg = TerminalSelection.SelectedForeground(cellFg, p["term-selection"], cellBg, p["term-bg"], p["term-fg"]);

        Assert.True(Rgb.ContrastRatio(fg, surface) >= 4.5, $"{theme}: {fg.ToHex()} on {surface.ToHex()}");
    }

    [Fact]
    public void SelectedForeground_HighContrast_YellowSelectionGetsDarkText()
    {
        var p = HistoriaPalette.For(EffectiveTheme.HighContrast);
        var fg = TerminalSelection.SelectedForeground(p["term-fg"], p["term-selection"], p["term-bg"], p["term-bg"], p["term-fg"]);
        Assert.Equal(p["term-bg"], fg);
    }
}
