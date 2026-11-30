namespace Historia.Tests;

/// <summary>
/// A layout handed back to the UI always carries a commit for every row it names, even when a
/// headless job for the same tab keeps the foreground spill from writing and the cache has lost
/// its open store.
/// </summary>
[Trait("tier", "git")]
public sealed class GraphSpillSwapStoreTests : IAsyncDisposable
{
    private readonly MiniHost _host = new();
    private readonly List<TestRepositoryBuilder> _repos = [];

    private const int Commits = 300;
    private static readonly GraphQuery Q = new() { RefScope = GraphRefScope.AllRefs };

    public async ValueTask DisposeAsync()
    {
        foreach (var r in _repos)
            r.Dispose();
        await _host.DisposeAsync();
    }

    /// <summary>Open for the foreground spill of painted rows; nothing else ever starts, so a
    /// headless job enqueued through the service stays queued for the whole test.</summary>
    private sealed class QueuedOnlyGate : IBackgroundWorkGate
    {
        public bool IsOpen => true;
        public Task WaitUntilOpenAsync(CancellationToken ct = default) => Task.Delay(Timeout.Infinite, ct);
        public void ReportGraphSettled(RepositoryContext context) { }
    }

    private static void AssertEveryRowReadable(GraphLayoutResult layout)
    {
        Assert.True(
            layout.Layout.Commits.Count >= layout.Layout.RowCount,
            $"the layout names {layout.Layout.RowCount} rows but its store holds {layout.Layout.Commits.Count}");
        for (var i = 0; i < layout.Layout.RowCount; i++)
            Assert.False(layout.Layout.Commits[i].Id.Equals(default(GitObjectId)), $"row {i} is a blank row");
    }

    [Fact(Timeout = 60_000)]
    public async Task A_layout_returned_while_a_headless_job_holds_the_store_can_read_every_row()
    {
        var repo = TestRepositoryBuilder.FromTemplate("linear-300", b => b.LinearHistory(Commits));
        _repos.Add(repo);
        await _host.Settings.UpdateAsync(s => s with { GraphMetadataFromDisk = true });
        var svc = new GraphLayoutService(
            _host.Settings, _host.Locator, _host.Provider.GetRequiredService<IGitCliService>(), new QueuedOnlyGate());
        await using var ctx = _host.Open(repo.Path);
        ctx.MarkFirstGraphPaintDone();
        ctx.MarkFirstFullLoadDone();

        // The first paint spills its rows to disk and trims them from memory.
        var layout = await svc.ComputeLayoutAsync(ctx, Q, 50);
        AssertEveryRowReadable(layout);
        Assert.True(svc.GetCacheStateForTesting(ctx)!.SpilledRows > 0, "the first paint should have spilled its rows");

        // Another writer resets the store, and a headless job for this tab is queued, so this
        // tab's spill stands aside and the first rows exist only on disk.
        svc.DropMetaStoreForTesting(ctx);
        svc.EnqueueInactiveTabCaching(ctx, Q);

        var extended = await svc.ExtendLayoutAsync(ctx, layout, additionalRows: 100);

        Assert.True(extended.Layout.RowCount > layout.Layout.RowCount);
        AssertEveryRowReadable(extended);
        await svc.CancelInactiveTabCachingAsync(ctx).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact(Timeout = 60_000)]
    public async Task A_compute_whose_store_is_dropped_before_the_swap_still_reads_every_row()
    {
        var repo = TestRepositoryBuilder.FromTemplate("linear-300", b => b.LinearHistory(Commits));
        _repos.Add(repo);
        await _host.Settings.UpdateAsync(s => s with { GraphMetadataFromDisk = true });
        var svc = new GraphLayoutService(
            _host.Settings, _host.Locator, _host.Provider.GetRequiredService<IGitCliService>(), new QueuedOnlyGate());
        await using var ctx = _host.Open(repo.Path);
        ctx.MarkFirstGraphPaintDone();
        ctx.MarkFirstFullLoadDone();

        var first = await svc.ComputeLayoutAsync(ctx, Q, 50);
        Assert.True(svc.GetCacheStateForTesting(ctx)!.SpilledRows > 0, "the first paint should have spilled its rows");

        // Between the compute's read and its swap, another writer drops the store while a headless
        // job for this tab keeps the spill from writing: only the rows the layout was built from
        // can fill its store.
        svc.EnqueueInactiveTabCaching(ctx, Q);
        svc.BeforeComputeSpillSwapForTesting = c => svc.DropMetaStoreForTesting(c);

        var layout = await svc.ComputeLayoutAsync(ctx, Q, 120);
        svc.BeforeComputeSpillSwapForTesting = null;

        Assert.True(layout.Layout.RowCount > first.Layout.RowCount);
        AssertEveryRowReadable(layout);
        await svc.CancelInactiveTabCachingAsync(ctx).WaitAsync(TimeSpan.FromSeconds(10));
    }
}
