// The merge row's other buttons of an open pull request's Conversation: Checkout Locally, Close or Reopen, and Copy
// link. Ported from PRDetailView.swift at 76522de: PRActionsCard's otherButtons 5856, checkoutWay 4965, the unavailable
// checkout's line (actionsCard 4946, gitHubMergeCard 5241), confirmSetOpen 5961 and checkout 5980; the checkout write is
// RepoSession.swift's checkoutPullRequest (6405-6414, RepoTabSession.CheckoutPullRequestAsync). Differences from the Mac:
// - The buttons sit in PrMergeBox.Trailing (the merge card of every layout), the unavailable checkout's reason in its
//   RowNote.
// - Checkout Locally checks out pr/<n> as the Mac does (an existing branch at the head, or at another commit after
//   "`pr/<n>` already exists"; else fetched from the code host's remote and checked out), with the local changes as
//   every other Windows checkout takes them (CheckoutFlow: the AutoStash preference, asking when it says so, carried
//   otherwise: git refuses a checkout they conflict with, so nothing is lost). The Mac's checkout carries them without
//   asking.
// - Copy link (the pull request's web page as the client builds it, onto the clipboard) is a Windows addition the plan
//   asks for; the header already has Open on the host.
// - Host strings shown (the reason, branch names in dialogs) go through DisplayText.Sanitize / DialogText. A click
//   shows at once; the host write goes through PullRequestPage.Perform and the git write through the session, both off
//   the UI thread. UI thread.
// Resolve with AI and Resolve manually (M11 task 13.1; PRActionsCard's resolveControls 5876-5915, resolveBlocked
// 5844-5874, resolve(withAI:) 5917-5927 and resolveTitle 5862-5864 in PRDetailView.swift at d4ecc67): the controls are
// made here and shown by PrMergeBox in the red conflicts box of every layout (PrMergeBox.ResolveControls). Both merge
// the base into the head branch here (RepoTabSession.ResolvePullRequestConflicts) and open the conflict editor, the AI
// one with Suggest All once the file loaded; while one cannot start both are off with the reason under them, and the
// running merge shows there from the click's frame. Windows: they follow the session's running operations, operation
// state and status as they change (RunningChanged, OperationStateChanged, Loaded), not only the page's refreshes; the
// Resolve with AI button is an AIHookButton (QA seam `pr-resolve-ai`), off with the set-up hint until a provider is set
// up, and hidden while Show AI features is off, as on the Mac.
using System.Globalization;
using Histq.App.AI;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Sidebar;
using Histq.App.Support;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Histq.App.Hosting;

/// <summary>
/// Checkout Locally, Close or Reopen (confirmed) and Copy link of the tab's open pull request, in the merge card's
/// <see cref="PrMergeBox.Trailing"/>. <see cref="Show"/> with the detail before the merge box's own Show at every
/// refresh of the Conversation. UI thread.
/// </summary>
internal sealed class PrActionsCard
{
    private const string LaptopGlyph = "";
    private const string CloseGlyph = "";
    private const string ReopenGlyph = "";
    private const string LinkGlyph = "";
    private const string MergeGlyph = "";

    private readonly RepoTabSession _session;
    private readonly WindowManager _manager;
    private readonly Action _changed;
    private readonly PrMergeBox _merge;
    private readonly Button _checkout;
    private readonly Button _setOpen;
    private readonly FontIcon _setOpenIcon;
    private readonly Button _copy;

    // Resolve with AI / Resolve manually, in the conflicts box (PrMergeBox.ResolveControls).
    private readonly StackPanel _resolve;
    private readonly AIHookButton _resolveAI;
    private readonly Button _resolveManual;
    private readonly StackPanel _resolveNote;
    private readonly ProgressRing _resolveSpinner;
    private readonly TextBlock _resolveText;
    private readonly Action _onSessionChanged;
    private readonly Action<Graph.GraphData> _onLoaded;

    private PullRequestDetail? _detail;
    private bool _released;

    /// <param name="changed">The view's refresh (after a change the page model raises nothing for: the action
    /// error).</param>
    public PrActionsCard(RepoTabSession session, WindowManager manager, PrMergeBox merge, Action changed)
    {
        _session = session;
        _manager = manager;
        _merge = merge;
        _changed = changed;

        _checkout = PrUi.TextButton("Checkout Locally");
        _checkout.Content = Label(new FontIcon { Glyph = LaptopGlyph, FontSize = 12 }, "Checkout Locally");
        _checkout.Click += (_, _) => Checkout();

        _setOpenIcon = new FontIcon { Glyph = CloseGlyph, FontSize = 12 };
        _setOpen = PrUi.TextButton("");
        _setOpen.Content = Label(_setOpenIcon, "");
        _setOpen.Click += (_, _) => ConfirmSetOpen();

        _copy = PrUi.CircleButton(new FontIcon { Glyph = LinkGlyph, FontSize = 13, Opacity = 0.6 });
        _copy.Click += (_, _) => CopyLink();

        foreach (Button button in new[] { _checkout, _setOpen, _copy })
        {
            button.Visibility = Visibility.Collapsed;
            merge.Trailing.Children.Add(button);
        }

        _resolveAI = new AIHookButton(
            "Resolve with AI", "", "pr-resolve-ai", () => Resolve(withAI: true), AIHookButton.SparklesGlyph);
        _resolveManual = PrUi.TextButton("Resolve manually");
        _resolveManual.Content = Label(new FontIcon { Glyph = MergeGlyph, FontSize = 12 }, "Resolve manually");
        _resolveManual.Click += (_, _) => Resolve(withAI: false);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(_resolveAI);
        buttons.Children.Add(_resolveManual);
        _resolveSpinner = PrUi.Spinner();
        _resolveText = new TextBlock { FontSize = 12, Opacity = 0.6, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        _resolveNote = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Visibility = Visibility.Collapsed };
        _resolveNote.Children.Add(_resolveSpinner);
        _resolveNote.Children.Add(_resolveText);
        _resolve = new StackPanel { Spacing = 6 };
        _resolve.Children.Add(buttons);
        _resolve.Children.Add(_resolveNote);
        merge.ResolveControls = _resolve;
        _onSessionChanged = UpdateResolve;
        _onLoaded = _ => UpdateResolve();
        session.RunningChanged += _onSessionChanged;
        session.OperationStateChanged += _onSessionChanged;
        session.Loaded += _onLoaded;
    }

    /// <summary>Another pull request opens.</summary>
    public void Reset() => _detail = null;

    /// <summary>The view leaves for good.</summary>
    public void Release()
    {
        _released = true;
        _session.RunningChanged -= _onSessionChanged;
        _session.OperationStateChanged -= _onSessionChanged;
        _session.Loaded -= _onLoaded;
        _resolveAI.Release();
    }

    /// <summary>Shows the buttons of <paramref name="detail"/> (pull request <paramref name="number"/>): Checkout Locally
    /// (off, with the reason under the row, when the provider cannot fetch its head), Close or Reopen unless merged
    /// (Reopen where the provider reopens), Copy link while the client builds the page's URL.</summary>
    public void Show(PullRequestDetail detail, int number)
    {
        if (_released)
            return;
        _detail = detail;
        HostingStore store = _session.Hosting;
        HostingKind kind = store.Kind;
        string noun = kind.PullRequestNoun.ToLowerInvariant();
        string branch = BranchOf(number);
        PullRequestAction? busy = _session.PullDetail.Busy.GetValueOrDefault(number);

        HostedCheckout? way = store.Api?.Client.Checkout(detail.Pull);
        string help = way switch
        {
            HostedCheckout.Ref named => $"Fetch {DisplayText.Sanitize(named.Name)} into the branch {branch} and check it out",
            HostedCheckout.Branch other =>
                $"Fetch {DisplayText.Sanitize(other.Remote)}/{DisplayText.Sanitize(other.Name)} into the branch {branch} and check it out",
            HostedCheckout.Unavailable unavailable => DisplayText.Sanitize(unavailable.Reason),
            _ => $"Fetch the {noun}'s head into the branch {branch} and check it out",
        };
        _checkout.Visibility = Visibility.Visible;
        _checkout.IsEnabled = way is not HostedCheckout.Unavailable;
        ToolTipService.SetToolTip(_checkout, help);
        _merge.RowNote.Text = way is HostedCheckout.Unavailable reason ? DisplayText.Sanitize(reason.Reason) : "";
        _merge.RowNote.Visibility = way is HostedCheckout.Unavailable ? Visibility.Visible : Visibility.Collapsed;

        bool open = detail.IsOpen;
        bool setOpen = !detail.IsMerged && (open || store.Offers(HostingCapabilities.Reopen));
        _setOpen.Visibility = setOpen ? Visibility.Visible : Visibility.Collapsed;
        if (setOpen)
        {
            PrPageWords words = detail.Layout.Words;
            string title = open ? words.Close ?? $"Close {TitleNoun(kind)}" : words.Reopen ?? $"Reopen {TitleNoun(kind)}";
            PrUi.SetTitle(_setOpen, title);
            _setOpenIcon.Glyph = open ? CloseGlyph : ReopenGlyph;
            _setOpenIcon.Foreground = PaletteResources.Brush(open ? "DiffRemovedSignBrush" : "DiffAddedSignBrush");
            _setOpen.IsEnabled = busy is null;
        }

        bool copies = store.WebUrl(new HostedWebTarget.PullRequest(number)) is not null;
        _copy.Visibility = copies ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(_copy, $"Copy the {noun}'s link");
        AutomationProperties.SetName(_copy, $"Copy the {noun}'s link");
        UpdateResolve();
    }

    /// <summary>The Resolve buttons' state (resolveControls): off with the reason under them while they cannot start,
    /// the running merge with its spinner from its click on. With a refused status (<see cref="WorkingStatus.Refusal"/>)
    /// they stay on under its reason, since the session reads it again before it merges. UI thread.</summary>
    private void UpdateResolve()
    {
        if (_released || _detail is not { } detail)
            return;
        HostedPullRequest pull = detail.Pull;
        string @base = DisplayText.Sanitize(pull.Base.Ref);
        string head = DisplayText.Sanitize(pull.Head.Ref);
        bool resolving = _session.IsRunning(RepoTabSession.ResolveTitle(pull.Base.Ref, pull.Head.Ref));
        string? blocked = resolving ? $"Merging {@base} into {head}…" : ResolveBlocked(pull);
        GitError? refusal = _session.ShownStatus?.Refusal;
        string merge = refusal is null ? "Merge" : "Read the changes again, then merge";
        _resolveAI.Help = $"{merge} {@base} into {head} here, then suggest resolutions with AI";
        _resolveAI.Unavailable = blocked;
        _resolveManual.IsEnabled = blocked is null;
        ToolTipService.SetToolTip(_resolveManual, blocked ?? $"{merge} {@base} into {head} here and open the conflict editor");
        string? note = blocked ?? (refusal is null ? null : "Histq couldn't read the changes: " + refusal.StderrTail);
        _resolveText.Text = note ?? "";
        _resolveNote.Visibility = note is null ? Visibility.Collapsed : Visibility.Visible;
        PrUi.SetSpinner(_resolveSpinner, resolving);
    }

    /// <summary>Why Resolve cannot start now; null when it can, or when the status is refused (resolveBlocked). The merge
    /// needs the head branch from the code host's remote (a fork's lives elsewhere, and a branch of the same name here
    /// would be the wrong one), a clean tree, no operation in progress and nothing else running (another resolve, or a
    /// write its checks would miss).</summary>
    private string? ResolveBlocked(HostedPullRequest pull)
    {
        if (_session.Hosting.Api?.Remote is null)
            return $"No remote of this repository is on {HostingStore.KindName(_session.Hosting.Kind)}";
        string? headOwner = pull.Head.Label?.Split(':')[0];
        if (headOwner is null || !string.Equals(headOwner, pull.Base.Label?.Split(':')[0], StringComparison.Ordinal))
            return "The branch is in a fork: resolve its conflicts there";
        if (_session.FirstRunningTitle is { } other)
            return $"Waiting for {DisplayText.Sanitize(other)} to finish";
        if (_session.OperationState is { IsOperationInProgress: true })
            return "A merge, rebase, cherry-pick or revert is in progress: finish or abort it first";
        if (_session.ShownStatus is not { } status)
            return "Reading the working tree…";
        if (status.Conflicted.Count > 0 || status.Staged.Count > 0 || status.Unstaged.Count > 0)
            return "Commit or stash the uncommitted changes first";
        return null;
    }

    /// <summary>The Resolve buttons' click (and the AI one's QA seam): checks again, since a seam or a second click may
    /// come after the update that enabled it. It never asks: only the refs read after the session's fetch tell a local
    /// head branch that is just behind (fast-forwarded) from one with commits of its own (refused), and the session
    /// checks the tree again then (resolve(withAI:)), also after a refused status: it goes on when the repository is
    /// repaired, else it says why not.</summary>
    private void Resolve(bool withAI)
    {
        if (_released || _detail is not { } detail)
            return;
        HostedPullRequest pull = detail.Pull;
        if (_session.IsRunning(RepoTabSession.ResolveTitle(pull.Base.Ref, pull.Head.Ref)) || ResolveBlocked(pull) is not null
            || _session.Hosting.Api?.Remote is not { } remote)
        {
            return;
        }

        _session.ResolvePullRequestConflicts(pull.Head.Ref, pull.Base.Ref, remote, pull.Number, withAI, _resolve.XamlRoot);
        UpdateResolve();
    }

    /// <summary>An icon and a title for a capsule button (PrUi.SetTitle changes its title).</summary>
    private static StackPanel Label(FontIcon icon, string title)
    {
        icon.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        label.Children.Add(icon);
        label.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center });
        return label;
    }

    /// <summary><c>pr/&lt;number&gt;</c>, the local branch Checkout Locally makes.</summary>
    private static string BranchOf(int number) => "pr/" + number.ToString(CultureInfo.InvariantCulture);

    /// <summary>"Pull Request", "Merge Request" (Swift's capitalized: every word).</summary>
    private static string TitleNoun(HostingKind kind) =>
        CultureInfo.InvariantCulture.TextInfo.ToTitleCase(kind.PullRequestNoun.ToLowerInvariant());

    /// <summary>
    /// Checks out <c>pr/&lt;n&gt;</c> (checkout): fetched from the repository's remote when it does not exist yet;
    /// checked out as it is when it already points at the pull request's head; otherwise never overwritten (it may hold
    /// local commits), and the existing branch is offered instead. Nothing while a checkout runs.
    /// </summary>
    private async void Checkout()
    {
        try
        {
            if (_detail is not { } detail || _released || _session.CheckingOut is not null)
                return;
            HostedPullRequest pull = detail.Pull;
            int number = pull.Number;
            string branch = BranchOf(number);
            HostingStore store = _session.Hosting;
            HostingKind kind = store.Kind;
            var api = store.Api;
            HostedCheckout? way = api?.Client.Checkout(pull);
            if (way is HostedCheckout.Unavailable)
                return;
            XamlRoot? root = _checkout.XamlRoot;
            if (_session.ShownRefs?.LocalBranches.FirstOrDefault(
                    local => string.Equals(local.Name, branch, StringComparison.Ordinal)) is { } existing)
            {
                if (!pull.HeadIs(existing.Commit))
                {
                    if (root is null)
                        return;
                    string head = pull.Head.Sha[..Math.Min(7, pull.Head.Sha.Length)];
                    (ConfirmChoice? choice, _) = await ConfirmDialog.ChooseAsync(
                        root, new DialogText().Code(branch).Text(" already exists"),
                        new DialogText("The local branch ").Code(branch)
                            .Text($" points at another commit than the {kind.PullRequestNoun.ToLowerInvariant()}'s head (")
                            .Code(head).Text("). Histq does not overwrite it. Check out the existing branch?"),
                        $"Checkout {branch}", secondary: null, cancel: "Cancel", isDestructive: false, asksAlways: false);
                    if (choice != ConfirmChoice.Primary || _released)
                        return;
                }

                // The existing branch as any other local branch's checkout (asking about local changes as set).
                await CheckoutFlow.RunAsync(_session, root, _manager, "refs/heads/" + branch);
                return;
            }

            if (api is not { } connected || way is null)
            {
                _session.PullDetail.ActionError =
                    $"No remote of this repository is on {HostingStore.KindName(kind)}: nothing to fetch from.";
                _changed();
                return;
            }

            if (await ModeAsync(root, branch) is not { } mode || _released)
                return;
            await _session.CheckoutPullRequestAsync(
                way, number, connected.Remote, "Checkout " + kind.Reference(new HostedItem.PullRequest(number)), mode);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("PrActionsCard.Checkout", error);
        }
    }

    /// <summary>How the new branch's checkout takes the local changes, as every checkout does (CheckoutFlow's
    /// AskingIfDirtyAsync): a clean tree (or submodule changes only, or not read yet) carries; otherwise the AutoStash
    /// preference: "never" carries, "always" stashes, "ask" asks (Stash &amp; Checkout, Carry Changes or Cancel: null).
    /// Never <see cref="GitOperations.AutostashMode.None"/>.</summary>
    private async Task<GitOperations.AutostashMode?> ModeAsync(XamlRoot? root, string branch)
    {
        // A moved or edited submodule is not a change the checkout carries: the submodule update deals with it.
        if (_session.ShownStatus?.Entries.Any(entry => !entry.IsSubmodule) != true)
            return GitOperations.AutostashMode.Carry;
        // Off the UI thread: a preference write holds the lock while it saves the file.
        string preference = await Task.Run(() => _manager.Preferences.Get<string>(PrefKey.AutoStash));
        if (string.Equals(preference, "never", StringComparison.Ordinal))
            return GitOperations.AutostashMode.Carry;
        if (string.Equals(preference, "always", StringComparison.Ordinal))
            return GitOperations.AutostashMode.Stash;
        return root is null ? null : await CheckoutPrompt.AskAsync(root, _manager, branch);
    }

    /// <summary>Close (destructive) or Reopen, confirmed (confirmSetOpen), then written on the host off the UI
    /// thread.</summary>
    private async void ConfirmSetOpen()
    {
        try
        {
            if (_detail is not { } detail || _released || _setOpen.XamlRoot is not { } root)
                return;
            int number = detail.Pull.Number;
            bool open = !detail.IsOpen;
            HostingKind kind = _session.Hosting.Kind;
            string host = HostingStore.KindName(kind);
            string reference = kind.Reference(new HostedItem.PullRequest(number));
            string noun = kind.PullRequestNoun.ToLowerInvariant();
            PrPageWords words = detail.Layout.Words;
            (ConfirmChoice? choice, _) = await ConfirmDialog.ChooseAsync(
                root,
                new DialogText(open ? $"{words.Reopen ?? "Reopen"} {reference}?" : $"{words.Close ?? "Close"} {reference}?"),
                new DialogText(open
                    ? $"The {noun} opens again on {host}."
                    : $"The {noun} closes on {host} without merging; it can be reopened later."),
                open ? words.Reopen ?? "Reopen" : words.Close ?? $"Close {TitleNoun(kind)}",
                secondary: null, cancel: "Cancel", isDestructive: !open, asksAlways: false);
            if (choice != ConfirmChoice.Primary || _released)
                return;
            _ = _session.PullDetail.Perform(new PullRequestAction.SetOpen(open), number, _session.PageHost);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("PrActionsCard.ConfirmSetOpen", error);
        }
    }

    /// <summary>The pull request's web page, as the client builds it from the account's host, onto the clipboard.</summary>
    private void CopyLink()
    {
        if (_detail is { } detail && _session.Hosting.WebUrl(new HostedWebTarget.PullRequest(detail.Pull.Number)) is { } url)
            PrUi.Copy(url.AbsoluteUri);
    }
}
