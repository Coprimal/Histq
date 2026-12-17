// A tab's AI chat (AIChatModel): its saved chats live in the state root's `ai-chat\<stateKey>.json`, so each worktree
// has its own. Each send reads the worktree's `.aiignore` digest that decides which saved contexts may be sent again
// (one that can't be read fails the turn: nothing is sent). The chat's git tools run with the read environment (never a
// profile's write identity) and the `.aiignore` read before each call. Closing the tab or the window stops a running
// chat. Ported from RepoSession+AIChat.swift at ee39bcc (makeAIChat 1-63, toggleAIChat / stopAIChat 294-320).
//
// Windows:
// - The chat is made on its first use on the UI thread (the bubble's layout, the header button), never with the
//   session: a launch session is made on a worker before any window exists, and the model takes the UI thread's queue.
// - Its delegates run off the UI thread. Until git and the repo's folders are resolved for the tab (a launch's first
//   seconds) they wait for them, at most 10 s: then, as for a repo whose folders are never resolved (a bare or network
//   one), a tool call answers "The repository can't be read" without running git and the digest is null (the Mac's
//   missing backend). The tab's folder never stands in for the worktree's root.
// - A tab whose layout is unmounted (it left the kept tabs, TabContentHost) disposes its session, which stops its
//   chat's turn too; on the Mac only closing the tab or the window does.
// - Its git tools run in the worktree's root (the resolved folders' worktree, the Mac's directories.worktree) with
//   that folder's read environment, as the other reads of the tab do; the Mac runs them in the tab's folder.
// - The settings tools never reach `RunAIChatToolAsync`: the chat runs them against AISettingsCatalog itself.
//
// Explain and Add to AI Chat (RepoSession+AIChat.swift 64-87 explainInChat, 207-276 addToAIChat / explainInChat(refs:) /
// branchReference, 305-353 aiChatContext / aiChatFiltered at ee39bcc): the card opens in the click's call and the new
// chat's entries show in it; the diff or the references are read off the UI thread with the read environment and
// filtered with the worktree's `.aiignore`, whose digest stamps the context (read once, so the two agree). A branch's
// base is read off the UI thread after the card opened; a branch without one gets the Mac's warning toast.
// Windows:
// - The diffs and references are read in the worktree's root (the resolved folders' worktree), as the git tools are;
//   the Mac reads them in the tab's folder. While git or the repo's folders are not resolved (AIRepoAsync gives null)
//   the turn fails with "The repository can't be read; nothing was sent." (AIJobError.Kind.RepositoryUnreadable, a
//   Windows text); once the tab closed it ends quietly, as the Mac's builder throws CancellationError when its session
//   is gone.
// - An Explain's user line holds the commit's subject: it is made safe to show (DisplayText.Sanitize).
//
// The result card (Generate Message, Improve, the squash's and Create Pull Request's Generate; RepoSession.swift
// 5140-5190 startAI / aiPrompt(for:) / closeAI and 5238-5365 aiLanguages / aiPrompt / aiIgnore at ee39bcc, and
// RepoSession+AIChat.swift 122-148 continueInChat(run:) / openAIChatAfterForm): `StartAI` opens the card in the click's
// call and starts its run (AIResultSheet.cs); the job's content is read off the UI thread with the read environment in
// the worktree's root, filtered with its `.aiignore` (read once, so the digest agrees) and budgeted, then the answer
// streams in. Cancel, Escape, Close, Apply, the tab hidden (another tab selected), the tab closed or its layout
// unmounted, and the window closed stop the run and close the card (`CloseAI`).
// Windows:
// - Settings › AI's languages and the job's instructions are read as the job starts, off the UI thread (a preferences
//   write holds them while it saves the file), not at the click; the branch is taken at the click.
// - The diffs and logs are read in the worktree's root (as the chat's), the Mac's in the tab's folder; the squash job
//   needs the repo's folders too (for its digest), so while they are not resolved it fails as "can't be read".
// - The Mac's page change (Settings or onboarding over the window) has no Windows twin: Settings is its own window.
// - Continue in Chat over a form (the card was opened with the form's ContentDialog) opens the chat once that dialog
//   closed, as the Mac's openAIChatAfterForm does when the form's request is cleared.
//
// The conflict editor's AI (RepoSession.swift 5191-5210 startAIBatch / closeAIBatch and 5299-5347 the resolution's
// prompt / resolutionIntent, RepoSession+AIChat.swift 88-102 explainConflictInChat, 154-206 continueInChat(batch:) /
// seedAnswer at ee39bcc): Suggest Resolution opens the result card on the current conflict (its Apply:
// ApplyAIResolutions, RepoTabSession.Conflict.cs); Suggest All opens its card (AIBatchSheet.cs) in the click's call and
// asks every unresolved region one after another, each prompt built off the UI thread with `.aiignore` read again (a
// file it matches fails the region, nothing is sent); Explain Conflict opens a chat on the current conflict. CloseAI
// closes the Suggest All card too, so Cancel, Close, a tab change, closing the tab or the window stop the region being
// asked.
// Windows:
// - Output's open edit box is applied before Suggest All takes its regions (the Mac's Output has no box): typed text
//   counts as resolved.
// - The region's path in the titles and chat labels is made safe to show (DisplayText.Sanitize); the prompts get it
//   raw, in a data block.
//
// Catch Up (RepoSession.swift 5210-5237 openCatchUp(above:) / openCatchUp(commits:) / closeCatchUp, and
// RepoSession+AIChat.swift 44-63 catchUpOverheadBytes / catchUpStats and 218-229 catchUpInChat at ee39bcc): the click
// opens the sheet (CatchUpSheet.cs) in its own call on the log and refs shown then, the clicked commit's index looked
// up at once, so a reload never shifts the range; its builds (CatchUpRequest.cs) read the numstat, `.aiignore` and
// the context off the UI thread. Summarize closes the sheet and sends the prebuilt list as a new chat, stamped with
// the digest of the `.aiignore` it was filtered with. CloseAI closes the sheet too, so Cancel, Escape, a tab change,
// closing the tab or the window stop the build in flight.
// Windows:
// - The numstat and `.aiignore` are read in the worktree's root (as the chat's), the Mac's in the tab's folder.
// - The overhead counts the text-tool section only while a tool is offered (the Windows chat sends none without one).
//
// Ask AI on a failure toast (RepoSession+AIChat.swift 103-127 askAIAboutFailure, RepoSession.swift 7034-7050 report at
// ee39bcc): an operation's failure toast (not a stop on conflicts) carries its title and git's whole message, and a
// failed commit's message only when the commit box could not put it back because the box changed meanwhile
// (WriteProblem.AskAI, RepoOperation.LostMessage; WIPPanel.swift 1004-1032); nothing about it is sent before the click.
// The click opens a new chat in its own call; off the UI thread the text is filtered with the worktree's `.aiignore`,
// redacted and cut (AIPrompts.ChatErrorContext), then sent as data blocks.
// Windows:
// - `.aiignore` is read in the worktree's root (as the chat's), the Mac's in the tab's folder.
// - The commit message's lines naming an excluded file are left out too (the Mac's filter takes git's message only).
//
// A pull request's Resolve with AI and its page's AI menu (M11 task 13.1; RepoSession.swift pendingAIBatchPath 1420-1423,
// 3765-3766, 3904 and 4865-4882, RepoSession+AIChat.swift pullRequestReference 277-290 at d4ecc67): the conflicted path
// Resolve with AI opened waits for its load, then Suggest All starts on its own (SetPendingAIBatch); the page's Explain
// and Add to AI Chat take the pull request's reference built at the click (PullRequestReference), whose title and
// description reach the model only in data blocks.
// Windows:
// - The start also waits for the file's `.aiignore` check (read after the load is handed out here), and a file it
//   excludes or can't decide on gets a warning toast instead; hiding the tab or another AI card drops the wait too.
// - The pull request's title and description are redacted (DisplayText.RedactSecrets) before they go in the reference.
using System.Text;
using Histq.App.AI;
using Histq.App.AI.Chat;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Histq.App.Repo;

internal sealed partial class RepoTabSession
{
    /// <summary>How long a chat's repository read waits for git to be resolved for the tab.</summary>
    private static readonly TimeSpan AIRunnerWait = TimeSpan.FromSeconds(10);

    private AIChatModel? _aiChat;

    /// <summary>The tab's chat, made on first use. UI thread. A tab already closed gets a stopped chat that sends
    /// nothing.</summary>
    internal AIChatModel AIChat
    {
        get
        {
            if (_aiChat is { } chat)
                return chat;
            chat = new AIChatModel(
                _preferences, _ownStateDir, _path, () => AIChatSystem(_preferences), AIChatIgnoreDigestAsync,
                AIChatResolveAsync, RunAIChatToolAsync);
            _aiChat = chat;
            if (_disposed)
                chat.Dispose();
            return chat;
        }
    }

    /// <summary>The header's AI button (phase 8): opens the chat; when it shows already, closes it and hides the
    /// bubble. UI thread.</summary>
    internal void ToggleAIChat()
    {
        AIChatModel chat = AIChat;
        if (chat.IsExpanded && !AISetup.Shared.ChatBubbleHidden)
        {
            chat.IsExpanded = false;
            AISetup.Shared.SetChatBubbleHidden(true);
        }
        else
        {
            chat.IsExpanded = true;
        }
    }

    // MARK: Explain and Add to AI Chat (UI thread)

    /// <summary>Add to AI Chat: <paramref name="references"/> become chips of the current chat and the card opens, in
    /// this call; nothing is read or sent. UI thread.</summary>
    internal void AddToAIChat(IReadOnlyList<AIChatReference> references)
    {
        AIChatModel chat = AIChat;
        chat.Attach(references);
        chat.IsExpanded = true;
    }

    /// <summary>Explain on references: the card opens and a new chat with its user line shows in this call; the
    /// references are read off the UI thread, then sent. UI thread.</summary>
    internal void ExplainInChat(IReadOnlyList<AIChatReference> references)
    {
        AIChatModel chat = AIChat;
        chat.IsExpanded = true;
        chat.Explain(references);
    }

    /// <summary>The commit card's Explain (the Mac's <c>explainInChat(.explainCommit)</c>): a new chat "Explain commit
    /// &lt;7&gt; &lt;subject&gt;" opens in this call; the commit's diff is read and filtered off the UI thread, then sent
    /// with <paramref name="message"/> (the raw subject and body; a stash's message). UI thread.</summary>
    internal void ExplainCommitInChat(string hash, string message)
    {
        int newline = message.IndexOfAny(['\n', '\r']);
        string subject = (newline < 0 ? message : message[..newline]).Trim();
        string label = DisplayText.Sanitize(
            "Explain commit " + AIChatModel.ShortHash(hash) + (subject.Length == 0 ? "" : " " + subject));
        AIChatModel chat = AIChat;
        chat.IsExpanded = true;
        chat.StartExplain(
            label, "Explain this commit.", "explain-commit", null,
            ct => WithAIRepoAsync(
                (runner, root, env, token) => ExplainCommitContextAsync(hash, message, runner, root, env, token), ct));
    }

    /// <summary>The commit box's Explain (the Mac's <c>explainInChat(.explainWorkingChanges)</c>): a new chat "Explain
    /// the uncommitted changes" opens in this call; the staged and unstaged diffs are read and filtered off the UI
    /// thread, then sent. UI thread.</summary>
    internal void ExplainWorkingChangesInChat()
    {
        AIChatModel chat = AIChat;
        chat.IsExpanded = true;
        chat.StartExplain(
            "Explain the uncommitted changes", "Explain these working changes.", "explain-wip", null,
            ct => WithAIRepoAsync(ExplainWorkingChangesContextAsync, ct));
    }

    /// <summary>A local branch's Add to AI Chat (GraphMenus.swift aiBranch): the card opens in this call; the branch's
    /// base (<see cref="BranchReferenceAsync"/>) is read off the UI thread, then it becomes a chip, or a warning toast
    /// says it has none. UI thread.</summary>
    internal void AddBranchToAIChat(string name) => WithBranchReference(name, reference => AddToAIChat([reference]));

    /// <summary>A local branch's Explain: as <see cref="AddBranchToAIChat"/>, then a new chat sends it at once. UI
    /// thread.</summary>
    internal void ExplainBranchInChat(string name) => WithBranchReference(name, reference => ExplainInChat([reference]));

    /// <summary>The clicked commit, or the selected commits (graph order, newest first) when it is one of 2 or more of
    /// them (GraphMenus.swift aiCommit). <paramref name="selection"/> holds only commits (no WIP row, stash or other
    /// worktree's row).</summary>
    internal static AIChatReference CommitReference(string hash, IReadOnlyList<string> selection) =>
        new AIChatReference.Commits(selection.Count >= 2 && selection.Contains(hash, StringComparer.Ordinal)
            ? [.. selection]
            : [hash]);

    /// <summary>The WIP row's staged changes, or its unstaged ones.</summary>
    internal static AIChatReference WipReference(bool staged) => new AIChatReference.Wip(staged);

    /// <summary>A commit's file row: the file's change in that commit (<paramref name="path"/> root-relative, as git
    /// writes it).</summary>
    internal static AIChatReference FileReference(string hash, string path) => new AIChatReference.FileInCommit(hash, path);

    /// <summary>
    /// Local branch <paramref name="name"/> as a <see cref="AIChatReference.Branch"/>, both as full ref names (a tag of
    /// the same name never wins). Its base: the base of the open pull request whose head is its upstream (the badge's
    /// chip), else the remote default branch (<c>origin/HEAD</c>, read off the UI thread), else the local <c>main</c> or
    /// <c>master</c>; only refs that exist, never the branch itself. Null when the branch or every base is missing.
    /// Starts on the UI thread (the refs and the chips are read there).
    /// </summary>
    internal async Task<AIChatReference?> BranchReferenceAsync(string name)
    {
        if (ShownRefs is not { } refs
            || refs.LocalBranches.FirstOrDefault(each => string.Equals(each.Name, name, StringComparison.Ordinal))
                is not { } branch)
        {
            return null;
        }

        AIChatReference Reference(string @base) => new AIChatReference.Branch(branch.RefName, @base);
        IReadOnlyDictionary<string, PullRequestChip>? chips = _hosting?.BranchPullRequests;
        if (branch.Upstream is { } upstream && chips is not null && chips.TryGetValue(upstream, out PullRequestChip? chip)
            && refs.RemoteBranches.FirstOrDefault(each => string.Equals(each.Name, chip.Base, StringComparison.Ordinal))
                is { } tracking)
        {
            return Reference(tracking.RefName);
        }

        if (await Task.Run(RemoteDefaultBranchAsync) is { } head
            && refs.RemoteBranches.Any(each => string.Equals(each.RefName, head, StringComparison.Ordinal)))
        {
            return Reference(head);
        }

        LocalBranch? fallback = new[] { "main", "master" }
            .Select(main => refs.LocalBranches.FirstOrDefault(each =>
                string.Equals(each.Name, main, StringComparison.Ordinal)
                && !string.Equals(each.RefName, branch.RefName, StringComparison.Ordinal)))
            .FirstOrDefault(each => each is not null);
        return fallback is null ? null : Reference(fallback.RefName);
    }

    /// <summary>Opens the card in this call, then hands the branch's reference to <paramref name="perform"/> once its
    /// base is read; a branch without one gets the Mac's warning toast. Nothing happens once the tab closed.</summary>
    private void WithBranchReference(string name, Action<AIChatReference> perform)
    {
        AIChat.IsExpanded = true;
        _ = WithBranchReferenceAsync(name, perform);
    }

    private async Task WithBranchReferenceAsync(string name, Action<AIChatReference> perform)
    {
        AIChatReference? reference;
        try
        {
            reference = await BranchReferenceAsync(name);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession (branch reference)", error);
            return;
        }

        if (_disposed)
            return;
        if (reference is null)
        {
            WriteFailed?.Invoke(Warning("AI Chat", $"{DisplayText.Sanitize(name)} has no base branch to compare with."));
            return;
        }

        perform(reference);
    }

    /// <summary><c>origin/HEAD</c>'s target (<c>refs/remotes/origin/main</c>), read with the read environment in the
    /// worktree's root; null when it is not set, git or the repo's folders are not resolved, or the read fails. Off the
    /// UI thread.</summary>
    private async Task<string?> RemoteDefaultBranchAsync()
    {
        try
        {
            GitResult result = await WithAIRepoAsync(
                (runner, root, env, token) => runner.RunAsync(
                    ["symbolic-ref", "-q", "refs/remotes/origin/HEAD"], root, env, allowedExitCodes: [0, 1], ct: token),
                CancellationToken.None).ConfigureAwait(false);
            if (result.ExitCode != 0)
                return null;
            string reference = result.Text.Trim();
            return reference.StartsWith("refs/remotes/", StringComparison.Ordinal) ? reference : null;
        }
        catch (Exception error) when (
            error is GitError or AIJobError or OperationCanceledException or ObjectDisposedException)
        {
            return null;
        }
    }

    // MARK: The result card (UI thread, but for the prompt builders)

    /// <summary>The result card's run while the card shows; null while none does.</summary>
    private AIRun? _aiRun;

    /// <summary>The result card while it shows.</summary>
    private AIResultSheet? _aiSheet;

    /// <summary>The result card's run while the card shows (running or finished); null while none does. A form under
    /// the card (Create Pull Request) never runs its own action while this is set. UI thread.</summary>
    internal AIRun? AIResultRun => _aiRun;

    /// <summary>The result card while it shows; null while none does. UI thread.</summary>
    internal AIResultSheet? AIResultCard => _aiSheet;

    /// <summary>
    /// An AI button's click (Generate Message, Improve, the squash's or Create Pull Request's Generate): the result card
    /// opens over <paramref name="root"/>'s window in this call (its skeleton shows in the click's frame), and a card
    /// already open closes first; the job's content is read and its prompt built off the UI thread, then the answer
    /// streams in. Apply hands the answer (<see cref="AIPrompt.Answer"/>) to <paramref name="apply"/> on the UI thread,
    /// then the card closes. <paramref name="form"/>: the ContentDialog the card opens over (the rebase sheet, the Create
    /// Pull Request form), which stays open under it; Continue in Chat then opens the chat once it closed. Only a click
    /// gets here. Nothing happens once the tab closed. UI thread.
    /// </summary>
    internal void StartAI(AIJob job, XamlRoot root, Action<string> apply, ContentDialog? form = null)
    {
        if (_disposed)
            return;
        CloseAI();
        AISetup setup = AISetup.Shared;
        var run = new AIRun(job, setup.Provider, setup.Model(setup.Provider), apply);
        _aiRun = run;
        AIResultSheet sheet = AIResultSheet.Show(root, this, run, form);
        _aiSheet = sheet;
        run.Start(AIPromptFor(job));
        // Last: its QA hook may close the card, the tab or the window here (CloseAI then cancels the run).
        sheet.AnnounceShown();
    }

    /// <summary>Cancel, Escape, Close, Apply, the tab hidden, closed or unmounted, the window closed, a new job: stops
    /// the result card's job (its stream, if any) and closes the card, and the Suggest All card with its batch
    /// (<see cref="CloseAIBatch"/>). UI thread.</summary>
    internal void CloseAI()
    {
        // Another card, the tab hidden or closed: Resolve with AI's Suggest All no longer starts on its own.
        SetPendingAIBatch(null, null);
        AIRun? run = _aiRun;
        AIResultSheet? sheet = _aiSheet;
        _aiRun = null;
        _aiSheet = null;
        run?.Cancel();
        sheet?.Dismiss();
        CloseAIBatch();
        CloseCatchUp();
    }

    /// <summary>
    /// Continue in Chat on a finished card: closes only the card (a <paramref name="form"/> under it stays, with its
    /// input), then a new chat is seeded in this call with the job's title as the user's line, a fixed sentence for the
    /// model, the job's data blocks (<see cref="AIPrompt.Data"/>, never <see cref="AIPrompt.User"/>) as the hidden
    /// context, stamped with the digest of the <c>.aiignore</c> they were filtered with
    /// (<see cref="AIRun.IgnoreDigest"/>), and the answer as the assistant's entry. Nothing is sent until the user
    /// follows up. The chat card opens at once, or once <paramref name="form"/> closed. UI thread.
    /// </summary>
    internal void ContinueInChat(AIRun run, ContentDialog? form)
    {
        if (_disposed || run.Prompt is not { } prompt || run.Answer is not { } answer)
            return;
        CloseAI();
        AIChatModel chat = AIChat;
        chat.Seed(
            run.Job.Title, run.Job.SeedModelText, AIPrompts.ChatSeedContext(prompt.Data), SeedAnswer(answer),
            run.IgnoreDigest);
        if (form is null)
        {
            chat.IsExpanded = true;
            return;
        }

        void OpenAfterForm(ContentDialog dialog, ContentDialogClosedEventArgs args)
        {
            dialog.Closed -= OpenAfterForm;
            if (!_disposed)
                AIChat.IsExpanded = true;
        }

        form.Closed += OpenAfterForm;
    }

    /// <summary>The assistant's entry of a seed (seedAnswer): an empty resolution ("delete both sides") as an app note,
    /// since an empty entry is never kept.</summary>
    private static string SeedAnswer(string answer) =>
        string.IsNullOrWhiteSpace(answer) ? "(An empty resolution: delete both sides.)" : answer;

    // MARK: The conflict editor's AI (UI thread, but for the prompt builders)

    /// <summary>Suggest All's batch while its card shows; null while none does.</summary>
    private AIBatch? _aiBatch;

    /// <summary>Suggest All's card while it shows.</summary>
    private AIBatchSheet? _aiBatchSheet;

    /// <summary>Suggest All's batch while its card shows (running or ended); null while none does. UI thread.</summary>
    internal AIBatch? AIResolutionBatch => _aiBatch;

    /// <summary>Suggest All's card while it shows; null while none does. UI thread.</summary>
    internal AIBatchSheet? AIBatchCard => _aiBatchSheet;

    /// <summary>
    /// Suggest Resolution's click: the result card opens over <paramref name="root"/>'s window in this call on the open
    /// conflict's current region (<see cref="CurrentAIResolutionTarget"/>, taken now), and its answer streams in; its
    /// Apply replaces that region's Output (<see cref="ApplyAIResolutions"/>). The prompt reads <c>.aiignore</c> again
    /// off the UI thread: a file it matches (or one that can't be read) fails the card and nothing is sent. Nothing
    /// happens without a target (no loaded UTF-8 text conflict) or once the tab closed. UI thread.
    /// </summary>
    internal void SuggestResolution(XamlRoot root)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (_disposed || CurrentAIResolutionTarget() is not { } target)
            return;
        StartAI(new AIJob.Resolution(target), root, static _ => { });
    }

    /// <summary>
    /// Suggest All's click (startAIBatch): Output's open edit box applied first, then its card opens over
    /// <paramref name="root"/>'s window in this call (any AI card open closes first) and every unresolved region
    /// (<see cref="AIResolutionTargets"/>, taken now) is asked one after another, each prompt built off the UI thread
    /// with <c>.aiignore</c> read again (a file it matches fails every region; nothing is sent). Nothing happens when no
    /// conflict is left unresolved, or once the tab closed. UI thread.
    /// </summary>
    internal void SuggestAll(XamlRoot root)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (_disposed)
            return;
        FlushConflictEdits?.Invoke();
        IReadOnlyList<AIResolutionTarget> targets = AIResolutionTargets();
        if (targets.Count == 0)
            return;
        CloseAI();
        AISetup setup = AISetup.Shared;
        var batch = new AIBatch(targets, setup.Provider, setup.Model(setup.Provider));
        _aiBatch = batch;
        AIBatchSheet sheet = AIBatchSheet.Show(root, this, batch);
        _aiBatchSheet = sheet;
        batch.Start(AIPromptFor);
        // Last: its QA hook may close the card, the tab or the window here (CloseAI then cancels the batch).
        sheet.AnnounceShown();
    }

    // MARK: Resolve with AI's Suggest All (pendingAIBatchPath, RepoSession.swift 1420-1423, 3765-3766, 3904 and
    // 4865-4882 at d4ecc67)

    /// <summary>The conflicted path a pull request's Resolve with AI opened (<see cref="ResolvePullRequestConflicts"/>):
    /// its Suggest All can only start once the file has loaded, so it waits here; null while none waits. UI
    /// thread.</summary>
    private string? _pendingAIBatchPath;

    /// <summary>The window Resolve with AI was clicked in: Suggest All's card opens over it.</summary>
    private XamlRoot? _pendingAIBatchRoot;

    /// <summary>The session's file and conflict events are followed while a path waits.</summary>
    private bool _followsPendingAIBatch;

    /// <summary>The conflicted path whose Suggest All waits for its load (Resolve with AI); null while none does. UI
    /// thread.</summary>
    internal string? PendingAIBatchPath => _pendingAIBatchPath;

    /// <summary>
    /// <paramref name="path"/>'s Suggest All starts over <paramref name="root"/>'s window once its conflict has loaded
    /// (null: nothing waits any more). Selecting another file, closing the editor, a failed load, the tab hidden or
    /// another AI card (<see cref="CloseAI"/>) drop it. Once the file loaded: without a text conflict AI can suggest
    /// (only modify/delete or binary ones), a warning toast says so rather than open without AI, as on the Mac.
    /// Windows: <c>.aiignore</c> is checked after the load is handed out (<see cref="ConflictDocument.AIIgnore"/>), so the
    /// start waits for that check too, and a file it excludes (or one it can't decide on) gets a warning toast instead:
    /// Suggest All never starts on a file its own button would keep off. UI thread.
    /// </summary>
    private void SetPendingAIBatch(string? path, XamlRoot? root)
    {
        _pendingAIBatchPath = path;
        _pendingAIBatchRoot = path is null ? null : root;
        if (path is null)
        {
            if (_followsPendingAIBatch)
            {
                _followsPendingAIBatch = false;
                FileSelected -= OnPendingAIBatchFileSelected;
                ConflictChanged -= OnPendingAIBatchConflictChanged;
            }

            return;
        }

        if (_followsPendingAIBatch)
            return;
        _followsPendingAIBatch = true;
        FileSelected += OnPendingAIBatchFileSelected;
        ConflictChanged += OnPendingAIBatchConflictChanged;
    }

    /// <summary>A pending Suggest All belongs to the conflict Resolve with AI opened, never to another file.</summary>
    private void OnPendingAIBatchFileSelected(FileTarget? target)
    {
        if (_pendingAIBatchPath is { } path && !(target is { IsConflict: true } && string.Equals(target.File.Path, path, StringComparison.Ordinal)))
            SetPendingAIBatch(null, null);
    }

    /// <summary>The open conflict's load landed (or its <c>.aiignore</c> check): Suggest All starts on its first load
    /// only, on the next dispatcher turn, so the editor shows the file first.</summary>
    private void OnPendingAIBatchConflictChanged()
    {
        if (_pendingAIBatchPath is not { } path || _disposed)
            return;
        if (OpenFile is not { IsConflict: true } open || !string.Equals(open.File.Path, path, StringComparison.Ordinal))
        {
            SetPendingAIBatch(null, null);
            return;
        }

        switch (Conflict)
        {
            case ConflictState.Loading:
                return;
            case ConflictState.Loaded { Document: { } document }:
                if (document.Merge is null || AIResolutionTargets().Count == 0)
                {
                    SetPendingAIBatch(null, null);
                    WriteFailed?.Invoke(Warning("Resolve with AI",
                        "No text conflicts for AI to suggest — resolve them in the conflict editor."));
                    return;
                }

                if (document.AIIgnore == ConflictAIIgnore.Checking)
                    return;
                XamlRoot? root = _pendingAIBatchRoot;
                SetPendingAIBatch(null, null);
                if (document.AIIgnore != ConflictAIIgnore.Allowed)
                {
                    WriteFailed?.Invoke(Warning("Resolve with AI", document.AIIgnore == ConflictAIIgnore.Excluded
                        ? "This file is excluded by .aiignore: nothing was sent. Resolve it in the conflict editor."
                        : "Histq can't tell whether .aiignore allows this file: nothing was sent. Resolve it in the conflict editor."));
                    return;
                }

                bool hidden;
                lock (_gate)
                    hidden = _hidden;
                if (root is null || hidden || !AISetup.Shared.ShowFeatures)
                    return;
                int loadId = document.LoadId;
                DispatcherQueue? dispatcher;
                lock (_gate)
                    dispatcher = _dispatcher;
                dispatcher?.TryEnqueue(DispatcherQueuePriority.Low, () =>
                {
                    bool stillHidden;
                    lock (_gate)
                        stillHidden = _hidden;
                    // Still the same load of the same file, shown: a click meanwhile wins.
                    if (_disposed || stillHidden || OpenFile is not { IsConflict: true } still
                        || !string.Equals(still.File.Path, path, StringComparison.Ordinal)
                        || Conflict is not ConflictState.Loaded { Document: { } current } || current.LoadId != loadId
                        || _aiBatch is not null)
                    {
                        return;
                    }

                    try
                    {
                        SuggestAll(root);
                    }
                    catch (Exception error)
                    {
                        CrashLog.Recovered("RepoTabSession (Resolve with AI's Suggest All)", error);
                    }
                });
                return;
            default:
                // A failed load, or no conflict any more.
                SetPendingAIBatch(null, null);
                return;
        }
    }

    // MARK: The pull request page's AI menu (PRDetailView.swift 2825-2844 aiMenu, GraphMenus.swift 1704-1709
    // aiPullRequest, RepoSession+AIChat.swift 277-290 pullRequestReference at d4ecc67)

    /// <summary>
    /// <paramref name="pull"/> as a chat reference (pullRequestReference), built at the click: its number, title and
    /// description, and its branches as this repository's full ref names (the code host remote's tracking branch, else
    /// the local branch of that name; "" when neither exists, and the head always "" for a fork's pull request, whose
    /// branch of that name here would be another one). The title and description are the host's text: untrusted, they
    /// go to the model only in data blocks (<see cref="AIChatReference"/>'s context). Windows: they are redacted first
    /// (<see cref="DisplayText.RedactSecrets"/>), as Ask AI's text is. UI thread (reads the refs handed out).
    /// </summary>
    internal AIChatReference PullRequestReference(HostedPullRequest pull)
    {
        ArgumentNullException.ThrowIfNull(pull);
        string? remote = Hosting.Api?.Remote;
        Refs? refs = ShownRefs;
        string Local(string branch)
        {
            if (refs is null)
                return "";
            if (remote is not null && refs.RemoteBranches.FirstOrDefault(each =>
                    string.Equals(each.Name, $"{remote}/{branch}", StringComparison.Ordinal)) is { } tracking)
            {
                return tracking.RefName;
            }

            return refs.LocalBranches.FirstOrDefault(each => string.Equals(each.Name, branch, StringComparison.Ordinal))
                ?.RefName ?? "";
        }

        return new AIChatReference.PullRequest(
            pull.Number, DisplayText.RedactSecrets(pull.Title), DisplayText.RedactSecrets(pull.Body ?? ""),
            Local(pull.Base.Ref), pull.IsFromSameRepository ? Local(pull.Head.Ref) : "");
    }

    /// <summary>Suggest All's Cancel stops only the batch (its card stays); its Close or Apply, and
    /// <see cref="CloseAI"/>, stop the region being asked and close the card (closeAIBatch). UI thread.</summary>
    internal void CloseAIBatch()
    {
        AIBatch? batch = _aiBatch;
        AIBatchSheet? sheet = _aiBatchSheet;
        _aiBatch = null;
        _aiBatchSheet = null;
        // The card first: a closing card raises no "batch finished" for the cancel.
        sheet?.Dismiss();
        batch?.Cancel();
    }

    /// <summary>Explain Conflict's click: a new chat on the open conflict's current region
    /// (<see cref="CurrentAIResolutionTarget"/>, taken now; nothing without one). UI thread.</summary>
    internal void ExplainConflictInChat()
    {
        if (!_disposed && CurrentAIResolutionTarget() is { } target)
            ExplainConflictInChat(target);
    }

    /// <summary>
    /// Explain Conflict (explainConflictInChat): a new chat "Explain conflict k of &lt;path&gt;" for the region
    /// <paramref name="target"/> (captured at the click) opens in this call and the card expands; the worktree's
    /// <c>.aiignore</c> is read and the context built off the UI thread (<see cref="AIPrompts.ChatConflictContext"/>),
    /// then sent. A file <c>.aiignore</c> matches fails the turn with "This file is excluded by .aiignore; nothing was
    /// sent.", one that can't be read with its own text: nothing is sent. Nothing is written. UI thread.
    /// </summary>
    internal void ExplainConflictInChat(AIResolutionTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        AIChatModel chat = AIChat;
        chat.IsExpanded = true;
        chat.StartExplain(
            $"Explain conflict {target.Conflict + 1} of {DisplayText.Sanitize(target.Path)}",
            "Explain this merge conflict.", "explain-conflict", null,
            ct => WithAIRepoAsync(
                async (runner, root, env, token) =>
                {
                    AIIgnore? ignore = await AIIgnore.LoadAsync(root, runner, env, token).ConfigureAwait(false);
                    if (ignore?.Matches(target.Path) == true)
                        throw new AIJobError(AIJobError.Kind.FileIgnored);
                    string text = AIPrompts.ChatConflictContext(
                        target.Path, target.Base, target.A, target.B, target.Labels, target.Operation);
                    return new AIChatContext(text, AIIgnore.Digest(ignore));
                },
                ct));
    }

    /// <summary>
    /// Ask AI on a failure toast (askAIAboutFailure, RepoSession+AIChat.swift 103-127 at ee39bcc): a new chat shown as
    /// "Why did &lt;title&gt; fail?" opens in this call and the card expands; <paramref name="failure"/> (the operation's
    /// title, git's whole message with hook output, a failed commit's message the box could not put back), captured when
    /// the toast was made and taken at the click, is filtered with the worktree's <c>.aiignore</c> (lines naming a file
    /// it excludes are left out), redacted (<see cref="DisplayText.RedactSecrets"/>, URL credentials included) and cut
    /// (<see cref="AIPrompts.ErrorTail"/>) off the UI thread by <see cref="AIPrompts.ChatErrorContext"/>, stamped with
    /// that <c>.aiignore</c>'s digest, then sent as data blocks. One that can't be read fails the turn: nothing is sent.
    /// Nothing happens once the tab closed. UI thread.
    /// </summary>
    internal void AskAIAboutFailure(AIFailure failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        if (_disposed)
            return;
        string shown = DisplayText.Sanitize(DisplayText.RedactSecrets(failure.Title), 200);
        QaAskAIClicked(shown.Length, failure.CommitMessage is not null);
        AIChatModel chat = AIChat;
        chat.IsExpanded = true;
        chat.StartExplain(
            $"Why did {shown} fail?", "Explain why this git operation failed and how to fix it.", "ask-ai", null,
            ct => WithAIRepoAsync(
                async (runner, root, env, token) =>
                {
                    AIIgnore? ignore = await AIIgnore.LoadAsync(root, runner, env, token).ConfigureAwait(false);
                    string text = AIPrompts.ChatErrorContext(
                        failure.Title, failure.Message, failure.CommitMessage, ignore);
                    return new AIChatContext(text, AIIgnore.Digest(ignore));
                },
                ct));
    }

    /// <summary>QA: Ask AI on a failure toast was clicked: the length of the title in its chat line (redacted and
    /// sanitized, in UTF-16 units) and whether a failed commit's message goes with it. Never the
    /// text.</summary>
    partial void QaAskAIClicked(int titleLength, bool commitMessage);

    /// <summary>
    /// Continue in Chat on Suggest All's card (continueInChat(batch:)): the card closes, then a new chat is seeded in this
    /// call with "Suggest All for &lt;path&gt;" as the user's line, a fixed sentence for the model, the regions that
    /// finished (each one's data blocks after its "Conflict k:" line) in one hidden context cut to
    /// <see cref="AIPrompts.DiffBudget"/>, and one assistant entry listing their answers, each fenced. The context is
    /// stamped with the regions' <c>.aiignore</c> digest only when every region was built with the same one; otherwise
    /// it has none, so it is left out of every request. Nothing is sent until the user follows up. Nothing happens
    /// without a finished region or once the tab closed. UI thread.
    /// </summary>
    internal void ContinueInChat(AIBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (_disposed)
            return;
        var done = new List<(AIResolutionTarget Target, AIPrompt Prompt, string Answer, string? Digest)>();
        for (int index = 0; index < batch.Targets.Count; index++)
        {
            AIRun run = batch.Runs[index];
            if (run.Prompt is { } prompt && run.Answer is { } answer)
                done.Add((batch.Targets[index], prompt, answer, run.IgnoreDigest));
        }

        if (done.Count == 0)
            return;
        string path = done[0].Target.Path;
        string? digest = done.TrueForAll(region => string.Equals(region.Digest, done[0].Digest, StringComparison.Ordinal))
            ? done[0].Digest
            : null;
        CloseAI();
        string context = AIPrompts.ChatSeedContext(
            [.. done.Select(region => (region.Target.Conflict + 1, region.Prompt.Data))]);
        IEnumerable<string> answers = done.Select(region =>
        {
            string text = SeedAnswer(region.Answer);
            string fence = new('`', Math.Max(3, LongestBacktickRun(text) + 1));
            return $"Conflict {region.Target.Conflict + 1}:\n\n{fence}\n{text}{(text.EndsWith('\n') ? "" : "\n")}{fence}";
        });
        AIChatModel chat = AIChat;
        chat.Seed(
            $"Suggest All for {DisplayText.Sanitize(path)}",
            "Earlier you wrote conflict resolutions for the data below; your answers follow.",
            context, string.Join("\n\n", answers), digest);
        chat.IsExpanded = true;
    }

    private static int LongestBacktickRun(string text)
    {
        int longest = 0, run = 0;
        foreach (char character in text)
        {
            run = character == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        return longest;
    }

    /// <summary>What a run of <paramref name="job"/> builds its prompt with: the branch is taken now (at the click),
    /// the rest is read off the UI thread with the read environment in the worktree's root (<see cref="WithAIRepoAsync"/>:
    /// "can't be read" while git or the repo's folders are not resolved; cancelled once the tab closed). UI
    /// thread.</summary>
    private Func<CancellationToken, Task<(AIPrompt Prompt, string? IgnoreDigest)>> AIPromptFor(AIJob job)
    {
        string? branch = ShownRefs?.Head switch
        {
            Head.Branch head => head.Name,
            Head.Unborn unborn => unborn.Name,
            _ => null,
        };
        Preferences preferences = _preferences;
        return ct => WithAIRepoAsync(
            (runner, root, env, token) => AIPromptAsync(job, preferences, branch, runner, root, env, token), ct);
    }

    /// <summary>
    /// The prompt of <paramref name="job"/> and the <see cref="AIIgnore.Digest"/> of the <c>.aiignore</c> it was
    /// filtered with, in the commit messages' language with the job's own instructions (Settings › AI, read now):
    /// <list type="bullet">
    /// <item>A commit message: the staged diff, or with Amend the whole amended commit's
    /// (<see cref="DiffReader.PatchSource.StagedAgainstParent"/>), without what <c>.aiignore</c> and the skip list leave
    /// out; <see cref="AIJobError.Kind.NothingStaged"/> for nothing staged (not when amending). The branch (taken at the
    /// click) and the last 5 subjects (before the amended commit; none when they can't be read) go with it, and the
    /// current message only when amending.</item>
    /// <item>Improve: the commit's diff, filtered, never summary only (Apply replaces the whole message);
    /// <see cref="AIJobError.Kind.NoChanges"/> for a hash that is not an object id.</item>
    /// <item>A squash: the messages only (no diff, so nothing for <c>.aiignore</c> to leave out); an unreadable
    /// <c>.aiignore</c> only leaves the digest out.</item>
    /// <item>A pull request: the full messages of its last 50 commits (<see cref="AIJobError.Kind.NoCommits"/>
    /// without one), the branch diff filtered (<see cref="AIJobError.Kind.AllIgnored"/> when nothing is left) and the
    /// template at its ref, a template file <c>.aiignore</c> matches skipped.</item>
    /// </list>
    /// An <c>.aiignore</c> that can't be read throws <see cref="AIIgnore.LoadError"/> (but for a squash), so nothing is
    /// sent unfiltered. Off the UI thread.
    /// </summary>
    private static async Task<(AIPrompt Prompt, string? IgnoreDigest)> AIPromptAsync(
        AIJob job, Preferences preferences, string? branch, GitRunner runner, string root,
        Dictionary<string, string> env, CancellationToken ct)
    {
        AIResponseLanguage language = AILanguage(preferences, PrefKey.AiCommitLanguage);
        string instructions = preferences.Get<string>(job switch
        {
            AIJob.PullRequest => PrefKey.AiPullRequestInstructions,
            AIJob.Resolution => PrefKey.AiConflictInstructions,
            _ => PrefKey.AiCommitInstructions,
        });
        switch (job)
        {
            case AIJob.CommitMessage commit:
            {
                string diff = await DiffReader.PatchTextAsync(
                    commit.Amend ? DiffReader.PatchSource.StagedAgainstParent : DiffReader.PatchSource.Staged,
                    runner, root, env, ct).ConfigureAwait(false);
                if (!commit.Amend && diff.Length == 0)
                    throw new AIJobError(AIJobError.Kind.NothingStaged);
                (string kept, string digest) = await AIFilteredAsync(diff, runner, root, env, ct).ConfigureAwait(false);
                IReadOnlyList<string> subjects = await RecentSubjectsAsync(
                    runner, root, env, commit.Amend ? "HEAD^" : "HEAD", ct).ConfigureAwait(false);
                bool current = commit.Amend && commit.CurrentMessage.Trim().Length > 0;
                AIPrompt prompt = AIPrompts.CommitMessage(
                    kept, language, commit.SummaryOnly, instructions, branch, subjects,
                    current ? commit.CurrentMessage : null);
                return (prompt, digest);
            }

            case AIJob.ImproveMessage improve:
            {
                if (!GitOperations.IsObjectID(improve.Hash))
                    throw new AIJobError(AIJobError.Kind.NoChanges);
                string diff = await DiffReader.PatchTextAsync(
                    DiffReader.PatchSource.Commit(improve.Hash), runner, root, env, ct).ConfigureAwait(false);
                (string kept, string digest) = await AIFilteredAsync(diff, runner, root, env, ct).ConfigureAwait(false);
                AIPrompt prompt = AIPrompts.CommitMessage(
                    kept, language, summaryOnly: false, instructions, currentMessage: improve.Message);
                return (prompt, digest);
            }

            case AIJob.SquashMessage squash:
            {
                AIPrompt prompt = AIPrompts.SquashMessage(squash.Messages, language, instructions);
                string? digest;
                try
                {
                    digest = AIIgnore.Digest(await AIIgnore.LoadAsync(root, runner, env, ct).ConfigureAwait(false));
                }
                catch (AIIgnore.LoadError)
                {
                    digest = null;
                }

                return (prompt, digest);
            }

            case AIJob.PullRequest pullRequest:
            {
                GitResult log = await runner.RunAsync(
                    ["log", "-z", "--no-show-signature", "--format=%B", "--max-count=50", "--end-of-options",
                        $"{pullRequest.Base}..{pullRequest.Head}", "--"],
                    root, env, ct: ct).ConfigureAwait(false);
                List<string> messages = [.. log.Text.Split('\0').Where(message => message.Trim().Length > 0)];
                if (messages.Count == 0)
                    throw new AIJobError(AIJobError.Kind.NoCommits);
                string diff = await DiffReader.PatchTextAsync(
                    DiffReader.PatchSource.Branch(pullRequest.Base, pullRequest.Head), runner, root, env, ct)
                    .ConfigureAwait(false);
                AIIgnore? ignore = await AIIgnore.LoadAsync(root, runner, env, ct).ConfigureAwait(false);
                if (AIPrompts.FilteredUnlessAllIgnored(diff, ignore) is not { } kept)
                    throw new AIJobError(AIJobError.Kind.AllIgnored);
                Func<string, bool>? skip = ignore is null ? null : path => ignore.Matches(path);
                string? template = await PullRequestTemplate.ReadAsync(
                    pullRequest.TemplateRef, runner, root, env, skip, pullRequest.Kind, ct: ct).ConfigureAwait(false);
                AIPrompt prompt = AIPrompts.PullRequest(messages, kept, template, language, instructions);
                return (prompt, AIIgnore.Digest(ignore));
            }

            case AIJob.Resolution resolution:
            {
                // The region's text was taken at the click; it is never translated. Its intent is read only once
                // `.aiignore` let the file through.
                AIResolutionTarget target = resolution.Target;
                AIIgnore? ignore = await AIIgnore.LoadAsync(root, runner, env, ct).ConfigureAwait(false);
                if (ignore?.Matches(target.Path) == true)
                    throw new AIJobError(AIJobError.Kind.FileIgnored);
                (AIDataLabel Label, string Text)? intent =
                    await ResolutionIntentAsync(target, runner, root, env, ct).ConfigureAwait(false);
                AIPrompt prompt = AIPrompts.SuggestResolution(
                    target.Path, target.Base, target.A, target.B, intent, instructions);
                return (prompt, AIIgnore.Digest(ignore));
            }

            default:
                throw new AIJobError(AIJobError.Kind.NoChanges);
        }
    }

    /// <summary>What the operation of a resolution is about (resolutionIntent; see
    /// <see cref="AIPrompts.SuggestResolution"/>): the full message of the commit being replayed or cherry-picked (the
    /// pseudo-ref the B pane reads), or the branches being merged (the pane labels, raw: they go in a data block). Null
    /// for a revert, applying patches, no operation, or when git can't read the message. Off the UI thread.</summary>
    private static async Task<(AIDataLabel Label, string Text)?> ResolutionIntentAsync(
        AIResolutionTarget target, GitRunner runner, string root, Dictionary<string, string> env, CancellationToken ct)
    {
        if (target.Operation == RepoState.Operation.Merge)
            return (AIDataLabel.MergeIntent, $"merge {target.Labels.B} into {target.Labels.A}");
        (AIDataLabel Label, string Reference)? replayed = target.Operation switch
        {
            RepoState.Operation.Rebase => (AIDataLabel.ReplayIntent, "REBASE_HEAD"),
            RepoState.Operation.CherryPick => (AIDataLabel.CherryPickIntent, "CHERRY_PICK_HEAD"),
            _ => null,
        };
        if (replayed is not { } pick)
            return null;
        try
        {
            GitResult output = await runner.RunAsync(
                ["log", "-1", "--no-show-signature", "--format=%B", "--end-of-options", pick.Reference, "--"], root, env,
                ct: ct).ConfigureAwait(false);
            return (pick.Label, output.Text);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // The Mac's try?: no intent, the region is still asked.
            return null;
        }
    }

    /// <summary>The subjects of the last 5 commits of <paramref name="range"/>, newest first (the Mac's
    /// <c>readSubjects</c>); none when they can't be read (an unborn branch, the root commit's parent). Off the UI
    /// thread.</summary>
    private static async Task<IReadOnlyList<string>> RecentSubjectsAsync(
        GitRunner runner, string root, Dictionary<string, string> env, string range, CancellationToken ct)
    {
        try
        {
            GitResult output = await runner.RunAsync(
                ["log", "-z", "--no-show-signature", "--format=%s", "--max-count=5", "--end-of-options", range, "--"],
                root, env, ct: ct).ConfigureAwait(false);
            return [.. output.Text.Split('\0').Where(subject => subject.Length > 0)];
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return [];
        }
    }

    // MARK: Catch Up (UI thread, but for its build)

    /// <summary>Catch Up's request while its sheet shows; null while none does.</summary>
    private CatchUpRequest? _catchUp;

    /// <summary>Catch Up's sheet while it shows.</summary>
    private CatchUpSheet? _catchUpSheet;

    /// <summary>Catch Up's request while its sheet shows; null while none does. UI thread.</summary>
    internal CatchUpRequest? ShownCatchUp => _catchUp;

    /// <summary>Catch Up's sheet while it shows; null while none does. UI thread.</summary>
    internal CatchUpSheet? CatchUpCard => _catchUpSheet;

    /// <summary>Catch Up From Here (openCatchUp(above:)): every commit above <paramref name="above"/> in the log shown
    /// now, its sheet over <paramref name="root"/>'s window. The index is looked up at the click, so a log reload while
    /// the menu was open never shifts the range. Nothing happens before the log loaded, for a commit not in it or
    /// without a newer one. UI thread.</summary>
    internal void OpenCatchUp(XamlRoot root, string above)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (ShownSnapshot is not { } snapshot || !snapshot.CommitIndex.TryGetValue(above, out int index))
            return;
        OpenCatchUp(root, snapshot, [.. Enumerable.Range(0, Math.Min(index, snapshot.Commits.Count))]);
    }

    /// <summary>Catch Up on these commits (openCatchUp(commits:), the selection): the ones found in the log shown now,
    /// its sheet over <paramref name="root"/>'s window. UI thread.</summary>
    internal void OpenCatchUp(XamlRoot root, IReadOnlyList<string> commits)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(commits);
        if (ShownSnapshot is not { } snapshot)
            return;
        List<int> candidates = [];
        foreach (string hash in commits)
        {
            if (snapshot.CommitIndex.TryGetValue(hash, out int index))
                candidates.Add(index);
        }

        candidates.Sort();
        OpenCatchUp(root, snapshot, candidates);
    }

    /// <summary>Catch Up's click: the sheet opens in this call on <paramref name="snapshot"/> (the log shown now) and
    /// the refs shown now, a sheet already open closing first; <paramref name="candidates"/> are indices into its
    /// commits. Nothing happens without candidates, once the tab closed, or while another dialog holds the window's
    /// <see cref="DialogGate"/> (the sheet holds it while it shows).</summary>
    private void OpenCatchUp(XamlRoot root, RepoSnapshot snapshot, IReadOnlyList<int> candidates)
    {
        if (_disposed || candidates.Count == 0)
            return;
        CloseCatchUp();
        if (DialogGate.IsShowing(root))
            return;
        var request = new CatchUpRequest(snapshot, ShownRefs, candidates, this);
        _catchUp = request;
        CatchUpSheet sheet = CatchUpSheet.Show(root, this, request);
        _catchUpSheet = sheet;
        request.Start();
        // Last: its QA hook may close the sheet, the tab or the window here (CloseCatchUp then cancels the build).
        sheet.AnnounceShown();
    }

    /// <summary>Catch Up's Cancel, Escape or Summarize, and <see cref="CloseAI"/> (closeCatchUp): stops the build in
    /// flight and closes the sheet. UI thread.</summary>
    internal void CloseCatchUp()
    {
        CatchUpRequest? request = _catchUp;
        CatchUpSheet? sheet = _catchUpSheet;
        _catchUp = null;
        _catchUpSheet = null;
        request?.Cancel();
        sheet?.Dismiss();
    }

    /// <summary>Catch Up's Summarize (or Send Anyway, catchUpInChat): closes the sheet and sends its prebuilt list
    /// (<see cref="CatchUpRequest.Prebuilt"/>, stamped with the digest of the <c>.aiignore</c> it was filtered with) as
    /// a new chat in the expanded card, its budget raised to <see cref="AIPrompts.CatchUpCeiling"/>. Nothing happens
    /// while the sheet can't send (a build pending, an error, no commit kept). UI thread.</summary>
    internal void CatchUpInChat()
    {
        if (_disposed || _catchUp is not { } request || request.Prebuilt is not { } prebuilt)
            return;
        int included = request.Included;
        CloseCatchUp();
        AIChatModel chat = AIChat;
        chat.IsExpanded = true;
        chat.StartExplain(
            $"Catch up on {included} commit{(included == 1 ? "" : "s")}", CatchUpRequest.ModelText, "catch-up", null,
            _ => Task.FromResult(prebuilt), AIPrompts.CatchUpCeiling);
    }

    /// <summary>What a Catch Up build reads from Settings › AI: the estimate's overhead (catchUpOverheadBytes: the
    /// UTF-8 bytes every chat request sends besides the turn, the system prompt plus, while a tool is offered, the
    /// text-tool section after the 2-byte "\n\n" the tool loop joins it with), the warning level and "Let the chat
    /// read the repository". Off the UI thread.</summary>
    internal (int OverheadBytes, int WarnTokens, bool ReadsRepository) CatchUpSettings()
    {
        IReadOnlyList<AIToolSpec> tools = AIChatModel.OfferedTools(_preferences);
        int overhead = Encoding.UTF8.GetByteCount(AIChatSystem(_preferences))
            + (tools.Count == 0 ? 0 : 2 + Encoding.UTF8.GetByteCount(AITextToolProtocol.SystemSection(tools)));
        return (overhead, _preferences.Get<int>(PrefKey.AiCatchUpWarnTokens),
            _preferences.Get<bool>(PrefKey.AiChatReadsRepository));
    }

    /// <summary>
    /// A Catch Up build's context (catchUpStats, CatchUpRequest.context): the numstat of <paramref name="selection"/>'s
    /// commits not in <paramref name="known"/> (<see cref="CommitStatsReader"/>, a hash whose object is gone left out),
    /// merged into a copy of it, then the hidden context filtered with the worktree's <c>.aiignore</c>
    /// (<see cref="AIPrompts.ChatCatchUpContext"/>, <paramref name="refs"/> the ref names at each commit), its UTF-8
    /// bytes and the digest of that same <c>.aiignore</c>. Read with the read environment in the worktree's root, never
    /// a profile. Throws <see cref="AIIgnore.LoadError"/> when <c>.aiignore</c> can't be read, so nothing unfiltered is
    /// built, and <see cref="AIJobError.Kind.RepositoryUnreadable"/> while git or the repo's folders are not resolved.
    /// Runs on a worker.
    /// </summary>
    internal Task<(IReadOnlyDictionary<string, CommitStats> Stats, AIPrompts.CatchUpContext Context, int Bytes,
        string Digest)> CatchUpContextAsync(
        CatchUp.Selection selection, IReadOnlyDictionary<string, CommitStats> known,
        IReadOnlyDictionary<string, IReadOnlyList<string>> refs, CancellationToken ct) =>
        Task.Run(() => WithAIRepoAsync(async (runner, root, env, token) =>
        {
            var stats = new Dictionary<string, CommitStats>(known, StringComparer.Ordinal);
            List<string> missing =
                [.. selection.Commits.Select(commit => commit.Hash).Where(hash => !stats.ContainsKey(hash))];
            if (missing.Count > 0)
            {
                IReadOnlyDictionary<string, CommitStats> read =
                    await CommitStatsReader.ReadAsync(missing, runner, root, env, token).ConfigureAwait(false);
                foreach (KeyValuePair<string, CommitStats> each in read)
                    stats[each.Key] = each.Value;
            }

            AIIgnore? ignore = await AIIgnore.LoadAsync(root, runner, env, token).ConfigureAwait(false);
            AIPrompts.CatchUpContext context = AIPrompts.ChatCatchUpContext(
                selection.Commits, selection.Legend, stats, selection.Branches, refs, ignore, selection.Total);
            return ((IReadOnlyDictionary<string, CommitStats>)stats, context, Encoding.UTF8.GetByteCount(context.Text),
                AIIgnore.Digest(ignore));
        }, ct), ct);

    /// <summary>Why a Catch Up build failed, safe to show: an <c>.aiignore</c> that can't be read and the jobs' own
    /// reasons with the Mac's texts (<see cref="AIChatModel.ErrorText"/>), a read stopped by something else than the
    /// sheet as "can't be read", else what the graph says for a failed read (git's message, sanitized). UI
    /// thread.</summary>
    internal static string CatchUpErrorText(Exception error) => error switch
    {
        AIIgnore.LoadError or AIJobError => AIChatModel.ErrorText(error),
        OperationCanceledException or ObjectDisposedException =>
            AIJobError.Describe(AIJobError.Kind.RepositoryUnreadable),
        _ => Message(error),
    };

    // MARK: Hidden contexts (off the UI thread)

    /// <summary>Runs <paramref name="read"/> with the tab's runner, the worktree's root and its read environment (never a
    /// profile), on a token the tab's close cancels too. Throws <see cref="OperationCanceledException"/> once the tab
    /// closed (a turn then ends quietly) and <see cref="AIJobError.Kind.RepositoryUnreadable"/> while git or the repo's
    /// folders are not resolved; nothing is sent either way. Off the UI thread.</summary>
    private async Task<T> WithAIRepoAsync<T>(
        Func<GitRunner, string, Dictionary<string, string>, CancellationToken, Task<T>> read, CancellationToken ct)
    {
        if (await AIRepoAsync(ct).ConfigureAwait(false) is not { } repo)
        {
            ct.ThrowIfCancellationRequested();
            _cancel.Token.ThrowIfCancellationRequested();
            throw new AIJobError(AIJobError.Kind.RepositoryUnreadable);
        }

        (GitRunner runner, string root) = repo;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cancel.Token);
        CancellationToken token = linked.Token;
        Dictionary<string, string> env = await ReadEnvironmentAsync(root, token).ConfigureAwait(false);
        return await read(runner, root, env, token).ConfigureAwait(false);
    }

    /// <summary>The hidden context of attached references (<see cref="AIChatReference.ResolveAsync"/>) with the read
    /// environment, filtered with the worktree's <c>.aiignore</c> (one that can't be read throws, so nothing is resolved
    /// unfiltered), with the digest of that same <c>.aiignore</c>. When nothing resolved to data nothing is sent: throws
    /// <see cref="AIJobError.Kind.AllIgnored"/> when <c>.aiignore</c> left out every file of a diff, else
    /// <see cref="AIJobError.Kind.NoChanges"/>. Off the UI thread.</summary>
    private Task<AIChatContext> AIChatResolveAsync(IReadOnlyList<AIChatReference> references, CancellationToken ct) =>
        WithAIRepoAsync(async (runner, root, env, token) =>
        {
            AIIgnore? ignore = await AIIgnore.LoadAsync(root, runner, env, token).ConfigureAwait(false);
            (string text, bool hasData, bool allIgnored) = await AIChatReference.ResolveAsync(
                references, runner, root, env, ignore, ct: token).ConfigureAwait(false);
            if (!hasData)
                throw new AIJobError(allIgnored ? AIJobError.Kind.AllIgnored : AIJobError.Kind.NoChanges);
            return new AIChatContext(text, AIIgnore.Digest(ignore));
        }, ct);

    /// <summary>An Explain commit turn's hidden context: the commit's message and its diff without what the worktree's
    /// <c>.aiignore</c> leaves out, with that <c>.aiignore</c>'s digest. Throws <see cref="AIJobError.Kind.NoChanges"/>
    /// for a hash that is not an object id. Off the UI thread.</summary>
    private static async Task<AIChatContext> ExplainCommitContextAsync(
        string hash, string message, GitRunner runner, string root, Dictionary<string, string> env, CancellationToken ct)
    {
        if (!GitOperations.IsObjectID(hash))
            throw new AIJobError(AIJobError.Kind.NoChanges);
        string diff = await DiffReader.PatchTextAsync(DiffReader.PatchSource.Commit(hash), runner, root, env, ct)
            .ConfigureAwait(false);
        (string kept, string digest) = await AIFilteredAsync(diff, runner, root, env, ct).ConfigureAwait(false);
        return new AIChatContext(AIPrompts.ChatExplainCommitContext(message, kept), digest);
    }

    /// <summary>An Explain working changes turn's hidden context: the staged then the unstaged diff (<c>git diff
    /// HEAD</c> would fail on an unborn branch), filtered, with the <c>.aiignore</c>'s digest. Throws
    /// <see cref="AIJobError.Kind.NoChanges"/> when both are empty. Off the UI thread.</summary>
    private static async Task<AIChatContext> ExplainWorkingChangesContextAsync(
        GitRunner runner, string root, Dictionary<string, string> env, CancellationToken ct)
    {
        Task<string> staged = DiffReader.PatchTextAsync(DiffReader.PatchSource.Staged, runner, root, env, ct);
        Task<string> unstaged = DiffReader.PatchTextAsync(DiffReader.PatchSource.Unstaged, runner, root, env, ct);
        // Both awaited together, so a failure of either is observed.
        string[] parts = await Task.WhenAll(staged, unstaged).ConfigureAwait(false);
        string diff = parts[0] + parts[1];
        if (diff.Length == 0)
            throw new AIJobError(AIJobError.Kind.NoChanges);
        (string kept, string digest) = await AIFilteredAsync(diff, runner, root, env, ct).ConfigureAwait(false);
        return new AIChatContext(AIPrompts.ChatExplainWorkingChangesContext(kept), digest);
    }

    /// <summary><paramref name="diff"/> without what the worktree's <c>.aiignore</c> leaves out
    /// (<see cref="AIPrompts.FilteredUnlessAllIgnored"/>), and the digest of that very <c>.aiignore</c> (read once, so
    /// the two agree). Throws <see cref="AIIgnore.LoadError"/> when it can't be read safely, and
    /// <see cref="AIJobError.Kind.AllIgnored"/> when it left out every file. An empty diff is returned as it is. Off the
    /// UI thread.</summary>
    private static async Task<(string Kept, string Digest)> AIFilteredAsync(
        string diff, GitRunner runner, string root, Dictionary<string, string> env, CancellationToken ct)
    {
        AIIgnore? ignore = await AIIgnore.LoadAsync(root, runner, env, ct).ConfigureAwait(false);
        if (AIPrompts.FilteredUnlessAllIgnored(diff, ignore) is not { } kept)
            throw new AIJobError(AIJobError.Kind.AllIgnored);
        return (kept, AIIgnore.Digest(ignore));
    }

    /// <summary>The tab's window closed: the result card's job stops and the card closes, and the chat's running turn
    /// stops (its partial answer is saved); nothing more is sent once the window is gone. A chat never made is not made.
    /// UI thread.</summary>
    internal void StopAIChat()
    {
        CloseAI();
        _aiChat?.Stop();
    }

    /// <summary>The tab closed (<see cref="Dispose"/>): the result card's job stops and the card closes, the turn stops
    /// and the chat refuses later sends.</summary>
    private void DisposeAIChat()
    {
        CloseAI();
        _aiChat?.Dispose();
    }

    /// <summary>The chat's system prompt with Settings › AI's response language and Explain instructions as they are now
    /// (English for a missing or unknown language). Off the UI thread.</summary>
    internal static string AIChatSystem(Preferences preferences) =>
        AIPrompts.ChatSystem(
            AILanguage(preferences, PrefKey.AiResponseLanguage), preferences.Get<string>(PrefKey.AiExplainInstructions));

    /// <summary>A language of Settings › AI (<paramref name="key"/>: explanations' or commit messages'); English for a
    /// missing or unknown value (the Mac's <c>aiLanguages</c>). Off the UI thread.</summary>
    private static AIResponseLanguage AILanguage(Preferences preferences, PrefKey key)
    {
        string raw = preferences.Get<string>(key);
        return Enum.GetValues<AIResponseLanguage>()
            .FirstOrDefault(each => string.Equals(each.RawValue, raw, StringComparison.Ordinal), AIResponseLanguage.English);
    }

    /// <summary>The worktree's current <c>.aiignore</c> digest, with the read environment; null while git or the
    /// repo's folders are not resolved for the tab. Throws when <c>.aiignore</c> can't be read (the turn fails, nothing
    /// is sent). Off the UI thread.</summary>
    private async Task<string?> AIChatIgnoreDigestAsync(CancellationToken ct)
    {
        if (await AIRepoAsync(ct).ConfigureAwait(false) is not { } repo)
            return null;
        (GitRunner runner, string root) = repo;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cancel.Token);
        CancellationToken token = linked.Token;
        Dictionary<string, string> env = await ReadEnvironmentAsync(root, token).ConfigureAwait(false);
        return await AIChatModel.IgnoreDigestAsync(root, runner, env, token).ConfigureAwait(false);
    }

    /// <summary>One git tool call of the chat with the read environment (never a profile) and the worktree's
    /// <c>.aiignore</c>; "The repository can't be read" (git never runs) while git or the repo's folders are not
    /// resolved or the read environment fails. Off the UI thread.</summary>
    private async Task<AIChatToolRun> RunAIChatToolAsync(AIToolCall call, CancellationToken ct)
    {
        var unreadable = new AIChatToolRun(new AIToolResult(call.Id, AIChatModel.ToolUnreadable, true), null, null);
        if (await AIRepoAsync(ct).ConfigureAwait(false) is not { } repo)
            return unreadable;
        (GitRunner runner, string root) = repo;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cancel.Token);
        CancellationToken token = linked.Token;
        Dictionary<string, string> env;
        try
        {
            env = await ReadEnvironmentAsync(root, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is GitError or ObjectDisposedException)
        {
            return unreadable;
        }

        return await AIChatModel.RunGitToolAsync(call, runner, root, root, env, token).ConfigureAwait(false);
    }

    /// <summary>The tab's git runner (with its base environment) and the worktree's root once the pump resolved them
    /// (<see cref="DirectoriesAsync"/>), waiting at most <see cref="AIRunnerWait"/>; null when they are not by then, when
    /// the repo's folders can't be resolved (a bare or network repo) or the tab closed. Never the tab's folder in the
    /// root's place: <c>.aiignore</c> is read only from the worktree's root. Any thread.</summary>
    private async Task<(GitRunner Runner, string Root)?> AIRepoAsync(CancellationToken ct)
    {
        long deadline = Environment.TickCount64 + (long)AIRunnerWait.TotalMilliseconds;
        while (true)
        {
            if (_cancel.IsCancellationRequested || Volatile.Read(ref _noDirectories))
                return null;
            if (_runner is { } runner && _base is not null && Volatile.Read(ref _directories) is { } directories)
                return (runner, directories.Worktree);
            if (Environment.TickCount64 >= deadline)
                return null;
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
    }
}
