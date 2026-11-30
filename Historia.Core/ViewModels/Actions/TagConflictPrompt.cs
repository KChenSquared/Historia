namespace Historia.Services.UI;

/// <summary>
/// The remedy offered when a fetch refused to move local tags the remote now points elsewhere:
/// a "Replace local …" action on the failure card that confirms as destructive, then fetches only
/// those tags with forced refspecs.
/// </summary>
public static class TagConflictPrompt
{
    /// <summary>"tag v1 points to a different commit", or the plural for several tags.</summary>
    public static string Subject(HistoriaGitException failure) =>
        GitErrorClassifier.ClobberedTags(failure.Details) switch
        {
            [var one] => $"tag {one} points to a different commit",
            [] => "a local tag points to a different commit",
            var many => $"tags {string.Join(", ", many)} point to different commits",
        };

    /// <summary>The card actions for <paramref name="failure"/>: the replacement when it is a tag
    /// conflict naming at least one tag, otherwise none.</summary>
    public static IReadOnlyList<NotificationAction> ActionsFor(
        RepositoryContext repo, string remote, Exception failure,
        IRepoNetworkActionRunner runner, IDialogService dialogs, INotificationService notifications)
    {
        if (failure is not HistoriaGitException { Kind: GitErrorKind.TagConflict } git)
            return [];
        var tags = GitErrorClassifier.ClobberedTags(git.Details);
        if (tags.Count == 0)
            return [];

        var label = tags.Count == 1 ? $"Replace local {tags[0]}" : "Replace local tags";
        var divergent = tags.Select(t => new TagDivergence(t, remote, null)).ToList();
        return [new NotificationAction(label, () => ReplaceAsync(repo, divergent, runner, dialogs, notifications))];
    }

    /// <summary>Replaces each of <paramref name="tags"/> with its remote's: one destructive
    /// confirmation naming every tag and remote, then one forced-refspec fetch per remote under a
    /// single network operation. A tag listed for more than one remote is left out and named in a
    /// notice: one local tag cannot match two remotes that disagree, so its menu picks the remote.
    /// An empty list asks nothing and does nothing.</summary>
    public static async Task ReplaceAsync(
        RepositoryContext repo, IReadOnlyList<TagDivergence> tags,
        IRepoNetworkActionRunner runner, IDialogService dialogs, INotificationService notifications)
    {
        var onSeveralRemotes = tags
            .GroupBy(t => t.Tag, StringComparer.Ordinal)
            .Where(g => g.Select(t => t.Remote).Distinct(StringComparer.Ordinal).Count() > 1)
            .Select(g => (Tag: g.Key, Remotes: g.Select(t => t.Remote).Distinct(StringComparer.Ordinal).ToList()))
            .ToList();
        if (onSeveralRemotes.Count > 0)
        {
            notifications.Publish(NotificationSeverity.Info, SeveralRemotesText(onSeveralRemotes));
            var skipped = onSeveralRemotes.Select(t => t.Tag).ToHashSet(StringComparer.Ordinal);
            tags = [.. tags.Where(t => !skipped.Contains(t.Tag))];
        }

        if (tags.Count == 0)
            return;

        var byRemote = tags
            .GroupBy(t => t.Remote, StringComparer.Ordinal)
            .Select(g => (Remote: g.Key, Tags: (IReadOnlyList<string>)[.. g.Select(t => t.Tag).Distinct(StringComparer.Ordinal)]))
            .ToList();
        var count = byRemote.Sum(g => g.Tags.Count);

        var title = count == 1 ? "Replace local tag — destructive" : "Replace local tags — destructive";
        if (!await dialogs.ConfirmDestructiveAsync(title, Effect(tags), "Replace"))
        {
            AppLog.Write(AppLogLevel.Info, "declined", $"Replace of {count} local tag(s) declined");
            return;
        }

        try
        {
            await runner.RunExclusiveAsync(repo, "Fetch", async (progress, ct) =>
            {
                foreach (var (remote, names) in byRemote)
                    await repo.Gateway.FetchAsync(remote, new GitFetchOptions { ReplaceTags = names }, progress, ct);

                notifications.Publish(NotificationSeverity.Success, SuccessText(byRemote, count));
            });
        }
        finally
        {
            await repo.State.RefreshAllAsync(repo.Lifetime);
        }
    }

    /// <summary>
    /// Syncs local tags with <paramref name="remote"/>. On the tag remote this replaces the tags
    /// recorded as differing from it (one confirm, through <see cref="ReplaceAsync"/>), or says they
    /// already match. On any other remote it warns separately that the remote is not the tag
    /// remote and that every local tag it has will be refreshed; on yes it overwrites them all,
    /// adds its new tags, keeps local tags it lacks, and makes it the tag remote.
    /// </summary>
    public static async Task SyncAsync(
        RepositoryContext repo, string remote, IRepoNetworkActionRunner runner, IDialogService dialogs,
        INotificationService notifications, IRepoLayoutService layout)
    {
        var current = await TagRemote.ForAsync(repo, layout).ConfigureAwait(true);
        if (string.Equals(current, remote, StringComparison.Ordinal))
        {
            var recorded = repo.State.DivergentTags.Where(d => d.Remote == remote).ToList();
            if (recorded.Count == 0)
            {
                notifications.Publish(NotificationSeverity.Info, $"Tags from {remote} already match.");
                return;
            }
            await ReplaceAsync(repo, recorded, runner, dialogs, notifications).ConfigureAwait(true);
            return;
        }

        if (!await dialogs.ConfirmDestructiveAsync(
                $"Sync tags from {remote} — destructive", SyncAllEffect(remote, current), "Sync tags").ConfigureAwait(true))
        {
            AppLog.Write(AppLogLevel.Info, "declined", $"Sync of every tag from {remote} declined");
            return;
        }

        try
        {
            await runner.RunExclusiveAsync(repo, "Fetch", async (progress, ct) =>
            {
                await repo.Gateway.FetchAsync(remote, new GitFetchOptions { ReplaceAllTags = true }, progress, ct);
                await layout.UpdateAsync(repo.RepositoryPath, l => l with { TagRemote = remote });
                // The fetch already cleared divergence; clear again after the switch, since a fetch of
                // the old tag remote can have recorded in between.
                repo.State.ClearDivergentTags();
                notifications.Publish(NotificationSeverity.Success, $"Synced tags from {remote}; it is now the tag remote.");
            });
        }
        finally
        {
            await repo.State.RefreshAllAsync(repo.Lifetime);
        }
    }

    /// <summary>Makes <paramref name="remote"/> the tag remote without fetching. Nothing moves, so
    /// nothing is confirmed; the next fetch of it records any tag that differs.</summary>
    public static async Task UseForTagsAsync(
        RepositoryContext repo, string remote, IRepoLayoutService layout, INotificationService notifications)
    {
        await layout.UpdateAsync(repo.RepositoryPath, l => l with { TagRemote = remote }).ConfigureAwait(true);
        repo.State.ClearDivergentTags();
        notifications.Publish(NotificationSeverity.Info, $"Tags are now fetched from {remote}.");
    }

    /// <summary>The separate warning for syncing a remote that is not the tag remote.</summary>
    internal static string SyncAllEffect(string remote, string? current) =>
        $"{remote} is not this repository's tag remote{(current is null ? "" : $" ({current})")}. "
        + $"Every local tag {remote} has is replaced with its copy, its new tags are added, and {remote} "
        + "becomes the tag remote. Local tags it does not have are kept.\n\n"
        + "A commit that only the old tags reached drops out of the graph and can be lost when git cleans up.";

    internal static string SeveralRemotesText(IReadOnlyList<(string Tag, List<string> Remotes)> tags) =>
        tags.Count == 1
            ? $"{tags[0].Tag} differs on {JoinRemotes(tags[0].Remotes)}; choose a remote from its menu."
            : $"{string.Join(", ", tags.Select(t => t.Tag))} differ on more than one remote; choose a remote from each tag's menu.";

    private static string JoinRemotes(List<string> remotes) =>
        remotes.Count == 2 ? $"{remotes[0]} and {remotes[1]}" : string.Join(", ", remotes);

    private static string SuccessText(IReadOnlyList<(string Remote, IReadOnlyList<string> Tags)> byRemote, int count) =>
        byRemote.Count > 1
            ? $"Replaced {count} tags."
            : count == 1
                ? $"Replaced {byRemote[0].Tags[0]} with {byRemote[0].Remote}'s."
                : $"Replaced {count} tags with {byRemote[0].Remote}'s.";

    /// <summary>The confirmation text: names the tags and their remotes, and what happens to the
    /// commits the local tags point to now.</summary>
    internal static string Effect(IReadOnlyList<TagDivergence> tags)
    {
        var remotes = tags.Select(t => t.Remote).Distinct(StringComparer.Ordinal).ToList();
        var one = tags.Count == 1;
        var names = remotes.Count == 1
            ? string.Join(", ", tags.Select(t => $"'{t.Tag}'"))
            : string.Join(", ", tags.Select(t => $"'{t.Tag}' ({t.Remote})"));
        var holder = remotes.Count == 1 ? remotes[0] : "the remotes";
        return $"This moves your local {(one ? "tag" : "tags")} {names} to the {(one ? "commit" : "commits")} "
            + $"{holder} {(remotes.Count == 1 ? "has" : "have")} for {(one ? "it" : "them")}.\n\n"
            + "The commits they point to now are not deleted, but one that no branch or tag still reaches "
            + "drops out of the graph and can be lost when git cleans up.";
    }
}
