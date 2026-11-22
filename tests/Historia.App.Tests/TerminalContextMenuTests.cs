namespace HistoriaApp.Tests;

/// <summary>
/// The terminal's right-click menu: Copy Selected inside a selection, Paste everywhere else, one
/// live popup at a time.
/// </summary>
[Trait("tier", "ui")]
public class TerminalContextMenuTests
{
    private static void RightClick(TerminalSelectionUiTests.Rig rig, int col, int row)
    {
        var p = rig.At(col, row);
        rig.Window.MouseDown(p, MouseButton.Right);
        rig.Window.MouseUp(p, MouseButton.Right);
        Dispatcher.UIThread.RunJobs();
    }

    private static List<MenuItem> Items(TerminalSelectionUiTests.Rig rig)
    {
        var menu = rig.Control.OpenMenuForTesting;
        Assert.NotNull(menu);
        return menu.Items.OfType<MenuItem>().ToList();
    }

    private static void Click(MenuItem item)
        => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

    private static async Task SetClipboardAsync(TerminalSelectionUiTests.Rig rig, string text)
    {
        var clipboard = TopLevel.GetTopLevel(rig.Control)?.Clipboard;
        Assert.NotNull(clipboard);
        await clipboard.SetTextAsync(text);
    }

    // PasteAsync awaits the clipboard, so its writes land on a later dispatcher turn.
    private static async Task WaitForWritesAsync(TerminalSelectionUiTests.RecordingPty pty)
    {
        for (var i = 0; i < 100 && pty.Writes.Count == 0; i++)
        {
            await Task.Delay(10);
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void RightClickInsideSelection_OffersOnlyCopySelected()
    {
        using var rig = TerminalSelectionUiTests.NewRig();
        rig.Pty.Emit("hello world");
        rig.Drag((0, 0), (4, 0));

        RightClick(rig, 2, 0);

        var item = Assert.Single(Items(rig));
        Assert.Equal("Copy Selected", item.Header);
        Assert.Equal("Ctrl+C", item.InputGesture?.ToString());
        Assert.True(item.IsEnabled);
    }

    [AvaloniaFact]
    public void RightClickOutsideSelection_OffersOnlyPaste()
    {
        using var rig = TerminalSelectionUiTests.NewRig();
        rig.Pty.Emit("hello world");
        rig.Drag((0, 0), (4, 0));

        RightClick(rig, 8, 0);

        var item = Assert.Single(Items(rig));
        Assert.Equal("Paste", item.Header);
        Assert.Equal("Ctrl+Shift+V", item.InputGesture?.ToString());
        Assert.True(item.IsEnabled);
    }

    [AvaloniaFact]
    public void RightClickWithNoSelection_OffersOnlyPaste()
    {
        using var rig = TerminalSelectionUiTests.NewRig();
        rig.Pty.Emit("hello world");

        RightClick(rig, 2, 0);

        var item = Assert.Single(Items(rig));
        Assert.Equal("Paste", item.Header);
    }

    [AvaloniaFact]
    public void RightClickOnAClickedButEmptySelection_OffersPaste()
    {
        using var rig = TerminalSelectionUiTests.NewRig();
        rig.Pty.Emit("hello world");
        rig.Click(2, 0);

        RightClick(rig, 2, 0);

        Assert.Equal("Paste", Assert.Single(Items(rig)).Header);
    }

    [AvaloniaFact]
    public void RightClick_DoesNotChangeSelection()
    {
        using var rig = TerminalSelectionUiTests.NewRig();
        rig.Pty.Emit("hello world\r\nsecond row");
        rig.Drag((0, 0), (4, 0));

        RightClick(rig, 3, 1);
        RightClick(rig, 2, 0);

        Assert.True(rig.Control.HasSelectionForTesting);
        Assert.Equal("hello", rig.Control.CopySelection());
    }

    [AvaloniaFact]
    public void RightClick_DoesNotRaiseContextRequested()
    {
        using var rig = TerminalSelectionUiTests.NewRig();
        rig.Pty.Emit("hello world");
        var raised = 0;
        rig.Window.AddHandler(Control.ContextRequestedEvent, (_, _) => raised++, handledEventsToo: true);

        RightClick(rig, 2, 0);

        Assert.Equal(0, raised);
        Assert.NotNull(rig.Control.OpenMenuForTesting);
    }

    [AvaloniaFact]
    public async Task CopySelectedItem_CopiesAndClearsSelection()
    {
        using var rig = TerminalSelectionUiTests.NewRig();
        rig.Pty.Emit("hello world");
        rig.Drag((0, 0), (4, 0));
        RightClick(rig, 2, 0);

        Click(Items(rig).Single());

        Assert.False(rig.Control.HasSelectionForTesting);
        Assert.Equal("hello", await TerminalSelectionUiTests.ClipboardTextAsync(rig));
    }

    [AvaloniaFact]
    public async Task PasteItem_WritesClipboardTextToSession()
    {
        using var rig = TerminalSelectionUiTests.NewRig();
        await SetClipboardAsync(rig, "first\nsecond");
        RightClick(rig, 2, 0);

        Click(Items(rig).Single());
        await WaitForWritesAsync(rig.Pty);

        Assert.Equal("first\rsecond", System.Text.Encoding.UTF8.GetString(rig.Pty.AllWritten()));
    }

    [AvaloniaFact]
    public async Task PasteItem_IsBracketed_WhenTheChildTurnedItOn()
    {
        using var rig = TerminalSelectionUiTests.NewRig();
        rig.Pty.Emit("\x1b[?2004h");
        await SetClipboardAsync(rig, "first\nsecond");
        RightClick(rig, 2, 0);

        Click(Items(rig).Single());
        await WaitForWritesAsync(rig.Pty);

        Assert.Equal("\x1b[200~first\rsecond\x1b[201~", System.Text.Encoding.UTF8.GetString(rig.Pty.AllWritten()));
    }

    [AvaloniaFact]
    public void PasteItem_DisabledAfterShellExited()
    {
        using var rig = TerminalSelectionUiTests.NewRig();
        rig.Pty.Emit("hello world");
        rig.Pty.EmitExit(0);

        RightClick(rig, 2, 0);

        var item = Assert.Single(Items(rig));
        Assert.Equal("Paste", item.Header);
        Assert.False(item.IsEnabled);
    }

    [AvaloniaFact]
    public void CopySelectedItem_WorksAfterShellExited()
    {
        using var rig = TerminalSelectionUiTests.NewRig();
        rig.Pty.Emit("hello world");
        rig.Drag((0, 0), (4, 0));
        rig.Pty.EmitExit(0);

        RightClick(rig, 2, 0);

        Assert.True(Assert.Single(Items(rig)).IsEnabled);
    }

    [AvaloniaFact]
    public void SecondRightClick_ClosesPreviousMenu()
    {
        using var rig = TerminalSelectionUiTests.NewRig();
        rig.Pty.Emit("hello world");

        RightClick(rig, 2, 0);
        var first = rig.Control.OpenMenuForTesting;
        Assert.NotNull(first);
        Assert.True(first.IsOpen);

        // The headless overlay popup swallows a right-button press made while a menu is open,
        // so the second menu is opened through the same path the release takes.
        rig.Control.ShowContextMenuForTesting(rig.At(6, 0));
        Dispatcher.UIThread.RunJobs();
        var second = rig.Control.OpenMenuForTesting;

        Assert.NotNull(second);
        Assert.NotSame(first, second);
        Assert.False(first.IsOpen);
        Assert.True(second.IsOpen);
    }

    [AvaloniaFact]
    public void Teardown_ClosesOpenMenu()
    {
        using var rig = TerminalSelectionUiTests.NewRig();
        rig.Pty.Emit("hello world");
        RightClick(rig, 2, 0);
        var menu = rig.Control.OpenMenuForTesting;
        Assert.NotNull(menu);
        Assert.True(menu.IsOpen);

        rig.Control.Teardown();

        Assert.False(menu.IsOpen);
        Assert.Null(rig.Control.OpenMenuForTesting);
    }

    [AvaloniaFact]
    public void ClosingTheMenu_ReturnsFocusToTheTerminal()
    {
        using var rig = TerminalSelectionUiTests.NewRig();
        rig.Pty.Emit("hello world");
        RightClick(rig, 2, 0);
        var menu = rig.Control.OpenMenuForTesting;
        Assert.NotNull(menu);

        menu.Close();
        Dispatcher.UIThread.RunJobs();

        Assert.Null(rig.Control.OpenMenuForTesting);
        Assert.True(rig.Control.IsFocused);
    }
}
