namespace Historia.Tests;

/// <summary>
/// Destructive-confirm guard, half 1 (call sites). Every destructive action must go
/// through the single entry point <c>IDialogService.ConfirmDestructiveAsync</c> (or
/// <c>ChooseAsync</c> with <c>DialogIcon.Warning</c>), which hard-wires the red
/// <c>warning</c>, Cancel-as-primary/Enter, and the plain confirm button. No call site
/// may hand-roll that treatment on the plain <c>ConfirmAsync</c> overload — if it does, the
/// contract can silently drift at that one dialog. The dialog-builder half of the rule is
/// guarded by <c>HistoriaApp.Tests.DestructiveConfirmDialogTests</c>.
/// </summary>
[Trait("tier", "unit")]
public class DestructiveConfirmationTests
{
    // The only files allowed to name the opt-in knobs: the interface that declares them and the
    // one implementation that consumes them.
    private static readonly string[] AllowedFiles =
    {
        "Historia.Core/Services/UI/IDialogService.cs",
        "Historia.App/Platform/AvaloniaDialogService.cs",
        "Historia.Core/ViewModels/Actions/UnsavedWorkPrompt.cs", // the multi-remedy form IDialogService.ChooseAsync documents; this file is its one caller
        "Historia.Core/ViewModels/Actions/LongRunningGitPrompt.cs", // the multi-remedy chooser that offers to end a running git write on close, under the same contract
    };

    private static readonly (Regex pattern, string what)[] Forbidden =
    {
        (new(@"destructive\s*:\s*true", RegexOptions.Compiled), "`destructive: true` on ConfirmAsync"),
        (new(@"\bdefaultToCancel\s*:", RegexOptions.Compiled), "`defaultToCancel:` argument"),
        (new(@"DialogIcon\.Warning", RegexOptions.Compiled), "`DialogIcon.Warning` argument"),
    };

    [Fact]
    public void Destructive_confirmations_only_go_through_the_one_entry_point()
    {
        var root = RepoRoot();
        var offenders = new List<string>();

        foreach (var file in SourceFiles(root))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (AllowedFiles.Contains(rel))
                continue;

            var text = File.ReadAllText(file);
            foreach (var (pattern, what) in Forbidden)
                if (pattern.IsMatch(text))
                    offenders.Add($"{rel}: {what} — use IDialogService.ConfirmDestructiveAsync instead.");
        }

        Assert.True(offenders.Count == 0,
            "Destructive-confirm violation — a destructive confirmation is hand-rolled instead of routed through ConfirmDestructiveAsync:\n  "
            + string.Join("\n  ", offenders));
    }

    [Fact]
    public void The_one_entry_point_exists_and_is_used()
    {
        var root = RepoRoot();
        var used = SourceFiles(root).Any(f =>
            Path.GetRelativePath(root, f).Replace('\\', '/').StartsWith("Historia.App/", StringComparison.Ordinal)
            && File.ReadAllText(f).Contains("ConfirmDestructiveAsync(", StringComparison.Ordinal));

        Assert.True(used, "No call site uses IDialogService.ConfirmDestructiveAsync — the destructive-confirm entry point has no callers.");
    }

    // Call-site guard: every call to one of these destructive service methods must sit in
    // a method whose own text also calls ConfirmDestructiveAsync — catching a call site with NO
    // confirmation at all, which the hand-rolled-styling guard above can't see.
    // Patterns are anchored to the actual call (receiver + method name), not a bare method-name
    // substring, so e.g. BranchActions' auto-stash `ApplyAndDropAsync` recovery (cleanup of a
    // stash Historia itself made moments earlier, not the user discarding anything) never
    // matches the stash `DropAsync` pattern and needs no allowlist entry.
    private static readonly (Regex Pattern, string What)[] DestructiveCallSites =
    {
        (new(@"_submodules\.RemoveAsync\s*\(", RegexOptions.Compiled), "submodule RemoveAsync"),
        (new(@"_worktrees\.RemoveAsync\s*\(", RegexOptions.Compiled), "worktree RemoveAsync"),
        (new(@"_rebase\.StartAsync\s*\(", RegexOptions.Compiled), "rebase StartAsync"),
        (new(@"\.DiscardAsync\s*\(", RegexOptions.Compiled), "DiscardAsync"),
        (new(@"\.DeleteBranchAsync\s*\(", RegexOptions.Compiled), "DeleteBranchAsync"),
        (new(@"\.DeleteRemoteBranchAsync\s*\(", RegexOptions.Compiled), "DeleteRemoteBranchAsync"),
        (new(@"\.DeleteTagAsync\s*\(", RegexOptions.Compiled), "DeleteTagAsync"),
        (new(@"_stashes\.DropAsync\s*\(", RegexOptions.Compiled), "stash DropAsync"),
        (new(@"_stashes\.ClearAsync\s*\(", RegexOptions.Compiled), "stash ClearAsync"),
        (new(@"\.ResetAsync\s*\(", RegexOptions.Compiled), "ResetAsync"),
        (new(@"\.ResolveWithSideAsync\s*\(", RegexOptions.Compiled), "ResolveWithSideAsync"),
        (new(@"\.RecreateConflictAsync\s*\(", RegexOptions.Compiled), "RecreateConflictAsync"),
        (new(@"\.AbortOperationAsync\s*\(", RegexOptions.Compiled), "AbortOperationAsync"),
        (new(@"\.SkipCurrentAsync\s*\(", RegexOptions.Compiled), "SkipCurrentAsync"),
        (new(@"\.PruneRemoteAsync\s*\(", RegexOptions.Compiled), "PruneRemoteAsync"),
        (new(@"\.RemoveRemoteAsync\s*\(", RegexOptions.Compiled), "RemoveRemoteAsync"),
        (new(@"RemoveStaleLocksAsync\s*\(", RegexOptions.Compiled), "RemoveStaleLocksAsync"),
        (new(@"\.DeleteAiServiceAsync\s*\(", RegexOptions.Compiled), "DeleteAiServiceAsync"),
        (new(@"_cmdrPath\.Apply\s*\(", RegexOptions.Compiled), "cmdr PATH Apply"),
        (new(@"\.EndAsync\s*\(", RegexOptions.Compiled), "IRunningGitWrites EndAsync"),
        // A fetch that forces tag refspecs moves local tags. The lookahead skips `ReplaceTags =>`
        // switch arms and `== ReplaceTags` comparisons, which only name the bus action.
        (new(@"\bReplaceTags\s*=(?![=>])", RegexOptions.Compiled), "fetch with ReplaceTags"),
        // Overwrites every local tag the remote has.
        (new(@"\bReplaceAllTags\s*=(?![=>])", RegexOptions.Compiled), "fetch with ReplaceAllTags"),
        // Bounded lookahead (not a full parse) for the Force flag on the same statement, so a
        // plain push (no Force argument at all) never has to sit behind a confirm.
        (new(@"PushAsync\s*\([^;]{0,400}?Force", RegexOptions.Compiled | RegexOptions.Singleline), "force PushAsync"),
    };

    /// <summary>Explicit, commented allowlist for a call site this scan would otherwise flag,
    /// keyed by a short marker string unique to the call site's surrounding text.</summary>
    private static readonly string[] AllowlistMarkers =
    {
        // Ending a running git write: the chooser with the warning icon, whose destructive option
        // is the only way to the call, is the confirmation.
        "chooser above is the confirmation",
    };

    [Fact]
    public void Every_destructive_call_site_confirms_in_its_own_method()
    {
        var root = RepoRoot();
        var offenders = new List<string>();

        foreach (var file in CallSiteScannedFiles(root))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            offenders.AddRange(FindUnconfirmedCallSites(rel, File.ReadAllText(file)));
        }

        Assert.True(offenders.Count == 0,
            "Destructive-confirm violation — a destructive call site has no confirmation:\n  "
            + string.Join("\n  ", offenders));
    }

    /// <summary>Every call to a destructive service method in <paramref name="text"/> whose
    /// enclosing method does not also call <c>ConfirmDestructiveAsync</c>, as readable offender lines.</summary>
    private static List<string> FindUnconfirmedCallSites(string rel, string text)
    {
        var offenders = new List<string>();
        var methodSpans = FindMethodSpans(text);

        foreach (var (pattern, what) in DestructiveCallSites)
        {
            foreach (Match m in pattern.Matches(text))
            {
                if (AllowlistMarkers.Any(marker => IsNear(text, m.Index, marker)))
                    continue;

                var method = EnclosingMethodText(text, methodSpans, m.Index);
                if (!method.Contains("ConfirmDestructiveAsync(", StringComparison.Ordinal))
                {
                    var callLine = text[..m.Index].Count(c => c == '\n') + 1;
                    offenders.Add($"{rel}:{callLine}: {what} has no ConfirmDestructiveAsync in its enclosing method.");
                }
            }
        }

        return offenders;
    }

    // Scanner self-tests: a view-model command is a [RelayCommand] method, and the scan must see
    // into it — with or without an accessibility modifier — rather than falling back to the whole
    // file, where a confirm in some other method would excuse it.

    [Fact]
    public void Scanner_reports_a_relay_command_with_no_confirm()
    {
        const string fixture = """
            public sealed partial class FixtureViewModel
            {
                [RelayCommand]
                private async Task DiscardAsync()
                {
                    await _gateway.DiscardAsync(_paths);
                }

                [RelayCommand]
                async Task ResetHardAsync()
                {
                    await _gateway.ResetAsync("HEAD", GitResetMode.Hard);
                }

                private async Task<bool> AskAsync()
                    => await _dialogs.ConfirmDestructiveAsync("Discard", "Discard 1 file", "Discard");
            }
            """;

        var offenders = FindUnconfirmedCallSites("Fixture.cs", fixture);

        Assert.Equal(2, offenders.Count);
        Assert.Contains(offenders, o => o.Contains("DiscardAsync"));
        Assert.Contains(offenders, o => o.Contains("ResetAsync"));
    }

    [Fact]
    public void Scanner_accepts_a_relay_command_that_confirms_in_its_own_method()
    {
        const string fixture = """
            public sealed partial class FixtureViewModel
            {
                [RelayCommand]
                private async Task DiscardAsync()
                {
                    if (!await _dialogs.ConfirmDestructiveAsync("Discard", "Discard 1 file", "Discard"))
                        return;
                    await _gateway.DiscardAsync(_paths);
                }

                [RelayCommand]
                async Task ResetHardAsync()
                {
                    if (!await _dialogs.ConfirmDestructiveAsync("Reset", "Reset to HEAD", "Reset"))
                        return;
                    await _gateway.ResetAsync("HEAD", GitResetMode.Hard);
                }
            }
            """;

        Assert.Empty(FindUnconfirmedCallSites("Fixture.cs", fixture));
    }

    [Fact]
    public void Scanner_reports_a_forced_tag_fetch_with_no_confirm()
    {
        const string fixture = """
            public sealed class FixtureRunner
            {
                private async Task ReplaceAsync(string tag)
                {
                    await _gateway.FetchAsync("origin", new GitFetchOptions { ReplaceTags = [tag] }, null);
                }
            }
            """;

        var offenders = FindUnconfirmedCallSites("Fixture.cs", fixture);

        Assert.Single(offenders);
        Assert.Contains("fetch with ReplaceTags", offenders[0]);
    }

    [Fact]
    public void Scanner_reports_a_fetch_of_every_tag_with_no_confirm()
    {
        const string fixture = """
            public sealed class FixtureRunner
            {
                private async Task SyncAsync(string remote)
                {
                    await _gateway.FetchAsync(remote, new GitFetchOptions { ReplaceAllTags = true }, null);
                }
            }
            """;

        var offenders = FindUnconfirmedCallSites("Fixture.cs", fixture);

        Assert.Single(offenders);
        Assert.Contains("fetch with ReplaceAllTags", offenders[0]);
    }

    [Fact]
    public void Scanner_ignores_a_ReplaceTags_action_name_that_forces_nothing()
    {
        const string fixture = """
            public sealed class FixtureRunner
            {
                private static string OpLabel(RepoNetworkAction op) => op switch
                {
                    RepoNetworkAction.ReplaceTags => "Replace tags",
                    _ => "Fetch",
                };

                private bool IsReplace(RepoNetworkRequest request)
                {
                    return request.Action == RepoNetworkAction.ReplaceTags;
                }
            }
            """;

        Assert.Empty(FindUnconfirmedCallSites("Fixture.cs", fixture));
    }

    // Six patterns are anchored to a field name. A view model that renames the field would drop
    // its call from the scan silently, so each pattern that has a call site today must still match
    // at least one scanned file.
    [Theory]
    [InlineData("_submodules.RemoveAsync")]
    [InlineData("_worktrees.RemoveAsync")]
    [InlineData("_rebase.StartAsync")]
    [InlineData("_stashes.DropAsync")]
    [InlineData("_cmdrPath.Apply")]
    public void Field_anchored_patterns_match_a_scanned_call_site(string call)
    {
        var root = RepoRoot();
        var pattern = DestructiveCallSites
            .Select(site => site.Pattern)
            .Single(p => p.IsMatch(call + "("));

        var matched = CallSiteScannedFiles(root).Any(f => pattern.IsMatch(File.ReadAllText(f)));

        Assert.True(matched,
            $"No scanned file calls `{call}(`. If the field was renamed, the destructive scan no longer sees the call — "
            + "keep the field name, or update the pattern in DestructiveCallSites together with this list.");
    }

    private static bool IsNear(string text, int index, string marker)
    {
        var from = Math.Max(0, index - 400);
        var to = Math.Min(text.Length, index + 400);
        return text.IndexOf(marker, from, to - from, StringComparison.Ordinal) >= 0;
    }

    /// <summary>Method signature start: an accessibility modifier, optional
    /// static/sealed/virtual/override/async/partial/new, a return type, a name, then <c>(</c>.
    /// Deliberately not anchored to one line — a multi-line parameter list (several call sites'
    /// enclosing methods have one) only affects where the matching <c>)</c> ends up, found by
    /// balancing parens/braces from here rather than by re-matching more regex against later
    /// lines.</summary>
    private static readonly Regex MethodSignatureStart = new(
        @"(?:public|private|protected|internal)(?:\s+(?:static|sealed|virtual|override|async|partial|new))*\s+[\w<>\[\],\.\?]+\s+\w+\s*\("
        // A [RelayCommand] method may omit the modifier (private by default).
        + @"|\[RelayCommand[^\]]*\]\s*(?:async\s+)?(?:Task|ValueTask|void)(?:<[^>\n]+>)?\s+\w+\s*\(",
        RegexOptions.Compiled);

    /// <summary>Finds every method body in <paramref name="text"/> as a (start-of-signature,
    /// end-of-closing-brace) span, by balancing parens then braces from each signature match — a
    /// source-scan heuristic, not a parser, but immune to multi-line signatures and to
    /// interpolated-string braces (always balanced pairs, so they never throw a brace count off).</summary>
    private static List<(int Start, int End)> FindMethodSpans(string text)
    {
        var spans = new List<(int, int)>();
        foreach (Match sig in MethodSignatureStart.Matches(text))
        {
            var parenOpen = sig.Index + sig.Length - 1; // index of the '(' the match ends on
            var parenClose = MatchBalanced(text, parenOpen, '(', ')');
            if (parenClose < 0)
                continue;

            var semi = text.IndexOf(';', parenClose);
            var braceOpen = text.IndexOf('{', parenClose);
            if (braceOpen < 0 || (semi >= 0 && semi < braceOpen))
                continue; // an interface/abstract member, or expression-bodied — no block to scan

            var braceClose = MatchBalanced(text, braceOpen, '{', '}');
            if (braceClose < 0)
                continue;

            spans.Add((sig.Index, braceClose));
        }
        return spans;
    }

    private static int MatchBalanced(string text, int openIndex, char open, char close)
    {
        var depth = 0;
        for (var i = openIndex; i < text.Length; i++)
        {
            if (text[i] == open) depth++;
            else if (text[i] == close && --depth == 0) return i;
        }
        return -1;
    }

    /// <summary>The smallest method span containing <paramref name="callIndex"/>, or the whole
    /// file if none was found (a top-level call outside any matched method) — widening the
    /// search can only produce a false pass, never hide a genuinely missing confirm.</summary>
    private static string EnclosingMethodText(string text, List<(int Start, int End)> spans, int callIndex)
    {
        (int Start, int End)? best = null;
        foreach (var span in spans)
        {
            if (span.Start <= callIndex && callIndex <= span.End
                && (best is not { } b || span.End - span.Start < b.End - b.Start))
                best = span;
        }
        return best is { } chosen ? text[chosen.Start..(chosen.End + 1)] : text;
    }

    /// <summary>Every file the call-site scan reads: all of the App, plus the view models in Core.</summary>
    private static IEnumerable<string> CallSiteScannedFiles(string root)
    {
        foreach (var dir in new[] { Path.Combine(root, "Historia.App"), Path.Combine(root, "Historia.Core", "ViewModels") })
        {
            if (!Directory.Exists(dir))
                continue;
            foreach (var f in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(root, f).Replace('\\', '/');
                if (rel.Contains("/bin/") || rel.Contains("/obj/"))
                    continue;
                yield return f;
            }
        }
    }

    private static IEnumerable<string> SourceFiles(string root)
    {
        foreach (var project in new[] { "Historia.App", "Historia.Core" })
        {
            var dir = Path.Combine(root, project);
            if (!Directory.Exists(dir))
                continue;
            foreach (var f in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(root, f).Replace('\\', '/');
                if (rel.Contains("/bin/") || rel.Contains("/obj/"))
                    continue;
                yield return f;
            }
        }
    }

    /// <summary>Walks up from the test binary to the repo root. A worktree's own top-level
    /// <c>.git</c> is a FILE (a <c>gitdir:</c> pointer to the main repo's admin dir), not a
    /// directory — checking <c>Directory.Exists</c> alone walks straight past it and lands on
    /// the outer main checkout instead, silently scanning stale source there. Accept either.</summary>
    private static string RepoRoot()
    {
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
