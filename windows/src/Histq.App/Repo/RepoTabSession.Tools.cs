using Histq.App.Shell;
using Histq.Core;
using Microsoft.UI.Dispatching;

namespace Histq.App.Repo;

/// <summary>A tool the repo layout shows in the graph's place (RepoTool in App/Repo/RepoSession.swift at 52c12c9): a
/// file's history (of <c>Revision</c>, HEAD when null; across renames with <c>Follow</c>), its blame (at
/// <c>Revision</c>, the working tree when null) or HEAD's reflog. <c>Path</c> is root-relative (raw: from the
/// repo).</summary>
internal abstract record RepoTool
{
    internal sealed record History(string Path, string? Revision, bool Follow) : RepoTool;

    internal sealed record Blame(string Path, string? Revision) : RepoTool;

    internal sealed record Reflog : RepoTool;
}

/// <summary>Why a tool shows no content: its path is not safe to read (outside the worktree, below a linked folder), or
/// a blame's file is binary or over <see cref="RepoTabSession.FileSizeLimit"/>.</summary>
internal enum ToolRefusal
{
    UnsafePath,
    TooLarge,
    Binary,
}

/// <summary>
/// What the open tool shows (RepoSession.toolState and ToolContent at 52c12c9). Text from the repo is raw: the views
/// sanitize it where they draw it.
/// </summary>
internal abstract record ToolContent
{
    /// <summary>Nothing read yet: the placeholder, in the click's frame.</summary>
    internal sealed record Loading : ToolContent;

    /// <summary>The file's commits read so far, newest first; more are coming until <c>Done</c>. Each page appends to
    /// the same list (on the UI thread), so a view reads its count again on each change.</summary>
    internal sealed record History(IReadOnlyList<FileHistoryEntry> Entries, bool Done) : ToolContent;

    /// <summary>The file's lines, each line's commit filled in as git's groups arrive (on the UI thread) until
    /// <c>Done</c>.</summary>
    internal sealed record Blame(BlameMap Map, bool Done) : ToolContent;

    internal sealed record Reflog(IReadOnlyList<ReflogEntry> Entries) : ToolContent;

    /// <summary>git failed: its stderr (raw), or Histq's own words.</summary>
    internal sealed record Failed(string Message) : ToolContent;

    /// <summary>Not read: <c>Size</c> is a too large file's size in bytes, else 0.</summary>
    internal sealed record Refused(ToolRefusal Kind, long Size = 0) : ToolContent;
}

/// <summary>
/// The tools (ported from selectTool, loadTool, historyPages, blameText, blameBatches and readTool in
/// App/Repo/RepoSession.swift at 52c12c9): one tool at a time, read off the UI thread with the read environment from the
/// worktree's top folder under one cancellation source, which a newer <see cref="SelectTool"/>, <see cref="CloseTool"/>
/// or the session's disposal cancels (git is killed). A file history streams its pages, a blame shows the file's lines
/// first and then git's groups in batches, the reflog is one read. A history's path, and a working tree blame's, must
/// be safe and not below a linked folder (<see cref="RepoPath.IsSafe"/>, <see cref="RepoPath.IsBelowLink"/>), a
/// blame's at a revision safe; a blame's file is gated like the diff's: its size first, then git's NUL test on its
/// first 8,000 bytes.
/// </summary>
internal sealed partial class RepoTabSession
{
    /// <summary>The cancellation of the open tool's read; null when no read runs. UI thread.</summary>
    private CancellationTokenSource? _toolRead;

    /// <summary>Changes with every select and close: a read's result for an older one is dropped. UI thread.</summary>
    private int _toolToken;

    /// <summary>The tool shown in the graph's place; null for none. UI thread.</summary>
    internal RepoTool? OpenTool { get; private set; }

    /// <summary>What <see cref="OpenTool"/> shows; null while no tool is open. UI thread.</summary>
    internal ToolContent? ToolState { get; private set; }

    /// <summary>A tool was opened, its content changed (a page, a batch, the end, a failure), or it closed (null). UI
    /// thread, in the select's or close's own call for those.</summary>
    internal event Action<RepoTool?>? ToolChanged;

    /// <summary>Shows <paramref name="tool"/> now: an open file closes, <see cref="ToolState"/> is
    /// <see cref="ToolContent.Loading"/> and <see cref="ToolChanged"/> is raised before this returns, so the placeholder
    /// shows in the click's frame; the read runs off the UI thread and cancels any older one. Selecting a tool again
    /// reads it again. Leaving the editor's unsaved text asks first (selectTool): the tool then waits for Save or Don't
    /// Save. UI thread; only after the first rows (git is resolved then, else the tool fails).</summary>
    internal void SelectTool(RepoTool tool)
    {
        // Text typed in the conflict editor's open Output box counts as an unsaved choice.
        FlushConflictEdits?.Invoke();
        if (LeaveAsks)
        {
            LeaveThen(() => SelectTool(tool));
            return;
        }

        if (OpenFile is not null)
            SelectFile(null);
        StopTool();
        int token = ++_toolToken;
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token);
        _toolRead = cancel;
        // Taken here: a quick reselect disposes the source before the read below may start.
        CancellationToken ct = cancel.Token;
        OpenTool = tool;
        ToolState = new ToolContent.Loading();
        ToolChanged?.Invoke(tool);
        DispatcherQueue? dispatcher;
        lock (_gate)
            dispatcher = _dispatcher;
        _ = Task.Run(() => ReadToolAsync(tool, token, dispatcher, ct), CancellationToken.None);
    }

    /// <summary>Closes the open tool: its read stops (git is killed) and <see cref="ToolChanged"/> is raised with null
    /// in this call. UI thread.</summary>
    internal void CloseTool()
    {
        if (OpenTool is null)
            return;
        StopTool();
        _toolToken++;
        OpenTool = null;
        ToolState = null;
        ToolChanged?.Invoke(null);
    }

    private void StopTool()
    {
        if (_toolRead is not { } read)
            return;
        read.Cancel();
        read.Dispose();
        _toolRead = null;
    }

    /// <summary>Reads <paramref name="tool"/> (loadTool) and posts its content to the UI thread, where it is taken only
    /// while <paramref name="token"/> is the current one. Any thread.</summary>
    private async Task ReadToolAsync(RepoTool tool, int token, DispatcherQueue? dispatcher, CancellationToken ct)
    {
        try
        {
            GitRunner runner = _runner ?? throw new InvalidOperationException("git is not resolved yet");
            string root = WorktreeRoot;
            Dictionary<string, string> env = await ReadEnvironmentAsync(root, ct).ConfigureAwait(false);
            switch (tool)
            {
                case RepoTool.History history:
                {
                    if (!IsReadablePath(root, history.Path))
                    {
                        PostTool(dispatcher, token, new ToolContent.Refused(ToolRefusal.UnsafePath));
                        return;
                    }

                    // Appended on the UI thread only: a copy per page would be quadratic on a long history.
                    var entries = new List<FileHistoryEntry>();
                    await foreach (IReadOnlyList<FileHistoryEntry> page in FileHistoryReader.PagesAsync(
                        history.Path, runner, root, env, history.Revision, history.Follow, ct: ct).ConfigureAwait(false))
                    {
                        PostTool(dispatcher, token, () =>
                        {
                            entries.AddRange(page);
                            return new ToolContent.History(entries, Done: false);
                        });
                    }

                    // An empty history yields no page: its notice shows only now.
                    PostTool(dispatcher, token, () => new ToolContent.History(entries, Done: true));
                    return;
                }
                case RepoTool.Blame blame:
                    await ReadBlameAsync(runner, root, env, blame, token, dispatcher, ct).ConfigureAwait(false);
                    return;
                default:
                    IReadOnlyList<ReflogEntry> reflog = await ReflogReader.ReadAsync(runner, root, env, ct).ConfigureAwait(false);
                    PostTool(dispatcher, token, new ToolContent.Reflog(reflog));
                    return;
            }
        }
        catch (OperationCanceledException)
        {
            // A newer select, the close, or the tab is gone: nothing to show.
        }
        catch (Exception error)
        {
            if (ct.IsCancellationRequested)
                return;
            PostTool(dispatcher, token, new ToolContent.Failed(ToolMessage(error)));
        }
    }

    /// <summary>A blame (loadTool's blame, blameText and blameBatches): a refused file, else the file's lines with empty
    /// gutters, then git's groups in batches. Lines that cannot be read show nothing until git ends (its error shows
    /// then, or an empty blame).</summary>
    private async Task ReadBlameAsync(
        GitRunner runner, string root, Dictionary<string, string> env, RepoTool.Blame blame, int token,
        DispatcherQueue? dispatcher, CancellationToken ct)
    {
#if HISTQ_QA
        // Gate B1's stage stamps: this read (and the size check it awaits) stamps the -HistqToolWalk run armed now.
        QaToolStages.BindArmed();
#endif
        // A blame at a revision reads no file of the worktree, but its path must be safe all the same.
        if (blame.Revision is null ? !IsReadablePath(root, blame.Path) : !RepoPath.IsSafe(blame.Path))
        {
            PostTool(dispatcher, token, new ToolContent.Refused(ToolRefusal.UnsafePath));
            return;
        }

        // The size first, so a huge blob is never read: the working tree entry, its index and HEAD versions, or the
        // file at the revision and its first parent (largestSize).
        // A working tree file already over the cap (its stat size) is refused with that size: no cat-file call.
        long? size = blame.Revision is { } revision
            ? await LargestSizeAsync(
                runner, root, env, new FileTarget(revision, new FileChange(FileChangeKind.Unchanged, blame.Path)), ct)
                .ConfigureAwait(false)
            : WorktreeSize(root, blame.Path) is > FileSizeLimit and var statSize
                ? statSize
                : await WipSizeAsync(
                    runner, root, env, new FileChange(FileChangeKind.Unchanged, blame.Path), DiffSide.Unstaged, ct)
                    .ConfigureAwait(false);
        if (size > FileSizeLimit)
        {
            PostTool(dispatcher, token, new ToolContent.Refused(ToolRefusal.TooLarge, size.Value));
            return;
        }

        // A size that cannot be told does not stop the read: both reads refuse anything over the cap themselves.
        byte[]? data = blame.Revision is { } at
            ? await BlobAsync(runner, root, env, at, blame.Path, ct).ConfigureAwait(false)
            : WorktreeBytes(root, blame.Path);
#if HISTQ_QA
        QaToolStages.Stamp(QaToolStage.BytesRead);
#endif
        ct.ThrowIfCancellationRequested();
        // git's own test: a NUL in the first 8,000 bytes makes a file binary.
        if (data is not null && Array.IndexOf(data, (byte)0, 0, Math.Min(data.Length, 8000)) >= 0)
        {
            PostTool(dispatcher, token, new ToolContent.Refused(ToolRefusal.Binary));
            return;
        }

        // Applied on the UI thread only: the map is not thread-safe.
        var map = new BlameMap(data is null ? [] : BlameReader.Lines(data));
        bool shown = data is not null;
        if (shown)
        {
#if HISTQ_QA
            QaToolStages.Stamp(QaToolStage.ContentPosted);
#endif
            PostTool(dispatcher, token, new ToolContent.Blame(map, Done: false));
        }

#if HISTQ_QA
        QaToolStages.Stamp(QaToolStage.PorcelainStart);
#endif
        await foreach (IReadOnlyList<BlameChunk> batch in BlameReader.BatchesAsync(
            blame.Path, runner, root, env, blame.Revision, ct: ct).ConfigureAwait(false))
        {
#if HISTQ_QA
            QaToolStages.Stamp(QaToolStage.PorcelainFirstChunk);
#endif
            if (!shown)
                continue;
            PostTool(dispatcher, token, () =>
            {
                map.Apply(batch);
                return new ToolContent.Blame(map, Done: false);
            });
        }

        PostTool(dispatcher, token, new ToolContent.Blame(map, Done: true));
    }

    /// <summary>A path git may read for a tool: safe, and not below a linked folder of <paramref name="root"/> (lstat:
    /// off the UI thread).</summary>
    private static bool IsReadablePath(string root, string relative) =>
        RepoPath.IsSafe(relative) && !RepoPath.IsBelowLink(root, relative);

    private void PostTool(DispatcherQueue? dispatcher, int token, ToolContent content) =>
        PostTool(dispatcher, token, () => content);

    /// <summary>On the UI thread, while <paramref name="token"/> is current and the session alive: the state
    /// <paramref name="make"/> gives, then <see cref="ToolChanged"/>.</summary>
    private void PostTool(DispatcherQueue? dispatcher, int token, Func<ToolContent> make)
    {
        dispatcher?.TryEnqueue(() =>
        {
            if (token != _toolToken || _disposed)
                return;
            try
            {
                ToolState = make();
                ToolChanged?.Invoke(OpenTool);
            }
            catch (Exception error)
            {
                // A dispatcher callback that throws ends the app; the tool keeps what it shows.
                CrashLog.Recovered("RepoTabSession.PostTool (tool not shown)", error);
            }
        });
    }

    /// <summary>What a tool that failed says (raw: the view sanitizes it). An unexpected failure is logged to
    /// crash.log.</summary>
    private static string ToolMessage(Exception error)
    {
        switch (error)
        {
            case GitError git:
                return string.IsNullOrWhiteSpace(git.StderrTail) ? "git failed." : git.StderrTail;
            case GitExecutableError or GitInvocation.ReadSafetyError:
                return error.Message;
            default:
                CrashLog.Recovered("RepoTabSession.Tools (tool not read)", error);
                return "Histq couldn't read it: " + error.Message;
        }
    }
}
