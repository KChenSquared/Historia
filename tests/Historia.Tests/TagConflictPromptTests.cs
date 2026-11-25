namespace Historia.Tests;

/// <summary>The remedy for local tags that differ from a remote: the confirmation wording and the
/// replace flow's ask-first, fetch-per-remote behaviour.</summary>
public sealed class TagConflictPromptTests : IAsyncDisposable
{
    private sealed class InlineRunner : IRepoNetworkActionRunner
    {
        public int Runs { get; private set; }

#pragma warning disable CS0067 // Required by the interface; the tests never listen.
        public event EventHandler<RepoNetworkProgress>? ProgressChanged;
#pragma warning restore CS0067

        public void Cancel(RepositoryContext repo)
        {
        }

        public GitProgress? CurrentProgress(RepositoryContext repo) => null;

        public async Task RunExclusiveAsync(RepositoryContext repo, string label, Func<IProgress<GitProgress>, CancellationToken, Task> operation)
        {
            Runs++;
            await operation(new Progress<GitProgress>(), CancellationToken.None);
        }
    }

    private readonly MiniHost _host = new();
    private readonly List<TestRepositoryBuilder> _repos = [];
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeNotificationService _notifications = new();
    private readonly InlineRunner _runner = new();

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        foreach (var repo in _repos)
            repo.Dispose();
    }

    private static TagDivergence Div(string tag, string remote) => new(tag, remote, null);

    [Fact]
    public void The_effect_for_one_tag_on_one_remote_names_the_tag_and_the_remote()
    {
        var text = TagConflictPrompt.Effect([Div("v1", "origin")]);

        Assert.StartsWith("This moves your local tag 'v1' to the commit origin has for it.", text);
        Assert.Contains("drops out of the graph", text);
    }

    [Fact]
    public void The_effect_for_several_tags_on_one_remote_lists_them_without_repeating_the_remote()
    {
        var text = TagConflictPrompt.Effect([Div("v1", "origin"), Div("v2", "origin")]);

        Assert.StartsWith("This moves your local tags 'v1', 'v2' to the commits origin has for them.", text);
    }

    [Fact]
    public void The_effect_for_several_remotes_names_each_tag_with_its_remote()
    {
        var text = TagConflictPrompt.Effect([Div("v1", "origin"), Div("v2", "upstream")]);

        Assert.Contains("'v1' (origin), 'v2' (upstream)", text);
    }

    [Fact]
    public async Task Replacing_an_empty_list_asks_nothing_and_runs_nothing()
    {
        await TagConflictPrompt.ReplaceAsync(null!, [], _runner, _dialogs, _notifications);

        Assert.Empty(_dialogs.Calls);
        Assert.Equal(0, _runner.Runs);
        Assert.Empty(_notifications.Published);
    }

    [Fact]
    public async Task A_declined_confirmation_makes_no_fetch()
    {
        _dialogs.EnqueueConfirmDestructive(false);

        await TagConflictPrompt.ReplaceAsync(null!, [Div("v1", "origin")], _runner, _dialogs, _notifications);

        Assert.Single(_dialogs.ConfirmDestructiveCalls);
        Assert.Equal(0, _runner.Runs);
        Assert.Empty(_notifications.Published);
    }

    [Fact]
    public async Task A_tag_that_differs_on_two_remotes_is_left_out_and_named()
    {
        await TagConflictPrompt.ReplaceAsync(null!, [Div("v1", "origin"), Div("v1", "upstream")], _runner, _dialogs, _notifications);

        Assert.Empty(_dialogs.Calls);
        Assert.Equal(0, _runner.Runs);
        var notice = Assert.Single(_notifications.Published);
        Assert.Equal(NotificationSeverity.Info, notice.Severity);
        Assert.Equal("v1 differs on origin and upstream; choose a remote from its menu.", notice.Message);
    }

    [Fact]
    [Trait("tier", "git")]
    public async Task A_bulk_replace_fetches_only_tags_that_differ_on_one_remote()
    {
        var repo = TestRepositoryBuilder.Create();
        _repos.Add(repo);
        repo.Git("remote", "add", "origin", "https://example.invalid/origin.git");
        repo.Git("remote", "add", "upstream", "https://example.invalid/upstream.git");
        var cli = new InterceptingGitCliService(_host.Cli)
        {
            Intercept = r => r.Arguments.Contains("fetch") ? new GitCliResult(0, "", "", GitErrorKind.None, TimeSpan.Zero) : null,
        };
        await using var ctx = _host.Open(repo.Path, cli);
        _dialogs.EnqueueConfirmDestructive(true);

        await TagConflictPrompt.ReplaceAsync(
            ctx, [Div("v1", "origin"), Div("v1", "upstream"), Div("v2", "origin")], _runner, _dialogs, _notifications);

        Assert.Single(_dialogs.ConfirmDestructiveCalls);
        var fetch = Assert.Single(cli.Requests, r => r.Arguments.Contains("fetch"));
        Assert.Contains("origin", fetch.Arguments);
        Assert.Contains("+refs/tags/v2:refs/tags/v2", fetch.Arguments);
        Assert.DoesNotContain("+refs/tags/v1:refs/tags/v1", fetch.Arguments);
        Assert.Equal(
            ["v1 differs on origin and upstream; choose a remote from its menu.", "Replaced v2 with origin's."],
            _notifications.Published.Select(n => n.Message));
    }

    [Fact]
    [Trait("tier", "git")]
    public async Task A_confirmed_replace_asks_once_and_fetches_each_remote_with_forced_refspecs()
    {
        var repo = TestRepositoryBuilder.Create();
        _repos.Add(repo);
        repo.Git("remote", "add", "origin", "https://example.invalid/origin.git");
        repo.Git("remote", "add", "upstream", "https://example.invalid/upstream.git");
        var cli = new InterceptingGitCliService(_host.Cli)
        {
            Intercept = r => r.Arguments.Contains("fetch") ? new GitCliResult(0, "", "", GitErrorKind.None, TimeSpan.Zero) : null,
        };
        await using var ctx = _host.Open(repo.Path, cli);
        _dialogs.EnqueueConfirmDestructive(true);

        await TagConflictPrompt.ReplaceAsync(
            ctx, [Div("v1", "origin"), Div("v2", "origin"), Div("v3", "upstream")], _runner, _dialogs, _notifications);

        Assert.Single(_dialogs.ConfirmDestructiveCalls);
        Assert.Equal(1, _runner.Runs);
        var fetches = cli.Requests.Where(r => r.Arguments.Contains("fetch")).ToList();
        Assert.Equal(2, fetches.Count);
        var origin = Assert.Single(fetches, r => r.Arguments.Contains("origin"));
        Assert.Contains("+refs/tags/v1:refs/tags/v1", origin.Arguments);
        Assert.Contains("+refs/tags/v2:refs/tags/v2", origin.Arguments);
        var upstream = Assert.Single(fetches, r => r.Arguments.Contains("upstream"));
        Assert.Contains("+refs/tags/v3:refs/tags/v3", upstream.Arguments);
        Assert.Equal("Replaced 3 tags.", Assert.Single(_notifications.Published).Message);
    }
}
