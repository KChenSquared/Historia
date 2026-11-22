namespace Historia.Tests;

/// <summary>
/// A <c>catch</c> with no exception type and an empty body swallows every failure silently. New
/// ones fail the build: catch a named exception type, log through <c>AppLog</c>, or say in a
/// comment inside the braces why ignoring the failure is right. The existing best-effort sites
/// (file cleanup, regenerable caches) are listed with their count, and a listed file with fewer
/// sites than its count fails too, so the list cannot go stale.
/// </summary>
[Trait("tier", "unit")]
public class BareCatchGuardTests
{
    private static readonly string[] ScannedFolders = ["Historia.Core", "Historia.App", "Historia.Cmdr"];

    /// <summary>File path (repository-relative) to the number of allowed empty catches, with why.</summary>
    private static readonly Dictionary<string, (int Count, string Reason)> Allowed = new(StringComparer.Ordinal)
    {
        ["Historia.App/Platform/AvaloniaDialogService.cs"] = (1, "the theme lookup for a dialog is optional; no theme service means the default look"),
        ["Historia.App/Theming/SyntaxThemeHost.cs"] = (1, "disposing a highlighting installation that may already be torn down"),
        ["Historia.App/Controls/CommitGraphControl.Query.cs"] = (1, "cancelling a find token source that may already be disposed"),
        ["Historia.Core/Diagnostics/AppLog.cs"] = (1, "the logger must never throw; disposing a writer that may already be closed"),
        ["Historia.Core/Diagnostics/LogRetention.cs"] = (2, "best-effort removal of a leftover temp file"),
        ["Historia.Core/Diagnostics/LogTrimFailureStore.cs"] = (1, "best-effort removal of a leftover temp file"),
        ["Historia.Core/Services/Git/GitCliService.cs"] = (1, "lowering a process priority the platform may refuse or the process may have outlived"),
        ["Historia.Core/Services/Graph/DiskCommitStore.cs"] = (1, "an unreadable header leaves the defaults; the store is a regenerable cache"),
        ["Historia.Core/Services/Graph/GraphMetaStore.cs"] = (2, "best-effort cache wipe and sweep; a locked file is skipped"),
        ["Historia.Core/Services/Graph/GraphMetaWriter.cs"] = (5, "best-effort cache file moves, deletes and header reads; the cache is regenerable"),
        ["Historia.Core/Services/Graph/GraphWalkCache.cs"] = (2, "best-effort cache wipe; a locked file is skipped"),
        ["Historia.Core/Services/Storage/RepoStateCache.cs"] = (2, "best-effort cache wipe and delete; the cache is regenerable"),
    };

    private static readonly Regex EmptyCatch = new(@"\bcatch\s*\{\s*\}", RegexOptions.Compiled);

    /// <summary>The 1-based line of every <c>catch</c> without an exception type whose braces
    /// hold nothing, not even a comment. A match inside a line comment is not code.</summary>
    internal static List<int> FindEmptyCatches(string source)
    {
        var lines = new List<int>();
        foreach (Match m in EmptyCatch.Matches(source))
        {
            var lineStart = source.LastIndexOf('\n', m.Index) + 1;
            if (source.AsSpan(lineStart, m.Index - lineStart).Contains("//", StringComparison.Ordinal))
                continue;
            lines.Add(source.AsSpan(0, m.Index).Count('\n') + 1);
        }
        return lines;
    }

    [Fact]
    public void No_new_empty_catch_in_production_code()
    {
        var root = RepoRoot();
        var problems = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var file in ScannedFiles(root))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            var found = FindEmptyCatches(File.ReadAllText(file));
            if (found.Count == 0)
                continue;
            seen.Add(rel);

            var allowed = Allowed.TryGetValue(rel, out var entry) ? entry.Count : 0;
            if (found.Count > allowed)
                problems.Add($"{rel}: {found.Count} empty catch block(s), {allowed} allowed (line(s) {string.Join(", ", found)}). " +
                    "Catch a named exception type, log it through AppLog, or explain in a comment inside the braces.");
            else if (found.Count < allowed)
                problems.Add($"{rel}: {found.Count} empty catch block(s) but {allowed} allowed; lower the count in the allowlist.");
        }

        foreach (var (rel, entry) in Allowed)
            if (!seen.Contains(rel))
                problems.Add($"{rel}: allowlisted for {entry.Count} empty catch block(s) but has none; remove it from the allowlist.");

        Assert.True(problems.Count == 0, "Empty catch guard:\n  " + string.Join("\n  ", problems));
    }

    [Fact]
    public void The_scanner_finds_an_empty_catch()
    {
        const string source = """
            class C
            {
                void A() { try { M(); } catch { } }
                void B() { try { M(); } catch (IOException) { } }
                void C2() { try { M(); } catch { /* skipped on purpose */ } }
                void D()
                {
                    try { M(); }
                    catch
                    {
                    }
                }
                // catch { } in a comment is not code
                void E() { try { M(); } catch (Exception ex) { Log(ex); } }
            }
            """;

        Assert.Equal([3, 9], FindEmptyCatches(source));
    }

    [Fact]
    public void The_scanner_covers_the_production_projects()
    {
        var root = RepoRoot();
        var scanned = ScannedFiles(root).Select(f => Path.GetRelativePath(root, f).Replace('\\', '/')).ToList();

        Assert.Contains("Historia.Core/Services/Graph/GraphMetaWriter.cs", scanned);
        Assert.Contains("Historia.App/Controls/CommitGraphControl.cs", scanned);
        Assert.Contains(scanned, f => f.StartsWith("Historia.Cmdr/", StringComparison.Ordinal));
    }

    private static IEnumerable<string> ScannedFiles(string root)
    {
        foreach (var folder in ScannedFolders)
        {
            var dir = Path.Combine(root, folder);
            if (!Directory.Exists(dir))
                continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (rel.Contains("/bin/") || rel.Contains("/obj/"))
                    continue;
                yield return file;
            }
        }
    }

    private static string RepoRoot()
    {
        // A worktree's top-level .git is a file, not a directory.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var gitEntry = Path.Combine(dir.FullName, ".git");
            if (Directory.Exists(gitEntry) || File.Exists(gitEntry))
                break;
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
