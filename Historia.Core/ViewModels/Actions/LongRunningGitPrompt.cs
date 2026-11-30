namespace Historia.Services.UI;

/// <summary>
/// Asks the user, when the window is closing while a git write has run for a long time, whether to
/// end it or leave it running. A started write is never ended any other way: ending one can leave
/// <c>*.lock</c> files in the repository, so nothing happens without the user choosing it.
/// </summary>
public static class LongRunningGitPrompt
{
    internal const string EndLabel = "End git and close";
    internal const string LeaveLabel = "Close and leave it running";

    /// <summary>How long ending the processes may take before the window closes anyway.</summary>
    internal static readonly TimeSpan EndWait = TimeSpan.FromSeconds(5);

    private const int MaxCommandChars = 80;

    internal const string LockFilesNote =
        "Ending it can leave lock files in the repository; if a later git action fails on one, Historia offers to remove it.";

    /// <summary>
    /// Shows the chooser for <paramref name="writes"/>, then runs <paramref name="thenAllowClose"/>
    /// (the rest of the close, such as the unsaved-work prompt), and returns whether the window may
    /// close. "End git and close" ends each process, but only once <paramref name="thenAllowClose"/>
    /// has allowed the close; "Close and leave it running" ends nothing; Cancel keeps the window
    /// open without running <paramref name="thenAllowClose"/>, so nothing is discarded or ended.
    /// No writes means nothing to ask.
    /// </summary>
    public static async Task<bool> ResolveAsync(
        IReadOnlyList<RunningGitWrite> writes, IRunningGitWrites running, IDialogService dialogs,
        Func<Task<bool>> thenAllowClose)
    {
        if (writes.Count == 0)
            return await thenAllowClose().ConfigureAwait(true);

        var message = string.Join("\n", writes.Select(w => $"{Shorten(w.Description)}  (running for {FormatElapsed(w.Elapsed)})"))
            + "\n\n" + LockFilesNote;

        // Multi-remedy chooser under the destructive-confirm contract: end (destructive), leave
        // running, "Cancel" (implicit, rightmost, the default).
        var choice = await dialogs.ChooseAsync(
            title: "Git is still running",
            message: message,
            options: [EndLabel, LeaveLabel],
            defaultIndex: 1,
            destructiveIndex: 0,
            icon: DialogIcon.Warning).ConfigureAwait(true);

        if (choice is not (0 or 1))
        {
            AppLog.Write(AppLogLevel.Info, "MainWindow", "Closing cancelled while a git write is running.");
            return false;
        }

        if (!await thenAllowClose().ConfigureAwait(true))
        {
            AppLog.Write(AppLogLevel.Info, "MainWindow", "Closing cancelled after the git prompt; no git write was ended.");
            return false;
        }

        if (choice == 0)
        {
            // The chooser above is the confirmation: its destructive option is the only way here.
            AppLog.Write(AppLogLevel.Info, "MainWindow", $"Closing: ending {writes.Count} running git write(s) at the user's request.");
            await running.EndAsync(writes, EndWait).ConfigureAwait(true);
        }
        else
        {
            AppLog.Write(AppLogLevel.Info, "MainWindow", $"Closing: leaving {writes.Count} running git write(s) running at the user's request.");
        }

        return true;
    }

    internal static string Shorten(string command)
        => command.Length <= MaxCommandChars ? command : command[..MaxCommandChars] + "…";

    internal static string FormatElapsed(TimeSpan elapsed)
    {
        var seconds = (int)Math.Max(0, Math.Round(elapsed.TotalSeconds));
        return seconds < 60 ? $"{seconds} s" : $"{seconds / 60} min {seconds % 60} s";
    }
}
