namespace Historia.Controls;

// Text selection and the clipboard: pointer selection (cell, word, line), edge autoscroll while
// dragging, copy and paste, and the selection's highlight colours.
public sealed partial class TerminalControl
{
    private static readonly TimeSpan EdgeScrollInterval = TimeSpan.FromMilliseconds(50);

    private readonly TerminalSelection _selection = new();
    private bool _selecting;
    private Point _lastPointer;
    private int _edgeDirection;
    private IUiTimer? _edgeTimer;

    // The selection's range as absolute lines for the frame being drawn, and the colours its
    // highlight and selected text use. Set once per frame under the session gate.
    private bool _frameSelActive;
    private (int Line, int Col) _frameSelStart;
    private (int Line, int Col) _frameSelEnd;
    private uint _frameSelArgb;
    private Rgb _frameSelRgb;
    private Rgb _frameTermBgRgb;
    private Rgb _frameTermFgRgb;
    private bool _frameWasAlternate;
    private int _lastPushedCols;

    // Selected-text foreground by the cell's own foreground, so a frame computes each contrast
    // decision once.
    // Keyed by the cell's foreground and background together (SelectedKey): the highlight is
    // translucent, so the readable text colour depends on the surface under it.
    private readonly RenderResourceCache<ulong, uint> _selectedForegrounds;

    internal bool HasSelectionForTesting => !_selection.IsEmpty;
    internal long BrushMissesForTesting => _brushes.Misses;
    internal long SelectedForegroundMissesForTesting => _selectedForegrounds.Misses;

    // The foreground a selected cell draws with, from the palette of the last rendered frame.
    internal uint SelectedForegroundForTesting(TerminalCellSnapshot cell) => ResolveFgAt(cell, 0, true, 0, 0).Fg;

    // ── pointer ─────────────────────────────────────────────────────────────────────────────

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();

        var properties = e.GetCurrentPoint(this).Properties;
        if (properties.IsRightButtonPressed)
        {
            // The menu opens on release and the press leaves the selection alone.
            e.Handled = true;
            return;
        }

        if (_session is null || !properties.IsLeftButtonPressed)
            return;

        // Ctrl+Click opens the active OSC 8 hyperlink. IExternalLauncher itself
        // enforces absolute http(s) only, so a non-web scheme simply does not open.
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && _session.LastHyperlink is { } url)
        {
            _launcher.OpenUrl(url);
            e.Handled = true;
            return;
        }

        // One click places the selection start, two select a word, three a line; a fourth
        // click starts over.
        var unit = ((Math.Max(1, e.ClickCount) - 1) % 3) switch
        {
            1 => TerminalSelectionUnit.Word,
            2 => TerminalSelectionUnit.Line,
            _ => TerminalSelectionUnit.Cell,
        };

        var point = e.GetPosition(this);
        _lastPointer = point;
        _session.ReadBuffer(view =>
        {
            _selection.Begin(PointToCell(point, view), unit, view);
            return 0;
        });

        _selecting = true;
        e.Pointer.Capture(this);
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);

        // Phishing mitigation: surface the real OSC 8 target rather than the styled
        // link text. Per-cell hyperlink hit-testing needs buffer-view support it doesn't have
        // yet — the active-hyperlink target is shown while one is in effect (named gap).
        var link = _session?.LastHyperlink;
        ToolTip.SetTip(this, link);

        if (!_selecting)
            return;

        var point = e.GetPosition(this);
        _lastPointer = point;
        ExtendSelectionTo(point);
        SetEdgeDirection(point.Y < 0 ? 1 : point.Y > Bounds.Height ? -1 : 0);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        // A right-button release opens the menu itself, so the base class does not also raise
        // ContextRequested for ancestors' menus.
        if (e.InitialPressMouseButton == MouseButton.Right)
        {
            var point = e.GetPosition(this);
            if (_session is not null && new Rect(Bounds.Size).Contains(point))
                ShowContextMenu(point);
            e.Handled = true;
            return;
        }

        base.OnPointerReleased(e);
        if (_selecting)
        {
            EndSelectionDrag();
            e.Pointer.Capture(null);
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndSelectionDrag();
    }

    private void EndSelectionDrag()
    {
        _selecting = false;
        StopEdgeScroll();
    }

    private void ExtendSelectionTo(Point point)
    {
        if (_session is null)
            return;

        _session.ReadBuffer(view =>
        {
            _selection.Extend(PointToCell(point, view), view);
            return 0;
        });
        InvalidateVisual();
    }

    /// <summary>The stable buffer position under <paramref name="p"/>, clamped to the grid and the
    /// buffer.</summary>
    private (long Line, int Col) PointToCell(Point p, ITerminalBufferView view)
    {
        var col = Math.Clamp((int)(p.X / _cellWidth), 0, Math.Max(0, _cols - 1));
        var screenRow = Math.Clamp((int)(p.Y / _cellHeight), 0, Math.Max(0, _rows - 1));
        var (_, top) = ViewportLines(view);
        var absolute = Math.Min(top + screenRow, Math.Max(0, view.TotalLines - 1));
        return (absolute + view.TrimmedLines, col);
    }

    // ── edge autoscroll ─────────────────────────────────────────────────────────────────────

    // direction: 1 scrolls back through history, -1 scrolls toward the bottom, 0 stops.
    private void SetEdgeDirection(int direction)
    {
        _edgeDirection = direction;
        if (direction == 0)
        {
            _edgeTimer?.Stop();
            return;
        }

        _edgeTimer ??= _ui?.CreateTimer(EdgeScrollInterval, OnEdgeScrollTick);
        _edgeTimer?.Start();
    }

    private void StopEdgeScroll()
    {
        _edgeDirection = 0;
        _edgeTimer?.Stop();
    }

    private void DisposeEdgeScroll()
    {
        _edgeDirection = 0;
        _edgeTimer?.Dispose();
        _edgeTimer = null;
    }

    internal void EdgeScrollTickForTesting() => OnEdgeScrollTick();

    private void OnEdgeScrollTick()
    {
        if (!_selecting || _session is null || _edgeDirection == 0)
        {
            StopEdgeScroll();
            return;
        }

        var max = Math.Max(0, _lastMetrics.Max);
        _scrollOffsetLines = Math.Clamp(Math.Round(_scrollOffsetLines) + _edgeDirection, 0, max);
        ExtendSelectionTo(_lastPointer);
    }

    // ── context menu ────────────────────────────────────────────────────────────────────────

    // The menu is built per right-click because its one item depends on the cell that was hit,
    // so there is no control-owned ContextMenu for Avalonia to close when another opens. The
    // live one is tracked and closed explicitly.
    private ContextMenu? _openMenu;

    internal ContextMenu? OpenMenuForTesting => _openMenu;

    // The headless overlay popup swallows a right-button press made while a menu is open, so a
    // test opens the second menu directly.
    internal void ShowContextMenuForTesting(Point point) => ShowContextMenu(point);

    private void ShowContextMenu(Point point)
    {
        var hit = _session!.ReadBuffer(view => PointToCell(point, view));
        OpenMenu(new ContextMenu
        {
            ItemsSource = BuildContextMenuItems(hit),
            Placement = PlacementMode.Pointer,
        });
    }

    /// <summary>Inside a non-empty selection the menu offers Copy Selected; anywhere else it
    /// offers Paste, which is disabled when the shell has exited.</summary>
    internal IReadOnlyList<MenuItem> BuildContextMenuItems((long Line, int Col) hit)
    {
        if (_selection.Contains(hit))
        {
            var copy = new MenuItem
            {
                Header = "Copy Selected",
                InputGesture = new KeyGesture(Key.C, KeyModifiers.Control),
            };
            copy.Click += (_, _) => CopySelection();
            return [copy];
        }

        var paste = new MenuItem
        {
            Header = "Paste",
            InputGesture = new KeyGesture(Key.V, KeyModifiers.Control | KeyModifiers.Shift),
            IsEnabled = CanPaste,
        };
        paste.Click += (_, _) => _ = PasteAsync();
        return [paste];
    }

    private void OpenMenu(ContextMenu menu)
    {
        CloseContextMenu();

        _openMenu = menu;
        EventHandler<RoutedEventArgs>? onClosed = null;
        onClosed = (_, _) =>
        {
            menu.Closed -= onClosed;
            if (ReferenceEquals(_openMenu, menu))
                _openMenu = null;
            // Typing continues in the terminal once the menu is gone.
            if (!_tornDown && this.GetVisualRoot() is not null)
                Focus();
        };
        menu.Closed += onClosed;
        menu.Open(this);
    }

    private void CloseContextMenu()
    {
        if (_openMenu is not { } previous)
            return;
        _openMenu = null;
        previous.Close();
    }

    // ── clearing ────────────────────────────────────────────────────────────────────────────

    private void ClearSelection()
    {
        var had = !_selection.IsEmpty;
        _selection.Clear();
        if (had)
            InvalidateVisual();
    }

    // ── copy and paste ──────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Copies the selected text to the clipboard with platform line endings, then clears the
    /// selection. Returns the text copied, or null when nothing was selected or the selection
    /// holds no text.
    /// </summary>
    internal string? CopySelection()
    {
        if (_session is null || _selection.IsEmpty)
            return null;

        var text = _session.ReadBuffer(view => _selection.GetText(view));
        string? copied = null;
        if (!string.IsNullOrEmpty(text))
        {
            copied = text.ReplaceLineEndings(Environment.NewLine);
            _ = SetClipboardTextAsync(copied);
        }

        ClearSelection();
        return copied;
    }

    private async Task SetClipboardTextAsync(string text)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
            return;

        try
        {
            await clipboard.SetTextAsync(text);
        }
        catch (Exception ex)
        {
            AppLog.Write(AppLogLevel.Warn, "terminal", "clipboard copy failed", ex);
        }
    }

    private bool CanPaste => _session is { State: not TerminalSessionState.Exited };

    private async Task PasteAsync()
    {
        var session = _session;
        if (session is null)
            return;
        var clip = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clip is null)
            return;
        string? text;
        try
        {
#pragma warning disable CS0618 // GetTextAsync: the replacement extension needs IAsyncDataTransfer, not available on this Avalonia
            text = await clip.GetTextAsync();
#pragma warning restore CS0618
        }
        catch (Exception ex)
        {
            // A clipboard owned by another process can refuse the read.
            AppLog.Write(AppLogLevel.Warn, "terminal", "clipboard paste failed", ex);
            return;
        }

        // The clipboard read can outlast the session it was asked for: a tab swap or a shell exit
        // during the await must not send the text elsewhere or to an exited pty.
        if (string.IsNullOrEmpty(text) || !ReferenceEquals(session, _session)
            || session.State is TerminalSessionState.Exited)
            return;

        var bracketed = session.ReadBuffer(v => v.IsAlternateBuffer) || session.BracketedPasteMode;
        if (bracketed)
        {
            session.Write("\x1b[200~"u8);
            session.Write(System.Text.Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\r")));
            session.Write("\x1b[201~"u8);
        }
        else
        {
            session.Write(System.Text.Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\r")));
        }
        FollowOutputAfterInput();
    }

    // ── highlight colours ───────────────────────────────────────────────────────────────────

    private static ulong SelectedKey(uint fgArgb, uint bgArgb) => ((ulong)fgArgb << 32) | bgArgb;

    private uint SelectedForegroundFor(ulong key)
        => ArgbOf(TerminalSelection.SelectedForeground(
            RgbOf((uint)(key >> 32)), _frameSelRgb, RgbOf((uint)key), _frameTermBgRgb, _frameTermFgRgb));

    // A hidden cell stays invisible under the highlight: its text takes the colour the highlight
    // leaves on the cell's own background.
    private uint HiddenSelectedForeground(uint cellBgArgb)
        => ArgbOf(TerminalSelection.Composite(_frameSelRgb, RgbOf(cellBgArgb)));

    private static Rgb RgbOf(uint argb)
        => Rgb.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
}
