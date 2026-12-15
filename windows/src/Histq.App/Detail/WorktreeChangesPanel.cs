using Histq.App.Graph;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Histq.App.Detail;

/// <summary>
/// Another worktree's changes, read-only (ported from WorktreeChangesPanel and WorktreeHeaderCard in
/// App/Detail/WIPPanel.swift at fa39b0c): its folder's card (the folder's name, its branch, its path, and Open Worktree,
/// which opens its tab), then its conflicted (only when there are some), unstaged and staged files as its own tab lists
/// them, each in a <see cref="FilesCard"/> sharing the height. Staging, discarding, committing and file diffs are its
/// tab's.
/// <para>
/// <see cref="Show"/> (a click on the worktree's graph row) puts the folder's card and the file cards' skeletons in place
/// in the call's frame; the status is read off the UI thread in the worktree's own folder
/// (<see cref="RepoTabSession.ReadWorktreeStatusAsync"/>: only a worktree of the session's list, never a network, device
/// or relative one), its rows made there too, and the next selection cancels the read. <see cref="Refresh"/> (the
/// worktrees read again) reads it again in place, with no skeleton; a failed refresh keeps what is shown. A file's Copy
/// Full Path and Reveal in Explorer use the worktree's own folder. Code only, no XAML.
/// </para>
/// </summary>
internal sealed partial class WorktreeChangesPanel : Grid
{
    private const string WorktreeGlyph = "";
    private const string BranchGlyph = "";
    private const string ConflictedGlyph = "";
    private const string UnstagedGlyph = "";
    private const string StagedGlyph = "";

    private readonly RepoTabSession _session;
    private readonly TextBlock _name;
    private readonly TextBlock _branch;
    private readonly StackPanel _branchLine;
    private readonly TextBlock _path;
    private readonly Button _open;
    private readonly Border _conflictedCard;
    private readonly FilesCard _conflicted;
    private readonly FilesCard _unstaged;
    private readonly FilesCard _staged;

    /// <summary>The shown worktree's path as listed (its graph row's id); null before the first.</summary>
    private string? _shownPath;

    /// <summary>The shown worktree's real folder once read (its files' root); null until then.</summary>
    private string? _root;

    /// <summary>The worktree list the shown status was read with: the session reads a new one each time it reads the
    /// worktrees again, and a refresh reads the status again then.</summary>
    private IReadOnlyList<WorktreeInfo>? _list;

    private CancellationTokenSource? _read;
    private int _token;
    private bool _released;

    /// <param name="session">The tab's session: it reads the worktree's status.</param>
    /// <param name="tree">The rows show as a tree (fileListMode), else as paths.</param>
    public WorktreeChangesPanel(RepoTabSession session, bool tree)
    {
        _session = session;
        var star = new GridLength(1, GridUnitType.Star);
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(0) });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(0) });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(RepoLayoutMetrics.Gap) });
        RowDefinitions.Add(new RowDefinition { Height = star });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(RepoLayoutMetrics.Gap) });
        RowDefinitions.Add(new RowDefinition { Height = star });

        // The folder's card.
        var folder = new Grid();
        folder.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        folder.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid header = FilesCard.Header(WorktreeGlyph, "", 4);
        _name = (TextBlock)header.Children[1];
        _open = new Button
        {
            Content = "Open Worktree",
            FontSize = 12,
            Padding = new Thickness(10, 2, 10, 2),
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(11),
            IsEnabled = false,
        };
        ToolTipService.SetToolTip(_open, "Open the worktree in its own tab");
        Grid.SetColumn(_open, 3);
        header.Children.Add(_open);
        folder.Children.Add(header);
        var body = new StackPanel { Spacing = 4, Padding = new Thickness(12, 0, 12, 10) };
        _branchLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        _branchLine.Children.Add(new FontIcon { Glyph = BranchGlyph, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        _branch = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        _branchLine.Children.Add(_branch);
        _path = new TextBlock
        {
            FontSize = 12,
            Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            IsTextSelectionEnabled = true,
        };
        body.Children.Add(_branchLine);
        body.Children.Add(_path);
        Grid.SetRow(body, 1);
        folder.Children.Add(body);
        Border folderCard = FilesCard.Card(folder);
        AutomationProperties.SetName(folderCard, "Worktree");
        Children.Add(folderCard);

        _conflicted = MakeCard("Conflicted", ConflictedGlyph, "", tree, 2, out _conflictedCard);
        _unstaged = MakeCard("Unstaged", UnstagedGlyph, "No unstaged changes", tree, 4, out _);
        _staged = MakeCard("Staged", StagedGlyph, "No staged changes", tree, 6, out _);
        _conflictedCard.Visibility = Visibility.Collapsed;

        _open.Click += (_, _) =>
        {
            if (_root is { } root)
                OpenRequested?.Invoke(root);
        };
    }

    /// <summary>A file's Copy item: the raw text, and what it is.</summary>
    internal event Action<string, string>? CopyRequested;

    /// <summary>A file's or a folder's Reveal in Explorer: the worktree's folder and the root-relative path (raw).</summary>
    internal event Action<string, string>? RevealRequested;

    /// <summary>The paths / tree switch was clicked: the new mode (true for the tree), for the preference.</summary>
    internal event Action<bool>? TreeModeChanged;

    /// <summary>Open Worktree: the worktree's real folder, to open in its tab.</summary>
    internal event Action<string>? OpenRequested;

    /// <summary>
    /// Shows the worktree at <paramref name="path"/> (its graph row's id) of <paramref name="data"/>: the folder's card
    /// and the cards' skeletons now, its files once its status is read. UI thread.
    /// </summary>
    internal void Show(string path, GraphData data)
    {
        _shownPath = path;
        _root = null;
        _open.IsEnabled = false;
        WorktreeInfo? info = Find(data, path);
        _list = data.Worktrees;
        string name = info?.Name ?? PathFlavor.Host.LastComponent(path);
        _name.Text = DisplayText.Sanitize(name);
        string? branch = info?.Worktree.Branch is { } full && full.StartsWith("refs/heads/", StringComparison.Ordinal)
            ? full["refs/heads/".Length..]
            : info?.Worktree.Branch;
        _branch.Text = branch is null ? "" : DisplayText.Sanitize(branch);
        _branchLine.Visibility = branch is null ? Visibility.Collapsed : Visibility.Visible;
        _path.Text = DisplayText.Sanitize(path);
        AutomationProperties.SetName(_path, DisplayText.ForAutomation(path));
        _conflicted.ShowPlaceholder();
        _unstaged.ShowPlaceholder();
        _staged.ShowPlaceholder();
        Read(path, placeholder: true);
    }

    /// <summary>New data: when the worktrees were read again (a new list), the shown worktree's status is read again in
    /// place, as on the Mac (refreshWorktreeSelection). UI thread.</summary>
    internal void Refresh(GraphData data)
    {
        if (_shownPath is not { } path || ReferenceEquals(data.Worktrees, _list) || Find(data, path) is null)
            return;
        _list = data.Worktrees;
        Read(path, placeholder: false);
    }

    /// <summary>Shows the rows as a tree or as paths (another card's switch). UI thread.</summary>
    internal void SetTree(bool tree)
    {
        _conflicted.SetTree(tree);
        _unstaged.SetTree(tree);
        _staged.SetTree(tree);
    }

    /// <summary>Nothing is shown any more: the read in flight is cancelled. UI thread.</summary>
    internal void Cancel()
    {
        _token++;
        _shownPath = null;
        CancelRead();
        _conflicted.Cancel();
        _unstaged.Cancel();
        _staged.Cancel();
    }

    /// <summary>The view is gone: no read is shown any more and the timers stop.</summary>
    internal void Release()
    {
        _released = true;
        Cancel();
        _conflicted.Release();
        _unstaged.Release();
        _staged.Release();
    }

    /// <summary>
    /// The conflicted, unstaged and staged files as the WIP panel lists them (WIPPanel.conflicted, unstaged and staged):
    /// conflicts in their own list, untracked files with the unstaged ones, ignored files nowhere.
    /// </summary>
    internal static (List<FileChange> Conflicted, List<FileChange> Unstaged, List<FileChange> Staged) Lists(
        WorkingStatus status)
    {
        var conflicted = new List<FileChange>();
        var unstaged = new List<FileChange>();
        var staged = new List<FileChange>();
        foreach (StatusEntry entry in status.Entries)
        {
            switch (entry.Kind)
            {
                case StatusEntryKind.Unmerged:
                    conflicted.Add(new FileChange(FileChangeKind.Conflicted, entry.Path, IsSubmodule: entry.IsSubmodule));
                    continue;
                case StatusEntryKind.Untracked:
                    unstaged.Add(new FileChange(FileChangeKind.Untracked, entry.Path));
                    continue;
                case StatusEntryKind.Ignored:
                    continue;
            }

            if (entry.IsUnstaged)
                unstaged.Add(FileChange.FromLetter((char)entry.Worktree, entry.Path, isSubmodule: entry.IsSubmodule));
            if (entry.IsStaged)
            {
                staged.Add(FileChange.FromLetter((char)entry.Index, entry.Path, entry.OriginalPath,
                    isSubmodule: entry.IsSubmodule));
            }
        }

        return (conflicted, unstaged, staged);
    }

    private static WorktreeInfo? Find(GraphData data, string path) =>
        data.Worktrees.FirstOrDefault(w => string.Equals(w.Path, path, StringComparison.Ordinal));

    /// <summary>Reads the worktree's status off the UI thread and fills the cards (the rows made there too, with each
    /// card's filter and mode of this call's time); <paramref name="placeholder"/> (or nothing filled yet): a failure
    /// shows in the cards, else it keeps what is shown.</summary>
    private void Read(string path, bool placeholder)
    {
        int token = ++_token;
        CancelRead();
        var cancel = new CancellationTokenSource();
        _read = cancel;
        CancellationToken ct = cancel.Token;
        DispatcherQueue dispatcher = DispatcherQueue;
        RepoTabSession session = _session;
        FilesCard[] cards = [_conflicted, _unstaged, _staged];
        (string Query, bool Tree)[] modes = [.. cards.Select(card => (card.Query, card.IsTree))];
        _ = Task.Run(async () =>
        {
            string? root = null;
            List<FileChange>[]? lists = null;
            List<FileListRow>[]? rows = null;
            string? failure = null;
            try
            {
                (root, WorkingStatus status) = await session.ReadWorktreeStatusAsync(path, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                (List<FileChange> conflicted, List<FileChange> unstaged, List<FileChange> staged) = Lists(status);
                lists = [conflicted, unstaged, staged];
                rows = [.. lists.Select((files, i) => FileListView.BuildRows(files, modes[i].Query, modes[i].Tree, null))];
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (GitError error)
            {
                failure = string.IsNullOrWhiteSpace(error.StderrTail) ? "git failed." : error.StderrTail;
            }
            catch (ArgumentException error)
            {
                failure = error.Message;
            }
            catch (Exception error)
            {
                CrashLog.Recovered("WorktreeChangesPanel (status not read)", error);
                failure = error.Message;
            }

            dispatcher.TryEnqueue(() =>
            {
                if (token != _token || _released)
                    return;
                _read = null;
                cancel.Dispose();
                if (lists is not null && rows is not null && root is not null)
                {
                    Fill(root, lists, rows, modes);
                }
                else if (placeholder || _root is null)
                {
                    // Nothing filled since Show (a refresh may have replaced its first read): the failure shows, never
                    // skeletons left for good. A failed refresh of filled cards keeps them.
                    foreach (FilesCard card in cards)
                        card.Fail(failure ?? "");
                }
            });
        }, CancellationToken.None);
    }

    private void Fill(string root, List<FileChange>[] lists, List<FileListRow>[] rows, (string Query, bool Tree)[] modes)
    {
        _root = root;
        _open.IsEnabled = true;
        SetConflictedShown(lists[0].Count > 0);
        FilesCard[] cards = [_conflicted, _unstaged, _staged];
        for (int i = 0; i < cards.Length; i++)
        {
            bool same = string.Equals(modes[i].Query, cards[i].Query, StringComparison.Ordinal) && modes[i].Tree == cards[i].IsTree;
            cards[i].Fill(lists[i], 0, null, same ? rows[i] : null);
        }
    }

    /// <summary>The Conflicted card above the others, sharing the height, or gone (its rows 0). Only on a real change.</summary>
    private void SetConflictedShown(bool shown)
    {
        Visibility visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (_conflictedCard.Visibility == visibility)
            return;
        _conflictedCard.Visibility = visibility;
        RowDefinitions[1].Height = new GridLength(shown ? RepoLayoutMetrics.Gap : 0);
        RowDefinitions[2].Height = shown ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
    }

    private void CancelRead()
    {
        if (_read is not { } read)
            return;
        _read = null;
        read.Cancel();
        read.Dispose();
    }

    /// <summary>A file card in grid row <paramref name="row"/>: no search (as on the Mac), its paths relative to the
    /// worktree's own folder.</summary>
    private FilesCard MakeCard(string title, string glyph, string empty, bool tree, int row, out Border card)
    {
        var files = new FilesCard(title, glyph, tree, () => _root ?? "", searchable: false);
        if (empty.Length > 0)
            files.NoFilesText = empty;
        card = FilesCard.Card(files);
        AutomationProperties.SetName(card, title);
        Grid.SetRow(card, row);
        Children.Add(card);
        files.CopyRequested += (text, what) => CopyRequested?.Invoke(text, what);
        files.RevealRequested += relative =>
        {
            if (_root is { } root)
                RevealRequested?.Invoke(root, relative);
        };
        files.TreeModeChanged += mode => TreeModeChanged?.Invoke(mode);
        return files;
    }
}
