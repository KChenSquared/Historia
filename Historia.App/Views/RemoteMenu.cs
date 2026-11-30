namespace Historia.Views;

/// <summary>
/// The context menu on a remote's row in the sidebar: Open In Browser · Fetch · Prune · Sync tags
/// from the remote… · Use for tags (not on the tag remote) · Edit… · Set Push URL… · Delete… ·
/// Copy URL. The tag items go through the network runner, which confirms a sync first. Fetch and Prune go through <see cref="IRepoActionBus"/>
/// so they share the network runner's progress, busy guard and credential fallback; Prune's
/// confirmation lives in that runner. The items that change the repository call <see cref="RemoteActions"/>,
/// where Delete confirms in the method that removes the remote.
/// </summary>
internal static class RemoteMenu
{
    private static readonly RemoteDialogs RemoteWindows = new();

    public static List<Control> Build(
        RemoteInfo remote, RepositoryContext ctx, IDialogService dialogs, INotificationService notifications,
        IRepoActionBus actions, IExternalLauncher launcher, Func<string, Task?> copy, bool isTagRemote = false)
    {
        var items = new List<Control>();

        if (RemoteWebUrl.TryGet(remote.Url, out var webUrl))
        {
            items.Add(MenuLeaf("Open In Browser", () => launcher.OpenUrl(webUrl)));
            items.Add(new Separator());
        }

        items.Add(MenuLeaf("Fetch", () => actions.RequestNetworkAction(
            new RepoNetworkRequest(RepoNetworkAction.Fetch, remote.Name, null))));
        items.Add(MenuLeaf("Prune", () => actions.RequestNetworkAction(
            new RepoNetworkRequest(RepoNetworkAction.Prune, remote.Name, null))));
        items.Add(new Separator());

        items.Add(MenuLeaf($"Sync tags from {remote.Name}…", () => actions.RequestNetworkAction(
            new RepoNetworkRequest(RepoNetworkAction.SyncTags, remote.Name, null, Repo: ctx))));
        if (!isTagRemote)
        {
            items.Add(MenuLeaf("Use for tags", () => actions.RequestNetworkAction(
                new RepoNetworkRequest(RepoNetworkAction.UseForTags, remote.Name, null, Repo: ctx))));
        }
        items.Add(new Separator());

        items.Add(MenuLeaf("Edit…", () => RemoteActions.EditAsync(remote, ctx, notifications, RemoteWindows)));
        items.Add(MenuLeaf("Set Push URL…", () => RemoteActions.SetPushUrlAsync(remote, ctx, dialogs, notifications)));
        items.Add(MenuLeaf("Delete…", () => RemoteActions.DeleteAsync(remote, ctx, dialogs, notifications)));
        items.Add(new Separator());

        items.Add(MenuLeaf("Copy URL", () => copy(remote.Url)));
        return items;
    }
}
