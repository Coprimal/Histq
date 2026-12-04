// A conflicted WIP file in panel 2, in the graph's place, each part in its own card: the header (the file, its conflict
// count, the encoding, Open in external merge tool, Save, close, and a caption line with the running write or why Save
// is off), then panes A and B side by side in one card (each side's whole file, conflict lines tinted with tick boxes,
// a header with the side's tick-all box, badge and title) above Output (the merge: read-only rows, each region
// editable in a box; its header: Reset, "conflict k of N", "N unresolved" and the arrows). A binary, too large or
// modify/delete conflict shows its chooser card (ConflictChooserCard) instead of the panes.
// The three are linked by ScrollSync. The stages load off the UI thread (RepoTabSession.Conflict.cs); until then the
// cards are skeletons, the spinner fading in after SpinnerDelay. Ported from ConflictEditorView.swift at d4011a0
// (73-457: ConflictEditorView, ConflictHeaderCard, ConflictContent, SideBadge, PaneTitle, ConflictOutputCard; the save
// and leave prompts are ConflictDialogs). The AI buttons (Explain Conflict, Suggest Resolution, Suggest All, Undo AI)
// come with M9. The writes are the session's.
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Histq.App.Detail;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Histq.App.Conflict;

/// <summary>
/// The conflict editor (ConflictEditorView.swift at d4011a0): shown by the repo layout in the graph's place while the
/// session's open file is conflicted (<see cref="FileTarget.IsConflict"/>). <see cref="Open"/> shows the header and the
/// cards' skeletons in the select's call; the session's <see cref="RepoTabSession.ConflictChanged"/> brings the loaded
/// stages (or why they were not read). A text conflict shows panes A and B (<see cref="ConflictLinePane"/>) over Output
/// (<see cref="ConflictOutputView"/>), all three registered with one <see cref="ScrollSync"/>; any other content shows
/// its chooser card (<see cref="ConflictChooserCard"/>).
/// <para>
/// Owner of the merge's views: a tick box (a pane's <see cref="ConflictLinePane.TickRequested"/>) or a pane header's
/// tick-all box applies Output's open edit box first (<see cref="ConflictOutputView.FlushEdits"/>), changes the
/// session's merge, then shows it in Output (only the changed rows are rebuilt) and in both panes (the same rows, a
/// redraw) and hands it to the scroll link. Output's own changes (<see cref="ConflictOutputView.MergeChanged"/>: a
/// region edit applied, its Undo and Redo) become the session's merge and are shown in the panes. Labels and names
/// are sanitized; stage contents show as text only. UI thread.
/// </para>
/// </summary>
internal sealed partial class ConflictEditorView : Grid
{
    private const string WarningGlyph = "";
    private const string NoticeGlyph = "";
    private const string CloseGlyph = "";
    private const string ResetGlyph = "";
    private const string UpGlyph = "";
    private const string DownGlyph = "";

    /// <summary>A pane's header (ConflictContent.pane: 34 pt).</summary>
    private const double PaneHeaderHeight = 34;

    /// <summary>The Output a closed editor keeps: none (its text, undo history and copy of the merge go).</summary>
    private static readonly ThreeWayMerge Empty = new((byte[]?)null, Array.Empty<byte>(), Array.Empty<byte>());

    private readonly RepoTabSession _session;
    private readonly ScrollSync _sync = new();
    private readonly ConflictLinePane _a;
    private readonly ConflictLinePane _b;
    private readonly ConflictOutputView _output;
    private readonly DispatcherQueueTimer _spinnerTimer;

    private readonly TextBlock _name;
    private readonly TextBlock _count;
    private readonly Border _countSkeleton;
    private readonly TextBlock _encoding;
    private readonly Border _encodingSkeleton;
    private readonly Button _close;
    private readonly Button _mergeTool;
    private readonly Button _save;
    private readonly TextBlock _headerCaption;

    private readonly Button _reset;
    private readonly TextBlock _counter;
    private readonly TextBlock _unresolved;
    private readonly Button _previous;
    private readonly Button _next;

    private readonly CheckBox _tickAllA;
    private readonly CheckBox _tickAllB;
    private readonly TextBlock _titleA;
    private readonly TextBlock _titleB;

    /// <summary>The loaded text conflict's cards (A | B over Output), their skeletons, and the notice card.</summary>
    private readonly Grid _content;
    private readonly Grid _placeholder;
    private readonly ProgressRing _spinner;
    private readonly Border _notice;
    private readonly TextBlock _noticeText;
    private readonly ConflictChooserCard _chooser;

    private FileTarget? _target;

    /// <summary>The document shown (null: none, or still loading); its merge is the session's.</summary>
    private ConflictDocument? _document;

    private bool _released;

    internal ConflictEditorView(RepoTabSession session, WindowManager manager)
    {
        _session = session;
        double fontSize = manager.Preferences.Get<double>(PrefKey.CodeFontSize);
        RowSpacing = 8;
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        AutomationProperties.SetName(this, "Conflict editor");

        // The header card.
        var header = new Grid { Height = 40, Padding = new Thickness(12, 0, 6, 0), ColumnSpacing = 8 };
        foreach (GridLength width in new[]
        {
            GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto, GridLength.Auto,
            GridLength.Auto,
        })
        {
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        }

        var warning = new FontIcon
        {
            Glyph = WarningGlyph,
            FontSize = 14,
            Foreground = new SolidColorBrush(ConflictPalette.B),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(warning, "Conflicted");
        header.Children.Add(warning);
        var nameRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        _name = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        _count = SecondaryText(13);
        _countSkeleton = SkeletonBar(72, 11);
        nameRow.Children.Add(_name);
        nameRow.Children.Add(_count);
        nameRow.Children.Add(_countSkeleton);
        Grid.SetColumn(nameRow, 1);
        header.Children.Add(nameRow);
        _encoding = SecondaryText(12);
        _encodingSkeleton = SkeletonBar(36, 9);
        var encoding = new Grid { VerticalAlignment = VerticalAlignment.Center };
        encoding.Children.Add(_encoding);
        encoding.Children.Add(_encodingSkeleton);
        Grid.SetColumn(encoding, 2);
        header.Children.Add(encoding);
        HeaderActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        _mergeTool = ConflictChooserCard.TextButton("Open in external merge tool", prominent: false);
        ToolTipService.SetToolTip(_mergeTool, ConflictChooserCard.MergeToolHelp);
        _mergeTool.IsEnabled = false;
        _mergeTool.Click += (_, _) => OnMergeToolClicked();
        _save = ConflictChooserCard.TextButton("Save", prominent: true);
        _save.Visibility = Visibility.Collapsed;
        _save.Click += (_, _) => OnSaveClicked();
        HeaderActions.Children.Add(_mergeTool);
        HeaderActions.Children.Add(_save);
        Grid.SetColumn(HeaderActions, 3);
        header.Children.Add(HeaderActions);
        _close = FilesCard.HeaderButton(CloseGlyph, "Close the conflict editor", 5);
        ToolTipService.SetToolTip(_close, "Back to the Graph (Esc; asks first when there are unsaved choices)");
        _close.Click += (_, _) => CloseRequested?.Invoke();
        header.Children.Add(_close);
        var headerColumn = new StackPanel();
        headerColumn.Children.Add(header);
        // The running write's label, or why Save is off (a disabled button carries its reason as a caption line).
        _headerCaption = new TextBlock
        {
            FontSize = Settings.SettingsRows.CaptionSize,
            Foreground = Settings.SettingsRows.Secondary,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(12, -4, 12, 8),
            Visibility = Visibility.Collapsed,
        };
        headerColumn.Children.Add(_headerCaption);
        Children.Add(Card(headerColumn));

        // The body: the cards, their skeletons, or the notice.
        var body = new Grid();
        SetRow(body, 1);
        Children.Add(body);

        _a = new ConflictLinePane(ThreeWayMerge.Side.A) { CodeFontSize = fontSize };
        _b = new ConflictLinePane(ThreeWayMerge.Side.B) { CodeFontSize = fontSize };
        _a.TickRequested += OnTickRequested;
        _b.TickRequested += OnTickRequested;
        _output = new ConflictOutputView(fontSize);
        _output.MergeChanged += OnOutputMergeChanged;
        _sync.Register(_a, ThreeWayMerge.Pane.A);
        _sync.Register(_b, ThreeWayMerge.Pane.B);
        _sync.Register(_output, ThreeWayMerge.Pane.Output);

        (_tickAllA, _titleA, Grid paneA) = PaneColumn(_a);
        (_tickAllB, _titleB, Grid paneB) = PaneColumn(_b);
        var sides = new Grid();
        sides.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        sides.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
        sides.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        sides.Children.Add(paneA);
        sides.Children.Add(Divider(column: 1));
        SetColumn(paneB, 2);
        sides.Children.Add(paneB);

        var outputCard = new Grid();
        outputCard.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        outputCard.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid outputHeader = FilesCard.Header("", "Output", 4);
        OutputActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        _reset = FilesCard.HeaderButton(ResetGlyph, "Reset", 0);
        ToolTipService.SetToolTip(_reset, "Drop every tick and edit: Output as loaded (the file is not changed)");
        _reset.Visibility = Visibility.Collapsed;
        _reset.Click += (_, _) => OnResetClicked();
        _counter = new TextBlock
        {
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
        };
        _unresolved = new TextBlock
        {
            FontSize = Settings.SettingsRows.CaptionSize,
            Foreground = new SolidColorBrush(PaletteResources.Color("ConflictToneColor")),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            Visibility = Visibility.Collapsed,
        };
        _previous = FilesCard.HeaderButton(UpGlyph, "Previous conflict", 0);
        _previous.Visibility = Visibility.Collapsed;
        _previous.Click += (_, _) => OnStepConflict(-1);
        _next = FilesCard.HeaderButton(DownGlyph, "Next conflict", 0);
        _next.Visibility = Visibility.Collapsed;
        _next.Click += (_, _) => OnStepConflict(1);
        OutputActions.Children.Add(_reset);
        OutputActions.Children.Add(_counter);
        OutputActions.Children.Add(_unresolved);
        OutputActions.Children.Add(_previous);
        OutputActions.Children.Add(_next);
        SetColumn(OutputActions, 3);
        outputHeader.Children.Add(OutputActions);
        outputCard.Children.Add(outputHeader);
        var outputBody = new Grid { Padding = new Thickness(1, 0, 1, 6) };
        SetRow(outputBody, 1);
        outputBody.Children.Add(_output);
        outputCard.Children.Add(outputBody);

        _content = TwoCards(sides, outputCard);
        _content.Visibility = Visibility.Collapsed;
        body.Children.Add(_content);

        _placeholder = TwoCards(SkeletonLines(), SkeletonLines());
        _placeholder.IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(_placeholder, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        _spinner = new ProgressRing
        {
            Width = 24,
            Height = 24,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsActive = false,
            Opacity = 0,
            OpacityTransition = new ScalarTransition { Duration = PaletteResources.TimeSpan("MotionStandardDuration") },
        };
        SetRowSpan(_spinner, 2);
        _placeholder.Children.Add(_spinner);
        body.Children.Add(_placeholder);

        var noticeRow = new Grid { Padding = new Thickness(12), ColumnSpacing = 8, VerticalAlignment = VerticalAlignment.Top };
        noticeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        noticeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        noticeRow.Children.Add(new FontIcon
        {
            Glyph = NoticeGlyph,
            FontSize = 14,
            Opacity = 0.6,
            VerticalAlignment = VerticalAlignment.Top,
        });
        _noticeText = new TextBlock
        {
            FontSize = 13,
            Opacity = 0.6,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        };
        SetColumn(_noticeText, 1);
        noticeRow.Children.Add(_noticeText);
        _notice = Card(noticeRow);
        _notice.VerticalAlignment = VerticalAlignment.Top;
        _notice.Visibility = Visibility.Collapsed;
        body.Children.Add(_notice);
        _chooser = new ConflictChooserCard(session) { Visibility = Visibility.Collapsed };
        body.Children.Add(_chooser);

        _spinnerTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _spinnerTimer.Interval = PaletteResources.TimeSpan("SpinnerDelay");
        _spinnerTimer.IsRepeating = false;
        _spinnerTimer.Tick += (_, _) => ShowSpinner();

        _session.ConflictChanged += OnConflictChanged;
    }

    /// <summary>The close button: the repo layout closes the editor (the graph shows again).</summary>
    internal event Action? CloseRequested;

    /// <summary>The header's slot after the encoding: Open in external merge tool, Save.</summary>
    internal StackPanel HeaderActions { get; }

    /// <summary>Output's card header's slot: Reset, "conflict k of N", "N unresolved", the arrows.</summary>
    internal StackPanel OutputActions { get; }

    /// <summary>The file shown; null before the first.</summary>
    internal FileTarget? Target => _target;

    /// <summary>The loaded document shown (null: none, or still loading).</summary>
    internal ConflictDocument? Document => _document;

    /// <summary>Panes A and B, Output and their scroll link (the probes, phase 4's cards).</summary>
    internal ConflictLinePane PaneA => _a;

    internal ConflictLinePane PaneB => _b;

    internal ConflictOutputView Output => _output;

    internal ScrollSync Sync => _sync;

    /// <summary>The cards' skeletons show (the stages are being read).</summary>
    internal bool IsLoading => _placeholder.Visibility == Visibility.Visible;

    /// <summary>
    /// Shows <paramref name="target"/> (the session's open file, just selected): its header now and the session's
    /// conflict state, which is <see cref="ConflictState.Loading"/> in the select's call (the skeletons, the spinner
    /// after SpinnerDelay). UI thread.
    /// </summary>
    internal void Open(FileTarget target)
    {
        _target = target;
        string path = DisplayText.Sanitize(target.File.Path);
        _name.Text = DisplayText.Sanitize(target.File.Name);
        ToolTipService.SetToolTip(_name, path);
        AutomationProperties.SetName(_name, path);
        ShowState();
        ShowActions();
    }

    /// <summary>Nothing is shown any more (the editor closed): the panes and Output drop the merge, the spinner stops.
    /// The session has already dropped the read. UI thread.</summary>
    internal void Cancel()
    {
        _target = null;
        Clear();
        _placeholder.Visibility = Visibility.Collapsed;
        _notice.Visibility = Visibility.Collapsed;
        _chooser.Visibility = Visibility.Collapsed;
        StopSpinner();
        ShowActions();
    }

    /// <summary>Keyboard focus into the editor: pane A when the cards show, else the close button.</summary>
    internal void FocusContent()
    {
        if (_content.Visibility == Visibility.Visible)
            _a.Focus(FocusState.Programmatic);
        else
            _close.Focus(FocusState.Programmatic);
    }

    /// <summary>The view is gone for good: the session is no longer followed, the canvases are released. UI thread,
    /// outside a layout pass.</summary>
    internal void Release()
    {
        if (_released)
            return;
        _released = true;
        _session.ConflictChanged -= OnConflictChanged;
        _spinnerTimer.Stop();
        _sync.Clear();
        _a.Release();
        _b.Release();
        _output.Release();
        _document = null;
    }

    private void OnConflictChanged()
    {
        if (_released || _target is not { } target || !Equals(_session.OpenFile, target))
            return;
        ShowState();
        // A write started or ended (its label, the buttons): the chooser of the load shown follows.
        if (_document is { Merge: null } document && _chooser.Visibility == Visibility.Visible)
            _chooser.Show(document);
        ShowActions();
    }

    /// <summary>The session's conflict state: the skeletons while loading, a load not shown yet, or why it was not
    /// read. A load already shown stays as it is (its merge's changes are shown as they happen).</summary>
    private void ShowState()
    {
        switch (_session.Conflict)
        {
            case ConflictState.Loading:
                Clear();
                ShowPlaceholder();
                break;
            case ConflictState.Loaded { Document: var document }:
                if (!ReferenceEquals(document, _document))
                    ShowDocument(document);
                break;
            case ConflictState.Failed failed:
                Clear();
                ShowHeaderLoaded(null, "");
                ShowNotice("Histq couldn't read this conflict: " + DisplayText.Sanitize(failed.Message));
                break;
        }
    }

    /// <summary>A load just handed out: its cards (A | B over Output) for a text conflict, else its notice.</summary>
    private void ShowDocument(ConflictDocument document)
    {
        _document = document;
        StopSpinner();
        _placeholder.Visibility = Visibility.Collapsed;
        ShowHeaderLoaded(document.Merge, document.Encoding);
        if (document.Merge is not { } merge)
        {
            ClearPanes();
            ShowChooser(document);
            return;
        }

        _notice.Visibility = Visibility.Collapsed;
        _chooser.Visibility = Visibility.Collapsed;
        ConflictLabels labels = document.Source.Labels;
        ShowTitle(_titleA, document.ACommit, labels.A, ThreeWayMerge.Side.A);
        ShowTitle(_titleB, document.BCommit, labels.B, ThreeWayMerge.Side.B);
        // A region edit is saved as UTF-8: a file that is not stays ticks only.
        _output.IsEditable = document.IsUtf8;
        _output.Load(merge, document.PreparedOutput);
        _a.Show(document.ARows, merge);
        _b.Show(document.BRows, merge);
        _sync.Merge = merge;
        ShowTickAll(merge);
        _content.Visibility = Visibility.Visible;
        // The open's focus went to the close button while the cards were skeletons: pane A takes it now.
        if (XamlRoot is { } root && ReferenceEquals(FocusManager.GetFocusedElement(root), _close))
            _a.Focus(FocusState.Programmatic);

        // The current conflict in all three panes once they are laid out (ConflictContent's jump after 50 ms).
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!_released && ReferenceEquals(_document, document))
                _sync.JumpToConflict(document.Current);
        });
    }

    /// <summary>A pane's tick box: the session ticks its merge (after Output's open edit box is applied), then every
    /// view shows it.</summary>
    private void OnTickRequested(ConflictTickRequest request)
    {
        if (!IsCurrent(out ConflictDocument? document))
            return;
        _output.FlushEdits();
        if (_session.SetConflictTicked(request))
            ShowMerge(document);
    }

    /// <summary>A pane header's tick-all box (its Click: only the user's toggle): every conflict line of the side.</summary>
    private void OnTickAllClicked(ThreeWayMerge.Side side, bool ticked)
    {
        if (!IsCurrent(out ConflictDocument? document))
            return;
        _output.FlushEdits();
        if (_session.SetConflictTickedAll(ticked, side))
            ShowMerge(document);
        else if (document.Merge is { } merge)
            ShowTickAll(merge);
    }

    /// <summary>Output changed the merge (a region edit, its Undo or Redo): it becomes the session's, shown in the panes
    /// and the scroll link (Output already shows it).</summary>
    private void OnOutputMergeChanged(ThreeWayMerge merge)
    {
        if (!IsCurrent(out ConflictDocument? document) || !_session.SetConflictMerge(merge))
            return;
        ShowPanes(document);
    }

    /// <summary>The session's merge, just changed, in Output (only the changed rows), the panes and the scroll
    /// link.</summary>
    private void ShowMerge(ConflictDocument document)
    {
        if (document.Merge is not { } merge)
            return;
        _output.Show(merge);
        ShowPanes(document);
    }

    private void ShowPanes(ConflictDocument document)
    {
        if (document.Merge is not { } merge)
            return;
        _a.Show(document.ARows, merge);
        _b.Show(document.BRows, merge);
        _sync.Merge = merge;
        ShowTickAll(merge);
        ShowActions();
    }

    /// <summary>Save: Output's open edit box applied, then the session's Save (the save prompt asks when conflicts are
    /// left).</summary>
    private void OnSaveClicked()
    {
        if (!IsCurrent(out _))
            return;
        _output.FlushEdits();
        _ = ConflictChooserCard.RunAsync(() => _session.SaveConflictAsync(), "Save");
    }

    /// <summary>Output's open edit box applied now: a way out is about to ask about the unsaved choices (the session's
    /// <see cref="RepoTabSession.FlushConflictEdits"/>). UI thread.</summary>
    internal void FlushEdits()
    {
        if (!_released)
            _output.FlushEdits();
    }

    /// <summary>Open in external merge tool: Output's open edit box applied first, as Save applies it (the write locks
    /// Output), then the session's merge tool.</summary>
    private void OnMergeToolClicked()
    {
        _output.FlushEdits();
        _ = ConflictChooserCard.RunAsync(() => _session.OpenMergeToolAsync(), "merge tool");
    }

    /// <summary>Output's Reset: every tick and edit dropped, Output as loaded (its undo history too), back to conflict
    /// 1.</summary>
    private void OnResetClicked()
    {
        if (!IsCurrent(out ConflictDocument? document) || !_session.ResetConflict() || document.Merge is not { } merge)
            return;
        _output.Load(merge);
        ShowPanes(document);
        _sync.JumpToConflict(0);
    }

    /// <summary>The arrows: the previous or next conflict in all three panes.</summary>
    private void OnStepConflict(int delta)
    {
        if (!IsCurrent(out ConflictDocument? document) || document.Merge is not { } merge)
            return;
        int k = Math.Clamp(document.Current, 0, Math.Max(0, merge.ConflictCount - 1)) + delta;
        if (!_session.ShowConflict(k))
            return;
        ShowActions();
        _sync.JumpToConflict(k);
    }

    /// <summary>
    /// The header's and Output's buttons as the session stands: the merge tool once a load shows; Save for a text
    /// conflict, off while a write runs or before any tick or edit when conflicts are left (its reason, or the running
    /// write's label, as the caption line); close off while a write runs; Reset once there are ticks or edits;
    /// "conflict k of N", "N unresolved" and the arrows (or "No conflicts"); the tick-all boxes and Output's edits
    /// off while a write runs.
    /// </summary>
    private void ShowActions()
    {
        ConflictDocument? document = _document;
        string? busy = _session.ConflictBusy;
        ThreeWayMerge? merge = document?.Merge;
        _mergeTool.IsEnabled = document is not null && busy is null;
        _close.IsEnabled = busy is null;
        string? reason = null;
        if (merge is not null)
        {
            bool resolved = merge.UnresolvedCount == 0;
            bool canSave = resolved || merge.HasResolutions;
            _save.Visibility = Visibility.Visible;
            _save.IsEnabled = busy is null && canSave;
            ToolTipService.SetToolTip(_save, resolved
                ? "Save the Output and mark the file resolved (git add)"
                : merge.HasResolutions
                    ? "Save: asks how to write the conflicts left unresolved"
                    : "Resolve a conflict first: tick lines in A or B, or edit Output");
            if (!canSave)
                reason = "Save is off: resolve a conflict first (tick lines in A or B, or edit Output).";
        }
        else
        {
            _save.Visibility = Visibility.Collapsed;
        }

        string? caption = busy ?? reason;
        _headerCaption.Text = caption ?? "";
        _headerCaption.Visibility = caption is null ? Visibility.Collapsed : Visibility.Visible;
        ShowOutputHeader(document, merge, busy);
        // While a write runs the choices stay as it writes them: no tick-all, no edit box, no Undo (the session
        // refuses line ticks too).
        _output.IsLocked = busy is not null;
        if (merge is not null)
            ShowTickAll(merge);
    }

    /// <summary>Output's header: Reset, "conflict k of N" (A's colour), "N unresolved" and the arrows, or "No
    /// conflicts".</summary>
    private void ShowOutputHeader(ConflictDocument? document, ThreeWayMerge? merge, string? busy)
    {
        if (document is null || merge is null)
        {
            _reset.Visibility = Visibility.Collapsed;
            return;
        }

        _reset.Visibility = merge.HasResolutions ? Visibility.Visible : Visibility.Collapsed;
        _reset.IsEnabled = busy is null;
        int count = merge.ConflictCount;
        bool any = count > 0;
        int current = Math.Clamp(document.Current, 0, Math.Max(0, count - 1));
        _counter.Text = any
            ? "conflict " + (current + 1).ToString(CultureInfo.CurrentCulture) + " of "
                + count.ToString(CultureInfo.CurrentCulture)
            : "No conflicts";
        _counter.Foreground = any
            ? new SolidColorBrush(ConflictPalette.A)
            : PaletteResources.Brush("GraphSecondaryTextBrush");
        int unresolved = merge.UnresolvedCount;
        _unresolved.Text = unresolved.ToString(CultureInfo.CurrentCulture) + " unresolved";
        _unresolved.Visibility = any && unresolved > 0 ? Visibility.Visible : Visibility.Collapsed;
        _previous.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        _next.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        _previous.IsEnabled = current - 1 >= 0;
        _next.IsEnabled = current + 1 < count;
    }

    /// <summary>A loaded conflict without a line merge: its chooser card in the panes' place.</summary>
    private void ShowChooser(ConflictDocument document)
    {
        StopSpinner();
        _placeholder.Visibility = Visibility.Collapsed;
        _content.Visibility = Visibility.Collapsed;
        _notice.Visibility = Visibility.Collapsed;
        _chooser.Show(document);
        _chooser.Visibility = Visibility.Visible;
    }

    /// <summary>The document shown is still the session's loaded one (a late event of an older load changes
    /// nothing).</summary>
    private bool IsCurrent([NotNullWhen(true)] out ConflictDocument? document)
    {
        document = _document;
        return !_released && document is { Merge: not null }
            && _session.Conflict is ConflictState.Loaded { Document: var loaded } && ReferenceEquals(loaded, document);
    }

    /// <summary>Each pane header's tick-all box: ticked when every conflict line of the side is, enabled when the side
    /// has any and no write of the conflict runs (the Mac's disabled(!hasLines || conflictBusy != nil)).</summary>
    private void ShowTickAll(ThreeWayMerge merge)
    {
        bool free = _session.ConflictBusy is null;
        foreach ((CheckBox box, ThreeWayMerge.Side side) in new[] { (_tickAllA, ThreeWayMerge.Side.A), (_tickAllB, ThreeWayMerge.Side.B) })
        {
            box.IsChecked = merge.AllConflictLinesTicked(side);
            box.IsEnabled = free && merge.ConflictLineCount(side) > 0;
        }
    }

    /// <summary>The header once read: "(N conflicts)" for a text conflict, the encoding (or a too large file's size).</summary>
    private void ShowHeaderLoaded(ThreeWayMerge? merge, string encoding)
    {
        _countSkeleton.Visibility = Visibility.Collapsed;
        _encodingSkeleton.Visibility = Visibility.Collapsed;
        if (merge is not null)
        {
            int count = merge.ConflictCount;
            _count.Text = count == 1 ? "(1 conflict)" : "(" + count.ToString(CultureInfo.CurrentCulture) + " conflicts)";
            _count.Visibility = Visibility.Visible;
        }
        else
        {
            _count.Visibility = Visibility.Collapsed;
        }

        _encoding.Text = encoding;
        _encoding.Visibility = encoding.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The skeletons now, the spinner after SpinnerDelay.</summary>
    private void ShowPlaceholder()
    {
        _countSkeleton.Visibility = Visibility.Visible;
        _encodingSkeleton.Visibility = Visibility.Visible;
        _count.Visibility = Visibility.Collapsed;
        _encoding.Visibility = Visibility.Collapsed;
        _notice.Visibility = Visibility.Collapsed;
        _chooser.Visibility = Visibility.Collapsed;
        _content.Visibility = Visibility.Collapsed;
        _placeholder.Visibility = Visibility.Visible;
        StopSpinner();
        _spinnerTimer.Start();
    }

    private void ShowNotice(string text)
    {
        StopSpinner();
        _placeholder.Visibility = Visibility.Collapsed;
        _content.Visibility = Visibility.Collapsed;
        _chooser.Visibility = Visibility.Collapsed;
        _noticeText.Text = text;
        _notice.Visibility = Visibility.Visible;
    }

    /// <summary>The panes and Output drop the merge shown (the closed editor keeps no file in memory).</summary>
    private void Clear()
    {
        bool had = _document is not null;
        _document = null;
        _content.Visibility = Visibility.Collapsed;
        ClearPanes();
        if (had)
            _output.Load(Empty);
    }

    private void ClearPanes()
    {
        _a.Show(null, null);
        _b.Show(null, null);
        _sync.Merge = null;
    }

    private void StopSpinner()
    {
        _spinnerTimer.Stop();
        _spinner.IsActive = false;
        _spinner.Opacity = 0;
    }

    /// <summary>The stages are still being read after SpinnerDelay: the spinner fades in.</summary>
    private void ShowSpinner()
    {
        if (_released || _placeholder.Visibility != Visibility.Visible)
            return;
        _spinner.IsActive = true;
        _spinner.Opacity = 1;
    }

    /// <summary>
    /// PaneTitle: "Commit f0e8205 on " and the label (semibold, italic, in the side's colour); a label that already
    /// starts with the hash (a replayed commit's "abc1234 subject") reads "Commit abc1234 subject"; no hash: the label
    /// alone. Sanitized; the tooltip holds the whole label.
    /// </summary>
    private static void ShowTitle(TextBlock title, string? commit, string label, ThreeWayMerge.Side side)
    {
        string shown = DisplayText.Sanitize(label);
        title.Inlines.Clear();
        if (commit is not null && label.StartsWith(commit, StringComparison.Ordinal))
        {
            title.Inlines.Add(new Run { Text = "Commit " + shown });
        }
        else
        {
            if (commit is not null)
                title.Inlines.Add(new Run { Text = "Commit " + DisplayText.Sanitize(commit) + " on " });
            title.Inlines.Add(new Run
            {
                Text = shown,
                FontWeight = FontWeights.SemiBold,
                FontStyle = Windows.UI.Text.FontStyle.Italic,
                Foreground = new SolidColorBrush(ConflictPalette.Edge(side)),
            });
        }

        ToolTipService.SetToolTip(title, shown);
        AutomationProperties.SetName(title, (side == ThreeWayMerge.Side.A ? "Side A: " : "Side B: ") + shown);
    }

    /// <summary>One side's column: its header (the tick-all box, the badge and the title) over its pane.</summary>
    private (CheckBox TickAll, TextBlock Title, Grid Column) PaneColumn(ConflictLinePane pane)
    {
        ThreeWayMerge.Side side = pane.Side;
        bool isA = side == ThreeWayMerge.Side.A;
        var column = new Grid();
        column.RowDefinitions.Add(new RowDefinition { Height = new GridLength(PaneHeaderHeight) });
        column.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });
        column.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = new Grid { Padding = new Thickness(10, 0, 10, 0), ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var tickAll = new CheckBox
        {
            MinWidth = 0,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = false,
        };
        string tickName = isA ? "Take every conflict line of A" : "Take every conflict line of B";
        AutomationProperties.SetName(tickAll, tickName);
        ToolTipService.SetToolTip(tickAll, tickName);
        tickAll.Click += (_, _) => OnTickAllClicked(side, tickAll.IsChecked == true);
        header.Children.Add(tickAll);
        Border badge = SideBadge(side);
        SetColumn(badge, 1);
        header.Children.Add(badge);
        var title = new TextBlock
        {
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        SetColumn(title, 2);
        header.Children.Add(title);
        column.Children.Add(header);

        Border line = Divider(column: 0);
        SetRow(line, 1);
        column.Children.Add(line);
        SetRow(pane, 2);
        column.Children.Add(pane);
        return (tickAll, title, column);
    }

    /// <summary>"A" or "B" in a rounded square of the side's colour (SideBadge).</summary>
    private static Border SideBadge(ThreeWayMerge.Side side)
    {
        Color color = ConflictPalette.Edge(side);
        bool isA = side == ThreeWayMerge.Side.A;
        var badge = new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1.5),
            BorderBrush = new SolidColorBrush(color),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = isA ? "A" : "B",
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(color),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        AutomationProperties.SetName(badge, isA ? "Side A" : "Side B");
        return badge;
    }

    /// <summary>Two cards stacked with the cards' gap, each half the height: A | B over Output (or their skeletons).</summary>
    private static Grid TwoCards(UIElement top, UIElement bottom)
    {
        var grid = new Grid { RowSpacing = 8 };
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Border first = Card(top);
        Border second = Card(bottom);
        SetRow(second, 1);
        grid.Children.Add(first);
        grid.Children.Add(second);
        return grid;
    }

    /// <summary>A card of the sheet (the diff's file card: its fill, 1 epx edge and corner).</summary>
    private static Border Card(UIElement child) => new()
    {
        Background = PaletteResources.Brush("SheetCardBrush"),
        BorderBrush = PaletteResources.Brush("SheetCardBorderBrush"),
        BorderThickness = new Thickness(1),
        CornerRadius = (CornerRadius)Application.Current.Resources["CardCornerRadius"],
        Child = child,
    };

    /// <summary>A card's skeleton: a header's height, then a few bars (the diff's placeholder).</summary>
    private static StackPanel SkeletonLines()
    {
        var lines = new StackPanel
        {
            Padding = new Thickness(12, PaletteResources.Double("CardHeaderHeight") + 6, 12, 0),
            Spacing = 12,
        };
        foreach (double width in new double[] { 280, 220, 320, 180 })
            lines.Children.Add(SkeletonBar(width, 10));
        return lines;
    }

    private static Border SkeletonBar(double width, double height) => new()
    {
        Width = width,
        Height = height,
        CornerRadius = new CornerRadius(height / 2),
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Center,
        Background = new SolidColorBrush(PaletteResources.Color("SkeletonFillColor")),
    };

    private static Border Divider(int column)
    {
        var line = new Border { Background = PaletteResources.Brush("SheetCardBorderBrush") };
        SetColumn(line, column);
        return line;
    }

    private static TextBlock SecondaryText(double size) => new()
    {
        FontSize = size,
        Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
        VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.NoWrap,
        Visibility = Visibility.Collapsed,
    };
}
