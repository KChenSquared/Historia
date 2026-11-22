namespace Historia.Tests;

/// <summary>
/// The list of git writes that are running: a write shows up as long-running only after the
/// threshold, leaves the list when its call ends, and ending one kills its whole process tree.
/// Serial: ending a write goes through the process-wide kill queue, which another suite holds
/// busy with a hook of its own.
/// </summary>
[Trait("tier", "git")]
[Collection("serial")]
public sealed class RunningGitWritesTests
{
    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void Track_lists_a_process_only_after_the_threshold()
    {
        var time = new ManualTime();
        var running = new RunningGitWrites(time);
        using var self = Process.GetCurrentProcess();
        using var tracked = running.Track("git push origin main", self);

        Assert.Empty(running.RunningLongerThan(RunningGitWrites.LongWrite));

        time.Now += RunningGitWrites.LongWrite - TimeSpan.FromSeconds(1);
        Assert.Empty(running.RunningLongerThan(RunningGitWrites.LongWrite));

        time.Now += TimeSpan.FromSeconds(1);
        var write = Assert.Single(running.RunningLongerThan(RunningGitWrites.LongWrite));
        Assert.Equal("git push origin main", write.Description);
        Assert.Equal(RunningGitWrites.LongWrite, write.Elapsed);
    }

    [Fact]
    public void The_long_write_threshold_is_thirty_seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), RunningGitWrites.LongWrite);
    }

    [Fact]
    public void Dispose_removes_it()
    {
        var running = new RunningGitWrites(new ManualTime());
        using var self = Process.GetCurrentProcess();
        var tracked = running.Track("git commit", self);
        Assert.Single(running.RunningLongerThan(TimeSpan.Zero));

        tracked.Dispose();
        tracked.Dispose();

        Assert.Empty(running.RunningLongerThan(TimeSpan.Zero));
    }

    [Fact]
    public async Task Ending_a_write_that_is_no_longer_tracked_is_not_an_error()
    {
        var running = new RunningGitWrites(new ManualTime());
        using var self = Process.GetCurrentProcess();
        var tracked = running.Track("git commit", self);
        var snapshot = running.RunningLongerThan(TimeSpan.Zero);
        tracked.Dispose();

        await running.EndAsync(snapshot, TimeSpan.FromSeconds(1));

        Assert.False(self.HasExited);
    }

    [Fact(Timeout = 120_000)]
    public async Task EndAsync_kills_the_process_tree()
    {
        var locator = new GitExecutableLocator();
        await locator.ResolveAsync(null);
        var running = new RunningGitWrites();
        var cli = new GitCliService(locator) { RunningWrites = running };
        using var repo = TestRepositoryBuilder.FromTemplate("empty-repo", _ => { });

        // A started write is never killed by the call itself, so only the user's choice ends it.
        using var scope = GitWriteScope.Enter();
        var run = cli.RunAsync(new GitCliRequest
        {
            Arguments = ["-c", "alias.slow=!sleep 60", "slow"],
            WorkingDirectory = repo.Path,
        });

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (running.RunningLongerThan(TimeSpan.Zero).Count == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        var writes = running.RunningLongerThan(TimeSpan.Zero);
        Assert.Single(writes);
        Assert.StartsWith("git -c alias.slow=!sleep 60 slow", writes[0].Description);

        await running.EndAsync(writes, TimeSpan.FromSeconds(20));
        var result = await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(result.Duration < TimeSpan.FromSeconds(30), $"took {result.Duration}");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Empty(running.RunningLongerThan(TimeSpan.Zero));
    }
}
