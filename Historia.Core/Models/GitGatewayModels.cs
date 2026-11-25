namespace Historia.Models;

/// <summary>Request to create a commit.</summary>
public sealed record CommitRequest
{
    public required string Message { get; init; }

    /// <summary>Author identity. Supplied explicitly from the active profile.</summary>
    public required string AuthorName { get; init; }
    public required string AuthorEmail { get; init; }

    /// <summary>Committer identity. Defaults to the author when null.</summary>
    public string? CommitterName { get; init; }
    public string? CommitterEmail { get; init; }

    public bool AmendPreviousCommit { get; init; }
    public bool AllowEmptyCommit { get; init; }

    /// <summary>Sign the commit with the active profile's key (routes through the CLI).</summary>
    public bool Sign { get; init; }
}

public sealed record GitCheckoutOptions
{
    /// <summary>Discard local changes that would block the checkout.</summary>
    public bool Force { get; init; }
    public bool CreateBranch { get; init; }
    public string? NewBranchName { get; init; }
}

public sealed record GitFetchOptions
{
    public bool Prune { get; init; }

    /// <summary>Fetches every tag with <c>--tags</c>. Without it git only adds tags it does not
    /// have, so a tag the remote has moved stays stale with no error; with it, that tag fails the
    /// fetch as <see cref="GitErrorKind.TagConflict"/>.</summary>
    public bool Tags { get; init; }
    public bool All { get; init; }

    /// <summary>Tags to overwrite with the remote's copy. When set, the fetch transfers only
    /// these tags, each with a forced refspec, so the user must have confirmed the replacement.</summary>
    public IReadOnlyList<string> ReplaceTags { get; init; } = [];

    /// <summary>Overwrites every local tag with the remote's copy (<c>+refs/tags/*:refs/tags/*</c>)
    /// and adds its new tags; local tags the remote lacks are kept. The user must have confirmed it.</summary>
    public bool ReplaceAllTags { get; init; }

    /// <summary>this fetch is an auto-fetch, not a user-initiated one. Routing must not
    /// raise the switch-to-Local-config fallback (that prompt is user-ops only); the
    /// caller swallows failures quietly.</summary>
    public bool Background { get; init; }

    public static GitFetchOptions From(AppSettings s, bool background = false) => new()
    {
        Prune = s.PruneOnFetch,
        Tags = true,
        Background = background,
    };
}

public sealed record GitPullOptions
{
    public bool Rebase { get; init; }
    public bool Prune { get; init; }

    /// <summary>Passes <c>--allow-unrelated-histories</c> — the explicit opt-in a user gives after
    /// a first pull hits <see cref="GitErrorKind.UnrelatedHistories"/>.</summary>
    public bool AllowUnrelatedHistories { get; init; }

    public static GitPullOptions From(AppSettings s) => new()
    {
        Rebase = s.PullWithRebase,
        Prune = s.PruneOnFetch,
    };
}

/// <summary>What to push and how. A push never carries tags along; <see cref="ForTag"/> is the
/// only spec that sends one.</summary>
public sealed record PushSpec
{
    public required string RefSpec { get; init; }
    public bool SetUpstream { get; init; }

    /// <summary>Force push uses <c>--force-with-lease --force-if-includes</c> — never plain <c>--force</c>.</summary>
    public bool ForceWithLease { get; init; }

    /// <summary>Pushes local tag <paramref name="tag"/> to the same name on the remote, unforced,
    /// so a tag the remote already has is refused rather than overwritten.</summary>
    public static PushSpec ForTag(string tag) =>
        new() { RefSpec = GitGateway.TagRefSpec(tag) };
}

/// <summary>Divergence of a local branch from its upstream.</summary>
public readonly record struct AheadBehind(int Ahead, int Behind);
