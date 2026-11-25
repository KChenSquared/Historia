namespace Historia.ViewModels;

/// <summary>
/// The shell window's state: the status bar text and the close workflow. Closing is a two-step
/// exchange with the window: <see cref="EvaluateClose"/> decides synchronously, so the window can
/// cancel the close in the same event, and <see cref="ResolveUnsavedWorkAsync"/> then asks the user
/// what to do with the unsaved work and with any git write that has run a long time, and reports
/// whether the window may close. Unsaved work and long-running git writes block the close until the
/// user resolves them, and a second close request while a prompt is open is refused without a
/// second prompt.
/// </summary>
public sealed partial class MainWindowViewModel : ViewModelBase
{
    private readonly IUnsavedWorkRegistry? _unsavedWork;
    private readonly IDialogService? _dialogs;
    private readonly IRunningGitWrites? _runningWrites;
    private readonly UnsavedWorkCloseGate _closeGate = new();

    private IReadOnlyList<IUnsavedWork> _pendingWork = [];

    public MainWindowViewModel(
        IUnsavedWorkRegistry? unsavedWork = null, IDialogService? dialogs = null, IRunningGitWrites? runningWrites = null)
    {
        _unsavedWork = unsavedWork;
        _dialogs = dialogs;
        _runningWrites = runningWrites;
    }

    /// <summary>The text shown in the status bar.</summary>
    [ObservableProperty]
    public partial string StatusText { get; set; } = "Ready";

    /// <summary>
    /// Decides what a close request does. <see cref="CloseDecision.CancelAndPrompt"/> means the
    /// caller cancels the close and then awaits <see cref="ResolveUnsavedWorkAsync"/>;
    /// <see cref="CloseDecision.CancelOnly"/> means a prompt is already open. Without a dialog
    /// service there is nothing to ask, so the window closes.
    /// </summary>
    public CloseDecision EvaluateClose()
    {
        var work = _unsavedWork?.For(null) ?? [];
        var decision = _closeGate.Evaluate(_dialogs is not null ? work.Count + LongRunningWrites().Count : 0);
        if (decision == CloseDecision.CancelAndPrompt)
            _pendingWork = work;
        return decision;
    }

    private IReadOnlyList<RunningGitWrite> LongRunningWrites()
        => _runningWrites?.RunningLongerThan(RunningGitWrites.LongWrite) ?? [];

    /// <summary>
    /// Asks the user what to do with any git write that has run a long time, then to save or
    /// discard the unsaved work found by the last <see cref="EvaluateClose"/>, and returns whether
    /// the window may now close. A prompt that fails counts as a refusal. The
    /// gate is released either way, so the next close request prompts again.
    /// </summary>
    public async Task<bool> ResolveUnsavedWorkAsync()
    {
        var work = _pendingWork;
        _pendingWork = [];
        var proceed = false;
        try
        {
            if (_dialogs is not null)
            {
                // The git choice comes first, so cancelling it leaves the unsaved work untouched;
                // a chosen "End git" runs only after the unsaved-work prompt also allows the close.
                var dialogs = _dialogs;
                if (_runningWrites is not null && LongRunningWrites() is { Count: > 0 } writes)
                {
                    proceed = await LongRunningGitPrompt.ResolveAsync(
                        writes, _runningWrites, dialogs, () => UnsavedWorkPrompt.ResolveAsync(work, dialogs));
                }
                else
                {
                    proceed = await UnsavedWorkPrompt.ResolveAsync(work, dialogs);

                    // Read again: a write can pass the threshold while the unsaved-work prompt is open.
                    if (proceed && _runningWrites is not null && LongRunningWrites() is { Count: > 0 } late)
                        proceed = await LongRunningGitPrompt.ResolveAsync(late, _runningWrites, dialogs, () => Task.FromResult(true));
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Write(AppLogLevel.Warn, "MainWindow", "Resolving unsaved work and running git writes before close failed.", ex);
        }
        finally
        {
            _closeGate.Complete(proceed);
        }

        return proceed;
    }
}
