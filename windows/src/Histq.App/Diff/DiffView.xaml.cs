using System.Globalization;
using Histq.App.Detail;
using Histq.App.Editor;
using Histq.App.Graph;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Shell.Tabs;
using Histq.App.Support;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace Histq.App.Diff;

/// <summary>
/// An open file's diff in the graph's place (DiffView, DiffControlsCard and DiffContent in App/Diff/DiffView.swift at
/// fa39b0c): the controls row and the file's card. <see cref="Open"/> shows the file's header and the lines' skeleton in
/// the click's call (the spinner fades in after SpinnerDelay) and reads the diff off the UI thread (rows for every mode
/// are made there too); a newer <see cref="Open"/>, <see cref="Cancel"/> or <see cref="Release"/> cancels the read (its
/// git is killed) and its diff is never shown.
/// <para>
/// Edit (FileModeTabs and FileEditorView in App/Diff/FileEditorView.swift at 52c12c9), after Diff / Split / Full file
/// for a file the session can edit (<see cref="RepoTabSession.CanEdit"/>, or the edited file's kept text): its click
/// switches at once, the skeleton in the same frame, the text once the session read it off the UI thread
/// (<see cref="RepoTabSession.Editor"/>), in a <see cref="FileEditorView"/> kept while a diff tab shows (a diff tab
/// reads the diff again; Edit shows the same text, never read again). A file that can't be edited shows why, with Back
/// to Diff. Right after a load the text read back from the control must encode to the loaded bytes, else the file is
/// refused (mixed line endings). A dot on Edit marks unsaved text (<see cref="FileEditor.Dirty"/>). While Edit shows,
/// Save (FileEditorControlsCard: greyed while clean, saving or deleted on disk; "Saving…" while it runs; Ctrl+S too)
/// sits after Wrap Lines, and the disk notice above the card offers Reload / Keep Mine or Copy Text / Close
/// (EditorDiskNotice). A reload after a change on disk puts the new text in the kept view (caret and scroll kept).
/// Wrap Lines, Ctrl+F and Esc (find bar first) go to the editor while it shows; the diff's reads that land meanwhile are
/// dropped.
/// </para>
/// <para>
/// Diff / Split / Full file switch the rows at once (no read); the mode starts as diffDefaultMode and is kept while
/// other files open. Wrap Lines (diffWrapLines) relays the rows out; Ignore Whitespace (diffIgnoreWhitespace) reads the
/// file again with <c>-w</c>. Both are saved. Previous / Next Change scroll the lines to the change before or after the
/// one at the top. Back (and Esc, handled by the repo layout) closes the diff.
/// </para>
/// <para>
/// Find in File (its button, Ctrl+F routed here by the repo layout; DiffView.swift and DiffSearch.swift at 368befe)
/// opens the shared search bar above the file's card (<see cref="GraphSearchBar"/> over <see cref="DiffFind"/>): the
/// query's matches in the lines of the mode shown, found off the UI thread and searched again for a new load or another
/// mode, marked in the lines with the current one scrolled into view. Esc closes the bar first, then the file.
/// </para>
/// <para>
/// An image git calls binary (or whose diff has no lines) shows its versions before and after the change side by side
/// (<see cref="ImageDiffView"/>, decoded off the UI thread in the read) in the lines' place; an image Histq does not
/// decode (HEIC, past its size caps) says it has no preview.
/// </para>
/// <para>
/// A submodule (a gitlink file) shows its pointer change in the lines' place (<see cref="SubmoduleChangeCard"/>,
/// DiffView.swift 183-186 and 648-650 at d4011a0): its skeleton at once, the pointer read off the UI thread.
/// </para>
/// <para>
/// The lines' hunk buttons and line menu (<see cref="DiffTableCanvas.ApplyRequested"/>; RepoSession.apply at fa39b0c)
/// stage, unstage or discard a working tree file's lines, or revert a commit's lines into the working tree, through the
/// session (<see cref="RepoTabSession.ApplyLinesAsync"/>). Discard and Revert ask first with the Mac's texts. While the
/// write runs the buttons are disabled; after it, a working tree file's diff is read again quietly (the rows stay until
/// the new ones replace them, with the rows on screen kept in place), since its status entry may not change ("MM" stays
/// "MM").
/// </para>
/// <para>
/// A file over the size limit offers Load Anyway, which reads it past the limit until another file opens; a diff read
/// with whitespace ignored that has no change offers Show Whitespace Changes (DiffView.swift 622-636 at d4ecc67). The
/// lines and the editor follow the code font size live (View › Zoom In / Zoom Out / Actual Size, Settings), until the
/// view is released.
/// </para>
/// </summary>
public sealed partial class DiffView : UserControl
{
    private const string FindGlyph = "\uE721";
    private const string PreviousGlyph = "";
    private const string NextGlyph = "";
    private const string WrapGlyph = "";
    private const string CloseGlyph = "";
    private const string WarningGlyph = "";
    private const string NoticeGlyph = "";
    private const string DeletedGlyph = "\uE74D";

    private readonly RepoTabSession _session;
    private readonly WindowManager _manager;
    private readonly Button[] _modeButtons = new Button[3];
    private readonly Button _find;
    private readonly Button _previous;
    private readonly Button _next;
    private readonly Button _whitespace;
    private readonly Button _wrap;
    private readonly Border _switchGap = new() { Width = 4 };
    private readonly Button _edit;
    private readonly Ellipse _editDot;
    private readonly Button _save;

    /// <summary>Back (the round close button): back to the graph, or the pane's close in Stacked and Columns.</summary>
    private readonly Button _close;
    private readonly DispatcherQueueTimer _spinnerTimer;
    private readonly Brush _selectedFill;
    private readonly Brush _none = new SolidColorBrush(Colors.Transparent);

    /// <summary>Find in file: its model and its bar (the graph's bar, over the lines).</summary>
    private readonly DiffFind _search;
    private readonly GraphSearchBar _findBar;

    private FileTarget? _target;
    private FileDiffDetail? _detail;
    private DiffMode _mode;
    private bool _wraps;
    private bool _ignoresWhitespace;

    /// <summary>The read of the diff being loaded; cancelled by the next call.</summary>
    private CancellationTokenSource? _read;

    /// <summary>New for each call: an older read's diff is dropped.</summary>
    private int _token;

    private bool _released;

    /// <summary>The open file is a commit's the user can revert lines of (not a stash's nor a compare's).</summary>
    private bool _reverts;

    /// <summary>Load Anyway was pressed: the open file is read past the size limit (until another file opens).</summary>
    private bool _ignoresSizeLimit;

    /// <summary>What the notice's button does now (Back to Diff, Load Anyway, Show Whitespace Changes).</summary>
    private Action? _noticeAction;

    /// <summary>The code font size followed live (<see cref="WindowManager.PreferenceChanged"/>, on the write worker).</summary>
    private readonly Action<PrefKey> _onPreference;
    private readonly DispatcherQueue _dispatcher;

    /// <summary>A hunk or line write runs: the lines' buttons stay disabled until it ended and the diff read after it
    /// shows (no load that lands meanwhile enables them).</summary>
    private bool _lineWrite;

    /// <summary>The Edit tab shows (the session's editor of the open file): the diff is not read.</summary>
    private bool _editing;

    /// <summary>The editor's text, its file and the session's load it holds (<see cref="FileEditor.LoadId"/>); null for
    /// none.</summary>
    private FileEditorView? _editor;

    /// <summary>A submodule's pointer change card, made the first time one shows (in the lines' place).</summary>
    private SubmoduleChangeCard? _submodule;
    private string? _editorPath;
    private int _editorLoadId;

    internal DiffView(RepoTabSession session, WindowManager manager)
    {
        _session = session;
        _manager = manager;
        InitializeComponent();
        _search = new DiffFind(this, DispatcherQueue.GetForCurrentThread());
        _search.Changed += ShowFindSwitch;
        _findBar = new GraphSearchBar(_search, Table);
        FindHost.Child = _findBar;
        _selectedFill = new SolidColorBrush(PaletteResources.Color("SelectedFillColor"));
        _mode = DiffModes.Parse(manager.Preferences.Get<string>(PrefKey.DiffDefaultMode));
        _wraps = manager.Preferences.Get<bool>(PrefKey.DiffWrapLines);
        _ignoresWhitespace = manager.Preferences.Get<bool>(PrefKey.DiffIgnoreWhitespace);
        Table.CodeFontSize = manager.Preferences.Get<double>(PrefKey.CodeFontSize);
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _onPreference = OnPreferenceChanged;
        WindowManager.PreferenceChanged += _onPreference;
        Table.ApplyRequested += (action, lines, file) => _ = ApplyAsync(action, lines, file);

        foreach (DiffMode mode in new[] { DiffMode.Diff, DiffMode.Split, DiffMode.Full })
        {
            string title = DiffModes.Title(mode);
            var button = new Button
            {
                Content = title,
                Height = 28,
                MinWidth = 52,
                Padding = new Thickness(12, 0, 12, 0),
                FontSize = 13,
                CornerRadius = new CornerRadius(14),
            };
            TabStrip.StyleButton(button, _none, PaletteResources.Brush("HoverFillBrush"),
                PaletteResources.Brush("PressedFillBrush"));
            AutomationProperties.SetName(button, title);
            button.Click += (_, _) => PickMode(mode);
            _modeButtons[(int)mode] = button;
            ModeButtons.Children.Add(button);
        }

        // Edit is not a DiffMode (that feeds the default view setting): a tab of its own, with a dot while edited.
        _editDot = new Ellipse
        {
            Width = 6,
            Height = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Fill = PaletteResources.Brush("TabTitleBrush"),
            Visibility = Visibility.Collapsed,
        };
        var editTitle = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        editTitle.Children.Add(new TextBlock { Text = "Edit", VerticalAlignment = VerticalAlignment.Center });
        editTitle.Children.Add(_editDot);
        _edit = new Button
        {
            Content = editTitle,
            Height = 28,
            MinWidth = 52,
            Padding = new Thickness(12, 0, 12, 0),
            FontSize = 13,
            CornerRadius = new CornerRadius(14),
            Visibility = Visibility.Collapsed,
        };
        TabStrip.StyleButton(_edit, _none, PaletteResources.Brush("HoverFillBrush"),
            PaletteResources.Brush("PressedFillBrush"));
        _edit.Click += (_, _) => _session.OpenEditor();
        ModeButtons.Children.Add(_edit);
        NoticeBack.Click += (_, _) => _noticeAction?.Invoke();
        _session.EditorChanged += OnEditorChanged;

        _find = FilesCard.HeaderButton(FindGlyph, "Find in File (Ctrl+F)", 0);
        _find.Click += (_, _) =>
        {
            if (_findBar.IsOpen)
                _findBar.Close();
            else
                OpenFind();
        };
        _previous = FilesCard.HeaderButton(PreviousGlyph, "Previous Change", 0);
        _next = FilesCard.HeaderButton(NextGlyph, "Next Change", 0);
        _whitespace = FilesCard.HeaderButton("", "Ignore Whitespace Changes", 0);
        // Segoe Fluent Icons has no pilcrow: the sign itself, as on the Mac (paragraphsign).
        _whitespace.Content = new TextBlock { Text = "¶", FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        _wrap = FilesCard.HeaderButton(WrapGlyph, "Wrap Lines", 0);
        _previous.Click += (_, _) => Table.Jump(DiffJumpDirection.Previous);
        _next.Click += (_, _) => Table.Jump(DiffJumpDirection.Next);
        _whitespace.Click += (_, _) => SetIgnoresWhitespace(!_ignoresWhitespace);
        _wrap.Click += (_, _) => SetWraps(!_wraps);
        _save = new Button
        {
            Content = "Save",
            Height = 28,
            Padding = new Thickness(12, 0, 12, 0),
            FontSize = 13,
            CornerRadius = new CornerRadius(14),
            Background = PaletteResources.Brush("BrandAccentBrush"),
            Foreground = new SolidColorBrush(PaletteResources.Color("OnAccentColor")),
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetName(_save, "Save");
        _save.Click += (_, _) => _ = _session.SaveEditorAsync();
        DiskFirstButton.Click += (_, _) =>
        {
            if (_session.Editor?.DiskChange == EditorDiskChange.Deleted)
                _session.CopyEditorText();
            else
                _session.ReloadEditor();
        };
        DiskSecondButton.Click += (_, _) =>
        {
            if (_session.Editor?.DiskChange == EditorDiskChange.Deleted)
            {
                // The file is gone, so the leave prompt's Save could not write it: the text is dropped without asking
                // (Copy Text sits beside Close), then the diff closes. The Mac's Close asks first at 52c12c9.
                _session.DropEditor();
                CloseRequested?.Invoke();
            }
            else
                _ = _session.KeepMineAsync();
        };
        ActionButtons.Children.Add(_find);
        ActionButtons.Children.Add(_previous);
        ActionButtons.Children.Add(_next);
        // The whitespace and wrap switches are a group of their own, a little apart (DiffControlsCard: 16 vs 12).
        ActionButtons.Children.Add(_switchGap);
        ActionButtons.Children.Add(_whitespace);
        ActionButtons.Children.Add(_wrap);
        ActionButtons.Children.Add(_save);

        _close = FilesCard.HeaderButton(CloseGlyph, "Back to the graph", 0);
        _close.Width = 28;
        _close.Height = 28;
        _close.CornerRadius = new CornerRadius(14);
        _close.HorizontalAlignment = HorizontalAlignment.Center;
        ToolTipService.SetToolTip(_close, "Back to the Graph (Esc)");
        _close.Click += (_, _) => CloseRequested?.Invoke();
        CloseCard.Child = _close;

        Spinner.OpacityTransition = new ScalarTransition
        {
            Duration = PaletteResources.TimeSpan("MotionStandardDuration"),
        };
        _spinnerTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _spinnerTimer.Interval = PaletteResources.TimeSpan("SpinnerDelay");
        _spinnerTimer.IsRepeating = false;
        _spinnerTimer.Tick += (_, _) => ShowSpinner();
        ShowControls();
    }

    /// <summary>Back was clicked: the repo layout closes the diff.</summary>
    internal event Action? CloseRequested;

    /// <summary>
    /// The close button's name as the layout preset has it (DiffView.swift closesPane at d4ecc67): Stacked (not opened
    /// from a tool) and Columns show the graph beside the diff, so the button closes the diff's pane ("Close the
    /// diff"); else it goes back to the graph. The repo layout sets it with each placement. Its action stays the same.
    /// </summary>
    internal void SetClosesPane(bool closesPane)
    {
        string name = closesPane ? "Close the diff" : "Back to the graph";
        if (string.Equals(AutomationProperties.GetName(_close), name, StringComparison.Ordinal))
            return;
        AutomationProperties.SetName(_close, name);
        ToolTipService.SetToolTip(_close, closesPane ? "Close the diff (Esc)" : "Back to the Graph (Esc)");
    }

    /// <summary>Whether a file target is a commit's diff whose lines can be reverted into the working tree (the repo
    /// layout's answer: the graph's selected commit, as RepoSession.revertsCommitHunks); none: never.</summary>
    internal Func<FileTarget, bool>? RevertsCommit { get; set; }

    /// <summary>The file shown; null before the first.</summary>
    internal FileTarget? Target => _target;

    /// <summary>The lines' canvas (its focus, the probes).</summary>
    internal DiffTableCanvas Lines => Table;

    /// <summary>The find bar shows (the editor's while the Edit tab shows).</summary>
    internal bool IsFindOpen => _editing ? _editor?.IsFindOpen == true : _findBar.IsOpen;

    /// <summary>The find bar (Ctrl+F's target while the diff shows; the probes' -HistqFind).</summary>
    internal GraphSearchBar FindBar => _findBar;

    /// <summary>The rows find in file searches: the loaded diff's sections and the mode shown; null without lines.</summary>
    internal (FileDiffDetail Detail, DiffMode Mode)? FindRows =>
        _detail is { Content: FileDiffContent.Sections } detail ? (detail, _mode) : null;

    /// <summary>Ctrl+F, the Find in File button: opens the bar (or, while open, focuses it again); the editor's while
    /// the Edit tab shows.</summary>
    internal void OpenFind()
    {
        if (_editing)
            _editor?.OpenFind();
        else
            _findBar.Open();
    }

    /// <summary>Esc: closes the find bar; the lines (or the editor's text) get the keyboard back.</summary>
    internal void CloseFind()
    {
        if (_editing)
            _editor?.CloseFind();
        else
            _findBar.Close();
    }

    /// <summary>Find in file's result for the lines (null: none); <paramref name="reveal"/> scrolls its current match
    /// into view.</summary>
    internal void ShowFound(DiffFound? found, bool reveal)
    {
        Table.SetFound(found);
        if (reveal && found is { Current: >= 0 } shown && shown.Current < shown.Matches.Length)
            Table.Reveal(shown.Matches[shown.Current]);
    }

    /// <summary>
    /// Shows <paramref name="target"/>: its header and the lines' skeleton now, the spinner after SpinnerDelay, its diff
    /// once read off the UI thread (cancelled by the next call). UI thread.
    /// </summary>
    internal void Open(FileTarget target)
    {
        _target = target;
        _ignoresSizeLimit = false;
        _reverts = target.Wip is null && target.Compare is null && RevertsCommit?.Invoke(target) == true;
        ShowHeader(target);
        // The edited file with its Edit tab showing (Edit File, a row of the same file again): its editor, no diff read.
        if (_session.Editor is { ShowsEditor: true } && _session.IsEditedFile(target))
        {
            OnEditorChanged();
            return;
        }

        ExitEditor();
        Load(target);
    }

    /// <summary>The open file read again quietly (its status entry changed on the same side): what shows stays until the
    /// new diff replaces it at the same scroll. UI thread.</summary>
    internal void Reload()
    {
        if (_target is { } target)
            Load(target, quiet: true);
    }

    /// <summary>Nothing is shown any more (the diff closed): the read in flight is cancelled, the spinner stops and the
    /// lines are dropped. UI thread.</summary>
    internal void Cancel()
    {
        _token++;
        CancelRead();
        StopSpinner();
        ExitEditor();
        DropEditorView();
        // The file's search closes with it (the lines go too, so they do not take the keyboard).
        _findBar.Close(focusBack: false);
        _detail = null;
        EndLineWriteBusy();
        Table.Show(null, _mode, _wraps);
        HideImages();
        HideSubmodule();
    }

    /// <summary>A diff (or its notice) shows, or none does: the lines' buttons come back, unless a line write still runs.</summary>
    private void EndLineWriteBusy()
    {
        if (!_lineWrite)
            Table.IsApplying = false;
    }

    /// <summary>The view is gone for good: no read is shown any more, the timer stops and the canvases are released.</summary>
    internal void Release()
    {
        _released = true;
        WindowManager.PreferenceChanged -= _onPreference;
        _session.EditorChanged -= OnEditorChanged;
        Cancel();
        _findBar.Release();
        Table.Release();
        Images.Release();
    }

    /// <summary>The submodule's pointer change card in the lines' place, made the first time (its skeleton at once
    /// unless <paramref name="quiet"/>, its read off the UI thread).</summary>
    private void ShowSubmodule(FileTarget target, bool quiet)
    {
        if (_submodule is null)
        {
            _submodule = new SubmoduleChangeCard(_session, _manager);
            if (Table.Parent is Panel lines)
                lines.Children.Add(_submodule);
        }

        _submodule.Visibility = Visibility.Visible;
        _submodule.Show(target, quiet);
    }

    /// <summary>The submodule card goes (its read dropped): another file, a notice or nothing shows.</summary>
    private void HideSubmodule()
    {
        if (_submodule is not { } card)
            return;
        card.Cancel();
        card.Visibility = Visibility.Collapsed;
    }

    /// <summary>The skeleton now and the read of <paramref name="target"/>'s diff off the UI thread;
    /// <paramref name="quiet"/> (a read again after a write) keeps what shows until the new diff replaces it at the same
    /// scroll.</summary>
    private void Load(FileTarget target, bool quiet = false)
    {
        // Under the editor the diff is not read (a diff tab reads it again).
        if (_editing)
            return;
        int token = ++_token;
        CancelRead();
        if (!quiet)
        {
            _detail = null;
            Table.Show(null, _mode, _wraps);
            HideImages();
            HideSubmodule();
            PlaceholderNow();
        }

        var cancel = new CancellationTokenSource();
        _read = cancel;
        // Taken here: a quick reselect disposes the source before the read below may start.
        CancellationToken ct = cancel.Token;
        DispatcherQueue dispatcher = DispatcherQueue;
        RepoTabSession session = _session;
        bool ignoresWhitespace = _ignoresWhitespace;
        bool ignoresSizeLimit = _ignoresSizeLimit;
        _ = Task.Run(async () =>
        {
            FileDiffDetail? detail = null;
            string? failure = null;
            try
            {
                detail = await session.ReadFileDiffAsync(target, ignoresWhitespace, ct, ignoresSizeLimit)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Another file, or the view is gone: nothing to show.
                return;
            }
            catch (GitError error)
            {
                failure = string.IsNullOrWhiteSpace(error.StderrTail) ? "git failed." : error.StderrTail;
            }
            catch (Exception error)
            {
                CrashLog.Recovered("DiffView (diff not read)", error);
                failure = error.Message;
            }

            dispatcher.TryEnqueue(() =>
            {
                if (token != _token || _released)
                    return;
                _read = null;
                cancel.Dispose();
                if (detail is not null)
                    ShowDetail(detail, keepScroll: quiet);
                else
                    ShowNotice(WarningGlyph, "Histq couldn't read the diff: " + DisplayText.Sanitize(failure));
            });
        }, CancellationToken.None);
    }

    /// <summary>The loaded diff: its lines in the mode shown (at the old scroll with <paramref name="keepScroll"/>), or
    /// the notice that says why there are none.</summary>
    private void ShowDetail(FileDiffDetail detail, bool keepScroll = false)
    {
        _detail = detail;
        EndLineWriteBusy();
        HidePlaceholder();
        if (detail.Content != FileDiffContent.Submodule)
            HideSubmodule();
        switch (detail.Content)
        {
            case FileDiffContent.Sections:
                CultureInfo culture = CultureInfo.CurrentCulture;
                AddedText.Text = "+" + detail.Additions.ToString(culture);
                RemovedText.Text = "−" + detail.Deletions.ToString(culture);
                AutomationProperties.SetName(
                    CountsPanel,
                    detail.Additions.ToString(culture) + " added, " + detail.Deletions.ToString(culture) + " removed");
                CountsPanel.Visibility = Visibility.Visible;
                NoticePanel.Visibility = Visibility.Collapsed;
                HideImages();
                Table.Show(detail.Sections[0], _mode, _wraps, Actions(detail, _mode), keepScroll);
                break;
            case FileDiffContent.Images when detail.Images is [var side, ..]:
                CountsPanel.Visibility = Visibility.Collapsed;
                NoticePanel.Visibility = Visibility.Collapsed;
                Table.Show(null, _mode, _wraps);
                Images.Show(side);
                Images.Visibility = Visibility.Visible;
                break;
            case FileDiffContent.Images or FileDiffContent.NoPreview:
                ShowNotice(NoticeGlyph, "This image has no preview: Histq shows PNG, JPEG, GIF, WebP, BMP, TIFF and ICO "
                    + "images of up to " + ImageDecode.MaxSide.ToString("N0", CultureInfo.CurrentCulture) + " × "
                    + ImageDecode.MaxSide.ToString("N0", CultureInfo.CurrentCulture) + " pixels and "
                    + FileListView.FormatLimit(RepoTabSession.FileSizeLimit) + ".");
                break;
            case FileDiffContent.Binary:
                ShowNotice(NoticeGlyph, "Histq does not show the contents of binary files.");
                break;
            case FileDiffContent.TooLarge:
                ShowNotice(NoticeGlyph, "This file is " + FileListView.FormatSize(detail.Size) + ", over the "
                    + FileListView.FormatLimit(RepoTabSession.FileSizeLimit) + " Histq shows at once.",
                    "Load Anyway", LoadAnyway);
                break;
            case FileDiffContent.SizeUnknown:
                ShowNotice(NoticeGlyph, "Histq couldn't tell this file's size, so it does not show its diff.");
                break;
            case FileDiffContent.Submodule when _target is { } target:
                CountsPanel.Visibility = Visibility.Collapsed;
                NoticePanel.Visibility = Visibility.Collapsed;
                Table.Show(null, _mode, _wraps);
                HideImages();
                ShowSubmodule(target, quiet: keepScroll);
                break;
            case FileDiffContent.Unchanged when detail.IgnoresWhitespace:
                ShowNotice(NoticeGlyph, "Only whitespace changed in this file.", "Show Whitespace Changes",
                    () => SetIgnoresWhitespace(false));
                break;
            default:
                ShowNotice(NoticeGlyph, detail.IgnoresWhitespace
                    ? "Only whitespace changed in this file."
                    : "This file has no changes to show.");
                break;
        }

        ShowControls();
        // New rows (a load): the open search reads them again.
        _search.ContentChanged();
    }

    /// <summary>Load Anyway: the open file read again past the size limit (its skeleton first), until another file
    /// opens (RepoSession.loadFileAnyway at d4ecc67).</summary>
    private void LoadAnyway()
    {
        if (_released || _target is not { } target)
            return;
        _ignoresSizeLimit = true;
        Load(target);
    }

    /// <summary>A notice instead of lines (the counts hidden), with a button titled <paramref name="action"/> that
    /// runs <paramref name="run"/> (none without one).</summary>
    private void ShowNotice(string glyph, string message, string? action = null, Action? run = null)
    {
        EndLineWriteBusy();
        HidePlaceholder();
        HideSubmodule();
        Table.Show(null, _mode, _wraps);
        HideImages();
        CountsPanel.Visibility = Visibility.Collapsed;
        NoticeIcon.Glyph = glyph;
        NoticeText.Text = message;
        ShowNoticeButton(action, run);
        NoticePanel.Visibility = Visibility.Visible;
        ShowControls();
    }

    /// <summary>The notice's button titled <paramref name="title"/>, running <paramref name="run"/>; hidden for
    /// none.</summary>
    private void ShowNoticeButton(string? title, Action? run)
    {
        _noticeAction = title is null ? null : run;
        NoticeBack.Visibility = title is null ? Visibility.Collapsed : Visibility.Visible;
        if (title is null)
            return;
        NoticeBack.Content = title;
        AutomationProperties.SetName(NoticeBack, title);
    }

    /// <summary>Settings, the palette, the AI chat or View › Zoom changed the code font size: the lines and the editor
    /// take it at once. Runs on the write worker; read there, applied on the UI thread.</summary>
    private void OnPreferenceChanged(PrefKey key)
    {
        if (_released || key != PrefKey.CodeFontSize)
            return;
        double size = _manager.Preferences.Get<double>(PrefKey.CodeFontSize);
        _dispatcher.TryEnqueue(() =>
        {
            if (_released)
                return;
            Table.CodeFontSize = size;
            if (_editor is { } editor)
                editor.CodeFontSize = size;
        });
    }

    /// <summary>The header: the status glyph in its colour, "folder / name" (the folder dimmed; sanitized here), the
    /// full path (a rename's old path too) in the tooltip and the name in UI Automation; the counts' skeleton.</summary>
    private void ShowHeader(FileTarget target)
    {
        FileChange file = target.File;
        KindIcon.Glyph = FileRowView.Glyph(file.Kind);
        KindIcon.Foreground = FileRowView.Tint(file.Kind);
        PathText.Inlines.Clear();
        if (file.Folder.Length > 0)
        {
            PathText.Inlines.Add(new Run
            {
                Text = DisplayText.Sanitize(file.Folder.Replace("/", " / ", StringComparison.Ordinal)) + " / ",
                Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
            });
        }

        PathText.Inlines.Add(new Run { Text = DisplayText.Sanitize(file.Name) });
        string full = file.OriginalPath is { } original ? original + " → " + file.Path : file.Path;
        ToolTipService.SetToolTip(PathText, DisplayText.Sanitize(full));
        AutomationProperties.SetName(PathText, DisplayText.ForAutomation(file.KindName + ": " + full));
    }

    /// <summary>A diff tab: over the editor, the diff of <paramref name="mode"/> is read again (the editor and its text
    /// stay); else the rows switch at once.</summary>
    private void PickMode(DiffMode mode)
    {
        if (!_editing)
        {
            SetMode(mode);
            return;
        }

        _mode = mode;
        _session.ShowDiffUnderEditor();
        // The session's change left the editor (OnEditorChanged); without one, leave it here.
        if (_editing)
            LeaveEditor();
    }

    private void SetMode(DiffMode mode)
    {
        if (mode == _mode)
            return;
        _mode = mode;
        if (_detail is { Content: FileDiffContent.Sections } detail)
            Table.Show(detail.Sections[0], mode, _wraps, Actions(detail, mode));
        ShowControls();
        // Other rows: the open search reads them again.
        _search.ContentChanged();
    }

    /// <summary>Wrap Lines: saved, and the rows laid out again at once.</summary>
    private void SetWraps(bool wraps)
    {
        _wraps = wraps;
        _ = _manager.SetPreference(PrefKey.DiffWrapLines, wraps);
        if (_editor is { } editor)
            editor.Wraps = wraps;
        if (_detail is { Content: FileDiffContent.Sections } detail)
            Table.Show(detail.Sections[0], _mode, wraps, Actions(detail, _mode));
        ShowControls();
    }

    /// <summary>Ignore Whitespace: saved, and the open file read again with or without <c>-w</c>.</summary>
    private void SetIgnoresWhitespace(bool ignores)
    {
        _ignoresWhitespace = ignores;
        _ = _manager.SetPreference(PrefKey.DiffIgnoreWhitespace, ignores);
        ShowControls();
        if (_target is { } target)
            Load(target);
    }

    /// <summary>The hunk and line actions of <paramref name="detail"/>'s card in <paramref name="mode"/>: none for a diff
    /// read with whitespace ignored.</summary>
    private PatchBuilder.Action[] Actions(FileDiffDetail detail, DiffMode mode) =>
        DiffHunkActions.For(detail.Sections[0], mode, detail.IgnoresWhitespace, _reverts);

    /// <summary>
    /// A hunk button or a line menu item (RepoSession.apply at fa39b0c): Discard and Revert ask first (the Mac's texts),
    /// then the session writes <paramref name="lines"/> of <paramref name="file"/> (the diff shown when it was clicked)
    /// with the buttons disabled; afterwards a working tree file's diff, if it still shows, is read again quietly, and a
    /// commit's (unchanged by a revert) only drops its selection. UI thread.
    /// </summary>
    private async Task ApplyAsync(PatchBuilder.Action action, IReadOnlyCollection<DiffLineID> lines, FileDiff file)
    {
        try
        {
            if (_released || Table.IsApplying || _target is not { } target)
                return;
            int count = DiffHunkActions.ChangedCount(file, lines);
            if (count == 0)
                return;
            string what = DiffHunkActions.LineCount(count, lower: true);
            string name = file.Path[(file.Path.LastIndexOf('/') + 1)..];
            bool asked = action switch
            {
                PatchBuilder.Action.Discard => await AskAsync(
                    new DialogText($"Discard {what} of ").Code(name).Text("?"), "This cannot be undone.", "Discard"),
                PatchBuilder.Action.Revert => await AskAsync(
                    new DialogText($"Revert {what} of ").Code(name).Text("?"),
                    "The working tree gets these lines back as they were before the commit.", "Revert"),
                _ => true,
            };
            // Another file opened (or the view went) while the dialog was up: nothing is written.
            if (!asked || _released || !ReferenceEquals(_target, target) || Table.IsApplying)
                return;
            Table.IsApplying = true;
            _lineWrite = true;
            bool reload = false;
            try
            {
                await _session.ApplyLinesAsync(action, file, lines);
                // Still showing that file (not closed, not another one): a working tree file's diff is read again, and
                // its buttons come back with the new rows.
                reload = !_released && ReferenceEquals(_target, target) && _detail is not null && target.Wip is not null;
            }
            finally
            {
                _lineWrite = false;
                if (!reload)
                    Table.IsApplying = false;
            }

            if (reload)
                Load(target, quiet: true);
            else if (!_released && ReferenceEquals(_target, target))
                Table.ClearSelection();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Diff line action (not run)", error);
        }
    }

    private async Task<bool> AskAsync(DialogText title, string message, string button) =>
        XamlRoot is { } root && await ConfirmDialog.AskAsync(root, title, message, button);

    /// <summary>The mode tabs' selection, the switches' state and names, and the jumps (lines only).</summary>
    private void ShowControls()
    {
        for (int i = 0; i < _modeButtons.Length; i++)
            _modeButtons[i].Background = !_editing && i == (int)_mode ? _selectedFill : _none;
        ShowEditTab();
        // The editor's controls are Wrap Lines and Back (Ctrl+F opens its own find bar).
        Visibility diffOnly = _editing ? Visibility.Collapsed : Visibility.Visible;
        _find.Visibility = diffOnly;
        _previous.Visibility = diffOnly;
        _next.Visibility = diffOnly;
        _switchGap.Visibility = diffOnly;
        _whitespace.Visibility = diffOnly;
        bool lines = _detail is { Content: FileDiffContent.Sections };
        _previous.IsEnabled = lines;
        _next.IsEnabled = lines;
        ShowFindSwitch();
        ShowSwitch(_whitespace, _ignoresWhitespace,
            _ignoresWhitespace ? "Show Whitespace Changes" : "Ignore Whitespace Changes");
        ShowSwitch(_wrap, _wraps, _wraps ? "Don't Wrap Lines" : "Wrap Lines");
        ShowSaveAndNotice();
    }

    /// <summary>While the Edit tab shows its text: Save (enabled while unsaved, not saving and not deleted on disk) and
    /// the disk notice of its change, disabled while a save runs.</summary>
    private void ShowSaveAndNotice()
    {
        FileEditor? editor = _editing ? _session.Editor : null;
        bool text = editor is { Content: EditorContent.Text };
        _save.Visibility = text ? Visibility.Visible : Visibility.Collapsed;
        EditorDiskChange? change = text ? editor!.DiskChange : null;
        bool saving = editor is { Saving: true };
        if (text)
        {
            _save.Content = saving ? "Saving…" : "Save";
            _save.IsEnabled = editor!.Dirty && !saving && change != EditorDiskChange.Deleted;
            ToolTipService.SetToolTip(_save, change == EditorDiskChange.Deleted
                ? "The file was deleted on disk: copy the text to keep it"
                : "Save the file (Ctrl+S); it is not staged");
        }

        DiskNotice.Visibility = change is null ? Visibility.Collapsed : Visibility.Visible;
        if (change is not { } shown)
            return;
        bool deleted = shown == EditorDiskChange.Deleted;
        DiskNoticeIcon.Glyph = deleted ? DeletedGlyph : WarningGlyph;
        DiskNoticeIcon.Foreground = PaletteResources.Brush(deleted ? "DiffRemovedSignBrush" : "BrandAccentBrush");
        DiskNoticeText.Text = deleted
            ? "This file was deleted on disk. Saving won't create it again."
            : "This file changed on disk since it was opened or saved.";
        DiskFirstButton.Content = deleted ? "Copy Text" : "Reload";
        DiskSecondButton.Content = deleted ? "Close" : "Keep Mine";
        ToolTipService.SetToolTip(DiskFirstButton, deleted
            ? "Copy the editor's text to the clipboard"
            : "Read the file again; your unsaved changes are lost");
        ToolTipService.SetToolTip(DiskSecondButton, deleted
            ? "Close the editor"
            : "Save your text over the change on disk");
        DiskFirstButton.IsEnabled = !saving;
        DiskSecondButton.IsEnabled = !saving;
    }

    /// <summary>The Find in File switch's state as last shown; null before the first.</summary>
    private bool? _findShownOpen;

    /// <summary>Find in File shows on while its bar is open; only a real change is set (the model's every result calls
    /// it).</summary>
    private void ShowFindSwitch()
    {
        bool open = _findBar.IsOpen;
        if (_findShownOpen == open)
            return;
        _findShownOpen = open;
        ShowSwitch(_find, open, open ? "Close Find in File" : "Find in File (Ctrl+F)");
    }

    /// <summary>The image panes hide and drop their bitmaps.</summary>
    private void HideImages()
    {
        if (Images.Visibility == Visibility.Visible)
            Images.Visibility = Visibility.Collapsed;
        Images.Clear();
    }

    /// <summary>A switch on shows the selected fill and the accent colour; its name says what a click does.</summary>
    private void ShowSwitch(Button button, bool on, string name)
    {
        button.Background = on ? _selectedFill : _none;
        button.Foreground = on ? PaletteResources.Brush("BrandAccentBrush") : PaletteResources.Brush("TabTitleBrush");
        AutomationProperties.SetName(button, name);
        ToolTipService.SetToolTip(button, name);
    }

    // Editor

    /// <summary>
    /// The session's editor changed (opened, loaded, edited, a tab picked, dropped): dropped, its text goes (another
    /// file or none opens next); the open file's, the Edit tab shows its state, or a diff tab leaves it (the diff read
    /// again). Another file's editor waits for <see cref="Open"/>. UI thread.
    /// </summary>
    private void OnEditorChanged()
    {
        if (_released)
            return;
        FileEditor? editor = _session.Editor;
        if (editor is null)
        {
            DropEditorView();
            ExitEditor();
            ShowControls();
            return;
        }

        if (_target is not { } target || !_session.IsEditedFile(target))
            return;
        if (editor.Content is not EditorContent.Text)
            DropEditorView();
        if (editor.ShowsEditor)
            EnterEditor(editor);
        else if (_editing)
            LeaveEditor();
        else
            ShowControls();
    }

    /// <summary>The Edit tab shows <paramref name="editor"/>: the diff's read stops and its lines, images and search
    /// hide; then the skeleton (the spinner after SpinnerDelay), the text, or the refusal with Back to Diff.</summary>
    private void EnterEditor(FileEditor editor)
    {
        if (!_editing)
        {
            _editing = true;
            _token++;
            CancelRead();
            _findBar.Close(focusBack: false);
            Table.Visibility = Visibility.Collapsed;
            HideImages();
            CountsPanel.Visibility = Visibility.Collapsed;
            CountsSkeleton.Visibility = Visibility.Collapsed;
        }

        switch (editor.Content)
        {
            case EditorContent.Text text:
                // Refused right after the load: the session's change showed the notice.
                if (!ShowEditorText(editor, text))
                    return;
                break;
            case EditorContent.Refused refused:
                EditorHost.Visibility = Visibility.Collapsed;
                HidePlaceholder();
                ShowEditorNotice(refused);
                break;
            default:
                EditorHost.Visibility = Visibility.Collapsed;
                NoticePanel.Visibility = Visibility.Collapsed;
                if (Placeholder.Visibility != Visibility.Visible)
                {
                    Placeholder.Visibility = Visibility.Visible;
                    StopSpinner();
                    _spinnerTimer.Start();
                }

                break;
        }

        ShowControls();
    }

    /// <summary>
    /// The editor's text: the kept view of this load, the kept view of the same file given a reload's text (after a
    /// change on disk), or a new one given the loaded text; the text read back from the control must encode (the
    /// file's BOM and line ending) to the loaded bytes, else the file is refused (mixed line endings) and false is
    /// returned. A new view takes the keyboard.
    /// </summary>
    private bool ShowEditorText(FileEditor editor, EditorContent.Text text)
    {
        NoticePanel.Visibility = Visibility.Collapsed;
        HidePlaceholder();
        if (_editor is null || _editorLoadId != editor.LoadId)
        {
            FileEditorView view;
            bool reload = _editor is not null && string.Equals(_editorPath, editor.Path, StringComparison.Ordinal);
            if (reload)
            {
                view = _editor!;
            }
            else
            {
                DropEditorView();
                // The size of now (the view reads it once; a later change comes through OnPreferenceChanged).
                view = new FileEditorView(editor.Path, _manager)
                {
                    Wraps = _wraps,
                    CodeFontSize = _manager.Preferences.Get<double>(PrefKey.CodeFontSize),
                };
                view.TextEdited += _session.MarkEditorEdited;
                view.SaveRequested += SaveFromEditor;
                _editor = view;
                _editorPath = editor.Path;
                EditorHost.Child = view;
                EditorHost.Visibility = Visibility.Visible;
            }

            _editorLoadId = editor.LoadId;
            _session.AttachEditorView(view, editor.LoadId);
            view.SetText(text.Codec.Text);
            if (!text.Codec.Encode(view.GetLfText()).AsSpan().SequenceEqual(text.Data))
            {
                _session.RefuseEditor(editor.LoadId, EditorRefusal.MixedEndings);
                return false;
            }

            if (!reload)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_released && _editing && ReferenceEquals(_editor, view))
                        view.Text.Focus(FocusState.Programmatic);
                });
            }
        }

        EditorHost.Visibility = Visibility.Visible;
        return true;
    }

    /// <summary>Why the file can't be edited (FileEditorView's notice), with Back to Diff.</summary>
    private void ShowEditorNotice(EditorContent.Refused refused)
    {
        CountsPanel.Visibility = Visibility.Collapsed;
        NoticeIcon.Glyph = refused.Kind is EditorRefusal.TooLarge or EditorRefusal.Binary or EditorRefusal.Missing
            or EditorRefusal.Symlink or EditorRefusal.Image
            ? NoticeGlyph
            : WarningGlyph;
        NoticeText.Text = DisplayText.Sanitize(refused.Message);
        ShowNoticeButton("Back to Diff", _session.ShowDiffUnderEditor);
        NoticePanel.Visibility = Visibility.Visible;
    }

    /// <summary>A diff tab over the editor: the editor's content hides (its view kept) and the diff is read again.</summary>
    private void LeaveEditor()
    {
        ExitEditor();
        if (_target is { } target)
            Load(target);
        else
            ShowControls();
    }

    /// <summary>The editor's content hides (its view kept) and the lines come back; nothing is read.</summary>
    private void ExitEditor()
    {
        if (!_editing)
            return;
        _editing = false;
        EditorHost.Visibility = Visibility.Collapsed;
        DiskNotice.Visibility = Visibility.Collapsed;
        ShowNoticeButton(null, null);
        NoticePanel.Visibility = Visibility.Collapsed;
        HidePlaceholder();
        Table.Visibility = Visibility.Visible;
    }

    /// <summary>The editor's view is released (the editor was dropped or refused its load, or the diff closed).</summary>
    private void DropEditorView()
    {
        if (_editor is not { } view)
            return;
        _editor = null;
        _editorPath = null;
        view.TextEdited -= _session.MarkEditorEdited;
        view.SaveRequested -= SaveFromEditor;
        _session.DetachEditorView(view);
        view.Release();
        EditorHost.Child = null;
        EditorHost.Visibility = Visibility.Collapsed;
    }

    /// <summary>Ctrl+S in the editor's text: saves (the window's Ctrl+S does the same elsewhere).</summary>
    private void SaveFromEditor() => _ = _session.SaveEditorAsync();

    /// <summary>The Edit tab's state as last shown (unsaved); null before the first.</summary>
    private bool? _editShownEdited;

    /// <summary>Edit shows for a file the session can edit or the edited file (its kept text), selected while the editor
    /// shows, with a dot while its text is unsaved.</summary>
    private void ShowEditTab()
    {
        bool editable = _target is { } target && (_session.CanEdit(target) || _session.IsEditedFile(target));
        _edit.Visibility = editable ? Visibility.Visible : Visibility.Collapsed;
        _edit.Background = _editing ? _selectedFill : _none;
        bool edited = editable && _session.Editor is { Dirty: true, Content: EditorContent.Text };
        if (_editShownEdited == edited)
            return;
        _editShownEdited = edited;
        _editDot.Visibility = edited ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(_edit, edited ? "Edit the file (unsaved changes)" : "Edit the file");
        AutomationProperties.SetName(_edit, edited ? "Edit, unsaved changes" : "Edit");
    }

    private void CancelRead()
    {
        if (_read is not { } read)
            return;
        _read = null;
        read.Cancel();
        read.Dispose();
    }

    private void PlaceholderNow()
    {
        NoticePanel.Visibility = Visibility.Collapsed;
        CountsPanel.Visibility = Visibility.Collapsed;
        CountsSkeleton.Visibility = Visibility.Visible;
        Placeholder.Visibility = Visibility.Visible;
        StopSpinner();
        _spinnerTimer.Start();
        ShowControls();
    }

    private void HidePlaceholder()
    {
        StopSpinner();
        Placeholder.Visibility = Visibility.Collapsed;
        CountsSkeleton.Visibility = Visibility.Collapsed;
    }

    private void StopSpinner()
    {
        _spinnerTimer.Stop();
        Spinner.IsActive = false;
        Spinner.Opacity = 0;
    }

    /// <summary>The diff is still being read after SpinnerDelay: the spinner fades in.</summary>
    private void ShowSpinner()
    {
        if (_released || Placeholder.Visibility != Visibility.Visible)
            return;
        Spinner.IsActive = true;
        Spinner.Opacity = 1;
    }
}

/// <summary>
/// The open file's find in file (DiffSearch in App/Diff/DiffSearch.swift at 368befe), the model of its
/// <see cref="GraphSearchBar"/>. Each query change searches the rows the diff shows (<see cref="DiffView.FindRows"/>:
/// its sections in the mode shown) off the UI thread with <see cref="DiffSearch.Find"/> and drops the result of the
/// search before it; a new load or another mode searches again (<see cref="ContentChanged"/>). A typed query goes to its
/// first match; new rows keep the current match's place while there are as many matches. The matches and the current
/// one go to the lines (<see cref="DiffView.ShowFound"/>), which mark them and scroll the current one into view. UI
/// thread, but the searching.
/// </summary>
internal sealed class DiffFind : IFindModel
{
    private readonly DiffView _view;
    private readonly DispatcherQueue _dispatcher;

    private string _query = string.Empty;
    private bool _isOpen;
    private DiffSearchResult _result = DiffSearchResult.Empty;
    private int? _current;

    /// <summary>The result belongs to the current query (its search is done).</summary>
    private bool _fresh = true;

    /// <summary>The rows the result was found in; null for none.</summary>
    private Rows? _searched;

    private CancellationTokenSource? _cancel;

    /// <summary>New for each search; an older one's result is dropped.</summary>
    private int _generation;

    /// <summary>New with each result (the lines' layouts make their match regions again for a new one).</summary>
    private int _token;

    public DiffFind(DiffView view, DispatcherQueue dispatcher)
    {
        _view = view;
        _dispatcher = dispatcher;
    }

    public event Action? Changed;

    public string Summary => DiffSearch.Summary(_query, _result.Matches.Length, _current, _result.Capped, _fresh);

    public bool HasMatches => _result.Matches.Length > 0;

    public string FieldName => "Find in file";

    public string Placeholder => "Find in file";

    public void Open()
    {
        _isOpen = true;
        ContentChanged();
        Changed?.Invoke();
    }

    public void Close()
    {
        if (!_isOpen)
            return;
        _isOpen = false;
        StopSearch();
        // A reopened bar starts empty (the bar clears its field too).
        _query = string.Empty;
        Adopt(DiffSearchResult.Empty, null);
        _view.ShowFound(null, reveal: false);
        Changed?.Invoke();
    }

    public void SetQuery(string query)
    {
        if (string.Equals(query, _query, StringComparison.Ordinal))
            return;
        _query = query;
        Search(jump: true);
    }

    /// <summary>Enter: the next match, from the last to the first.</summary>
    public void Next()
    {
        // While a new query is searched, the matches are the last query's: its result goes to a match itself.
        if (_fresh && _result.Matches.Length > 0)
            Go(DiffSearch.Next(_current, _result.Matches.Length));
    }

    /// <summary>Shift+Enter: the previous match, from the first to the last.</summary>
    public void Previous()
    {
        if (_fresh && _result.Matches.Length > 0)
            Go(DiffSearch.Previous(_current, _result.Matches.Length));
    }

    /// <summary>The open file's rows changed (a new load, another mode): searches them again while a query is typed;
    /// the lines mark the result again either way.</summary>
    public void ContentChanged()
    {
        if (!_isOpen)
            return;
        if (_query.Length > 0 && !Rows.Same(Shown(), _searched))
            Search(jump: false);
        else
            Apply(reveal: false);
    }

    /// <summary>What the diff shows now.</summary>
    private Rows? Shown() => _view.FindRows is { } rows ? new Rows(rows.Detail, rows.Mode) : null;

    /// <summary>Searches the shown rows for the query off the UI thread. <paramref name="jump"/>: a typed query, which
    /// goes to its first match; otherwise (new rows) the current match keeps its place.</summary>
    private void Search(bool jump)
    {
        StopSearch();
        string query = _query;
        if (query.Length == 0 || Shown() is not { } rows)
        {
            Adopt(DiffSearchResult.Empty, null);
            Apply(reveal: false);
            Changed?.Invoke();
            return;
        }

        _fresh = false;
        int generation = _generation;
        var cancel = new CancellationTokenSource();
        _cancel = cancel;
        CancellationToken ct = cancel.Token;
        IReadOnlyList<DiffSection> sections = rows.Detail.Sections;
        DiffMode mode = rows.Mode;
        _ = Task.Run(() =>
        {
            try
            {
                DiffSearchResult result = DiffSearch.Find(query, sections, mode, ct);
                if (!ct.IsCancellationRequested)
                    _dispatcher.TryEnqueue(() => Result(result, rows, generation, jump));
            }
            catch (Exception error)
            {
                CrashLog.Recovered("Find in file (not searched)", error);
            }
        }, CancellationToken.None);
        Changed?.Invoke();
    }

    private void Result(DiffSearchResult result, Rows rows, int generation, bool jump)
    {
        if (generation != _generation || !_isOpen || !Rows.Same(Shown(), rows))
            return;
        Adopt(result, rows);
        if (jump)
        {
            _current = null;
            if (result.Matches.Length > 0)
            {
                Go(0);
                return;
            }
        }
        else if (_current >= result.Matches.Length)
        {
            _current = null;
        }

        Apply(reveal: false);
        Changed?.Invoke();
    }

    private void Adopt(DiffSearchResult result, Rows? rows)
    {
        _result = result;
        _searched = rows;
        _fresh = true;
        _token++;
        if (result.Matches.Length == 0)
            _current = null;
    }

    /// <summary>Makes match <paramref name="position"/> the current one and scrolls it into view.</summary>
    private void Go(int position)
    {
        if (position < 0 || position >= _result.Matches.Length)
            return;
        _current = position;
        Apply(reveal: true);
        Changed?.Invoke();
    }

    /// <summary>The lines mark the result while the bar is open and it is of the rows shown (the first card's
    /// matches).</summary>
    private void Apply(bool reveal)
    {
        if (!_isOpen || _searched is not { } rows || _query.Length == 0 || !Rows.Same(Shown(), rows)
            || rows.Detail.Sections.Count == 0)
        {
            _view.ShowFound(null, reveal: false);
            return;
        }

        DiffSection section = rows.Detail.Sections[0];
        DiffSearchMatch[] matches = _result.Matches;
        (int start, int count) = DiffSearch.OfSide(matches, section.Side);
        _view.ShowFound(
            new DiffFound(section, rows.Mode, matches, start, count, _current ?? -1, _token), reveal);
    }

    private void StopSearch()
    {
        _generation++;
        _cancel?.Cancel();
        _cancel?.Dispose();
        _cancel = null;
    }

    /// <summary>The rows of one load in one mode.</summary>
    private sealed record Rows(FileDiffDetail Detail, DiffMode Mode)
    {
        /// <summary>The same load (by reference: a reload is new rows) in the same mode.</summary>
        public static bool Same(Rows? a, Rows? b) =>
            a is null ? b is null : b is not null && ReferenceEquals(a.Detail, b.Detail) && a.Mode == b.Mode;
    }
}
