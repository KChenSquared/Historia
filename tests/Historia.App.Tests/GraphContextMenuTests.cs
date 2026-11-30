namespace HistoriaApp.Tests;

/// <summary>
/// The graph's one context menu for a commit: a submenu per branch and tag at the top in a fixed
/// order, remote branches nested under the local branch of the same name, the commit's own items
/// once each below, every item reaching the right operation, and divergence items loaded the first
/// time a branch submenu opens. A right-clicked label also gets a direct copy item for itself
/// just above the commit's Copy submenu.
/// </summary>
[Trait("tier", "ui")]
public sealed class GraphContextMenuTests
{
    private static readonly GitObjectId Sha = new("0123456789abcdef0123456789abcdef01234567");
    private static readonly GitObjectId Other1 = new("1111111111111111111111111111111111111111");
    private static readonly GitObjectId Other2 = new("2222222222222222222222222222222222222222");

    private sealed class RecordingActions : IGraphMenuActions
    {
        public List<string> Calls { get; } = [];
        public int DivergenceCalls { get; private set; }
        public IReadOnlyList<Control> Divergence { get; set; } = [];
        public Task<IReadOnlyList<Control>>? PendingDivergence { get; set; }

        private Task Record(string call)
        {
            Calls.Add(call);
            return Task.CompletedTask;
        }

        public Task CheckoutBranch(string name) => Record($"checkout {name}");
        public Task CheckoutTracking(string name, string trackingRef) => Record($"tracking {name} {trackingRef}");
        public Task CheckoutDetached(string sha, string shortSha) => Record($"detached {sha}");
        public Task CreateBranch(string sha, string shortSha) => Record($"branch {sha}");
        public Task CreateTag(string sha, string shortSha) => Record($"tag {sha}");
        public Task Merge(string refish, string display) => Record($"merge {refish}");
        public Task Rebase(string onto) => Record($"rebase {onto}");
        public Task CherryPick(IReadOnlyList<GitObjectId> ids) => Record($"cherry-pick {ids.Count}");
        public Task Revert(IReadOnlyList<GitObjectId> ids) => Record($"revert {ids.Count}");
        public Task Reset(string sha, GitResetMode mode, string shortSha) => Record($"reset {mode}");
        public Task Rename(string name) => Record($"rename {name}");
        public Task DeleteLocal(string name) => Record($"delete-local {name}");
        public Task DeleteRemote(string remote, string name) => Record($"delete-remote {remote} {name}");
        public Task PushTag(string tag, string remote) => Record($"push-tag {tag} {remote}");
        public Task ReplaceTag(string tag, string remote) => Record($"replace-tag {tag} {remote}");
        public Task DeleteTag(string tag) => Record($"delete-tag {tag}");
        public Task Copy(string text) => Record($"copy {text}");
        public Task CopyMessage(GitObjectId id) => Record($"copy-message {id}");
        public Task PushAndCreatePullRequest(string localBranch) => Record($"push-pr {localBranch}");
        public Task CreatePullRequest(string remote, string branch) => Record($"pr {remote} {branch}");

        public Task<IReadOnlyList<Control>> DivergenceItemsAsync(GraphMenuRef branch)
        {
            DivergenceCalls++;
            return PendingDivergence ?? Task.FromResult(Divergence);
        }
    }

    private static GraphDecoration Deco(DecorationType type, string label, bool isLocal = false,
        string[]? remotes = null, GraphDecorationInput[]? siblings = null) => new()
        {
            RowIndex = 0,
            Type = type,
            Label = label,
            ColorIndex = 0,
            IsLocal = isLocal,
            RemotesOrNull = remotes,
            SiblingsOrNull = siblings,
        };

    private static GraphMenuTarget Target(IReadOnlyList<GraphMenuRef> refs, string? current = "develop",
        IReadOnlyList<string>? remotes = null, IReadOnlyList<GitObjectId>? multi = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? divergent = null) =>
        new(Sha, refs, current, remotes ?? ["origin"], multi ?? [], DivergentTags: divergent);

    /// <summary>The target for a right-click on <paramref name="clicked"/>: the row holds
    /// <paramref name="row"/> (just the label when none are given) and the clicked refs come from
    /// the label itself.</summary>
    private static GraphMenuTarget ClickedTarget(GraphDecoration clicked, params GraphDecoration[] row) =>
        new(Sha, GraphContextMenu.RefsForRow(row.Length > 0 ? row : [clicked], clicked, "develop"), "develop", ["origin"], [],
            GraphContextMenu.ClickedRefs(clicked));

    private static IReadOnlyList<GraphMenuRef> Refs(params GraphDecoration[] decos) =>
        GraphContextMenu.RefsForRow(decos, null, "develop");

    private static IReadOnlyList<Control> Children(MenuItem item) =>
        Assert.IsAssignableFrom<IEnumerable<Control>>(item.ItemsSource).ToList();

    private static List<string> Headers(IEnumerable<Control> items) =>
        items.OfType<MenuItem>().Select(m => m.Header?.ToString() ?? "").ToList();

    private static MenuItem Item(IEnumerable<Control> items, string header) =>
        items.OfType<MenuItem>().Single(m => m.Header?.ToString() == header);

    private static void Click(MenuItem item) => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

    private static IEnumerable<string> LeafHeaders(IEnumerable<Control> items)
    {
        foreach (var m in items.OfType<MenuItem>())
        {
            if (m.ItemsSource is IEnumerable<Control> children)
                foreach (var h in LeafHeaders(children))
                    yield return h;
            else
                yield return m.Header?.ToString() ?? "";
        }
    }

    [AvaloniaFact]
    public void Unlabelled_commit_has_no_ref_submenus_and_merges_by_sha()
    {
        var a = new RecordingActions();
        var items = GraphContextMenu.Build(Target([]), a);

        Assert.Equal("Checkout this commit (detached)", Headers(items)[0]);
        Assert.DoesNotContain(Headers(items), h => h.StartsWith("Rebase", StringComparison.Ordinal));
        Click(Item(items, "Merge 0123456 into current branch"));
        Assert.Equal([$"merge {Sha}"], a.Calls);
    }

    [AvaloniaFact]
    public void Local_and_remote_label_gives_one_submenu_with_the_remote_nested()
    {
        var a = new RecordingActions();
        var items = GraphContextMenu.Build(Target(Refs(Deco(DecorationType.LocalBranch, "main", true, ["origin"]))), a);

        Assert.Equal("main", Headers(items)[0]);
        Assert.IsType<Separator>(items[1]);
        Assert.Contains("origin/main", Headers(Children(Item(items, "main"))));
        Click(Item(items, "Merge main into current"));
        Click(Item(items, "Rebase current branch onto main"));
        Assert.Equal(["merge main", "rebase main"], a.Calls);
    }

    [AvaloniaFact]
    public void Both_checkouts_are_offered()
    {
        var a = new RecordingActions();
        var items = GraphContextMenu.Build(Target(Refs(Deco(DecorationType.LocalBranch, "main", true))), a);

        Click(Item(Children(Item(items, "main")), "Checkout main"));
        Click(Item(items, "Checkout this commit (detached)"));
        Assert.Equal(["checkout main", $"detached {Sha}"], a.Calls);
    }

    [AvaloniaFact]
    public void Clicked_label_refs_come_first_then_current_branch()
    {
        var feat = Deco(DecorationType.LocalBranch, "feat", true);
        var develop = Deco(DecorationType.LocalBranch, "develop", true);
        var tag = Deco(DecorationType.Tag, "v1");
        var remote = Deco(DecorationType.RemoteBranch, "zeta", false, ["origin"]);

        var byRow = GraphContextMenu.RefsForRow([tag, feat, remote, develop], null, "develop");
        Assert.Equal(["develop", "feat", "origin/zeta", "v1"], byRow.Select(r => r.DisplayName));

        var byTag = GraphContextMenu.RefsForRow([tag, feat, remote, develop], tag, "develop");
        Assert.Equal(["v1", "develop", "feat", "origin/zeta"], byTag.Select(r => r.DisplayName));
    }

    [AvaloniaFact]
    public void Folded_siblings_get_their_own_submenus()
    {
        var head = Deco(DecorationType.LocalBranch, "main", true, ["origin"],
            [new GraphDecorationInput(DecorationType.LocalBranch, "feat", IsLocal: true),
             new GraphDecorationInput(DecorationType.Tag, "v2")]);

        var items = GraphContextMenu.Build(Target(Refs(head)), new RecordingActions());

        Assert.Equal(["main", "feat", "v2 (tag)"], Headers(items).Take(3));
        Assert.Contains("origin/main", Headers(Children(Item(items, "main"))));
    }

    [AvaloniaFact]
    public void Head_label_gets_no_submenu()
    {
        var refs = Refs(Deco(DecorationType.Head, "HEAD"));
        Assert.Empty(refs);
    }

    [AvaloniaFact]
    public void No_header_appears_twice_anywhere_in_the_tree()
    {
        var refs = Refs(
            Deco(DecorationType.LocalBranch, "main", true, ["origin", "upstream"]),
            Deco(DecorationType.Tag, "v1"),
            Deco(DecorationType.Tag, "v2"));
        var items = GraphContextMenu.Build(Target(refs, remotes: ["origin", "upstream"], multi: [Sha, Other1, Other2]), new RecordingActions());

        var leaves = LeafHeaders(items).ToList();
        var perSubmenu = new HashSet<string> { "Copy branch name", "Copy tag name", "Delete…", "Merge into develop" };
        var duplicates = leaves.Where(h => !perSubmenu.Contains(h))
            .GroupBy(h => h).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        Assert.Empty(duplicates);

        Assert.Single(leaves, "Create branch here…");
        Assert.Single(leaves, "Create tag here…");
        Assert.Single(leaves, "Merge main into current");
        Assert.Equal(2, leaves.Count(h => h == "Merge into develop"));
        Assert.Single(leaves, h => h.StartsWith("Rebase ", StringComparison.Ordinal));
        foreach (var sub in items.OfType<MenuItem>().Take(3))
            Assert.Equal(Headers(Children(sub)).Distinct().Count(), Headers(Children(sub)).Count);
    }

    [AvaloniaFact]
    public void Merge_and_rebase_hidden_on_the_current_branch_commit()
    {
        var refs = Refs(Deco(DecorationType.LocalBranch, "develop", true), Deco(DecorationType.LocalBranch, "feat", true));
        var headers = LeafHeaders(GraphContextMenu.Build(Target(refs), new RecordingActions())).ToList();

        Assert.DoesNotContain(headers, h => h.StartsWith("Merge ", StringComparison.Ordinal));
        Assert.DoesNotContain(headers, h => h.StartsWith("Rebase ", StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public void Rebase_absent_without_a_branch_ref()
    {
        var headers = Headers(GraphContextMenu.Build(Target(Refs(Deco(DecorationType.Tag, "v1"))), new RecordingActions()));

        Assert.DoesNotContain(headers, h => h.StartsWith("Rebase ", StringComparison.Ordinal));
        Assert.Contains("Merge 0123456 into current branch", headers);
    }

    [AvaloniaFact]
    public void Remote_submenu_checks_out_tracking_and_deletes_on_that_remote()
    {
        var a = new RecordingActions();
        var items = GraphContextMenu.Build(Target(Refs(Deco(DecorationType.RemoteBranch, "feat", false, ["origin"]))), a);

        var sub = Children(Item(items, "origin/feat"));
        Click(Item(sub, "Checkout origin/feat as a new branch"));
        Click(Item(sub, "Delete…"));
        Click(Item(sub, "Copy branch name"));
        Assert.Equal(["tracking feat origin/feat", "delete-remote origin feat", "copy origin/feat"], a.Calls);
    }

    [AvaloniaFact]
    public void Local_submenu_renames_deletes_and_copies()
    {
        var a = new RecordingActions();
        var items = GraphContextMenu.Build(Target(Refs(Deco(DecorationType.LocalBranch, "feat", true))), a);

        var sub = Children(Item(items, "feat"));
        Click(Item(sub, "Rename…"));
        Click(Item(sub, "Delete local…"));
        Click(Item(sub, "Copy branch name"));
        Assert.Equal(["rename feat", "delete-local feat", "copy feat"], a.Calls);
    }

    [AvaloniaFact]
    public void Local_submenu_offers_push_and_create_pull_request()
    {
        var a = new RecordingActions();
        var items = GraphContextMenu.Build(Target(Refs(Deco(DecorationType.LocalBranch, "feat", true))), a);

        var sub = Children(Item(items, "feat"));
        Assert.Equal(["Checkout feat", "Push and create pull request…", "Rename…"], Headers(sub).Take(3));
        Click(Item(sub, "Push and create pull request…"));
        Assert.Equal(["push-pr feat"], a.Calls);
    }

    [AvaloniaFact]
    public void Remote_submenu_offers_create_pull_request()
    {
        var a = new RecordingActions();
        var items = GraphContextMenu.Build(Target(Refs(Deco(DecorationType.RemoteBranch, "feat", false, ["origin", "fork"]))), a);

        var sub = Children(Item(items, "fork/feat"));
        Assert.DoesNotContain("Push and create pull request…", Headers(sub));
        Click(Item(sub, "Create pull request…"));
        Assert.Equal(["pr fork feat"], a.Calls);
    }

    [AvaloniaFact]
    public void No_pull_request_items_without_remotes()
    {
        var local = GraphContextMenu.Build(
            Target(Refs(Deco(DecorationType.LocalBranch, "feat", true)), remotes: []), new RecordingActions());
        var remote = GraphContextMenu.Build(
            Target(Refs(Deco(DecorationType.RemoteBranch, "feat", false, ["origin"])), remotes: []), new RecordingActions());

        Assert.DoesNotContain(LeafHeaders(local), h => h.Contains("pull request", StringComparison.Ordinal));
        Assert.DoesNotContain(LeafHeaders(remote), h => h.Contains("pull request", StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public void Nested_remote_submenu_has_no_pull_request_item()
    {
        var items = GraphContextMenu.Build(
            Target(Refs(Deco(DecorationType.LocalBranch, "main", true, ["origin"]))), new RecordingActions());

        var nested = Children(Item(Children(Item(items, "main")), "origin/main"));

        Assert.DoesNotContain(Headers(nested), h => h.Contains("pull request", StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public void Tag_submenu_pushes_to_each_configured_remote_and_deletes()
    {
        var a = new RecordingActions();
        var items = GraphContextMenu.Build(Target(Refs(Deco(DecorationType.Tag, "v1")), remotes: ["origin", "upstream"]), a);

        var sub = Children(Item(items, "v1 (tag)"));
        Assert.Equal(["Push v1 to origin", "Push v1 to upstream", "Delete tag v1", "Copy tag name"], Headers(sub));
        Assert.IsType<Separator>(sub[2]);
        foreach (var m in sub.OfType<MenuItem>())
            Click(m);
        Assert.Equal(["push-tag v1 origin", "push-tag v1 upstream", "delete-tag v1", "copy v1"], a.Calls);
    }

    [AvaloniaFact]
    public void A_divergent_tag_submenu_offers_replace_with_remote_first()
    {
        var a = new RecordingActions();
        var divergent = new Dictionary<string, IReadOnlyList<string>> { ["v1"] = ["origin"] };
        var items = GraphContextMenu.Build(Target(Refs(Deco(DecorationType.Tag, "v1")), divergent: divergent), a);

        var sub = Children(Item(items, "v1 (tag)"));
        Assert.Equal(["Replace with remote", "Push v1 to origin", "Delete tag v1", "Copy tag name"], Headers(sub));
        Assert.IsType<Separator>(sub[1]);
        Assert.IsType<Separator>(sub[3]);
        Click(Item(sub, "Replace with remote"));
        Assert.Equal(["replace-tag v1 origin"], a.Calls);
    }

    [AvaloniaFact]
    public void A_tag_divergent_on_two_remotes_offers_one_item_per_remote()
    {
        var a = new RecordingActions();
        var divergent = new Dictionary<string, IReadOnlyList<string>> { ["v1"] = ["origin", "upstream"] };
        var items = GraphContextMenu.Build(
            Target(Refs(Deco(DecorationType.Tag, "v1")), remotes: ["origin", "upstream"], divergent: divergent), a);

        var sub = Children(Item(items, "v1 (tag)"));
        Assert.Equal(
            ["Replace with origin", "Replace with upstream", "Push v1 to origin", "Push v1 to upstream", "Delete tag v1", "Copy tag name"],
            Headers(sub));
        Click(Item(sub, "Replace with upstream"));
        Assert.Equal(["replace-tag v1 upstream"], a.Calls);
    }

    [AvaloniaFact]
    public void A_matching_tag_submenu_is_unchanged()
    {
        var divergent = new Dictionary<string, IReadOnlyList<string>> { ["other"] = ["origin"] };
        var items = GraphContextMenu.Build(
            Target(Refs(Deco(DecorationType.Tag, "v1")), remotes: ["origin", "upstream"], divergent: divergent), new RecordingActions());

        var sub = Children(Item(items, "v1 (tag)"));
        Assert.Equal(["Push v1 to origin", "Push v1 to upstream", "Delete tag v1", "Copy tag name"], Headers(sub));
        Assert.IsType<Separator>(sub[2]);
    }

    [AvaloniaFact]
    public void A_divergent_tag_without_remotes_still_leads_with_its_replacement_and_one_separator()
    {
        var divergent = new Dictionary<string, IReadOnlyList<string>> { ["v1"] = ["origin"] };
        var items = GraphContextMenu.Build(
            Target(Refs(Deco(DecorationType.Tag, "v1")), remotes: [], divergent: divergent), new RecordingActions());

        var sub = Children(Item(items, "v1 (tag)"));
        Assert.Equal(["Replace with remote", "Delete tag v1", "Copy tag name"], Headers(sub));
        Assert.IsType<Separator>(sub[1]);
        Assert.Equal(5, sub.Count);
    }

    [AvaloniaFact]
    public void Tag_submenu_copies_tag_name()
    {
        var a = new RecordingActions();
        var items = GraphContextMenu.Build(Target(Refs(Deco(DecorationType.Tag, "v1")), remotes: []), a);

        var sub = Children(Item(items, "v1 (tag)"));
        Assert.Equal("Copy tag name", Assert.IsType<MenuItem>(sub[^1]).Header);
        Assert.IsType<Separator>(sub[^2]);
        Click(Item(sub, "Copy tag name"));
        Assert.Equal(["copy v1"], a.Calls);
    }

    [AvaloniaFact]
    public void Local_submenu_nests_each_same_name_remote_with_merge_and_delete()
    {
        var a = new RecordingActions();
        var items = GraphContextMenu.Build(Target(Refs(Deco(DecorationType.LocalBranch, "main", true, ["origin", "upstream"])),
            remotes: ["origin", "upstream"]), a);

        Assert.DoesNotContain(Headers(items), h => h.EndsWith("/main", StringComparison.Ordinal));
        var main = Children(Item(items, "main"));
        Assert.Equal(["Checkout main", "Push and create pull request…", "Rename…", "Delete local…", "origin/main", "upstream/main", "Copy branch name"], Headers(main));
        Assert.IsType<Separator>(main[^2]);
        foreach (var remote in new[] { "origin", "upstream" })
            Assert.Equal(["Merge into develop", "Delete…"], Headers(Children(Item(main, $"{remote}/main"))));

        Click(Item(Children(Item(main, "upstream/main")), "Merge into develop"));
        Assert.Equal(["merge upstream/main"], a.Calls);
    }

    [AvaloniaFact]
    public void Nested_remote_merge_hidden_on_current_branch_row()
    {
        var deco = Deco(DecorationType.LocalBranch, "main", true, ["origin"]);
        var onMain = GraphContextMenu.Build(Target(GraphContextMenu.RefsForRow([deco], null, "main"), current: "main"), new RecordingActions());
        var detached = GraphContextMenu.Build(Target(GraphContextMenu.RefsForRow([deco], null, null), current: null), new RecordingActions());

        foreach (var items in new[] { onMain, detached })
            Assert.Equal(["Delete…"], Headers(Children(Item(Children(Item(items, "main")), "origin/main"))));
    }

    [AvaloniaFact]
    public void Nested_remote_delete_calls_DeleteRemote_for_that_remote()
    {
        var a = new RecordingActions();
        var items = GraphContextMenu.Build(Target(Refs(Deco(DecorationType.LocalBranch, "main", true, ["origin", "upstream"])),
            remotes: ["origin", "upstream"]), a);

        Click(Item(Children(Item(Children(Item(items, "main")), "upstream/main")), "Delete…"));
        Assert.Equal(["delete-remote upstream main"], a.Calls);
    }

    [AvaloniaFact]
    public void Remote_only_label_offers_merge_into_current()
    {
        var a = new RecordingActions();
        var refs = Refs(Deco(DecorationType.RemoteBranch, "feat", false, ["origin"]));
        var items = GraphContextMenu.Build(Target(refs), a);

        var sub = Children(Item(items, "origin/feat"));
        Assert.Equal(["Checkout origin/feat as a new branch", "Merge into develop", "Create pull request…", "Delete…", "Copy branch name"], Headers(sub));
        Click(Item(sub, "Merge into develop"));
        Assert.Equal(["merge origin/feat"], a.Calls);

        var detached = GraphContextMenu.Build(Target(refs, current: null), a);
        Assert.DoesNotContain(Headers(Children(Item(detached, "origin/feat"))), h => h.StartsWith("Merge ", StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public void Merge_into_current_trims_a_long_current_branch_name()
    {
        var current = "feature/" + new string('x', BranchMenu.MenuNameMaxChars + 20);
        var expected = $"Merge into {BranchMenu.TruncateBranchLabelForMenu(current)}";
        var remoteOnly = GraphContextMenu.Build(Target(Refs(Deco(DecorationType.RemoteBranch, "feat", false, ["origin"])), current: current),
            new RecordingActions());
        var nested = GraphContextMenu.Build(Target(Refs(Deco(DecorationType.LocalBranch, "main", true, ["origin"])), current: current),
            new RecordingActions());

        Assert.Contains(expected, Headers(Children(Item(remoteOnly, "origin/feat"))));
        Assert.Equal([expected, "Delete…"], Headers(Children(Item(Children(Item(nested, "main")), "origin/main"))));
    }

    [AvaloniaFact]
    public void Copy_submenu_copies_sha_short_sha_and_message()
    {
        var a = new RecordingActions();
        var items = GraphContextMenu.Build(Target([]), a);

        Assert.IsType<MenuItem>(items[^1]);
        foreach (var m in Children(Item(items, "Copy")).OfType<MenuItem>())
            Click(m);
        Assert.Equal([$"copy {Sha}", "copy 0123456", $"copy-message {Sha}"], a.Calls);
    }

    [AvaloniaFact]
    public void Clicked_local_label_gets_direct_copy_branch_name()
    {
        var a = new RecordingActions();
        var items = GraphContextMenu.Build(ClickedTarget(Deco(DecorationType.LocalBranch, "main", true, ["origin"])), a);

        Assert.Equal(["Copy branch name", "Copy"], Headers(items).TakeLast(2));
        Click(Item(items, "Copy branch name"));
        Assert.Equal(["copy main"], a.Calls);
    }

    [AvaloniaFact]
    public void Clicked_stacked_label_copies_its_own_branch_not_a_sibling()
    {
        var head = Deco(DecorationType.LocalBranch, "main", true, ["origin"],
            [new GraphDecorationInput(DecorationType.LocalBranch, "feat", IsLocal: true),
             new GraphDecorationInput(DecorationType.Tag, "v2")]);
        var a = new RecordingActions();
        var items = GraphContextMenu.Build(ClickedTarget(head), a);

        Assert.Single(Headers(items), "Copy branch name");
        Click(Item(items, "Copy branch name"));
        Assert.Equal(["copy main"], a.Calls);
    }

    [AvaloniaFact]
    public void Clicked_sibling_copies_that_sibling()
    {
        var head = Deco(DecorationType.LocalBranch, "main", true, ["origin"],
            [new GraphDecorationInput(DecorationType.LocalBranch, "feat", IsLocal: true)]);
        var featRow = Deco(DecorationType.LocalBranch, "feat", true);
        var a = new RecordingActions();
        var items = GraphContextMenu.Build(ClickedTarget(featRow, head), a);

        Assert.Equal(["feat", "main"], Headers(items).Take(2));
        Assert.Single(Headers(items), "Copy branch name");
        Click(Item(items, "Copy branch name"));
        Assert.Equal(["copy feat"], a.Calls);
    }

    [AvaloniaFact]
    public void Clicked_remote_label_copies_remote_qualified_name()
    {
        var a = new RecordingActions();
        var items = GraphContextMenu.Build(ClickedTarget(Deco(DecorationType.RemoteBranch, "feat", false, ["origin"])), a);

        Assert.Single(Headers(items), "Copy branch name");
        Click(Item(items, "Copy branch name"));
        Assert.Equal(["copy origin/feat"], a.Calls);
    }

    [AvaloniaFact]
    public void Clicked_remote_label_without_known_remote_copies_bare_name()
    {
        var a = new RecordingActions();
        var items = GraphContextMenu.Build(ClickedTarget(Deco(DecorationType.RemoteBranch, "feat", false)), a);

        Assert.Single(Headers(items), "Copy branch name");
        Click(Item(items, "Copy branch name"));
        Assert.Equal(["copy feat"], a.Calls);
    }

    [AvaloniaFact]
    public void Clicked_multi_remote_label_gets_one_item_per_remote()
    {
        var a = new RecordingActions();
        var items = GraphContextMenu.Build(ClickedTarget(Deco(DecorationType.RemoteBranch, "feat", false, ["origin", "fork"])), a);

        Assert.Equal(["Copy origin/feat", "Copy fork/feat", "Copy"], Headers(items).TakeLast(3));
        Assert.DoesNotContain("Copy branch name", Headers(items));
        Click(Item(items, "Copy origin/feat"));
        Click(Item(items, "Copy fork/feat"));
        Assert.Equal(["copy origin/feat", "copy fork/feat"], a.Calls);
    }

    [AvaloniaFact]
    public void Clicked_tag_label_gets_direct_copy_tag_name()
    {
        var a = new RecordingActions();
        var items = GraphContextMenu.Build(ClickedTarget(Deco(DecorationType.Tag, "v1")), a);

        Assert.Equal(["Copy tag name", "Copy"], Headers(items).TakeLast(2));
        Click(Item(items, "Copy tag name"));
        Assert.Equal(["copy v1"], a.Calls);
    }

    [AvaloniaFact]
    public void Row_click_and_head_label_get_no_direct_copy_item()
    {
        var head = Deco(DecorationType.Head, "HEAD");
        Assert.Empty(GraphContextMenu.ClickedRefs(head));
        Assert.Empty(GraphContextMenu.ClickedRefs(null));

        var row = Deco(DecorationType.LocalBranch, "main", true, ["origin"]);
        var targets = new[]
        {
            Target(Refs(row)),
            new GraphMenuTarget(Sha, Refs(row, head), "develop", ["origin"], [], GraphContextMenu.ClickedRefs(head)),
        };
        foreach (var t in targets)
        {
            var headers = Headers(GraphContextMenu.Build(t, new RecordingActions()));
            Assert.DoesNotContain(headers, h => h.StartsWith("Copy ", StringComparison.Ordinal));
            Assert.Single(headers, "Copy");
        }
    }

    [AvaloniaFact]
    public void Long_remote_names_are_trimmed_with_tooltip()
    {
        var name = new string('a', BranchMenu.MenuNameMaxChars + 10);
        var a = new RecordingActions();
        var items = GraphContextMenu.Build(ClickedTarget(Deco(DecorationType.RemoteBranch, name, false, ["origin", "fork"])), a);

        var full = $"origin/{name}";
        var leaf = Item(items, $"Copy {BranchMenu.TruncateBranchLabelForMenu(full)}");
        Assert.NotEqual($"Copy {full}", leaf.Header?.ToString());
        Assert.Equal(full, ToolTip.GetTip(leaf));
        Click(leaf);
        Assert.Equal([$"copy {full}"], a.Calls);
    }

    [AvaloniaFact]
    public void Multi_select_adds_cherry_pick_and_revert_for_selection()
    {
        var a = new RecordingActions();
        var single = Headers(GraphContextMenu.Build(Target([]), a));
        Assert.DoesNotContain(single, h => h.Contains("selected", StringComparison.Ordinal));

        var items = GraphContextMenu.Build(Target([], multi: [Sha, Other1, Other2]), a);
        Click(Item(items, "Cherry-pick 3 selected (oldest first)"));
        Click(Item(items, "Revert 3 selected"));
        Assert.Equal(["cherry-pick 3", "revert 3"], a.Calls);
    }

    [AvaloniaFact]
    public void Reset_submenu_offers_three_modes()
    {
        var a = new RecordingActions();
        var items = GraphContextMenu.Build(Target([]), a);

        foreach (var m in Children(Item(items, "Reset current branch to here")).OfType<MenuItem>())
            Click(m);
        Assert.Equal(["reset Soft", "reset Mixed", "reset Hard"], a.Calls);
    }

    [AvaloniaFact]
    public void Long_ref_name_is_trimmed_with_full_name_tooltip()
    {
        var longName = new string('x', 40);
        var a = new RecordingActions();
        var items = GraphContextMenu.Build(Target(Refs(Deco(DecorationType.LocalBranch, longName, true))), a);

        var sub = items.OfType<MenuItem>().First();
        var header = sub.Header?.ToString();
        Assert.NotNull(header);
        Assert.EndsWith("…", header);
        Assert.True(header.Length <= BranchMenu.MenuNameMaxChars);
        Assert.Equal(longName, ToolTip.GetTip(sub));

        Click((MenuItem)Children(sub)[0]);
        Assert.Equal([$"checkout {longName}"], a.Calls);
    }

    [Fact]
    public void TruncateBranchLabelForMenu_preserves_short_names_and_ellipsizes_long_ones()
    {
        Assert.Equal("main", BranchMenu.TruncateBranchLabelForMenu("main"));
        var exact = new string('a', BranchMenu.MenuNameMaxChars);
        Assert.Equal(exact, BranchMenu.TruncateBranchLabelForMenu(exact));
        var oneOver = new string('b', BranchMenu.MenuNameMaxChars + 1);
        Assert.Equal(oneOver[..(BranchMenu.MenuNameMaxChars - 1)] + "…", BranchMenu.TruncateBranchLabelForMenu(oneOver));
    }

    [AvaloniaFact]
    public async Task Divergence_items_are_inserted_when_branch_submenu_opens()
    {
        var a = new RecordingActions { Divergence = [new MenuItem { Header = "Push 2 commit(s) to origin" }] };
        var refs = Refs(Deco(DecorationType.LocalBranch, "main", true));
        var sub = GraphContextMenu.Build(Target(refs), a).OfType<MenuItem>().First();

        sub.IsSubMenuOpen = true;
        await GraphContextMenu.LoadDivergenceAsync(sub, refs[0], a);
        await GraphContextMenu.LoadDivergenceAsync(sub, refs[0], a);

        Assert.Equal(1, a.DivergenceCalls);
        Assert.Equal(["Checkout main", "Push 2 commit(s) to origin", "Push and create pull request…", "Rename…"], Headers(Children(sub)).Take(4));
    }

    [AvaloniaFact]
    public async Task Divergence_items_wait_for_the_next_open_when_submenu_closed_first()
    {
        var pending = new TaskCompletionSource<IReadOnlyList<Control>>();
        var a = new RecordingActions { PendingDivergence = pending.Task };
        var refs = Refs(Deco(DecorationType.LocalBranch, "main", true));
        var sub = GraphContextMenu.Build(Target(refs), a).OfType<MenuItem>().First();

        sub.IsSubMenuOpen = true;
        var first = GraphContextMenu.LoadDivergenceAsync(sub, refs[0], a);
        sub.IsSubMenuOpen = false;
        pending.SetResult([new MenuItem { Header = "Push 2 commit(s) to origin" }]);
        await first;
        Assert.DoesNotContain("Push 2 commit(s) to origin", Headers(Children(sub)));

        sub.IsSubMenuOpen = true;
        await GraphContextMenu.LoadDivergenceAsync(sub, refs[0], a);

        Assert.Equal(1, a.DivergenceCalls);
        Assert.Equal(["Checkout main", "Push 2 commit(s) to origin", "Push and create pull request…", "Rename…"], Headers(Children(sub)).Take(4));
    }

    [AvaloniaFact]
    public async Task Divergence_items_still_follow_local_checkout()
    {
        var a = new RecordingActions { Divergence = [new MenuItem { Header = "Push 2 commit(s) to origin" }] };
        var refs = Refs(Deco(DecorationType.LocalBranch, "main", true, ["origin"]));
        var sub = GraphContextMenu.Build(Target(refs), a).OfType<MenuItem>().First();

        sub.IsSubMenuOpen = true;
        await GraphContextMenu.LoadDivergenceAsync(sub, refs[0], a);

        Assert.Equal(["Checkout main", "Push 2 commit(s) to origin", "Push and create pull request…", "Rename…", "Delete local…", "origin/main", "Copy branch name"],
            Headers(Children(sub)));
        Assert.Equal(["Merge into develop", "Delete…"], Headers(Children(Item(Children(sub), "origin/main"))));
    }

    [AvaloniaFact]
    public void Separators_never_lead_trail_or_double()
    {
        var cases = new[]
        {
            Target([]),
            Target(Refs(Deco(DecorationType.LocalBranch, "develop", true))),
            Target(Refs(Deco(DecorationType.Tag, "v1")), remotes: []),
        };
        foreach (var t in cases)
        {
            var items = GraphContextMenu.Build(t, new RecordingActions());
            Assert.IsNotType<Separator>(items[0]);
            Assert.IsNotType<Separator>(items[^1]);
            for (var i = 1; i < items.Count; i++)
                Assert.False(items[i] is Separator && items[i - 1] is Separator);
        }
    }
}
