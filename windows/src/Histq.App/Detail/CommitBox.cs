using System.Globalization;
using Histq.App.AI;
using Histq.App.Repo;
using Histq.App.Settings;
using Histq.App.Shell;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.Detail;

/// <summary>
/// The WIP panel's commit box (ported from CommitBox in App/Detail/WIPPanel.swift at fa39b0c; the AI buttons from
/// ee39bcc): "Commit", the summary and the description (each one line tall, growing to 3 and 8 lines, then it scrolls), the
/// Amend switch, the characters left of the summary's 72 (below 0 in the warning colour) and the Commit button ("Commit
/// N Files", "Amend Commit"; its key, Ctrl+Enter by default, through the WIP panel). The text is the
/// session's draft (<see cref="RepoTabSession.Draft"/>), kept while another row is selected; both fields go through
/// <see cref="RepoTabSession.NormalizeMessage"/> (a multi-line box stores <c>\r</c>) before the message is built and
/// before it is compared.
/// <para>
/// Amend on keeps what was typed and loads HEAD's message raw (<see cref="RepoTabSession.LastMessageAsync"/>, off the UI
/// thread: <c>git log -1 --format=%B</c>, never the sanitized display text) into the fields: its first line, then the
/// rest; a commit whose fields still read so amends with the message as it is (<c>--no-edit</c>, byte for byte). Amend
/// off puts the typed text back. Commit clears the box at once (text typed meanwhile is kept); a failure puts the draft
/// back only into an empty box, else its one failure card carries the message (after git's, behind Copy), its Put Back
/// Message button and an Ask AI that sends it too (<see cref="RepoOperation.LostMessage"/>; WIPPanel.swift 1004-1032
/// at d4ecc67). HEAD's message that Amend could not load shows under the box, in red, as the Mac's ErrorText
/// (WIPPanel.swift 789 and 964 at d4ecc67), until the next load or commit. Code only.
/// </para>
/// <para>
/// Explain (an <see cref="AIHookButton"/> in the header; WIPPanel.swift 745-800 at ee39bcc, seam <c>explain-wip</c>)
/// opens the tab's chat in the click's call and explains the staged and unstaged changes; it is off with "No changes to
/// explain" while there are none. Nothing is sent before the click. Windows: the change count is the panel's own lists
/// (<see cref="WipPanel.Lists"/>), handed with its staged count.
/// </para>
/// <para>
/// Generate Message (beside Explain; WIPPanel.swift 794-900 at ee39bcc, seam <c>generate</c>) opens the result card in
/// the click's call (<see cref="RepoTabSession.StartAI"/>): the message is written from the staged diff, or with Amend
/// on from the whole amended commit (the box's message at the click goes with it); the session takes the branch at the
/// click and the recent subjects as the job starts. Settings › AI › Summary only is taken at the click too. Apply fills
/// the summary and the description (<see cref="AIJob.MessageParts"/>), or with summary only the summary alone, the
/// description the user typed kept. It is off with "Loading the last commit message" while Amend loads HEAD's message
/// (a click never takes a stale one), and with "Stage changes first" while nothing is staged and Amend is off. In a QA
/// build <c>-HistqAI generate,amend</c> turns Amend on as the switch does, once, and the hook waits for the branches and
/// for Amend (the Mac's DEBUG reasons). Windows: the summary-only switch is AISetup's copy
/// (<see cref="AISetup.CommitSummaryOnly"/>, which follows the preference's writes), so the click never waits on a
/// preference write.
/// </para>
/// <para>
/// Windows (M11 task 14.2): the header has no room for "Commit", Explain and Generate Message at the detail's 320 epx
/// minimum, so each AI button has a labelled and an icon-only instance in its column (AIHookButton fixes it at
/// construction; ConflictEditorView's pattern), one of the two shown: the icon-only ones (Explain's message glyph,
/// Generate's sparkles, the title in the tooltip) while the labelled ones' width, kept from when they last showed, is
/// more than the header leaves them. Decided when the header or a button changes size, never per frame.
/// </para>
/// </summary>
internal sealed partial class CommitBox : Grid
{
    /// <summary>The summary's length a commit message keeps to (CommitSummaryCounter.limit).</summary>
    internal const int SummaryLimit = 72;

    /// <summary>A summary box 3 lines tall (14 px text, its padding and edge): past it the box scrolls.</summary>
    internal const double SummaryMaxHeight = 72;

    /// <summary>A description box 8 lines tall: past it the box scrolls.</summary>
    internal const double DescriptionMaxHeight = 172;

    /// <summary>The most text elements of the error under the box.</summary>
    private const int ErrorLength = 300;

    /// <summary>Explain's icon-only glyph (Segoe Fluent's Message, as the conflict editor's Explain Conflict).</summary>
    private const string ExplainGlyph = "\uE8BD";

    private const string CommitGlyph = "";

    private readonly RepoTabSession _session;
    private readonly ShortcutStore _shortcuts;
    private readonly Grid _header;

    /// <summary>Explain and Generate Message, labelled ([0]) and icon-only ([1]); one of each pair is shown.</summary>
    private readonly AIHookButton[] _explain;
    private readonly AIHookButton[] _generate;
    private readonly TextBox _summary;
    private readonly TextBlock _counter;
    private readonly TextBox _description;
    private readonly ToggleSwitch _amend;
    private readonly ProgressRing _loading;
    private readonly Button _commit;
    private readonly TextBlock _commitText;
    private readonly ProgressRing _commitRing;
    private readonly Brush _counterBrush;
    private readonly Brush _overBrush;

    /// <summary>Why HEAD's message did not load for Amend (the Mac's commit card ErrorText); collapsed while
    /// none.</summary>
    private readonly TextBlock _error;

    /// <summary>The staged files the box commits (the Commit button's count).</summary>
    private int _staged;

    /// <summary>HEAD's message is loading for Amend; its number drops an older load's answer.</summary>
    private bool _loadingMessage;
    private int _load;

    /// <summary>The header shows the AI buttons icon-only (too narrow for the labelled ones).</summary>
    private bool _iconOnly;

    /// <summary>The labelled AI buttons' natural width together, kept from when they last showed; NaN before they ever
    /// did.</summary>
    private double _labelledWidth = double.NaN;
    private bool _fitQueued;

    public CommitBox(RepoTabSession session, ShortcutStore shortcuts)
    {
        _shortcuts = shortcuts;
        _session = session;
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _header = FilesCard.Header(CommitGlyph, "Commit", 5);
        Children.Add(_header);
        // AI: Explain opens the tab's AI chat, Generate Message the result card; nothing is sent before the click. The
        // icon-only instances start hidden, so a QA hook is taken only on the one shown.
        const string explainHelp = "Explain the uncommitted changes with AI";
        const string generateHelp = "Write a commit message for the staged changes with AI";
        _explain =
        [
            new AIHookButton("Explain", explainHelp, "explain-wip", session.ExplainWorkingChangesInChat, small: true),
            new AIHookButton(
                "Explain", explainHelp, "explain-wip", session.ExplainWorkingChangesInChat, ExplainGlyph, small: true,
                iconOnly: true)
            {
                Shown = false,
            },
        ];
        _generate =
        [
            new AIHookButton(
                "Generate Message", generateHelp, "generate", Generate, AIHookButton.SparklesGlyph, small: true),
            new AIHookButton(
                "Generate Message", generateHelp, "generate", Generate, AIHookButton.SparklesGlyph, small: true,
                iconOnly: true)
            {
                Shown = false,
            },
        ];
        foreach (AIHookButton button in _explain)
            AddToHeader(button, 3);
        foreach (AIHookButton button in _generate)
            AddToHeader(button, 4);
        _header.SizeChanged += (_, _) => QueueFit();

        var body = new StackPanel { Spacing = 8, Padding = new Thickness(12, 0, 12, 12) };
        Grid.SetRow(body, 1);
        Children.Add(body);

        _summary = new TextBox
        {
            PlaceholderText = "Summary",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = SummaryMaxHeight,
        };
        ScrollViewer.SetVerticalScrollBarVisibility(_summary, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(_summary, "Summary");
        body.Children.Add(_summary);
        _counterBrush = PaletteResources.Brush("GraphSecondaryTextBrush");
        _overBrush = new SolidColorBrush(PaletteResources.Color("Lane1Color"));
        _counter = new TextBlock
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = _counterBrush,
        };
        ToolTipService.SetToolTip(_counter, $"Keep the summary within {SummaryLimit} characters");

        _description = new TextBox
        {
            PlaceholderText = "Description",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = DescriptionMaxHeight,
        };
        ScrollViewer.SetVerticalScrollBarVisibility(_description, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(_description, "Description");
        body.Children.Add(_description);

        var actions = new Grid { ColumnSpacing = 8 };
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _amend = new ToggleSwitch { OnContent = "Amend", OffContent = "Amend", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(_amend, "Amend");
        _loading = new ProgressRing { Width = 14, Height = 14, IsActive = false, Visibility = Visibility.Collapsed };
        Grid.SetColumn(_loading, 1);
        _commitText = new TextBlock { Text = "Commit" };
        _commitRing = new ProgressRing { Width = 14, Height = 14, IsActive = false, Visibility = Visibility.Collapsed };
        var commitContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        commitContent.Children.Add(_commitRing);
        commitContent.Children.Add(_commitText);
        _commit = new Button
        {
            Content = commitContent,
            Padding = new Thickness(12, 4, 12, 4),
            CornerRadius = new CornerRadius(12),
            Background = PaletteResources.Brush("BrandAccentBrush"),
            Foreground = new SolidColorBrush(PaletteResources.Color("OnAccentColor")),
        };
        ShowShortcuts();
        Grid.SetColumn(_counter, 3);
        Grid.SetColumn(_commit, 4);
        actions.Children.Add(_amend);
        actions.Children.Add(_loading);
        actions.Children.Add(_counter);
        actions.Children.Add(_commit);
        body.Children.Add(actions);
        _error = SettingsRows.ErrorText();
        _error.IsTextSelectionEnabled = true;
        _error.Visibility = Visibility.Collapsed;
        body.Children.Add(_error);

        // TextChanged comes after the text is set (asynchronously): the draft takes the field's text only when it differs,
        // so a field set from the draft never writes it back, whichever draft is current by then.
        _summary.TextChanged += (_, _) =>
        {
            if (!string.Equals(_session.Draft.Summary, _summary.Text, StringComparison.Ordinal))
                _session.Draft.Summary = _summary.Text;
            ShowState();
        };
        _description.TextChanged += (_, _) =>
        {
            if (!string.Equals(_session.Draft.Description, _description.Text, StringComparison.Ordinal))
                _session.Draft.Description = _description.Text;
        };
        // Set from the draft, the switch already reads as the draft: SetAmend does nothing then.
        _amend.Toggled += (_, _) => SetAmend(_amend.IsOn);
        _commit.Click += (_, _) => _ = CommitAsync();
    }

    /// <summary>The Commit button's tooltip with its live key ("Commit (Ctrl+Enter)"); the WIP panel runs the key
    /// (<see cref="WipPanel"/>). UI thread.</summary>
    internal void ShowShortcuts() =>
        ToolTipService.SetToolTip(_commit, _shortcuts.Help("Commit", ShortcutCommand.Commit));

    /// <summary>Focus Commit Message: the summary takes the keyboard focus.</summary>
    internal void FocusSummary() => _summary.Focus(FocusState.Keyboard);

    /// <summary>Stage All &amp; Commit may run: a summary, and no commit running or HEAD's message loading.</summary>
    internal bool CanSend =>
        RepoTabSession.NormalizeMessage(_summary.Text).Trim().Length > 0 && !CommitBusy && !_loadingMessage;

    /// <summary>Amend is on (the box stays shown with nothing staged, so an edited message is not lost).</summary>
    internal bool IsAmending => _session.Draft.Amend;

    /// <summary>The draft into the fields, <paramref name="staged"/> files to commit and <paramref name="changes"/>
    /// staged and unstaged files in all (Explain's). UI thread.</summary>
    internal void Show(int staged, int changes)
    {
        _staged = staged;
        ShowChanges(changes);
        ShowDraft();
#if HISTQ_QA
        AmendForSeam();
#endif
    }

    /// <summary>The counts changed (a write, a refresh): only the buttons follow. UI thread.</summary>
    internal void SetStaged(int staged, int changes)
    {
        _staged = staged;
        ShowChanges(changes);
        ShowState();
    }

    /// <summary>Explain is off while the panel lists no staged or unstaged file (<paramref name="changes"/>, the Mac's
    /// changeCount).</summary>
    private void ShowChanges(int changes) => SetUnavailable(_explain, changes == 0 ? "No changes to explain" : null);

    /// <summary>A write started or ended: the Commit button's ring and state follow. UI thread.</summary>
    internal void ShowState()
    {
        bool busy = CommitBusy;
        CommitDraft draft = _session.Draft;
        ShowCounter(_counter, _summary.Text, _counterBrush, _overBrush);
        _commitText.Text = draft.Amend ? "Amend Commit" : _staged == 1 ? "Commit 1 File" : $"Commit {_staged} Files";
        _commitRing.IsActive = busy;
        _commitRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        _commit.IsEnabled = CanCommit;
        _amend.IsEnabled = !busy;
        _loading.IsActive = _loadingMessage;
        _loading.Visibility = _loadingMessage ? Visibility.Visible : Visibility.Collapsed;
        SetUnavailable(_generate, GenerateUnavailable());
    }

    // MARK: The header's AI buttons

    private void AddToHeader(AIHookButton button, int column)
    {
        Grid.SetColumn(button, column);
        _header.Children.Add(button);
        button.SizeChanged += (_, _) => QueueFit();
    }

    /// <summary>One pair's own reason, on both instances (each setter runs the shown one's QA hook check).</summary>
    private static void SetUnavailable(AIHookButton[] pair, string? reason)
    {
        foreach (AIHookButton button in pair)
            button.Unavailable = reason;
    }

    /// <summary>The fit at Low priority after a size change: an AI click a QA hook queued runs first, on the button it
    /// was taken on. At most once per change.</summary>
    private void QueueFit()
    {
        if (_fitQueued)
            return;
        _fitQueued = true;
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, Fit))
            _fitQueued = false;
    }

    /// <summary>The labelled AI buttons while they fit beside the header's icon and title, else the icon-only ones.
    /// The room is the header's width (it is stretched to the card, never sized by its parts) less its padding, its
    /// icon and title columns and the gaps; the labelled width is the one they last showed with.</summary>
    private void Fit()
    {
        _fitQueued = false;
        if (_header.ActualWidth <= 0)
            return;
        double labelled = DrawnWidth(_explain[0]) + DrawnWidth(_generate[0]);
        if (labelled > 0)
            _labelledWidth = labelled;
        if (double.IsNaN(_labelledWidth))
            return;
        ColumnDefinitionCollection columns = _header.ColumnDefinitions;
        double room = _header.ActualWidth - _header.Padding.Left - _header.Padding.Right - columns[0].ActualWidth
            - columns[1].ActualWidth - (_header.ColumnSpacing * (columns.Count - 1));
        bool iconOnly = _labelledWidth > room;
        if (iconOnly == _iconOnly)
            return;
        _iconOnly = iconOnly;
        ShowPair(_explain);
        ShowPair(_generate);
    }

    /// <summary>The laid-out width of <paramref name="button"/> when it is drawn; 0 when not.</summary>
    private static double DrawnWidth(AIHookButton button) =>
        button.Visibility == Visibility.Visible ? button.DesiredSize.Width : 0;

    /// <summary>The pair's labelled or icon-only instance (<see cref="_iconOnly"/>): the other one hidden first, so a QA
    /// hook is never taken on the one going away.</summary>
    private void ShowPair(AIHookButton[] pair)
    {
        AIHookButton shown = _iconOnly ? pair[1] : pair[0];
        foreach (AIHookButton button in pair)
        {
            if (!ReferenceEquals(button, shown))
                button.Shown = false;
        }

        shown.Shown = true;
    }

    /// <summary>Why Generate Message cannot run (WIPPanel.generateUnavailable at ee39bcc): the amended message still
    /// loading, so a click never takes a stale one, or nothing staged (Amend covers the last commit); null when it
    /// can.</summary>
    private string? GenerateUnavailable()
    {
        if (_loadingMessage)
            return "Loading the last commit message";
        if (_staged == 0 && !_session.Draft.Amend)
            return "Stage changes first";
#if HISTQ_QA
        // `-HistqAI generate[,amend]`: the seam clicks once the branch is read and, with `amend`, the message is in.
        if (string.Equals(AIStub.SeamHook, "generate", StringComparison.Ordinal))
        {
            if (_session.ShownRefs is null)
                return "Reading the branches";
            if (AIStub.SeamOptions.Contains("amend") && !_session.Draft.Amend)
                return "Turning Amend on";
        }
#endif
        return null;
    }

    /// <summary>Generate Message's click: the result card opens in this call with the commit message job (summary only
    /// and Amend as they are now, the box's message when amending); Apply fills the fields.</summary>
    private void Generate()
    {
        if (XamlRoot is not { } root || GenerateUnavailable() is not null)
            return;
        bool summaryOnly = AISetup.Shared.CommitSummaryOnly;
        var job = new AIJob.CommitMessage(summaryOnly, _session.Draft.Amend, Message());
        _session.StartAI(job, root, answer => ApplyMessage(answer, summaryOnly));
    }

    /// <summary>Apply of a generated message (RepoSession.applyAICommitMessage at ee39bcc): its first line into the
    /// summary and the rest into the description; with <paramref name="summaryOnly"/> the description the user typed
    /// stays. UI thread.</summary>
    private void ApplyMessage(string answer, bool summaryOnly)
    {
        (string summary, string description) = AIJob.MessageParts(answer);
        CommitDraft draft = _session.Draft;
        draft.Summary = summary;
        if (!summaryOnly)
            draft.Description = description;
        ShowDraft();
    }

#if HISTQ_QA
    /// <summary><c>-HistqAI generate,amend</c> turned Amend on (once per launch).</summary>
    private static bool s_seamAmendTaken;

    /// <summary><c>-HistqAI generate,amend</c>: Amend on as the switch does, once, so the last message loads before the
    /// hook clicks (WIPPanel.swift's DEBUG task at ee39bcc).</summary>
    private void AmendForSeam()
    {
        if (s_seamAmendTaken || !string.Equals(AIStub.SeamHook, "generate", StringComparison.Ordinal)
            || !AIStub.SeamOptions.Contains("amend") || _session.Draft.Amend)
        {
            return;
        }

        s_seamAmendTaken = true;
        AIStub.Log("amend on");
        SetAmend(true);
        ShowDraft();
    }
#endif

    /// <summary>The characters left of the summary's <see cref="SummaryLimit"/>, below 0 in <paramref name="over"/>
    /// (also the Edit Message editor's counter).</summary>
    internal static void ShowCounter(TextBlock counter, string summary, Brush normal, Brush over)
    {
        int left = SummaryLimit - new StringInfo(RepoTabSession.NormalizeMessage(summary)).LengthInTextElements;
        counter.Text = left.ToString(CultureInfo.CurrentCulture);
        counter.Foreground = left < 0 ? over : normal;
    }

    private bool CommitBusy => _session.IsBusy(new WriteKey(WriteAction.Commit));

    private bool CanCommit =>
        RepoTabSession.NormalizeMessage(_summary.Text).Trim().Length > 0 && (_session.Draft.Amend || _staged > 0)
        && !CommitBusy && !_loadingMessage;

    /// <summary>The summary, a blank line and the description (when there is one), each normalised and trimmed.</summary>
    private string Message()
    {
        string summary = RepoTabSession.NormalizeMessage(_summary.Text).Trim();
        string description = RepoTabSession.NormalizeMessage(_description.Text).Trim();
        return description.Length == 0 ? summary : summary + "\n\n" + description;
    }

    private void ShowDraft()
    {
        CommitDraft draft = _session.Draft;
        if (!string.Equals(_summary.Text, draft.Summary, StringComparison.Ordinal))
            _summary.Text = draft.Summary;
        if (!string.Equals(_description.Text, draft.Description, StringComparison.Ordinal))
            _description.Text = draft.Description;
        if (_amend.IsOn != draft.Amend)
            _amend.IsOn = draft.Amend;
        ShowState();
    }

    /// <summary>On: keeps what was typed and loads HEAD's message into the fields. Off: puts the typed text back.</summary>
    private void SetAmend(bool on)
    {
        CommitDraft draft = _session.Draft;
        if (on == draft.Amend)
            return;
        draft.Amend = on;
        if (on)
        {
            draft.SavedSummary = draft.Summary;
            draft.SavedDescription = draft.Description;
            _ = LoadLastMessageAsync();
        }
        else
        {
            _load++;
            _loadingMessage = false;
            draft.Summary = draft.SavedSummary;
            draft.Description = draft.SavedDescription;
            draft.LoadedSummary = draft.LoadedDescription = null;
            ShowDraft();
        }

        ShowState();
    }

    /// <summary>HEAD's raw message off the UI thread, into the fields while Amend is still on: its first line, then
    /// the rest (the blank line after the first line left out), normalised.</summary>
    private async Task LoadLastMessageAsync()
    {
        int load = ++_load;
        ShowError(null);
        _loadingMessage = true;
        ShowState();
        RepoTabSession session = _session;
        string? message = null;
        string? failure = null;
        try
        {
            message = await Task.Run(() => session.LastMessageAsync());
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception error)
        {
            failure = RepoTabSession.WriteMessage(error);
        }

        if (load != _load)
            return;
        _loadingMessage = false;
        CommitDraft draft = _session.Draft;
        if (message is not null && draft.Amend)
        {
            string text = RepoTabSession.NormalizeMessage(message).TrimEnd('\n');
            int newline = text.IndexOf('\n', StringComparison.Ordinal);
            draft.Summary = newline < 0 ? text : text[..newline];
            draft.Description = newline < 0 ? "" : text[(newline + 1)..].TrimStart('\n');
            draft.LoadedSummary = draft.Summary;
            draft.LoadedDescription = draft.Description;
            ShowDraft();
        }
        else if (failure is not null)
        {
            ShowError(failure);
        }

        ShowState();
    }

    /// <summary>Commit or Amend: the box cleared at once, then the write; true when it went through. On failure the
    /// draft comes back into an empty box; else, decided at the failure before its toast shows
    /// (<see cref="RepoOperation.LostMessage"/>), the failure's one card carries the message, Put Back Message (the
    /// draft as it was at the click, over what the box holds then, as the Mac's) and an Ask AI that sends it too (the
    /// Mac's <c>askAIAboutFailure(commitMessage:)</c>); an Ask AI on a failure put back sends git's output
    /// only.</summary>
    internal async Task<bool> CommitAsync()
    {
        if (!CanCommit)
            return false;
        CommitDraft draft = _session.Draft.Copy();
        string message = Message();
        bool amend = draft.Amend;
        // Unedited since Amend loaded HEAD's message: amend keeps it byte for byte (--no-edit).
        bool unchanged = amend && draft.LoadedSummary is { } loadedSummary && draft.LoadedDescription is { } loadedDescription
            && string.Equals(RepoTabSession.NormalizeMessage(_summary.Text), loadedSummary, StringComparison.Ordinal)
            && string.Equals(RepoTabSession.NormalizeMessage(_description.Text), loadedDescription, StringComparison.Ordinal);
        _load++;
        ShowError(null);
        _session.Draft = new CommitDraft();
        ShowDraft();
        // Decided at the failure, before its toast (a stop on conflicts too): the box changed meanwhile (text typed, or
        // Amend on), so the message is not put back and goes on the failure's card. Final: a message on the card is
        // never put back as well.
        bool onCard = false;
        LostMessage? Lost()
        {
            if (_session.Draft.IsEmpty)
                return null;
            onCard = true;
            return new LostMessage(message, () => PutBack(draft));
        }

        Task<bool> write = amend
            ? _session.AmendAsync(unchanged ? null : message, Lost)
            : _session.CommitAsync(message, Lost);
        ShowState();
        if (await write)
            return true;
        if (!onCard && _session.Draft.IsEmpty)
        {
            _session.Draft = draft;
            ShowDraft();
        }

        return false;
    }

    /// <summary>The failure card's Put Back Message: the box takes a copy of <paramref name="draft"/> (the draft at the
    /// Commit click; typing after this never changes it) over what it holds now, as the Mac's
    /// <c>session.commitDraft = draft</c>; an Amend load still running is dropped. UI thread.</summary>
    private void PutBack(CommitDraft draft)
    {
        _load++;
        _loadingMessage = false;
        ShowError(null);
        _session.Draft = draft.Copy();
        ShowDraft();
    }

    /// <summary>Shows <paramref name="failure"/> (raw: redacted and sanitized here) under the box; null hides
    /// it.</summary>
    private void ShowError(string? failure)
    {
        _error.Text = failure is null
            ? string.Empty
            : DisplayText.Sanitize(DisplayText.RedactUrlCredentials(failure).Trim(), ErrorLength);
        _error.Visibility = failure is null ? Visibility.Collapsed : Visibility.Visible;
    }
}
