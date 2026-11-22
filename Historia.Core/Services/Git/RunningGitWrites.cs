namespace Historia.Services.Git;

/// <summary>A git write that is still running: what it is and how long it has run.</summary>
/// <param name="Id">Names the write to <see cref="IRunningGitWrites.EndAsync"/>.</param>
public sealed record RunningGitWrite(long Id, string Description, TimeSpan Elapsed);

/// <summary>
/// The git writes that are running now. A write is never killed while Historia runs, so one that
/// hangs would outlive the app and keep its lock files; this list lets the close sequence name the
/// long ones and end them when the user says so. Only calls that are never killed are tracked —
/// reads and killable calls end through their own cancellation.
/// </summary>
public interface IRunningGitWrites
{
    /// <summary>Records <paramref name="process"/> as running now; disposing the result removes it.</summary>
    IDisposable Track(string description, Process process);

    /// <summary>A snapshot of the writes that have run for at least <paramref name="threshold"/>.</summary>
    IReadOnlyList<RunningGitWrite> RunningLongerThan(TimeSpan threshold);

    /// <summary>Ends the process tree of each of <paramref name="writes"/> and waits up to
    /// <paramref name="wait"/> for them to exit. A write that has already finished counts as ended.</summary>
    Task EndAsync(IReadOnlyList<RunningGitWrite> writes, TimeSpan wait);
}

/// <inheritdoc cref="IRunningGitWrites"/>
public sealed class RunningGitWrites : IRunningGitWrites
{
    /// <summary>How long a write must have run before closing Historia offers to end it.</summary>
    public static readonly TimeSpan LongWrite = TimeSpan.FromSeconds(30);

    private sealed record Entry(long Id, string Description, Process Process, DateTimeOffset StartedAt);

    private readonly TimeProvider _time;
    private readonly object _sync = new();
    private readonly Dictionary<long, Entry> _running = [];
    private long _nextId;

    public RunningGitWrites() : this(TimeProvider.System)
    {
    }

    internal RunningGitWrites(TimeProvider time) => _time = time;

    public IDisposable Track(string description, Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        var entry = new Entry(Interlocked.Increment(ref _nextId), description, process, _time.GetUtcNow());
        lock (_sync)
            _running[entry.Id] = entry;
        return new Registration(this, entry.Id);
    }

    public IReadOnlyList<RunningGitWrite> RunningLongerThan(TimeSpan threshold)
    {
        var now = _time.GetUtcNow();
        lock (_sync)
        {
            return _running.Values
                .Select(e => new RunningGitWrite(e.Id, e.Description, now - e.StartedAt))
                .Where(w => w.Elapsed >= threshold)
                .OrderByDescending(w => w.Elapsed)
                .ToList();
        }
    }

    public async Task EndAsync(IReadOnlyList<RunningGitWrite> writes, TimeSpan wait)
    {
        ArgumentNullException.ThrowIfNull(writes);

        // Collected under the lock, ended outside it: killing and waiting never run under a lock.
        List<Entry> targets = [];
        lock (_sync)
        {
            foreach (var write in writes)
                if (_running.TryGetValue(write.Id, out var entry))
                    targets.Add(entry);
        }

        if (targets.Count == 0)
            return;

        var ended = Task.WhenAll(targets.Select(EndOneAsync));
        await Task.WhenAny(ended, Task.Delay(wait)).ConfigureAwait(false);
    }

    private static async Task EndOneAsync(Entry entry)
    {
        AppLog.Write(AppLogLevel.Warn, "git-cli", $"Ending a running git write at the user's request: {entry.Description}");
        await ProcessKiller.KillAsync(entry.Process).ConfigureAwait(false);
        try
        {
            await entry.Process.WaitForExitAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // The call finished and disposed its process while this waited: it has ended.
        }
    }

    private void Remove(long id)
    {
        lock (_sync)
            _running.Remove(id);
    }

    private sealed class Registration(RunningGitWrites owner, long id) : IDisposable
    {
        public void Dispose() => owner.Remove(id);
    }
}
