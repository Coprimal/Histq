// Ported from App/Repo/RepoActionBar.swift at 888c259: defaultRemote and pushTarget (41-57; an upstream whose
// remote-tracking ref is gone counts as none, 4aca7ac), push (59-85), offerForcePush (87-117), pull (119-133), pullBranch
// and offerCheckoutPull (135-161, added by 58ec3f1); the network writes' remote, NotUndoable, isNetwork and needsProfile
// (App/Repo/RepoSession.swift 813-860 at 888c259), the remote tags listed again after a push or a pull (noteRemoteTags,
// 1960-1966), the warning of an auto-stash pull that stopped (6394, 6586-6589); the success outcome of a push, a pull
// and a pull of a branch that is not checked out (OperationToast.outcome, App/Window/ToastHost.swift 46-91 at 888c259).
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.Core;

namespace Histq.App.Repo;

/// <summary>Where a push of a branch goes (pushTarget at 888c259): its upstream's <paramref name="Remote"/> and
/// <paramref name="RemoteBranch"/> (the name on the remote, without the remote) with the remote-tracking commit as the
/// <paramref name="Lease"/> of a force push; else the default remote with <paramref name="SetUpstream"/> (the first-push
/// dialog asks for the remote branch), no remote branch and no lease. All raw.</summary>
internal sealed record PushTarget(string Remote, string? RemoteBranch, bool SetUpstream, string? Lease);

/// <summary>What the first-push dialog is opened with (OperationDialogs.pushNewBranch at 888c259): the local
/// <paramref name="Branch"/> (prefilled as the remote branch's name), the repo's <paramref name="Remotes"/> and the
/// session's <paramref name="DefaultRemote"/> (preselected; null without one). All raw: the dialog sanitizes what it
/// shows.</summary>
internal sealed record PushNewBranchRequest(string Branch, IReadOnlyList<string> Remotes, string? DefaultRemote);

/// <summary>The first-push dialog's answer: the <paramref name="Remote"/> (one of the request's), the
/// <paramref name="RemoteBranch"/>'s name (trimmed, as typed) and whether the push sets it as the upstream (the Mac's
/// form always does).</summary>
internal sealed record PushNewBranchAnswer(string Remote, string RemoteBranch, bool SetUpstream);

/// <summary>
/// A sync flow's confirmation (OperationConfirmation and ConfirmationModal, App/Repo/OperationDialogs.swift at 888c259):
/// its <paramref name="Title"/> and <paramref name="Message"/> (names as inline code, sanitized by
/// <see cref="DialogText"/>), its <paramref name="Button"/>, an optional <see cref="Secondary"/> button, the cancel
/// button's <see cref="Cancel"/> title ("Abort" after a pull that stopped with nothing changed), whether it is
/// <see cref="IsDestructive"/> (Cancel is then Enter's), and <see cref="AsksAlways"/>: an "Always do this" box which,
/// ticked when <paramref name="Button"/> is picked, stores <see cref="PrefKey.AutoStash"/> "always" (ModalHost's accept
/// with remember "always").
/// </summary>
internal sealed record SyncPrompt(DialogText Title, DialogText Message, string Button)
{
    public string? Secondary { get; init; }

    public string Cancel { get; init; } = "Cancel";

    public bool IsDestructive { get; init; } = true;

    public bool AsksAlways { get; init; }
}

/// <summary>
/// The tab's pull and push (the toolbar's Sync capsule and the branch menus call these).
/// <para>
/// Each runs through the operation runner (<see cref="RunAsync{T}"/>) as a network write that needs the tab's profile
/// (<see cref="RepoOperation.IsNetwork"/>, <see cref="RepoOperation.NeedsProfile"/>; the Mac's Write.isNetwork and
/// needsProfile), shown as running in the footer from the click's frame (a pull and a push also busy as
/// <see cref="WriteAction.Pull"/> / <see cref="WriteAction.Push"/>), the status and the refs read again after it;
/// once it went through Undo says why it has nothing to undo (<see cref="UndoJournal.NotUndoable.Push"/>,
/// <see cref="UndoJournal.NotUndoable.Pull"/>), the remote's tags are listed again (noteRemoteTags) and, once the refs read
/// after it are handed out, <see cref="OperationSucceeded"/> carries what changed ("Pushed 2 commits to origin/main.",
/// "Already up to date. Nothing to pull."). A failure is the runner's toast (git's words redacted, the Mac's hint), unless
/// the flow answers it with its own offer (<see cref="RepoOperation.OffersInstead"/>): a rejected push offers Force Push
/// with lease, a pull of a branch that is not checked out offers Checkout &amp; Pull. A failure on an unknown host key
/// offers Trust Host and runs the same write again (<see cref="RepoOperation.Retry"/>).
/// </para>
/// <para>
/// The questions go through <see cref="AskSync"/> (Stash &amp; Pull, Force Push, Checkout &amp; Pull) and
/// <see cref="AskPushNewBranch"/> (the first-push dialog), set by the tab's layout; one that is not set answers Cancel
/// (a QA probe sets its own answers). An offer is made only with <see cref="AskSync"/> set, and one that could not be
/// shown (another dialog up, the tab out of its window) falls back to the failure's toast. UI thread; every method
/// returns there.
/// </para>
/// </summary>
internal sealed partial class RepoTabSession
{
    private const string PullTitle = "Pull";

    /// <summary>Asks a sync flow's confirmation (<see cref="SyncPrompt"/>) in the tab's window: what was picked, null
    /// when it was not shown (another dialog up, the tab out of its window). Not set: nothing is asked (Cancel), and no
    /// failure is turned into an offer. UI thread.</summary>
    internal Func<SyncPrompt, Task<ConfirmChoice?>>? AskSync { get; set; }

    /// <summary>The first-push dialog (a branch without an upstream, or whose upstream is gone): the remote and the
    /// remote branch to push to, null for Cancel; not set answers Cancel. UI thread.</summary>
    internal Func<PushNewBranchRequest, Task<PushNewBranchAnswer?>>? AskPushNewBranch { get; set; }

    /// <summary>The remote a branch without an upstream is pushed to (defaultRemote at 888c259): <c>origin</c>, else the
    /// first remote; null without one. Raw. UI thread.</summary>
    internal string? DefaultRemote
    {
        get
        {
            IReadOnlyList<string> remotes = KnownRemotes();
            return remotes.Contains("origin", StringComparer.Ordinal) ? "origin" : remotes.FirstOrDefault();
        }
    }

    /// <summary>
    /// Where <paramref name="branch"/> pushes (pushTarget at 888c259): its upstream's remote and branch, with the
    /// upstream's commit as the lease of a force push; else (no upstream, or one whose remote-tracking ref is gone, so
    /// the push asks for the remote branch again instead of recreating the old one) <see cref="DefaultRemote"/> with
    /// <see cref="PushTarget.SetUpstream"/>; null without a remote. From the refs handed out. UI thread.
    /// </summary>
    internal PushTarget? PushTargetOf(string branch)
    {
        Refs? refs = ShownRefs;
        if (refs?.LocalBranches.FirstOrDefault(local => string.Equals(local.Name, branch, StringComparison.Ordinal))
                ?.Upstream is { } upstream
            && refs.RemoteBranches.FirstOrDefault(remote => string.Equals(remote.Name, upstream, StringComparison.Ordinal))
                is { } tracking
            && upstream.Length > tracking.Remote.Length + 1)
        {
            return new PushTarget(tracking.Remote, upstream[(tracking.Remote.Length + 1)..], false, tracking.Commit);
        }

        return DefaultRemote is { } remote ? new PushTarget(remote, null, true, null) : null;
    }

    /// <summary>
    /// Pushes <paramref name="branch"/> (raw) to its upstream (push at 888c259), titled "Push &lt;branch&gt; to
    /// &lt;remote/branch&gt;". A branch without an upstream (or with a gone one) opens the first-push dialog
    /// (<see cref="AskPushNewBranch"/>) and pushes where it says, titled "Push &lt;branch&gt; to &lt;remote/name&gt;".
    /// <paramref name="force"/> confirms first ("Force push &lt;branch&gt; to &lt;destination&gt;?"), then pushes with
    /// <c>--force-with-lease</c> against the remote-tracking commit, titled "Force push &lt;branch&gt;"; nothing without a
    /// lease. Without a remote, a failure toast says to add one. A push the remote rejects because its branch has
    /// commits this one lacks offers Force Push (see <see cref="RunPushAsync"/>). True when a push went through. UI
    /// thread; returns there.
    /// </summary>
    internal async Task<bool> PushAsync(string branch, bool force = false)
    {
        if (_disposed)
            return false;
        if (PushTargetOf(branch) is not { } target)
        {
            const string noRemote = "This repository has no remote. Add one first.";
            // As the Mac's report: Ask AI too.
            WriteFailed?.Invoke(new WriteProblem(ToastKind.Failure, $"Push {branch} failed", null, noRemote)
            {
                AskAI = new AIFailure($"Push {branch}", noRemote),
            });
            return false;
        }

        if (target.SetUpstream)
            return await PushNewBranchAsync(branch);
        var push = new PushWrite(branch, target.Remote, target.RemoteBranch, false, null);
        if (!force)
            return await RunPushAsync(push, $"Push {branch} to {push.Destination}");
        if (target.Lease is not { } lease)
            return false;
        var prompt = new SyncPrompt(
            ForcePushTitle(branch, push.Destination),
            new DialogText().Code(push.Destination).Text(" is overwritten if it is still at ").Code(ShortHash(lease))
                .Text(". Its commits that are not on ").Code(branch).Text(" are lost."),
            "Force Push");
        if (await AskAsync(prompt) != ConfirmChoice.Primary || _disposed)
            return false;
        return await RunPushAsync(push with { Lease = lease }, "Force push " + branch);
    }

    /// <summary>The first push of <paramref name="branch"/>: the first-push dialog, then the push to the remote branch
    /// it names (none when that is the branch's own name), with <c>-u</c> as it says (pushNewBranch's finish,
    /// OperationDialogs.swift 443-446 at 888c259). False on Cancel.</summary>
    private async Task<bool> PushNewBranchAsync(string branch)
    {
        if (AskPushNewBranch is not { } ask)
            return false;
        PushNewBranchAnswer? answer;
        try
        {
            answer = await ask(new PushNewBranchRequest(branch, KnownRemotes(), DefaultRemote));
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession first push (not run)", error);
            return false;
        }

        if (answer is null || _disposed)
            return false;
        string? remoteBranch = string.Equals(answer.RemoteBranch, branch, StringComparison.Ordinal) ? null : answer.RemoteBranch;
        return await RunPushAsync(new PushWrite(branch, answer.Remote, remoteBranch, answer.SetUpstream, null),
            $"Push {branch} to {answer.Remote}/{answer.RemoteBranch}");
    }

    /// <summary>
    /// Runs <paramref name="push"/> titled <paramref name="title"/>: the Mac's push hint for a rejection
    /// (<see cref="PushFailureHint"/>) and its Pull button (<see cref="PushFailureAction"/>); a rejected push without a
    /// lease whose branch is behind its remote-tracking commit offers Force Push instead of the toast
    /// (<see cref="ForcePushOfferFor"/>); once it went through the remote's
    /// tags are listed again and the success toast says what moved (<see cref="PushOutcome"/>). True when it went
    /// through (a Force Push the offer ran included).
    /// </summary>
    private async Task<bool> RunPushAsync(PushWrite push, string title)
    {
        Refs? before = ShownRefs;
        ForcePushOffer? offer = null;
        var operation = new RepoOperation(title)
        {
            Busy = [new WriteKey(WriteAction.Push)],
            IsNetwork = true,
            NeedsProfile = true,
            NotUndoable = UndoJournal.NotUndoable.Push.Reason(),
            Hint = PushFailureHint,
            HintAction = PushFailureAction,
            Retry = new FetchRetry(push.Remote, () => RunPushAsync(push, title)),
            OffersInstead = error => (offer = AskSync is null ? null : ForcePushOfferFor(push, error)) is not null,
        };
        OperationResult<bool> result = await RunAsync(operation, async (ops, ct) =>
        {
            await ops.PushAsync(push.Branch, push.Remote, push.RemoteBranch, push.SetUpstream, push.Lease, ct)
                .ConfigureAwait(false);
            return true;
        });
        if (result.Done)
        {
            _ = RelistRemoteTagsAsync([push.Remote], null);
            _ = SucceededAfterAsync(title, result.Refresh, after => PushOutcome(push, before, after));
            return true;
        }

        return offer is { } next && !_disposed && await OfferForcePushAsync(next, operation);
    }

    /// <summary>The Force Push offer after <paramref name="error"/> (offerForcePush at 888c259): only for a push without
    /// a lease that the remote rejected as not a fast-forward, when the branch's upstream is the push's destination and,
    /// in the refs handed out, is ahead of it (so no loop: the offer's push carries a lease). Null otherwise. UI
    /// thread.</summary>
    private ForcePushOffer? ForcePushOfferFor(PushWrite push, Exception error)
    {
        if (push.Lease is not null || error is not GitError { Kind: GitErrorKind.NonFastForward } || ShownRefs is not { } refs)
            return null;
        string destination = push.Destination;
        if (refs.RemoteBranches.FirstOrDefault(remote => string.Equals(remote.Name, destination, StringComparison.Ordinal))
                ?.Commit is not { } lease
            || refs.LocalBranches.FirstOrDefault(local => string.Equals(local.Name, push.Branch, StringComparison.Ordinal))
                is not { } branch
            || !string.Equals(branch.Upstream, destination, StringComparison.Ordinal) || branch.Behind <= 0)
        {
            return null;
        }

        bool isCurrent = refs.Head is Head.Branch head && string.Equals(head.Name, push.Branch, StringComparison.Ordinal);
        return new ForcePushOffer(push with { Lease = lease }, branch.Ahead, branch.Behind, isCurrent, error);
    }

    /// <summary>"Force push &lt;branch&gt; to &lt;destination&gt;?" after a rejected push: what the remote has that the
    /// branch lacks, then Force Push (with the lease) / Pull (the checked-out branch only: a pull has no other) /
    /// Cancel. True when the Force Push went through; Pull runs <see cref="PullAsync"/> with the preferred mode and
    /// returns false (nothing was pushed). Not shown: the rejection's toast, as <paramref name="operation"/>'s failure.
    /// </summary>
    private async Task<bool> OfferForcePushAsync(ForcePushOffer offer, RepoOperation operation)
    {
        PushWrite push = offer.Push;
        string branch = push.Branch;
        string destination = push.Destination;
        string count = offer.Behind == 1 ? "1 commit" : $"{offer.Behind} commits";
        DialogText message = offer.Ahead > 0
            ? new DialogText().Code(branch).Text(" (1) and ").Code(destination)
                .Text($" (2) have diverged. (2) has {count} that (1) does not have. ")
            : new DialogText().Code(destination).Text($" has {count} that ").Code(branch).Text(" does not have. ");
        message.Text("Force Push removes "
            + (offer.CanPull ? "them from the remote; Pull brings them in first." : "them from the remote."));
        ConfirmChoice? choice = await AskAsync(new SyncPrompt(ForcePushTitle(branch, destination), message, "Force Push")
        {
            Secondary = offer.CanPull ? "Pull" : null,
        });
        if (_disposed)
            return false;
        if (choice is not null)
            LogAsked(operation, offer.Error);
        switch (choice)
        {
            case null:
                WriteFailed?.Invoke(Failure(operation, offer.Error));
                return false;
            case ConfirmChoice.Primary:
                return await RunPushAsync(push, "Force push " + branch);
            case ConfirmChoice.Secondary:
                await PullAsync();
                return false;
            default:
                return false;
        }
    }

    /// <summary>A failure that turned into a question (RepoSession.swift 6689-6691 at d4011a0): "&lt;title&gt;
    /// failed", "Histq asked how to go on.", with the failure's whole message, straight into the Activity log (no
    /// toast: the question was its answer). UI thread.</summary>
    private void LogAsked(RepoOperation operation, Exception error) =>
        LogActivity(ToastKind.Failure, operation.Title + " failed", "Histq asked how to go on.", WriteText(error));

    private static DialogText ForcePushTitle(string branch, string destination) =>
        new DialogText("Force push ").Code(branch).Text(" to ").Code(destination).Text("?");

    /// <summary>
    /// Pulls the checked-out branch's upstream (pull at 888c259), titled "Pull", as <paramref name="mode"/> says (null:
    /// <see cref="PrefKey.PullMode"/>, read off the UI thread). With local changes (untracked files alone count as clean:
    /// git's <c>--autostash</c> leaves them out and a plain pull works with them), <see cref="PrefKey.AutoStash"/> picks:
    /// "never" pulls as is, "always" pulls with <c>--autostash</c>, else it asks first (Stash &amp; Pull or Cancel, with
    /// "Always do this"). The footer shows "Pull" from the click while the preference is read, and the Pull controls
    /// are busy (<see cref="WriteAction.Pull"/>) from the click through the read and the question to the pull's end, so
    /// a second click never queues a second pull nor asks twice (M6 follow-up). An auto-stash pull that stopped (git
    /// keeps the changes until continue or abort) is a warning toast; changes that did not all come back are a warning
    /// naming their stash. When the changes are not known (<see cref="WorkingStatus.Refusal"/>) nothing is pulled and
    /// the failure says why. True when it pulled and the changes, if stashed, came back. UI thread; returns there.
    /// </summary>
    internal async Task<bool> PullAsync(GitOperations.PullMode? mode = null)
    {
        if (_disposed)
            return false;
        WorkingStatus? status = ShownStatus;
        if (status?.Refusal is { } refusal)
        {
            WriteFailed?.Invoke(Failure(new RepoOperation(PullTitle), refusal));
            // The next click pulls once the repository is repaired.
            RefreshStatus();
            return false;
        }

        if (status is null || (status.Staged.Count == 0 && status.Unstaged.Count == 0 && status.Conflicted.Count == 0))
            return await RunPullAsync(mode, autostash: false);

        var busy = new WriteKey(WriteAction.Pull);
        _busy[busy] = _busy.GetValueOrDefault(busy) + 1;
        WritesChanged?.Invoke();
        try
        {
            Task<bool>? pull = null;
            // In the click's frame; handed over to the pull's own running status before it ends.
            RunningOperation reading = BeginRunning(PullTitle);
            try
            {
                // Off the UI thread: a preference write holds the lock while it saves the file.
                string preference = await Task.Run(() => _preferences.Get<string>(PrefKey.AutoStash));
                if (_disposed)
                    return false;
                if (string.Equals(preference, "never", StringComparison.Ordinal))
                    pull = RunPullAsync(mode, autostash: false);
                else if (string.Equals(preference, "always", StringComparison.Ordinal))
                    pull = RunPullAsync(mode, autostash: true);
            }
            finally
            {
                EndRunning(reading);
            }

            if (pull is not null)
                return await pull;
            var prompt = new SyncPrompt(
                new DialogText("Pull with uncommitted changes?"),
                new DialogText("Stash & Pull puts your changes in a stash, pulls, then brings them back. If they "
                    + "conflict with what was pulled, they are kept safe in the stash."),
                "Stash & Pull")
            {
                IsDestructive = false,
                AsksAlways = true,
            };
            if (await AskAsync(prompt) != ConfirmChoice.Primary || _disposed)
                return false;
            return await RunPullAsync(mode, autostash: true);
        }
        finally
        {
            // Also on Cancel, a refused question or a throw: the Pull controls never stay busy.
            int count = _busy.GetValueOrDefault(busy) - 1;
            if (count > 0)
                _busy[busy] = count;
            else
                _busy.Remove(busy);
            if (!_disposed)
                WritesChanged?.Invoke();
        }
    }

    /// <summary>The pull itself (the Mac's Write.pull through run and perform): the mode resolved in the write, the
    /// auto-stash's outcome as the Mac's toasts, the upstream's remote's tags listed again once it pulled.</summary>
    private async Task<bool> RunPullAsync(GitOperations.PullMode? mode, bool autostash)
    {
        Refs? before = ShownRefs;
        // The remote `git pull` fetched.
        string? remote = UpstreamRemote();
        bool kept = false;
        var operation = new RepoOperation(PullTitle)
        {
            Busy = [new WriteKey(WriteAction.Pull)],
            IsNetwork = true,
            NeedsProfile = true,
            NotUndoable = UndoJournal.NotUndoable.Pull.Reason(),
            ChangesStashes = autostash,
            AutostashIsDone = autostash,
            MovesSubmodules = true,
            // The host comes from the upstream's remote (OfferHostKeyTrust).
            Retry = new FetchRetry(null, () => RunPullAsync(mode, autostash)),
        };
        OperationResult<GitOperations.PullOutcome> result = await RunAsync(operation, async (ops, ct) =>
        {
            try
            {
                return await ops.PullAsync(mode ?? PreferredPullMode(), autostash, ct).ConfigureAwait(false);
            }
            catch (GitError error) when (error.Kind == GitErrorKind.AutostashKept)
            {
                // The runner's warning: the changes are in that stash.
                kept = true;
                throw;
            }
        });
        if (!result.Done || kept)
            return false;
        RefreshHostingAfterFetch();
        if (result.Value == GitOperations.PullOutcome.AutostashPending)
        {
            _ = PullStoppedAsync(PullTitle, result.Refresh);
            return false;
        }

        if (remote is not null)
            _ = RelistRemoteTagsAsync([remote], null);
        _ = SucceededAfterAsync(PullTitle, result.Refresh, after => PullOutcome(before, after));
        return true;
    }

    /// <summary>
    /// Pulls <paramref name="name"/>, a local branch that is not checked out, from its <paramref name="upstream"/>
    /// without a checkout, as <paramref name="mode"/> says (pullBranch at 888c259, 58ec3f1), titled "Pull
    /// &lt;name&gt;". When it stopped with nothing changed (it would conflict, or cannot merge or rebase without a
    /// checkout) the toast gives way to the Checkout &amp; Pull offer: the branch is checked out (its changes stashed and
    /// brought back when <see cref="PrefKey.AutoStash"/> is "always", else carried along) and pulled there with the same
    /// mode, so conflicts stop in the WIP panel; Abort leaves everything as it is. True when it was pulled. UI thread;
    /// returns there.
    /// </summary>
    internal async Task<bool> PullBranchAsync(string name, RemoteBranch upstream, GitOperations.PullMode mode)
    {
        if (_disposed || upstream.Name.Length <= upstream.Remote.Length + 1)
            return false;
        string remoteBranch = upstream.Name[(upstream.Remote.Length + 1)..];
        string title = "Pull " + name;
        Refs? before = ShownRefs;
        GitOperationError? stopped = null;
        var operation = new RepoOperation(title)
        {
            IsNetwork = true,
            NeedsProfile = true,
            NotUndoable = UndoJournal.NotUndoable.Pull.Reason(),
            Retry = new FetchRetry(upstream.Remote, () => PullBranchAsync(name, upstream, mode)),
            OffersInstead = error =>
                (stopped = AskSync is not null && error is GitOperationError
                    {
                        Kind: GitOperationErrorKind.PullWouldConflict or GitOperationErrorKind.PullNeedsCheckout,
                    } offer
                    ? offer
                    : null) is not null,
        };
        OperationResult<bool> result = await RunAsync(operation, async (ops, ct) =>
        {
            await ops.PullBranchAsync(name, upstream.Remote, remoteBranch, mode, ct).ConfigureAwait(false);
            return true;
        });
        if (result.Done)
        {
            _ = RelistRemoteTagsAsync([upstream.Remote], null);
            _ = SucceededAfterAsync(title, result.Refresh, after => PullBranchOutcome(name, before, after));
            return true;
        }

        if (stopped is not { } error || _disposed)
            return false;
        await OfferCheckoutPullAsync(name, mode, error, operation);
        return false;
    }

    /// <summary>The Checkout &amp; Pull offer (offerCheckoutPull at 888c259) after a pull of <paramref name="name"/>
    /// that stopped with nothing changed (<paramref name="error"/>, its words redacted as a failure toast's): on Checkout
    /// &amp; Pull, the checkout (not while another one runs), then <see cref="PullAsync"/> with <paramref name="mode"/>
    /// once it went through. Not shown: the stop's toast, as <paramref name="operation"/>'s failure.</summary>
    private async Task OfferCheckoutPullAsync(
        string name, GitOperations.PullMode mode, GitOperationError error, RepoOperation operation)
    {
        string title = error.Kind == GitOperationErrorKind.PullWouldConflict
            ? $"Pulling {name} would conflict"
            : $"{name} needs a checkout to pull";
        var prompt = new SyncPrompt(
            new DialogText(title),
            new DialogText(WriteText(error)).Text($" Checkout & Pull checks {name} out and pulls it there"
                + (mode == GitOperations.PullMode.Rebase ? " (rebase)" : "") + ". Abort leaves everything as it is."),
            "Checkout & Pull")
        {
            IsDestructive = false,
            Cancel = "Abort",
        };
        ConfirmChoice? choice = await AskAsync(prompt);
        if (_disposed)
            return;
        if (choice is null)
        {
            WriteFailed?.Invoke(Failure(operation, error));
            return;
        }

        LogAsked(operation, error);
        if (choice != ConfirmChoice.Primary || CheckingOut is not null)
            return;
        // A moved or edited submodule is not a change the checkout carries.
        bool stash = ShownStatus?.Entries.Any(entry => !entry.IsSubmodule) == true
            && string.Equals(
                await Task.Run(() => _preferences.Get<string>(PrefKey.AutoStash)), "always", StringComparison.Ordinal);
        if (_disposed || CheckingOut is not null)
            return;
        if (await CheckoutBranchAsync(name, stash ? GitOperations.AutostashMode.Stash : GitOperations.AutostashMode.Carry))
            await PullAsync(mode);
    }

    // The Remote card's writes. Ported from App/Repo/RepoSession.swift at 888c259: the run cases of addRemote,
    // removeRemote, renameRemote and setRemoteURL (6413-6416, local writes) and pushMirror (6400, a network write with
    // NotUndoable.push, 828, 841, 855), noteRemoteTags after them (1966, 1976-1983), validate(.remote) (6969-6990) and
    // readRemotes's fetch URLs (2582-2593).

    /// <summary>Each remote's fetch URL (<c>git remote -v</c>), read with the remotes' names; raw (a URL may hold
    /// userinfo). UI thread.</summary>
    private IReadOnlyDictionary<string, string> _remoteUrls = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>The repo's remotes for the Remote card's menu (<see cref="KnownRemotes"/>). Raw. UI thread.</summary>
    internal IReadOnlyList<string> Remotes => KnownRemotes();

    /// <summary><paramref name="remote"/>'s fetch URL as last read (with the remotes' names, at each refs read); null
    /// when it has none or it was not read yet. Raw: sanitize to show it, redact its userinfo where it is not the value
    /// being edited or copied. UI thread.</summary>
    internal string? RemoteUrlOf(string remote) => _remoteUrls.GetValueOrDefault(remote);

    /// <summary>Add Remote: <paramref name="name"/> at <paramref name="url"/> (both raw, as typed; Core checks them),
    /// titled "Add remote &lt;name&gt;". A local write. True when it went through. UI thread; returns there.</summary>
    internal Task<bool> AddRemoteAsync(string name, string url) =>
        RemoteConfigWriteAsync("Add remote " + name, (ops, ct) => ops.AddRemoteAsync(name, url, ct), []);

    /// <summary>Remove &lt;name&gt; (the caller confirmed): the remote and its remote-tracking branches, titled "Remove
    /// remote &lt;name&gt;"; its remote tags are unknown after it. A local write.</summary>
    internal Task<bool> RemoveRemoteAsync(string name) =>
        RemoteConfigWriteAsync("Remove remote " + name, (ops, ct) => ops.RemoveRemoteAsync(name, ct), [name]);

    /// <summary>Rename &lt;name&gt;: to <paramref name="newName"/>, titled "Rename remote &lt;name&gt; to
    /// &lt;new&gt;"; the remote tags of both names are unknown after it. A local write.</summary>
    internal Task<bool> RenameRemoteAsync(string name, string newName) =>
        RemoteConfigWriteAsync($"Rename remote {name} to {newName}", (ops, ct) => ops.RenameRemoteAsync(name, newName, ct),
            [name, newName]);

    /// <summary>Set URL: <paramref name="name"/>'s URL becomes <paramref name="url"/>, titled "Set the URL of
    /// &lt;name&gt;"; its remote tags are unknown after it. A local write.</summary>
    internal Task<bool> SetRemoteUrlAsync(string name, string url) =>
        RemoteConfigWriteAsync("Set the URL of " + name, (ops, ct) => ops.SetRemoteUrlAsync(name, url, ct), [name]);

    /// <summary>
    /// Push Mirror to &lt;remote&gt; (the caller confirmed): <c>push --mirror</c>, titled "Push mirror to
    /// &lt;remote&gt;", as a network write that needs the tab's profile; once it went through Undo says a push cannot be
    /// taken back (<see cref="UndoJournal.NotUndoable.Push"/>) and the remote's tags are listed again. A failure on an
    /// unknown host key offers Trust Host and runs it again. True when it went through. UI thread; returns there.
    /// </summary>
    internal async Task<bool> PushMirrorAsync(string remote)
    {
        bool done = await RunAsync(
            new RepoOperation("Push mirror to " + remote)
            {
                ShowsSuccess = true,
                IsNetwork = true,
                NeedsProfile = true,
                NotUndoable = UndoJournal.NotUndoable.Push.Reason(),
                Retry = new FetchRetry(remote, () => PushMirrorAsync(remote)),
            },
            (ops, ct) => ops.PushMirrorAsync(remote, ct));
        if (done)
            _ = RelistRemoteTagsAsync([remote], null);
        return done;
    }

    // The tag menus' push and remote delete. Ported from App/Repo/RepoSession.swift at 888c259: the run cases of pushTag
    // and deleteRemoteTag (6398, 6405), their remote, NotUndoable, isNetwork and needsProfile (813-860), and
    // noteRemoteTags after them (1956-1966: the tag shows at once, the generation moves, the remote is listed again).

    /// <summary>
    /// Push &lt;tag&gt; to &lt;remote&gt;: the tag <paramref name="tag"/> to <paramref name="remote"/> (both raw; Core
    /// checks them), titled "Push &lt;tag&gt; to &lt;remote&gt;", as a network write that needs the tab's profile; once it
    /// went through Undo says it cannot be taken back (<see cref="UndoJournal.NotUndoable.PushTag"/>), the remote has
    /// the tag in <see cref="RemoteTags"/> at once and its tags are listed again. A failure on an unknown host key offers
    /// Trust Host and runs it again. True when it went through. UI thread; returns there.
    /// </summary>
    internal async Task<bool> PushTagAsync(string remote, string tag)
    {
        bool done = await RunAsync(
            RemoteTagWrite($"Push {tag} to {remote}", UndoJournal.NotUndoable.PushTag,
                new FetchRetry(remote, () => PushTagAsync(remote, tag))),
            (ops, ct) => ops.PushTagAsync(tag, remote, ct));
        if (done)
            NoteRemoteTag(remote, tag, pushed: true);
        return done;
    }

    /// <summary>
    /// Delete &lt;tag&gt; from &lt;remote&gt;… (the caller confirmed): the tag <paramref name="tag"/> is deleted on
    /// <paramref name="remote"/> (both raw; Core checks them; the local tag stays), titled "Delete &lt;tag&gt; from
    /// &lt;remote&gt;", as a network write that needs the tab's profile; once it went through Undo says it cannot be
    /// taken back (<see cref="UndoJournal.NotUndoable.DeleteRemoteTag"/>), the remote lacks the tag in
    /// <see cref="RemoteTags"/> at once and its tags are listed again. A failure on an unknown host key offers Trust Host
    /// and runs it again. True when it went through. UI thread; returns there.
    /// </summary>
    internal async Task<bool> DeleteRemoteTagAsync(string remote, string tag)
    {
        bool done = await RunAsync(
            RemoteTagWrite($"Delete {tag} from {remote}", UndoJournal.NotUndoable.DeleteRemoteTag,
                new FetchRetry(remote, () => DeleteRemoteTagAsync(remote, tag))),
            (ops, ct) => ops.DeleteRemoteTagAsync(tag, remote, ct));
        if (done)
            NoteRemoteTag(remote, tag, pushed: false);
        return done;
    }

    /// <summary>A tag push or remote delete's operation: a network write that needs the profile, not undoable for
    /// <paramref name="reason"/>, with a success toast and <paramref name="retry"/> for Trust Host.</summary>
    private static RepoOperation RemoteTagWrite(string title, UndoJournal.NotUndoable reason, FetchRetry retry) =>
        new(title)
        {
            ShowsSuccess = true,
            IsNetwork = true,
            NeedsProfile = true,
            NotUndoable = reason.Reason(),
            Retry = retry,
        };

    /// <summary>
    /// After <paramref name="tag"/> was pushed to (<paramref name="pushed"/>) or deleted on <paramref name="remote"/>
    /// (noteRemoteTags at 888c259): a remote with a listing has the tag (its peeled commit from the refs handed out; left
    /// as it is when the refs do not have the tag) or lacks it at once, its generation moves so a listing that started
    /// before never lands, then it is listed again. Nothing once the tab closed. UI thread.
    /// </summary>
    private void NoteRemoteTag(string remote, string tag, bool pushed)
    {
        if (_disposed)
            return;
        BumpRemoteTagsGeneration(remote);
        if (_remoteTags.TryGetValue(remote, out IReadOnlyDictionary<string, string>? listed))
        {
            var next = new Dictionary<string, string>(listed, StringComparer.Ordinal);
            bool changed = false;
            if (!pushed)
            {
                changed = next.Remove(tag);
            }
            else if (ShownRefs?.Tags.FirstOrDefault(local => string.Equals(local.Name, tag, StringComparison.Ordinal))
                     is { } shown)
            {
                next[tag] = shown.Commit ?? shown.Target;
                changed = true;
            }

            if (changed)
            {
                _remoteTags[remote] = next;
                RaiseRemoteTagsChanged();
            }
        }

        _ = RelistRemoteTagsAsync([remote], null);
    }

    // The branch menus' remote deletes and Set Upstream. Ported from App/Repo/RepoSession.swift at 888c259: the run cases
    // of deleteRemoteBranch, deleteBranchAndRemote (6401-6404) and setUpstream (6411), their remote, NotUndoable
    // (.deleteRemoteBranch for both deletes), isNetwork and needsProfile (813-860); noteRemoteTags does nothing for them.

    /// <summary>
    /// Delete &lt;remote&gt;/&lt;name&gt; from &lt;remote&gt;… (the caller confirmed): the branch
    /// <paramref name="name"/> (the name on the remote, raw) is deleted on <paramref name="remote"/>
    /// (<c>push :refs/heads/&lt;name&gt;</c>), titled "Delete &lt;remote&gt;/&lt;name&gt;", as a network write that needs
    /// the tab's profile; once it went through Undo says it cannot be taken back
    /// (<see cref="UndoJournal.NotUndoable.DeleteRemoteBranch"/>). A failure on an unknown host key offers Trust Host and
    /// runs it again. True when it went through. UI thread; returns there.
    /// </summary>
    internal Task<bool> DeleteRemoteBranchAsync(string remote, string name) =>
        RunAsync(RemoteBranchDelete($"Delete {remote}/{name}", remote, name),
            (ops, ct) => ops.DeleteRemoteBranchAsync(name, remote, ct));

    /// <summary>
    /// Delete &lt;name&gt; and &lt;remote&gt;/&lt;remoteBranch&gt;… (the caller confirmed): one operation, titled
    /// "Delete &lt;name&gt; and &lt;remote&gt;/&lt;remoteBranch&gt;", that deletes the local branch <paramref name="name"/>
    /// (<c>branch -d</c>, journaled: Undo puts it back), then the branch <paramref name="remoteBranch"/> on
    /// <paramref name="remote"/> (deleteBranchAndRemote at 888c259); a network write that needs the tab's profile, with
    /// <see cref="UndoJournal.NotUndoable.DeleteRemoteBranch"/>. The remote branch's name is checked before the local
    /// delete. When the remote delete fails after the local one went through, the local branch stays deleted (the
    /// refresh shows it gone; Undo puts it back) and the failure toast carries the push's words; Trust Host then runs
    /// only the remote delete again (<see cref="DeleteRemoteBranchAsync"/>), as the local branch is already gone. True
    /// when both went through. UI thread; returns there.
    /// </summary>
    internal Task<bool> DeleteBranchAndRemoteAsync(string name, string remote, string remoteBranch) =>
        RunAsync(
            RemoteBranchDelete($"Delete {name} and {remote}/{remoteBranch}", remote, remoteBranch),
            async (ops, ct) =>
            {
                // Before anything is deleted: a remote branch name Core refuses never costs the local branch.
                await ops.ValidateBranchNameAsync(remoteBranch).ConfigureAwait(false);
                await ops.DeleteBranchAsync(name, force: false, ct).ConfigureAwait(false);
                await ops.DeleteRemoteBranchAsync(remoteBranch, remote, ct).ConfigureAwait(false);
            });

    /// <summary>A remote branch delete's operation: a network write that needs the profile, not undoable, with a
    /// success toast; Trust Host runs the remote delete of <paramref name="name"/> on <paramref name="remote"/>
    /// again.</summary>
    private RepoOperation RemoteBranchDelete(string title, string remote, string name) =>
        new(title)
        {
            ShowsSuccess = true,
            IsNetwork = true,
            NeedsProfile = true,
            NotUndoable = UndoJournal.NotUndoable.DeleteRemoteBranch.Reason(),
            Retry = new FetchRetry(remote, () => DeleteRemoteBranchAsync(remote, name)),
        };

    /// <summary>Set Upstream ▸ &lt;remote branch&gt;: the upstream of the local branch <paramref name="branch"/> becomes
    /// <paramref name="upstream"/> (a remote branch's full name as the refs read it, e.g. <c>origin/main</c>; both raw),
    /// titled "Set the upstream of &lt;branch&gt; to &lt;upstream&gt;". A local write. The upstream passes the branch
    /// name check too (Core checks only the branch; <c>origin/main</c> passes it). True when it went through. UI thread;
    /// returns there.</summary>
    internal Task<bool> SetUpstreamAsync(string branch, string upstream) =>
        RunAsync(new RepoOperation($"Set the upstream of {branch} to {upstream}") { ShowsSuccess = true },
            async (ops, ct) =>
            {
                await ops.ValidateBranchNameAsync(upstream).ConfigureAwait(false);
                await ops.SetUpstreamAsync(branch, upstream, ct).ConfigureAwait(false);
            });

    /// <summary>
    /// Why <paramref name="name"/> (raw, as typed) is refused as a new remote name (<see cref="GitOperations.ValidateRemoteNameAsync"/>
    /// with the read environment, off the UI thread): Core's message (raw: it quotes the name; sanitize to show it); null
    /// when it is valid, or when it cannot be checked now (the write's own check then refuses it). UI thread; returns
    /// there; never throws.
    /// </summary>
    internal async Task<string?> RemoteNameProblemAsync(string name)
    {
        if (_disposed || _runner is not { } runner || _base is null)
            return null;
        try
        {
            return await Task.Run(async () =>
            {
                Dictionary<string, string> env = await ReadEnvironmentAsync(_path, _cancel.Token).ConfigureAwait(false);
                try
                {
                    await new GitOperations(runner, _path, env).ValidateRemoteNameAsync(name).ConfigureAwait(false);
                    return null;
                }
                catch (GitOperationError error)
                {
                    return error.Message;
                }
            }, CancellationToken.None);
        }
        catch (Exception error)
        {
            if (error is not OperationCanceledException)
                CrashLog.Recovered("RepoTabSession remote name check (not run)", error);
            return null;
        }
    }

    /// <summary>A Remote card's local write (no remote is reached, nothing is journaled), with a success toast; once it
    /// went through, the remote tags of <paramref name="forget"/> are unknown (noteRemoteTags at 888c259: a removed,
    /// renamed or repointed remote's listing no longer holds).</summary>
    private async Task<bool> RemoteConfigWriteAsync(
        string title, Func<GitOperations, CancellationToken, Task> write, IReadOnlyList<string> forget)
    {
        bool done = await RunAsync(new RepoOperation(title) { ShowsSuccess = true }, write);
        if (done && !_disposed)
            ForgetRemoteTags(forget);
        return done;
    }

    /// <summary>The remote tags state of <paramref name="remotes"/> becomes unknown, and a listing of them that runs
    /// never lands (their generation is bumped); <see cref="RemoteTagsChanged"/> when one had any. UI thread.</summary>
    private void ForgetRemoteTags(IReadOnlyList<string> remotes)
    {
        bool changed = false;
        foreach (string remote in remotes)
        {
            BumpRemoteTagsGeneration(remote);
            changed |= _remoteTags.Remove(remote);
            changed |= _remoteTagsUnlistable.Remove(remote);
            changed |= _remoteTagsFailed.Remove(remote);
        }

        if (changed)
            RaiseRemoteTagsChanged();
    }

    /// <summary>Each remote's fetch URL (<c>git remote -v</c>, as the Mac's readRemotes: the lines ending in
    /// " (fetch)", split at their first tab), with <paramref name="env"/> in the tab's folder; null when git fails
    /// (logged by kind only: a URL may hold a password). Off the UI thread.</summary>
    private async Task<IReadOnlyDictionary<string, string>?> ReadRemoteUrlsAsync(
        GitRunner runner, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        GitResult result;
        try
        {
            result = await runner.RunAsync(["remote", "-v"], _path, env, timeout: TimeSpan.FromSeconds(10), ct: ct)
                .ConfigureAwait(false);
        }
        catch (GitError error)
        {
            System.Diagnostics.Trace.WriteLine($"Histq: remote URLs not read: {FailureKind(error)}");
            return null;
        }

        const string fetch = " (fetch)";
        var urls = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string line in result.Text.Split('\n'))
        {
            string trimmed = line.TrimEnd('\r');
            int tab = trimmed.IndexOf('\t', StringComparison.Ordinal);
            if (!trimmed.EndsWith(fetch, StringComparison.Ordinal) || tab <= 0)
                continue;
            urls.TryAdd(trimmed[..tab], trimmed[(tab + 1)..^fetch.Length]);
        }

        return urls;
    }

    /// <summary><see cref="PrefKey.PullMode"/> as stored (the Mac's raw values); any other value is
    /// <see cref="GitOperations.PullMode.FastForward"/>, the default.</summary>
    internal static GitOperations.PullMode PullModeOf(string? stored) => stored switch
    {
        "fastForwardOnly" => GitOperations.PullMode.FastForwardOnly,
        "rebase" => GitOperations.PullMode.Rebase,
        _ => GitOperations.PullMode.FastForward,
    };

    /// <summary>The preferred pull mode (RepoSession.preferredPullMode). Off the UI thread.</summary>
    private GitOperations.PullMode PreferredPullMode() => PullModeOf(_preferences.Get<string>(PrefKey.PullMode));

    /// <summary>The repo's remotes as last read (<see cref="RemoteNames"/>), else, before the first read, those the
    /// remote branches handed out name. Raw. UI thread.</summary>
    private IReadOnlyList<string> KnownRemotes() =>
        _remoteNames ?? [.. (ShownRefs?.RemoteBranches ?? []).Select(branch => branch.Remote).Distinct(StringComparer.Ordinal)];

    /// <summary><see cref="AskSync"/>'s answer; null (not shown) without one, once the tab closed, or when it throws
    /// (logged).</summary>
    private async Task<ConfirmChoice?> AskAsync(SyncPrompt prompt)
    {
        if (_disposed || AskSync is not { } ask)
            return null;
        try
        {
            return await ask(prompt);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession sync prompt (not shown)", error);
            return null;
        }
    }

    /// <summary>Once the refs read after a write that went through are handed out (<see cref="ShownAfterAsync"/>),
    /// <see cref="OperationSucceeded"/> with <paramref name="title"/> and what <paramref name="outcome"/> reads from them;
    /// no detail when they did not come (a hidden tab holds its refresh). Never throws. UI thread.</summary>
    private async Task SucceededAfterAsync(string title, int refresh, Func<Refs, string?> outcome)
    {
        try
        {
            await ShownAfterAsync(refresh);
            if (_disposed)
                return;
            string? detail = (_shownSerial >= refresh || _drainedDone >= refresh) && ShownRefs is { } after
                ? outcome(after)
                : null;
            OperationSucceeded?.Invoke(title, detail);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession sync success (toast)", error);
        }
    }

    /// <summary>An auto-stash pull stopped (RepoSession.swift 6586-6589 at 888c259): once its refresh is handed out, a
    /// warning titled "&lt;title&gt; stopped on conflicts" (files are conflicted) or "&lt;title&gt; stopped". Never
    /// throws. UI thread.</summary>
    private async Task PullStoppedAsync(string title, int refresh)
    {
        try
        {
            await ShownAfterAsync(refresh);
            if (_disposed)
                return;
            bool conflicts = OperationState?.ConflictedPaths.Count > 0;
            WriteFailed?.Invoke(Warning(conflicts ? title + " stopped on conflicts" : title + " stopped",
                "Changes come back after continue or abort."));
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession pull stopped (toast)", error);
        }
    }

    /// <summary>What a push changed on its remote-tracking branch (OperationToast.outcome at 888c259): created, up to
    /// date, the commits pushed (a push without a lease of the branch's own upstream), or where it is now; null
    /// without the refs before it or the branch after it.</summary>
    private static string? PushOutcome(PushWrite push, Refs? before, Refs after)
    {
        if (before is null)
            return null;
        string tracking = push.Destination;
        string? old = before.RemoteBranches
            .FirstOrDefault(branch => string.Equals(branch.Name, tracking, StringComparison.Ordinal))?.Commit;
        if (after.RemoteBranches.FirstOrDefault(branch => string.Equals(branch.Name, tracking, StringComparison.Ordinal))
                ?.Commit is not { } now)
        {
            return null;
        }

        if (old is null)
            return $"Created {tracking}.";
        if (string.Equals(old, now, StringComparison.Ordinal))
            return "Everything up to date. Nothing to push.";
        if (push.Lease is null
            && before.LocalBranches.FirstOrDefault(branch => string.Equals(branch.Name, push.Branch, StringComparison.Ordinal))
                is { Ahead: > 0 } local
            && string.Equals(local.Upstream, tracking, StringComparison.Ordinal))
        {
            return $"Pushed {(local.Ahead == 1 ? "1 commit" : $"{local.Ahead} commits")} to {tracking}.";
        }

        return $"{tracking} is now at {ShortHash(now)}.";
    }

    /// <summary>What a pull did to HEAD: up to date, or where the branch (or a detached HEAD) is now.</summary>
    private static string? PullOutcome(Refs? before, Refs after)
    {
        if (before is null || after.Head.Commit is not { } now)
            return null;
        if (string.Equals(before.Head.Commit, now, StringComparison.Ordinal))
            return "Already up to date. Nothing to pull.";
        return after.Head is Head.Branch head
            ? $"{head.Name} is now at {ShortHash(now)}."
            : $"HEAD is now at {ShortHash(now)}.";
    }

    /// <summary>What a pull of <paramref name="branch"/> (not checked out) did to it.</summary>
    private static string? PullBranchOutcome(string branch, Refs? before, Refs after)
    {
        if (before is null)
            return null;
        string? old = before.LocalBranches
            .FirstOrDefault(local => string.Equals(local.Name, branch, StringComparison.Ordinal))?.Commit;
        if (after.LocalBranches.FirstOrDefault(local => string.Equals(local.Name, branch, StringComparison.Ordinal))
                ?.Commit is not { } now)
        {
            return null;
        }

        return string.Equals(old, now, StringComparison.Ordinal)
            ? "Already up to date. Nothing to pull."
            : $"{branch} is now at {ShortHash(now)}.";
    }

    /// <summary>A push as the Mac's Write.push: the local <paramref name="Branch"/>, the <paramref name="Remote"/>, the
    /// remote branch (null: the same name), <c>-u</c>, and the lease of a force push. All raw; Core checks them.</summary>
    private sealed record PushWrite(string Branch, string Remote, string? RemoteBranch, bool SetUpstream, string? Lease)
    {
        /// <summary>The remote-tracking branch it updates: <c>origin/main</c>.</summary>
        public string Destination => $"{Remote}/{RemoteBranch ?? Branch}";
    }

    /// <summary>A rejected push's Force Push offer: the push with its lease, how far the branch is ahead of and behind
    /// its upstream, whether it is the checked-out branch (Pull is offered then), and the rejection (its toast when the
    /// offer is not shown).</summary>
    private sealed record ForcePushOffer(PushWrite Push, int Ahead, int Behind, bool CanPull, Exception Error);
}
