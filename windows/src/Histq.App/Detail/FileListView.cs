using Histq.App.Graph;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Shell.Tabs;
using Histq.App.Sidebar;
using Histq.App.Support;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.Detail;

/// <summary>
/// A row of a <see cref="FileListView"/> as it shows it: a folder (the tree) or a file. The texts are made safe to show
/// and to read through UI Automation when the row is made; <see cref="Path"/> and <see cref="File"/> stay raw (copied
/// and revealed as git wrote them).
/// </summary>
internal sealed partial class FileListRow
{
    /// <summary>The file; null for a folder row.</summary>
    public FileChange? File { get; init; }

    /// <summary>The folder's or the file's root-relative path (raw).</summary>
    public required string Path { get; init; }

    public required int Depth { get; init; }

    public required string Name { get; init; }

    /// <summary>The file's folder, dimmed after its name (the paths mode); empty otherwise.</summary>
    public string Folder { get; init; } = "";

    public required string ToolTip { get; init; }

    public required string AutomationName { get; init; }

    /// <summary>The file's size, or a folder's total (sizes shown only when the list was given them); set again in place
    /// when only the sizes change (<see cref="FileListView.SetSizes"/>).</summary>
    public long? Size { get; set; }
}

/// <summary>A row's action button (the WIP cards' stage, unstage, discard): its glyph, its name (its tooltip and UI
/// Automation name), whether its write runs (a small ring then shows in its place, as on the Mac) and what it does.</summary>
internal sealed record FileRowAction(string Glyph, string Name, bool Busy, Action Invoke);

/// <summary>
/// The changed files of a commit or a stash (ported from FileListView in App/Detail/FileListView.swift at fa39b0c), as
/// one row per path (the name, then its folder dimmed, in git's order) or as a folder tree (<see cref="FileTree"/>):
/// <see cref="IsTree"/>, the fileListMode preference. Each file row has its kind's glyph in its kind's color (orange
/// edited, green added, red removed, purple conflicted, cyan renamed), the path's tooltip on its name, and its size when
/// <see cref="Show"/> is given sizes (a folder its total). <see cref="SetQuery"/> filters the rows (every word of the
/// query in the path, <see cref="FileSearch"/>). A click on a file row selects it at once and raises
/// <see cref="FileClicked"/>; a folder row is never selected. A row's menu (a right click, Shift+F10, the menu key):
/// Copy Relative Path, Copy Full Path (with Windows' separators) and Reveal in Explorer, after a tracked file's File
/// History and Blame (none for a deleted file) when the list is given <see cref="HistoryRevision"/> (a stash's file adds
/// Apply This File first, <see cref="StashHash"/>; a commit's file Checkout File from This Commit,
/// <see cref="CommitHash"/>, then Copy as Patch, Save as Patch… and the AI submenu when it is not a merge,
/// <see cref="PatchCommit"/>); a folder's: Reveal in Explorer.
/// A WIP card gives its rows action buttons (<see cref="RowActions"/>, at the row's end) and menu entries before those
/// (<see cref="RowMenu"/>), and lists new files in place (<see cref="Update"/>: the scroll position kept).
/// <para>
/// The rows are a virtualized ListView: only the rows on screen get an element, each made once per container
/// (<see cref="FileRowView"/>) and given its row as the container is reused, so a commit with thousands of files does
/// not make thousands of elements.
/// </para>
/// <para>
/// The rows follow the text size live (<see cref="TextScale"/>, FileListView.swift at d4ecc67): their texts scale and a
/// row is <see cref="ScaledRowHeight"/> tall; the list follows it while loaded.
/// </para>
/// <para>
/// A list of more than <see cref="InlineLimit"/> files makes its rows on a background task (ported from FileListView
/// and FileTree in App/Detail/FileListView.swift at d4ecc67, 1b35df3 and 0a59667): a filter key, a paths / tree switch
/// or new files never hold the UI thread while a 50,000-file tree is made. Each rebuild is numbered, so only the newest
/// one's rows are shown; until they come the previous rows stay in place (and the scroll with them) but take no click,
/// key or menu, so none of their actions runs on the new list (<see cref="IsBuilding"/>). Not dimmed: a build under
/// SpinnerDelay must not flash. A shorter list's rows are made in the call, as before.
/// </para>
/// </summary>
internal sealed partial class FileListView : Grid
{
    /// <summary>A row's height: the Mac's 26 at the regular text size.</summary>
    internal const double RowHeight = 26;

    /// <summary>A row's height at the current text size: 26 unless a line of text and 5 above and below need more
    /// (FileListView.rowHeight at d4ecc67: 26 / 26 / 28).</summary>
    internal static double ScaledRowHeight => TextScale.RowHeight(RowHeight);

    private readonly ListView _list;
    private readonly TextBlock _empty;
    private IReadOnlyList<FileChange> _files = [];
    private IReadOnlyDictionary<string, long>? _sizes;
    private string _query = "";
    private string? _selectedPath;
    private List<FileListRow> _rows = [];
    private bool _restoring;

    /// <summary>The number of the newest rebuild: a background build's rows are shown only while it is still the
    /// newest (a newer filter key, switch or list drops them).</summary>
    private int _build;

    public FileListView()
    {
        _list = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single,
            IsItemClickEnabled = true,
            // Arrow keys move the focus only; Enter or Space clicks (ItemClick), as a pointer does.
            SingleSelectionFollowsFocus = false,
        };
        AutomationProperties.SetName(_list, "Files");
        _list.ChoosingItemContainer += OnChoosingItemContainer;
        _list.ContainerContentChanging += OnContainerContentChanging;
        _list.ItemClick += OnItemClick;
        _list.SelectionChanged += OnSelectionChanged;
        _list.ContextRequested += OnContextRequested;
        _list.PreviewKeyDown += OnListPreviewKeyDown;
        _empty = new TextBlock
        {
            FontSize = 13,
            Opacity = 0.6,
            Margin = new Thickness(6, 4, 6, 4),
            Visibility = Visibility.Collapsed,
        };
        Children.Add(_list);
        Children.Add(_empty);
        Loaded += (_, _) =>
        {
            TextScale.Changed -= OnTextScaleChanged;
            TextScale.Changed += OnTextScaleChanged;
            OnTextScaleChanged();
        };
        Unloaded += (_, _) => TextScale.Changed -= OnTextScaleChanged;
    }

    /// <summary>The text size now: the empty text and the realized rows take it (a row shown later takes it as it is
    /// shown). UI thread.</summary>
    private void OnTextScaleChanged()
    {
        double size = TextScale.Scaled(13);
        if (_empty.FontSize != size)
            _empty.FontSize = size;
        if (_list.ItemsPanelRoot is not { } panel)
            return;
        foreach (UIElement child in panel.Children)
        {
            if (child is ListViewItem { Tag: FileRowView view } container)
                SizeContainer(container, view);
        }
    }

    /// <summary>The container's height and its row element's texts at the current text size.</summary>
    private static void SizeContainer(ListViewItem container, FileRowView view)
    {
        double height = ScaledRowHeight;
        if (container.Height != height)
        {
            container.MinHeight = height;
            container.Height = height;
        }

        view.ApplyTextSize();
    }

    /// <summary>A file row was clicked (or Enter / Space on it): its file.</summary>
    internal event Action<FileChange>? FileClicked;

    /// <summary>A menu's Copy item: the text, and what it is ("Relative Path", "Full Path").</summary>
    internal event Action<string, string>? CopyRequested;

    /// <summary>A menu's Reveal in Explorer: the row's root-relative path (raw).</summary>
    internal event Action<string>? RevealRequested;

    /// <summary>The worktree's top folder when a menu item runs: Copy Full Path joins a row's path to it.</summary>
    internal Func<string>? Root { get; set; }

    /// <summary>A row's action buttons (file and folder rows), asked each time the row is shown or
    /// <see cref="RefreshActions"/> runs; null for none.</summary>
    internal Func<FileListRow, IReadOnlyList<FileRowAction>>? RowActions { get; set; }

    /// <summary>A key pressed on a focused row, as its combo (<see cref="Accelerators.ComboOf"/>): true when it was
    /// used (a WIP card's Stage File / Unstage File, S / U by default), before the list's own keys; null for
    /// none.</summary>
    internal Func<FileListRow, KeyCombo, bool>? RowKey { get; set; }

    /// <summary>A row's menu entries before the Copy and Reveal ones (a separator between); null for none.</summary>
    internal Func<FileListRow, TabContextMenu.MenuActions, IEnumerable<MenuFlyoutItemBase>>? RowMenu { get; set; }

    /// <summary>The revision a file row's File History starts from and its Blame is at, asked when its menu opens (null:
    /// HEAD's history and the working tree's blame, for a WIP file); unset, the rows have neither item.</summary>
    internal Func<string?>? HistoryRevision { get; set; }

    /// <summary>The stash whose files the list shows (its commit hash), asked when a menu opens; null (or unset) for any
    /// other list. A stash's file rows have Apply This File before their File History and Blame
    /// (<see cref="GraphMenus.StashFile"/>).</summary>
    internal Func<string?>? StashHash { get; set; }

    /// <summary>The commit whose files the list shows (its hash), asked when a menu opens; null (or unset) for any other
    /// list (a stash, a compare, the WIP). A commit's file rows have Checkout File from This Commit before their File
    /// History and Blame (none for a deleted file or a submodule).</summary>
    internal Func<string?>? CommitHash { get; set; }

    /// <summary>The commit whose file rows get Copy as Patch and Save as Patch… of their change (the commit's own, as a
    /// mail: CommitDetailPanel.swift 83-90 at 888c259), asked when a menu opens; null (or unset) for a merge commit, a
    /// stash or any other list. A file the commit did not change has none.</summary>
    internal Func<string?>? PatchCommit { get; set; }

    /// <summary>Folders and their files (the tree), else one row per path.</summary>
    internal bool IsTree { get; private set; } = true;

    /// <summary>What the list says when it has no file at all (a compare's "No differences").</summary>
    internal string NoFilesText { get; set; } = "No file changes";

    /// <summary>The rows shown now (through the query).</summary>
    internal int RowCount => _rows.Count;

    /// <summary>Lists of up to this many files get their rows in the call; longer ones on a background task
    /// (FileTree.inlineLimit at d4ecc67).</summary>
    internal const int InlineLimit = 5_000;

    /// <summary>A long list's rows are being made off the UI thread: the rows shown are the previous ones, which take no
    /// click, key or menu meanwhile. UI thread.</summary>
    internal bool IsBuilding { get; private set; }

    /// <summary>A background build's rows were put in place (<see cref="IsBuilding"/> is false again). UI
    /// thread.</summary>
    internal event Action? RowsShown;

    /// <summary>Where the list scrolls when a rebuild's rows are put in place.</summary>
    private enum RowsPlace
    {
        /// <summary>As a new source puts it (the top).</summary>
        Source,

        /// <summary>To the first row (<see cref="Show"/>).</summary>
        Top,

        /// <summary>Back to the scroll position the list had when the rebuild started (<see cref="Update"/>).</summary>
        InPlace,
    }

    /// <summary>
    /// Lists <paramref name="files"/> (raw), with the file at <paramref name="selectedPath"/> selected (null for none)
    /// and <paramref name="sizes"/> by path (null shows no sizes), from the top. UI thread.
    /// </summary>
    /// <param name="rows">The rows <see cref="BuildRows"/> made for these files, sizes, <see cref="Query"/> and
    /// <see cref="IsTree"/> (off the UI thread, for a big list); null to make them here (on a background task past
    /// <see cref="InlineLimit"/> files: <see cref="IsBuilding"/> until <see cref="RowsShown"/>).</param>
    internal void Show(
        IReadOnlyList<FileChange> files, string? selectedPath, IReadOnlyDictionary<string, long>? sizes = null,
        List<FileListRow>? rows = null)
    {
        _files = files;
        _sizes = sizes;
        _selectedPath = selectedPath;
        Rebuild(rows, RowsPlace.Top);
    }

    /// <summary>
    /// Lists <paramref name="files"/> (raw) in place, with the file at <paramref name="selectedPath"/> selected: the
    /// same files (by value) only show their action buttons again (<see cref="RefreshActions"/>); other files are
    /// listed at the scroll position the list had (a stage click in a long list does not jump to its top), with the
    /// sizes the list has (<see cref="SetSizes"/>). UI thread.
    /// </summary>
    internal void Update(IReadOnlyList<FileChange> files, string? selectedPath)
    {
        if (_list.ItemsSource is not null && files.SequenceEqual(_files))
        {
            Select(selectedPath);
            RefreshActions();
            return;
        }

        _files = files;
        _selectedPath = selectedPath;
        RebuildInPlace();
    }

    /// <summary>Shows <paramref name="sizes"/> by path (null: none) on the listed rows in place (the WIP's Unstaged card,
    /// PrefKey.showFileSizes): the same rows keep their containers, scroll and focus; only the realized rows whose size
    /// changed are drawn again. UI thread.</summary>
    internal void SetSizes(IReadOnlyDictionary<string, long>? sizes)
    {
        if (ReferenceEquals(sizes, _sizes))
            return;
        _sizes = sizes;
        // A background build in flight made its rows with the old sizes: they take these once in place.
        if (!IsBuilding)
            ApplySizes();
    }

    /// <summary>Puts <see cref="_sizes"/> on the listed rows in place (<see cref="SetSizes"/>).</summary>
    private void ApplySizes()
    {
        IReadOnlyDictionary<string, long>? sizes = _sizes;
        for (int index = 0; index < _rows.Count; index++)
        {
            FileListRow row = _rows[index];
            long? size = row.File is null
                ? FolderSize(row.Path, sizes)
                : sizes is not null && sizes.TryGetValue(row.Path, out long found) ? found : null;
            if (size == row.Size)
                continue;
            row.Size = size;
            if (_list.ContainerFromIndex(index) is ListViewItem { Tag: FileRowView view })
                view.Show(row, this);
        }
    }

    /// <summary>The rows made again at the scroll position the list had.</summary>
    private void RebuildInPlace() => Rebuild(null, RowsPlace.InPlace);

    /// <summary>Shows the realized rows' action buttons again (a write started or ended). UI thread.</summary>
    internal void RefreshActions()
    {
        if (RowActions is null)
            return;
        for (int index = 0; index < _rows.Count; index++)
        {
            if (_list.ContainerFromIndex(index) is ListViewItem { Tag: FileRowView view })
                view.Show(_rows[index], this);
        }
    }

    /// <summary>The list's own scroll viewer (its template's first one).</summary>
    private static ScrollViewer? FindScrollViewer(DependencyObject element)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(element, i);
            if ((child as ScrollViewer ?? FindScrollViewer(child)) is { } found)
                return found;
        }

        return null;
    }

    /// <summary>The filter's query.</summary>
    internal string Query => _query;

    /// <summary>Shows the rows as a tree or as paths. UI thread.</summary>
    internal void SetTree(bool tree)
    {
        if (tree == IsTree)
            return;
        IsTree = tree;
        Rebuild();
    }

    /// <summary>Filters the rows by <paramref name="query"/> (empty: every file). UI thread.</summary>
    internal void SetQuery(string query)
    {
        if (string.Equals(query, _query, StringComparison.Ordinal))
            return;
        _query = query;
        Rebuild();
    }

    /// <summary>The path of the file drawn as selected; null for none. UI thread.</summary>
    internal string? SelectedPath => _selectedPath;

    /// <summary>Draws the file at <paramref name="path"/> as selected (null: none). UI thread.</summary>
    internal void Select(string? path)
    {
        _selectedPath = path;
        SyncSelection();
    }

    /// <summary>
    /// The rows of the files, query, mode and sizes as they are now: <paramref name="rows"/> when given (made off the UI
    /// thread for them), else made in the call for a list of up to <see cref="InlineLimit"/> files, else on a background
    /// task whose rows are put in place only while this is still the newest rebuild (<see cref="IsBuilding"/> until
    /// then). <paramref name="place"/>: where the list scrolls once they are in place. UI thread.
    /// </summary>
    private void Rebuild(List<FileListRow>? rows = null, RowsPlace place = RowsPlace.Source)
    {
        int build = ++_build;
        double offset = place == RowsPlace.InPlace ? FindScrollViewer(_list)?.VerticalOffset ?? 0 : 0;
        if (rows is not null || _files.Count <= InlineLimit)
        {
            SetBuilding(false);
            Take(rows ?? BuildRows(_files, _query, IsTree, _sizes), place, offset);
            return;
        }

        // What the rows are made of, as it is now: the caller never changes the lists or the sizes it handed over.
        IReadOnlyList<FileChange> files = _files;
        string query = _query;
        bool tree = IsTree;
        IReadOnlyDictionary<string, long>? sizes = _sizes;
        SetBuilding(true);
        Microsoft.UI.Dispatching.DispatcherQueue dispatcher = DispatcherQueue;
        _ = Task.Run(() =>
        {
            List<FileListRow> built;
            try
            {
                built = BuildRows(files, query, tree, sizes);
            }
            catch (Exception error)
            {
                CrashLog.Recovered("FileListView (rows not made)", error);
                built = [];
            }

            dispatcher.TryEnqueue(() =>
            {
                if (build != _build)
                    return;
                SetBuilding(false);
                Take(built, place, offset);
                // Sizes that came during the build.
                if (!ReferenceEquals(sizes, _sizes))
                    ApplySizes();
                RowsShown?.Invoke();
            });
        }, CancellationToken.None);
    }

    /// <summary>Shows <paramref name="rows"/>, the empty text when there are none and the open file's row selected, then
    /// scrolls as <paramref name="place"/> says (<paramref name="offset"/>: the position to go back to).</summary>
    private void Take(List<FileListRow> rows, RowsPlace place, double offset)
    {
        _rows = rows;
        _list.ItemsSource = _rows;
        _empty.Text = _files.Count == 0 ? NoFilesText : "No matching files";
        _empty.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SyncSelection();
        if (place == RowsPlace.Top && _rows.Count > 0)
        {
            _list.ScrollIntoView(_rows[0]);
        }
        else if (place == RowsPlace.InPlace && offset > 0 && FindScrollViewer(_list) is { } scroll)
        {
            _list.UpdateLayout();
            scroll.ChangeView(null, offset, null, disableAnimation: true);
        }
    }

    /// <summary>While a background build runs the rows shown take no pointer (and, in their handlers, no key or menu),
    /// and the empty text, which would speak of the previous list, is hidden.</summary>
    private void SetBuilding(bool building)
    {
        if (building == IsBuilding)
            return;
        IsBuilding = building;
        _list.IsHitTestVisible = !building;
        if (building)
            _empty.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// The rows of <paramref name="files"/> that <paramref name="query"/> matches, as a tree or as paths, with
    /// <paramref name="sizes"/>: every shown text made safe to show and to read through UI Automation. Pure, so a big
    /// list's rows are made off the UI thread.
    /// </summary>
    internal static List<FileListRow> BuildRows(
        IReadOnlyList<FileChange> files, string query, bool tree, IReadOnlyDictionary<string, long>? sizes)
    {
        IReadOnlyList<FileChange> shown = FileSearch.Filter(files, query);
        return tree ? TreeRows(shown, sizes) : [.. shown.Select(file => FileRow(file, 0, file.Name, true, sizes))];
    }

    private static List<FileListRow> TreeRows(IReadOnlyList<FileChange> files, IReadOnlyDictionary<string, long>? sizes)
    {
        var rows = new List<FileListRow>();
        foreach (FileTree.Row row in FileTree.Rows(files))
        {
            if (row.File is { } file)
            {
                rows.Add(FileRow(file, row.Depth, row.Name, false, sizes));
                continue;
            }

            string name = DisplayText.Sanitize(row.Name);
            rows.Add(new FileListRow
            {
                Path = row.Path,
                Depth = row.Depth,
                Name = name,
                ToolTip = DisplayText.Sanitize(row.Path),
                AutomationName = DisplayText.ForAutomation("Folder " + row.Path),
                Size = FolderSize(row.Path, sizes),
            });
        }

        return rows;
    }

    /// <param name="name">The row's name: the file's, or (a tree past its limits) the rest of its path.</param>
    private static FileListRow FileRow(
        FileChange file, int depth, string name, bool showsFolder, IReadOnlyDictionary<string, long>? sizes)
    {
        string path = file.OriginalPath is { } original ? original + " → " + file.Path : file.Path;
        return new FileListRow
        {
            File = file,
            Path = file.Path,
            Depth = depth,
            Name = DisplayText.Sanitize(name),
            Folder = showsFolder ? DisplayText.Sanitize(file.Folder) : "",
            ToolTip = DisplayText.Sanitize(path),
            AutomationName = DisplayText.ForAutomation(file.KindName + ", " + path),
            Size = sizes is not null && sizes.TryGetValue(file.Path, out long size) ? size : null,
        };
    }

    /// <summary>The total size of the files under <paramref name="folder"/>; null when none has one or sizes are off.</summary>
    private static long? FolderSize(string folder, IReadOnlyDictionary<string, long>? sizes)
    {
        if (sizes is null)
            return null;
        string prefix = folder + "/";
        long total = 0;
        bool any = false;
        foreach ((string path, long size) in sizes)
        {
            if (!path.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            total += size;
            any = true;
        }

        return any ? total : null;
    }

    /// <summary>Selects the open file's row, or none (a folder row never).</summary>
    private void SyncSelection()
    {
        FileListRow? row = _selectedPath is null
            ? null
            : _rows.FirstOrDefault(row => row.File is not null && string.Equals(row.Path, _selectedPath, StringComparison.Ordinal));
        if (ReferenceEquals(_list.SelectedItem, row))
            return;
        _restoring = true;
        try
        {
            _list.SelectedItem = row;
        }
        finally
        {
            _restoring = false;
        }
    }

    private void OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (IsBuilding || e.ClickedItem is not FileListRow { File: { } file } row)
            return;
        _selectedPath = row.Path;
        SyncSelection();
        FileClicked?.Invoke(file);
    }

    /// <summary>A folder row is never selected: a click on it gives the selection back to the open file's row.</summary>
    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_restoring && _list.SelectedItem is FileListRow { File: null })
            SyncSelection();
    }

    /// <summary>Each container is made here with its own row element (kept in its Tag; no XAML template) and reused
    /// as it is: the list never prepares it with the row object as its content.</summary>
    private static void OnChoosingItemContainer(ListViewBase sender, ChoosingItemContainerEventArgs args)
    {
        if (args.ItemContainer is not ListViewItem { Tag: FileRowView })
        {
            var view = new FileRowView();
            args.ItemContainer = new ListViewItem
            {
                Content = view,
                Tag = view,
                MinHeight = ScaledRowHeight,
                Height = ScaledRowHeight,
                Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
            };
        }

        args.IsContainerPrepared = true;
    }

    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not FileListRow row || args.ItemContainer is not ListViewItem container)
            return;
        // The container's own row element shows the row, never the row object itself.
        if (container.Tag is not FileRowView view)
        {
            view = new FileRowView();
            container.Tag = view;
        }

        if (!ReferenceEquals(container.Content, view))
            container.Content = view;
        SizeContainer(container, view);
        view.Show(row, this);
        AutomationProperties.SetName(container, row.AutomationName);
        args.Handled = true;
    }

    /// <summary>A key on a focused row goes to <see cref="RowKey"/> first.</summary>
    private void OnListPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!IsBuilding && RowKey is { } rowKey && e.OriginalSource is ListViewItem container
            && _list.ItemFromContainer(container) is FileListRow row && Accelerators.ComboOf(e.Key) is { } combo
            && rowKey(row, combo))
            e.Handled = true;
    }

    /// <summary>The menu of a row: from its container (the keyboard) or from its element (the pointer).</summary>
    private void OnContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (e.OriginalSource is ListViewItem container && _list.ItemFromContainer(container) is FileListRow row)
            ShowMenu(row, container, e);
    }

    /// <summary>A row element's menu (a right click on it).</summary>
    internal void ShowMenu(FileListRow row, UIElement target, ContextRequestedEventArgs e)
    {
        e.Handled = true;
        OpenMenu(row, target, e.TryGetPosition(target, out Windows.Foundation.Point point) ? point : null);
    }

    /// <summary>The selected (open) file's row menu, under its row, for Shift+F10 or the Menu key pressed in the diff
    /// that row opened (which took the keyboard). False, showing nothing, without a selected file row or while the list
    /// does not show (a hidden panel, a collapsed card) or is being rebuilt.</summary>
    internal bool ShowSelectedMenu()
    {
        if (IsBuilding || _list.SelectedItem is not FileListRow { File: not null } row || !_list.IsLoaded
            || _list.XamlRoot is null || !IsShownInTree(_list))
            return false;
        _list.ScrollIntoView(row);
        // A row out of view has no container until the next layout: the menu shows at the list then.
        return OpenMenu(row, _list.ContainerFromItem(row) as FrameworkElement ?? _list, null);
    }

    /// <summary><paramref name="element"/> and every parent up the tree are visible.</summary>
    private static bool IsShownInTree(UIElement element)
    {
        for (DependencyObject? node = element; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is UIElement { Visibility: Visibility.Collapsed })
                return false;
        }

        return true;
    }

    /// <summary>Shows <paramref name="row"/>'s menu at <paramref name="at"/> in <paramref name="target"/>, else under
    /// it; false when none showed.</summary>
    private bool OpenMenu(FileListRow row, UIElement target, Windows.Foundation.Point? at)
    {
        // The previous list's row while the new rows are made: its actions would run on files no longer listed.
        if (IsBuilding)
            return false;
        MenuFlyout? menu = RefMenus.Build(actions => Entries(row, actions));
        if (menu is null)
            return false;
        if (at is { } point)
            menu.ShowAt(target, new FlyoutShowOptions { Position = point });
        else
            menu.ShowAt(target as FrameworkElement ?? _list);
        return true;
    }

    private List<MenuFlyoutItemBase> Entries(FileListRow row, TabContextMenu.MenuActions actions)
    {
        var items = new List<MenuFlyoutItemBase>();
        // A commit's file: Copy as Patch and Save as Patch…, after Checkout File from This Commit (or alone: a submodule);
        // then the AI submenu, only where the patch has a change to read (CommitDetailPanel.swift 87-90 at ee39bcc).
        List<MenuFlyoutItemBase> patch = row.File is { Kind: not FileChangeKind.Unchanged } changed
            && PatchCommit?.Invoke() is { } patchCommit && GitOperations.IsObjectID(patchCommit) && MenuHost() is { } patchHost
                ?
                [
                    .. GraphMenus.FilePatch(changed.Path, changed.OriginalPath,
                        new PatchFile.FileSource.Commit(patchCommit), patchHost, actions),
                    .. GraphMenus.AIFile(changed.Path, patchCommit, patchHost, actions),
                ]
                : [];
        if (RowMenu is { } own)
        {
            items.AddRange(own(row, actions));
            items.Add(new MenuFlyoutSeparator());
        }

        // A stash's file: Apply This File, then its history and blame (RepoMenus.stashFile at 52c12c9). Else a tracked
        // file's history and blame: none for an untracked file or a submodule, no blame for a deleted file
        // (RepoMenus.fileTools' callers).
        if (row.File is { } stashed && StashHash?.Invoke() is { } stash && MenuHost() is { } stashHost)
        {
            items.AddRange(GraphMenus.StashFile(stashed, stash, stashHost, actions));
            items.Add(new MenuFlyoutSeparator());
        }
        else if (row.File is { Kind: not FileChangeKind.Untracked, IsSubmodule: false } tracked
            && HistoryRevision is { } revision && MenuHost() is { } host)
        {
            if (tracked.Kind != FileChangeKind.Deleted && CommitHash?.Invoke() is { } commit)
            {
                items.Add(actions.Item("Checkout File from This Commit", () => _ = CheckoutFileAsync(host, tracked, commit),
                    enabled: RepoPath.IsSafe(tracked.Path)));
                items.Add(new MenuFlyoutSeparator());
            }

            items.AddRange(patch);
            items.Add(new MenuFlyoutSeparator());
            patch = [];
            items.AddRange(GraphMenus.FileTools(
                tracked.Path, revision(), blame: tracked.Kind != FileChangeKind.Deleted, host, actions));
            items.Add(new MenuFlyoutSeparator());
        }

        if (patch.Count > 0)
        {
            items.AddRange(patch);
            items.Add(new MenuFlyoutSeparator());
        }

        if (row.File is not null)
        {
            // Windows' separators: the path pastes into Explorer, a terminal or an editor as it is.
            string native = row.Path.Replace('/', System.IO.Path.DirectorySeparatorChar);
            FileChange file = row.File;
            items.Add(actions.Item("Copy File Name", () => CopyRequested?.Invoke(file.Name, "File Name")));
            items.Add(actions.Item("Copy Relative Path", () => CopyRequested?.Invoke(native, "Relative Path")));
            items.Add(actions.Item("Copy Full Path",
                () => CopyRequested?.Invoke(System.IO.Path.Join(Root?.Invoke() ?? "", native), "Full Path"),
                enabled: Root is not null));
        }

        items.Add(actions.Item("Reveal in Explorer", () => RevealRequested?.Invoke(row.Path)));
        return items;
    }

    /// <summary>
    /// Checkout File from This Commit (ported from GraphMenus.swift checkoutFile at 888c259): asks first only when the
    /// file has a local change ("Its staged and unstaged changes are lost."), the status read again off the UI thread
    /// when the one handed out does not list it (<see cref="RepoTabSession.HasLocalChangeNowAsync"/>: an edit not
    /// handed out yet is never overwritten without the question; M6 follow-up), then writes the file as
    /// <paramref name="commit"/> has it to the index and the working tree.
    /// </summary>
    private static async Task CheckoutFileAsync(IRepoMenuHost host, FileChange file, string commit)
    {
        try
        {
            RepoTabSession session = host.Session;
            if (await session.HasLocalChangeNowAsync(
                    file.Path, $"Checkout {file.Name} from {CompareTarget.Short(commit)}")
                && (host.XamlRoot is not { } root
                    || !await ConfirmDialog.AskAsync(root,
                        new DialogText("Replace ").Code(file.Name).Text(" with its version from ")
                            .Code(CompareTarget.Short(commit)).Text("?"),
                        "Its staged and unstaged changes are lost.", "Checkout File")))
            {
                return;
            }

            await session.CheckoutVersionAsync(file.Path, commit);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Checkout File from This Commit (not run)", error);
        }
    }

    /// <summary>The repo layout the list is in, whose session its File History and Blame open in; null outside one.</summary>
    private IRepoMenuHost? MenuHost() => GraphMenus.HostOf(this);

    /// <summary>A size as Finder writes it: "345 bytes", "12 KB", "1.2 MB" (powers of 1000).</summary>
    internal static string FormatSize(long size)
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        if (size < 1000)
            return size.ToString(culture) + (size == 1 ? " byte" : " bytes");
        if (size < 1_000_000)
            return Math.Round(size / 1000.0).ToString(culture) + " KB";
        if (size < 1_000_000_000)
            return (size / 1_000_000.0).ToString("0.#", culture) + " MB";
        return (size / 1_000_000_000.0).ToString("0.##", culture) + " GB";
    }

    /// <summary>A size limit set in MiB (<see cref="Histq.App.Repo.RepoTabSession.FileSizeLimit"/>): its 2,097,152
    /// bytes read "2 MB" (<see cref="FormatSize"/> would read "2.1 MB").</summary>
    internal static string FormatLimit(long bytes) =>
        (bytes / (1024.0 * 1024.0)).ToString("0.#", System.Globalization.CultureInfo.CurrentCulture) + " MB";
}

/// <summary>
/// A file list row's element (FileRow / FolderRow in FileListView.swift): its kind's glyph (a folder's for a folder
/// row), the name and, in the paths mode, its folder dimmed, then the size. Made once per container and given each row
/// it shows (<see cref="Show"/>): texts and brushes are set, nothing is added or removed.
/// </summary>
internal sealed partial class FileRowView : Grid
{
    private const string FolderGlyph = "";
    private const string SubmoduleGlyph = "";

    private static Brush? s_secondary;
    private static Dictionary<FileChangeKind, Brush>? s_tints;
    private static Brush? s_large;
    private static Brush? s_huge;

    private readonly FontIcon _glyph;
    private readonly TextBlock _name;
    private readonly TextBlock _folder;
    private readonly TextBlock _size;
    private readonly StackPanel _names;

    /// <summary>The row's action buttons (made as needed, reused as the container shows other rows) and the ring a busy
    /// action shows in its place.</summary>
    private readonly StackPanel _actions;
    private readonly List<Button> _actionButtons = [];
    private FileListRow? _row;
    private FileListView? _owner;

    /// <summary>The text size the texts were last set for.</summary>
    private TextSize _textSize = TextSize.Regular;

    public FileRowView()
    {
        ColumnSpacing = 6;
        Background = new SolidColorBrush(Colors.Transparent);
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _glyph = new FontIcon { FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        _name = new TextBlock
        {
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        _folder = new TextBlock
        {
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            Foreground = Secondary,
        };
        _names = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        _names.Children.Add(_name);
        _names.Children.Add(_folder);
        Grid.SetColumn(_names, 1);
        _size = new TextBlock
        {
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0),
        };
        Grid.SetColumn(_size, 2);
        _actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        Grid.SetColumn(_actions, 3);
        // The row's own name is the container's: its parts are not read again (the action buttons are, by their names).
        foreach (UIElement part in new UIElement[] { _glyph, _names, _size })
            AutomationProperties.SetAccessibilityView(part, AccessibilityView.Raw);
        Children.Add(_glyph);
        Children.Add(_names);
        Children.Add(_size);
        Children.Add(_actions);
        ContextRequested += (_, e) =>
        {
            if (_row is { } row && _owner is { } owner)
                owner.ShowMenu(row, this, e);
        };
    }

    private static Brush Secondary => s_secondary ??= PaletteResources.Brush("GraphSecondaryTextBrush");

    /// <summary>The texts at the current text size (FileRow at d4ecc67: body text, the size a caption). UI
    /// thread.</summary>
    internal void ApplyTextSize()
    {
        if (_textSize == TextScale.Size)
            return;
        _textSize = TextScale.Size;
        double body = TextScale.Scaled(13);
        _glyph.FontSize = body;
        _name.FontSize = body;
        _folder.FontSize = body;
        _size.FontSize = TextScale.Scaled(11);
    }

    /// <summary>Shows <paramref name="row"/> of <paramref name="owner"/>. UI thread.</summary>
    internal void Show(FileListRow row, FileListView owner)
    {
        _row = row;
        _owner = owner;
        Padding = new Thickness(6 + (row.Depth * 14), 0, 6, 0);
        if (row.File is { } file)
        {
            _glyph.Glyph = file.IsSubmodule ? SubmoduleGlyph : Glyph(file.Kind);
            _glyph.Foreground = Tint(file.Kind);
            ToolTipService.SetToolTip(_glyph, file.KindName);
            _name.ClearValue(TextBlock.ForegroundProperty);
        }
        else
        {
            _glyph.Glyph = FolderGlyph;
            _glyph.Foreground = Secondary;
            ToolTipService.SetToolTip(_glyph, null);
            _name.Foreground = Secondary;
        }

        _name.Text = row.Name;
        _folder.Text = row.Folder;
        _folder.Visibility = row.Folder.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        // The path's tooltip on the name part only: on the whole row it would hide the glyph's.
        ToolTipService.SetToolTip(_names, row.ToolTip);
        if (row.Size is { } size)
        {
            _size.Text = FileListView.FormatSize(size);
            _size.Foreground = row.File is null ? Secondary : SizeBrush(size);
            _size.Visibility = Visibility.Visible;
        }
        else
        {
            _size.Visibility = Visibility.Collapsed;
        }

        ShowActions(owner.RowActions?.Invoke(row) ?? []);
    }

    /// <summary>The row's action buttons, in order; a busy one is a small ring. Buttons are reused, never more made
    /// than the most a row has had.</summary>
    private void ShowActions(IReadOnlyList<FileRowAction> actions)
    {
        _actions.Visibility = actions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        while (_actionButtons.Count < actions.Count)
        {
            var button = new Button
            {
                Width = 20,
                Height = 20,
                Padding = new Thickness(0),
                MinWidth = 0,
                MinHeight = 0,
                CornerRadius = new CornerRadius(10),
                VerticalAlignment = VerticalAlignment.Center,
            };
            TabStrip.StyleButton(button, new SolidColorBrush(Colors.Transparent), PaletteResources.Brush("HoverFillBrush"),
                PaletteResources.Brush("PressedFillBrush"));
            button.Click += (sender, _) =>
            {
                if (sender is Button { Tag: FileRowAction { Busy: false } action })
                    action.Invoke();
            };
            _actionButtons.Add(button);
            _actions.Children.Add(button);
        }

        for (int i = 0; i < _actionButtons.Count; i++)
        {
            Button button = _actionButtons[i];
            if (i >= actions.Count)
            {
                button.Visibility = Visibility.Collapsed;
                button.Tag = null;
                continue;
            }

            FileRowAction action = actions[i];
            button.Tag = action;
            button.Visibility = Visibility.Visible;
            button.IsEnabled = !action.Busy;
            button.Content = action.Busy
                ? new ProgressRing { Width = 12, Height = 12, IsActive = true }
                : new FontIcon { Glyph = action.Glyph, FontSize = 12, Foreground = Secondary };
            AutomationProperties.SetName(button, action.Name);
            ToolTipService.SetToolTip(button, action.Busy ? null : action.Name);
        }
    }

    internal static string Glyph(FileChangeKind kind) => kind switch
    {
        FileChangeKind.Added or FileChangeKind.Untracked => "",
        FileChangeKind.Modified or FileChangeKind.TypeChanged => "",
        FileChangeKind.Deleted => "",
        FileChangeKind.Renamed or FileChangeKind.Copied => "",
        FileChangeKind.Conflicted => "",
        _ => "",
    };

    /// <summary>The file kind's color (the graph lanes', as on the Mac): orange edited, green added, light red removed,
    /// purple conflicted, cyan renamed.</summary>
    internal static Brush Tint(FileChangeKind kind)
    {
        s_tints ??= new Dictionary<FileChangeKind, Brush>
        {
            [FileChangeKind.Added] = Lane(2),
            [FileChangeKind.Untracked] = Lane(2),
            [FileChangeKind.Modified] = Lane(1),
            [FileChangeKind.TypeChanged] = Lane(1),
            [FileChangeKind.Deleted] = Lane(7),
            [FileChangeKind.Conflicted] = Lane(6),
            [FileChangeKind.Renamed] = Lane(4),
            [FileChangeKind.Copied] = Lane(4),
        };
        return s_tints.TryGetValue(kind, out Brush? brush) ? brush : Secondary;
    }

    /// <summary>A heavy file's size: yellow from 1 MB, red from 10 MB.</summary>
    private static Brush SizeBrush(long size) => size switch
    {
        >= 10_000_000 => s_huge ??= Lane(7),
        >= 1_000_000 => s_large ??= Lane(5),
        _ => Secondary,
    };

    private static SolidColorBrush Lane(int index) =>
        new(PaletteResources.Color("Lane" + index.ToString(System.Globalization.CultureInfo.InvariantCulture) + "Color"));
}
