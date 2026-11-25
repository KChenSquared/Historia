namespace Historia.Services.Git;

/// <summary>
/// Which remote a repository's fetches bring tags from. One remote per repository is the tag
/// remote; every other remote is fetched and pulled with <c>--no-tags</c>, so a tag never arrives
/// from two places and a local tag is compared against one remote only.
/// </summary>
public static class TagRemote
{
    /// <summary>
    /// <paramref name="saved"/> when a remote of that name exists, otherwise the first remote in
    /// git config order, otherwise null (no remotes). A saved remote that was removed is not
    /// forgotten: re-adding it makes it the tag remote again.
    /// </summary>
    public static string? Resolve(string? saved, IReadOnlyList<RemoteInfo> remotes)
    {
        ArgumentNullException.ThrowIfNull(remotes);
        if (saved is not null && remotes.Any(r => string.Equals(r.Name, saved, StringComparison.Ordinal)))
            return saved;
        return remotes.Count > 0 ? remotes[0].Name : null;
    }

    /// <summary>
    /// The tag remote of <paramref name="context"/>'s repository. The remotes come from the
    /// repository's config reader, not the state's cached list, so the first auto-fetch after open
    /// decides correctly even while the state still holds the cache seed.
    /// </summary>
    public static async Task<string?> ForAsync(RepositoryContext context, IRepoLayoutService layout, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(layout);
        var remotes = await context.RemoteConfig.GetRemotesAsync(ct).ConfigureAwait(false);
        return Resolve(layout.Get(context.RepositoryPath).TagRemote, remotes);
    }
}
