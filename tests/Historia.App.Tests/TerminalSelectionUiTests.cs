namespace HistoriaApp.Tests;

/// <summary>
/// Selection in the terminal control through headless pointer and key input: drag, multi-click,
/// scroll safety, copy, and the render pools a selected frame must not grow.
/// </summary>
[Trait("tier", "ui")]
public class TerminalSelectionUiTests
{
    internal sealed class RecordingPty : IPtyConnection
    {
        public readonly List<byte[]> Writes = [];

        public event Action<ReadOnlyMemory<byte>>? OutputReceived;
        public event Action<int>? Exited;

        public void Write(ReadOnlySpan<byte> data) => Writes.Add(data.ToArray());
        public void Resize(int columns, int rows) { }
        public void Kill() { }
        public void Dispose() { }

        public void Emit(string text) => OutputReceived?.Invoke(System.Text.Encoding.UTF8.GetBytes(text));
        public void EmitExit(int code) => Exited?.Invoke(code);

        public byte[] AllWritten() => Writes.SelectMany(w => w).ToArray();
    }

    internal sealed class Rig : IDisposable
    {
        public required Window Window { get; init; }
        public required TerminalControl Control { get; init; }
        public required TerminalSession Session { get; init; }
        public required RecordingPty Pty { get; init; }
        public required int Cols { get; init; }
        public required int Rows { get; init; }

        /// <summary>The centre of a cell, in window coordinates.</summary>
        public Point At(int col, int row)
        {
            var (cw, ch) = Control.CellSize;
            return new Point(col * cw + cw / 2, row * ch + ch / 2);
        }

        public void Press(Point p) => Window.MouseDown(p, MouseButton.Left);
        public void Move(Point p) => Window.MouseMove(p);
        public void Release(Point p) => Window.MouseUp(p, MouseButton.Left);

        public void Drag((int Col, int Row) from, (int Col, int Row) to)
        {
            Press(At(from.Col, from.Row));
            Move(At(to.Col, to.Row));
            Release(At(to.Col, to.Row));
        }

        public void Click(int col, int row)
        {
            Press(At(col, row));
            Release(At(col, row));
        }

        public string Line(int screenRow)
            => Session.ReadBuffer(v => v.GetLineText(v.ViewportTop + screenRow));

        public void Render() => RenderFrame(Control);

        public void Dispose()
        {
            Window.Close();
            Control.Teardown();
            Session.Dispose();
        }
    }

    internal static Rig NewRig(int scrollback = 1000)
    {
        var services = TerminalRenderPoolTests.Services();
        var control = new TerminalControl();
        control.Attach(services);

        var pty = new RecordingPty();
        var session = new TerminalSession(
            TerminalOrigin.Home("/home/me"), pty, services.GetRequiredService<IUiDispatcher>(), 80, 24, scrollback);
        control.SetSession(session);

        var window = new Window { Content = control, Width = 640, Height = 384 };
        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        control.Focus();

        return new Rig
        {
            Window = window,
            Control = control,
            Session = session,
            Pty = pty,
            Cols = session.ReadBuffer(v => v.Columns),
            Rows = session.ReadBuffer(v => v.Rows),
        };
    }

    internal static void RenderFrame(Control control)
    {
        var size = new PixelSize(Math.Max(1, (int)control.Bounds.Width), Math.Max(1, (int)control.Bounds.Height));
        using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(size);
        using var dc = bitmap.CreateDrawingContext();
        control.Render(dc);
    }

    private static string Lines(int count, int from = 0)
        => string.Concat(Enumerable.Range(from, count).Select(i => $"line {i:D3}\r\n"));

    // ── drag ────────────────────────────────────────────────────────────────────────────────

    [AvaloniaFact]
    public void Drag_SelectsText_AndCopyReturnsIt()
    {
        using var rig = NewRig();
        rig.Pty.Emit("hello world\r\nsecond row");

        rig.Drag((0, 0), (4, 0));

        Assert.True(rig.Control.HasSelectionForTesting);
        Assert.Equal("hello", rig.Control.CopySelection());
    }

    [AvaloniaFact]
    public void Drag_BackwardsAcrossRows_CopiesInReadingOrder()
    {
        using var rig = NewRig();
        rig.Pty.Emit("hello world\r\nsecond row");

        rig.Drag((5, 1), (6, 0));

        Assert.Equal("world" + Environment.NewLine + "second", rig.Control.CopySelection());
    }

    [AvaloniaFact]
    public void ClickWithoutDrag_ClearsSelection()
    {
        using var rig = NewRig();
        rig.Pty.Emit("hello world\r\nsecond row");
        rig.Drag((0, 0), (4, 0));
        Assert.True(rig.Control.HasSelectionForTesting);

        rig.Click(20, 1);

        Assert.False(rig.Control.HasSelectionForTesting);
        Assert.Null(rig.Control.CopySelection());
    }

    [AvaloniaFact]
    public void DoubleClick_SelectsPath()
    {
        using var rig = NewRig();
        rig.Pty.Emit(@"at C:\src\a.cs:12:5 in run");

        rig.Click(8, 0);
        rig.Press(rig.At(8, 0));
        rig.Release(rig.At(8, 0));

        Assert.Equal(@"C:\src\a.cs:12:5", rig.Control.CopySelection());
    }

    [AvaloniaFact]
    public void TripleClick_SelectsWholeWrappedLine()
    {
        using var rig = NewRig();
        var text = new string('x', rig.Cols) + "yyy zzz";
        rig.Pty.Emit(text + "\r\nnext line");

        rig.Click(3, 0);
        rig.Click(3, 0);
        rig.Press(rig.At(3, 0));
        rig.Release(rig.At(3, 0));

        Assert.Equal(text, rig.Control.CopySelection());
    }

    [AvaloniaFact]
    public void DragAfterDoubleClick_ExtendsByWords()
    {
        using var rig = NewRig();
        rig.Pty.Emit("alpha beta gamma delta");

        rig.Click(1, 0);
        rig.Press(rig.At(1, 0));
        rig.Move(rig.At(12, 0));
        rig.Release(rig.At(12, 0));

        Assert.Equal("alpha beta gamma", rig.Control.CopySelection());
    }

    // ── scroll safety ───────────────────────────────────────────────────────────────────────

    [AvaloniaFact]
    public void Selection_StaysOnSameText_WhenOutputScrollsBuffer()
    {
        using var rig = NewRig(scrollback: 20);
        rig.Pty.Emit(Lines(100));
        var expected = rig.Line(3);
        Assert.StartsWith("line ", expected);

        rig.Drag((0, 3), (expected.Length - 1, 3));
        rig.Pty.Emit(Lines(5, from: 100));

        Assert.Equal(expected, rig.Control.CopySelection());
    }

    [AvaloniaFact]
    public void Selection_ClearedWhenScrolledOutOfScrollback()
    {
        using var rig = NewRig(scrollback: 5);
        rig.Pty.Emit(Lines(30));
        rig.Drag((0, 0), (6, 0));
        Assert.True(rig.Control.HasSelectionForTesting);

        rig.Pty.Emit(Lines(50, from: 30));
        rig.Render();

        Assert.False(rig.Control.HasSelectionForTesting);
    }

    [AvaloniaFact]
    public void Selection_StaysOnSameText_WhenUserScrollsBack()
    {
        using var rig = NewRig();
        rig.Pty.Emit(Lines(60));
        rig.Render();
        var expected = rig.Line(5);

        rig.Drag((0, 5), (expected.Length - 1, 5));
        var before = rig.Control.CurrentScrollMetrics.Value;
        rig.Window.MouseWheel(rig.At(2, 2), new Vector(0, 1));
        rig.Render();

        Assert.True(rig.Control.CurrentScrollMetrics.Value < before, "the wheel scrolled back");
        Assert.True(rig.Control.HasSelectionForTesting);
        Assert.Equal(expected, rig.Control.CopySelection());
    }

    [AvaloniaFact]
    public void Drag_PastTopEdge_ScrollsBackAndKeepsExtending()
    {
        using var rig = NewRig();
        rig.Pty.Emit(Lines(80));
        rig.Render();
        var startLine = rig.Line(10);

        rig.Press(rig.At(0, 10));
        rig.Move(new Point(rig.At(0, 10).X, -20));
        for (var i = 0; i < 4; i++)
            rig.Control.EdgeScrollTickForTesting();
        var bottomValue = rig.Control.CurrentScrollMetrics.Value;
        rig.Render();
        rig.Release(new Point(rig.At(0, 10).X, -20));

        Assert.Equal(bottomValue - 4, rig.Control.CurrentScrollMetrics.Value);
        var copied = rig.Control.CopySelection();
        Assert.NotNull(copied);
        // The selection runs from the pressed cell up past the rows that were on screen.
        Assert.True(copied.Split(Environment.NewLine).Length > 10 + 4 - 1, copied);
        Assert.Contains(startLine.Substring(0, 4), copied);
    }

    [AvaloniaFact]
    public void Selection_ClearedWhenBufferSwitches()
    {
        using var rig = NewRig();
        rig.Pty.Emit("hello world");
        rig.Drag((0, 0), (4, 0));
        Assert.True(rig.Control.HasSelectionForTesting);

        rig.Pty.Emit("\x1b[?1049h");
        rig.Render();

        Assert.False(rig.Control.HasSelectionForTesting);
    }

    // ── keys ────────────────────────────────────────────────────────────────────────────────

    [AvaloniaFact]
    public async Task CtrlC_WithSelection_CopiesAndDoesNotSend0x03()
    {
        using var rig = NewRig();
        rig.Pty.Emit("hello world");
        rig.Drag((0, 0), (4, 0));

        rig.Window.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, "\u0003");

        Assert.DoesNotContain((byte)3, rig.Pty.AllWritten());
        Assert.False(rig.Control.HasSelectionForTesting);
        Assert.Equal("hello", await ClipboardTextAsync(rig));
    }

    [AvaloniaFact]
    public void CtrlC_WithoutSelection_Sends0x03()
    {
        using var rig = NewRig();
        rig.Pty.Emit("hello world");

        rig.Window.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, "\u0003");

        Assert.Equal([(byte)3], rig.Pty.AllWritten());
    }

    [AvaloniaFact]
    public void CtrlC_AfterDoubleClickOnBlank_Sends0x03()
    {
        using var rig = NewRig();
        rig.Pty.Emit("hello world");
        rig.Click(40, 0);
        rig.Press(rig.At(40, 0));
        rig.Release(rig.At(40, 0));

        rig.Window.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, "\u0003");

        Assert.Equal([(byte)3], rig.Pty.AllWritten());
        Assert.False(rig.Control.HasSelectionForTesting);
    }

    [AvaloniaFact]
    public void CtrlC_AfterAClickThatSelectedNothing_Sends0x03()
    {
        using var rig = NewRig();
        rig.Pty.Emit("hello world");
        rig.Click(3, 0);

        rig.Window.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, "\u0003");

        Assert.Equal([(byte)3], rig.Pty.AllWritten());
    }

    [AvaloniaFact]
    public void Copy_ClearsSelection()
    {
        using var rig = NewRig();
        rig.Pty.Emit("hello world");
        rig.Drag((0, 0), (4, 0));

        Assert.Equal("hello", rig.Control.CopySelection());

        Assert.False(rig.Control.HasSelectionForTesting);
        Assert.Null(rig.Control.CopySelection());
    }

    [AvaloniaFact]
    public async Task CtrlShiftC_Copies_AndWorksAfterShellExited()
    {
        using var rig = NewRig();
        rig.Pty.Emit("hello world");
        rig.Pty.EmitExit(7);
        Assert.Equal(TerminalSessionState.Exited, rig.Session.State);

        var exitLine = rig.Line(1);
        Assert.Contains("process exited with code 7", exitLine);
        rig.Drag((0, 1), (exitLine.Length - 1, 1));
        Assert.True(rig.Control.HasSelectionForTesting);

        rig.Window.KeyPress(Key.C, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.C, "C");

        Assert.False(rig.Control.HasSelectionForTesting);
        Assert.Equal(exitLine, await ClipboardTextAsync(rig));
    }

    [AvaloniaFact]
    public async Task CtrlC_WithSelection_WorksAfterShellExited()
    {
        using var rig = NewRig();
        rig.Pty.EmitExit(1);
        var exitLine = rig.Line(1);
        rig.Drag((0, 1), (exitLine.Length - 1, 1));

        rig.Window.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, "\u0003");

        Assert.False(rig.Control.HasSelectionForTesting);
        Assert.Empty(rig.Pty.AllWritten());
        Assert.Equal(exitLine, await ClipboardTextAsync(rig));
    }

    [AvaloniaFact]
    public void Typing_ClearsSelection()
    {
        using var rig = NewRig();
        rig.Pty.Emit("hello world");
        rig.Drag((0, 0), (4, 0));

        rig.Window.KeyTextInput("a");

        Assert.False(rig.Control.HasSelectionForTesting);
        Assert.Equal("a", System.Text.Encoding.UTF8.GetString(rig.Pty.AllWritten()));
    }

    [AvaloniaFact]
    public void EncodedKey_ClearsSelection_ButBareModifierDoesNot()
    {
        using var rig = NewRig();
        rig.Pty.Emit("hello world");
        rig.Drag((0, 0), (4, 0));

        rig.Window.KeyPress(Key.LeftShift, RawInputModifiers.Shift, PhysicalKey.ShiftLeft, null);
        Assert.True(rig.Control.HasSelectionForTesting);

        rig.Window.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
        Assert.False(rig.Control.HasSelectionForTesting);
    }

    // ── copy text ───────────────────────────────────────────────────────────────────────────

    [AvaloniaFact]
    public void Copy_UsesPlatformNewLine()
    {
        using var rig = NewRig();
        rig.Pty.Emit("one\r\ntwo\r\nthree");

        rig.Drag((0, 0), (4, 2));

        Assert.Equal(string.Join(Environment.NewLine, "one", "two", "three"), rig.Control.CopySelection());
    }

    [AvaloniaFact]
    public void Copy_IncludesLastColumnAndWholeWideCharacters()
    {
        using var rig = NewRig();
        rig.Pty.Emit("ab\u4e2dcd");

        rig.Drag((0, 0), (5, 0));

        Assert.Equal("ab\u4e2dcd", rig.Control.CopySelection());
    }

    internal static async Task<string?> ClipboardTextAsync(Rig rig)
    {
        var clipboard = TopLevel.GetTopLevel(rig.Control)?.Clipboard;
        Assert.NotNull(clipboard);
#pragma warning disable CS0618 // GetTextAsync: the replacement extension needs IAsyncDataTransfer, not available on this Avalonia
        return await clipboard.GetTextAsync();
#pragma warning restore CS0618
    }

    [AvaloniaFact]
    public async Task Copy_PutsTheTextOnTheClipboard()
    {
        using var rig = NewRig();
        rig.Pty.Emit("hello world");
        rig.Drag((0, 0), (4, 0));

        rig.Control.CopySelection();

        Assert.Equal("hello", await ClipboardTextAsync(rig));
    }

    // ── render pools ────────────────────────────────────────────────────────────────────────

    [AvaloniaFact]
    public void SecondFrameWithSelection_RecordsZeroPoolAndRunMisses()
    {
        using var rig = NewRig();
        rig.Pty.Emit("plain text\r\n\x1b[31mred text\x1b[0m and \x1b[4munderlined\x1b[0m\r\nthird row");
        rig.Drag((2, 0), (6, 2));
        Assert.True(rig.Control.HasSelectionForTesting);

        rig.Render();
        Assert.True(rig.Control.BrushMissesForTesting > 0);
        Assert.True(rig.Control.SelectedForegroundMissesForTesting > 0);

        rig.Control.ResetRenderCountersForTesting();
        rig.Render();

        Assert.Equal(0, rig.Control.BrushMissesForTesting);
        Assert.Equal(0, rig.Control.PenMissesForTesting);
        Assert.Equal(0, rig.Control.SelectedForegroundMissesForTesting);
        Assert.Equal(0, rig.Control.RunMissesForTesting);
    }

    [AvaloniaFact]
    public void InverseCell_SelectedTextReadsOnItsOwnBackground()
    {
        using var rig = NewRig();
        rig.Pty.Emit("\x1b[7minverse\x1b[0m plain");
        rig.Drag((0, 0), (12, 0));
        rig.Render();

        var palette = HistoriaPalette.For(EffectiveTheme.Dark);
        var cell = rig.Session.ReadBuffer(v => v.GetCell(0, 0));
        Assert.True(cell.Flags.HasFlag(TerminalCellFlags.Inverse));

        // An inverse cell's background is the terminal foreground; the translucent highlight is
        // drawn over that, not over the terminal background.
        var surface = TerminalSelection.Composite(palette["term-selection"], palette["term-fg"]);
        var fg = rig.Control.SelectedForegroundForTesting(cell);
        Assert.True(Rgb.ContrastRatio(
            Rgb.FromRgb((byte)(fg >> 16), (byte)(fg >> 8), (byte)fg), surface) >= 4.5);
    }

    [AvaloniaFact]
    public void HiddenCell_StaysInvisibleWhenSelected()
    {
        using var rig = NewRig();
        rig.Pty.Emit("\x1b[8mhidden\x1b[0m shown");
        rig.Drag((0, 0), (12, 0));
        rig.Render();

        var palette = HistoriaPalette.For(EffectiveTheme.Dark);
        var (hidden, shown) = rig.Session.ReadBuffer(v => (v.GetCell(0, 0), v.GetCell(0, 7)));
        Assert.True(hidden.Flags.HasFlag(TerminalCellFlags.Hidden));

        // The highlight over the cell's background is the colour the hidden text takes.
        var surface = TerminalSelection.Composite(palette["term-selection"], palette["term-bg"]);
        var hiddenFg = rig.Control.SelectedForegroundForTesting(hidden);
        Assert.Equal(surface.R, (byte)(hiddenFg >> 16));
        Assert.Equal(surface.G, (byte)(hiddenFg >> 8));
        Assert.Equal(surface.B, (byte)hiddenFg);

        // A visible cell is set apart from the highlight.
        var shownFg = rig.Control.SelectedForegroundForTesting(shown);
        Assert.NotEqual(hiddenFg, shownFg);
        Assert.True(Rgb.ContrastRatio(
            Rgb.FromRgb((byte)(shownFg >> 16), (byte)(shownFg >> 8), (byte)shownFg), surface) >= 4.5);
    }
}
