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
using System.Globalization;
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

    private readonly RepoTabSession _session;
    private readonly WindowManager _manager;
    private readonly Action _changed;
    private readonly PrMergeBox _merge;
    private readonly Button _checkout;
    private readonly Button _setOpen;
    private readonly FontIcon _setOpenIcon;
    private readonly Button _copy;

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
    }

    /// <summary>Another pull request opens.</summary>
    public void Reset() => _detail = null;

    /// <summary>The view leaves for good.</summary>
    public void Release() => _released = true;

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
