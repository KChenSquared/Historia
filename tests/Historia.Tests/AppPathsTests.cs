namespace Historia.Tests;

/// <summary>the two-location portable resolution, the write probe, the machine
/// directory, and the one-time copy migration from a prior %APPDATA% install.</summary>
[Trait("tier", "unit")]
[Collection("serial")]
public sealed class AppPathsTests : IDisposable
{
    private readonly string _root = TestScratch.NewDirectory("historia-apppaths-");

    public AppPathsTests()
    {
        AppPaths.OverrideForTesting(null); // ensure a clean, non-overridden state
        AppPaths.OverrideProcessForTesting(null);
    }

    [Fact]
    public void Prefers_documents_when_the_probe_succeeds()
    {
        var docs = Path.Combine(_root, "Docs");
        Directory.CreateDirectory(docs);

        var resolved = AppPaths.ResolveFor(() => docs, _ => true);

        Assert.Equal(Path.Combine(docs, "Historia"), resolved);
        Assert.False(AppPaths.PortableResolutionFailed);
    }

    [Fact]
    public void Falls_back_to_configs_beside_the_exe_when_documents_probe_fails()
    {
        var docs = Path.Combine(_root, "Docs");

        var resolved = AppPaths.ResolveFor(
            () => docs,
            dir => dir.EndsWith("configs")); // only the configs\ candidate passes

        Assert.EndsWith("configs", resolved);
        Assert.False(AppPaths.PortableResolutionFailed);
    }

    [Fact]
    public void Reports_and_disables_persistence_when_both_candidates_fail()
    {
        var resolved = AppPaths.ResolveFor(() => Path.Combine(_root, "Docs"), _ => false);

        Assert.True(AppPaths.PortableResolutionFailed);
        Assert.NotNull(resolved);
        Assert.NotEqual("", AppPaths.AttemptedPortablePaths.Documents);
        Assert.NotEqual("", AppPaths.AttemptedPortablePaths.Configs);
    }

    [Fact]
    public void MachineDirectory_is_appdata_historia_and_unaffected_by_the_probe()
    {
        AppPaths.ResolveFor(() => Path.Combine(_root, "Docs"), _ => false); // fail the portable probe

        var expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Historia");
        Assert.Equal(expected, AppPaths.MachineDirectory);
    }

    [Fact]
    public void KeysDirectory_is_under_the_machine_root()
    {
        var expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Historia", "keys");
        Assert.Equal(expected, AppPaths.KeysDirectory);
        Assert.Equal(Path.Combine(AppPaths.MachineDirectory, "keys"), AppPaths.KeysDirectory);

        var dir = Path.Combine(_root, "state");
        AppPaths.OverrideForTesting(dir);
        Assert.Equal(Path.Combine(dir, "keys"), AppPaths.KeysDirectory);
        Assert.Equal(Path.Combine(AppPaths.DataDirectory, "keys"), AppPaths.PortableKeysDirectory);
    }

    [Fact]
    public void OverrideForTesting_wins_even_after_an_earlier_read_cached_a_result()
    {
        _ = AppPaths.DataDirectory; // force a real resolution + cache

        var overrideDir = Path.Combine(_root, "override");
        AppPaths.OverrideForTesting(overrideDir);

        Assert.Equal(overrideDir, AppPaths.DataDirectory);
        Assert.Equal(overrideDir, AppPaths.MachineDirectory);
    }

    [Fact]
    public void WipeAllLocalData_clears_both_state_roots_but_keeps_the_folders()
    {
        var dir = Path.Combine(_root, "state");
        Directory.CreateDirectory(dir);
        AppPaths.OverrideForTesting(dir); // DataDirectory == MachineDirectory == dir

        AppPaths.EnsureCreated();
        File.WriteAllText(AppPaths.SettingsFile, "{}");
        File.WriteAllText(Path.Combine(AppPaths.LogsDirectory, "perf.log"), "x");
        File.WriteAllText(Path.Combine(AppPaths.CacheDirectory, "graph-abc.json.gz"), "x");
        Directory.CreateDirectory(AppPaths.ThemesDirectory);
        File.WriteAllText(AppPaths.CustomThemeFile("mine"), "{}");

        var removed = AppPaths.WipeAllLocalData();

        Assert.True(removed >= 4);
        Assert.True(Directory.Exists(dir), "the root folder itself is kept");
        Assert.Empty(Directory.GetFileSystemEntries(dir));
    }

    [Fact]
    public async Task Override_is_isolated_between_concurrent_flows()
    {
        using var barrier = new Barrier(2);
        string? flow1Observed = null;
        string? flow2Observed = null;

        var t1 = Task.Run(() =>
        {
            var dir1 = Path.Combine(_root, "flow1");
            AppPaths.OverrideForTesting(dir1);
            barrier.SignalAndWait();
            flow1Observed = AppPaths.DataDirectory;
            Assert.Equal(dir1, AppPaths.MachineDirectory);
        });

        var t2 = Task.Run(() =>
        {
            var dir2 = Path.Combine(_root, "flow2");
            AppPaths.OverrideForTesting(dir2);
            barrier.SignalAndWait();
            flow2Observed = AppPaths.DataDirectory;
            Assert.Equal(dir2, AppPaths.MachineDirectory);
        });

        await Task.WhenAll(t1, t2);

        Assert.Equal(Path.Combine(_root, "flow1"), flow1Observed);
        Assert.Equal(Path.Combine(_root, "flow2"), flow2Observed);
        Assert.NotEqual(flow1Observed, flow2Observed);
    }

    [Fact]
    public async Task Override_survives_into_async_disposal()
    {
        var overrideDir = Path.Combine(_root, "async-disposal");
        string? disposedObserved = null;

        var holder = new AsyncDisposableStateHolder(dir => disposedObserved = dir);
        await using (holder)
        {
            AppPaths.OverrideForTesting(overrideDir);
            Assert.Equal(overrideDir, AppPaths.DataDirectory);
        }

        Assert.Equal(overrideDir, disposedObserved);
    }

    private sealed class AsyncDisposableStateHolder(Action<string?> onDispose) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            onDispose(AppPaths.DataDirectory);
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public void ProcessOverride_RedirectsBothRoots_WhenNoFlowOverride()
    {
        var dir = Path.Combine(_root, "process-override");
        Directory.CreateDirectory(dir);
        try
        {
            AppPaths.OverrideProcessForTesting(dir);
            Assert.Equal(dir, AppPaths.DataDirectory);
            Assert.Equal(dir, AppPaths.MachineDirectory);
        }
        finally
        {
            AppPaths.OverrideProcessForTesting(null);
            AppPaths.OverrideForTesting(null);
        }
    }

    [Fact]
    public void FlowOverride_WinsOverProcessOverride()
    {
        var procDir = Path.Combine(_root, "proc-override");
        var flowDir = Path.Combine(_root, "flow-override");
        Directory.CreateDirectory(procDir);
        Directory.CreateDirectory(flowDir);
        try
        {
            AppPaths.OverrideProcessForTesting(procDir);
            AppPaths.OverrideForTesting(flowDir);

            Assert.Equal(flowDir, AppPaths.DataDirectory);
            Assert.Equal(flowDir, AppPaths.MachineDirectory);
        }
        finally
        {
            AppPaths.OverrideProcessForTesting(null);
            AppPaths.OverrideForTesting(null);
        }
    }

    public void Dispose()
    {
        // Hand the rest of the run back its isolated state directory.
        AppPaths.OverrideProcessForTesting(TestStateIsolation.StateDirectory);
        AppPaths.OverrideForTesting(null);
        TestScratch.Delete(_root);
    }
}
