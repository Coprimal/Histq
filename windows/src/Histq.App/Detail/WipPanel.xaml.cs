using System.Globalization;
using Histq.App.Graph;
using Histq.App.Onboarding;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Shell.Tabs;
using Histq.App.Sidebar;
using Histq.App.Support;
using Histq.App.Terminal;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Histq.App.Detail;

/// <summary>
/// The WIP row's detail (ported from WIPPanel in App/Detail/WIPPanel.swift at fa39b0c): the conflicted files (Mark as
/// Resolved stages one), the unstaged files (stage, discard or delete, Stage All, Discard All) and the staged files
/// (unstage, Unstage All), each a card of <see cref="FileListView"/> rows with their action buttons and menus, and the
/// <see cref="CommitBox"/> below them. Every action calls the session's entry points (<see cref="RepoTabSession"/>'s
/// writes: the write lane, the watcher's own-change marks, the refresh and the error toast always apply), never
/// <see cref="GitOperations"/> itself.
/// <para>
/// The lists come from the snapshot's status, so <see cref="Show"/> fills them in the click's frame (no read); a click on
/// a row's button moves its files to their new card at once (the session's moves, drawn over the status) and shows the
/// button busy until the write ends; the refresh that read its result then lists them. Discarding and deleting ask
/// first, with the Mac's texts ("This cannot be undone."). An untracked file's menu has Ignore entries (its name, all
/// <c>*.&lt;ext&gt;</c>, its folder) for <c>.gitignore</c> and the same in an "Exclude Locally" submenu for
/// <c>info/exclude</c>. An unstaged or staged file's or folder's menu has "Stash Changes in &lt;name&gt;" (a stash of
/// that path only). An unstaged or staged file's menu has Copy as Patch and Save as Patch… of its change (ported from
/// WIPPanel.swift patch at 888c259, 342-349; <see cref="Patch"/>). A row's click opens its diff on its card's side
/// (<see cref="FileTarget.Wip"/>); a conflicted row's click opens the conflict editor (<see cref="FileTarget.IsConflict"/>).
/// File history and blame come with later milestones.
/// </para>
/// <para>
/// Keys (the live bindings, <see cref="ShortcutStore"/>; ported from WIPPanel.swift 188, 236, 785 and hiddenKeys at
/// d4ecc67): while the panel shows (in the selected tab, its detail not hidden) the Commit group runs from the window,
/// as the Mac's buttons' shortcuts do: Commit (Ctrl+Enter), Stage All & Commit (Ctrl+Shift+Enter), Stage All
/// (Ctrl+Shift+S), Unstage All (Ctrl+Shift+U, asked first) and Focus Commit Message (Ctrl+Shift+M), each only when its
/// button could run. Never from a terminal page, a text control outside the panel (a pull request's comment box, the
/// reword editor keep Ctrl+Enter) or with a dialog up. On a focused Unstaged or Staged row, Stage File (S) and Unstage
/// File (U) stage or unstage it (a folder row: its files).
/// </para>
/// <para>
/// Appearance (ported from WIPPanel.swift at d4ecc67, each followed live): the commit box at the bottom or, with
/// commitBoxPosition "top", above every card; the Staged card below Unstaged or, with stagedPosition "above", above it;
/// with showFileSizes (on by default) the Unstaged rows show each file's size on disk, read off the UI thread with each
/// status read (none for a deleted file or a folder).
/// </para>
/// </summary>
public sealed partial class WipPanel : UserControl
{
    private const string ConflictedGlyph = "";
    private const string UnstagedGlyph = "";
    private const string StagedGlyph = "";
    private const string StageGlyph = "";
    private const string UnstageGlyph = "";
    private const string DiscardGlyph = "";
    private const string ResolveGlyph = "";
    private const string TreeGlyph = "";
    private const string PathsGlyph = "";

    /// <summary>The conflicted card fits its rows up to this many, then they scroll (FitFilesScroll.maxRows).</summary>
    private const double ConflictedMaxRows = 6.5;

    /// <summary>The most Unstaged files whose sizes are read (the first ones listed).</summary>
    private const int SizesLimit = 2000;

    private readonly RepoTabSession _session;
    private readonly WipCard _conflicted;
    private readonly WipCard _unstaged;
    private readonly WipCard _staged;
    private readonly CommitBox _commitBox;
    private readonly HeaderAction _discardAll;
    private readonly HeaderAction _stageAll;
    private readonly HeaderAction _unstageAll;

    /// <summary>Controls held busy across a sequence of writes (a discard of tracked, then untracked files).</summary>
    private readonly HashSet<WriteKey> _held = [];

    private readonly ShortcutStore _shortcuts;

    private readonly Preferences _preferences;
    private readonly DispatcherQueue _dispatcher;

    /// <summary>commitBoxPosition "top": the commit box above the cards.</summary>
    private bool _commitOnTop;

    /// <summary>stagedPosition "above": the Staged card above Unstaged.</summary>
    private bool _stagedAbove;

    /// <summary>showFileSizes: the Unstaged rows show their sizes.</summary>
    private bool _showsSizes;

    /// <summary>The Unstaged files' sizes shown (by path); null for none.</summary>
    private Dictionary<string, long>? _sizes;

    /// <summary>New for each sizes read: an older read's sizes are dropped (and its read stops).</summary>
    private int _sizesRead;

    /// <summary>The window's root while the panel is loaded: its keys come through there.</summary>
    private UIElement? _keyRoot;

    /// <summary>The status the cards list (the last data's); null before the first.</summary>
    private WorkingStatus? _status;

    // The lists as drawn last (the status with the session's moves).
    private List<FileChange> _conflictedFiles = [];
    private List<FileChange> _unstagedFiles = [];
    private List<FileChange> _stagedFiles = [];
    private bool _released;

    /// <param name="session">The tab's session: its status, writes, draft and open file.</param>
    /// <param name="tree">The rows show as a tree (fileListMode), else as paths.</param>
    /// <param name="shortcuts">The app's keys.</param>
    /// <param name="preferences">The app's preferences: the commit box's and the Staged card's places, the sizes.</param>
    internal WipPanel(RepoTabSession session, bool tree, ShortcutStore shortcuts, Preferences preferences)
    {
        _session = session;
        _shortcuts = shortcuts;
        _preferences = preferences;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _commitOnTop = preferences.Get<string>(PrefKey.CommitBoxPosition) == "top";
        _stagedAbove = preferences.Get<string>(PrefKey.StagedPosition) == "above";
        _showsSizes = preferences.Get<bool>(PrefKey.ShowFileSizes);
        InitializeComponent();
        Func<string> root = () => session.WorktreeRoot;
        _conflicted = new WipCard("Conflicted", ConflictedGlyph, "No conflicts left", tree, root);
        _unstaged = new WipCard("Unstaged", UnstagedGlyph, "No unstaged changes", tree, root);
        _staged = new WipCard("Staged", StagedGlyph, "No staged changes", tree, root);
        ConflictedCard.Child = _conflicted;
        UnstagedCard.Child = _unstaged;
        StagedCard.Child = _staged;
        SizeConflictedCard();
        _commitBox = new CommitBox(session, shortcuts);
        CommitCard.Child = _commitBox;

        _discardAll = new HeaderAction("Discard All", DiscardGlyph, PaletteResources.Color("DestructiveFillColor"));
        _stageAll = new HeaderAction("Stage All", null, PaletteResources.Color("StageAllFillColor"));
        _unstageAll = new HeaderAction("Unstage All", null, PaletteResources.Color("DestructiveFillColor"));
        _unstaged.Buttons.Children.Add(_discardAll.Button);
        _unstaged.Buttons.Children.Add(_stageAll.Button);
        _staged.Buttons.Children.Add(_unstageAll.Button);
        _discardAll.Button.Click += (_, _) => _ = ConfirmDiscardAllAsync();
        _stageAll.Button.Click += (_, _) => _ = _session.StageAllAsync(_unstagedFiles);
        _unstageAll.Button.Click += (_, _) => _ = ConfirmUnstageAllAsync();

        _conflicted.List.RowActions = ConflictedActions;
        _conflicted.List.RowMenu = ConflictedMenu;
        _unstaged.List.RowActions = UnstagedActions;
        _unstaged.List.RowMenu = UnstagedMenu;
        _staged.List.RowActions = StagedActions;
        _staged.List.RowMenu = StagedMenu;
        foreach ((WipCard card, bool staged) in new[] { (_conflicted, false), (_unstaged, false), (_staged, true) })
        {
            card.List.CopyRequested += (text, what) => CopyRequested?.Invoke(text, what);
            card.List.RevealRequested += relative => RevealRequested?.Invoke(relative);
            card.List.FileClicked += file => _session.SelectFile(Target(file, staged));
            card.List.HistoryRevision = static () => null;
            card.TreeModeChanged += mode => TreeModeChanged?.Invoke(mode);
        }

        _unstaged.List.RowKey = (row, combo) => RowKey(row, combo, staged: false);
        _staged.List.RowKey = (row, combo) => RowKey(row, combo, staged: true);

        _session.WritesChanged += OnWritesChanged;
        _shortcuts.Changed += _commitBox.ShowShortcuts;
        WindowManager.PreferenceChanged += OnPreferenceChanged;
        TextScale.Changed += OnTextScaleChanged;
        Loaded += (_, _) =>
        {
            StopKeys();
            if (_released || XamlRoot?.Content is not UIElement root)
                return;
            _keyRoot = root;
            root.PreviewKeyDown += OnRootPreviewKeyDown;
        };
        Unloaded += (_, _) => StopKeys();
    }

    /// <summary>The text size changed: the cards' titles and counts take it (SectionCard.swift at d4ecc67; the rows
    /// follow it in their lists) and the conflicted card its height. UI thread.</summary>
    private void OnTextScaleChanged()
    {
        _conflicted.ApplyTextScale();
        _unstaged.ApplyTextScale();
        _staged.ApplyTextScale();
        SizeConflictedCard();
    }

    /// <summary>The conflicted card fits its rows up to <see cref="ConflictedMaxRows"/> at the text size now.</summary>
    private void SizeConflictedCard() =>
        ConflictedCard.MaxHeight = PaletteResources.Double("CardHeaderHeight")
            + (FileListView.ScaledRowHeight * ConflictedMaxRows) + 8;

    /// <summary>
    /// A preference was written (<see cref="WindowManager.PreferenceChanged"/>, on the write worker): a change of the
    /// commit box's or the Staged card's place moves the cards, of the sizes reads or drops them. The value is read
    /// here and applied on the UI thread.
    /// </summary>
    private void OnPreferenceChanged(PrefKey key)
    {
        switch (key)
        {
            case PrefKey.CommitBoxPosition:
                bool top = _preferences.Get<string>(PrefKey.CommitBoxPosition) == "top";
                _dispatcher.TryEnqueue(() => Follow(() => _commitOnTop = top));
                break;
            case PrefKey.StagedPosition:
                bool above = _preferences.Get<string>(PrefKey.StagedPosition) == "above";
                _dispatcher.TryEnqueue(() => Follow(() => _stagedAbove = above));
                break;
            case PrefKey.ShowFileSizes:
                bool sizes = _preferences.Get<bool>(PrefKey.ShowFileSizes);
                _dispatcher.TryEnqueue(() => Follow(() => _showsSizes = sizes));
                break;
        }
    }

    /// <summary>Takes a preference's new value (<paramref name="set"/>), then draws the cards and reads the sizes again.
    /// UI thread.</summary>
    private void Follow(Action set)
    {
        if (_released)
            return;
        set();
        if (_status is null)
            return;
        Draw();
        _ = ReadSizesAsync();
    }

    private void StopKeys()
    {
        if (_keyRoot is { } root)
            root.PreviewKeyDown -= OnRootPreviewKeyDown;
        _keyRoot = null;
    }

    /// <summary>
    /// A key in the window while the panel is loaded: a Commit group command bound to it runs here while the panel shows
    /// (see the class), before the focused control sees the key (so Ctrl+Enter in the description never adds a line).
    /// A held key repeats nothing.
    /// </summary>
    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_released || e.Handled || !Accelerators.MayBeShortcut(e.Key) || XamlRoot is not { } root || !IsShown()
            || TerminalWebView.HasFocus(root) || Accelerators.ComboOf(e.Key) is not { } combo)
            return;
        // The onboarding card blocks the tab behind it (the Mac's refusedWhileOnboarding): no Commit group key runs.
        if (IsOnboarding())
            return;
        bool text = Accelerators.HasTextFocus(root);
        if ((text && !HasFocusInside(root))
            || Accelerators.Resolve(_shortcuts.Bindings, combo, text ? KeyFocus.Text : KeyFocus.Root, wip: true)
                is not { } command)
            return;
        e.Handled = true;
        if (e.KeyStatus.WasKeyDown || Accelerators.DialogUp(root))
            return;
        switch (command)
        {
            case ShortcutCommand.Commit:
                _ = _commitBox.CommitAsync();
                break;
            case ShortcutCommand.StageAllAndCommit:
                // Stage All & Commit (WIPPanel.swift stageAllAndCommit): a message, something to commit, then both.
                if (_commitBox.CanSend && (_unstagedFiles.Count + _stagedFiles.Count > 0 || _commitBox.IsAmending))
                    _ = StageAllAndCommitAsync();
                break;
            case ShortcutCommand.StageAll when _stageAll.Button.IsEnabled:
                _ = _session.StageAllAsync(_unstagedFiles);
                break;
            case ShortcutCommand.UnstageAll when _unstageAll.Button.IsEnabled:
                _ = ConfirmUnstageAllAsync();
                break;
            case ShortcutCommand.FocusCommitMessage when CommitCard.Visibility == Visibility.Visible:
                _commitBox.FocusSummary();
                break;
        }
    }

    /// <summary>The window holding this panel's tab runs the onboarding (<see cref="Accelerators.IsOnboarding"/>), found
    /// through the repo layout above the panel at each key (a tab moves between windows); false when none is found.</summary>
    private bool IsOnboarding()
    {
        for (DependencyObject? node = this; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is IRepoMenuHost host)
                return host.Manager.TabOf(_session) is { } tab && Accelerators.IsOnboarding(tab.Window);
        }

        return false;
    }

    /// <summary>Stages every unstaged file (none: nothing to stage), then commits or amends the box's message.</summary>
    private async Task StageAllAndCommitAsync()
    {
        if (_unstagedFiles.Count == 0 || await _session.StageAllAsync(_unstagedFiles))
            await _commitBox.CommitAsync();
    }

    /// <summary>The panel and every parent up to the window's root are visible: it is the selected tab's detail, and
    /// the detail shows (a kept tab's layout, another selection's detail and a hidden detail are Collapsed).</summary>
    private bool IsShown()
    {
        for (DependencyObject? node = this; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is UIElement { Visibility: not Visibility.Visible })
                return false;
        }

        return IsLoaded;
    }

    /// <summary>The keyboard focus is in this panel.</summary>
    private bool HasFocusInside(XamlRoot root)
    {
        for (var node = FocusManager.GetFocusedElement(root) as DependencyObject; node is not null;
             node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, this))
                return true;
        }

        return false;
    }

    /// <summary>Stage File on an Unstaged row, Unstage File on a Staged row (a folder row: its files; the Mac acts on the
    /// open WIP file from the graph and diff tables): true when the key is one of them.</summary>
    private bool RowKey(FileListRow row, KeyCombo combo, bool staged)
    {
        ShortcutCommand command = staged ? ShortcutCommand.UnstageFile : ShortcutCommand.StageFile;
        if (!_shortcuts.Bindings.Combos(command).Contains(combo))
            return false;
        List<FileChange> listed = staged ? _stagedFiles : _unstagedFiles;
        List<FileChange> files = row.File is { } file ? [file] : Under(listed, row.Path);
        if (staged && !AnyBusy(WriteAction.Unstage, files))
            Unstage(files);
        else if (!staged && !AnyBusy(WriteAction.Stage, files))
            _ = Stage(files);
        return true;
    }

    /// <summary>A file's Copy item: the raw text, and what it is.</summary>
    internal event Action<string, string>? CopyRequested;

    /// <summary>A file's or a folder's Reveal in Explorer: its root-relative path (raw).</summary>
    internal event Action<string>? RevealRequested;

    /// <summary>A card's paths / tree switch was clicked: the new mode (true for the tree), for the preference.</summary>
    internal event Action<bool>? TreeModeChanged;

    /// <summary>
    /// Shows the WIP row of <paramref name="data"/>: its cards filled from the snapshot's status and the commit box
    /// from the session's draft, in this call. UI thread.
    /// </summary>
    internal void Show(GraphData data)
    {
        _status = data.Snapshot.Status;
        (_, List<FileChange> unstaged, List<FileChange> staged) = Lists(_status, _session.Moves);
        _commitBox.Show(staged.Count, unstaged.Count + staged.Count);
        Draw();
        _ = ReadSizesAsync();
    }

    /// <summary>The status the cards list now (the last data's); null before the first.</summary>
    internal WorkingStatus? Status => _status;

    /// <summary>The parts of the onboarding tour's <paramref name="target"/> (WIPPanel.swift at dc864cb): the Unstaged and
    /// Staged cards make Unstaged and Staged, the commit box's card Commit; a hidden card is left out by
    /// <see cref="SpotlightTargets"/>.</summary>
    internal IReadOnlyList<FrameworkElement> SpotlightParts(SpotlightTarget target) => target switch
    {
        SpotlightTarget.Staging => [UnstagedCard, StagedCard],
        SpotlightTarget.CommitBox => [CommitCard],
        _ => [],
    };

    /// <summary>New data: the cards list its status when it changed (by value); true then. UI thread.</summary>
    internal bool Refresh(GraphData data)
    {
        // Each status read reads the sizes again: a file's size can change while its status does not.
        if (Equals(data.Snapshot.Status, _status))
        {
            _ = ReadSizesAsync();
            return false;
        }

        _status = data.Snapshot.Status;
        Draw();
        _ = ReadSizesAsync();
        return true;
    }

    /// <summary>Shows the rows as a tree or as paths (another card's switch). UI thread.</summary>
    internal void SetTree(bool tree)
    {
        _conflicted.SetTree(tree);
        _unstaged.SetTree(tree);
        _staged.SetTree(tree);
    }

    /// <summary>Draws the session's open file selected in its card (none otherwise). UI thread.</summary>
    internal void ShowOpenFile()
    {
        _conflicted.List.Select(OpenPath(staged: false));
        _unstaged.List.Select(OpenPath(staged: false));
        _staged.List.Select(OpenPath(staged: true));
    }

    /// <summary>Shift+F10 or the Menu key in the open file's diff with no line selected: its row's menu, when this
    /// panel shows it (false otherwise). UI thread.</summary>
    internal bool ShowOpenFileMenu() =>
        _conflicted.List.ShowSelectedMenu() || _unstaged.List.ShowSelectedMenu() || _staged.List.ShowSelectedMenu();

    /// <summary>
    /// The open WIP file <paramref name="open"/> after the status changed: the same side when its card still lists the
    /// file, else the other card's side that does (a staged file opens its staged diff), else null (its changes are
    /// gone: the diff closes). UI thread.
    /// </summary>
    internal FileTarget? Retarget(FileTarget open)
    {
        string path = open.File.Path;
        FileChange? Find(List<FileChange> files) =>
            files.FirstOrDefault(file => string.Equals(file.Path, path, StringComparison.Ordinal));
        FileChange? unstaged = Find(_unstagedFiles) ?? Find(_conflictedFiles);
        FileChange? staged = Find(_stagedFiles);
        if (open.Wip == DiffSide.Staged)
            return staged is not null ? Target(staged, true) : unstaged is not null ? Target(unstaged, false) : null;
        return unstaged is not null ? Target(unstaged, false) : staged is not null ? Target(staged, true) : null;
    }

    /// <summary>Nothing is shown any more (another detail shows): nothing reads, so nothing is cancelled. UI thread.</summary>
    internal void Cancel()
    {
    }

    /// <summary>The view is gone: the session's write events are no longer followed.</summary>
    internal void Release()
    {
        _released = true;
        StopKeys();
        _shortcuts.Changed -= _commitBox.ShowShortcuts;
        _session.WritesChanged -= OnWritesChanged;
        WindowManager.PreferenceChanged -= OnPreferenceChanged;
        TextScale.Changed -= OnTextScaleChanged;
    }

    /// <summary>
    /// The conflicted, unstaged and staged files of <paramref name="status"/> with <paramref name="moves"/> drawn
    /// (WIPPanel.lists at fa39b0c): a staged file leaves the other cards and shows staged (an untracked one as added, a
    /// conflicted one as modified); an unstaged one leaves Staged and shows unstaged (an added or copied one as
    /// untracked, a rename as its path untracked and its old path deleted).
    /// </summary>
    internal static (List<FileChange> Conflicted, List<FileChange> Unstaged, List<FileChange> Staged) Lists(
        WorkingStatus? status, IReadOnlyDictionary<string, WipMove> moves)
    {
        (List<FileChange> conflicted, List<FileChange> unstaged, List<FileChange> staged) =
            status is null ? ([], [], []) : WorktreeChangesPanel.Lists(status);
        if (moves.Count == 0)
            return (conflicted, unstaged, staged);
        var toStaged = new List<FileChange>();
        var toUnstaged = new List<FileChange>();
        foreach (WipMove move in moves.Values)
        {
            FileChange file = move.File;
            if (move.ToStaged)
            {
                FileChangeKind kind = file.Kind switch
                {
                    FileChangeKind.Untracked => FileChangeKind.Added,
                    FileChangeKind.Conflicted => FileChangeKind.Modified,
                    _ => file.Kind,
                };
                toStaged.Add(new FileChange(kind, file.Path, IsSubmodule: file.IsSubmodule));
                continue;
            }

            switch (file.Kind)
            {
                case FileChangeKind.Added or FileChangeKind.Copied:
                    toUnstaged.Add(new FileChange(FileChangeKind.Untracked, file.Path));
                    break;
                case FileChangeKind.Renamed:
                    toUnstaged.Add(new FileChange(FileChangeKind.Untracked, file.Path));
                    if (file.OriginalPath is { } original)
                        toUnstaged.Add(new FileChange(FileChangeKind.Deleted, original));
                    break;
                default:
                    toUnstaged.Add(new FileChange(file.Kind, file.Path, IsSubmodule: file.IsSubmodule));
                    break;
            }
        }

        var leaving = new HashSet<string>(toStaged.Select(file => file.Path), StringComparer.Ordinal);
        conflicted.RemoveAll(file => leaving.Contains(file.Path));
        unstaged.RemoveAll(file => leaving.Contains(file.Path));
        var unstaging = new HashSet<string>(
            moves.Values.Where(move => !move.ToStaged).Select(move => move.File.Path), StringComparer.Ordinal);
        staged.RemoveAll(file => unstaging.Contains(file.Path));
        return (conflicted, Merge(toUnstaged, unstaged), Merge(toStaged, staged));
    }

    /// <summary><paramref name="files"/> with <paramref name="added"/> (those whose path it does not list) at their place
    /// in status order: tracked files, then untracked ones, each by path. One pass, so a Stage All of thousands of files
    /// stays cheap in the click's frame.</summary>
    private static List<FileChange> Merge(List<FileChange> added, List<FileChange> files)
    {
        var listed = new HashSet<string>(files.Select(file => file.Path), StringComparer.Ordinal);
        static (int, string) Key(FileChange file) => (file.Kind == FileChangeKind.Untracked ? 1 : 0, file.Path);
        static int Compare((int Group, string Path) a, (int Group, string Path) b) =>
            a.Group != b.Group ? a.Group.CompareTo(b.Group) : string.CompareOrdinal(a.Path, b.Path);
        List<FileChange> fresh = [.. added.Where(file => listed.Add(file.Path))];
        if (fresh.Count == 0)
            return files;
        fresh.Sort((a, b) => Compare(Key(a), Key(b)));
        var result = new List<FileChange>(files.Count + fresh.Count);
        int next = 0;
        foreach (FileChange file in files)
        {
            while (next < fresh.Count && Compare(Key(fresh[next]), Key(file)) < 0)
                result.Add(fresh[next++]);
            result.Add(file);
        }

        result.AddRange(fresh.Skip(next));
        return result;
    }

    // Drawing

    private void OnWritesChanged()
    {
        if (!_released && _status is not null)
            Draw();
    }

    /// <summary>The cards from the status (with the reason in Unstaged when git was not asked for it) and the session's
    /// moves, the busy buttons, which cards show and the commit box's count. In place: a list that did not change keeps
    /// its rows and scroll.</summary>
    private void Draw()
    {
        (_conflictedFiles, _unstagedFiles, _stagedFiles) = Lists(_status, _session.Moves);
        _conflicted.Show(_conflictedFiles, OpenPath(staged: false));
        _unstaged.Show(_unstagedFiles, OpenPath(staged: false));
        _unstaged.ShowFailure(_status?.Refusal?.StderrTail);
        _staged.Show(_stagedFiles, OpenPath(staged: true));

        bool conflicts = _conflictedFiles.Count > 0;
        bool hasUnstaged = _unstagedFiles.Count > 0;
        bool hasStaged = _stagedFiles.Count > 0;
        bool commit = hasStaged || _commitBox.IsAmending;
        var star = new GridLength(1, GridUnitType.Star);
        var unstagedCard = (UnstagedCard, true, hasUnstaged || !hasStaged ? star : GridLength.Auto);
        var stagedCard = (StagedCard, hasStaged, star);
        (FrameworkElement, bool, GridLength)[] order =
        [
            (ConflictedCard, conflicts, GridLength.Auto),
            _stagedAbove ? stagedCard : unstagedCard,
            _stagedAbove ? unstagedCard : stagedCard,
        ];
        (FrameworkElement, bool, GridLength) commitCard = (CommitCard, commit, GridLength.Auto);
        Arrange(_commitOnTop ? [commitCard, .. order] : [.. order, commitCard]);
        SetShown(ConflictedCard, conflicts);
        SetShown(StagedCard, hasStaged);
        SetShown(CommitCard, commit);

        bool discarding = Busy(new WriteKey(WriteAction.DiscardAll));
        _discardAll.Show(discarding, hasUnstaged && !discarding);
        bool staging = Busy(new WriteKey(WriteAction.StageAll));
        _stageAll.Show(staging, hasUnstaged && !staging);
        bool unstaging = Busy(new WriteKey(WriteAction.UnstageAll));
        _unstageAll.Show(unstaging, hasStaged && !unstaging);
        _commitBox.SetStaged(_stagedFiles.Count, _unstagedFiles.Count + _stagedFiles.Count);
    }

    /// <summary>
    /// Puts the four cards in <paramref name="cards"/>' order (the commit box at the top or the bottom, the Staged card
    /// above or below Unstaged, WIPPanel.swift body at d4ecc67): card <c>i</c> in grid row <c>2i</c> at its height when
    /// shown (else 0), and the gap row above it only between two shown cards.
    /// </summary>
    private void Arrange((FrameworkElement Card, bool Shown, GridLength Height)[] cards)
    {
        var gap = new GridLength(RepoLayoutMetrics.Gap);
        var none = new GridLength(0);
        bool above = false;
        for (int index = 0; index < cards.Length; index++)
        {
            (FrameworkElement card, bool shown, GridLength height) = cards[index];
            if (index > 0)
                SetRow(CardsGrid.RowDefinitions[(2 * index) - 1], shown && above ? gap : none);
            SetRow(CardsGrid.RowDefinitions[2 * index], shown ? height : none);
            if (Grid.GetRow(card) != 2 * index)
                Grid.SetRow(card, 2 * index);
            above |= shown;
        }
    }

    /// <summary>
    /// The Unstaged files' sizes on disk (WIPPanel.sizes at d4ecc67), read off the UI thread and shown when this is
    /// still the last read and the sizes are on; with the sizes off, none (nothing read). Never faults.
    /// </summary>
    private async Task ReadSizesAsync()
    {
        int token = ++_sizesRead;
        if (!_showsSizes)
        {
            ShowSizes(null);
            return;
        }

        // The first SizesLimit files, copied here: Draw replaces the list while the read runs.
        List<FileChange> files = [.. _unstagedFiles.Take(SizesLimit)];
        string root = _session.WorktreeRoot;
        // A share's root is never read: a file call there connects to the host (and sends the user's credentials).
        if (files.Count == 0 || !Path.IsPathFullyQualified(root) || PathFlavor.Host.IsUncOrDevice(root))
            return;
        try
        {
            Dictionary<string, long> sizes = await Task.Run(() => Sizes(files, root, () => Volatile.Read(ref _sizesRead) != token));
            // Resumed on the UI thread.
            if (!_released && token == _sizesRead && _showsSizes)
                ShowSizes(sizes);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("WipPanel.ReadSizesAsync (sizes not shown)", error);
        }
    }

    /// <summary>Shows <paramref name="sizes"/> on the Unstaged rows unless the same ones show.</summary>
    private void ShowSizes(Dictionary<string, long>? sizes)
    {
        bool same = sizes is null
            ? _sizes is null
            : _sizes is not null && _sizes.Count == sizes.Count
                && sizes.All(entry => _sizes.TryGetValue(entry.Key, out long size) && size == entry.Value);
        if (same)
            return;
        _sizes = sizes;
        _unstaged.List.SetSizes(sizes);
    }

    /// <summary>The size on disk of each of <paramref name="files"/> under <paramref name="root"/>, by path; none for a
    /// deleted file, a submodule, a folder, a path that is not safe, one below a linked folder or that is a link itself
    /// (never followed: it could lead outside the worktree or to a share), or a file gone or unreadable since. Stops
    /// when <paramref name="superseded"/> (a newer read runs). Off the UI thread.</summary>
    private static Dictionary<string, long> Sizes(List<FileChange> files, string root, Func<bool> superseded)
    {
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        IEnumerable<string> paths = files
            .Where(file => file.Kind != FileChangeKind.Deleted && !file.IsSubmodule && RepoPath.IsSafe(file.Path))
            .Select(file => file.Path);
        // The links of many paths in one look, but not of all: a newer read must not wait for them.
        foreach (string[] some in paths.Chunk(200))
        {
            if (superseded())
                break;
            IReadOnlyList<bool> below;
            try
            {
                below = RepoPath.AreBelowLink(root, some, leaf: true);
            }
            catch (Exception)
            {
                continue; // No sizes for these.
            }

            foreach ((string path, bool isBelowLink) in some.Zip(below))
            {
                if (superseded())
                    return sizes;
                if (isBelowLink)
                    continue;
                try
                {
                    var info = new FileInfo(Path.Join(root, path));
                    if (info.Exists && !info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        sizes[path] = info.Length;
                }
                catch (Exception)
                {
                    // One entry that cannot be read shows no size; the others still do.
                }
            }
        }

        return sizes;
    }

    private static void SetRow(RowDefinition row, GridLength height)
    {
        if (row.Height != height)
            row.Height = height;
    }

    private static void SetShown(UIElement element, bool shown)
    {
        Visibility visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (element.Visibility != visibility)
            element.Visibility = visibility;
    }

    /// <summary>The open WIP file's path when its side is a staged card's (<paramref name="staged"/>) or another's.</summary>
    private string? OpenPath(bool staged) =>
        _session.OpenFile is { Wip: { } side } open && (side == DiffSide.Staged) == staged ? open.File.Path : null;

    /// <summary>A row's diff target: its card's side (an untracked file's lines from disk); a conflicted row's
    /// (<see cref="FileChangeKind.Conflicted"/> on the unstaged side) is <see cref="FileTarget.IsConflict"/>, which opens
    /// the conflict editor.</summary>
    private static FileTarget Target(FileChange file, bool staged) => new(
        "", file, null,
        staged ? DiffSide.Staged : file.Kind == FileChangeKind.Untracked ? DiffSide.Untracked : DiffSide.Unstaged);

    private bool Busy(WriteKey key) => _session.IsBusy(key) || _held.Contains(key);

    private bool AnyBusy(WriteAction action, IEnumerable<FileChange> files) =>
        files.Any(file => Busy(new WriteKey(action, file.Path)));

    /// <summary>The files of <paramref name="files"/> under the folder <paramref name="folder"/>.</summary>
    private static List<FileChange> Under(List<FileChange> files, string folder)
    {
        string prefix = folder + "/";
        return [.. files.Where(file => file.Path.StartsWith(prefix, StringComparison.Ordinal))];
    }

    // Row buttons and menus

    private IReadOnlyList<FileRowAction> ConflictedActions(FileListRow row)
    {
        List<FileChange> files = row.File is { } file ? [file] : Under(_conflictedFiles, row.Path);
        string name = row.File is null ? "Mark Folder as Resolved (Stage Files)" : "Mark as Resolved (Stage File)";
        return [new FileRowAction(ResolveGlyph, name, AnyBusy(WriteAction.Stage, files), () => Stage(files))];
    }

    private IEnumerable<MenuFlyoutItemBase> ConflictedMenu(FileListRow row, TabContextMenu.MenuActions actions)
    {
        List<FileChange> files = row.File is { } file ? [file] : Under(_conflictedFiles, row.Path);
        string name = row.File is null ? "Mark Folder as Resolved (Stage Files)" : "Mark as Resolved (Stage File)";
        return [actions.Item(name, () => Stage(files), enabled: !AnyBusy(WriteAction.Stage, files))];
    }

    private IReadOnlyList<FileRowAction> UnstagedActions(FileListRow row)
    {
        if (row.File is { } file)
        {
            return
            [
                new FileRowAction(DiscardGlyph, file.Kind == FileChangeKind.Untracked ? "Delete File…" : "Discard Changes…",
                    Busy(new WriteKey(WriteAction.Discard, file.Path)), () => _ = ConfirmDiscardAsync(file)),
                new FileRowAction(StageGlyph, "Stage File", Busy(new WriteKey(WriteAction.Stage, file.Path)),
                    () => Stage([file])),
            ];
        }

        List<FileChange> files = Under(_unstagedFiles, row.Path);
        return
        [
            new FileRowAction(DiscardGlyph, "Discard Changes in Folder…", AnyBusy(WriteAction.Discard, files),
                () => _ = ConfirmDiscardFolderAsync(row.Path, files)),
            new FileRowAction(StageGlyph, "Stage Folder", AnyBusy(WriteAction.Stage, files), () => Stage(files)),
        ];
    }

    private IEnumerable<MenuFlyoutItemBase> UnstagedMenu(FileListRow row, TabContextMenu.MenuActions actions)
    {
        if (row.File is { } file)
        {
            bool untracked = file.Kind == FileChangeKind.Untracked;
            var items = new List<MenuFlyoutItemBase>
            {
                actions.Item("Stage File", () => Stage([file]), enabled: !Busy(new WriteKey(WriteAction.Stage, file.Path))),
                actions.Item(untracked ? "Delete File…" : "Discard Changes…", () => _ = ConfirmDiscardAsync(file),
                    enabled: !Busy(new WriteKey(WriteAction.Discard, file.Path)), destructive: true),
            };
            items.AddRange(EditFile(file, staged: false, actions));
            items.AddRange(StashEntry(file.Path, actions));
            if (untracked)
                items.AddRange(IgnoreEntries(file.Path, isFolder: file.Path.EndsWith('/'), actions));
            items.AddRange(Patch(file, staged: false, actions));
            return items;
        }

        List<FileChange> files = Under(_unstagedFiles, row.Path);
        var folderItems = new List<MenuFlyoutItemBase>
        {
            actions.Item("Stage Folder", () => Stage(files), enabled: !AnyBusy(WriteAction.Stage, files)),
            actions.Item("Discard Changes in Folder…", () => _ = ConfirmDiscardFolderAsync(row.Path, files),
                enabled: !AnyBusy(WriteAction.Discard, files), destructive: true),
        };
        folderItems.AddRange(StashEntry(row.Path, actions));
        if (files.Count > 0 && files.All(change => change.Kind == FileChangeKind.Untracked))
            folderItems.AddRange(IgnoreEntries(row.Path, isFolder: true, actions));
        return folderItems;
    }

    private IReadOnlyList<FileRowAction> StagedActions(FileListRow row)
    {
        List<FileChange> files = row.File is { } file ? [file] : Under(_stagedFiles, row.Path);
        return
        [
            new FileRowAction(UnstageGlyph, row.File is null ? "Unstage Folder" : "Unstage File",
                AnyBusy(WriteAction.Unstage, files), () => Unstage(files)),
        ];
    }

    private IEnumerable<MenuFlyoutItemBase> StagedMenu(FileListRow row, TabContextMenu.MenuActions actions)
    {
        List<FileChange> files = row.File is { } file ? [file] : Under(_stagedFiles, row.Path);
        List<MenuFlyoutItemBase> items =
        [
            actions.Item(row.File is null ? "Unstage Folder" : "Unstage File", () => Unstage(files),
                enabled: !AnyBusy(WriteAction.Unstage, files)),
        ];
        if (row.File is { } edited)
            items.AddRange(EditFile(edited, staged: true, actions));
        items.AddRange(StashEntry(row.Path, actions));
        if (row.File is { } stagedFile)
            items.AddRange(Patch(stagedFile, staged: true, actions));
        return items;
    }

    /// <summary>
    /// "Stash Changes in &lt;name&gt;" of an unstaged or staged file or folder row, after a separator (RepoMenus.wipExtras
    /// at 52c12c9; not the conflicted card's: git cannot stash with unmerged files): only <paramref name="path"/>'s
    /// changes, untracked files too, go into a new stash, titled "Stash &lt;name&gt;". None for a path whose deletion is
    /// staged (git saves the stash, then fails: a rename is stashed by its new path, its old path's deletion stays
    /// staged). Off while a stash runs or its data is not handed out yet (<see cref="RepoTabSession.StashesStale"/>).
    /// </summary>
    private List<MenuFlyoutItemBase> StashEntry(string path, TabContextMenu.MenuActions actions)
    {
        if (_session.IsDeletedInIndex(path))
            return [];
        string trimmed = path.TrimEnd('/');
        string name = trimmed[(trimmed.LastIndexOf('/') + 1)..];
        bool stale = _session.StashesStale;
        return
        [
            new MenuFlyoutSeparator(),
            actions.Item("Stash Changes in " + DisplayText.Sanitize(name), () => _ = _session.StashPathAsync(path, name),
                enabled: !stale && !Busy(new WriteKey(WriteAction.Stash)), toolTip: stale ? GraphMenus.StashesStaleReason : null),
        ];
    }

    /// <summary>Copy as Patch and Save as Patch… of an unstaged (<paramref name="staged"/> false: an untracked file as a
    /// new file) or staged file row, after a separator (WIPPanel.swift patch at 888c259); none for a conflicted file (its
    /// diff does not apply) or a nested repo's folder (<c>inner/</c>).</summary>
    private List<MenuFlyoutItemBase> Patch(FileChange file, bool staged, TabContextMenu.MenuActions actions)
    {
        bool conflicted = _session.ShownStatus?.Conflicted
            .Any(entry => string.Equals(entry.Path, file.Path, StringComparison.Ordinal)) ?? false;
        if (conflicted || file.Kind == FileChangeKind.Conflicted || file.Path.EndsWith('/')
            || GraphMenus.HostOf(this) is not { } host)
        {
            return [];
        }

        PatchFile.FileSource source = staged ? new PatchFile.FileSource.Staged()
            : file.Kind == FileChangeKind.Untracked ? new PatchFile.FileSource.Untracked()
            : new PatchFile.FileSource.Unstaged();
        return GraphMenus.FilePatch(file.Path, file.OriginalPath, source, host, actions);
    }

    /// <summary>"Edit File" of a file row, after a separator (RepoMenus.editFile at 52c12c9): opens it in the editor
    /// (<see cref="RepoTabSession.OpenEditorFor"/>, the Edit tab selected in the click's call); none when it can't be
    /// edited (conflicted, deleted, an image, a submodule, an untracked folder).</summary>
    private List<MenuFlyoutItemBase> EditFile(FileChange file, bool staged, TabContextMenu.MenuActions actions) =>
        _session.CanEdit(Target(file, staged))
            ? [new MenuFlyoutSeparator(), actions.Item("Edit File", () => _session.OpenEditorFor(file.Path))]
            : [];

    /// <summary>
    /// An untracked file's "Ignore &lt;name&gt;", "Ignore All *.&lt;ext&gt;" (when it has one) and "Ignore Folder
    /// &lt;dir&gt;" (its folder, when not at the top level), a folder's "Ignore Folder &lt;dir&gt;", each adding a line
    /// to <c>.gitignore</c>; then the same in an "Exclude Locally" submenu, for <c>info/exclude</c> (this clone only)
    /// (RepoMenus.ignore at fa39b0c). Names are sanitized for the menu; the patterns are escaped by GitOperations.
    /// </summary>
    private List<MenuFlyoutItemBase> IgnoreEntries(string path, bool isFolder, TabContextMenu.MenuActions actions)
    {
        string trimmed = path.TrimEnd('/');
        int slash = trimmed.LastIndexOf('/');
        string name = trimmed[(slash + 1)..];
        string folder = isFolder ? trimmed : slash > 0 ? trimmed[..slash] : "";
        int dot = name.LastIndexOf('.');
        string extension = isFolder || dot <= 0 || dot == name.Length - 1 ? "" : name[(dot + 1)..];
        var lines = new List<(string Name, string Pattern)>();
        if (!isFolder)
            lines.Add((name, GitOperations.IgnorePatternForFile(trimmed)));
        if (extension.Length > 0)
            lines.Add(("All *." + extension, GitOperations.IgnorePatternForExtension(extension)));
        if (folder.Length > 0)
            lines.Add(("Folder " + folder, GitOperations.IgnorePatternForFolder(folder)));

        IEnumerable<MenuFlyoutItemBase> Entries(bool exclude, string verb) => lines.Select(line =>
            (MenuFlyoutItemBase)actions.Item("Ignore " + DisplayText.Sanitize(line.Name),
                () => _ = _session.IgnoreAsync(line.Pattern, exclude, verb + " " + line.Name)));

        var items = new List<MenuFlyoutItemBase> { new MenuFlyoutSeparator() };
        items.AddRange(Entries(exclude: false, "Ignore"));
        var local = new MenuFlyoutSubItem { Text = "Exclude Locally" };
        foreach (MenuFlyoutItemBase item in Entries(exclude: true, "Exclude"))
            local.Items.Add(item);
        items.Add(local);
        return items;
    }

    // Writes (each through the session's entry points)

    /// <summary>Stages <paramref name="files"/> (a file, or a folder's), moving them to Staged at once; whether it
    /// succeeded.</summary>
    private Task<bool> Stage(List<FileChange> files) =>
        files.Count > 0 ? _session.StageAsync([.. files.Select(file => file.Path)], files) : Task.FromResult(false);

    /// <summary>Unstages <paramref name="files"/> (a rename's old path too, or its deletion stays staged), moving them to
    /// Unstaged at once.</summary>
    private void Unstage(List<FileChange> files)
    {
        if (files.Count == 0)
            return;
        List<string> paths = [.. files.SelectMany(file => file.OriginalPath is { } original ? new[] { original, file.Path } : [file.Path])
            .Distinct(StringComparer.Ordinal)];
        _ = _session.UnstageAsync(paths, files, [.. files.Select(file => new WriteKey(WriteAction.Unstage, file.Path))]);
    }

    /// <summary>Discards the tracked files of <paramref name="files"/>, then deletes the untracked ones (stopping at the
    /// first failure), with <paramref name="busy"/> busy throughout.</summary>
    private async Task DiscardFilesAsync(List<FileChange> files, List<WriteKey> busy)
    {
        List<string> tracked = [.. files.Where(file => file.Kind != FileChangeKind.Untracked).Select(file => file.Path)];
        List<string> untracked = [.. files.Where(file => file.Kind == FileChangeKind.Untracked).Select(file => file.Path)];
        _held.UnionWith(busy);
        try
        {
            if (tracked.Count > 0 && !await _session.DiscardAsync(tracked, busy))
                return;
            if (untracked.Count > 0)
                await _session.RemoveUntrackedAsync(untracked, busy);
        }
        finally
        {
            _held.ExceptWith(busy);
            OnWritesChanged();
        }
    }

    private async Task<bool> ConfirmAsync(DialogText title, string message, string button) =>
        !_released && XamlRoot is { } root && await ConfirmDialog.AskAsync(root, title, message, button);

    private async Task ConfirmDiscardAsync(FileChange file)
    {
        bool untracked = file.Kind == FileChangeKind.Untracked;
        DialogText title = new DialogText(untracked ? "Delete " : "Discard the changes to ").Code(file.Name).Text("?");
        if (!await ConfirmAsync(title, "This cannot be undone.", untracked ? "Delete" : "Discard"))
        {
            return;
        }

        await DiscardFilesAsync([file], [new WriteKey(WriteAction.Discard, file.Path)]);
    }

    private async Task ConfirmDiscardFolderAsync(string folder, List<FileChange> files)
    {
        if (files.Count == 0)
            return;
        bool hasUntracked = files.Any(file => file.Kind == FileChangeKind.Untracked);
        string name = folder[(folder.LastIndexOf('/') + 1)..];
        if (!await ConfirmAsync(new DialogText($"Discard the changes to {FileCount(files)} in ").Code(name).Text("?"),
                (hasUntracked ? "Its untracked files are deleted. " : "") + "This cannot be undone.", "Discard"))
        {
            return;
        }

        await DiscardFilesAsync(files, [.. files.Select(file => new WriteKey(WriteAction.Discard, file.Path))]);
    }

    /// <summary>Asks, then discards every file of the Unstaged card as listed now: the tracked ones take their index
    /// version, the untracked ones are deleted. Staged changes stay.</summary>
    private async Task ConfirmDiscardAllAsync()
    {
        List<FileChange> files = _unstagedFiles;
        if (files.Count == 0)
            return;
        bool hasUntracked = files.Any(file => file.Kind == FileChangeKind.Untracked);
        if (!await ConfirmAsync(new DialogText($"Discard the unstaged changes to {FileCount(files)}?"),
                "Staged changes stay. " + (hasUntracked ? "Untracked files are deleted. " : "") + "This cannot be undone.",
                "Discard All"))
        {
            return;
        }

        await DiscardFilesAsync(files, [new WriteKey(WriteAction.DiscardAll)]);
    }

    /// <summary>Asks, then unstages every file of the Staged card, moving them to Unstaged at once.</summary>
    private async Task ConfirmUnstageAllAsync()
    {
        List<FileChange> files = _stagedFiles;
        if (files.Count == 0
            || !await ConfirmAsync(new DialogText($"Unstage {FileCount(files)}?"),
                "Their changes stay in the working tree, in Unstaged.", "Unstage All"))
        {
            return;
        }

        await _session.UnstageAllAsync(files);
    }

    /// <summary>"1 file" or "&lt;n&gt; files".</summary>
    private static string FileCount(List<FileChange> files) =>
        files.Count == 1 ? "1 file" : files.Count.ToString(CultureInfo.CurrentCulture) + " files";

    // Parts

    /// <summary>A WIP card's content: its header (glyph, title, count, its buttons, the paths / tree switch) over its
    /// <see cref="FileListView"/> rows (FilesCard's parts; no search, as on the Mac).</summary>
    private sealed partial class WipCard : Grid
    {
        private readonly TextBlock _title;
        private readonly TextBlock _count;
        private readonly Button _mode;

        /// <summary>As the one of <see cref="FilesCard"/>.</summary>
        private readonly TextBlock _failure = new()
        {
            FontSize = 13,
            Opacity = 0.6,
            Margin = new Thickness(6, 4, 6, 4),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            Visibility = Visibility.Collapsed,
        };

        public WipCard(string title, string glyph, string empty, bool tree, Func<string> root)
        {
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            Grid header = FilesCard.Header(glyph, title, 5);
            _title = (TextBlock)header.Children[1];
            _count = new TextBlock { FontSize = 12, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(_count, 2);
            ApplyTextScale();
            Buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(Buttons, 3);
            _mode = FilesCard.HeaderButton(tree ? TreeGlyph : PathsGlyph, ModeName(tree), 4);
            header.Children.Add(_count);
            header.Children.Add(Buttons);
            header.Children.Add(_mode);
            Children.Add(header);
            List = new FileListView { Root = root, NoFilesText = empty };
            List.SetTree(tree);
            var body = new Grid { Padding = new Thickness(6, 0, 6, 6) };
            Grid.SetRow(body, 1);
            body.Children.Add(List);
            body.Children.Add(_failure);
            Children.Add(body);
            _mode.Click += (_, _) =>
            {
                bool next = !List.IsTree;
                SetTree(next);
                TreeModeChanged?.Invoke(next);
            };
        }

        internal event Action<bool>? TreeModeChanged;

        internal FileListView List { get; }

        /// <summary>The header's buttons (Stage All, Discard All, Unstage All).</summary>
        internal StackPanel Buttons { get; }

        /// <summary>Lists <paramref name="files"/> in place with the count, the file at <paramref name="open"/>
        /// selected.</summary>
        internal void Show(List<FileChange> files, string? open)
        {
            string count = files.Count.ToString(CultureInfo.CurrentCulture);
            if (!string.Equals(_count.Text, count, StringComparison.Ordinal))
                _count.Text = count;
            List.Update(files, open);
        }

        /// <summary>Why the files are not known, in place of the rows and the count; null when they are.</summary>
        internal void ShowFailure(string? reason)
        {
            _failure.Text = reason is null ? "" : "Histq couldn't read the changes: " + DisplayText.Sanitize(reason);
            SetShown(_failure, reason is not null);
            SetShown(List, reason is null);
            SetShown(_count, reason is null);
        }

        /// <summary>The title and the count at the text size now. UI thread.</summary>
        internal void ApplyTextScale()
        {
            TextScale.Apply(_title);
            TextScale.Apply(_count);
        }

        internal void SetTree(bool tree)
        {
            List.SetTree(tree);
            if (_mode.Content is FontIcon icon)
                icon.Glyph = tree ? TreeGlyph : PathsGlyph;
            AutomationProperties.SetName(_mode, ModeName(tree));
            ToolTipService.SetToolTip(_mode, ModeName(tree));
        }

        private static string ModeName(bool tree) => tree ? "Show as Paths" : "Show as Tree";
    }

    /// <summary>A card header's coloured button (the Mac's RowTextButtonStyle with a fill): its title, or only its glyph
    /// (the title as its tooltip) where the header has no room; a small ring while its write runs.</summary>
    private sealed class HeaderAction
    {
        private readonly ProgressRing _ring;
        private readonly FrameworkElement _label;

        public HeaderAction(string title, string? glyph, Color fill)
        {
            _ring = new ProgressRing { Width = 12, Height = 12, IsActive = false, Visibility = Visibility.Collapsed };
            _label = glyph is null
                ? new TextBlock { Text = title, FontSize = 12 }
                : new FontIcon { Glyph = glyph, FontSize = 12 };
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            content.Children.Add(_ring);
            content.Children.Add(_label);
            Button = new Button
            {
                Content = content,
                Padding = new Thickness(8, 2, 8, 2),
                MinWidth = 0,
                MinHeight = 0,
                CornerRadius = new CornerRadius(11),
                VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(fill),
                Foreground = new SolidColorBrush(PaletteResources.Color("OnAccentColor")),
            };
            AutomationProperties.SetName(Button, title);
            if (glyph is not null)
                ToolTipService.SetToolTip(Button, title);
        }

        public Button Button { get; }

        public void Show(bool busy, bool enabled)
        {
            _ring.IsActive = busy;
            _ring.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            _label.Visibility = busy && _label is FontIcon ? Visibility.Collapsed : Visibility.Visible;
            Button.IsEnabled = enabled;
        }
    }
}
