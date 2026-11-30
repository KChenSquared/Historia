namespace Historia.Tests;

/// <summary>A fetch that would move a local tag the remote re-pointed fails as
/// <see cref="GitErrorKind.TagConflict"/> naming the tag, and a fetch with
/// <see cref="GitFetchOptions.ReplaceTags"/> moves only that tag to the remote's commit.</summary>
[Trait("tier", "git")]
public sealed class GitGatewayTagConflictTests : IAsyncDisposable
{
    private readonly MiniHost _host = new();
    private readonly TestRepositoryBuilder _upstream = TestRepositoryBuilder.Create();
    private readonly TestRepositoryBuilder _local = TestRepositoryBuilder.Create();

    public async ValueTask DisposeAsync()
    {
        _local.Dispose();
        _upstream.Dispose();
        await _host.DisposeAsync();
    }

    private GitGateway MakeGateway(RepositoryContext ctx, IGitCliService cli) => new(
        ctx,
        cli,
        _host.Provider.GetRequiredService<IRepoLayoutService>(),
        _host.Provider.GetRequiredService<ICredentialVaultService>());

    [Fact]
    public async Task A_moved_remote_tag_is_a_tag_conflict_until_replaced()
    {
        _upstream.WriteFile("f.txt", "1").Stage().Commit("one");
        _upstream.Git("tag", "v1");
        _upstream.Git("tag", "keep");
        _local.Git("remote", "add", "origin", _upstream.Path);
        _local.Git("fetch", "origin");
        _upstream.WriteFile("f.txt", "2").Stage().Commit("two");
        _upstream.Git("tag", "-f", "v1");
        _upstream.Git("tag", "-f", "keep");
        var keepBefore = _local.Git("rev-parse", "keep").Trim();

        await using var ctx = _host.Open(_local.Path);
        var gw = MakeGateway(ctx, _host.Provider.GetRequiredService<IGitCliService>());

        var ex = await Assert.ThrowsAsync<HistoriaGitException>(
            () => gw.FetchAsync("origin", new GitFetchOptions { Tags = true }, progress: null));
        Assert.Equal(GitErrorKind.TagConflict, ex.Kind);
        Assert.Equal(["keep", "v1"], GitErrorClassifier.ClobberedTags(ex.Details).Order(StringComparer.Ordinal));
        // Every branch still moved.
        Assert.Equal(_upstream.Git("rev-parse", "main").Trim(), _local.Git("rev-parse", "origin/main").Trim());
        Assert.Equal([("keep", "origin"), ("v1", "origin")], ctx.State.DivergentTags.Select(d => (d.Tag, d.Remote)));

        await gw.FetchAsync("origin", new GitFetchOptions { ReplaceTags = ["v1"] }, progress: null);

        Assert.Equal(_upstream.Git("rev-parse", "v1").Trim(), _local.Git("rev-parse", "v1").Trim());
        Assert.Equal(keepBefore, _local.Git("rev-parse", "keep").Trim());
        Assert.Equal([("keep", "origin")], ctx.State.DivergentTags.Select(d => (d.Tag, d.Remote)));
    }

    [Fact]
    public async Task A_clean_tags_fetch_clears_the_remote_s_divergent_tags()
    {
        _upstream.WriteFile("f.txt", "1").Stage().Commit("one");
        _upstream.Git("tag", "v1");
        _local.Git("remote", "add", "origin", _upstream.Path);
        _local.Git("fetch", "origin");
        await using var ctx = _host.Open(_local.Path);
        var gw = MakeGateway(ctx, _host.Provider.GetRequiredService<IGitCliService>());
        ctx.State.RecordTagFetch("origin", ["v1"]);
        ctx.State.RecordTagFetch("other", ["v2"]);

        await gw.FetchAsync("origin", new GitFetchOptions { Tags = true }, progress: null);

        Assert.Equal([("v2", "other")], ctx.State.DivergentTags.Select(d => (d.Tag, d.Remote)));
    }

    [Fact]
    public async Task Replaced_tags_are_passed_as_forced_tag_refspecs()
    {
        _local.Git("remote", "add", "origin", "https://example.invalid/origin.git");
        await using var ctx = _host.Open(_local.Path);
        var cli = new RecordingGitCliService();

        await MakeGateway(ctx, cli).FetchAsync("origin", new GitFetchOptions { ReplaceTags = ["v1", "release/2"] }, progress: null);

        var fetch = Assert.Single(cli.Requests, r => r.Arguments.Contains("fetch"));
        Assert.Contains("+refs/tags/v1:refs/tags/v1", fetch.Arguments);
        Assert.Contains("+refs/tags/release/2:refs/tags/release/2", fetch.Arguments);
    }

    [Fact]
    public async Task A_remote_that_is_not_the_tag_remote_brings_no_tags_and_records_nothing()
    {
        using var origin = TestRepositoryBuilder.Create();
        origin.WriteFile("o.txt", "o").Stage().Commit("origin");
        _upstream.WriteFile("f.txt", "1").Stage().Commit("one");
        _upstream.Git("tag", "v1");
        _local.Git("remote", "add", "origin", origin.Path);
        _local.Git("remote", "add", "fork", _upstream.Path);
        _local.Git("fetch", "fork", "--tags");
        var v1Before = _local.Git("rev-parse", "v1").Trim();
        _upstream.WriteFile("f.txt", "2").Stage().Commit("two");
        _upstream.Git("tag", "-f", "v1");
        _upstream.Git("tag", "fork-only");

        await using var ctx = _host.Open(_local.Path);
        var gw = MakeGateway(ctx, _host.Provider.GetRequiredService<IGitCliService>());

        // origin is first in config order, so it is the tag remote; fork's moved v1 is no conflict.
        await gw.FetchAsync("fork", new GitFetchOptions { Tags = true }, progress: null);

        Assert.Equal(_upstream.Git("rev-parse", "main").Trim(), _local.Git("rev-parse", "fork/main").Trim());
        Assert.Equal(v1Before, _local.Git("rev-parse", "v1").Trim());
        Assert.DoesNotContain("fork-only", _local.Git("tag", "--list").Split('\n', StringSplitOptions.TrimEntries));
        Assert.Empty(ctx.State.DivergentTags);
    }

    [Fact]
    public async Task A_pull_of_a_remote_that_is_not_the_tag_remote_passes_no_tags()
    {
        _local.Git("remote", "add", "origin", "https://example.invalid/origin.git");
        _local.Git("remote", "add", "fork", "https://example.invalid/fork.git");
        await using var ctx = _host.Open(_local.Path);
        var cli = new RecordingGitCliService();
        var gw = MakeGateway(ctx, cli);

        await gw.PullAsync("fork", "main", new GitPullOptions(), progress: null);
        await gw.PullAsync("origin", "main", new GitPullOptions(), progress: null);

        var pulls = cli.Requests.Where(r => r.Arguments.Contains("pull")).ToList();
        Assert.Contains("--no-tags", Assert.Single(pulls, p => p.Arguments.Contains("fork")).Arguments);
        Assert.DoesNotContain("--no-tags", Assert.Single(pulls, p => p.Arguments.Contains("origin")).Arguments);
    }

    [Fact]
    public async Task Replacing_all_tags_moves_every_differing_tag_keeps_local_ones_and_clears_divergence()
    {
        _upstream.WriteFile("f.txt", "1").Stage().Commit("one");
        _upstream.Git("tag", "v1");
        _upstream.Git("tag", "keep");
        _local.Git("remote", "add", "origin", _upstream.Path);
        _local.Git("fetch", "origin", "--tags");
        _local.Git("tag", "mine", "origin/main");
        _upstream.WriteFile("f.txt", "2").Stage().Commit("two");
        _upstream.Git("tag", "-f", "v1");
        _upstream.Git("tag", "-f", "keep");
        _upstream.Git("tag", "new");

        await using var ctx = _host.Open(_local.Path);
        ctx.State.RecordTagFetch("origin", ["keep", "v1"]);
        var gw = MakeGateway(ctx, _host.Provider.GetRequiredService<IGitCliService>());

        await gw.FetchAsync("origin", new GitFetchOptions { ReplaceAllTags = true }, progress: null);

        foreach (var tag in new[] { "v1", "keep", "new" })
            Assert.Equal(_upstream.Git("rev-parse", tag).Trim(), _local.Git("rev-parse", tag).Trim());
        Assert.Contains("mine", _local.Git("tag", "--list").Split('\n', StringSplitOptions.TrimEntries));
        Assert.Empty(ctx.State.DivergentTags);
    }

    [Fact]
    public async Task Replacing_all_tags_keeps_local_tags_even_when_git_config_prunes()
    {
        _upstream.WriteFile("f.txt", "1").Stage().Commit("one");
        _upstream.Git("tag", "v1");
        _local.Git("remote", "add", "origin", _upstream.Path);
        _local.Git("fetch", "origin", "--tags");
        _local.Git("tag", "mine", "origin/main");
        _local.Git("config", "fetch.prune", "true");
        _local.Git("config", "remote.origin.prune", "true");
        _upstream.WriteFile("f.txt", "2").Stage().Commit("two");
        _upstream.Git("tag", "-f", "v1");

        await using var ctx = _host.Open(_local.Path);
        var gw = MakeGateway(ctx, _host.Provider.GetRequiredService<IGitCliService>());

        await gw.FetchAsync("origin", new GitFetchOptions { ReplaceAllTags = true }, progress: null);

        Assert.Equal(_upstream.Git("rev-parse", "v1").Trim(), _local.Git("rev-parse", "v1").Trim());
        Assert.Contains("mine", _local.Git("tag", "--list").Split('\n', StringSplitOptions.TrimEntries));
    }

    [Fact]
    public async Task A_conflict_from_a_remote_that_stopped_being_the_tag_remote_mid_fetch_is_not_recorded()
    {
        _local.Git("remote", "add", "origin", "https://example.invalid/origin.git");
        _local.Git("remote", "add", "upstream", "https://example.invalid/upstream.git");
        await using var ctx = _host.Open(_local.Path);
        var layout = _host.Provider.GetRequiredService<IRepoLayoutService>();
        var cli = new InterceptingGitCliService(_host.Provider.GetRequiredService<IGitCliService>())
        {
            Intercept = r =>
            {
                if (!r.Arguments.Contains("fetch"))
                    return null;
                if (!r.Arguments.Contains("--tags"))
                    return new GitCliResult(0, "", "", GitErrorKind.None, TimeSpan.Zero);
                // "Use for tags" switches to upstream while origin's tag fetch is still running.
                layout.UpdateAsync(ctx.RepositoryPath, l => l with { TagRemote = "upstream" }).GetAwaiter().GetResult();
                return new GitCliResult(1, "", " ! [rejected]        v1         -> v1  (would clobber existing tag)",
                    GitErrorKind.TagConflict, TimeSpan.Zero);
            },
        };

        await Assert.ThrowsAsync<HistoriaGitException>(
            () => MakeGateway(ctx, cli).FetchAsync("origin", new GitFetchOptions { Tags = true }, progress: null));

        Assert.Empty(ctx.State.DivergentTags);
    }

    [Fact]
    public async Task The_tag_remote_comes_from_git_config_not_the_state_s_remote_list()
    {
        // The state's remote list is read at open, before these remotes exist, as it can still be
        // the cache seed on the first auto-fetch. The fetch must still see origin as the tag remote.
        await using var ctx = _host.Open(_local.Path);
        Assert.Empty(ctx.State.Remotes);
        _local.Git("remote", "add", "origin", "https://example.invalid/origin.git");
        _local.Git("remote", "add", "upstream", "https://example.invalid/upstream.git");
        var cli = new RecordingGitCliService();

        await MakeGateway(ctx, cli).FetchAsync("origin", new GitFetchOptions { Tags = true }, progress: null);

        var fetch = Assert.Single(cli.Requests, r => r.Arguments.Contains("fetch"));
        Assert.Contains("--tags", fetch.Arguments);
        Assert.DoesNotContain("--no-tags", fetch.Arguments);
    }

    [Fact]
    public async Task Replacing_one_tag_passes_no_prune()
    {
        _local.Git("remote", "add", "origin", "https://example.invalid/origin.git");
        await using var ctx = _host.Open(_local.Path);
        var cli = new RecordingGitCliService();

        await MakeGateway(ctx, cli).FetchAsync("origin", new GitFetchOptions { ReplaceTags = ["v1"] }, progress: null);

        Assert.Contains("--no-prune", Assert.Single(cli.Requests, r => r.Arguments.Contains("fetch")).Arguments);
    }

    [Theory]
    [InlineData("")]
    [InlineData("-v1")]
    [InlineData("v1:refs/heads/main")]
    [InlineData("v*")]
    [InlineData("v 1")]
    public void A_tag_name_that_would_change_the_refspec_is_refused(string tag)
        => Assert.Throws<ArgumentException>(() => GitGateway.ForcedTagRefSpec(tag));
}
