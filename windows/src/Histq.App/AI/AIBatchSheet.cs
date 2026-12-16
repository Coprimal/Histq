// Suggest All (conflict editor): one suggestion per unresolved conflict region of the open file, asked one region after
// another (one request per region). Each region's prompt is built by the session's prompt builder
// (RepoTabSession.AIPromptFor), so the intent, the conflict instructions and the `.aiignore` check apply to every request.
// Apply writes the chosen answers in one step (RepoTabSession.ApplyAIResolutions), which Undo AI takes back. Ported from
// AIBatchSheet.swift at ee39bcc (AIBatch 9-75, AIBatchSheet 77-218, AIBatchRow 220-267).
//
// Windows:
// - The card is a Popup over the window (a scrim and the card), as the result card is (AIResultSheet.cs): it takes the
//   keyboard focus, keeps Tab inside itself, handles Escape (Cancel while asking, else Close) and Enter (Apply N) itself,
//   gives the focus back when it closes, and holds the window's DialogGate while it shows.
// - The batch is driven on the UI thread by awaits; each region's prompt, key read and stream run on workers (AIRun).
//   There is no deinit: the session's CloseAI (Cancel, Close, Apply, the tab hidden, closed or unmounted, the window
//   closed) cancels the batch and the region being asked.
// - Each row redraws on its own run's changes; the answer, the reason and the error are plain TextBlock text
//   (selectable): model output is never parsed and never becomes a Hyperlink.
// - The Use switch is a check box (a ToggleSwitch has no mini size).
using System.Globalization;
using Histq.App.AI.Chat;
using Histq.App.Hosting;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using VirtualKey = Windows.System.VirtualKey;

namespace Histq.App.AI;

/// <summary>
/// Suggest All's regions and their runs (the Mac's <c>AIBatch</c>): <see cref="Start"/> asks them in turn, the next once
/// the previous run ended; <see cref="Cancel"/> stops the whole batch and the regions that finished stay usable. A
/// region is in <see cref="Uses"/> as soon as it finishes with an answer. UI thread, but for the runs' prompt builders
/// and streams, which run on workers.
/// </summary>
internal sealed class AIBatch
{
    /// <summary>The regions (indices in <see cref="Targets"/>) Apply writes.</summary>
    private readonly HashSet<int> _use = [];

    private bool _started;
    private bool _cancelled;

    internal AIBatch(IReadOnlyList<AIResolutionTarget> targets, AIProvider provider, string model)
    {
        ArgumentNullException.ThrowIfNull(targets);
        Targets = targets;
        // A region's Apply is the batch's (Apply N), never its run's.
        Runs = [.. targets.Select(target => new AIRun(new AIJob.Resolution(target), provider, model, static _ => { }))];
    }

    /// <summary>Where the batch stands changed (a region started or ended, a Use switch, the end, Cancel). A run's own
    /// changes (its preview) come through its <see cref="AIRun.Changed"/>. UI thread.</summary>
    internal event Action? Changed;

    /// <summary>Region <c>index</c>'s run was started (its prompt is being built). UI thread.</summary>
    internal event Action<int>? RegionStarted;

    /// <summary>Region <c>index</c>'s run ended with an answer or a failure (not by Cancel). UI thread.</summary>
    internal event Action<int>? RegionEnded;

    /// <summary>The batch stopped asking: its last region ended, or Cancel. Once. UI thread.</summary>
    internal event Action? Ended;

    internal IReadOnlyList<AIResolutionTarget> Targets { get; }

    /// <summary>One run per target, in the same order.</summary>
    internal IReadOnlyList<AIRun> Runs { get; }

    /// <summary>Regions are still being asked; false once the last one ended, or after Cancel.</summary>
    internal bool IsRunning { get; private set; }

    /// <summary>How many regions' runs started (the others wait or, after Cancel, were never asked).</summary>
    internal int Started { get; private set; }

    /// <summary>The regions that finished with an answer.</summary>
    internal int Succeeded => Runs.Count(run => run.Answer is not null);

    /// <summary>The regions whose run failed.</summary>
    internal int Failed => Runs.Count(run => run.Phase == AIRun.RunPhase.Failed);

    /// <summary>The finished answers of the regions in use, in region order: what Apply writes.</summary>
    internal IReadOnlyList<(AIResolutionTarget Target, string Answer)> Chosen
    {
        get
        {
            var chosen = new List<(AIResolutionTarget, string)>();
            for (int index = 0; index < Targets.Count; index++)
            {
                if (_use.Contains(index) && Runs[index].Answer is { } answer)
                    chosen.Add((Targets[index], answer));
            }

            return chosen;
        }
    }

    /// <summary>Whether Apply writes region <paramref name="index"/>'s answer.</summary>
    internal bool Uses(int index) => _use.Contains(index);

    /// <summary>A row's Use switch: only a finished region can be used.</summary>
    internal void SetUse(int index, bool on)
    {
        if (index < 0 || index >= Runs.Count || (on && Runs[index].Answer is null))
            return;
        if (on ? _use.Add(index) : _use.Remove(index))
            Changed?.Invoke();
    }

    /// <summary>
    /// Asks the regions one after another: region i's run starts with <paramref name="promptFor"/>(its job) (taken at
    /// its start, as the Mac's <c>aiPrompt(for:)</c>) once region i - 1's run ended, however it ended; a region that
    /// finished with an answer is used. Once. UI thread.
    /// </summary>
    internal void Start(Func<AIJob, Func<CancellationToken, Task<(AIPrompt Prompt, string? IgnoreDigest)>>> promptFor)
    {
        ArgumentNullException.ThrowIfNull(promptFor);
        if (_started || _cancelled)
            return;
        _started = true;
        IsRunning = true;
        _ = RunAsync(promptFor);
    }

    /// <summary>Cancel: stops the batch and the region being asked; the finished regions keep their answers. UI
    /// thread.</summary>
    internal void Cancel()
    {
        if (_cancelled)
            return;
        _cancelled = true;
        foreach (AIRun run in Runs)
            run.Cancel();
        if (!IsRunning)
            return;
        IsRunning = false;
        Changed?.Invoke();
        Ended?.Invoke();
    }

    /// <summary>The batch's body: starts and resumes on the UI thread.</summary>
    private async Task RunAsync(Func<AIJob, Func<CancellationToken, Task<(AIPrompt Prompt, string? IgnoreDigest)>>> promptFor)
    {
        try
        {
            for (int index = 0; index < Runs.Count && !_cancelled; index++)
            {
                AIRun run = Runs[index];
                Started = index + 1;
                // Resumed on its own dispatcher turn, never inside the run's end.
                var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                run.Start(promptFor(run.Job), () => ended.TrySetResult());
                Changed?.Invoke();
                RegionStarted?.Invoke(index);
                await ended.Task;
                if (_cancelled)
                    return;
                if (run.Answer is not null)
                    _use.Add(index);
                Changed?.Invoke();
                RegionEnded?.Invoke(index);
            }
        }
        catch (Exception error)
        {
            // Not awaited: an exception here would go unobserved; the regions asked keep what they have.
            CrashLog.Recovered("AIBatch (stopped)", error);
            foreach (AIRun run in Runs)
                run.Cancel();
        }

        if (_cancelled || !IsRunning)
            return;
        IsRunning = false;
        Changed?.Invoke();
        Ended?.Invoke();
    }
}

/// <summary>
/// Suggest All's card over the window (the Mac's <c>AIBatchSheet</c>): one row per region, each waiting, writing,
/// finished (its reason and answer preview, with a Use switch), failed (its redacted error) or stopped. Cancel stops the
/// batch and keeps the card; Close closes it; Continue in Chat seeds the tab's chat with the finished regions; Apply N
/// writes the chosen answers (<see cref="RepoTabSession.ApplyAIResolutions"/>) and closes the card, or keeps it open with
/// why it wrote nothing. Made and shown by <see cref="RepoTabSession.SuggestAll"/> in the click's call, closed by
/// <see cref="RepoTabSession.CloseAIBatch"/>. UI thread.
/// </summary>
internal sealed partial class AIBatchSheet : Grid
{
    private const double CardWidth = 560;

    /// <summary>The rows' box: the result card's preview height and 80 more (the Mac's).</summary>
    private const double ListHeight = 240 + 80;

    /// <summary>The card's distance from the window's edges at least.</summary>
    private const double EdgeMargin = 24;

    private readonly XamlRoot _root;
    private readonly RepoTabSession _session;
    private readonly AIBatch _batch;
    private readonly Popup _popup;
    private readonly Border _card;
    private readonly Row[] _rows;
    private readonly TextBlock _error;
    private readonly Button _close;
    private readonly Button _continue;
    private readonly Button _apply;

    /// <summary>What had the focus when the card opened: it gets it back when the card closes.</summary>
    private readonly FrameworkElement? _restoreFocus;

    private bool _closed;
    private bool _endAnnounced;

    /// <summary>Why the last Apply wrote nothing (the session's reason); shown under the rows.</summary>
    private string? _applyError;

    /// <summary>The card holds the window's dialog gate: released when it closes.</summary>
    private bool _holdsGate;

    private AIBatchSheet(XamlRoot root, RepoTabSession session, AIBatch batch)
    {
        _root = root;
        _session = session;
        _batch = batch;
        Background = new SolidColorBrush(PaletteResources.Color("ScrimColor"));
        TabFocusNavigation = KeyboardNavigationMode.Cycle;

        string path = DisplayText.Sanitize(batch.Targets.Count > 0 ? batch.Targets[0].Path : "");
        string regions = batch.Targets.Count == 1
            ? "1 conflict"
            : batch.Targets.Count.ToString(CultureInfo.CurrentCulture) + " conflicts";
        string title = $"Resolve {regions} of {path}";
        _card = new Border
        {
            Width = CardWidth,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            BorderBrush = PaletteResources.Brush("RaisedRimBrush"),
            Background = new SolidColorBrush(PaletteResources.Color("SheetCardOpaqueColor")),
        };
        AutomationProperties.SetName(_card, title);
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _card.Child = layout;
        Children.Add(_card);

        // Header: the sparkles, the title and "Provider · model".
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Padding = new Thickness(16, 14, 16, 12) };
        FrameworkElement sparkles = AIChatBubble.Sparkles(16, new SolidColorBrush(Microsoft.UI.Colors.White));
        sparkles.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(sparkles);
        var titles = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center, MaxWidth = CardWidth - 64 };
        var heading = new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        ToolTipService.SetToolTip(heading, title);
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        titles.Children.Add(heading);
        if (batch.Runs.Count > 0)
        {
            titles.Children.Add(new TextBlock
            {
                // The model is typed by the user: shown on one line.
                Text = $"{batch.Runs[0].Provider.DisplayName} · {DisplayText.Sanitize(batch.Runs[0].Model)}",
                FontSize = 12,
                Opacity = 0.6,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }

        header.Children.Add(titles);
        layout.Children.Add(header);

        // The rows, then Apply's error.
        var body = new StackPanel { Spacing = 4, Margin = new Thickness(16, 0, 16, 0) };
        Grid.SetRow(body, 1);
        var list = new StackPanel();
        _rows = new Row[batch.Targets.Count];
        for (int index = 0; index < _rows.Length; index++)
        {
            if (index > 0)
                list.Children.Add(new Border { Height = 1, Background = PaletteResources.Brush("SheetCardBorderBrush") });
            _rows[index] = new Row(this, index);
            list.Children.Add(_rows[index].View);
        }

        var box = new Border
        {
            Height = ListHeight,
            CornerRadius = new CornerRadius(7),
            Background = new SolidColorBrush(PaletteResources.Color("InputSurfaceColor")),
            Child = new ScrollViewer
            {
                Content = list,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            },
        };
        body.Children.Add(box);
        _error = PlainText();
        _error.Foreground = new SolidColorBrush(AIChatMessageView.ErrorTone);
        body.Children.Add(_error);
        layout.Children.Add(body);

        // The footer: Cancel or Close, Continue in Chat, Apply N.
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(16, 14, 16, 16),
        };
        Grid.SetRow(footer, 2);
        _close = PrUi.TextButton("Cancel");
        _close.Click += (_, _) => CancelOrClose();
        _continue = PrUi.TextButton("Continue in Chat");
        ToolTipService.SetToolTip(_continue, "Close this card and go on in the chat");
        _continue.Click += (_, _) => ContinueInChat();
        _apply = PrUi.TextButton("Apply 0", prominent: true);
        ToolTipService.SetToolTip(_apply, "Replace the chosen conflicts' Output (not saved until you click Save)");
        AutomationProperties.SetHelpText(_apply, "Replace the chosen conflicts' Output (not saved until you click Save)");
        _apply.Click += (_, _) => Apply();
        foreach (Button button in new[] { _close, _continue, _apply })
            footer.Children.Add(button);
        layout.Children.Add(footer);

        KeyDown += OnKeyDown;
        Loaded += (_, _) =>
        {
            if (!_closed)
                _close.Focus(FocusState.Programmatic);
        };

        _restoreFocus = FocusManager.GetFocusedElement(root) as FrameworkElement;
        _popup = new Popup { Child = this, XamlRoot = root, IsLightDismissEnabled = false };
        _batch.Changed += OnBatchChanged;
        _batch.RegionStarted += OnRegionStarted;
        _batch.RegionEnded += OnRegionEnded;
        _batch.Ended += OnBatchEnded;
        foreach (Row row in _rows)
            row.Attach();
        _root.Changed += OnRootChanged;
        Resize();
        Show();
    }

    /// <summary>QA: the card was shown, in the click's call, after its batch started.</summary>
    partial void QaShown();

    /// <summary>QA: region <paramref name="index"/>'s run was started (its prompt is being built).</summary>
    partial void QaRegionStarted(int index);

    /// <summary>QA: region <paramref name="index"/>'s run ended with an answer or a failure (its run says which).</summary>
    partial void QaRegionEnded(int index);

    /// <summary>QA: the batch stopped asking (its last region ended, or Cancel): how many regions have an answer and how
    /// many failed (the Mac's <c>batch finished ok=&lt;n&gt; failed=&lt;m&gt;</c>).</summary>
    partial void QaFinished(int ok, int failed);

    /// <summary>QA: an action of the card (<c>apply</c>, <c>cancel</c>, <c>close</c>, <c>continue</c>,
    /// <c>escape</c>), before it runs.</summary>
    partial void QaAction(string action);

    /// <summary>QA: Apply N wrote <paramref name="regions"/> (indices into <see cref="ThreeWayMerge.Regions"/>, region
    /// order), or wrote nothing and <paramref name="refusal"/> says why (the Mac's <c>apply-batch regions [...]
    /// error ...</c>).</summary>
    partial void QaApplied(IReadOnlyList<int> regions, string? refusal);

    /// <summary>Opens the card of <paramref name="batch"/> over <paramref name="root"/>'s window, in this call, holding
    /// the window's <see cref="DialogGate"/> while it shows (the Mac counts the batch in <c>hasModal</c>). The caller
    /// tells <see cref="AnnounceShown"/> once it holds the card and started the batch.</summary>
    internal static AIBatchSheet Show(XamlRoot root, RepoTabSession session, AIBatch batch)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(batch);
        var sheet = new AIBatchSheet(root, session, batch);
        sheet._holdsGate = DialogGate.TryEnter(root);
        sheet._popup.IsOpen = true;
        return sheet;
    }

    /// <summary>The card shows and its batch started (<see cref="RepoTabSession.SuggestAll"/>, in the click's call): the
    /// QA hook may close it, the tab or the window from here.</summary>
    internal void AnnounceShown()
    {
        if (!_closed)
            QaShown();
    }

    /// <summary>The batch this card shows.</summary>
    internal AIBatch Batch => _batch;

    /// <summary>The card is closed (it is gone from the window).</summary>
    internal bool IsClosed => _closed;

    /// <summary>Why the last Apply N wrote nothing (the card stays open); null when none was refused.</summary>
    internal string? ApplyError => _applyError;

    // MARK: Actions (the buttons, Escape and Enter; QA seams call them as the buttons do)

    /// <summary>Cancel while regions are asked (the batch stops, the card and the finished regions stay), else
    /// Close.</summary>
    internal void CancelOrClose()
    {
        if (_closed)
            return;
        if (_batch.IsRunning)
        {
            QaAction("cancel");
            _batch.Cancel();
        }
        else
        {
            QaAction("close");
            _session.CloseAIBatch();
        }
    }

    /// <summary>Apply N: the chosen answers written in one Undo AI step, then the card closes; when the session wrote
    /// nothing the card stays open with why. Nothing without a chosen answer.</summary>
    internal void Apply()
    {
        IReadOnlyList<(AIResolutionTarget Target, string Answer)> chosen = _batch.Chosen;
        if (_closed || chosen.Count == 0)
            return;
        QaAction("apply");
        _applyError = _session.ApplyAIResolutions(chosen);
        QaApplied([.. chosen.Select(item => item.Target.Region)], _applyError);
        if (_applyError is null)
            _session.CloseAIBatch();
        else
            Show();
    }

    /// <summary>Continue in Chat: closes the card and seeds the tab's chat with the finished regions (once the batch
    /// stopped).</summary>
    internal void ContinueInChat()
    {
        if (_closed || _batch.IsRunning || !CanContinue)
            return;
        QaAction("continue");
        _session.ContinueInChat(_batch);
    }

    private bool CanContinue => _batch.Runs.Any(run => run.Answer is not null && run.Prompt is not null);

    /// <summary>Takes the card out of the window and gives the focus back (<see cref="RepoTabSession.CloseAIBatch"/>,
    /// which cancels the batch first). Once.</summary>
    internal void Dismiss()
    {
        if (_closed)
            return;
        _closed = true;
        _batch.Changed -= OnBatchChanged;
        _batch.RegionStarted -= OnRegionStarted;
        _batch.RegionEnded -= OnRegionEnded;
        _batch.Ended -= OnBatchEnded;
        foreach (Row row in _rows)
            row.Detach();
        _root.Changed -= OnRootChanged;
        _popup.IsOpen = false;
        _popup.Child = null;
        if (_holdsGate)
        {
            _holdsGate = false;
            DialogGate.Exit(_root);
        }

        if (_restoreFocus is { IsLoaded: true } element && ReferenceEquals(element.XamlRoot, _root))
            element.Focus(FocusState.Programmatic);
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (_closed)
            return;
        if (args.Key == VirtualKey.Escape)
        {
            args.Handled = true;
            QaAction("escape");
            CancelOrClose();
        }
        else if (args.Key == VirtualKey.Enter && args.OriginalSource is not ButtonBase && _batch.Chosen.Count > 0)
        {
            // A focused button or check box takes its own Enter; anywhere else in the card Enter is Apply N.
            args.Handled = true;
            Apply();
        }
    }

    // MARK: Drawing

    private void OnBatchChanged() => Show();

    private void OnRegionStarted(int index)
    {
        if (!_closed)
            QaRegionStarted(index);
    }

    private void OnRegionEnded(int index)
    {
        if (!_closed)
            QaRegionEnded(index);
    }

    private void OnBatchEnded()
    {
        if (_closed || _endAnnounced)
            return;
        _endAnnounced = true;
        Show();
        QaFinished(_batch.Succeeded, _batch.Failed);
    }

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Resize();

    private void Resize()
    {
        Width = _root.Size.Width;
        Height = _root.Size.Height;
        _card.MaxHeight = Math.Max(0, _root.Size.Height - 2 * EdgeMargin);
    }

    /// <summary>Draws the batch as it is now: every row's status, the footer and Apply's error.</summary>
    private void Show()
    {
        if (_closed)
            return;
        foreach (Row row in _rows)
            row.Show();
        bool running = _batch.IsRunning;
        string close = running ? "Cancel" : "Close";
        if (!string.Equals(_close.Content as string, close, StringComparison.Ordinal))
        {
            _close.Content = close;
            AutomationProperties.SetName(_close, close);
            ToolTipService.SetToolTip(_close, running ? "Stop asking; the finished suggestions stay" : "Close");
        }

        _continue.Visibility = !running && CanContinue ? Visibility.Visible : Visibility.Collapsed;
        int count = _batch.Chosen.Count;
        string apply = "Apply " + count.ToString(CultureInfo.CurrentCulture);
        if (!string.Equals(_apply.Content as string, apply, StringComparison.Ordinal))
        {
            _apply.Content = apply;
            AutomationProperties.SetName(_apply, apply);
        }

        _apply.IsEnabled = count > 0;
        SetText(_error, _applyError ?? "");
    }

    private static void SetText(TextBlock block, string text)
    {
        if (!string.Equals(block.Text, text, StringComparison.Ordinal))
            block.Text = text;
        block.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Plain, selectable, wrapped text: model output and errors are never parsed.</summary>
    private static TextBlock PlainText() => new()
    {
        TextWrapping = TextWrapping.Wrap,
        IsTextSelectionEnabled = true,
        Visibility = Visibility.Collapsed,
    };

    protected override AutomationPeer OnCreateAutomationPeer() => new SheetAutomationPeer(this);

    /// <summary>One region's row (AIBatchRow): "Conflict k" and its status (the Use switch once finished, "Failed",
    /// "Writing…" with its spinner, "Waiting" or "Stopped"), its reason, its answer (or the preview so far, 6 lines at
    /// most) and its error. Redrawn on its own run's changes.</summary>
    private sealed class Row
    {
        private readonly AIBatchSheet _sheet;
        private readonly int _index;
        private readonly AIRun _run;
        private readonly CheckBox _use;
        private readonly StackPanel _writing;
        private readonly ProgressRing _spinner;
        private readonly TextBlock _status;
        private readonly TextBlock _reason;
        private readonly TextBlock _text;
        private readonly TextBlock _error;

        public Row(AIBatchSheet sheet, int index)
        {
            _sheet = sheet;
            _index = index;
            _run = sheet._batch.Runs[index];
            string number = (sheet._batch.Targets[index].Conflict + 1).ToString(CultureInfo.CurrentCulture);
            var view = new StackPanel { Spacing = 6, Padding = new Thickness(11, 8, 11, 8) };
            var top = new Grid { ColumnSpacing = 8 };
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            top.Children.Add(new TextBlock
            {
                Text = "Conflict " + number,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var status = new Grid { VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(status, 1);
            _use = new CheckBox { Content = "Use", MinWidth = 0, Visibility = Visibility.Collapsed };
            ToolTipService.SetToolTip(_use, "Apply this suggestion");
            AutomationProperties.SetName(_use, "Use conflict " + number);
            _use.Click += (_, _) => _sheet._batch.SetUse(_index, _use.IsChecked == true);
            _spinner = PrUi.Spinner();
            AutomationProperties.SetName(_spinner, "Writing");
            _writing = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Visibility = Visibility.Collapsed };
            _writing.Children.Add(_spinner);
            _writing.Children.Add(new TextBlock { Text = "Writing…", Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center });
            _status = new TextBlock { Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
            status.Children.Add(_use);
            status.Children.Add(_writing);
            status.Children.Add(_status);
            top.Children.Add(status);
            view.Children.Add(top);
            // Plain text only: the reason and the answer are steered by repo content.
            _reason = PlainText();
            _reason.Opacity = 0.6;
            _text = PlainText();
            _text.FontFamily = new FontFamily("Consolas");
            _text.MaxLines = 6;
            _text.TextTrimming = TextTrimming.CharacterEllipsis;
            _error = PlainText();
            _error.Foreground = new SolidColorBrush(AIChatMessageView.ErrorTone);
            view.Children.Add(_reason);
            view.Children.Add(_text);
            view.Children.Add(_error);
            AutomationProperties.SetName(view, "Conflict " + number);
            View = view;
        }

        public StackPanel View { get; }

        public void Attach() => _run.Changed += Show;

        public void Detach()
        {
            _run.Changed -= Show;
            PrUi.SetSpinner(_spinner, false);
        }

        /// <summary>The Use switch once finished; else where the region stands (the run's own phase can't tell: a run
        /// not asked yet or stopped by Cancel is still preparing or streaming).</summary>
        public void Show()
        {
            if (_sheet._closed)
                return;
            AIBatch batch = _sheet._batch;
            string? status = null;
            bool writing = false;
            if (_run.Answer is not null)
            {
                _use.IsChecked = batch.Uses(_index);
            }
            else if (_run.Phase == AIRun.RunPhase.Failed)
            {
                status = "Failed";
            }
            else if (batch.IsRunning && _index == batch.Started - 1)
            {
                writing = true;
            }
            else
            {
                status = batch.IsRunning ? "Waiting" : "Stopped";
            }

            _use.Visibility = _run.Answer is not null ? Visibility.Visible : Visibility.Collapsed;
            _writing.Visibility = writing ? Visibility.Visible : Visibility.Collapsed;
            PrUi.SetSpinner(_spinner, writing);
            SetText(_status, status ?? "");
            SetText(_reason, _run.Reason ?? "");
            SetText(_text, _run.Answer ?? _run.Preview);
            SetText(_error, _run.Phase == AIRun.RunPhase.Failed ? _run.Error ?? "" : "");
        }
    }

    /// <summary>The card in UI Automation: a Window-like pane named by its title, so vmpal_tree finds its buttons under
    /// it.</summary>
    private sealed partial class SheetAutomationPeer(AIBatchSheet owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;

        protected override string GetClassNameCore() => nameof(AIBatchSheet);

        protected override string GetNameCore() => "Suggest All: " + AutomationProperties.GetName(owner._card);

        protected override bool IsControlElementCore() => true;
    }
}
