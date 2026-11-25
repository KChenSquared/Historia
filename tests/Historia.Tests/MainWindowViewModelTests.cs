namespace Historia.Tests;

/// <summary>
/// The shell window's view model: unsaved work blocks the close until the user resolves it, a
/// second close request during the prompt is refused without a second prompt, and a refused
/// prompt leaves the window open for the next attempt. A git write that has run a long time gets
/// its own prompt, and only choosing to end it ends it.
/// </summary>
public sealed class MainWindowViewModelTests
{
    private sealed class StubWork(string description, bool saves = true) : IUnsavedWork
    {
        public RepositoryContext Context => null!;
        public string Description { get; } = description;
        public int Saved { get; private set; }
        public int Discarded { get; private set; }

        public Task<bool> SaveAsync()
        {
            Saved++;
            return Task.FromResult(saves);
        }

        public void Discard() => Discarded++;
    }

    private sealed class FakeRunningWrites : IRunningGitWrites
    {
        public List<RunningGitWrite> Writes { get; } = [];
        public List<IReadOnlyList<RunningGitWrite>> Ended { get; } = [];

        public IDisposable Track(string description, Process process) => throw new NotSupportedException();

        public IReadOnlyList<RunningGitWrite> RunningLongerThan(TimeSpan threshold)
            => Writes.Where(w => w.Elapsed >= threshold).ToList();

        public Task EndAsync(IReadOnlyList<RunningGitWrite> writes, TimeSpan wait)
        {
            Ended.Add(writes);
            return Task.CompletedTask;
        }
    }

    private sealed class Rig
    {
        public UnsavedWorkRegistry Registry { get; } = new();
        public FakeDialogService Dialogs { get; } = new();
        public FakeRunningWrites Writes { get; } = new();
        public MainWindowViewModel Model { get; }

        public Rig(bool withDialogs = true)
            => Model = new MainWindowViewModel(Registry, withDialogs ? Dialogs : null, Writes);
    }

    private static RunningGitWrite Write(int seconds, string command = "git commit -m work")
        => new(1, command, TimeSpan.FromSeconds(seconds));

    private const int EndGit = 0;
    private const int LeaveRunning = 1;

    private const int Save = 0;
    private const int Discard = 1;
    private const int Cancel = -1;

    [Fact]
    public void The_status_text_starts_as_ready()
    {
        var model = new MainWindowViewModel();

        Assert.Equal("Ready", model.StatusText);
    }

    [Fact]
    public void Without_unsaved_work_the_window_closes()
    {
        var rig = new Rig();

        Assert.Equal(CloseDecision.Allow, rig.Model.EvaluateClose());
        Assert.Empty(rig.Dialogs.Calls);
    }

    [Fact]
    public void Without_services_the_window_closes()
    {
        var model = new MainWindowViewModel();

        Assert.Equal(CloseDecision.Allow, model.EvaluateClose());
    }

    [Fact]
    public void Without_a_dialog_service_unsaved_work_does_not_block_the_close()
    {
        var rig = new Rig(withDialogs: false);
        rig.Registry.Register(new StubWork("a.txt"));

        Assert.Equal(CloseDecision.Allow, rig.Model.EvaluateClose());
    }

    [Fact]
    public void Unsaved_work_cancels_the_close_and_asks_for_a_prompt()
    {
        var rig = new Rig();
        rig.Registry.Register(new StubWork("a.txt"));

        Assert.Equal(CloseDecision.CancelAndPrompt, rig.Model.EvaluateClose());
    }

    [Fact]
    public async Task Saving_the_unsaved_work_lets_the_next_close_through()
    {
        var rig = new Rig();
        var work = new StubWork("a.txt");
        rig.Registry.Register(work);
        rig.Dialogs.EnqueueChoice(Save);

        Assert.Equal(CloseDecision.CancelAndPrompt, rig.Model.EvaluateClose());
        Assert.True(await rig.Model.ResolveUnsavedWorkAsync());

        Assert.Equal(1, work.Saved);
        Assert.Equal(CloseDecision.Allow, rig.Model.EvaluateClose());
    }

    [Fact]
    public async Task Discarding_the_unsaved_work_lets_the_next_close_through()
    {
        var rig = new Rig();
        var work = new StubWork("a.txt");
        rig.Registry.Register(work);
        rig.Dialogs.EnqueueChoice(Discard);

        rig.Model.EvaluateClose();
        Assert.True(await rig.Model.ResolveUnsavedWorkAsync());

        Assert.Equal(1, work.Discarded);
        Assert.Equal(CloseDecision.Allow, rig.Model.EvaluateClose());
    }

    [Fact]
    public async Task Cancelling_the_prompt_keeps_the_window_open_and_prompts_again_next_time()
    {
        var rig = new Rig();
        var work = new StubWork("a.txt");
        rig.Registry.Register(work);
        rig.Dialogs.EnqueueChoice(Cancel);

        rig.Model.EvaluateClose();
        Assert.False(await rig.Model.ResolveUnsavedWorkAsync());

        Assert.Equal(0, work.Saved);
        Assert.Equal(0, work.Discarded);
        Assert.Equal(CloseDecision.CancelAndPrompt, rig.Model.EvaluateClose());
    }

    [Fact]
    public async Task A_save_that_fails_blocks_the_close()
    {
        var rig = new Rig();
        rig.Registry.Register(new StubWork("a.txt", saves: false));
        rig.Dialogs.EnqueueChoice(Save);

        rig.Model.EvaluateClose();
        Assert.False(await rig.Model.ResolveUnsavedWorkAsync());

        Assert.Equal(CloseDecision.CancelAndPrompt, rig.Model.EvaluateClose());
    }

    [Fact]
    public async Task A_close_request_while_the_prompt_is_open_is_refused_without_a_second_prompt()
    {
        var rig = new Rig();
        rig.Registry.Register(new StubWork("a.txt"));
        rig.Dialogs.EnqueueChoice(Cancel);

        Assert.Equal(CloseDecision.CancelAndPrompt, rig.Model.EvaluateClose());
        Assert.Equal(CloseDecision.CancelOnly, rig.Model.EvaluateClose());
        Assert.Equal(CloseDecision.CancelOnly, rig.Model.EvaluateClose());

        await rig.Model.ResolveUnsavedWorkAsync();

        Assert.Single(rig.Dialogs.Calls, c => c.Method == nameof(IDialogService.ChooseAsync));
    }

    [Fact]
    public async Task The_prompt_names_every_item_that_has_unsaved_work()
    {
        var rig = new Rig();
        rig.Registry.Register(new StubWork("a.txt"));
        rig.Registry.Register(new StubWork("b.txt"));
        rig.Dialogs.EnqueueChoice(Cancel);

        rig.Model.EvaluateClose();
        await rig.Model.ResolveUnsavedWorkAsync();

        var prompt = Assert.Single(rig.Dialogs.Calls);
        Assert.Contains("a.txt", prompt.Detail);
        Assert.Contains("b.txt", prompt.Detail);
    }

    [Fact]
    public async Task Close_with_a_long_running_write_prompts()
    {
        var rig = new Rig();
        rig.Writes.Writes.Add(Write(45));
        rig.Dialogs.EnqueueChoice(Cancel);

        Assert.Equal(CloseDecision.CancelAndPrompt, rig.Model.EvaluateClose());
        await rig.Model.ResolveUnsavedWorkAsync();

        var prompt = Assert.Single(rig.Dialogs.Calls);
        Assert.Equal("Git is still running", prompt.Title);
        Assert.Contains("git commit -m work", prompt.Detail);
        Assert.Contains("45 s", prompt.Detail);
        Assert.Contains(LongRunningGitPrompt.LockFilesNote, prompt.Detail);
        Assert.DoesNotContain("next open", prompt.Detail);
    }

    [Fact]
    public async Task End_git_and_close_ends_it_and_closes()
    {
        var rig = new Rig();
        rig.Writes.Writes.Add(Write(45));
        rig.Dialogs.EnqueueChoice(EndGit);

        rig.Model.EvaluateClose();
        Assert.True(await rig.Model.ResolveUnsavedWorkAsync());

        var ended = Assert.Single(rig.Writes.Ended);
        Assert.Equal("git commit -m work", Assert.Single(ended).Description);
        Assert.Equal(CloseDecision.Allow, rig.Model.EvaluateClose());
    }

    [Fact]
    public async Task Leave_running_closes_and_ends_nothing()
    {
        var rig = new Rig();
        rig.Writes.Writes.Add(Write(45));
        rig.Dialogs.EnqueueChoice(LeaveRunning);

        rig.Model.EvaluateClose();
        Assert.True(await rig.Model.ResolveUnsavedWorkAsync());

        Assert.Empty(rig.Writes.Ended);
        Assert.Equal(CloseDecision.Allow, rig.Model.EvaluateClose());
    }

    [Fact]
    public async Task Cancel_keeps_the_window_open()
    {
        var rig = new Rig();
        rig.Writes.Writes.Add(Write(45));
        rig.Dialogs.EnqueueChoice(Cancel);

        rig.Model.EvaluateClose();
        Assert.False(await rig.Model.ResolveUnsavedWorkAsync());

        Assert.Empty(rig.Writes.Ended);
        Assert.Equal(CloseDecision.CancelAndPrompt, rig.Model.EvaluateClose());
    }

    [Fact]
    public void A_write_under_the_threshold_does_not_prompt()
    {
        var rig = new Rig();
        rig.Writes.Writes.Add(Write(10));

        Assert.Equal(CloseDecision.Allow, rig.Model.EvaluateClose());
        Assert.Empty(rig.Dialogs.Calls);
    }

    [Fact]
    public async Task The_long_running_write_is_asked_about_before_unsaved_work()
    {
        var rig = new Rig();
        rig.Registry.Register(new StubWork("a.txt"));
        rig.Writes.Writes.Add(Write(45));
        rig.Dialogs.EnqueueChoice(EndGit);
        rig.Dialogs.EnqueueChoice(Save);

        Assert.Equal(CloseDecision.CancelAndPrompt, rig.Model.EvaluateClose());
        Assert.True(await rig.Model.ResolveUnsavedWorkAsync());

        Assert.Equal(["Git is still running", "Unsaved changes"], rig.Dialogs.Calls.Select(c => c.Title));
        Assert.Single(rig.Writes.Ended);
    }

    [Fact]
    public async Task A_write_that_passes_the_threshold_during_the_unsaved_work_prompt_is_asked_about()
    {
        var rig = new Rig();
        rig.Registry.Register(new StubWork("a.txt"));
        rig.Dialogs.BeforeChoose = title =>
        {
            if (title == "Unsaved changes")
                rig.Writes.Writes.Add(Write(45));
        };
        rig.Dialogs.EnqueueChoice(Save);
        rig.Dialogs.EnqueueChoice(EndGit);

        Assert.Equal(CloseDecision.CancelAndPrompt, rig.Model.EvaluateClose());
        Assert.True(await rig.Model.ResolveUnsavedWorkAsync());

        Assert.Equal(["Unsaved changes", "Git is still running"], rig.Dialogs.Calls.Select(c => c.Title));
        Assert.Single(rig.Writes.Ended);
    }

    [Fact]
    public async Task Cancelling_the_git_prompt_does_not_ask_about_unsaved_work()
    {
        var rig = new Rig();
        rig.Registry.Register(new StubWork("a.txt"));
        rig.Writes.Writes.Add(Write(45));
        rig.Dialogs.EnqueueChoice(Cancel);

        rig.Model.EvaluateClose();
        Assert.False(await rig.Model.ResolveUnsavedWorkAsync());

        Assert.Equal("Git is still running", Assert.Single(rig.Dialogs.Calls).Title);
        Assert.Empty(rig.Writes.Ended);
    }

    [Fact]
    public async Task Cancelling_the_unsaved_work_prompt_after_choosing_end_git_ends_nothing()
    {
        var rig = new Rig();
        rig.Registry.Register(new StubWork("a.txt"));
        rig.Writes.Writes.Add(Write(45));
        rig.Dialogs.EnqueueChoice(EndGit);
        rig.Dialogs.EnqueueChoice(Cancel);

        rig.Model.EvaluateClose();
        Assert.False(await rig.Model.ResolveUnsavedWorkAsync());

        Assert.Equal(2, rig.Dialogs.Calls.Count);
        Assert.Empty(rig.Writes.Ended);
    }
}
