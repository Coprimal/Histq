using Histq.App.AI;
using Histq.App.Graph;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using CoreVirtualKeyStates = Windows.UI.Core.CoreVirtualKeyStates;
using VirtualKey = Windows.System.VirtualKey;

namespace Histq.App.Detail;

/// <summary>
/// What the detail panel's info card shows of a graph row (the header part of CommitDetailPanel.swift at fa39b0c), every
/// shown text made safe to show and to read through UI Automation here, as it is drawn (a commit's texts are the repo's,
/// untrusted; the snapshot keeps them raw). <see cref="RawMessage"/> and <see cref="RawHash"/> are what the copy buttons
/// copy: the message and the SHA as git wrote them; <see cref="RawSubject"/> and <see cref="RawBody"/> what the message
/// editor is filled with (a commit's only).
/// </summary>
/// <param name="Kind">"COMMIT", "STASH", "CHANGES" or "WORKTREE".</param>
/// <param name="Hash">The commit's or stash's full SHA; null for a WIP row.</param>
/// <param name="ParentsLabel">"Parent", "Parents" or, for a stash, "Base".</param>
/// <param name="Parents">The parents' full SHAs (a stash: only the commit it was made on).</param>
/// <param name="RawMessage">The subject, a blank line and the body (a stash: its message), raw; null for a WIP row.</param>
/// <param name="RawHash">The full SHA, raw; null for a WIP row.</param>
/// <param name="RawSubject">A commit's subject as the log read it (<c>%s</c>), raw; null for other rows.</param>
/// <param name="RawBody">A commit's body as the log read it (<c>%b</c>, its final line breaks dropped), raw; null for
/// other rows.</param>
/// <param name="AuthorPerson">A commit's author as git wrote them (email, name), raw: their avatar's identity; null for
/// other rows.</param>
/// <param name="CommitterPerson">A commit's committer when shown (another person), raw; null otherwise.</param>
/// <param name="CoAuthorLines">A commit's <c>Co-authored-by</c> co-authors (<see cref="CoAuthors.Parse"/> of its body,
/// without its author), in order; null for other rows.</param>
internal sealed record CommitSummary(
    string Kind, string Subject, string Body, string Author, string AuthorDetail, string Committer,
    string CommitterDetail, string? Hash, string ParentsLabel, IReadOnlyList<string> Parents,
    string? RawMessage = null, string? RawHash = null, string? RawSubject = null, string? RawBody = null,
    (string Email, string Name)? AuthorPerson = null, (string Email, string Name)? CommitterPerson = null,
    IReadOnlyList<CoAuthorLine>? CoAuthorLines = null)
{
    /// <summary>The most body lines shown: a hostile repository's huge message stays cheap.</summary>
    private const int MaxBodyLines = 200;

    /// <summary>
    /// The summary of <paramref name="item"/> in <paramref name="data"/>; null when it is not there any more. Pure, so it
    /// runs off the UI thread.
    /// </summary>
    public static CommitSummary? For(GraphItem item, GraphData data, GraphDateFormatter dates)
    {
        RepoSnapshot snapshot = data.Snapshot;
        switch (item.Kind)
        {
            case GraphItemKind.Commit:
                if (!snapshot.CommitIndex.TryGetValue(item.Id, out int index) || index >= snapshot.Commits.Count)
                    return null;
                Commit commit = snapshot.Commits[index];
                bool sameCommitter = string.Equals(commit.CommitterName, commit.AuthorName, StringComparison.Ordinal)
                    && string.Equals(commit.CommitterEmail, commit.AuthorEmail, StringComparison.Ordinal);
                bool hasCommitter = !sameCommitter && commit.CommitterName.Length > 0;
                return new CommitSummary(
                    "COMMIT", DisplayText.Sanitize(commit.Subject), BodyLines(commit.Body),
                    DisplayText.Sanitize(commit.AuthorName), Detail(commit.AuthorEmail, dates.Format(commit.AuthorDate)),
                    hasCommitter ? DisplayText.Sanitize(commit.CommitterName) + " · committer" : "",
                    hasCommitter ? Detail(commit.CommitterEmail, dates.Format(commit.CommitterDate)) : "",
                    DisplayText.Sanitize(commit.Hash), commit.Parents.Count == 1 ? "Parent" : "Parents",
                    [.. commit.Parents.Select(parent => DisplayText.Sanitize(parent))],
                    commit.Body.Length == 0 ? commit.Subject : commit.Subject + "\n\n" + commit.Body, commit.Hash,
                    commit.Subject, commit.Body, (commit.AuthorEmail, commit.AuthorName),
                    hasCommitter ? (commit.CommitterEmail, commit.CommitterName) : null,
                    // Parsed here, with the rest of the commit's load, never per frame.
                    [.. CoAuthors.Parse(commit.Body, commit.AuthorEmail).Select(coAuthor => new CoAuthorLine(
                        DisplayText.Sanitize(coAuthor.Name), DisplayText.Sanitize(coAuthor.Email), coAuthor.Email,
                        coAuthor.Name))]);
            case GraphItemKind.Stash:
                if (snapshot.Stashes.FirstOrDefault(s => string.Equals(s.Hash, item.Id, StringComparison.Ordinal))
                    is not { } stash)
                {
                    return null;
                }

                return new CommitSummary(
                    "STASH", DisplayText.Sanitize(stash.Message), "", "", dates.Format(stash.Date), "", "",
                    DisplayText.Sanitize(stash.Hash), "Base", [DisplayText.Sanitize(stash.Base)], stash.Message, stash.Hash);
            case GraphItemKind.Worktree:
                WorktreeInfo? info = data.Worktrees.FirstOrDefault(
                    w => string.Equals(w.Path, item.Id, StringComparison.Ordinal));
                string name = DisplayText.Sanitize(info?.Name ?? PathFlavor.Host.LastComponent(item.Id));
                return new CommitSummary(
                    "WORKTREE", $"// WIP (on worktree {name})", Changes(info?.Changes), "",
                    DisplayText.Sanitize(item.Id), "", "", null, "", []);
            default:
                return new CommitSummary(
                    "CHANGES", "// WIP",
                    Changes(snapshot.Status is { } status ? WorktreeChanges.Of(status) : null), "", "", "", "", null, "",
                    []);
        }
    }

    /// <summary>The body line by line, each made safe to show, at most <see cref="MaxBodyLines"/> lines.</summary>
    private static string BodyLines(string body)
    {
        string[] lines = body.Trim().Split('\n', MaxBodyLines + 1);
        IEnumerable<string> shown = lines.Take(MaxBodyLines).Select(line => DisplayText.Sanitize(line.TrimEnd('\r')));
        string text = string.Join("\n", shown);
        return lines.Length > MaxBodyLines ? text + "\n…" : text;
    }

    private static string Detail(string email, string date)
    {
        string shown = DisplayText.Sanitize(email);
        return shown.Length == 0 ? date : shown + " · " + date;
    }

    private static string Changes(WorktreeChanges? changes) =>
        changes is { KindSummary: { Length: > 0 } summary } ? summary : "No changes";
}

/// <summary>A co-author of a commit's card: the name and email shown (made safe to show: a commit message's text is the
/// repo's, untrusted) and the raw ones their avatar's identity is made of.</summary>
internal sealed record CoAuthorLine(string Name, string Email, string RawEmail, string RawName);

/// <summary>
/// The detail panel's info card of the selected graph row. <see cref="Show"/> switches to the placeholder in the same
/// frame (the click's), starts the spinner's delay (SpinnerDelay; a summary in by then never shows it) and makes the
/// summary off the UI thread; it shows once made, unless another row was selected meanwhile. A parent's link selects
/// its row (<see cref="ParentClicked"/>). Copy Message (beside the kind) and Copy SHA (after the SHA) hand the raw text
/// to <see cref="CopyRequested"/> and show a check for 1.5 s, as on the Mac.
/// <para>
/// Edit Message (beside Copy Message; CommitInfoCard's HEAD path in CommitDetailPanel.swift at fa39b0c) shows only on the
/// commit <see cref="SetHeadEditable"/> names (HEAD of the checked-out branch, no operation in progress: the detail panel
/// decides). It, or a double click on the message, opens the inline editor in the message's place in the same call,
/// filled from the raw subject and body (never the sanitized text shown); a second press closes it. Both fields go through
/// <see cref="RepoTabSession.NormalizeMessage"/> (a multi-line box stores <c>\r</c>) before the message is built and
/// before it is compared: Update Message (or Ctrl+Enter) is enabled only with a summary and a message that differs from
/// the commit's. It hands the message to <see cref="SaveMessage"/> (the session's write, off the UI thread); a success
/// closes the editor, a failure keeps its text (the session's toast says why). Cancel or Esc closes it; another commit
/// shown closes it too.
/// </para>
/// <para>
/// On an older commit <see cref="SetRewordCandidate"/> names (CommitDetailPanel.swift 655 and 674 at d4011a0), Edit
/// Message shows too and raises <see cref="RewordRequested"/>: the detail panel opens the rebase sheet with that row on
/// reword (or says why it cannot). HEAD's message still edits in place.
/// </para>
/// <para>
/// Explain (an <see cref="AIHookButton"/> after Edit Message; CommitDetailPanel.swift 628-636 at ee39bcc) shows on a
/// commit's and a stash's card ("Explain this stash with AI"). Its click raises <see cref="ExplainRequested"/> with the
/// raw SHA and message; the detail panel opens the tab's chat in that call. Nothing is sent before the click. Windows: its
/// column is added to the XAML's kind row here, in code.
/// </para>
/// <para>
/// Co-authors (coAuthorRows and MoreCoAuthorsRow in CommitDetailPanel.swift at ee39bcc): under the author and the
/// committer, a row per <c>Co-authored-by</c> co-author of a commit (parsed off the UI thread with its summary), its
/// avatar beside the name and its "co-author" caption over the email, up to <see cref="MaxCoAuthorRows"/>; past that, the last row gathers
/// the rest: their first <see cref="MoreAvatars"/> avatars overlapping, then "+N more co-authors", their names and
/// emails in the tooltip. Windows: the rows are a fixed pool made once here, shown or collapsed per commit.
/// </para>
/// <para>
/// A long message (CommitInfoCard in CommitDetailPanel.swift at 7f41ceb): it scrolls inside its place when the card's
/// other rows leave it less than its height, with Show More under it. Show More uncuts it, and the detail panel lets the
/// card grow over the Files card (<see cref="ExpandedChanged"/>); the message and the rows then scroll as one, with Show
/// Less at the card's bottom. It holds for that commit: the next one starts collapsed.
/// </para>
/// </summary>
public sealed partial class CommitSummaryView : UserControl
{
    private const string CopyGlyph = "\uE8C8";
    private const string CopiedGlyph = "\uE73E";
    private const string EditGlyph = "\uE70F";

    /// <summary>A person's avatar beside their name (InfoMetrics.avatar at 76522de).</summary>
    private const double AvatarSize = 24;

    /// <summary>The most co-author rows; the last one gathers the rest when there are more (InfoMetrics.coAuthorRows at
    /// ee39bcc).</summary>
    private const int MaxCoAuthorRows = 3;

    /// <summary>The overlapping avatars of the row gathering the rest (MoreCoAuthorsRow's <c>prefix(4)</c>).</summary>
    private const int MoreAvatars = 4;

    /// <summary>The co-authors the gathering row's tooltip and accessible name list at most (a message can name
    /// thousands).</summary>
    private const int MoreListed = 20;

    /// <summary>A cut message's height at least, about two lines, even when the card's other rows alone pass its cap (a
    /// small window; the whole card then scrolls).</summary>
    private const double MessageMinHeight = 44;

    private readonly DispatcherQueueTimer _spinnerTimer;
    private readonly DispatcherQueueTimer _copiedTimer;
    private readonly Button _copyMessage;
    private readonly Button _copyHash;
    private readonly Button _edit;
    private readonly AIHookButton _explain;
    private readonly Brush _editBrush;
    private readonly Brush _editingBrush;
    private readonly Brush _overBrush;
    private readonly AvatarDisc _authorAvatar = new(AvatarSize);
    private readonly AvatarDisc _committerAvatar = new(AvatarSize);

    /// <summary>The author's and the committer's lines: the avatar, then the name over the email and the date.</summary>
    private readonly Grid _authorLine;
    private readonly Grid _committerLine;

    /// <summary>The co-author rows (<see cref="MaxCoAuthorRows"/>), in <c>CoAuthorRows</c>.</summary>
    private readonly CoAuthorRow[] _coAuthorRows;

    /// <summary>The row gathering the co-authors past the rows: its overlapping avatars, then its text.</summary>
    private readonly StackPanel _moreLine;
    private readonly AvatarDisc[] _moreAvatars;
    private readonly TextBlock _moreText;

    /// <summary>The avatars' mode and the authors' emojis (the graphs' look); none: the defaults.</summary>
    private GraphLook? _look;

    /// <summary>The summary shown (its raw message and SHA are what the buttons copy); null before the first.</summary>
    private CommitSummary? _shown;

    /// <summary>The commit whose message Show More was clicked on; null for none.</summary>
    private string? _expandedHash;

    /// <summary>The height the card has for this view at most (<see cref="SetMaxHeight"/>).</summary>
    private double _maxHeight = double.PositiveInfinity;

    /// <summary>New for each <see cref="Show"/>: an older summary is dropped.</summary>
    private int _token;

    private bool _released;

    /// <summary>The commit whose message can be edited now (HEAD on a branch, no operation in progress); null for none.</summary>
    private string? _editableHash;

    /// <summary>An older commit whose Edit Message opens the rebase sheet on reword; null for none.</summary>
    private string? _rewordHash;

    /// <summary>The editor is open, on <see cref="_editingHash"/>; <see cref="_saving"/> while its write runs.</summary>
    private bool _editing;
    private string? _editingHash;
    private bool _saving;

    /// <summary>New for each opened or closed editor: a save's answer for an older one is dropped.</summary>
    private int _editToken;

    /// <summary>The commit's message as the editor builds one (normalised and trimmed): unchanged text is not saved.</summary>
    private string _baseline = "";

    /// <summary>The raw subject and body the editor was filled with: a field left as it was saves them as they are.</summary>
    private string _rawSubject = "";
    private string _rawBody = "";

    /// <summary>What shows when a summary cannot be made.</summary>
    private static readonly CommitSummary Unavailable = new("", "Not available", "", "", "", "", "", null, "", []);

    public CommitSummaryView()
    {
        InitializeComponent();
        Spinner.OpacityTransition = new ScalarTransition { Duration = PaletteResources.TimeSpan("MotionStandardDuration") };
        _spinnerTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _spinnerTimer.Interval = PaletteResources.TimeSpan("SpinnerDelay");
        _spinnerTimer.IsRepeating = false;
        _spinnerTimer.Tick += (_, _) => ShowSpinner();
        _copiedTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _copiedTimer.Interval = TimeSpan.FromSeconds(1.5);
        _copiedTimer.IsRepeating = false;
        _copiedTimer.Tick += (_, _) => ShowCopied(null);
        _copyMessage = CopyButton("Copy message", () => _shown?.RawMessage, "Message");
        Grid.SetColumn(_copyMessage, 1);
        KindRow.Children.Add(_copyMessage);
        _copyHash = CopyButton("Copy SHA", () => _shown?.RawHash, "SHA");
        HashRow.Children.Add(_copyHash);
        _editBrush = PaletteResources.Brush("GraphSecondaryTextBrush");
        _editingBrush = PaletteResources.Brush("BrandAccentBrush");
        _overBrush = new SolidColorBrush(PaletteResources.Color("Lane1Color"));
        // The avatars are made here, beside the rows of the XAML (PersonRow at 76522de).
        _authorLine = PersonLine(AuthorRow, _authorAvatar);
        _committerLine = PersonLine(CommitterRow, _committerAvatar);
        _coAuthorRows = [.. Enumerable.Range(0, MaxCoAuthorRows).Select(_ => new CoAuthorRow())];
        foreach (CoAuthorRow row in _coAuthorRows)
            CoAuthorRows.Children.Add(row.Line);
        (_moreLine, _moreAvatars, _moreText) = MoreLine();
        CoAuthorRows.Children.Add(_moreLine);
        _edit = IconButton("Edit message", EditGlyph);
        _edit.Click += (_, _) => EditTapped();
        Grid.SetColumn(_edit, 2);
        KindRow.Children.Add(_edit);
        // AI: Explain opens the tab's AI chat; nothing is sent before the click.
        KindRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _explain = new AIHookButton(
            "Explain", "Explain this commit with AI", "explain", RequestExplain, AIHookButton.SparklesGlyph,
            small: true)
        {
            Shown = false,
        };
        Grid.SetColumn(_explain, 3);
        KindRow.Children.Add(_explain);
        ShowMoreButton.Click += (_, _) => SetExpanded(true);
        ShowLessButton.Click += (_, _) => SetExpanded(false);
        // The message's own height (inside its scroll viewer) and the other rows'. Neither depends on the cap set there.
        MessagePanel.SizeChanged += (_, _) => LayOutMessage();
        InfoRows.SizeChanged += (_, _) => LayOutMessage();
        // A selectable text block may take the double tap for itself: the handler hears handled ones too.
        MessagePanel.AddHandler(DoubleTappedEvent, new DoubleTappedEventHandler((_, _) =>
        {
            if (!_editing && !_saving && (CanEdit || CanReword))
                EditTapped();
        }), handledEventsToo: true);
        EditSummaryBox.TextChanged += (_, _) => ShowEditorState();
        EditDescriptionBox.TextChanged += (_, _) => ShowEditorState();
        EditCancelButton.Click += (_, _) => CloseEditor();
        EditSaveButton.Click += (_, _) => _ = SaveAsync();
        // Esc closes and Ctrl+Enter saves from either field (before the description takes Enter as a line break, and
        // before the layout's Esc closes a diff or the search).
        MessageEditor.PreviewKeyDown += OnEditorKeyDown;
    }

    /// <summary>The message write: the commit edited and the new message (normalised, trimmed); true when it was
    /// written. Set by the detail panel; none: Update Message does nothing.</summary>
    internal Func<string, string, Task<bool>>? SaveMessage { get; set; }

    /// <summary>A parent's link was clicked: its full SHA.</summary>
    internal event Action<string>? ParentClicked;

    /// <summary>Edit Message on an older commit (<see cref="SetRewordCandidate"/>): its full SHA.</summary>
    internal event Action<string>? RewordRequested;

    /// <summary>A copy button was clicked: the raw text, and what it is ("Message", "SHA").</summary>
    internal event Action<string, string>? CopyRequested;

    /// <summary>Explain was clicked on a commit's or a stash's card: its full SHA and its raw message (a commit's subject,
    /// a blank line and its body; a stash's message).</summary>
    internal event Action<string, string>? ExplainRequested;

    /// <summary>Show More or Show Less was clicked, or another row shown after an expanded one: the card's cap follows
    /// <see cref="Expanded"/>.</summary>
    internal event Action? ExpandedChanged;

    /// <summary>The shown commit's message is expanded (Show More).</summary>
    internal bool Expanded { get; private set; }

    /// <summary>The height the card has for this view at most: a longer message scrolls inside. UI thread.</summary>
    internal void SetMaxHeight(double height)
    {
        _maxHeight = height;
        LayOutMessage();
    }

    /// <summary>
    /// Shows <paramref name="item"/> of <paramref name="data"/>: the placeholder now, the summary once made off the UI
    /// thread. UI thread.
    /// </summary>
    internal void Show(GraphItem item, GraphData data, GraphDateFormatter dates) => Show(item, data, dates, true);

    /// <summary>The same row in new data (a WIP row's counts changed): its summary made again, shown in place of the old
    /// one without the placeholder. UI thread.</summary>
    internal void Refresh(GraphItem item, GraphData data, GraphDateFormatter dates) => Show(item, data, dates, false);

    private void Show(GraphItem item, GraphData data, GraphDateFormatter dates, bool placeholder)
    {
        int token = ++_token;
        if (placeholder)
            ShowPlaceholder();
        DispatcherQueue dispatcher = DispatcherQueue;
        _ = Task.Run(() =>
        {
            CommitSummary? summary;
            try
            {
                summary = CommitSummary.For(item, data, dates);
            }
            catch (Exception error)
            {
                System.Diagnostics.Debug.WriteLine($"CommitSummaryView: summary not made: {error.Message}");
                summary = null;
            }

            dispatcher.TryEnqueue(() =>
            {
                // A row gone meanwhile, or a summary that could not be made: a short line, never a spinner left on.
                if (token == _token && !_released)
                    Fill(summary ?? Unavailable);
            });
        });
    }

    /// <summary>The avatars' look (the graphs': <see cref="WindowManager.GraphLook"/>) at first and after it changed: the
    /// shown people's avatars are drawn again. UI thread.</summary>
    internal void SetLook(GraphLook look)
    {
        _look = look;
        if (_shown is { } shown)
            ShowAvatars(shown);
    }

    /// <summary>The view is gone: no summary is shown any more, the spinner's timer stops and the avatars stop following
    /// the store.</summary>
    internal void Release()
    {
        _released = true;
        _spinnerTimer.Stop();
        _copiedTimer.Stop();
        _explain.Release();
        _authorAvatar.Release();
        _committerAvatar.Release();
        foreach (CoAuthorRow row in _coAuthorRows)
            row.Avatar.Release();
        foreach (AvatarDisc avatar in _moreAvatars)
            avatar.Release();
    }

#if HISTQ_QA
    /// <summary>The placeholder is up.</summary>
    internal bool QaShowsPlaceholder => Placeholder.Visibility == Visibility.Visible;

    /// <summary>A summary is shown.</summary>
    internal bool QaShowsSummary => SummaryContent.Visibility == Visibility.Visible;

    /// <summary>What the author's avatar shows (the avatar probe).</summary>
    internal AvatarLook QaAuthorAvatar =>
        _authorLine.Visibility == Visibility.Visible && _authorAvatar.Visibility == Visibility.Visible
            ? _authorAvatar.Look
            : AvatarLook.None;

    /// <summary>The author's avatar shows an agent's logo, not the plain disc standing in when it could not be drawn
    /// (the avatar probe).</summary>
    internal bool QaAuthorAgentLogo => QaAuthorAvatar == AvatarLook.Agent && _authorAvatar.ShowsAgentLogo;

    /// <summary>The co-author rows shown, in order: each row's avatar kind (<c>agent:&lt;raw value&gt;</c> for an agent's
    /// logo, <c>agent-missing:&lt;raw value&gt;</c> when it could not be drawn, else the look's name, as
    /// <c>generated</c>), then <c>more:&lt;N&gt;</c> for the row gathering the rest (the avatar probe).</summary>
    internal IReadOnlyList<string> QaCoAuthors
    {
        get
        {
            if (CoAuthorRows.Visibility != Visibility.Visible)
                return [];
            var rows = new List<string>();
            foreach (CoAuthorRow row in _coAuthorRows.Where(row => row.Line.Visibility == Visibility.Visible))
            {
                rows.Add(row.Avatar.Agent is { } agent
                    ? (row.Avatar.ShowsAgentLogo ? "agent:" : "agent-missing:") + agent.RawValue
                    : row.Avatar.Look.ToString().ToLowerInvariant());
            }

            if (_moreLine.Visibility == Visibility.Visible && _shown?.CoAuthorLines is { } all)
                rows.Add("more:" + (all.Count - (MaxCoAuthorRows - 1)).ToString(System.Globalization.CultureInfo.InvariantCulture));
            return rows;
        }
    }
#endif

    /// <summary>Show More and Show Less: the focus stays on the pair, and the message starts at its top.</summary>
    private void SetExpanded(bool expanded)
    {
        _expandedHash = expanded ? _shown?.RawHash : null;
        ShowExpanded();
        ScrollToTop();
        // Once laid out: the other button was collapsed in this call.
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            Control next = Expanded ? ShowLessButton : ShowMoreButton;
            if (!_released && next.Visibility == Visibility.Visible)
                next.Focus(FocusState.Programmatic);
        });
    }

    /// <summary>The message as <see cref="_expandedHash"/> says for the shown row; the card's cap follows a
    /// change.</summary>
    private void ShowExpanded()
    {
        bool expanded = _expandedHash is { } hash && string.Equals(hash, _shown?.RawHash, StringComparison.Ordinal);
        bool changed = expanded != Expanded;
        Expanded = expanded;
        ShowLessButton.Visibility = Shown(expanded && !_editing && SummaryContent.Visibility == Visibility.Visible);
        LayOutMessage();
        if (changed)
            ExpandedChanged?.Invoke();
    }

    /// <summary>
    /// The message's cap: what the card's other rows leave of <see cref="_maxHeight"/>, with Show More under it when the
    /// message is taller; none when it fits or is expanded. From the sizes' and the cap's changes, never a layout pass.
    /// </summary>
    private void LayOutMessage()
    {
        double button = MessageBlock.Spacing + ShowMoreButton.Height;
        double room = double.PositiveInfinity;
        if (!Expanded && !double.IsInfinity(_maxHeight) && InfoRows.ActualHeight > 0)
        {
            var stack = (StackPanel)SummaryContent.Content;
            // At least a cut message's own height: a message is never cut to make the card taller.
            room = Math.Max(MessageMinHeight + button, _maxHeight - stack.Padding.Top - stack.Padding.Bottom - KindRow.ActualHeight
                - InfoRows.ActualHeight - 2 * stack.Spacing);
        }

        // Half a pixel: a message that just fits is not cut by a rounded layout.
        bool cut = MessagePanel.ActualHeight > room + 0.5;
        MessageScroll.MaxHeight = cut ? room - button : double.PositiveInfinity;
        ShowMoreButton.Visibility = Shown(cut);
    }

    private void ScrollToTop()
    {
        MessageScroll.ChangeView(null, 0, null, disableAnimation: true);
        SummaryContent.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void ShowPlaceholder()
    {
        SummaryContent.Visibility = Visibility.Collapsed;
        ShowLessButton.Visibility = Visibility.Collapsed;
        Placeholder.Visibility = Visibility.Visible;
        Spinner.IsActive = false;
        Spinner.Opacity = 0;
        _spinnerTimer.Stop();
        _spinnerTimer.Start();
    }

    /// <summary>The summary is still being made after SpinnerDelay: the spinner fades in.</summary>
    private void ShowSpinner()
    {
        if (_released || Placeholder.Visibility != Visibility.Visible)
            return;
        Spinner.IsActive = true;
        Spinner.Opacity = 1;
    }

    /// <summary>
    /// The commit whose message can be edited (HEAD of the checked-out branch, no merge, rebase, cherry-pick, revert or
    /// patch apply in progress; null for none), and whether its branch is in sync with its upstream (the editor's note
    /// that a force push will be needed): Edit Message shows only while that commit is shown. An open editor stays open.
    /// UI thread.
    /// </summary>
    internal void SetHeadEditable(string? hash, bool pushed)
    {
        _editableHash = hash;
        PushedNote.Visibility = Shown(pushed);
        ShowEditButton();
    }

    /// <summary>The commit whose message <see cref="SetHeadEditable"/> last allowed editing; null for none.</summary>
    internal string? EditableHash => _editableHash;

    /// <summary>The older commit (one parent, not HEAD, a branch checked out, no operation in progress; null for none)
    /// whose Edit Message asks for the rebase sheet on reword (<see cref="RewordRequested"/>): it shows only while that
    /// commit is shown. UI thread.</summary>
    internal void SetRewordCandidate(string? hash)
    {
        _rewordHash = hash;
        ShowEditButton();
    }

    /// <summary>Puts <paramref name="avatar"/> before <paramref name="texts"/> (a person's name over their email and
    /// date) in a line of its own, in the texts' place: in <c>InfoRows</c> (a row's <c>Parent</c> is still null while the
    /// constructor runs).</summary>
    private Grid PersonLine(StackPanel texts, AvatarDisc avatar)
    {
        Panel parent = InfoRows;
        int at = parent.Children.IndexOf(texts);
        if (at < 0)
            throw new InvalidOperationException("A person row is not in InfoRows.");
        parent.Children.RemoveAt(at);
        var line = new Grid();
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        // Its gap is its own margin: a row without an avatar (a stash's) keeps the texts where they were.
        avatar.Margin = new Thickness(0, 0, 8, 0);
        avatar.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(texts, 1);
        line.Children.Add(avatar);
        line.Children.Add(texts);
        parent.Children.Insert(at, line);
        return line;
    }

    /// <summary>The author's, the committer's and the co-authors' avatars (a commit's; none for other rows): the local
    /// avatar now, the real one once loaded (AvatarImage at 76522de); an agent's logo (agentAvatar at ee39bcc).</summary>
    private void ShowAvatars(CommitSummary summary)
    {
        AvatarMode mode = AvatarModes.Parse(_look?.AvatarMode);
        IReadOnlyDictionary<string, string> emojis = _look?.AuthorEmojis ?? new Dictionary<string, string>();
        IReadOnlyList<CoAuthorLine> coAuthors = summary.CoAuthorLines ?? [];
        int rows = CoAuthorRowCount(coAuthors.Count);
        var people = new List<(AvatarDisc Avatar, (string Email, string Name)? Person)>
        {
            (_authorAvatar, summary.AuthorPerson), (_committerAvatar, summary.CommitterPerson),
        };
        for (int index = 0; index < _coAuthorRows.Length; index++)
            people.Add((_coAuthorRows[index].Avatar, index < rows ? Person(coAuthors[index]) : null));
        for (int index = 0; index < _moreAvatars.Length; index++)
            people.Add((_moreAvatars[index], rows + index < coAuthors.Count ? Person(coAuthors[rows + index]) : null));
        foreach ((AvatarDisc avatar, (string Email, string Name)? person) in people)
        {
            avatar.Visibility = Shown(person is not null);
            if (person is { } shown)
                avatar.ShowAuthor(shown.Email, shown.Name, mode, emojis);
            else
                avatar.Release(); // An unused one stops following the store.
        }

        static (string Email, string Name) Person(CoAuthorLine coAuthor) => (coAuthor.RawEmail, coAuthor.RawName);
    }

    /// <summary>The co-authors that get a row of their own: all up to <see cref="MaxCoAuthorRows"/>, else one fewer (the
    /// last row gathers the rest).</summary>
    private static int CoAuthorRowCount(int coAuthors) => coAuthors > MaxCoAuthorRows ? MaxCoAuthorRows - 1 : coAuthors;

    /// <summary>The co-author rows' texts (their avatars: <see cref="ShowAvatars"/>).</summary>
    private void ShowCoAuthors(IReadOnlyList<CoAuthorLine> coAuthors)
    {
        int rows = CoAuthorRowCount(coAuthors.Count);
        for (int index = 0; index < _coAuthorRows.Length; index++)
        {
            CoAuthorRow row = _coAuthorRows[index];
            row.Line.Visibility = Shown(index < rows);
            if (index >= rows)
                continue;
            row.Name.Text = coAuthors[index].Name;
            SetText(row.Detail, coAuthors[index].Email);
        }

        int more = coAuthors.Count - rows;
        _moreLine.Visibility = Shown(more > 0);
        if (more > 0)
        {
            IEnumerable<CoAuthorLine> rest = coAuthors.Skip(rows);
            string listed = more > MoreListed ? $"\n… and {more - MoreListed} more" : "";
            _moreText.Text = $"+{more} more co-author{(more == 1 ? "" : "s")}";
            ToolTipService.SetToolTip(_moreLine, string.Join("\n",
                rest.Take(MoreListed).Select(coAuthor => $"{coAuthor.Name} <{coAuthor.Email}>")) + listed);
            AutomationProperties.SetName(_moreText, "More co-authors: "
                + string.Join(", ", rest.Take(MoreListed).Select(coAuthor => coAuthor.Name))
                + (more > MoreListed ? $", and {more - MoreListed} more" : ""));
        }

        CoAuthorRows.Visibility = Shown(coAuthors.Count > 0);
    }

    /// <summary>The row gathering the rest (MoreCoAuthorsRow at ee39bcc): the avatars overlapping by half, then the
    /// count in the caption's style.</summary>
    private static (StackPanel Line, AvatarDisc[] Avatars, TextBlock Text) MoreLine()
    {
        var avatars = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        AvatarDisc[] discs = [.. Enumerable.Range(0, MoreAvatars).Select(index => new AvatarDisc(AvatarSize)
        {
            Margin = new Thickness(index == 0 ? 0 : -AvatarSize / 2, 0, 0, 0),
        })];
        foreach (AvatarDisc disc in discs)
            avatars.Children.Add(disc);
        var text = new TextBlock
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Visibility = Visibility.Collapsed };
        line.Children.Add(avatars);
        line.Children.Add(text);
        return (line, discs, text);
    }

    private void Fill(CommitSummary summary)
    {
        _spinnerTimer.Stop();
        // Another commit (or row) shown: its editor closes, as on the Mac.
        if (_editing && !string.Equals(summary.RawHash, _editingHash, StringComparison.Ordinal))
            CloseEditor();
        _shown = summary;
        ShowCopied(null);
        ShowEditButton();
        _copyMessage.Visibility = Shown(summary.RawMessage is not null);
        _copyHash.Visibility = Shown(summary.RawHash is not null);
        _explain.Help = summary.Kind == "STASH" ? "Explain this stash with AI" : "Explain this commit with AI";
        _explain.Shown = summary.RawHash is not null && summary.RawMessage is not null;
        KindText.Text = summary.Kind;
        SubjectText.Text = summary.Subject;
        SetText(BodyText, summary.Body);
        SetText(AuthorText, summary.Author);
        SetText(AuthorDetailText, summary.AuthorDetail);
        _authorLine.Visibility = Shown(summary.Author.Length > 0 || summary.AuthorDetail.Length > 0);
        SetText(CommitterText, summary.Committer);
        SetText(CommitterDetailText, summary.CommitterDetail);
        _committerLine.Visibility = Shown(summary.Committer.Length > 0);
        ShowCoAuthors(summary.CoAuthorLines ?? []);
        ShowAvatars(summary);
        HashText.Text = summary.Hash ?? "";
        HashRow.Visibility = Shown(summary.Hash is not null);
        ParentsLabel.Text = summary.ParentsLabel;
        ParentsPanel.Children.Clear();
        foreach (string parent in summary.Parents)
        {
            var link = new HyperlinkButton
            {
                Content = parent.Length > 7 ? parent[..7] : parent,
                Padding = new Thickness(4, 0, 4, 0),
                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
            };
            ToolTipService.SetToolTip(link, "Show " + parent);
            AutomationProperties.SetName(link, "Show parent " + parent);
            link.Click += (_, _) => ParentClicked?.Invoke(parent);
            ParentsPanel.Children.Add(link);
        }

        ParentsRow.Visibility = Shown(summary.Parents.Count > 0);
        Spinner.IsActive = false;
        Spinner.Opacity = 0;
        Placeholder.Visibility = Visibility.Collapsed;
        SummaryContent.Visibility = Visibility.Visible;
        ShowExpanded();
        ScrollToTop();
    }

    /// <summary>Explain on the shown commit or stash: its raw SHA and message to <see cref="ExplainRequested"/>.</summary>
    private void RequestExplain()
    {
        if (!_released && _shown is { RawHash: { } hash, RawMessage: { } message })
            ExplainRequested?.Invoke(hash, message);
    }

    // Message editor

    /// <summary>The shown row is the commit whose message can be edited, with its raw message.</summary>
    private bool CanEdit =>
        _shown is { Kind: "COMMIT", RawHash: { } hash, RawSubject: not null, RawBody: not null }
        && string.Equals(hash, _editableHash, StringComparison.Ordinal);

    /// <summary>The shown row is the older commit whose message the rebase sheet may reword.</summary>
    private bool CanReword =>
        _shown is { Kind: "COMMIT", RawHash: { } hash } && string.Equals(hash, _rewordHash, StringComparison.Ordinal);

    private void ShowEditButton()
    {
        _edit.Visibility = Shown(CanEdit || CanReword);
        if (_edit.Content is FontIcon icon)
            icon.Foreground = _editing ? _editingBrush : _editBrush;
    }

    /// <summary>Edit Message, or a double click on the message: an open editor closes; else the editor opens in this
    /// call, filled from the shown commit's raw subject and body (no read); on an older commit,
    /// <see cref="RewordRequested"/> (the rebase sheet opens in this call).</summary>
    private void EditTapped()
    {
        if (_saving)
            return;
        if (_editing)
        {
            CloseEditor();
            return;
        }

        if (!CanEdit && CanReword && _shown is { RawHash: { } older })
        {
            RewordRequested?.Invoke(older);
            return;
        }

        if (!CanEdit || _shown is not { RawHash: { } hash, RawSubject: { } subject, RawBody: { } body })
            return;
        _editToken++;
        _editing = true;
        _editingHash = hash;
        _baseline = Draft(subject, body);
        (_rawSubject, _rawBody) = (subject, body);
        EditSummaryBox.Text = subject;
        EditDescriptionBox.Text = body;
        MessageBlock.Visibility = Visibility.Collapsed;
        MessageEditor.Visibility = Visibility.Visible;
        ShowExpanded();
        ShowEditorState();
        ShowEditButton();
        // Once the field is laid out (it was collapsed in this call).
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_editing && !_released)
                EditSummaryBox.Focus(FocusState.Programmatic);
        });
    }

    /// <summary>The editor closes; the message shows again. A save still running is left to end (its answer is
    /// dropped).</summary>
    private void CloseEditor()
    {
        _editToken++;
        bool focused = _editing && XamlRoot is { } root && FocusManager.GetFocusedElement(root) is DependencyObject focus
            && (ReferenceEquals(focus, EditSummaryBox) || ReferenceEquals(focus, EditDescriptionBox)
                || ReferenceEquals(focus, EditCancelButton) || ReferenceEquals(focus, EditSaveButton));
        _editing = false;
        _saving = false;
        _editingHash = null;
        MessageEditor.Visibility = Visibility.Collapsed;
        MessageBlock.Visibility = Visibility.Visible;
        ShowExpanded();
        ShowEditorState();
        ShowEditButton();
        // The focus does not fall to the window when the field holding it goes.
        if (focused && _edit.Visibility == Visibility.Visible)
            _edit.Focus(FocusState.Programmatic);
    }

    /// <summary>The fields' message: the summary, a blank line and the description (when there is one), each
    /// normalised and trimmed (the description keeps its first line's indent).</summary>
    private string EditorDraft() => Draft(EditSummaryBox.Text, EditDescriptionBox.Text);

    private static string Draft(string summary, string description)
    {
        string subject = RepoTabSession.NormalizeMessage(summary).Trim();
        string body = RepoTabSession.NormalizeMessage(description).TrimEnd();
        int first = 0;
        while (first < body.Length && char.IsWhiteSpace(body[first]))
            first++;
        // Blank lines before the text go, the first line's own indent stays.
        body = body[(first == 0 ? 0 : body.LastIndexOf('\n', first - 1) + 1)..];
        return body.Length == 0 ? subject : subject + "\n\n" + body;
    }

    /// <summary>The message Update Message writes: <see cref="EditorDraft"/>, except that a field whose text still reads
    /// as the commit's (line breaks aside) keeps the commit's raw text, byte for byte.</summary>
    private string SaveDraft()
    {
        string summary = Unchanged(EditSummaryBox.Text, _rawSubject) ? _rawSubject : Draft(EditSummaryBox.Text, "");
        string description = EditDescriptionBox.Text;
        if (Unchanged(description, _rawBody))
            return _rawBody.Length == 0 ? summary : summary + "\n\n" + _rawBody;
        string body = Draft("", description);
        // Draft("", body) is "\n\n" + body, or "" for no body.
        return body.Length == 0 ? summary : summary + body;
    }

    private static bool Unchanged(string field, string raw) => string.Equals(
        RepoTabSession.NormalizeMessage(field), RepoTabSession.NormalizeMessage(raw), StringComparison.Ordinal);

    private bool CanSave =>
        _editing && !_saving && RepoTabSession.NormalizeMessage(EditSummaryBox.Text).Trim().Length > 0
        && !string.Equals(EditorDraft(), _baseline, StringComparison.Ordinal);

    /// <summary>The fields, the summary's counter, Cancel and Update Message follow the editor's state.</summary>
    private void ShowEditorState()
    {
        CommitBox.ShowCounter(EditCounter, EditSummaryBox.Text, _editBrush, _overBrush);
        EditSummaryBox.IsEnabled = !_saving;
        EditDescriptionBox.IsEnabled = !_saving;
        EditCancelButton.IsEnabled = !_saving;
        EditSaveButton.IsEnabled = CanSave;
        EditSaveRing.IsActive = _saving;
        EditSaveRing.Visibility = Shown(_saving);
    }

    private void OnEditorKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            if (!_saving)
                CloseEditor();
        }
        else if (e.Key == VirtualKey.Enter
            && InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down))
        {
            e.Handled = true;
            _ = SaveAsync();
        }
    }

    /// <summary>Update Message: the write runs with the editor disabled; a success closes the editor, a failure keeps
    /// its text.</summary>
    private async Task SaveAsync()
    {
        try
        {
            if (!CanSave || _editingHash is not { } hash || SaveMessage is not { } save)
                return;
            int token = _editToken;
            string message = SaveDraft();
            _saving = true;
            ShowEditorState();
            bool written = await save(hash, message);
            if (token != _editToken || _released)
                return;
            _saving = false;
            if (written)
                CloseEditor();
            else
                ShowEditorState();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Edit message (not saved)", error);
            // The editor stays usable: its text kept, Cancel and Esc work again.
            if (_editing && !_released)
            {
                _saving = false;
                ShowEditorState();
            }
        }
    }

    /// <summary>A small round icon button (the sidebar cards' look), collapsed until shown.</summary>
    private static Button IconButton(string name, string glyph)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 12 },
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(12),
            Visibility = Visibility.Collapsed,
        };
        Shell.Tabs.TabStrip.StyleButton(button, new SolidColorBrush(Colors.Transparent),
            PaletteResources.Brush("HoverFillBrush"), PaletteResources.Brush("PressedFillBrush"));
        AutomationProperties.SetName(button, name);
        ToolTipService.SetToolTip(button, name);
        return button;
    }

    /// <summary>A small round icon button that copies <paramref name="text"/>'s value.</summary>
    private Button CopyButton(string name, Func<string?> text, string what)
    {
        Button button = IconButton(name, CopyGlyph);
        button.Click += (_, _) =>
        {
            if (text() is not { } value)
                return;
            CopyRequested?.Invoke(value, what);
            ShowCopied(button);
        };
        return button;
    }

    /// <summary>The check on <paramref name="copied"/> for a moment; every other copy button back to its icon.</summary>
    private void ShowCopied(Button? copied)
    {
        _copiedTimer.Stop();
        foreach (Button button in new[] { _copyMessage, _copyHash })
        {
            if (button.Content is FontIcon icon)
                icon.Glyph = ReferenceEquals(button, copied) ? CopiedGlyph : CopyGlyph;
        }

        if (copied is not null)
            _copiedTimer.Start();
    }

    private static void SetText(TextBlock block, string text)
    {
        block.Text = text;
        block.Visibility = Shown(text.Length > 0);
    }

    private static Visibility Shown(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>A co-author's row (PersonRow at ee39bcc, without a date): the avatar, then the name and its "co-author"
    /// caption over the email, as the author's and the committer's lines. Made once; collapsed until shown.</summary>
    private sealed class CoAuthorRow
    {
        internal CoAuthorRow()
        {
            Avatar = new AvatarDisc(AvatarSize)
            {
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Name = new TextBlock
            {
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                IsTextSelectionEnabled = true,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
            };
            // The role in its own caption after the name (PersonRow's tertiary "co-author" at d4ecc67): a long name is
            // cut first, the role stays. The line is left-aligned, so its star column is as wide as the name needs.
            var role = new TextBlock
            {
                Text = "co-author",
                FontSize = 11,
                Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
                Opacity = 0.7,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 1),
            };
            var nameLine = new Grid { ColumnSpacing = 6, HorizontalAlignment = HorizontalAlignment.Left };
            nameLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            nameLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            nameLine.Children.Add(Name);
            Grid.SetColumn(role, 1);
            nameLine.Children.Add(role);
            Detail = new TextBlock
            {
                FontSize = 12,
                Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
                IsTextSelectionEnabled = true,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var texts = new StackPanel { Spacing = 2 };
            texts.Children.Add(nameLine);
            texts.Children.Add(Detail);
            Grid.SetColumn(texts, 1);
            Line = new Grid { Visibility = Visibility.Collapsed };
            Line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Line.Children.Add(Avatar);
            Line.Children.Add(texts);
        }

        internal Grid Line { get; }

        internal AvatarDisc Avatar { get; }

        internal TextBlock Name { get; }

        internal TextBlock Detail { get; }
    }
}
