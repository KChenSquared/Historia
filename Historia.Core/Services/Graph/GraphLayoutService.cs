namespace Historia.Services.Graph;

/// <inheritdoc cref="IGraphLayoutService"/>
public sealed partial class GraphLayoutService : IGraphLayoutService
{
    private const int WalkOverscan = 2_000;

    /// <summary>Rows per chunk of the background full-history walk. Each chunk *resumes*
    /// the primed <c>git log</c> walk (cheap — no respawn) while no ref file has changed
    /// and otherwise after one low-priority gate turn, so this bounds how long a
    /// foreground extend can wait behind the spill to roughly one chunk's pull.</summary>
    private const int SpillWalkChunkRows = 25_000;

    /// <summary>Rows per batch of the disk-spill write, both for the active tab's background
    /// spill and the headless per-tab pipeline. See <see cref="TestSpillBatchRowsOverride"/>.</summary>
    private const int DefaultSpillBatchRows = 25_000;

    /// <summary>Test seam: when &gt; 0, overrides <see cref="DefaultSpillBatchRows"/>
    /// for both the active-tab background spill and the headless spool — so a fixture repo with
    /// only a few hundred commits can still exercise multi-batch write races that would otherwise
    /// need a 25,000-row history to trigger. Left at 0 (production default) outside tests; a test
    /// that sets it must reset it to 0 when done, since it's process-wide state.</summary>
    private static readonly AsyncLocal<int> _testSpillBatchRowsOverride = new();
    internal static int TestSpillBatchRowsOverride
    {
        get => _testSpillBatchRowsOverride.Value;
        set => _testSpillBatchRowsOverride.Value = value;
    }

    /// <summary>Test seam: invoked once per streamed batch during
    /// <see cref="RunHeadlessReorderAsync"/> with that batch's own row count (never a running
    /// total) — lets a test assert resident memory during a reorder never exceeds one batch. No-op
    /// (left null) outside tests.</summary>
    private static readonly AsyncLocal<Action<int>?> _testReorderBatchObserved = new();
    internal static Action<int>? TestReorderBatchObserved
    {
        get => _testReorderBatchObserved.Value;
        set => _testReorderBatchObserved.Value = value;
    }

    /// <summary>Test seams: override <see cref="GraphMetaSplice.MinRowsToConsider"/>
    /// / <see cref="GraphMetaSplice.MaxOldParentRow"/> for <see cref="TryHeadlessSpliceAsync"/> —
    /// a real 200,000-row history isn't practical to build in a fixture test, so a test lowers
    /// these to drive the live splice trigger at small scale. <c>null</c> (production default)
    /// outside tests; a test that sets either must reset it to <c>null</c> when done, since both
    /// are process-wide state.</summary>
    private static readonly AsyncLocal<int?> _testSpliceMinRowsOverride = new();
    internal static int? TestSpliceMinRowsOverride
    {
        get => _testSpliceMinRowsOverride.Value;
        set => _testSpliceMinRowsOverride.Value = value;
    }
    private static readonly AsyncLocal<int?> _testSpliceMaxOldParentRowOverride = new();
    internal static int? TestSpliceMaxOldParentRowOverride
    {
        get => _testSpliceMaxOldParentRowOverride.Value;
        set => _testSpliceMaxOldParentRowOverride.Value = value;
    }

    /// <summary>Test seam: substitutes for the header's real <c>LastFullWalkMs</c>
    /// (guard 4's baseline) in <see cref="TryHeadlessSpliceAsync"/>. A tiny fixture repo's own
    /// walk-from-row-0 time is itself only milliseconds, so the 25%-of-it budget guard 4 computes
    /// from it is too tight to reliably clear real process-spawn variance on a test machine — this
    /// lets a wiring test supply a realistic (large) baseline instead. <c>null</c> outside tests.</summary>
    private static readonly AsyncLocal<TimeSpan?> _testSpliceFullWalkElapsedOverride = new();
    internal static TimeSpan? TestSpliceFullWalkElapsedOverride
    {
        get => _testSpliceFullWalkElapsedOverride.Value;
        set => _testSpliceFullWalkElapsedOverride.Value = value;
    }

    /// <summary>Test seam: invoked with <c>(addedRecords, removedRecords)</c> right
    /// after a splice actually commits — since a spliced header looks identical to a reorder's
    /// (both produce <c>OrderVersion &gt; 0</c> with the right row/record counts), a test needs
    /// this to tell "the splice path ran" apart from "it fell back to the ordinary reorder". Null
    /// outside tests.</summary>
    private static readonly AsyncLocal<Action<int, int>?> _testSpliceCommitted = new();
    internal static Action<int, int>? TestSpliceCommitted
    {
        get => _testSpliceCommitted.Value;
        set => _testSpliceCommitted.Value = value;
    }

    /// <summary>Test seam: invoked as a compute or extend reaches
    /// <see cref="MaybeStartBackgroundSpill"/>, so a test can tear the cache down at exactly that
    /// point. Null outside tests.</summary>
    private static readonly AsyncLocal<Action?> _testBeforeBackgroundSpillStart = new();
    internal static Action? TestBeforeBackgroundSpillStart
    {
        get => _testBeforeBackgroundSpillStart.Value;
        set => _testBeforeBackgroundSpillStart.Value = value;
    }

    /// <summary>Test seam: primes walk every tip from the start, as if no prime were eligible
    /// for <see cref="TryPrefixPrime"/> — the A side of an A/B comparison. Flow-local.</summary>
    private static readonly AsyncLocal<bool> _prefixWalkDisabledForTesting = new();
    internal static bool PrefixWalkDisabledForTesting
    {
        get => _prefixWalkDisabledForTesting.Value;
        set => _prefixWalkDisabledForTesting.Value = value;
    }

    /// <summary>Test seam: told how each eligible prime's prefix walk went. Null outside tests.</summary>
    private static readonly AsyncLocal<Action<PrefixWalkOutcome>?> _testPrefixWalkObserved = new();
    internal static Action<PrefixWalkOutcome>? TestPrefixWalkObserved
    {
        get => _testPrefixWalkObserved.Value;
        set => _testPrefixWalkObserved.Value = value;
    }

    /// <summary>Test seam: rewrites a proven prefix's rows before they reach the cache, so a test
    /// can plant a row the full walk disagrees with. Null outside tests.</summary>
    private static readonly AsyncLocal<Func<List<RawCommit>, List<RawCommit>>?> _testRewriteProvenPrefix = new();
    internal static Func<List<RawCommit>, List<RawCommit>>? TestRewriteProvenPrefix
    {
        get => _testRewriteProvenPrefix.Value;
        set => _testRewriteProvenPrefix.Value = value;
    }

    /// <summary>What <see cref="TryPrefixPrime"/> did: how many of the tips the accepted (or last
    /// tried) prefix walked, whether the proof held, the rows it kept, and why it fell back when
    /// it did.</summary>
    internal readonly record struct PrefixWalkOutcome(int RecentTips, int TotalTips, bool Proven, int Rows, string? FallbackReason);

    /// <summary>Tips whose corrected commit date is within this of the newest go into the prefix
    /// walk.</summary>
    private static readonly long PrefixRecentWindowSeconds = (long)TimeSpan.FromDays(30).TotalSeconds;

    /// <summary>Test seam: how many full ref scans (fingerprint + tip resolution) have run per
    /// repository path. A scan costs seconds on a repo with tens of thousands of refs, so tests
    /// assert on the delta across a call to prove a satisfied or resumed walk step skipped it.
    /// Keyed by <see cref="RepositoryContext.RepositoryPath"/> so parallel test classes on other
    /// fixtures never disturb the count.</summary>
    private static readonly ConcurrentDictionary<string, int> _refScanCounts = new(StringComparer.OrdinalIgnoreCase);

    internal static int RefScanCountForTesting(string repositoryPath) =>
        _refScanCounts.TryGetValue(repositoryPath, out var n) ? n : 0;

    private static void CountRefScan(string repositoryPath) =>
        _refScanCounts.AddOrUpdate(repositoryPath, 1, (_, n) => n + 1);

    /// <summary>Minimum row-count growth between debounced <see cref="GraphWalkCache.Save"/>
    /// calls for the same cache (see <see cref="RepoCache.WalkCacheSavedRows"/>).</summary>
    private const int WalkCacheSaveStride = 5_000;

    private static readonly ConditionalWeakTable<RepositoryContext, GraphPrepareGate> _gates = new();

    internal static GraphPrepareGate GetGateFor(RepositoryContext context) =>
        _gates.GetValue(context, c => new GraphPrepareGate(c.DisplayName));

    private readonly ISettingsService _settings;
    private readonly IGitExecutableLocator _locator;
    private readonly GraphBackgroundWriter? _backgroundWriter;

    /// <summary>Test seam: the commit-graph and inactive-tab writer; null for the constructors
    /// without a CLI.</summary>
    internal GraphBackgroundWriter? BackgroundWriterForTesting => _backgroundWriter;

    /// <summary>Runs between a compute's read of its rows and its spill-and-swap, where another
    /// writer can drop the store; null outside tests.</summary>
    internal Action<RepositoryContext>? BeforeComputeSpillSwapForTesting { get; set; }

    /// <summary>Stored (not just forwarded to <see cref="GraphBackgroundWriter"/>)
    /// so <see cref="TryHeadlessSpliceAsync"/> can run its own <c>git rev-list --stdin</c> delta
    /// query directly.</summary>
    private readonly IGitCliService _cli;

    /// <summary>Null in every ctor except the 4-arg DI one below — callers that don't pass a gate
    /// (tests) run un-gated, as if the gate were always open.</summary>
    private readonly IBackgroundWorkGate? _gate;

    /// <summary>page per-commit metadata from a random-access file instead of keeping
    /// it resident. Read once — the setting takes effect on the next launch.</summary>
    private readonly bool _metaFromDisk;

    /// <summary>Every graph query is walked by <c>git log</c> (<see cref="GitLogStream"/>) through
    /// <paramref name="locator"/>. With git.exe missing the graph is empty rather than walked
    /// some other way (see <see cref="PrimeCliWalkAsync"/>); the startup notice tells the user
    /// why.</summary>
    public GraphLayoutService(ISettingsService settings, IGitExecutableLocator locator)
        : this(settings, locator, new GraphWalkCache())
    {
    }

    /// <summary>Uses <paramref name="walkCache"/> for the walk cache — lets a test give its read
    /// entries a lifetime that outlasts a slow machine.</summary>
    internal GraphLayoutService(ISettingsService settings, IGitExecutableLocator locator, GraphWalkCache walkCache)
    {
        _walkCache = walkCache;
        _settings = settings;
        _locator = locator;
        _cli = new GitCliService(locator);
        // Disk-backed metadata pages from the graph cache folder.
        _metaFromDisk = settings.Current.GraphMetadataFromDisk;
    }

    /// <summary>Additionally wires up
    /// <see cref="GraphBackgroundWriter"/>, scheduled once a repo's background history spill
    /// reaches completion. The 2-arg ctor above runs with no commit-graph
    /// maintenance — used by tests that don't care about it.</summary>
    public GraphLayoutService(ISettingsService settings, IGitExecutableLocator locator, IGitCliService cli)
        : this(settings, locator)
    {
        _cli = cli;
        _backgroundWriter = new GraphBackgroundWriter(cli);
    }

    /// <summary>DI ctor: additionally routes every
    /// background writer through <see cref="IBackgroundWorkGate"/> — no commit-graph write and no
    /// graph disk-cache write starts, for any tab, until the focused tab is done loading.</summary>
    public GraphLayoutService(ISettingsService settings, IGitExecutableLocator locator, IGitCliService cli, IBackgroundWorkGate gate)
        : this(settings, locator, cli)
    {
        _gate = gate;
        _backgroundWriter = new GraphBackgroundWriter(cli, gate);
    }

    /// <summary>Awaits the gate if one was supplied; a no-op ("always open") for the ctors above
    /// that never received one.</summary>
    private Task WaitForGateAsync(CancellationToken ct) =>
        _gate?.WaitUntilOpenAsync(ct) ?? Task.CompletedTask;

    private int _diskCacheSwept;

    /// <inheritdoc/>
    public void SweepDiskCache(IReadOnlyCollection<string> openRepositoryPaths)
    {
        if (Interlocked.Exchange(ref _diskCacheSwept, 1) != 0)
            return;
        string[] open = [.. openRepositoryPaths];
        var metaFromDisk = _metaFromDisk;
        _ = Task.Run(async () =>
        {
            await WaitForGateAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                // A tab opened while this waited for the gate has a cache by the time the gate
                // opens, so its store is kept too.
                var keep = new HashSet<string>(open, StringComparer.Ordinal);
                lock (_sync)
                {
                    foreach (var (context, _) in _caches)
                        keep.Add(context.RepositoryPath);
                }
                var swept = GraphCacheJanitor.Sweep(keep, metaFromDisk, DateTime.UtcNow);
                Diagnostics.PerfLog.Mark(
                    $"graph cache sweep: {swept.StoresEvicted} stores evicted, {swept.FilesDeleted} files, {swept.BytesFreed / 1_000_000.0:0.0}MB freed");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Diagnostics.PerfLog.Mark($"graph cache sweep failed: {ex.Message}");
            }
        });
    }

    private readonly DagLayoutEngine _engine = new();
    private readonly GraphWalkCache _walkCache;
    private readonly ConditionalWeakTable<RepositoryContext, RepoCache> _caches = [];
    // The walk each layout's rows came from. Extend shares State in place, so one entry covers a
    // layout and every extension of it. A layout whose walk has since been reset (a RefsChanged
    // re-walk) must never be extended from the new walk — its row N is a different commit there.
    private readonly ConditionalWeakTable<GraphLayoutState, RepoCache> _layoutOwners = [];
    // Keyed by repository path, not context: survives tab close/reopen and context re-creation,
    // and decorations are a function of the repo's refs, not the context object.
    // Least-recently-used eviction: every read and write stamps the entry from _decoClock, and a
    // full map drops the entry with the lowest stamp. Both are guarded by _sync.
    private readonly Dictionary<string, DecoCache> _decoByPath = new(StringComparer.OrdinalIgnoreCase);
    private long _decoClock;
    internal const int DecoCacheCap = 24;
    private readonly object _sync = new();

    public async Task<GraphLayoutResult> ComputeLayoutAsync(
        RepositoryContext context, GraphQuery query, int maxRows = 10_000, CancellationToken ct = default)
    {
        Diagnostics.PerfLog.Mark($"ComputeLayout enter (maxRows={maxRows})");
        var cache = GetOrResetCache(context, query, force: false);
        // A superseded walk can't grow — its tips moved — so a compute always starts a fresh one.
        if (cache.WalkSuperseded)
            cache = GetOrResetCache(context, query, force: true);
        // Refs that can't be read right now are no evidence the painted rows are stale — keep the
        // cache; EnsureWalkedAsync records the failure if it needs refs to go further.
        if (TotalWalked(cache) > 0 && cache.Fingerprint != 0
            && await TryGetRefStateAsync(context, query, ct).ConfigureAwait(false) is { } state
            && state.Fingerprint != cache.Fingerprint)
            cache = GetOrResetCache(context, query, force: true);
        await EnsureWalkedAsync(context, query, cache, maxRows + WalkOverscan, ct).ConfigureAwait(false);
        Diagnostics.PerfLog.Mark($"ComputeLayout walked ({TotalWalked(cache)} commits cached)");

        var spill = SpillEnabled(query);

        // cache.Commits doesn't hold the whole walked history once rows are
        // confirmed spilled (see TrimConfirmedSpilled) — ReadWindow stitches the on-disk store
        // and the resident pending buffer back into one absolute-row-indexed list.
        // A short disk read (a store disposed mid-read, an IOException, a
        // concurrent from-row-0 re-spill) must never feed a misaligned window into the engine —
        // reset the cache (force: true) and re-walk once; if the retry is itself short (a fresh
        // cache has no disk store yet to fail, so this should not recur), proceed with whatever
        // came back rather than loop.
        var read = ReadWindow(cache, 0, maxRows + WalkOverscan);
        if (!read.Complete)
        {
            cache = GetOrResetCache(context, query, force: true);
            await EnsureWalkedAsync(context, query, cache, maxRows + WalkOverscan, ct).ConfigureAwait(false);
            read = ReadWindow(cache, 0, maxRows + WalkOverscan);
        }
        var input = read.Rows;

        // The trunk pre-pass's ancestry check needs no repo handle: DagLayoutEngine.SeedTipPriority
        // answers it with an exact in-window walk over the already-fetched commit prefix
        // (isAncestor: null below), so Compute runs fully in memory.
        GraphLayoutResult result;
        using (Diagnostics.PerfLog.Scope("engine.Compute"))
            result = _engine.Compute(input, cache.Decorations, maxRows, query.MaxLanes, ct, retainCommits: !spill);

        result = result with { Fingerprint = cache.Fingerprint };
        _layoutOwners.AddOrUpdate(result.State, cache);

        if (!spill)
        {
            _backgroundWriter?.QueueCommitGraphCheck(context);
            return result;
        }
        // The rows the layout was just built from go along, so a store lost to another writer
        // after the read above still leaves a layout whose commits can all be read.
        BeforeComputeSpillSwapForTesting?.Invoke(context);
        var swapped = SpillAndSwap(context, cache, query.IncludeRemoteBranches, result, input);
        if (cache.Exhausted && cache.MetaComplete)
            await RetireLiveWalkAsync(cache).ConfigureAwait(false);
        MaybeStartBackgroundSpill(context, cache, query);
        // Queued only: the check waits for the background-work gate, so it never competes with
        // the first paint this layout is for.
        _backgroundWriter?.QueueCommitGraphCheck(context);
        return swapped with { Fingerprint = cache.Fingerprint };
    }

    /// <inheritdoc/>
    public GraphLayoutResult? TryOptimisticSnapshot(RepositoryContext context, GraphQuery query, int maxRows)
    {
        // Only the very first paint for this context can benefit — once an in-memory walk
        // exists (this session's own earlier walk, or the real ComputeLayoutAsync already
        // finished), it is already at least as fresh as a stale on-disk snapshot.
        lock (_sync)
            if (_caches.TryGetValue(context, out var existing) && TotalWalked(existing) > 0)
                return null;

        // try the metadata store first. Unlike the .gz walk cache below, it is
        // written incrementally to the FULL history by the background spill, isn't bounded by
        // whatever a single foreground walk reached, and carries real parent SHAs — enough to lay out a genuine DAG frame, not just a row list.
        // Stale-tolerant like TryLoadStale: any fingerprint is fine, this frame is always
        // replaced by the verified walk a moment later. Ref badges are not in this store, so the
        // frame paints commits/lanes with no decorations for that one moment.
        if (GraphWalkCache.Supports(query))
        {
            var probe = GraphMetaStore.ProbeExisting(context.RepositoryPath, query.IncludeRemoteBranches);
            if (probe is { Ok: true, RowCount: > 0 })
            {
                DiskCommitStore? store = null;
                try
                {
                    // Open through the header's record count and order version: a headless reorder
                    // appends new records and writes an order file, and an identity-order open
                    // would put those records last and lose their edge to the old tip.
                    store = DiskCommitStore.Open(context.RepositoryPath, probe.RowCount, probe.RecordCount, probe.OrderVersion);
                    var take = Math.Min(maxRows, store.Count);
                    if (take > 0)
                    {
                        var commits = new List<RawCommit>(take);
                        for (var i = 0; i < take; i++)
                            commits.Add(store.ReadRaw(i));
                        Diagnostics.PerfLog.Mark($"optimistic snapshot HIT (meta): {commits.Count} commits (stale, unverified)");
                        return _engine.Compute(commits, EmptyDecorations, maxRows, query.MaxLanes, CancellationToken.None, retainCommits: true);
                    }
                }
                catch { /* fall through to the .gz path — the meta store is an optimisation */ }
                finally { store?.Dispose(); }
            }
        }

        // The .gz walk cache is retired once disk-backed metadata is on (its save is
        // skipped in EnsureWalkedAsync below) — no point reading a file nothing writes in that mode.
        if (_metaFromDisk)
            return null;

        var loaded = _walkCache.TryLoadStale(context.RepositoryPath, query, metadataOnDisk: false);
        if (loaded is null)
            return null;

        Diagnostics.PerfLog.Mark($"optimistic snapshot HIT: {loaded.Commits.Count} commits (stale, unverified)");
        return _engine.Compute(loaded.Commits, loaded.Decorations, maxRows, query.MaxLanes, CancellationToken.None, retainCommits: true);
    }

    private static readonly Dictionary<GitObjectId, IReadOnlyList<GraphDecorationInput>> EmptyDecorations = [];

    public async Task<GraphLayoutResult> ExtendLayoutAsync(
        RepositoryContext context, GraphLayoutResult existing, int additionalRows, CancellationToken ct = default,
        bool background = false)
    {
        RepoCache? cache;
        lock (_sync)
            _caches.TryGetValue(context, out cache);
        if (cache is null)
            return existing;

        // `existing` was laid out from an earlier walk (a RefsChanged re-walk reset the cache
        // while this layout was still on screen): the current walk's rows don't line up with its
        // rows, so splicing them on would duplicate commits and SpillAndSwap would shift every
        // row's metadata. Its replacement is already being computed — leave it as it is.
        if (!_layoutOwners.TryGetValue(existing.State, out var owner) || !ReferenceEquals(owner, cache))
            return existing;

        var want = existing.State.Rows.Count + additionalRows + WalkOverscan;
        await EnsureWalkedAsync(context, cache.Query, cache, want, ct, background).ConfigureAwait(false);

        // The full walk disagreed with a row of the proven prefix this layout was built on: no row
        // of it can be trusted. Hand back a layout of the full walk instead; its caller replaces
        // the one it extended.
        if (cache.PrefixRejected)
            return await ComputeLayoutAsync(context, cache.Query, existing.State.Rows.Count + additionalRows, ct).ConfigureAwait(false);

        // Extend mutates existing.State in place, in chunks: run it to completion (a handful of
        // ms for <=5k rows) rather than risk a cancellation leaving the snapshot behind the
        // shared state. Read the consumed-row count under lock(existing.State), then
        // RELEASE it before the (potentially disk-IO-bound) ReadWindow call — holding the lock
        // across disk IO blocks the render thread's own lock(existing.State) in DeriveWindow for
        // the duration of a full disk read. The first chunk proceeds only if
        // State.Rows.Count is STILL `consumed`: a concurrent ExtendLayoutAsync on this layout
        // (e.g. the initial compute's phase-2 extend racing a reveal-driven one) may have advanced
        // it while ReadWindow ran off-lock, and feeding the engine a slice read against a
        // stale `consumed` would re-place commits it already consumed — duplicate rows and a
        // corrupted RowByCommitId. The per-context extend pump is the only extender, so a mismatch
        // here means exactly that race, and returning `existing` unchanged lets the pump retry.
        int consumed;
        lock (existing.State)
            consumed = existing.State.Rows.Count;

        if (TotalWalked(cache) <= consumed)
            return existing;

        // Only what this extend consumes (+ overscan) — the background spill can have walked
        // (and spilled) far past this, and reading all of it here would be pointless.
        // ReadWindow reads confirmed-spilled rows from disk and the rest from the
        // resident pending buffer, since cache.Commits doesn't hold the whole history.
        var read = ReadWindow(cache, consumed, additionalRows + WalkOverscan);
        if (!read.Complete)
            return existing; // A short disk read — never splice; the pump retries

        if (ExtendInChunks(existing, read.Rows, cache.Decorations, consumed, additionalRows) is not { } result)
            return existing; // Someone else extended this layout meanwhile

        if (!SpillEnabled(cache.Query))
            return result with { Fingerprint = cache.Fingerprint };
        var swapped = SpillAndSwap(context, cache, cache.IncludeRemotes, result);

        // The earlier rows' commits are no longer in hand and the cache cannot serve them (another
        // writer reset its store): never hand back a layout longer than its commit store. Build a
        // fresh layout of the full walk; its caller replaces the one it extended.
        if (swapped.Layout.Commits.Count < swapped.Layout.RowCount)
            return await ComputeLayoutAsync(context, cache.Query, swapped.Layout.RowCount, ct).ConfigureAwait(false);

        if (cache.Exhausted && cache.MetaComplete)
            await RetireLiveWalkAsync(cache).ConfigureAwait(false);
        MaybeStartBackgroundSpill(context, cache, cache.Query); // resume if it stalled/hadn't started
        return swapped with { Fingerprint = cache.Fingerprint };
    }

    /// <summary>Rows placed per hold of a layout state's lock. The render thread takes the same lock
    /// to derive each frame's lines, so no hold may last longer than the time these rows take.</summary>
    internal const int ExtendChunkRows = 1_000;

    /// <summary>Most spin turns an extend takes, between two chunks, to let a blocked reader in.</summary>
    private const int MaxYieldSpins = 32;

    /// <summary>
    /// Places up to <paramref name="additionalRows"/> of <paramref name="next"/> (whose first
    /// entry is row <paramref name="consumed"/>) into <paramref name="existing"/>'s state, taking
    /// and releasing <c>lock (state)</c> once per <paramref name="chunkRows"/> rows, and publishes
    /// the snapshot inside the last hold. A chunk leaves the state consistent (the engine places
    /// each commit completely), and a snapshot taken between chunks is bounded by its own row and
    /// edge counts, so a render between two chunks sees a layout that was valid before the extend.
    /// Returns null, having placed nothing, when the state has already moved past
    /// <paramref name="consumed"/>. <paramref name="chunkExtended"/>, when given, is called with the
    /// number of rows one hold added, after that hold's lock is released.
    /// </summary>
    internal static GraphLayoutResult? ExtendInChunks(
        GraphLayoutResult existing,
        IReadOnlyList<RawCommit> next,
        IReadOnlyDictionary<GitObjectId, IReadOnlyList<GraphDecorationInput>>? decorations,
        int consumed,
        int additionalRows,
        int chunkRows = ExtendChunkRows,
        Action<int>? chunkExtended = null)
    {
        var state = existing.State;
        var take = Math.Min(additionalRows, next.Count);
        var complete = next.Count == 0;
        var done = 0;
        while (true)
        {
            int added;
            GraphLayoutResult? finished = null;
            lock (state)
            {
                if (state.Rows.Count != consumed + done)
                {
                    if (done == 0)
                        return null;
                    // another extender advanced the state mid-way; publish what it holds
                    return DagLayoutEngine.Snapshot(state, complete);
                }
                var end = Math.Min(done + chunkRows, take);
                DagLayoutEngine.ExtendInPlace(state, next, done, decorations, consumed + end);
                added = end - done;
                done = end;
                if (done >= take)
                    finished = DagLayoutEngine.Snapshot(state, complete);
            }
            chunkExtended?.Invoke(added);
            if (finished is not null)
                return finished;
            YieldToWaitingReaders(state);
        }
    }

    /// <summary>
    /// Trap: the monitor is not fair. Taking the lock straight back would let this thread win it
    /// again before a renderer queued on it has woken, leaving that renderer behind every remaining
    /// chunk. While a reader is registered in <see cref="GraphLayoutState.LockWaiters"/>, spin
    /// (yielding the processor, never sleeping) so it can run; the count is the state's own, so
    /// contention on any other lock in the process does not slow an extend, and the bound keeps a
    /// reader that is slow to wake from stalling it.
    /// </summary>
    private static void YieldToWaitingReaders(GraphLayoutState state)
    {
        if (Volatile.Read(ref state.LockWaiters) <= 0)
            return;
        Interlocked.Increment(ref state.ExtendYields);
        var spin = new SpinWait();
        for (var i = 0; i < MaxYieldSpins && Volatile.Read(ref state.LockWaiters) > 0; i++)
            spin.SpinOnce(sleep1Threshold: -1);
    }

    public async Task<GraphLayoutResult> RecomputeAsync(
        RepositoryContext context, GraphQuery query, GraphLayoutResult previous,
        InvalidationReason reason, int maxRows = 10_000, CancellationToken ct = default)
    {
        if (reason == InvalidationReason.RefsChanged && previous.Fingerprint != 0)
        {
            // Unreadable refs: keep what is painted; the next RefsChanged tries again.
            if (await TryGetRefStateAsync(context, query, ct).ConfigureAwait(false) is not { } state
                || state.Fingerprint == previous.Fingerprint)
                return previous;
        }

        // Every invalidation reason recomputes the whole window: lane assignment is a
        // left-to-right dependency chain, so a change at row k can alter every later row.
        DropCache(context);
        return await ComputeLayoutAsync(context, query, maxRows, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public void Forget(RepositoryContext context)
    {
        DropCache(context);
        // A closed tab is never hibernated, so without this its walk read-cache entry would stay
        // resident for the rest of the session. A recompute keeps the entry instead: the next
        // walk of the same repository reads it again.
        _walkCache.Evict(context.RepositoryPath);
    }

    /// <summary>Tears down this context's in-memory cache (walk, store, token source) without
    /// touching the shared .gz read cache, which a recompute of the same repository reuses.</summary>
    private void DropCache(RepositoryContext context)
    {
        RepoCache? cache;
        lock (_sync)
        {
            _caches.TryGetValue(context, out cache);
            _caches.Remove(context);
        }
        if (cache is not null)
            TearDown(cache);
    }

    /// <summary>Cancels a cache that is no longer registered and releases what it holds: its
    /// token source, its on-disk store, and its live walk once no pull holds <c>WalkLock</c>.
    /// Never called under a lock — cancelling runs the callbacks registered on the token.</summary>
    private static void TearDown(RepoCache cache)
    {
        try { cache.Cts.Cancel(); } catch (ObjectDisposedException) { }
        cache.Cts.Dispose();
        cache.MetaStore?.Dispose();
        cache.DisposeLiveWalkWhenFree();
    }

    /// <summary>What <see cref="GetCacheStateForTesting"/> reports: the counters that must agree with
    /// each other (a foreground cache with a live walk has <c>TotalWalked == LiveWalkPos</c>) and
    /// the identity of the store the cache holds.</summary>
    internal sealed record CacheStateForTesting(
        int TotalWalked, int SpilledRows, int LiveWalkPos, bool HasLiveWalk, long WalkKey,
        bool Exhausted, bool MetaComplete, bool WalkHalted, string? MetaStoreGeneration, int? MetaStoreCount);

    /// <summary>A read-only view of one context's cache for the concurrency harness. Every lock is
    /// tried with a zero timeout, in the documented lock order, and any that is busy makes the
    /// whole read return null — it never blocks a walk, a spill or a teardown and never mutates.
    /// Null too when the context has no cache.</summary>
    internal CacheStateForTesting? GetCacheStateForTesting(RepositoryContext context)
    {
        RepoCache? cache;
        if (!Monitor.TryEnter(_sync, 0))
            return null;
        try { _caches.TryGetValue(context, out cache); }
        finally { Monitor.Exit(_sync); }
        if (cache is null)
            return null;

        if (!cache.WalkLock.Wait(0, CancellationToken.None))
            return null;
        try
        {
            if (!Monitor.TryEnter(cache.SpillSync, 0))
                return null;
            try
            {
                if (!Monitor.TryEnter(cache, 0))
                    return null;
                try
                {
                    var store = cache.MetaStore;
                    return new CacheStateForTesting(
                        TotalWalked: cache.SpilledRows + cache.Commits.Count,
                        SpilledRows: cache.SpilledRows,
                        LiveWalkPos: cache.LiveWalkPos,
                        HasLiveWalk: cache.LiveWalk is not null,
                        WalkKey: cache.WalkKey,
                        Exhausted: cache.Exhausted,
                        MetaComplete: cache.MetaComplete,
                        WalkHalted: cache.WalkHalted,
                        MetaStoreGeneration: store?.Generation,
                        MetaStoreCount: store?.Count);
                }
                finally { Monitor.Exit(cache); }
            }
            finally { Monitor.Exit(cache.SpillSync); }
        }
        finally { cache.WalkLock.Release(); }
    }

    /// <inheritdoc/>
    public async Task Hibernate(RepositoryContext context)
    {
        RepoCache? cache;
        lock (_sync)
        {
            if (!_caches.TryGetValue(context, out cache))
                return;
            _caches.Remove(context);
        }

#pragma warning disable S6966 // synchronous cancel is intended; it keeps the order here
        try { cache.Cts.Cancel(); } catch (ObjectDisposedException) { }
#pragma warning restore S6966

        // Let the background spill observe the cancellation and finish its own turn before
        // this touches LiveWalk — disposing it while a chunk may still be mid-MoveNext is exactly
        // the race DropLiveWalk exists to avoid. A stuck spill falls back
        // to the same drop Forget already uses, rather than hanging tab-switch forever.
        if (cache.BackgroundSpillTask is { } spillTask)
        {
            try { await spillTask.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false); }
            catch { /* timed out or faulted — best effort, DropLiveWalk below is the fallback */ }
        }

        // Trap: tearing the store and writer down without SpillSync let a foreground extend that was
        // already inside SpillRange see them go null mid-call; the resulting NullReferenceException
        // was swallowed and that frame fell back to the in-memory rebuild. Under SpillSync the
        // extend finishes with the store and writer it took first.
        lock (cache.SpillSync)
        {
            cache.MetaStore?.Dispose();
            cache.MetaStore = null;
            cache.MetaWriter = null;
        }

        if (cache.LiveWalk is { } walk)
        {
            try
            {
                // GitLogStream is a separate process — only serialization against a concurrent pull
                // is needed.
                await cache.WalkLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    if (ReferenceEquals(cache.LiveWalk, walk))
                        cache.DisposeLiveWalk();
                }
                finally { cache.WalkLock.Release(); }
            }
            catch { cache.DisposeLiveWalkWhenFree(); } // best effort
        }

        lock (cache)
        {
            cache.Commits.Clear();
            cache.Decorations = [];
        }
        try { cache.Cts.Dispose(); } catch { /* best effort */ }

        // Drop this repo's .gz read-cache entry too — kept resident it would outlive the tab
        // switch for the rest of the session.
        _walkCache.Evict(context.RepositoryPath);
    }

    /// <summary>This repository's cached decorations, if any, marked as just used.</summary>
    internal DecoCache? GetDecoCache(string repoPath)
    {
        lock (_sync)
        {
            if (!_decoByPath.TryGetValue(repoPath, out var deco))
                return null;
            deco.Stamp = ++_decoClock;
            return deco;
        }
    }

    /// <summary>Stores a repository's decorations as the most recently used entry. A new
    /// repository arriving at <see cref="DecoCacheCap"/> entries evicts the least recently used.</summary>
    internal void StoreDecoCache(
        string repoPath, long fingerprint, Dictionary<GitObjectId, IReadOnlyList<GraphDecorationInput>> decorations)
    {
        lock (_sync)
        {
            if (_decoByPath.Count >= DecoCacheCap && !_decoByPath.ContainsKey(repoPath))
            {
                string? oldest = null;
                var oldestStamp = long.MaxValue;
                foreach (var (path, entry) in _decoByPath)
                {
                    if (entry.Stamp < oldestStamp)
                    {
                        oldest = path;
                        oldestStamp = entry.Stamp;
                    }
                }
                _decoByPath.Remove(oldest!);
            }
            _decoByPath[repoPath] = new DecoCache(fingerprint, decorations) { Stamp = ++_decoClock };
        }
    }

    /// <summary>Whether this repository has cached decorations, without marking them used. Tests only.</summary>
    internal bool HasDecoCache(string repoPath)
    {
        lock (_sync)
            return _decoByPath.ContainsKey(repoPath);
    }

    public int ClearPersistentCache()
    {
        lock (_sync)
            _decoByPath.Clear();
        // Any DiskCommitStore still open for a focused tab keeps its file handle; WipeAll may
        // not remove those until the tab closes, but the next open re-walks regardless.
        return _walkCache.WipeAll();
    }

}
