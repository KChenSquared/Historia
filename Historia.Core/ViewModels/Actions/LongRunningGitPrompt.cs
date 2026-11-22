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

    /// <summary>
    /// Shows the chooser for <paramref name="writes"/> and returns whether the window may close.
    /// "End git and close" ends each process and allows the close; "Close and leave it running"
    /// allows the close and ends nothing; Cancel keeps the window open. No writes means nothing
    /// to ask, so the window may close.
    /// </summary>
    public static async Task<bool> ResolveAsync(
        IReadOnlyList<RunningGitWrite> writes, IRunningGitWrites running, IDialogService dialogs)
    {
        if (writes.Count == 0)
            return true;

        var message = string.Join("\n", writes.Select(w => $"{Shorten(w.Description)}  (running for {FormatElapsed(w.Elapsed)})"))
            + "\n\nEnding it can leave lock files in the repository. Historia offers to remove them when you next open it.";

        // Multi-remedy chooser under the destructive-confirm contract: end (destructive), leave
        // running, "Cancel" (implicit, rightmost, the default).
        var choice = await dialogs.ChooseAsync(
            title: "Git is still running",
            message: message,
            options: [EndLabel, LeaveLabel],
            defaultIndex: 1,
            destructiveIndex: 0,
            icon: DialogIcon.Warning).ConfigureAwait(true);

        switch (choice)
        {
            case 0:
                // The chooser above is the confirmation: its destructive option is the only way here.
                AppLog.Write(AppLogLevel.Info, "MainWindow", $"Closing: ending {writes.Count} running git write(s) at the user's request.");
                await running.EndAsync(writes, EndWait).ConfigureAwait(true);
                return true;

            case 1:
                AppLog.Write(AppLogLevel.Info, "MainWindow", $"Closing: leaving {writes.Count} running git write(s) running at the user's request.");
                return true;

            default:
                AppLog.Write(AppLogLevel.Info, "MainWindow", "Closing cancelled while a git write is running.");
                return false;
        }
    }

    internal static string Shorten(string command)
        => command.Length <= MaxCommandChars ? command : command[..MaxCommandChars] + "…";

    internal static string FormatElapsed(TimeSpan elapsed)
    {
        var seconds = (int)Math.Max(0, Math.Round(elapsed.TotalSeconds));
        return seconds < 60 ? $"{seconds} s" : $"{seconds / 60} min {seconds % 60} s";
    }
}
