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

    /// <summary>A child that waits on its standard input until it is closed, so a test can track
    /// and end a process that is not the test host.</summary>
    private static async Task<Process> StartIdleChildAsync()
    {
        var locator = new GitExecutableLocator();
        var git = await locator.ResolveAsync(null);
        var psi = new ProcessStartInfo(git.Path!) { RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("hash-object");
        psi.ArgumentList.Add("--stdin");
        return Process.Start(psi)!;
    }

    private static void Finish(Process child)
    {
        if (!child.HasExited)
        {
            child.StandardInput.Close();
            child.WaitForExit(10_000);
        }
        child.Dispose();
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
    public async Task Dispose_removes_it()
    {
        var running = new RunningGitWrites(new ManualTime());
        var child = await StartIdleChildAsync();
        try
        {
            var tracked = running.Track("git commit", child);
            Assert.Single(running.RunningLongerThan(TimeSpan.Zero));

            tracked.Dispose();
            tracked.Dispose();

            Assert.Empty(running.RunningLongerThan(TimeSpan.Zero));
        }
        finally
        {
            Finish(child);
        }
    }

    [Fact]
    public async Task Ending_a_write_that_is_no_longer_tracked_is_not_an_error()
    {
        var running = new RunningGitWrites(new ManualTime());
        var child = await StartIdleChildAsync();
        try
        {
            var tracked = running.Track("git commit", child);
            var snapshot = running.RunningLongerThan(TimeSpan.Zero);
            tracked.Dispose();

            await running.EndAsync(snapshot, TimeSpan.FromSeconds(1));

            Assert.False(child.HasExited);
        }
        finally
        {
            Finish(child);
        }
    }

    [Fact(Timeout = 120_000)]
    public async Task EndAsync_kills_the_process_tree()
    {
        var locator = new GitExecutableLocator();
        await locator.ResolveAsync(null);
        var running = new RunningGitWrites();
        var cli = new GitCliService(locator) { RunningWrites = running };
        using var repo = TestRepositoryBuilder.FromTemplate("empty-repo", _ => { });

        // The alias starts `sleep` as a child of git's shell and records its pid (the Windows pid
        // under Git for Windows), so the test can check the child died too, not just git.
        var pidFile = Path.Combine(repo.Path, "child.pid");
        const string alias = "alias.slow=!sleep 60 & p=$!; (cat /proc/$p/winpid 2>/dev/null || echo $p) > child.pid; wait";

        // A started write is never killed by the call itself, so only the user's choice ends it.
        using var scope = GitWriteScope.Enter();
        var run = cli.RunAsync(new GitCliRequest
        {
            Arguments = ["-c", alias, "slow"],
            WorkingDirectory = repo.Path,
        });

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (running.RunningLongerThan(TimeSpan.Zero).Count == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        var writes = running.RunningLongerThan(TimeSpan.Zero);
        Assert.Single(writes);
        Assert.StartsWith("git -c alias.slow=!sleep 60", writes[0].Description);

        string pidText = "";
        while (pidText.Length == 0 && DateTime.UtcNow < deadline)
        {
            pidText = TryReadPid(pidFile);
            if (pidText.Length == 0)
                await Task.Delay(20);
        }
        var sleepPid = int.Parse(pidText, System.Globalization.CultureInfo.InvariantCulture);

        await running.EndAsync(writes, TimeSpan.FromSeconds(20));
        var result = await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(result.Duration < TimeSpan.FromSeconds(30), $"took {result.Duration}");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Empty(running.RunningLongerThan(TimeSpan.Zero));
        Assert.True(HasExited(sleepPid), $"git's child process {sleepPid} survived the tree kill");
    }

    // The shell may still hold the file open for writing; a read that loses that race retries.
    private static string TryReadPid(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var text = reader.ReadToEnd().Trim();
            return text.Length > 0 && text.All(char.IsAsciiDigit) ? text : "";
        }
        catch (IOException)
        {
            return "";
        }
    }

    private static bool HasExited(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.WaitForExit(10_000);
        }
        catch (ArgumentException)
        {
            return true;
        }
    }
}
