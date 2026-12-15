// The Files changed tab of an open pull request. Ported from PRDetailView.swift at 76522de (PRFileSections 50-101,
// PRFilesTab 6355-6834, PRFileRow 6838, PRFolderRow 6897, HostingKind.filesPagePath 7140) and DiffLineTable.swift at
// 76522de (DiffInlineThread 437, DiffInlineThreads 519, DiffInlineLine 581, DiffInlineComposer 613, DiffNewComments
// 633, DiffTableController.placeThreads 1474 and the new comment handling 1790-1890, DiffThreadDrawing 3125 (summary,
// body text), DiffThreadCellView 3627, DiffCommentButton 4517, DiffComposerCellView 4620). Differences from the Mac:
// - The file list is a virtualized ListView (the Mac's LazyVStack), a folder tree where the layout has one
//   (PrPageLayout.FilesTree, Core's FileTree), each row with its kind's glyph and color and "+a −d"; a folder row takes
//   no click. A file's click selects it at once (page.SelectedFile) and shows its diff card in the same call: the
//   table when its section is built, else the card's spinner (faded in after SpinnerDelay) while it is built off the
//   UI thread (PRFileSections: once per file for the pull request's number, head and base, a running build awaited).
// - The patch shows in the app's diff canvas (DiffTableCanvas, Diff mode, read-only: no hunk buttons). Thread rows and
//   the new comment box are XAML cards over the canvas: the canvas leaves room under their line (SetInsets), the cards
//   sit in a clipped Canvas over it, placed again on each scroll (ViewportChanged), each as tall as its content at the
//   card's width (measured, then followed through SizeChanged). They are siblings of the canvas, so UI Automation sees
//   their buttons and boxes; a wheel over a card scrolls the lines.
// - Thread rows follow the Mac's placement (the root's own line, on its side; an outdated thread stays in the
//   Conversation only), its collapse rule (shared with the Conversation through ThreadExpanded) and, on the host-like
//   layouts, its chrome: avatar (initials until phase 18), author, badges, Pending, Applied, the date, the hidden note
//   with its Show toggle, the "…" menu (Edit, Quote reply, Copy Markdown, the suggestion's item, Hide or Unhide,
//   Delete…), reactions and the reply row (Reply / Add review comment, the pending review's button, Resolve or
//   Unresolve, or "Resolving unavailable"), all through the page model as the Conversation's. PrTimelineSlots' small
//   views are private to that file, so the ones used here are written again (a follow-up may share them).
// - The "+" is a real button over the hovered line's sign column; its press opens the box under the line in the same
//   call (Shift with a box open: a range, where the host takes ranges, checked for one hunk first, then the host's
//   rule, PrNewInline.RangeRefusal); Comment and the pending review's button post through PullRequestPage.PostInline,
//   off the UI thread. Ctrl+Enter posts, Esc cancels (the Mac's ⌘↩ and Esc).
// - Azure DevOps's layout (PrPageLayout.HeaderDelete) has Quote reply and Delete icons on the menu's place, after the
//   pencil, and its one reaction kind is a like button with its count (no chips row), as DiffThreadDrawing.header.
//   Its files come from the session's local diff (RepoTabSession.PullRequestFilesAsync): loading until it lands, its
//   failure line ("The files could not be diffed." or git's or Histq's words) in the part's card otherwise.
// - A suggested change shows as the Mac's plain "Suggested change" with −/+ lines, GitHub's pending note under it, and
//   where the page applies suggestions (GitLab's) its box's Apply suggestion or "Applied" at the end of its title.
// - Not mapped: host-like suggestion boxes with line numbers, real avatars (phase 18), text selection
//   across lines of the table, and the DEBUG probes and UITiming lines. Every thread of the shown file gets its card
//   (the Mac makes views for the rows on screen only), placed again on each scroll: fine for a pull request's usual
//   threads per file.
// Every host string shown (paths, logins, bodies, errors) is sanitized; bodies are plain text, never HTML. UI thread.
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Histq.App.Detail;
using Histq.App.Diff;
using Histq.App.Repo;
using Histq.App.Settings;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Support;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace Histq.App.Hosting;

/// <summary>
/// The Files changed tab of the tab's open pull request (PRFilesTab): <see cref="Show"/> with its detail at every
/// refresh of the view while the tab is selected. The file rows are made again only when the file list changed; the
/// diff's section is kept while the pull request's number, head and base stay; the thread cards and the comment box are
/// updated in place (a reply box keeps its text and caret). UI thread.
/// </summary>
internal sealed class PrFilesTab
{
    /// <summary>The tab's icon (doc.on.doc).</summary>
    internal const string FilesGlyph = "";

    private const string FolderGlyph = "";
    private const string ChevronDownGlyph = "";
    private const string ChevronRightGlyph = "";
    private const string MoreGlyph = "";
    private const string ReactGlyph = "";
    private const string EditGlyph = "";
    private const string PlusGlyph = "";
    private const string QuoteGlyph = "\uE8BD";
    private const string DeleteGlyph = "\uE74D";

    private const double ListWidth = 240;
    private const double TreeWidth = 300;
    private const double FolderIndent = 14;
    private const double RowHeight = 32;

    /// <summary>A card's room around its box over the lines (DiffThreadDrawing margin and inset); the right edge
    /// leaves the canvas's scroll bar free.</summary>
    private static readonly Thickness CardMargin = new(8, 6, 16, 6);

    /// <summary>Lines per wheel notch over a card, as the canvas scrolls.</summary>
    private const double WheelLines = 3;

    private readonly RepoTabSession _session;
    private readonly Action _refresh;
    private readonly Grid _root;
    private readonly PrPartCard _part;
    private readonly Grid _loaded;

    // The files card.
    private readonly TextBlock _filesTitle;
    private readonly TextBlock _filesCount;
    private readonly Border _filesCard;
    private readonly ListView _list;

    // The diff card.
    private readonly FontIcon _fileIcon;
    private readonly TextBlock _fileName;
    private readonly TextBlock _added;
    private readonly TextBlock _removed;
    private readonly StackPanel _counts;
    private readonly DiffTableCanvas _table;
    private readonly Canvas _overlay;
    private readonly ProgressRing _diffSpinner;
    private readonly StackPanel _notice;
    private readonly TextBlock _noticeText;
    private readonly Button _openOnHost;
    private readonly Button _plus;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcher;

    private PullRequestDetail? _detail;
    private IReadOnlyList<PrFile> _files = [];
    private List<FileKey>? _listKey;
    private bool _listIsTree;
    private bool _selecting;
    private bool _released;

    /// <summary>The file whose card shows, and its built section once it shows in the table.</summary>
    private string? _shownFile;
    private DiffSection? _shownSection;

    /// <summary>PRFileSections: the built sections by path for <see cref="_pair"/> (null: no patch), and the builds
    /// running.</summary>
    private readonly Dictionary<string, DiffSection?> _built = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<DiffSection?>> _building = new(StringComparer.Ordinal);
    private string _pair = "";

    /// <summary>The thread cards by thread id, the comment box, and what is placed under which row (in order).</summary>
    private readonly Dictionary<long, ThreadCard> _cards = [];
    private ComposerCard? _composer;
    private readonly List<Card> _placed = [];
    private bool _insetsQueued;

    /// <summary>Why the last range asked for was refused, shown in the open box (DiffInlineComposer.message).</summary>
    private string? _composerMessage;

    /// <summary>The hidden comments whose text the user showed in this tab (the Mac table's own set), by comment
    /// id.</summary>
    private readonly HashSet<long> _revealed = [];

    /// <summary>The line row the "+" sits on (-1: hidden), and whether the pointer is over it.</summary>
    private int _plusRow = -1;
    private bool _overPlus;

    /// <param name="refresh">Shows the page model's state again (a tab switch from "Reply in Conversation").</param>
    /// <param name="codeFontSize">The code font size of the lines (codeFontSize).</param>
    public PrFilesTab(RepoTabSession session, Action refresh, double codeFontSize)
    {
        _session = session;
        _refresh = refresh;
        _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        double spacing = PaletteResources.Double("CardSpacing");

        _part = new PrPartCard(FilesGlyph, new Border());

        // The files card: "Files" and the count over the list (or tree).
        _list = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single,
            IsItemClickEnabled = true,
        };
        AutomationProperties.SetName(_list, "Files");
        _list.ChoosingItemContainer += OnChoosingItemContainer;
        _list.ContainerContentChanging += OnContainerContentChanging;
        _list.ItemClick += (_, e) =>
        {
            if (e.ClickedItem is FileItem { File: { } file })
                Select(file.Id);
        };
        _list.SelectionChanged += (_, _) =>
        {
            if (!_selecting && _list.SelectedItem is FileItem { File: { } file } && file.Id != _shownFile)
                Select(file.Id);
        };
        _filesTitle = PrUi.HeaderTitle("Files");
        _filesCount = new TextBlock { FontSize = 13, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
        var filesHeading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        filesHeading.Children.Add(_filesTitle);
        filesHeading.Children.Add(_filesCount);
        _filesCard = PartCard(FilesGlyph, filesHeading, null, _list, new Thickness(6, 0, 6, 6), out _);

        // The diff card: the file's glyph, name and counts over its lines.
        _fileIcon = new FontIcon { FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        _fileName = PrUi.HeaderTitle("");
        _fileName.TextTrimming = TextTrimming.CharacterEllipsis;
        _added = new TextBlock { FontSize = 12, Foreground = PaletteResources.Brush("DiffAddedSignBrush") };
        _removed = new TextBlock { FontSize = 12, Foreground = PaletteResources.Brush("DiffRemovedSignBrush") };
        _counts = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        _counts.Children.Add(_added);
        _counts.Children.Add(_removed);

        _table = new DiffTableCanvas { CodeFontSize = codeFontSize };
        _table.ViewportChanged += () =>
        {
            Place();
            HidePlus();
        };
        _table.SizeChanged += (_, _) => Resize();
        _table.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnTablePointerMoved), true);
        _table.PointerExited += (_, _) => _dispatcher.TryEnqueue(() =>
        {
            if (!_overPlus)
                HidePlus();
        });
        // The cards' layer: no fill of its own, so the lines between the cards take the pointer.
        _overlay = new Canvas();
        _overlay.SizeChanged += (_, e) =>
            _overlay.Clip = new RectangleGeometry { Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
        _plus = MakePlusButton();
        _overlay.Children.Add(_plus);

        _diffSpinner = new ProgressRing
        {
            Width = 24,
            Height = 24,
            IsActive = false,
            Visibility = Visibility.Collapsed,
            Opacity = 0,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            OpacityTransition = new ScalarTransition { Duration = PaletteResources.TimeSpan("MotionStandardDuration") },
        };
        _noticeText = new TextBlock
        {
            FontSize = 13,
            Opacity = 0.6,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        };
        _openOnHost = PrUi.TextButton("Open on GitHub");
        _openOnHost.HorizontalAlignment = HorizontalAlignment.Left;
        _openOnHost.Click += (_, _) => OpenFilesPage();
        _notice = new StackPanel { Spacing = 10, Padding = new Thickness(12, 0, 12, 12), Visibility = Visibility.Collapsed };
        _notice.Children.Add(_noticeText);
        _notice.Children.Add(_openOnHost);

        var area = new Grid();
        area.Children.Add(_table);
        area.Children.Add(_overlay);
        area.Children.Add(_diffSpinner);
        area.Children.Add(_notice);
        var fileHeading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        fileHeading.Children.Add(_fileName);
        Border diffCard = PartCard(null, fileHeading, _counts, area, new Thickness(0), out Grid diffHeader);
        AutomationProperties.SetAccessibilityView(_fileIcon, AccessibilityView.Raw);
        diffHeader.Children.Add(_fileIcon);

        _loaded = new Grid { ColumnSpacing = spacing, Visibility = Visibility.Collapsed };
        _loaded.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(TreeWidth) });
        _loaded.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _loaded.Children.Add(_filesCard);
        Grid.SetColumn(diffCard, 1);
        _loaded.Children.Add(diffCard);

        _root = new Grid();
        _root.Children.Add(_part.Element);
        _root.Children.Add(_loaded);
    }

    public FrameworkElement Element => _root;

    private PullRequestPage Page => _session.PullDetail;

    private int Number => _detail?.Pull.Number ?? 0;

    /// <summary>Shows <paramref name="detail"/>'s files: the list and the selected file's diff, the part's spinner while
    /// it loads, or why it is not there.</summary>
    public void Show(PullRequestDetail detail)
    {
        if (_released)
            return;
        _detail = detail;
        Loadable<IReadOnlyList<PrFile>> files = detail.Files;
        HostingKind kind = _session.Hosting.Kind;
        string title = PrPageLayout.For(kind).Title(PrTab.Files);
        switch (files.State)
        {
            case LoadableState.Loaded when files.Value is { Count: > 0 } list:
                ShowLoaded(detail, list, kind);
                return;
            case LoadableState.Loaded:
                _part.ShowNotice(title, $"This {kind.PullRequestNoun.ToLowerInvariant()} changes no file.");
                break;
            case LoadableState.Failed:
                _part.ShowNotice(title, DisplayText.Sanitize(files.Message));
                break;
            case LoadableState.Loading:
                _part.ShowLoading(title);
                break;
            default:
                _part.ShowNotice(title, "Not loaded.");
                break;
        }

        _files = [];
        ShowPart(true);
    }

    /// <summary>Another pull request opens: its files are shown anew.</summary>
    public void Reset()
    {
        _listKey = null;
        _list.ItemsSource = null;
        _files = [];
        _shownFile = null;
        _shownSection = null;
        _composerMessage = null;
        _revealed.Clear();
        ClearCards();
        _table.Show(null, DiffMode.Diff, wraps: false);
        PrUi.SetSpinner(_diffSpinner, false);
    }

    /// <summary>The view is dropped: the canvas lets its Win2D resources go.</summary>
    public void Release()
    {
        Reset();
        _released = true;
        _built.Clear();
        _building.Clear();
        _part.Release();
        _table.Release();
    }

    private void ShowPart(bool part)
    {
        _part.Element.Visibility = part ? Visibility.Visible : Visibility.Collapsed;
        _loaded.Visibility = part ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowLoaded(PullRequestDetail detail, IReadOnlyList<PrFile> files, HostingKind kind)
    {
        // Another pull request, head or base: the sections start over (a host may not say a head or base).
        string pair = $"{detail.Pull.Number} {detail.Pull.Head.Sha} {detail.Pull.Base.Sha}";
        if (!string.Equals(pair, _pair, StringComparison.Ordinal))
        {
            _pair = pair;
            _built.Clear();
            _building.Clear();
            _shownSection = null;
        }

        _files = files;
        bool tree = PrPageLayout.For(kind).FilesTree;
        var key = files.Select(file => new FileKey(
            file.File.Filename, file.File.Status, file.File.Additions, file.File.Deletions,
            file.File.PreviousFilename)).ToList();
        if (_listKey is null || tree != _listIsTree || !key.SequenceEqual(_listKey))
        {
            _listKey = key;
            _listIsTree = tree;
            _loaded.ColumnDefinitions[0].Width = new GridLength(tree ? TreeWidth : ListWidth);
            _filesCount.Text = files.Count.ToString(CultureInfo.InvariantCulture);
            AutomationProperties.SetName(_filesCard, $"Files, {_filesCount.Text}");
            _list.ItemsSource = Items(files, tree);
        }

        ShowPart(false);
        PrFile file = SelectedFile() ?? files[0];
        MarkSelected(file.Id);
        ShowFile(file);
    }

    /// <summary>The page's selected file in the list shown, else none (the first shows).</summary>
    private PrFile? SelectedFile()
    {
        string? selected = Page.SelectedFile;
        return selected is null ? null : _files.FirstOrDefault(file => file.Id == selected);
    }

    /// <summary>A file row's click: it is selected and its card shows at once (its table, or the spinner while its
    /// section is built).</summary>
    private void Select(string id)
    {
        if (_released || _files.FirstOrDefault(file => file.Id == id) is not { } file)
            return;
        Page.SelectedFile = id;
        MarkSelected(id);
        ShowFile(file);
    }

    private void MarkSelected(string id)
    {
        if (_list.ItemsSource is not List<FileItem> items)
            return;
        FileItem? item = items.FirstOrDefault(row => row.File?.Id == id);
        if (item is null || ReferenceEquals(_list.SelectedItem, item))
            return;
        _selecting = true;
        try
        {
            _list.SelectedItem = item;
        }
        finally
        {
            _selecting = false;
        }
    }

    /// <summary>The file's card: its header, then its table once its section is built (a notice for a file without a
    /// patch or line changes), the spinner until then.</summary>
    private void ShowFile(PrFile file)
    {
        bool another = !string.Equals(_shownFile, file.Id, StringComparison.Ordinal);
        _shownFile = file.Id;
        if (another)
        {
            _composerMessage = null;
            HidePlus();
        }

        _fileIcon.Glyph = FileRowView.Glyph(file.Change.Kind);
        _fileIcon.Foreground = FileRowView.Tint(file.Change.Kind);
        string name = DisplayText.Sanitize(file.Change.Name);
        _fileName.Text = name;
        string path = DisplayText.Sanitize(file.File.Filename);
        ToolTipService.SetToolTip(_fileName, file.File.PreviousFilename is { } previous
            ? $"{DisplayText.Sanitize(previous)} → {path}"
            : path);
        _added.Text = "+" + file.File.Additions.ToString(CultureInfo.InvariantCulture);
        _removed.Text = "−" + file.File.Deletions.ToString(CultureInfo.InvariantCulture);
        AutomationProperties.SetName(_counts,
            $"{file.File.Additions.ToString(CultureInfo.InvariantCulture)} added, {file.File.Deletions.ToString(CultureInfo.InvariantCulture)} removed");

        HostingKind kind = _session.Hosting.Kind;
        string host = HostingStore.KindName(kind);
        if (file.File.Patch is null)
        {
            ShowNotice($"{host} shows no patch for this file (a binary file, or a diff too large for the API).", host);
            return;
        }

        if (!_built.TryGetValue(file.Id, out DiffSection? section))
        {
            // Not built yet: the card's spinner (faded in after a while), the section built off the UI thread.
            ShowTable(null);
            _notice.Visibility = Visibility.Collapsed;
            PrUi.SetSpinner(_diffSpinner, true);
            _ = BuildAsync(file, _pair);
            return;
        }

        PrUi.SetSpinner(_diffSpinner, false);
        if (section is null || section.TableRows(DiffMode.Diff).Count == 0)
        {
            ShowNotice(section is null
                ? $"{host} shows no patch for this file (a binary file, or a diff too large for the API)."
                : "No line changes.", host);
            return;
        }

        _notice.Visibility = Visibility.Collapsed;
        ShowTable(section);
        SyncThreads();
    }

    private void ShowNotice(string text, string host)
    {
        PrUi.SetSpinner(_diffSpinner, false);
        ShowTable(null);
        _noticeText.Text = text;
        PrUi.SetTitle(_openOnHost, $"Open on {host}");
        _notice.Visibility = Visibility.Visible;
    }

    /// <summary>The table shows <paramref name="section"/> (null: none, hidden); a new section drops the cards.</summary>
    private void ShowTable(DiffSection? section)
    {
        _table.Visibility = section is null ? Visibility.Collapsed : Visibility.Visible;
        _overlay.Visibility = _table.Visibility;
        if (ReferenceEquals(section, _shownSection))
            return;
        _shownSection = section;
        ClearCards();
        _table.Show(section, DiffMode.Diff, wraps: false);
    }

    /// <summary>Builds <paramref name="file"/>'s section for <paramref name="pair"/> once (a build already running is
    /// awaited), then shows it if the file still shows for that pair.</summary>
    private async Task BuildAsync(PrFile file, string pair)
    {
        string id = file.Id;
        if (!_building.TryGetValue(id, out Task<DiffSection?>? task))
        {
            HostedPullRequestFile source = file.File;
            task = Task.Run(() => Section(source));
            _building[id] = task;
        }

        DiffSection? section;
        try
        {
            section = await task;
        }
        catch (Exception error)
        {
            CrashLog.Recovered("PrFilesTab.BuildAsync", error);
            section = null;
        }

        if (_released || !string.Equals(pair, _pair, StringComparison.Ordinal))
            return;
        _building.Remove(id);
        _built.TryAdd(id, section);
        if (string.Equals(_shownFile, id, StringComparison.Ordinal)
            && _files.FirstOrDefault(shown => shown.Id == id) is { } current)
        {
            ShowFile(current);
        }
    }

    /// <summary>A file's patch as a read-only section (PRFileSections.section(of:)); null without a patch. Off the UI
    /// thread.</summary>
    private static DiffSection? Section(HostedPullRequestFile file) =>
        file.Diff is { } diff
            ? DiffSection.Make(DiffSide.Commit, diff, null, LanguageTable.LanguageForPath(file.Filename))
            : null;

    /// <summary>"Open on &lt;host&gt;": the pull request's changed files on the host, from the client's own URL.</summary>
    private void OpenFilesPage()
    {
        HostingStore store = _session.Hosting;
        if (store.WebUrl(new HostedWebTarget.PullRequest(Number)) is not { } page)
            return;
        string path = store.Kind switch
        {
            HostingKind.GitHub => "/files",
            HostingKind.GitLab => "/diffs",
            HostingKind.AzureDevOps => "?_a=files",
            _ => "/diff",
        };
        BrowserLaunch.Open(page.AbsoluteUri.TrimEnd('/') + path);
    }

    // The file list.

    /// <summary>The rows: the files in the host's order, or as a folder tree (each folder once, then its files under
    /// it, FileTree's order).</summary>
    private static List<FileItem> Items(IReadOnlyList<PrFile> files, bool tree)
    {
        if (!tree)
            return [.. files.Select(file => new FileItem(file, file.Change.Name, file.Change.Folder, 0))];
        var byPath = new Dictionary<string, PrFile>(StringComparer.Ordinal);
        foreach (PrFile file in files)
            byPath.TryAdd(file.Change.Path, file);
        var items = new List<FileItem>();
        foreach (FileTree.Row row in FileTree.Rows([.. files.Select(file => file.Change)]))
        {
            if (row.IsFolder)
                items.Add(new FileItem(null, row.Name, "", row.Depth));
            else if (byPath.TryGetValue(row.Path, out PrFile? file))
                items.Add(new FileItem(file, row.Name, "", row.Depth));
        }

        return items;
    }

    private void OnChoosingItemContainer(ListViewBase sender, ChoosingItemContainerEventArgs args)
    {
        if ((args.ItemContainer as ListViewItem)?.Tag is not FileRow)
            args.ItemContainer = new FileRow().Container;
        args.IsContainerPrepared = true;
    }

    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.ItemContainer is not ListViewItem { Tag: FileRow row } || args.Item is not FileItem item)
            return;
        row.Show(item, _listIsTree);
        args.Handled = true;
    }

    // Thread rows and the comment box.

    /// <summary>
    /// The shown file's threads and the open comment box, placed under their lines as the Mac's placeThreads does (each
    /// thread under the row of its root's line on its side, several on one line in their order, then the box under
    /// its last line); a thread whose line is not in the rows (outdated) gets none. Cards update in place; the canvas
    /// leaves room for them.
    /// </summary>
    private void SyncThreads()
    {
        if (_released || _detail is not { } detail || _shownSection is not { } section
            || _files.FirstOrDefault(file => file.Id == _shownFile) is not { } file)
        {
            ClearCards();
            return;
        }

        IReadOnlyList<DiffTableRow> rows = section.TableRows(DiffMode.Diff);
        PullRequestPage page = Page;
        var oldSide = new Dictionary<int, List<HostedReviewThread>>();
        var newSide = new Dictionary<int, List<HostedReviewThread>>();
        foreach (HostedReviewThread thread in file.Threads)
        {
            // The root's own line: the thread's falls back to the line it was written on, of an older diff.
            if (thread.Comments.FirstOrDefault()?.Line is not { } line)
                continue;
            Dictionary<int, List<HostedReviewThread>> side = thread.Side != "LEFT" ? newSide : oldSide;
            if (!side.TryGetValue(line, out List<HostedReviewThread>? list))
                side[line] = list = [];
            list.Add(thread);
        }

        PrInlineComposer? composer = page.InlineComposer is { } open && open.Path == file.Id && AllowsComments ? open : null;
        if (page.InlineComposer is null)
            _composerMessage = null;
        var placed = new List<(int Row, HostedReviewThread? Thread)>();
        bool composerPlaced = false;
        for (int r = 0; r < rows.Count; r++)
        {
            if (rows[r].Single is not { IsLine: true } row)
                continue;
            if (row.Kind != DiffRowKind.Added && row.OldLine is { } old && oldSide.Remove(old, out List<HostedReviewThread>? olds))
                placed.AddRange(olds.Select(thread => (r, (HostedReviewThread?)thread)));
            if (row.Kind != DiffRowKind.Removed && row.NewLine is { } @new && newSide.Remove(@new, out List<HostedReviewThread>? news))
                placed.AddRange(news.Select(thread => (r, (HostedReviewThread?)thread)));
            if (composer is not null && !composerPlaced && LineOf(row) == composer.End)
            {
                composerPlaced = true;
                placed.Add((r, null));
            }
        }

        var context = Context(detail, section, file);
        var kept = new HashSet<long>();
        _placed.Clear();
        foreach ((int row, HostedReviewThread? thread) in placed)
        {
            Card card;
            if (thread is null)
            {
                _composer ??= AddCard(new ComposerCard(this));
                _composer.Update(composer!, _composerMessage, context);
                card = _composer;
            }
            else
            {
                kept.Add(thread.Id);
#if HISTQ_QA
                if (PrPlaceholderID.IsOptimistic(thread.Id))
                    QaOptimisticCardShown = true;
#endif
                if (!_cards.TryGetValue(thread.Id, out ThreadCard? threadCard))
                    _cards[thread.Id] = threadCard = AddCard(new ThreadCard(this, thread.Id));
                threadCard.Update(thread, context);
                card = threadCard;
            }

            card.Row = row;
            card.Measure(_table.ViewportWidth);
            _placed.Add(card);
        }

        foreach (long id in _cards.Keys.Where(id => !kept.Contains(id)).ToList())
        {
            RemoveCard(_cards[id]);
            _cards.Remove(id);
        }

        if (!composerPlaced && _composer is not null)
        {
            RemoveCard(_composer);
            _composer = null;
        }

        ApplyInsets();
    }

    /// <summary>What the cards read once per sync: the client, the options and the page's state.</summary>
    private CardContext Context(PullRequestDetail detail, DiffSection section, PrFile file)
    {
        PullRequestPage page = Page;
        IHostingProvider? client = _session.Hosting.Api?.Client;
        PrPageLayout layout = detail.Layout;
        bool hostLike = layout != PrPageLayout.Default && client is not null;
        PrGeneralOptions? options = hostLike ? PrGeneralOptions.For(client!, new Dictionary<long, bool>()) : null;
        return new CardContext(
            detail, section, file, client, layout, hostLike, options, page.Running is not null, page.ThreadExpanded,
            options is null ? ImmutableHashSet<string>.Empty : page.EditingComments,
            new PrPageDates(detail.Now, page.DateFormat),
            hostLike && client!.Capabilities.HasFlag(HostingCapabilities.HideComments));
    }

    private T AddCard<T>(T card)
        where T : Card
    {
        card.Host.Width = Math.Max(0, _table.ViewportWidth);
        _overlay.Children.Insert(Math.Max(0, _overlay.Children.Count - 1), card.Host);
        card.Host.SizeChanged += (_, e) =>
        {
            if (Math.Abs(e.NewSize.Height - card.Height) <= 0.5)
                return;
            card.Height = e.NewSize.Height;
            QueueInsets();
        };
        return card;
    }

    private void RemoveCard(Card card)
    {
        card.Leave();
        _overlay.Children.Remove(card.Host);
    }

    private void ClearCards()
    {
        foreach (ThreadCard card in _cards.Values)
            RemoveCard(card);
        _cards.Clear();
        if (_composer is not null)
            RemoveCard(_composer);
        _composer = null;
        _placed.Clear();
        _table.SetInsets(null);
    }

    /// <summary>A card's height changed (a box grew, a thread folded): the canvas's room follows after this layout
    /// pass.</summary>
    private void QueueInsets()
    {
        if (_insetsQueued)
            return;
        _insetsQueued = true;
        _dispatcher.TryEnqueue(() =>
        {
            _insetsQueued = false;
            if (!_released)
                ApplyInsets();
        });
    }

    /// <summary>The canvas leaves each placed card's height under its row, and the cards go there.</summary>
    private void ApplyInsets()
    {
        var insets = new Dictionary<int, double>();
        foreach (Card card in _placed)
            insets[card.Row] = insets.GetValueOrDefault(card.Row) + card.Height;
        _table.SetInsets(insets);
        Place();
    }

    /// <summary>Each card at its row's inset, under the cards before it on that row (a scroll moves them all).</summary>
    private void Place()
    {
        int row = -1;
        double y = 0;
        foreach (Card card in _placed)
        {
            if (card.Row != row)
            {
                row = card.Row;
                y = _table.InsetTopOfRow(row);
            }

            Canvas.SetLeft(card.Host, 0);
            Canvas.SetTop(card.Host, y);
            y += card.Height;
        }
    }

    /// <summary>The lines got wider or narrower: the cards take the new width, then their new heights.</summary>
    private void Resize()
    {
        double width = Math.Max(0, _table.ViewportWidth);
        foreach (Card card in _placed)
        {
            card.Host.Width = width;
            card.Measure(width);
        }

        if (_placed.Count > 0)
            ApplyInsets();
    }

    /// <summary>A wheel over a card scrolls the lines (a box that scrolls itself takes its own).</summary>
    private void OnCardWheel(object sender, PointerRoutedEventArgs e)
    {
        PointerPointProperties properties = e.GetCurrentPoint(_table).Properties;
        if (properties.IsHorizontalMouseWheel)
            return;
        _table.ScrollByPixels(-properties.MouseWheelDelta / 120.0 * WheelLines * _table.LineHeight);
        e.Handled = true;
    }

    // New comments.

    /// <summary>Where the host takes new inline comments (none without NewInlineComments).</summary>
    private bool AllowsComments =>
        _session.Hosting.Api?.Client is { } client && client.Capabilities.HasFlag(HostingCapabilities.NewInlineComments);

    private Button MakePlusButton()
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = PlusGlyph, FontSize = 9, Foreground = new SolidColorBrush(PaletteResources.Color("OnAccentColor")) },
            Width = 16,
            Height = 16,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(0),
            Background = PaletteResources.Brush("BrandAccentBrush"),
            // Acts on the press, as the line's own click would: the box shows in this event.
            ClickMode = ClickMode.Press,
            Visibility = Visibility.Collapsed,
        };
        button.Resources["ButtonBackground"] = PaletteResources.Brush("BrandAccentBrush");
        button.Resources["ButtonBackgroundPointerOver"] = PaletteResources.Brush("BrandAccentBrush");
        button.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(PrUi.WithAlpha(PaletteResources.Color("BrandAccentColor"), 0.7));
        Canvas.SetZIndex(button, 1);
        ToolTipService.SetToolTip(button, "Comment on this line (Shift+click another line for a range)");
        AutomationProperties.SetName(button, "Comment on this line");
        button.PointerEntered += (_, _) => _overPlus = true;
        button.PointerExited += (_, _) =>
        {
            _overPlus = false;
            HidePlus();
        };
        button.Click += (_, _) =>
        {
            if (_plusRow >= 0)
                CommentPressed(_plusRow, IsDown(VirtualKey.Shift));
        };
        return button;
    }

    /// <summary>The pointer moved over the lines: the "+" goes to the line under it, or hides.</summary>
    private void OnTablePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        // Not while a press selects lines (a drag), nor where the host takes no new comments.
        if (!AllowsComments || _shownSection is null || e.Pointer.IsInContact)
        {
            HidePlus();
            return;
        }

        Point position = e.GetCurrentPoint(_table).Position;
        int row = _table.LineRowAt(position.Y);
        double signX = _table.SignColumnX;
        if (row < 0 || double.IsNaN(signX))
        {
            HidePlus();
            return;
        }

        double side = Math.Clamp(_table.LineHeight - 2, 12, 18);
        _plus.Width = side;
        _plus.Height = side;
        _plus.CornerRadius = new CornerRadius(side / 2);
        Canvas.SetLeft(_plus, Math.Max(0, signX - 7));
        Canvas.SetTop(_plus, _table.TopOfRow(row) + (Math.Min(_table.HeightOfRow(row), _table.LineHeight) - side) / 2);
        _plusRow = row;
        _plus.Visibility = Visibility.Visible;
    }

    private void HidePlus()
    {
        // Collapsed under the pointer (its own press), the button may never see the pointer leave.
        _overPlus = false;
        _plusRow = -1;
        _plus.Visibility = Visibility.Collapsed;
    }

#if HISTQ_QA
    /// <summary>QA (<c>-HistqPrRun</c>): the shown file's diff table is built and shown (a "+" press can open the
    /// box).</summary>
    internal bool QaLinesShown => !_released && _shownSection is not null && _table.Visibility == Visibility.Visible;

    /// <summary>QA: latched once a thread card with an optimistic id (a new inline comment before the host answered)
    /// was placed under its line; the probe resets it before its post.</summary>
    internal bool QaOptimisticCardShown { get; set; }

    /// <summary>QA: a "+" press (<see cref="CommentPressed"/>, no Shift) on the shown table's first row with a line;
    /// whether the comment box's card shows when the press returns. False when no table or line shows.</summary>
    internal bool QaCommentOnFirstLine()
    {
        if (_shownSection is not { } section)
            return false;
        IReadOnlyList<DiffTableRow> rows = section.TableRows(DiffMode.Diff);
        for (int row = 0; row < rows.Count; row++)
        {
            if (LineAt(rows, row) is null)
                continue;
            CommentPressed(row, shift: false);
            return _composer is not null && Page.InlineComposer is not null;
        }

        return false;
    }

    /// <summary>QA (task 16.3): <paramref name="filename"/>'s row clicked, as <see cref="Select"/> runs it; whether its
    /// card is the shown one. False when the list does not hold it.</summary>
    internal bool QaSelectFile(string filename)
    {
        if (_files.FirstOrDefault(file => string.Equals(file.File.Filename, filename, StringComparison.Ordinal)) is not { } file)
            return false;
        Select(file.Id);
        return string.Equals(_shownFile, file.Id, StringComparison.Ordinal);
    }

    /// <summary>QA: the thread cards placed under the shown file's lines.</summary>
    internal int QaThreadCardsPlaced => _placed.Count(card => card is ThreadCard);

    /// <summary>QA (task 17.3): the latest Apply suggestion button built for each host suggestion id, with what its
    /// click runs; dropped once its box shows "Applied".</summary>
    private readonly Dictionary<long, (Button Button, Func<Task> Press)> _qaApply = [];

    /// <summary>QA: the host suggestion ids whose box was built showing "Applied" (latched; the probe clears it before
    /// its press).</summary>
    internal HashSet<long> QaAppliedShown { get; } = [];

    /// <summary>QA: suggestion <paramref name="id"/>'s Apply suggestion button shows, enabled, in a placed card.</summary>
    internal bool QaApplyShown(long id) =>
        !_released && _qaApply.TryGetValue(id, out var entry) && entry.Button.IsEnabled && entry.Button.XamlRoot is not null;

    /// <summary>QA (task 17.3): each comment's "…" menu as its click builds it, by the comment's target key (the latest
    /// card's).</summary>
    private readonly Dictionary<string, Func<MenuFlyout>> _qaMenus = new(StringComparer.Ordinal);

    /// <summary>QA: the titles of the items the "…" click of the comment with target key <paramref name="key"/> would
    /// show (a submenu by its own title); null when no card built that menu button.</summary>
    internal IReadOnlyList<string>? QaMenuItems(string key) =>
        !_released && _qaMenus.TryGetValue(key, out Func<MenuFlyout>? build)
            ? [.. build().Items.Select(item => item switch
            {
                MenuFlyoutSubItem sub => sub.Text,
                MenuFlyoutItem entry => entry.Text,
                _ => "",
            })]
            : null;

    /// <summary>QA: suggestion <paramref name="id"/>'s Apply suggestion pressed, as its Click runs it: the action's
    /// task (it ends once the write and its reload are in); null when the button does not show
    /// (<see cref="QaApplyShown"/>).</summary>
    internal Task? QaApplySuggestion(long id) => QaApplyShown(id) ? _qaApply[id].Press() : null;

#endif
    /// <summary>
    /// A "+" press on <paramref name="row"/>: the box opens under it (a box open elsewhere in the file moves there, its
    /// text kept); with Shift and an open box, the lines from the box's first line to this one make a range, unless
    /// they cross a hunk or the host refuses it (the box stays, saying why). Shown in this call; the page keeps it.
    /// </summary>
    private void CommentPressed(int row, bool shift)
    {
        if (!AllowsComments || _shownSection is not { } section || _shownFile is not { } path
            || _session.Hosting.Api?.Client is not { } client)
        {
            return;
        }

        IReadOnlyList<DiffTableRow> rows = section.TableRows(DiffMode.Diff);
        if (LineAt(rows, row) is not { } line)
            return;
        PullRequestPage page = Page;
        var composer = new PrInlineComposer(path, line);
        string? message = null;
        PrInlineComposer? open = page.InlineComposer is { } current && current.Path == path ? current : null;
        if (shift && open is not null && client.Capabilities.HasFlag(HostingCapabilities.MultiLineInlineComments)
            && RowOf(rows, open.Start ?? open.End) is { } anchor && anchor != row)
        {
            int first = Math.Min(anchor, row);
            int last = Math.Max(anchor, row);
            if (LineAt(rows, first) is { } start && LineAt(rows, last) is { } end)
            {
                bool crosses = false;
                for (int r = first; r <= last && !crosses; r++)
                    crosses = rows[r].HunkHeader is not null;
                if (crosses)
                {
                    composer = open;
                    message = "A range stays in one hunk.";
                }
                else if (PrNewInline.RangeRefusal(client.Kind, start, end) is { } refusal)
                {
                    composer = open;
                    message = refusal;
                }
                else
                {
                    composer = new PrInlineComposer(path, end, start);
                }
            }
        }

        HidePlus();
        _composerMessage = message;
        if (composer != page.InlineComposer)
            page.OpenInline(composer);
        SyncThreads();
        if (_composer is { } box)
        {
            Reveal(box);
            box.Focus();
        }
    }

    /// <summary>Scrolls as little as it takes to show <paramref name="card"/> whole (its top when taller than the
    /// lines), as the Mac scrolls the box's row into view before focusing it.</summary>
    private void Reveal(Card card)
    {
        if (!_placed.Contains(card))
            return;
        double top = Canvas.GetTop(card.Host);
        double bottom = top + card.Height;
        double height = _table.ViewportHeight;
        if (top < 0)
            _table.ScrollByPixels(top);
        else if (bottom > height && height > 0)
            _table.ScrollByPixels(Math.Min(top, bottom - height));
    }

    /// <summary>A diff row's line as a new comment reads it; null for a hunk header.</summary>
    private static PrInlineLine? LineOf(DiffRow row) => row.Kind switch
    {
        DiffRowKind.Added => new PrInlineLine(HostedLineKind.Added, row.OldLine, row.NewLine),
        DiffRowKind.Removed => new PrInlineLine(HostedLineKind.Removed, row.OldLine, row.NewLine),
        DiffRowKind.Context => new PrInlineLine(HostedLineKind.Context, row.OldLine, row.NewLine),
        _ => null,
    };

    private static PrInlineLine? LineAt(IReadOnlyList<DiffTableRow> rows, int row) =>
        row >= 0 && row < rows.Count && rows[row].Single is { } single ? LineOf(single) : null;

    private static int? RowOf(IReadOnlyList<DiffTableRow> rows, PrInlineLine line)
    {
        for (int r = 0; r < rows.Count; r++)
        {
            if (rows[r].Single is { } single && LineOf(single) == line)
                return r;
        }

        return null;
    }

    /// <summary>"Comment on line 6", "Comment on lines 4–6"; a range from a removed line to a new one marks each side
    /// ("Comment on lines −3–+5").</summary>
    private static string ComposerTitle(PrInlineComposer composer)
    {
        static string Number(PrInlineLine line) =>
            (line.Kind == HostedLineKind.Removed ? line.OldLine : line.NewLine)?.ToString(CultureInfo.InvariantCulture) ?? "?";
        if (composer.Start is not { } start)
            return $"Comment on line {Number(composer.End)}";
        bool mixed = (start.Kind == HostedLineKind.Removed) != (composer.End.Kind == HostedLineKind.Removed);
        string Label(PrInlineLine line) => (mixed ? (line.Kind == HostedLineKind.Removed ? "−" : "+") : "") + Number(line);
        return $"Comment on lines {Label(start)}–{Label(composer.End)}";
    }

    /// <summary>The text of the box's new-side lines (added or unchanged; removed ones in between skipped), what
    /// "Suggest a change" puts in its block; null when its first or last line is a removed one.</summary>
    private static List<string>? SuggestionLines(IReadOnlyList<DiffTableRow> rows, PrInlineComposer composer)
    {
        if (composer.End.Kind == HostedLineKind.Removed || composer.Start?.Kind == HostedLineKind.Removed
            || RowOf(rows, composer.End) is not { } last)
        {
            return null;
        }

        int first = composer.Start is { } start ? RowOf(rows, start) ?? last : last;
        if (first > last)
            return null;
        var lines = new List<string>();
        for (int r = first; r <= last; r++)
        {
            if (rows[r].Single is { Kind: DiffRowKind.Added or DiffRowKind.Context } line)
                lines.Add(line.Text);
        }

        return lines.Count == 0 ? null : lines;
    }

    /// <summary>The host's suggestion block replacing <paramref name="lines"/>: GitHub's <c>```suggestion</c>, GitLab's
    /// <c>```suggestion:-N+0</c>; the fence longer than any backtick run at the start of a line.</summary>
    private static string SuggestionBlock(IReadOnlyList<string> lines, HostingKind kind)
    {
        int run = lines.Select(line => line.TrimStart(' ').TakeWhile(c => c == '`').Count()).DefaultIfEmpty(0).Max();
        string fence = new('`', Math.Max(3, run + 1));
        string info = kind == HostingKind.GitLab
            ? $"suggestion:-{Math.Max(0, lines.Count - 1).ToString(CultureInfo.InvariantCulture)}+0"
            : "suggestion";
        return fence + info + "\n" + string.Join("\n", lines) + "\n" + fence;
    }

    // Shared pieces.

    private void Perform(PullRequestAction action) => _ = Page.Perform(action, Number, _session.PageHost);

    private void Perform(PrGeneralAction action) => _ = Page.Perform(action, Number, _session.PageHost);

    /// <summary>Delete's confirmation (PRCommentMenu.deleteConfirmation), then the delete (shown gone at once).</summary>
    private async void ConfirmDelete(PrCommentTarget target, XamlRoot? root)
    {
        try
        {
            if (root is null)
                return;
            string host = HostingStore.KindName(_session.Hosting.Kind);
            bool confirmed = await ConfirmDialog.AskAsync(root, "Delete this comment?",
                $"The comment is deleted on {host} for everyone. This cannot be undone.", "Delete Comment");
            if (confirmed && !_released)
                Perform(new PrGeneralAction.Delete(target));
        }
        catch (Exception error)
        {
            CrashLog.Recovered("PrFilesTab.ConfirmDelete", error);
        }
    }

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    /// <summary>A host body as plain text: each line sanitized (its line breaks kept), at most 400 lines.</summary>
    private static string PlainText(string text)
    {
        string[] lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        IEnumerable<string> shown = lines.Take(400).Select(line => DisplayText.Sanitize(line, 4000));
        return string.Join("\n", lines.Length > 400 ? shown.Append("…") : shown);
    }

    /// <summary>A card on the panel with a header (its icon, <paramref name="heading"/>, <paramref name="accessory"/>)
    /// over <paramref name="content"/>, which fills the card's height.</summary>
    private static Border PartCard(
        string? glyph, FrameworkElement heading, FrameworkElement? accessory, FrameworkElement content, Thickness padding,
        out Grid header)
    {
        header = new Grid
        {
            ColumnSpacing = 6,
            Padding = new Thickness(12, 0, 12, 0),
            MinHeight = PaletteResources.Double("CardHeaderHeight"),
        };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (glyph is not null)
        {
            var icon = new FontIcon { Glyph = glyph, FontSize = 13, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
            header.Children.Add(icon);
        }

        heading.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        Grid.SetColumn(heading, 1);
        header.Children.Add(heading);
        if (accessory is not null)
        {
            accessory.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(accessory, 2);
            header.Children.Add(accessory);
        }

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(header);
        var body = new Border { Child = content, Padding = padding };
        Grid.SetRow(body, 1);
        grid.Children.Add(body);
        return PrUi.Card(grid, new Thickness(0));
    }

    /// <summary>A button with no chrome but a hover and pressed fill.</summary>
    private static Button PlainButton(UIElement content, Brush? fill = null)
    {
        var button = new Button
        {
            Content = content,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            BorderThickness = new Thickness(0),
        };
        Brush clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Brush rest = fill ?? clear;
        ResourceDictionary resources = button.Resources;
        resources["ButtonBackground"] = rest;
        resources["ButtonBackgroundPointerOver"] = fill ?? PaletteResources.Brush("HoverFillBrush");
        resources["ButtonBackgroundPressed"] = PaletteResources.Brush("PressedFillBrush");
        resources["ButtonBackgroundDisabled"] = rest;
        resources["ButtonBorderBrush"] = clear;
        resources["ButtonBorderBrushPointerOver"] = clear;
        resources["ButtonBorderBrushPressed"] = clear;
        resources["ButtonBorderBrushDisabled"] = clear;
        button.Background = rest;
        return button;
    }

    /// <summary>A glyph with a hover circle (the menu's, the pencil's, the smiley's), dimmed while
    /// <paramref name="busy"/>.</summary>
    private static Button GlyphButton(string glyph, string tooltip, string name, bool busy, double size = 12)
    {
        Button button = PlainButton(new FontIcon { Glyph = glyph, FontSize = size, Opacity = 0.6 });
        button.Width = 20;
        button.Height = 20;
        button.CornerRadius = new CornerRadius(10);
        button.Opacity = busy ? 0.45 : 1;
        button.VerticalAlignment = VerticalAlignment.Center;
        ToolTipService.SetToolTip(button, tooltip);
        AutomationProperties.SetName(button, name);
        return button;
    }

    /// <summary>A small capsule label (Pending, Applied, a badge, Resolved).</summary>
    private static Border Capsule(string text, Brush foreground, Brush? edge = null)
    {
        var capsule = new Border
        {
            Padding = new Thickness(6, 0, 6, 0),
            Height = 16,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(edge is null ? 0 : 1),
            BorderBrush = edge,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = foreground,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        return capsule;
    }

    /// <summary>A reply, edit or comment box (PRReplyEditor): Return a new line, 1 to <paramref name="maxLines"/>
    /// lines, then it scrolls.</summary>
    private static TextBox Box(string placeholder, string name, int maxLines, double minHeight = 32)
    {
        var box = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            PlaceholderText = placeholder,
            MinHeight = minHeight,
            MaxHeight = Math.Max(minHeight, 14 + (maxLines * 19)),
            FontSize = 12,
        };
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(box, name);
        return box;
    }

    private static MenuFlyoutItem Item(string text, Action action)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += (_, _) => action();
        return item;
    }

    private static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);

    private static Brush? s_conflictTone;

    /// <summary>The Pending capsule's tone (Palette.conflictTone).</summary>
    private static Brush ConflictTone => s_conflictTone ??= new SolidColorBrush(PaletteResources.Color("ConflictToneColor"));

    // Types.

    /// <summary>A file of the list as compared between loads (the threads joined to it are not part of it).</summary>
    private sealed record FileKey(string Path, string Status, int Additions, int Deletions, string? Previous);

    /// <summary>A row of the list: a file (with its name and, in the flat list, its folder) or a folder of the tree.</summary>
    private sealed record FileItem(PrFile? File, string Name, string Folder, int Depth);

    /// <summary>What a card is shown with (read once per sync).</summary>
    private sealed record CardContext(
        PullRequestDetail Detail, DiffSection Section, PrFile File, IHostingProvider? Client, PrPageLayout Layout,
        bool HostLike, PrGeneralOptions? Options, bool Busy, ImmutableDictionary<long, bool> Expanded,
        ImmutableHashSet<string> Editing, PrPageDates Dates, bool Hides);

    /// <summary>A file row (PRFileRow) or a folder row (PRFolderRow): the status glyph in its kind's color, the name
    /// (and its folder in the flat list), the host's line counts; a folder its icon and name, no target.</summary>
    private sealed class FileRow
    {
        private readonly FontIcon _glyph;
        private readonly TextBlock _name;
        private readonly TextBlock _folder;
        private readonly TextBlock _counts;
        private readonly Grid _root;

        public FileRow()
        {
            _root = new Grid { ColumnSpacing = 6, Padding = new Thickness(8, 0, 8, 0) };
            _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _glyph = new FontIcon { FontSize = 12, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetAccessibilityView(_glyph, AccessibilityView.Raw);
            _root.Children.Add(_glyph);
            _name = new TextBlock { FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap };
            _folder = new TextBlock
            {
                FontSize = 11,
                Opacity = 0.6,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
            };
            var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            names.Children.Add(_name);
            names.Children.Add(_folder);
            Grid.SetColumn(names, 1);
            _root.Children.Add(names);
            _counts = new TextBlock { FontSize = 11, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(_counts, 2);
            _root.Children.Add(_counts);
            Container = new ListViewItem
            {
                Content = _root,
                Tag = this,
                MinHeight = RowHeight,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(RowHeight / 2),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
            };
        }

        public ListViewItem Container { get; }

        public void Show(FileItem item, bool tree)
        {
            _root.Margin = new Thickness(item.Depth * FolderIndent, 0, 0, 0);
            string name = DisplayText.Sanitize(item.Name);
            _name.Text = name;
            if (item.File is not { } file)
            {
                _glyph.Glyph = FolderGlyph;
                _glyph.Foreground = PaletteResources.Brush("TabTitleBrush");
                _name.Opacity = 0.6;
                _folder.Visibility = Visibility.Collapsed;
                _counts.Text = "";
                Container.IsHitTestVisible = false;
                Container.IsTabStop = false;
                ToolTipService.SetToolTip(Container, name);
                AutomationProperties.SetName(Container, name);
                return;
            }

            _glyph.Glyph = FileRowView.Glyph(file.Change.Kind);
            _glyph.Foreground = FileRowView.Tint(file.Change.Kind);
            _name.Opacity = 1;
            string folder = tree ? "" : DisplayText.Sanitize(item.Folder);
            _folder.Text = folder;
            _folder.Visibility = folder.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            string added = file.File.Additions.ToString(CultureInfo.InvariantCulture);
            string removed = file.File.Deletions.ToString(CultureInfo.InvariantCulture);
            _counts.Text = $"+{added} −{removed}";
            Container.IsHitTestVisible = true;
            Container.IsTabStop = true;
            string path = DisplayText.Sanitize(file.File.Filename);
            ToolTipService.SetToolTip(Container, file.File.PreviousFilename is { } previous
                ? $"{DisplayText.Sanitize(previous)} → {path}"
                : path);
            AutomationProperties.SetName(Container, $"{path}, {file.Change.KindName}, {added} added, {removed} removed");
        }
    }

    /// <summary>A view over the lines under a row: its host (the card's box inside the margins) and its height.</summary>
    private abstract class Card
    {
        protected Card(PrFilesTab owner)
        {
            Owner = owner;
            Box = new Border
            {
                Padding = new Thickness(8),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Background = new SolidColorBrush(PrUi.WithAlpha(Microsoft.UI.Colors.White, 0.05)),
                BorderBrush = new SolidColorBrush(PrUi.WithAlpha(Microsoft.UI.Colors.White, 0.12)),
            };
            // The lines' card fill under the box, so the code under a card never shows through.
            Host = new Border { Padding = CardMargin, Child = new Border { Background = PaletteResources.Brush("SheetCardBrush"), CornerRadius = new CornerRadius(8), Child = Box } };
            Host.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(owner.OnCardWheel), false);
        }

        public PrFilesTab Owner { get; }

        public Border Host { get; }

        protected Border Box { get; }

        /// <summary>The row it sits under.</summary>
        public int Row { get; set; }

        /// <summary>Its height as the canvas leaves it (margins included).</summary>
        public double Height { get; set; }

        /// <summary>Measured at <paramref name="width"/> (the lines' width) now, so the room it takes is right in this
        /// call.</summary>
        public void Measure(double width)
        {
            if (width <= 0)
                return;
            Host.Width = width;
            Host.Measure(new Size(width, double.PositiveInfinity));
            Height = Host.DesiredSize.Height;
        }

        /// <summary>It leaves the lines: a box with the keyboard gives it back to the table.</summary>
        public virtual void Leave()
        {
        }
    }

    /// <summary>
    /// A review thread under its line (DiffThreadCellView): its header (the chevron, "Line 6" or "Lines 4–6",
    /// Resolved; collapsed, "alice · 2 comments"), then its comments and, where the Conversation has one, its reply row.
    /// On <see cref="PrPageLayout.Default"/> the comments are plain and "Reply in Conversation" switches tabs.
    /// </summary>
    private sealed class ThreadCard : Card
    {
        private readonly long _id;
        private readonly StackPanel _stack;
        private readonly Grid _header;
        private readonly StackPanel _comments;
        private readonly Button _replyInConversation;
        private ReplyRow? _reply;

        /// <summary>What the header and comments were made from (null: nothing yet); the rest of the key below.</summary>
        private HostedReviewThread? _shownThread;
        private PrTimelineHtml? _shownTimeline;
        private DiffSection? _shownSection;
        private string? _shownKey;

        public ThreadCard(PrFilesTab owner, long id)
            : base(owner)
        {
            _id = id;
            _header = new Grid { ColumnSpacing = 6, MinHeight = 20 };
            _comments = new StackPanel { Spacing = 10, Margin = new Thickness(0, 10, 0, 0) };
            _replyInConversation = PrUi.TextButton("Reply in Conversation");
            _replyInConversation.HorizontalAlignment = HorizontalAlignment.Right;
            _replyInConversation.Margin = new Thickness(0, 10, 0, 0);
            _replyInConversation.Click += (_, _) =>
            {
                Owner.Page.Tab = PrTab.Conversation;
                Owner._refresh();
            };
            _stack = new StackPanel();
            _stack.Children.Add(_header);
            _stack.Children.Add(_comments);
            _stack.Children.Add(_replyInConversation);
            Box.Child = _stack;
        }

        public void Update(HostedReviewThread thread, CardContext context)
        {
            bool collapsed = PrTimeline.IsCollapsed(thread, context.Expanded);
            string revealed = string.Join(",", thread.Comments.Where(c => Owner._revealed.Contains(c.Id)).Select(c => Id(c.Id)));
            string editing = string.Join(",", context.Editing.Where(key => thread.Comments.Any(c => key == "r" + Id(c.Id))));
            // The page's maps by reference (a re-read or an action makes new ones); the rest by value.
            string key = string.Join("|",
                collapsed, context.Busy, revealed, editing, context.Detail.Now.UtcTicks, Owner.Page.DateFormat,
                context.HostLike, context.Detail.Pull.User?.Id, context.Detail.Pending is null, context.Detail.HasPending);
            if (!Equals(thread, _shownThread) || !ReferenceEquals(context.Detail.Timeline, _shownTimeline)
                || !ReferenceEquals(context.Section, _shownSection) || !string.Equals(key, _shownKey, StringComparison.Ordinal))
            {
                _shownThread = thread;
                _shownTimeline = context.Detail.Timeline;
                _shownSection = context.Section;
                _shownKey = key;
                Build(thread, context, collapsed);
            }

            // The reply row stays (its text and caret), updated in place.
            bool repliable = context.HostLike && !collapsed && context.Options is { } options && Repliable(thread, options);
            if (repliable)
            {
                if (_reply is null)
                {
                    _reply = new ReplyRow(this, _id);
                    _stack.Children.Add(_reply.Content);
                }

                _reply.Update(thread, context);
            }
            else if (_reply is not null)
            {
                _stack.Children.Remove(_reply.Content);
                _reply = null;
            }

            // "Reply in Conversation" (`.default` only): none for a thread the host has not answered yet.
            _replyInConversation.Visibility = !context.HostLike && !collapsed && !PrPlaceholderID.IsPlaceholder(thread.Id)
                ? Visibility.Visible
                : Visibility.Collapsed;
            _replyInConversation.Content = $"Reply in {context.Layout.Title(PrTab.Conversation)}";
            AutomationProperties.SetName(_replyInConversation, $"Reply in {context.Layout.Title(PrTab.Conversation)}");
        }

        public override void Leave() => _reply?.Leave();

        /// <summary>Whether a thread has its reply box, as on the Conversation (the page builder's rule): every thread the
        /// host answered, and a pending review's thread whose state the host gives where a reply goes into the pending
        /// review; never one the host has not answered yet.</summary>
        private static bool Repliable(HostedReviewThread thread, PrGeneralOptions options)
        {
            if (!PrPlaceholderID.IsPlaceholder(thread.Id))
                return true;
            return options.PendingReplies && PrPlaceholderID.IsPending(thread.Id) && thread.State is { Id.Length: > 0 };
        }

        private void Build(HostedReviewThread thread, CardContext context, bool collapsed)
        {
            HostedReviewComment? root = thread.Comments.FirstOrDefault();
            int line = root?.Line ?? 0;
            string title = root?.StartLine is { } start && start != line
                ? $"Lines {start.ToString(CultureInfo.InvariantCulture)}–{line.ToString(CultureInfo.InvariantCulture)}"
                : $"Line {line.ToString(CultureInfo.InvariantCulture)}";
            bool resolved = thread.State?.IsResolved == true;

            _header.Children.Clear();
            _header.ColumnDefinitions.Clear();
            _header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Button chevron = PlainButton(new FontIcon { Glyph = collapsed ? ChevronRightGlyph : ChevronDownGlyph, FontSize = 10, Opacity = 0.6 });
            chevron.Width = 20;
            chevron.Height = 20;
            chevron.CornerRadius = new CornerRadius(10);
            string path = DisplayText.Sanitize(thread.Path);
            ToolTipService.SetToolTip(chevron, collapsed ? "Show the conversation" : "Hide the conversation");
            AutomationProperties.SetName(chevron, collapsed
                ? $"Expand the conversation on {title} of {path}"
                : $"Collapse the conversation on {title} of {path}");
            chevron.Click += (_, _) =>
            {
                PullRequestPage page = Owner.Page;
                page.ThreadExpanded = page.ThreadExpanded.SetItem(_id, collapsed);
                Owner.SyncThreads();
            };
            _header.Children.Add(chevron);
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            titleRow.Children.Add(new TextBlock { Text = title, FontSize = 11, FontWeight = FontWeights.SemiBold, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center });
            if (resolved)
                titleRow.Children.Add(new TextBlock { Text = "Resolved", FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = PaletteResources.Brush("DiffAddedSignBrush"), VerticalAlignment = VerticalAlignment.Center });
            Grid.SetColumn(titleRow, 1);
            _header.Children.Add(titleRow);
            if (collapsed)
            {
                int count = thread.Comments.Count;
                string author = DisplayText.Sanitize(root?.User?.Login ?? "ghost");
                var summary = new TextBlock
                {
                    Text = $"{author} · {(count == 1 ? "1 comment" : $"{count.ToString(CultureInfo.InvariantCulture)} comments")}",
                    FontSize = 11,
                    Opacity = 0.6,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(summary, 2);
                _header.Children.Add(summary);
            }

            AutomationProperties.SetName(Host, $"Thread on {title}{(resolved ? ", resolved" : "")}");
            _comments.Children.Clear();
            _comments.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
            if (collapsed)
                return;
            for (int index = 0; index < thread.Comments.Count; index++)
                _comments.Children.Add(Comment(thread, thread.Comments[index], index > 0, context));
        }

        /// <summary>One comment: its header (avatar, author, badges, Pending, Applied, the date, a hidden comment's note
        /// and Show toggle; the "…" menu at the end), its body as plain text or its editor, its suggested changes and its
        /// reactions.</summary>
        private FrameworkElement Comment(HostedReviewThread thread, HostedReviewComment comment, bool isReply, CardContext context)
        {
            PullRequestDetail detail = context.Detail;
            string author = DisplayText.Sanitize(comment.User?.Login ?? "ghost");
            var stack = new StackPanel { Spacing = 4, Margin = new Thickness(isReply && !context.HostLike ? 18 : 0, 0, 0, 0) };
            var header = new Grid { ColumnSpacing = 6 };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var leading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            if (context.HostLike)
                leading.Children.Add(PrUi.Avatar(comment.User?.Login ?? "ghost", 20));
            leading.Children.Add(new TextBlock { Text = author, FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });

            string? hiddenNote = context.Hides && comment.IsMinimized ? PrHiddenReason.Note(comment.MinimizedReason) : null;
            bool shown = hiddenNote is null || Owner._revealed.Contains(comment.Id);
            IReadOnlyList<(List<string> Old, List<string> New)> suggestions = Suggestions(comment, context.Section);
            PrCommentTarget? menu = null;
            PrReactionTarget? reactions = null;
            if (context.HostLike && context.Options is { } options)
            {
                (menu, reactions) = Chrome(thread, comment, options, detail);
                foreach (string badge in Badges(comment, context))
                    leading.Children.Add(Capsule(DisplayText.Sanitize(badge), PaletteResources.Brush("TabTitleBrush"), new SolidColorBrush(PrUi.WithAlpha(Microsoft.UI.Colors.White, 0.3))));
                if (comment.IsPending)
                    leading.Children.Add(Capsule("Pending", ConflictTone));
                // Only while the suggestion boxes are not shown: each shown box says Applied itself
                // (DiffLineTable.swift 3572-3573 at 76522de).
                if (PrCommentSuggestion.IsApplied(comment, options) && !(shown && suggestions.Count > 0))
                    leading.Children.Add(Capsule("Applied", PaletteResources.Brush("DiffAddedSignBrush")));
            }
            else if (comment.IsPending)
            {
                leading.Children.Add(Capsule("Pending", ConflictTone));
            }

            if (comment.CreatedAt is { } date)
            {
                var when = new TextBlock { Text = context.Dates.Relative(date), FontSize = 11, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
                ToolTipService.SetToolTip(when, context.Dates.Absolute(date));
                leading.Children.Add(when);
            }

            if (hiddenNote is not null)
            {
                leading.Children.Add(new TextBlock { Text = hiddenNote, FontSize = 11, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center });
                leading.Children.Add(HiddenToggle(comment.Id, shown));
            }

            header.Children.Add(leading);
            var trailing = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            IReadOnlyList<string> kinds = detail.Timeline.ReactionKinds;
            if (reactions is not null && kinds.Count == 1)
                trailing.Children.Add(LikeButton(reactions, kinds[0], context.Busy));
            else if (reactions is not null && kinds.Count > 0)
                trailing.Children.Add(Picker(reactions, kinds, context.Busy));
            if (menu is not null && context.Layout.HeaderEdit && menu.CanEdit)
                trailing.Children.Add(EditButton(menu, context.Busy));
            if (menu is not null && context.Layout.HeaderDelete)
            {
                // Azure DevOps's icons on the menu's place: Quote reply, then Delete.
                if (menu.Quote is not null)
                    trailing.Children.Add(QuoteButton(menu, context.Busy));
                if (menu.CanDelete)
                    trailing.Children.Add(DeleteButton(menu, context.Busy));
            }
            else if (menu is not null && HasMenu(menu, context.Layout.HeaderEdit))
            {
                trailing.Children.Add(MenuButton(menu, context.Busy, context.Layout.HeaderEdit));
            }
            Grid.SetColumn(trailing, 1);
            header.Children.Add(trailing);
            stack.Children.Add(header);

            bool editing = menu is not null && menu.CanEdit && context.Editing.Contains(menu.Key);
            if (editing && menu is not null)
            {
                stack.Children.Add(Editor(menu, context.Busy));
            }
            else if (shown)
            {
                string body = suggestions.Count == 0 ? comment.Body ?? "" : MarkdownHtml.RemovingSuggestions(comment.Body ?? "");
                body = body.Trim();
                if (body.Length > 0)
                {
                    stack.Children.Add(new TextBlock
                    {
                        Text = PlainText(body),
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true,
                        Margin = new Thickness(context.HostLike ? 26 : 0, 2, 0, 0),
                    });
                }

                for (int index = 0; index < suggestions.Count; index++)
                {
                    (List<string> old, List<string> @new) = suggestions[index];
                    stack.Children.Add(SuggestionView(
                        old, @new, comment.IsPending && context.Options?.Suggestions == PrSuggestionMenu.Open, context.HostLike,
                        SuggestionAction(comment, index, context, old, @new, suggestions.Count)));
                }
            }

            // One kind (Azure DevOps's like): its count is on the header's like button, no row.
            if (reactions is not null && reactions.HasRow && kinds.Count != 1)
                stack.Children.Add(ReactionRow(reactions, context.Busy, context.HostLike));
            AutomationProperties.SetName(stack, $"{author}, {(comment.CreatedAt is { } at ? context.Dates.Relative(at) : "")}");
            return stack;
        }

        /// <summary>A comment's targets (PRFilesTab.chrome): the Conversation page's own for it, else the same made by the
        /// same rules for a comment a filter left off the page.</summary>
        private static (PrCommentTarget? Menu, PrReactionTarget? Reactions) Chrome(
            HostedReviewThread thread, HostedReviewComment comment, PrGeneralOptions options, PullRequestDetail detail)
        {
            string key = "r" + Id(comment.Id);
            PrQuoteTarget? quote = Repliable(thread, options) ? new PrQuoteTarget.Thread(thread.Id) : null;
            PrCommentTarget? menu = detail.Timeline.Comments.GetValueOrDefault(key);
            if (menu is null)
            {
                menu = PrCommentTarget.For(
                    HostedCommentKind.Review, comment.Id, comment.HostKey, comment.Body, comment.User, comment.ViewerCanEdit,
                    comment.ViewerCanDelete, options, quote, PrCommentSuggestion.For(comment, options),
                    PrCommentHide.For(comment.IsMinimized, comment.ViewerCanMinimize, comment.ViewerCanUnminimize, options));
                // As the page's suggestion slot marks it: Apply suggestion is a button, not a menu item.
                if (menu is not null && options.SuggestionButtons && menu.Suggestion is PrCommentSuggestion.Apply)
                    menu = menu with { SuggestionButtons = true };
            }

            PrReactionTarget? reactions = detail.Timeline.Reactions.GetValueOrDefault(key) ?? PrReactionTarget.For(
                HostedCommentKind.Review, comment.Id, comment.HostKey, comment.Reactions, comment.User,
                comment.ViewerCanReact, options);
            return (menu, reactions);
        }

        /// <summary>"Author" on the pull request author's comment, then the member role (not with "Author" where the
        /// layout shows that alone), as the page's badges.</summary>
        private static List<string> Badges(HostedReviewComment comment, CardContext context)
        {
            var badges = new List<string>();
            if (!context.Layout.RoleBadges || comment.User is not { } user)
                return badges;
            bool isAuthor = context.Detail.Pull.User?.Id == user.Id;
            if (isAuthor)
                badges.Add("Author");
            if (!(isAuthor && context.Layout.AuthorBadgeOnly) && context.Detail.MemberRoles?.GetValueOrDefault(user.Id) is { } role)
                badges.Add(role);
            return badges;
        }

        /// <summary>
        /// The suggested changes in <paramref name="comment"/>'s raw body as −/+ lines: the new lines from the block, the
        /// replaced ones from the host (GitLab's <c>from_content</c>), else the file's new-side lines the block covers
        /// when the file's diff has every one of them; none replaced for a comment on the old side.
        /// </summary>
        private static List<(List<string> Old, List<string> New)> Suggestions(HostedReviewComment comment, DiffSection section)
        {
            var result = new List<(List<string>, List<string>)>();
            if (comment.Body is not { } body)
                return result;
            IReadOnlyList<MarkdownHtml.Suggestion> blocks = MarkdownHtml.Suggestions(body);
            if (blocks.Count == 0)
                return result;
            List<DiffRow> rows = [.. section.Rows.Where(row => row.Kind is DiffRowKind.Added or DiffRowKind.Context)];
            for (int index = 0; index < blocks.Count; index++)
            {
                MarkdownHtml.Suggestion block = blocks[index];
                if (index < comment.Suggestions.Count && comment.Suggestions[index].FromContent is { } from)
                {
                    result.Add((HostLines(from), [.. block.Lines]));
                    continue;
                }

                if (comment.Side == "LEFT" || comment.Line is not { } line)
                {
                    result.Add(([], [.. block.Lines]));
                    continue;
                }

                int first = block.Above == 0 && block.Below == 0 ? comment.StartLine ?? line : line - block.Above;
                int last = line + block.Below;
                List<DiffRow> covered = [.. rows.Where(row => row.NewLine is { } n && first <= n && n <= last)];
                bool complete = first <= last && covered.Count == last - first + 1;
                result.Add((complete ? [.. covered.Select(row => row.Text)] : [], [.. block.Lines]));
            }

            return result;
        }

        /// <summary>
        /// The box's own control on suggested change <paramref name="index"/> of <paramref name="comment"/>, where the
        /// page applies suggestions (PrSuggestionMenu.Apply, GitLab's): Apply suggestion with the host's suggestion id
        /// while it is appliable and not applied (off while an action runs; the page shows it applied at once), "Applied"
        /// once it is; null otherwise. Ported from PRDetailView.swift at 76522de (PRFilesTab.boxed) and
        /// DiffLineTable.swift at 76522de (DiffThreadCellView.applyRect, drawSuggestion).
        /// Windows: Apply suggestion is offered only on what the box shows (<paramref name="old"/>,
        /// <paramref name="new"/>) as the host's suggestion, failing closed: the body's blocks (<paramref name="count"/>)
        /// pair one for one with the host's, the host gives both <c>from_content</c> and <c>to_content</c> and they are
        /// the box's lines, and every line shows in full (none cut, none with an invisible character); else no button, and
        /// the suggestion is applied on the host.
        /// </summary>
        private FrameworkElement? SuggestionAction(
            HostedReviewComment comment, int index, CardContext context, List<string> old, List<string> @new, int count)
        {
            if (!context.HostLike || context.Options?.Suggestions != PrSuggestionMenu.Apply || index >= comment.Suggestions.Count)
                return null;
            HostedSuggestion host = comment.Suggestions[index];
            if (host.Applied)
            {
#if HISTQ_QA
                Owner._qaApply.Remove(host.Id);
                Owner.QaAppliedShown.Add(host.Id);
#endif
                return Capsule("Applied", PaletteResources.Brush("DiffAddedSignBrush"));
            }

            if (!host.Appliable || count != comment.Suggestions.Count || host.FromContent is not { } from
                || host.ToContent is not { } to || !ShowsInFull(old) || !ShowsInFull(@new)
                || !HostLines(from).SequenceEqual(old, StringComparer.Ordinal)
                || !HostLines(to).SequenceEqual(@new, StringComparer.Ordinal))
                return null;
            Button apply = PrUi.TextButton("Apply suggestion");
            ToolTipService.SetToolTip(apply, "Commit this suggestion on the source branch");
            apply.IsEnabled = !context.Busy;
            long commentID = comment.Id;
            long id = host.Id;
            // Owner.Perform's call, its task kept for the QA hook.
            Task Press() => Owner._released || Owner.Page.IsBusy(Owner.Number)
                ? Task.CompletedTask
                : Owner.Page.Perform(new PullRequestAction.ApplySuggestion(commentID, id), Owner.Number, Owner._session.PageHost);

            apply.Click += (_, _) => _ = Press();
#if HISTQ_QA
            Owner._qaApply[id] = (apply, Press);
#endif
            return apply;
        }

        /// <summary>Whether <see cref="SuggestionView"/> shows every one of <paramref name="lines"/> as it is: at most its
        /// 200 lines, none cut or changed by DisplayText.Sanitize (tabs aside, which the box shows as tabs:
        /// <see cref="ShownLine"/>), and none holding a character that shows as nothing or as another (format, control,
        /// separator and private-use characters such as zero-width ones and tags; Hangul fillers; variation selectors).
        /// Emoji built with a joiner or a variation selector fail too: no Apply button is better than one on text the box
        /// cannot show.</summary>
        private static bool ShowsInFull(List<string> lines) =>
            lines.Count <= SuggestionLinesShown && lines.All(line =>
                line.Length <= SuggestionLineLength
                && string.Equals(ShownLine(line), line, StringComparison.Ordinal)
                && line.EnumerateRunes().All(Visible));

        /// <summary><paramref name="line"/> as a suggested change shows it: cut to <see cref="SuggestionLineLength"/>
        /// UTF-16 units (with "…"), then sanitized between its tabs, the tabs kept. Sanitize also cuts a text element over
        /// 64 units (a stack of combining marks), which is what makes such a line fail <see cref="ShowsInFull"/>.</summary>
        private static string ShownLine(string line)
        {
            string shown = line;
            if (shown.Length > SuggestionLineLength)
            {
                int end = char.IsHighSurrogate(shown[SuggestionLineLength - 1]) ? SuggestionLineLength - 1 : SuggestionLineLength;
                shown = shown[..end] + "…";
            }
            return string.Join('\t', shown.Split('\t').Select(part => DisplayText.Sanitize(part, SuggestionLineLength)));
        }

        /// <summary>Whether <paramref name="rune"/> shows as itself in a suggested change's line.</summary>
        private static bool Visible(Rune rune)
        {
            int value = rune.Value;
            if (value == '\t')
                return true;
            if (value is 0x115F or 0x1160 or 0x3164 or 0xFFA0 or 0x034F or 0x180E or 0x17B4 or 0x17B5
                || value is >= 0x180B and <= 0x180F || value is >= 0xFE00 and <= 0xFE0F || value is >= 0xE0100 and <= 0xE01EF)
                return false;
            return Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Format or UnicodeCategory.Control
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse
                or UnicodeCategory.Surrogate or UnicodeCategory.OtherNotAssigned);
        }

        /// <summary>A host's <c>from_content</c> or <c>to_content</c> as lines: one final line ending ("\r\n", "\r" or
        /// "\n", as GitLab adds the replaced line's) dropped, split at "\n", each line without one final "\r" (a CRLF
        /// file's); so "" is no lines, "\n" one empty line (as MarkdownHtml.Lines) and "a\r\n" one. A "\r" elsewhere in
        /// a line stays, and hides the button.</summary>
        private static List<string> HostLines(string content)
        {
            if (content.Length == 0)
                return [];
            if (content.EndsWith("\r\n", StringComparison.Ordinal))
                content = content[..^2];
            else if (content.EndsWith('\n') || content.EndsWith('\r'))
                content = content[..^1];
            return [.. content.Split('\n').Select(line => line.EndsWith('\r') ? line[..^1] : line)];
        }

        /// <summary>The most lines a side of a suggested change shows.</summary>
        private const int SuggestionLinesShown = 200;

        /// <summary>The longest line a suggested change shows.</summary>
        private const int SuggestionLineLength = 4000;

        /// <summary>A suggested change: "Suggested change" (with <paramref name="action"/> at its end: Apply suggestion or
        /// Applied), the replaced lines "− " in red and the new ones "+ " in green (monospaced), and GitHub's note under a
        /// pending comment's.</summary>
        private static FrameworkElement SuggestionView(
            List<string> old, List<string> @new, bool pendingNote, bool hostLike, FrameworkElement? action = null)
        {
            var stack = new StackPanel { Spacing = 0, Margin = new Thickness(hostLike ? 26 : 0, 4, 0, 0) };
            var title = new TextBlock { Text = "Suggested change", FontSize = 11, FontWeight = FontWeights.SemiBold, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
            if (action is null)
            {
                title.Margin = new Thickness(0, 0, 0, 2);
                stack.Children.Add(title);
            }
            else
            {
                var head = new Grid { ColumnSpacing = 6, Margin = new Thickness(0, 0, 0, 4) };
                head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                head.Children.Add(title);
                Grid.SetColumn(action, 1);
                head.Children.Add(action);
                stack.Children.Add(head);
            }
            var mono = new FontFamily(SettingsRows.MonoFont);
            void Add(string sign, string text, string brush)
            {
                Windows.UI.Color tone = ((SolidColorBrush)PaletteResources.Brush(brush)).Color;
                stack.Children.Add(new Border
                {
                    Background = new SolidColorBrush(PrUi.WithAlpha(tone, 0.12)),
                    Child = new TextBlock
                    {
                        Text = sign + ShownLine(text),
                        FontFamily = mono,
                        FontSize = 11,
                        Foreground = new SolidColorBrush(tone),
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true,
                    },
                });
            }

            foreach (string line in old.Take(SuggestionLinesShown))
                Add("− ", line, "DiffRemovedSignBrush");
            foreach (string line in @new.Take(SuggestionLinesShown))
                Add("+ ", line, "DiffAddedSignBrush");
            if (pendingNote)
            {
                stack.Children.Add(new TextBlock
                {
                    Text = "This suggestion is part of a pending comment and cannot be applied.",
                    FontSize = 11,
                    Opacity = 0.6,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 0),
                });
            }

            return stack;
        }

        /// <summary>The Show / Hide toggle of a comment hidden on the host (PRHiddenToggle): its text shows or hides here
        /// at once, never on the host.</summary>
        private Button HiddenToggle(long id, bool shown)
        {
            Button button = PlainButton(new TextBlock { Text = shown ? "Hide" : "Show", FontSize = 11, FontWeight = FontWeights.Medium, Opacity = 0.75 });
            button.Padding = new Thickness(6, 0, 6, 0);
            button.Height = 18;
            button.CornerRadius = new CornerRadius(9);
            button.Click += (_, _) =>
            {
                if (!Owner._revealed.Remove(id))
                    Owner._revealed.Add(id);
                Owner.SyncThreads();
            };
            ToolTipService.SetToolTip(button, shown ? "Hide the hidden comment's text again" : "Show the hidden comment's text");
            AutomationProperties.SetName(button, shown ? "Hide the comment's text" : "Show the hidden comment's text");
            return button;
        }

        private static bool HasMenu(PrCommentTarget target, bool editsInHeader) =>
            (target.CanEdit && !editsInHeader) || target.Quote is not null || target.CopyMarkdown
            || (target.Suggestion is not null && !target.SuggestionButtons) || target.Hide is not null || target.CanDelete;

        /// <summary>A comment's Edit icon (PRCommentEditButton): the in-place editor opens at once.</summary>
        private Button EditButton(PrCommentTarget target, bool busy)
        {
            Button button = GlyphButton(EditGlyph, "Edit the comment", $"Edit {DisplayText.Sanitize(target.Subject)}", busy);
            button.Click += (_, _) =>
            {
                if (!Owner.Page.IsBusy(Owner.Number))
                    Owner.Page.BeginEdit(target);
            };
            return button;
        }

        /// <summary>A comment's Quote reply icon on the menu's place (Azure DevOps's,
        /// <see cref="PrPageLayout.HeaderDelete"/>): the thread's reply box gets the quoted text and the keyboard.</summary>
        private Button QuoteButton(PrCommentTarget target, bool busy)
        {
            string author = DisplayText.Sanitize(target.Author);
            Button button = GlyphButton(QuoteGlyph, "Quote reply", $"Quote {author}'s comment in a reply", busy);
            button.Click += (_, _) =>
            {
                if (!Owner._released && !Owner.Page.IsBusy(Owner.Number))
                    Owner.Page.Quote(target);
            };
            return button;
        }

        /// <summary>A comment's Delete icon on the menu's place (Azure DevOps's): the app's confirmation first.</summary>
        private Button DeleteButton(PrCommentTarget target, bool busy)
        {
            string author = DisplayText.Sanitize(target.Author);
            Button button = GlyphButton(DeleteGlyph, "Delete the comment", $"Delete {author}'s comment", busy);
            button.Click += (_, _) =>
            {
                if (!Owner._released && !Owner.Page.IsBusy(Owner.Number))
                    Owner.ConfirmDelete(target, button.XamlRoot);
            };
            return button;
        }

        /// <summary>A host with one reaction kind (PRLikeButton, Azure DevOps's like): a thumbs-up with the count, in
        /// the accent color when the viewer gave it; a click adds or removes the viewer's own at once.</summary>
        private Button LikeButton(PrReactionTarget target, string kind, bool busy)
        {
            HostedReaction? reaction = target.Reactions.FirstOrDefault(r => string.Equals(r.Kind, kind, StringComparison.Ordinal));
            bool mine = reaction?.ViewerReacted ?? false;
            int count = reaction?.Count ?? 0;
            Windows.UI.Color accent = PaletteResources.Color("BrandAccentColor");
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
            content.Children.Add(new TextBlock { Text = ReactionGlyphs.Glyph(kind), FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
            if (count > 0)
            {
                var number = new TextBlock
                {
                    Text = count.ToString(CultureInfo.InvariantCulture),
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                if (mine)
                    number.Foreground = new SolidColorBrush(accent);
                content.Children.Add(number);
            }

            Button button = PlainButton(content, mine ? new SolidColorBrush(PrUi.WithAlpha(accent, 0.18)) : null);
            button.Height = 18;
            button.Padding = new Thickness(5, 0, 5, 0);
            button.CornerRadius = new CornerRadius(9);
            button.VerticalAlignment = VerticalAlignment.Center;
            button.Opacity = busy ? 0.45 : 1;
            button.Click += (_, _) =>
            {
                if (!busy && !Owner._released && !Owner.Page.IsBusy(Owner.Number))
                    Owner.Perform(new PrGeneralAction.React(target, kind, !mine));
            };
            string author = DisplayText.Sanitize(target.Author);
            ToolTipService.SetToolTip(button, mine ? "Remove your like" : "Like");
            AutomationProperties.SetName(button,
                $"Like {author}'s comment, {count.ToString(CultureInfo.InvariantCulture)}{(mine ? ", including you" : "")}");
            return button;
        }

        /// <summary>A comment's "…" menu (PRCommentMenu), in the host's order: Edit, Quote reply, Copy Markdown, the
        /// suggestion's item, Hide or Unhide, Delete…; off while an action runs.</summary>
        private Button MenuButton(PrCommentTarget target, bool busy, bool editsInHeader)
        {
            Button button = GlyphButton(MoreGlyph, "More actions", $"Actions on {DisplayText.Sanitize(target.Subject)}", busy, size: 11);
            button.Click += (_, _) =>
            {
                if (Owner._released || Owner.Page.IsBusy(Owner.Number))
                    return;
                MenuFor(target, editsInHeader, button).ShowAt(button);
            };
#if HISTQ_QA
            Owner._qaMenus[target.Key] = () => MenuFor(target, editsInHeader, button);
#endif
            return button;
        }

        private MenuFlyout MenuFor(PrCommentTarget target, bool editsInHeader, FrameworkElement anchor)
        {
            PrFilesTab owner = Owner;
            PullRequestPage page = owner.Page;
            HostingStore store = owner._session.Hosting;
            var menu = new MenuFlyout();
            if (target.CanEdit && !editsInHeader)
                menu.Items.Add(Item("Edit", () => page.BeginEdit(target)));
            if (target.Quote is not null)
                menu.Items.Add(Item("Quote reply", () => page.Quote(target)));
            if (target.CopyMarkdown)
                menu.Items.Add(Item("Copy Markdown", () => PrUi.Copy(target.Body)));
            switch (target.Suggestion)
            {
                case PrCommentSuggestion.Apply when target.SuggestionButtons:
                    break;
                case PrCommentSuggestion.Apply:
                    menu.Items.Add(Item("Apply suggestion",
                        () => _ = page.ApplySuggestion(target, owner.Number, owner._session.PageHost)));
                    break;
                case PrCommentSuggestion.Open open:
                    menu.Items.Add(Item($"Apply on {HostingStore.KindName(store.Kind)}",
                        () => PrUi.OpenOnHost(open.Url, store, owner.Number)));
                    break;
            }

            switch (target.Hide)
            {
                case PrCommentHide.Hide hide:
                    var sub = new MenuFlyoutSubItem { Text = "Hide" };
                    foreach (string reason in hide.Reasons)
                    {
                        if (PrHiddenReason.Title(reason) is not { } title)
                            continue;
                        sub.Items.Add(Item(title, () =>
                        {
                            owner._revealed.Remove(target.Id);
                            owner.Perform(new PrGeneralAction.Hide(target, reason));
                        }));
                    }

                    if (sub.Items.Count > 0)
                        menu.Items.Add(sub);
                    break;
                case PrCommentHide.Unhide:
                    menu.Items.Add(Item("Unhide", () => owner.Perform(new PrGeneralAction.Unhide(target))));
                    break;
            }

            if (target.CanDelete)
            {
                MenuFlyoutItem delete = Item("Delete…", () => owner.ConfirmDelete(target, anchor.XamlRoot));
                delete.Foreground = PaletteResources.Brush("DiffRemovedSignBrush");
                menu.Items.Add(delete);
            }

            return menu;
        }

        /// <summary>The add-reaction smiley (PRReactionPicker): the host's kinds in a menu, the viewer's checked.</summary>
        private Button Picker(PrReactionTarget target, IReadOnlyList<string> kinds, bool busy)
        {
            string author = DisplayText.Sanitize(target.Author);
            Button button = GlyphButton(ReactGlyph, "Add a reaction", $"Add a reaction to {author}'s comment", busy);
            button.Click += (_, _) =>
            {
                if (busy || Owner.Page.IsBusy(Owner.Number))
                    return;
                var mine = target.Reactions.Where(r => r.ViewerReacted).Select(r => r.Kind).ToHashSet(StringComparer.Ordinal);
                var menu = new MenuFlyout();
                foreach (string kind in kinds)
                {
                    bool given = mine.Contains(kind);
                    var item = new ToggleMenuFlyoutItem { Text = $"{ReactionGlyphs.Glyph(kind)}  {ReactionGlyphs.Name(kind)}", IsChecked = given };
                    item.Click += (_, _) => Owner.Perform(new PrGeneralAction.React(target, kind, !given));
                    menu.Items.Add(item);
                }

                menu.ShowAt(button);
            };
            return button;
        }

        /// <summary>A comment's reaction chips (PRReactionRow): a click adds or removes the viewer's own at once.</summary>
        private FrameworkElement ReactionRow(PrReactionTarget target, bool busy, bool hostLike)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(hostLike ? 26 : 0, 4, 0, 0) };
            Windows.UI.Color accent = PaletteResources.Color("BrandAccentColor");
            foreach (HostedReaction reaction in target.Reactions.Where(r => r.Count > 0))
            {
                bool mine = reaction.ViewerReacted;
                string name = ReactionGlyphs.Name(reaction.Kind);
                var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
                content.Children.Add(new TextBlock { Text = ReactionGlyphs.Glyph(reaction.Kind), FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
                var count = new TextBlock
                {
                    Text = reaction.Count.ToString(CultureInfo.InvariantCulture),
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Opacity = mine ? 1 : 0.6,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                if (mine)
                    count.Foreground = new SolidColorBrush(accent);
                content.Children.Add(count);
                Button chip = PlainButton(content, mine ? new SolidColorBrush(PrUi.WithAlpha(accent, 0.18)) : null);
                chip.Height = 22;
                chip.Padding = new Thickness(7, 0, 7, 0);
                chip.CornerRadius = new CornerRadius(11);
                chip.BorderThickness = new Thickness(1);
                chip.BorderBrush = mine ? new SolidColorBrush(PrUi.WithAlpha(accent, 0.7)) : PaletteResources.Brush("SurfaceBorderBrush");
                chip.Opacity = busy ? 0.45 : 1;
                HostedReaction given = reaction;
                chip.Click += (_, _) =>
                {
                    if (!busy && !Owner.Page.IsBusy(Owner.Number))
                        Owner.Perform(new PrGeneralAction.React(target, given.Kind, !given.ViewerReacted));
                };
                ToolTipService.SetToolTip(chip, mine ? $"Remove your {name} reaction" : $"React with {name}");
                AutomationProperties.SetName(chip, $"{name}, {reaction.Count.ToString(CultureInfo.InvariantCulture)}{(mine ? ", including you" : "")}");
                row.Children.Add(chip);
            }

            return row;
        }

        /// <summary>A comment's in-place editor (PRCommentEditor): its raw markdown, Cancel and Save; Esc cancels,
        /// Ctrl+Enter saves. Its text lives with the page (CommentEditDrafts).</summary>
        private FrameworkElement Editor(PrCommentTarget target, bool busy)
        {
            PullRequestPage page = Owner.Page;
            string key = target.Key;
            TextBox box = Box("Edit the comment", $"Edit {DisplayText.Sanitize(target.Subject)}", 12, 64);
            box.Text = page.CommentEditDrafts.GetValueOrDefault(key, target.Body);
            box.Margin = new Thickness(26, 2, 0, 0);
            var save = PrUi.TextButton("Save", prominent: true);
            var cancel = PrUi.TextButton("Cancel");
            void Save()
            {
                string body = PrUi.BoxText(box);
                if (body.Trim().Length == 0 || page.IsBusy(Owner.Number))
                    return;
                Owner.Perform(new PrGeneralAction.Edit(target, body));
            }

            box.TextChanged += (_, _) =>
            {
                page.CommentEditDrafts = page.CommentEditDrafts.SetItem(key, PrUi.BoxText(box));
                save.IsEnabled = !busy && PrUi.BoxText(box).Trim().Length > 0;
            };
            box.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == VirtualKey.Enter && IsDown(VirtualKey.Control))
                {
                    e.Handled = true;
                    Save();
                }
                else if (e.Key == VirtualKey.Escape)
                {
                    e.Handled = true;
                    page.EndEdit(key);
                }
            };
            box.Loaded += (_, _) => box.DispatcherQueue.TryEnqueue(() => box.Focus(FocusState.Programmatic));
            save.IsEnabled = !busy && box.Text.Trim().Length > 0;
            save.Click += (_, _) => Save();
            cancel.Click += (_, _) => page.EndEdit(key);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
            buttons.Children.Add(cancel);
            buttons.Children.Add(save);
            var stack = new StackPanel { Spacing = 8 };
            stack.Children.Add(box);
            stack.Children.Add(buttons);
            return stack;
        }

        /// <summary>A review thread's reply row (PRReplyRow): Reply ("Add review comment" while the host routes it into
        /// the pending review), the pending review's second button where the host has one, and Resolve or Unresolve as
        /// the host lets the viewer ("Resolving unavailable" when the threads' states did not load).</summary>
        private sealed class ReplyRow
        {
            private readonly ThreadCard _card;
            private readonly long _id;
            private readonly TextBox _box;
            private readonly Button _reply;
            private readonly ProgressRing _replySpinner;
            private readonly Button _pending;
            private readonly Button _resolve;
            private readonly ProgressRing _resolveSpinner;
            private readonly TextBlock _unavailable;
            private HostedReviewThread? _thread;

            /// <summary>The text this box last wrote to the model's draft (null: none yet): the draft goes into the box
            /// only when it differs (a quote), never over a keystroke still to come.</summary>
            private string? _written;

            public ReplyRow(ThreadCard card, long id)
            {
                _card = card;
                _id = id;
                PrFilesTab owner = card.Owner;
                _box = Box("Write a reply", "Reply to the conversation", 6);
                _replySpinner = PrUi.Spinner();
                _reply = PrUi.TextButton("Reply", prominent: true, spinner: _replySpinner);
                _reply.Click += (_, _) => Submit();
                _pending = PrUi.TextButton("");
                _pending.Visibility = Visibility.Collapsed;
                ToolTipService.SetToolTip(_pending, "Add to your pending review, published when you finish it");
                _pending.Click += (_, _) =>
                {
                    if (Text.Length > 0 && owner.Page.Running is null)
                        owner.Perform(new PullRequestAction.PendingReply(_id, Text));
                };
                _resolveSpinner = PrUi.Spinner();
                _resolve = PrUi.TextButton("", spinner: _resolveSpinner);
                _resolve.Visibility = Visibility.Collapsed;
                _resolve.Click += (_, _) =>
                {
                    if (_thread?.State is { } state && owner.Page.Running is null)
                        owner.Perform(new PullRequestAction.Resolve(state, !state.IsResolved));
                };
                _unavailable = new TextBlock
                {
                    Text = "Resolving unavailable",
                    FontSize = 12,
                    Opacity = 0.6,
                    VerticalAlignment = VerticalAlignment.Center,
                    Visibility = Visibility.Collapsed,
                };
                _box.TextChanged += (_, _) =>
                {
                    _written = PrUi.BoxText(_box);
                    PullRequestPage page = owner.Page;
                    page.ReplyDrafts = _written.Length == 0 ? page.ReplyDrafts.Remove(_id) : page.ReplyDrafts.SetItem(_id, _written);
                    UpdateButtons();
                };
                _box.PreviewKeyDown += (_, e) =>
                {
                    if (e.Key == VirtualKey.Enter && IsDown(VirtualKey.Control))
                    {
                        e.Handled = true;
                        Submit();
                    }
                    else if (e.Key == VirtualKey.Escape)
                    {
                        // Esc leaves the box: the keyboard goes back to the lines.
                        e.Handled = true;
                        owner._table.Focus(FocusState.Programmatic);
                    }
                };
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                buttons.Children.Add(_reply);
                buttons.Children.Add(_pending);
                buttons.Children.Add(_resolve);
                buttons.Children.Add(_unavailable);
                var stack = new StackPanel { Spacing = 8, Margin = new Thickness(0, 12, 0, 0) };
                stack.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(PrUi.WithAlpha(Microsoft.UI.Colors.White, 0.08)) });
                stack.Children.Add(_box);
                stack.Children.Add(buttons);
                Content = stack;
            }

            public FrameworkElement Content { get; }

            private string Text => PrUi.BoxText(_box).Trim();

            public void Update(HostedReviewThread thread, CardContext context)
            {
                _thread = thread;
                PrFilesTab owner = _card.Owner;
                PullRequestPage page = owner.Page;
                AutomationProperties.SetName(_box, $"Reply to the conversation on {DisplayText.Sanitize(thread.Path)}");
                string draft = page.ReplyDrafts.GetValueOrDefault(_id, "");
                if (!string.Equals(_written, draft, StringComparison.Ordinal))
                {
                    _written = draft;
                    _box.Text = draft;
                    _box.SelectionStart = _box.Text.Length;
                }

                if (string.Equals(page.QuoteFocus, new PrQuoteTarget.Thread(_id).FocusKey, StringComparison.Ordinal))
                {
                    // After this sync places the card: scrolled into view, then the keyboard in its box.
                    page.QuoteFocus = null;
                    _box.DispatcherQueue.TryEnqueue(() =>
                    {
                        owner.Reveal(_card);
                        _box.Focus(FocusState.Programmatic);
                    });
                }

                HostingStore store = owner._session.Hosting;
                PullRequestAction? running = page.Running;
                bool replying = running is PullRequestAction.Reply reply && reply.RootID == _id
                    || running is PullRequestAction.PendingReply pendingReply && pendingReply.RootID == _id;
                bool resolving = running is PullRequestAction.Resolve resolve && thread.State is { } current
                    && string.Equals(resolve.Thread.Id, current.Id, StringComparison.Ordinal);
                _box.IsEnabled = !replying;
                IHostingProvider? client = context.Client;
                PullRequestDetail detail = context.Detail;
                bool routes = client is not null && detail.RoutesIntoPending(client);
                string? pendingTitle = client is null ? null : detail.PendingButton(client);
                PrUi.SetTitle(_reply, routes ? PullRequestDetail.AddReviewComment : "Reply");
                ToolTipService.SetToolTip(_reply, routes ? "Add to your pending review (Ctrl+Enter)" : "Reply (Ctrl+Enter)");
                PrUi.SetSpinner(_replySpinner, replying);
                if (pendingTitle is not null)
                    PrUi.SetTitle(_pending, pendingTitle);
                _pending.Visibility = pendingTitle is null ? Visibility.Collapsed : Visibility.Visible;

                bool offers = store.Offers(HostingCapabilities.ResolveThreads);
                string? reason = detail.Threads.Value?.ResolveUnavailable;
                HostedReviewThreadState? state = thread.State;
                bool canToggle = offers && reason is null && state is not null
                    && (state.IsResolved ? state.ViewerCanUnresolve : state.ViewerCanResolve);
                _unavailable.Visibility = offers && reason is not null ? Visibility.Visible : Visibility.Collapsed;
                if (reason is not null)
                    ToolTipService.SetToolTip(_unavailable, DisplayText.Sanitize(reason));
                _resolve.Visibility = canToggle ? Visibility.Visible : Visibility.Collapsed;
                if (canToggle && state is not null)
                    PrUi.SetTitle(_resolve, PrTimelineSlots.ResolveTitle(state.IsResolved, store.Kind));
                PrUi.SetSpinner(_resolveSpinner, resolving);
                UpdateButtons();
            }

            /// <summary>The card leaves the lines: a box with the keyboard gives it back to the table.</summary>
            public void Leave()
            {
                if (_box.FocusState != FocusState.Unfocused)
                    _card.Owner._table.Focus(FocusState.Programmatic);
            }

            private void UpdateButtons()
            {
                bool idle = _card.Owner.Page.Running is null;
                _reply.IsEnabled = Text.Length > 0 && idle;
                _pending.IsEnabled = Text.Length > 0 && idle;
                _resolve.IsEnabled = idle;
            }

            private void Submit()
            {
                PrFilesTab owner = _card.Owner;
                if (Text.Length == 0 || owner.Page.Running is not null)
                    return;
                owner.Perform(new PullRequestAction.Reply(_id, Text));
            }
        }
    }

    /// <summary>
    /// The new comment box under its line (DiffComposerCellView): its title ("Comment on line 6") and the refusal of the
    /// last range asked for, the text ("Leave a comment"), then "Suggest a change" (where the host renders suggestions
    /// and every line is on the new side), Cancel, the pending review's button and Comment. The text lives with the page
    /// (InlineDraft); Comment posts it off the UI thread (PostInline).
    /// </summary>
    private sealed class ComposerCard : Card
    {
        private readonly TextBlock _title;
        private readonly TextBlock _message;
        private readonly TextBox _box;
        private readonly Button _suggest;
        private readonly Button _cancel;
        private readonly Button _review;
        private readonly Button _comment;
        private string? _written;
        private string? _suggestion;
        private bool _busy;

        public ComposerCard(PrFilesTab owner)
            : base(owner)
        {
            _title = new TextBlock { FontSize = 11, FontWeight = FontWeights.SemiBold, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
            _message = new TextBlock
            {
                FontSize = 11,
                Foreground = PaletteResources.Brush("DiffRemovedSignBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, MinHeight = 20 };
            header.Children.Add(_title);
            header.Children.Add(_message);
            _box = Box("Leave a comment", "Comment", 8, 64);
            _box.TextChanged += (_, _) =>
            {
                _written = PrUi.BoxText(_box);
                Owner.Page.InlineDraft = _written;
                UpdateButtons();
            };
            _box.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == VirtualKey.Enter && IsDown(VirtualKey.Control))
                {
                    e.Handled = true;
                    Post(pending: false);
                }
                else if (e.Key == VirtualKey.Escape)
                {
                    e.Handled = true;
                    Cancel();
                }
            };
            _suggest = PrUi.TextButton("Suggest a change");
            ToolTipService.SetToolTip(_suggest, "Insert a suggested change holding the lines");
            _suggest.Click += (_, _) => InsertSuggestion();
            _cancel = PrUi.TextButton("Cancel");
            _cancel.Click += (_, _) => Cancel();
            _review = PrUi.TextButton("Start a review");
            _review.Click += (_, _) => Post(pending: true);
            _comment = PrUi.TextButton("Comment", prominent: true);
            _comment.Click += (_, _) => Post(pending: false);
            var footer = new Grid { ColumnSpacing = 8 };
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            footer.Children.Add(_suggest);
            var trailing = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            trailing.Children.Add(_cancel);
            trailing.Children.Add(_review);
            trailing.Children.Add(_comment);
            Grid.SetColumn(trailing, 2);
            footer.Children.Add(trailing);
            var stack = new StackPanel { Spacing = 8 };
            stack.Children.Add(header);
            stack.Children.Add(_box);
            stack.Children.Add(footer);
            Box.Child = stack;
            AutomationProperties.SetName(Host, "New comment");
        }

        public void Update(PrInlineComposer composer, string? message, CardContext context)
        {
            _title.Text = ComposerTitle(composer);
            _message.Text = message is null ? "" : DisplayText.Sanitize(message);
            _message.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
            string draft = Owner.Page.InlineDraft;
            if (!string.Equals(_written, draft, StringComparison.Ordinal))
            {
                _written = draft;
                _box.Text = draft;
                _box.SelectionStart = _box.Text.Length;
            }

            IHostingProvider? client = context.Client;
            bool routes = client is not null && context.Detail.RoutesIntoPending(client);
            string commentTitle = routes ? PullRequestDetail.AddReviewComment : "Comment";
            PrUi.SetTitle(_comment, commentTitle);
            ToolTipService.SetToolTip(_comment, $"{commentTitle} (Ctrl+Enter)");
            string? reviewTitle = client is null ? null : context.Detail.PendingButton(client);
            if (reviewTitle is not null)
                PrUi.SetTitle(_review, reviewTitle);
            _review.Visibility = reviewTitle is null ? Visibility.Collapsed : Visibility.Visible;
            _suggestion = client is not null && client.Capabilities.HasFlag(HostingCapabilities.Suggestions)
                && context.Layout != PrPageLayout.Default
                && SuggestionLines(context.Section.TableRows(DiffMode.Diff), composer) is { } lines
                    ? SuggestionBlock(lines, client.Kind)
                    : null;
            _suggest.Visibility = _suggestion is null ? Visibility.Collapsed : Visibility.Visible;
            _busy = context.Busy;
            UpdateButtons();
        }

        /// <summary>The box's text field takes the keyboard (after this layout pass, once it is placed).</summary>
        public void Focus() => _box.DispatcherQueue.TryEnqueue(() => _box.Focus(FocusState.Programmatic));

        public override void Leave()
        {
            if (_box.FocusState != FocusState.Unfocused)
                Owner._table.Focus(FocusState.Programmatic);
        }

        private void UpdateButtons()
        {
            bool enabled = !_busy && PrUi.BoxText(_box).Trim().Length > 0;
            _comment.IsEnabled = enabled;
            _review.IsEnabled = enabled;
            _suggest.IsEnabled = !_busy;
        }

        private void Cancel()
        {
            Owner._composerMessage = null;
            Owner.Page.CancelInline();
            Owner.SyncThreads();
        }

        /// <summary>Comment (or the pending review's button): the text posted at the box's lines, shown at once; the box
        /// closes when the page takes it (and comes back with the text when the write fails).</summary>
        private void Post(bool pending)
        {
            PrFilesTab owner = Owner;
            string body = PrUi.BoxText(_box).Trim();
            if (body.Length == 0 || _busy || owner.Page.Running is not null || owner._detail is not { } detail
                || owner._files.FirstOrDefault(file => file.Id == owner._shownFile) is not { } file)
            {
                return;
            }

            _ = owner.Page.PostInline(body, file, detail, owner._session.PageHost, pending);
        }

        /// <summary>Inserts the suggestion block at the caret (replacing a selection) on lines of its own, as typed
        /// text.</summary>
        private void InsertSuggestion()
        {
            if (_suggestion is null || _busy)
                return;
            string text = PrUi.BoxText(_box);
            int start = Math.Clamp(_box.SelectionStart, 0, text.Length);
            int length = Math.Clamp(_box.SelectionLength, 0, text.Length - start);
            string before = text[..start];
            string block = (before.Length == 0 || before.EndsWith('\n') ? "" : "\n") + _suggestion + "\n";
            _box.Text = before + block + text[(start + length)..];
            _box.SelectionStart = start + block.Length;
            _box.Focus(FocusState.Programmatic);
        }
    }
}
