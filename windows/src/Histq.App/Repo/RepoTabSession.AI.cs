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
using Histq.App.AI;
using Histq.App.AI.Chat;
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
                RunAIChatToolAsync);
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
