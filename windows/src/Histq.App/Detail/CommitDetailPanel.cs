using Histq.App.Graph;
using Histq.App.Rebase;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Histq.App.Detail;

/// <summary>
/// The detail panel of a commit or a stash (ported from CommitDetailPanel and CommitFilesCard in
/// App/Detail/CommitDetailPanel.swift at fa39b0c; the AI button comes with M10), in two cards: the info card (<see cref="Summary"/>: the message with HEAD's inline message
/// editor, the people (the author, the committer and the message's co-authors, with their avatars), the SHA with Copy SHA, the parents, Copy Message), as tall as its content up to half the panel (its message then scrolls inside, with Show More to give it all but <see cref="FilesMinHeight"/>), and the Files card filling
/// the rest: "Files", the count, the search button (a field over the rows; every word of it in a path) and the paths /
/// tree switch (the fileListMode preference), over the commit's changed files (<see cref="FilesCard"/>). The WIP row is
/// <see cref="WipPanel"/>'s; another worktree's row is <see cref="WorktreeChangesPanel"/>'s.
/// <para>
/// <see cref="Show"/> (a click, the arrow keys) switches both cards to their placeholders in the same frame: the info
/// card's skeleton, the Files card's skeleton rows with no count; each spinner fades in only after SpinnerDelay. The
/// files are read off the UI thread (<see cref="RepoTabSession.ReadCommitFilesAsync"/>); another selection cancels the
/// read (its git is killed) and its files are never shown. The rows are made off the UI thread too, with the filter
/// and mode of the click's time. A commit's files never change, so the last commits' lists are kept (each up to 10,000
/// files and 1 M path characters, 8 M characters in all, the least recently shown dropped first): one of up to 2,000
/// files shown again fills in the click's own frame, a bigger one has its rows made off the UI thread. A list is bounded
/// (RawFileList: files, field length, path characters); a note under the rows says how many more are not shown. A
/// file click selects its row at once and records the session's open file (the diff view opens it from phase 9). Code
/// only, no XAML.
/// </para>
/// <para>
/// HEAD's message (CommitInfoCard.isHeadEditable at fa39b0c): Edit Message shows on a commit that is HEAD of the
/// checked-out branch (the refs the data was read with) once an off-UI-thread check says no merge, rebase, cherry-pick,
/// revert or patch apply is in progress (<see cref="RepoTabSession.OperationInProgressAsync"/>); hidden until then, and
/// on every other row. <see cref="UpdateEditable"/> checks again with each load. Its save is the session's
/// <see cref="RepoTabSession.EditHeadMessageAsync"/> on that commit (the write lane, the own-change marks, the refresh, a
/// failure's toast); a success raises <see cref="HeadMessageEdited"/> so the selection can follow the new HEAD.
/// </para>
/// <para>
/// An older commit's message (CommitDetailPanel.swift 655 isRewordCandidate and 674 editTapped at d4011a0): Edit Message
/// also shows on a commit with one parent that is not HEAD, while a branch is checked out and no operation is in
/// progress (the operation state handed out: a cheap check); whether it is on the current branch's first-parent line is
/// read only on click (<see cref="RepoTabSession.RebaseUnavailableReason"/>): the rebase sheet with that commit's row on
/// reword, or a warning toast saying why it cannot.
/// </para>
/// </summary>
internal sealed partial class CommitDetailPanel : Grid
{
    /// <summary>The info card's share of the panel's height at most (CommitDetailMetrics.infoFraction).</summary>
    private const double InfoFraction = 0.5;

    /// <summary>The Files card's height left under an expanded message: its header and about three rows
    /// (CommitDetailMetrics.filesMinHeight at 7f41ceb).</summary>
    private const double FilesMinHeight = 130;

    /// <summary>The commits whose files are kept.</summary>
    private const int CachedLists = 64;

    /// <summary>A bigger list is not kept (64 of them would hold millions of files).</summary>
    private const int CachedFilesMax = 10_000;

    /// <summary>A list holding more path characters is not kept.</summary>
    private const long CachedListCharsMax = 1_000_000;

    /// <summary>The path characters of every kept list together: the least recently shown go first past it.</summary>
    private const long CachedCharsMax = 8_000_000;

    /// <summary>A bigger list's rows are made off the UI thread (a click fills from the kept lists at once only below
    /// it).</summary>
    private const int SyncRowsMax = 2_000;

    private const string FilesGlyph = "\uE8C8";

    private readonly RepoTabSession _session;
    private readonly WindowManager _manager;
    private readonly Border _infoCard;
    private readonly Border _filesCard;
    private readonly FilesCard _files;
    private readonly Dictionary<string, CommitFiles> _cache = new(StringComparer.Ordinal);
    /// <summary>The kept lists' commits, the least recently shown first; their path characters together.</summary>
    private readonly List<string> _cacheOrder = [];
    private long _cachedChars;

    /// <summary>The commit or stash whose files the card shows or reads; null for a WIP row.</summary>
    private string? _hash;

    /// <summary>The selected row is a stash (its files' menus have Apply This File).</summary>
    private bool _isStash;

    /// <summary>The selected row is a merge commit: its files have no Copy as Patch (a merge has no single patch).</summary>
    private bool _isMerge;

    /// <summary>New for each editability check: an older check's answer is dropped.</summary>
    private int _editCheck;

    /// <summary>The data the shown row came from (its log answers an older commit's Edit Message); null before.</summary>
    private GraphData? _data;

    /// <param name="session">The tab's session: it reads the files and records the open file.</param>
    /// <param name="tree">The rows show as a tree (fileListMode), else as paths.</param>
    /// <param name="manager">The app's windows: the avatars follow their graphs' look.</param>
    public CommitDetailPanel(RepoTabSession session, bool tree, WindowManager manager)
    {
        _session = session;
        _manager = manager;
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(RepoLayoutMetrics.Gap) });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        Summary = new CommitSummaryView();
        Summary.SetLook(manager.GraphLook);
        manager.GraphLookChanged += OnGraphLookChanged;
        _infoCard = FilesCard.Card(Summary);
        AutomationProperties.SetName(_infoCard, "Commit");
        Children.Add(_infoCard);

        // The Files card: its header, the search field, the rows (with their skeleton, spinner and failure text).
        // The commit's card has the all-files switch (CommitDetailPanel.swift 199 at d4ecc67).
        _files = new FilesCard("Files", FilesGlyph, tree, () => session.WorktreeRoot, allFiles: manager)
        {
            AllFilesRead = session.ReadAllFilesAsync,
        };
        _filesCard = FilesCard.Card(_files);
        AutomationProperties.SetName(_filesCard, "Files");
        Grid.SetRow(_filesCard, 2);
        Children.Add(_filesCard);

        Summary.SaveMessage = SaveMessageAsync;
        Summary.RewordRequested += RewordOlder;
        Summary.CopyRequested += (text, what) => CopyRequested?.Invoke(text, what);
        Summary.ExplainRequested += session.ExplainCommitInChat;
        Summary.ExpandedChanged += CapInfoCard;
        Summary.ParentClicked += hash => ParentClicked?.Invoke(hash);
        _files.CopyRequested += (text, what) => CopyRequested?.Invoke(text, what);
        _files.RevealRequested += relative => RevealRequested?.Invoke(relative);
        _files.FileClicked += OnFileClicked;
        _files.HistoryRevision = () => _hash;
        _files.StashHash = () => _isStash ? _hash : null;
        _files.CommitHash = () => _isStash ? null : _hash;
        // A commit's file as a patch (CommitDetailPanel.swift 83-90 at 888c259): not a stash's, not a merge's.
        _files.PatchCommit = () => _isStash || _isMerge ? null : _hash;
        _files.TreeModeChanged += tree => TreeModeChanged?.Invoke(tree);
        SizeChanged += (_, e) =>
        {
            if (e.NewSize.Height != e.PreviousSize.Height)
                CapInfoCard();
        };
    }

    /// <summary>The info card (the summary of the selected row; the probes read its placeholder and summary).</summary>
    internal CommitSummaryView Summary { get; }

    /// <summary>A copy button or a file's Copy item: the raw text, and what it is.</summary>
    internal event Action<string, string>? CopyRequested;

    /// <summary>A file's or a folder's Reveal in Explorer: its root-relative path (raw).</summary>
    internal event Action<string>? RevealRequested;

    /// <summary>A parent's link: its full SHA.</summary>
    internal event Action<string>? ParentClicked;

    /// <summary>The paths / tree switch was clicked: the new mode (true for the tree), for the preference.</summary>
    internal event Action<bool>? TreeModeChanged;

    /// <summary>HEAD's message was edited: the commit it was (HEAD is a new commit now). UI thread.</summary>
    internal event Action<string>? HeadMessageEdited;

    /// <summary>
    /// Shows <paramref name="item"/> of <paramref name="data"/>: both cards' placeholders now, the summary and the files
    /// once made and read off the UI thread. UI thread.
    /// </summary>
    internal void Show(GraphItem item, GraphData data, GraphDateFormatter dates)
    {
        Summary.Show(item, data, dates);
        ShowFiles(item, data);
        UpdateEditable(item, data);
    }

    /// <summary>
    /// Whether <paramref name="item"/>'s message can be edited in <paramref name="data"/>: a commit that is HEAD of the
    /// checked-out branch, then (off the UI thread) no operation in progress; Edit Message is hidden meanwhile unless
    /// that commit already had it (a reload), and on any other row. UI thread.
    /// </summary>
    internal void UpdateEditable(GraphItem item, GraphData data)
    {
        int check = ++_editCheck;
        _data = data;
        Summary.SetRewordCandidate(IsRewordCandidate(item, data) ? item.Id : null);
        if (item.Kind != GraphItemKind.Commit || data.Refs is not { Head: Head.Branch { Commit: { } head } } refs
            || !string.Equals(head, item.Id, StringComparison.Ordinal))
        {
            Summary.SetHeadEditable(null, false);
            return;
        }

        bool pushed = refs.LocalBranches.FirstOrDefault(branch => branch.IsHead)
            is { Upstream: not null, UpstreamGone: false, Ahead: 0 };
        if (!string.Equals(Summary.EditableHash, head, StringComparison.Ordinal))
            Summary.SetHeadEditable(null, pushed);
        _ = CheckOperationAsync(check, head, pushed);
    }

    /// <summary>Edit Message on <paramref name="head"/> once no operation is in progress (a failed check hides it).</summary>
    private async Task CheckOperationAsync(int check, string head, bool pushed)
    {
        RepoTabSession session = _session;
        bool busy;
        try
        {
            busy = await Task.Run(() => session.OperationInProgressAsync());
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine($"CommitDetailPanel: repo state not read: {error.Message}");
            busy = true;
        }

        if (check == _editCheck)
            Summary.SetHeadEditable(busy ? null : head, pushed);
    }

    /// <summary>A cheap check for an older commit the rebase sheet may reword (isRewordCandidate at d4011a0): a commit
    /// with one parent, not HEAD, on a checked-out branch, no operation in progress.</summary>
    private bool IsRewordCandidate(GraphItem item, GraphData data) =>
        item.Kind == GraphItemKind.Commit
        && data.Snapshot.CommitIndex.TryGetValue(item.Id, out int at) && at < data.Snapshot.Commits.Count
        && data.Snapshot.Commits[at] is { Parents.Count: 1 } commit
        && string.Equals(commit.Hash, item.Id, StringComparison.Ordinal)
        && (data.Refs ?? _session.ShownRefs)?.Head is Head.Branch { Commit: { } head }
        && !string.Equals(head, item.Id, StringComparison.Ordinal)
        && _session.OperationState is not { IsOperationInProgress: true };

    /// <summary>Edit Message on an older commit (editTapped at d4011a0): the rebase sheet at once with its row on
    /// reword, or a warning toast with why it cannot (not on the current branch's first-parent line, a merge between it
    /// and HEAD, an operation in progress).</summary>
    private void RewordOlder(string hash)
    {
        if (_data is not { } data)
            return;
        if (_session.RebaseUnavailableReason(hash, data) is { } reason)
            _session.WarnEditMessage(reason);
        else
            _ = InteractiveRebaseView.OpenAsync(XamlRoot, _session, new RebaseRequest.FromCommit(hash, Reword: hash));
    }

    /// <summary>The editor's Update Message: HEAD's message rewritten if HEAD is still <paramref name="hash"/>.</summary>
    private async Task<bool> SaveMessageAsync(string hash, string message)
    {
        bool written = await _session.EditHeadMessageAsync(message, hash);
        if (written)
            HeadMessageEdited?.Invoke(hash);
        return written;
    }

    /// <summary>The same row in new data (a WIP row's counts changed): its summary made again, in place. UI thread.</summary>
    internal void Refresh(GraphItem item, GraphData data, GraphDateFormatter dates) => Summary.Refresh(item, data, dates);

    /// <summary>The view is gone: no read is shown any more (the one running is cancelled) and the timers stop.</summary>
    internal void Release()
    {
        _editCheck++;
        _data = null;
        _manager.GraphLookChanged -= OnGraphLookChanged;
        _files.Release();
        Summary.Release();
    }

    /// <summary>The avatar mode or an author's emoji changed: the info card's avatars are drawn again.</summary>
    private void OnGraphLookChanged(object? sender, EventArgs e) => Summary.SetLook(_manager.GraphLook);

    /// <summary>Shows the rows as a tree or as paths (another card's switch). UI thread.</summary>
    internal void SetTree(bool tree) => _files.SetTree(tree);

    /// <summary>Draws the session's open file as selected when it is one of the shown files (none otherwise): the
    /// open file changed (opened, or closed with its diff). UI thread.</summary>
    internal void ShowOpenFile() => _files.Select(OpenPath());

    /// <summary>Shift+F10 or the Menu key in the open file's diff with no line selected: its row's menu, when this
    /// panel shows it (false otherwise). UI thread.</summary>
    internal bool ShowOpenFileMenu() => _files.ShowSelectedMenu();

    /// <summary>The panel is hidden (another detail panel shows): the files read in flight is cancelled (its git
    /// killed) and the log let go; the next <see cref="Show"/> reads again. UI thread.</summary>
    internal void Cancel()
    {
        _data = null;
        _files.Cancel();
    }

    // Files

    /// <summary>A commit's or a stash's files: the card's placeholder in this frame, the files from the kept lists at
    /// once or once read; a WIP or worktree row: no Files card.</summary>
    private void ShowFiles(GraphItem item, GraphData data)
    {
        (string Hash, string? Parent, string? Untracked)? source = Source(item, data.Snapshot);
        _hash = source?.Hash;
        _isStash = item.Kind == GraphItemKind.Stash;
        _isMerge = item.Kind == GraphItemKind.Commit && data.Snapshot.CommitIndex.TryGetValue(item.Id, out int at)
            && at < data.Snapshot.Commits.Count && data.Snapshot.Commits[at].Parents.Count > 1;
        SetFilesCardShown(source is not null);
        if (source is not { } read)
        {
            // No Files card: the read of the row before is cancelled.
            _files.Cancel();
            return;
        }

        CommitFiles? kept = _cache.GetValueOrDefault(read.Hash);
        if (kept is not null && _cacheOrder.Remove(read.Hash))
            _cacheOrder.Add(read.Hash);
        if (kept is not null && kept.Files.Count <= SyncRowsMax)
        {
            _files.Fill(kept.Files, kept.Omitted, OpenPath());
            return;
        }

        RepoTabSession session = _session;
        _files.Load(
            ct => kept is not null
                ? Task.FromResult(kept)
                : session.ReadCommitFilesAsync(read.Hash, read.Parent, read.Untracked, ct),
            OpenPath,
            files => Keep(read.Hash, files));
    }

    /// <summary>The open file's path when it is one of the shown commit's files (not a compare's); null otherwise.</summary>
    private string? OpenPath() =>
        _session.OpenFile is { Compare: null } target && string.Equals(target.Commit, _hash, StringComparison.Ordinal)
            ? target.File.Path
            : null;

    /// <summary>What the files of <paramref name="item"/> are read from: the commit or stash, its first parent (none
    /// for a root commit) and a stash's untracked-files commit (<c>stash^3</c>); null for a WIP or worktree row, or a
    /// row gone from the snapshot.</summary>
    private static (string Hash, string? Parent, string? Untracked)? Source(GraphItem item, RepoSnapshot snapshot)
    {
        switch (item.Kind)
        {
            case GraphItemKind.Commit:
                if (!snapshot.CommitIndex.TryGetValue(item.Id, out int index) || index >= snapshot.Commits.Count)
                    return null;
                Commit commit = snapshot.Commits[index];
                return (commit.Hash, commit.Parents.Count > 0 ? commit.Parents[0] : null, null);
            case GraphItemKind.Stash:
                Stash? stash = snapshot.Stashes.FirstOrDefault(
                    s => string.Equals(s.Hash, item.Id, StringComparison.Ordinal));
                return stash is null
                    ? null
                    : (stash.Hash, stash.Base, stash.OtherParents.Count >= 2 ? stash.OtherParents[1] : null);
            default:
                return null;
        }
    }

    /// <summary>Keeps <paramref name="files"/> for <paramref name="hash"/> (not a big list), dropping the least
    /// recently shown lists until at most <see cref="CachedLists"/> lists and <see cref="CachedCharsMax"/> path
    /// characters are kept.</summary>
    private void Keep(string hash, CommitFiles files)
    {
        if (files.Files.Count > CachedFilesMax || files.PathChars > CachedListCharsMax || !_cache.TryAdd(hash, files))
            return;
        _cacheOrder.Add(hash);
        _cachedChars += files.PathChars;
        while (_cacheOrder.Count > CachedLists || _cachedChars > CachedCharsMax)
        {
            string oldest = _cacheOrder[0];
            _cacheOrder.RemoveAt(0);
            if (_cache.Remove(oldest, out CommitFiles? dropped))
                _cachedChars -= dropped.PathChars;
        }
    }

    /// <summary>A file row's click: the session's open file (its row stays selected; the diff view opens it from phase
    /// 9).</summary>
    private void OnFileClicked(FileChange file)
    {
        if (_hash is { } hash)
            _session.SelectFile(new FileTarget(hash, file));
    }

    /// <summary>
    /// The Files card under the info card (a commit or a stash), or the info card filling the panel (a WIP or worktree
    /// row): a collapsed star row would still take its share, so the gap and the Files card's rows go to 0 then. Only
    /// on a real change.
    /// </summary>
    private void SetFilesCardShown(bool shown)
    {
        Visibility visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (_filesCard.Visibility != visibility)
        {
            _filesCard.Visibility = visibility;
            var star = new GridLength(1, GridUnitType.Star);
            RowDefinitions[0].Height = shown ? GridLength.Auto : star;
            RowDefinitions[1].Height = new GridLength(shown ? RepoLayoutMetrics.Gap : 0);
            RowDefinitions[2].Height = shown ? star : new GridLength(0);
        }

        CapInfoCard();
    }

    /// <summary>The info card at most <see cref="InfoFraction"/> of the panel beside the Files card, all but
    /// <see cref="FilesMinHeight"/> once its message is expanded; the whole panel without it. From the panel's size changes and a selection, never a layout pass.</summary>
    private void CapInfoCard()
    {
        double cap = _filesCard.Visibility == Visibility.Visible && ActualHeight > 0
            ? Math.Max(120, ActualHeight * InfoFraction)
            : double.PositiveInfinity;
        if (Summary.Expanded)
            cap = Math.Max(cap, ActualHeight - RepoLayoutMetrics.Gap - FilesMinHeight);
        if (_infoCard.MaxHeight != cap)
            _infoCard.MaxHeight = cap;
        Summary.SetMaxHeight(cap - _infoCard.BorderThickness.Top - _infoCard.BorderThickness.Bottom);
    }
}
