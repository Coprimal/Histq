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
// - The settings tools come with the settings catalog (task 12.1 of M9): every call goes to the git tools until then.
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
using Histq.App.AI;
using Histq.App.AI.Chat;
using Histq.App.Shell;
using Histq.Core;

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

    /// <summary>The tab's window closed: stops the running turn (its partial answer is saved); nothing more is sent
    /// once the window is gone. A chat never made is not made. UI thread.</summary>
    internal void StopAIChat() => _aiChat?.Stop();

    /// <summary>The tab closed (<see cref="Dispose"/>): the turn stops and the chat refuses later sends.</summary>
    private void DisposeAIChat() => _aiChat?.Dispose();

    /// <summary>The chat's system prompt with Settings › AI's response language and Explain instructions as they are now
    /// (English for a missing or unknown language). Off the UI thread.</summary>
    internal static string AIChatSystem(Preferences preferences)
    {
        string raw = preferences.Get<string>(PrefKey.AiResponseLanguage);
        AIResponseLanguage language = Enum.GetValues<AIResponseLanguage>()
            .FirstOrDefault(each => string.Equals(each.RawValue, raw, StringComparison.Ordinal), AIResponseLanguage.English);
        return AIPrompts.ChatSystem(language, preferences.Get<string>(PrefKey.AiExplainInstructions));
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
