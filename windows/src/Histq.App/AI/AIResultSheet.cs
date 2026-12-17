// The AI actions' result card, opened by the AI buttons that write text: Generate Message (commit box), Improve (a reword
// row of the interactive rebase), the squash's Generate and the Create Pull Request form's Generate. A click opens the
// card in its own call with a skeleton (its spinner fades in after SpinnerDelay); the job's content is read and the
// prompt built off the UI thread, then the answer streams in as a preview (`AIPrompt.Preview`), coalesced as the chat's
// is: the first words at once, then at most every 50 ms. Apply hands only `AIPrompt.Answer` to the job's target (the
// caller's callback) and closes the card. Copy copies the answer; Regenerate runs the same job again in a fresh card;
// Continue in Chat seeds the tab's chat with the job's data blocks; Cancel, Escape and Close stop the stream at once and
// close the card. Errors show their redacted text, never a key. Ported from AIResultSheet.swift at ee39bcc (AIJob 13-65,
// AIJobError 91-110, AIRun 112-228, AIResultSheet 230-498).
//
// The conflict editor's Suggest Resolution (phase 10 of M9; AIResultSheet.swift 27, 40, 53, 67-90 (AIResolutionTarget),
// 135-228 (the reason line), 302, 365-381 and 421-427 (the resolution's Apply) at ee39bcc): its card shows the
// answer's short reason (plain text, secondary, never applied) over the answer (monospaced), and Apply goes to the
// session's `ApplyAIResolutions` (RepoTabSession.Conflict.cs): the region's Output replaced as a manual edit, never
// saved or staged; when the editor no longer shows that load, file or conflict the card stays open with the Mac's reason.
//
// Windows:
// - The card is a Popup over the window (a scrim and the card), never a ContentDialog: the rebase sheet and the Create
//   Pull Request form are ContentDialogs, and only one of those can be open in a window, so the card shows over them
//   (a Popup opened later draws above the dialog). It takes the keyboard focus, keeps Tab inside itself, handles Escape
//   (close) and Enter (Apply) itself (the answer moves the focus from Cancel to Apply, the default action), and gives
//   the focus back to what had it when it closes. Over no form it holds the window's DialogGate while it shows (the
//   Mac's `hasModal` counts the card), so Undo, Redo and the other dialogs wait for it.
// - The jobs here are the result card's only: Explain opens in the tab's chat (RepoTabSession.ExplainCommitInChat,
//   ExplainWorkingChangesInChat and ExplainConflictInChat), and Suggest All has its own card (AIBatchSheet.cs). Apply
//   goes to the caller's callback (the Mac's `onApply`), but a resolution's, which is the session's own; the Mac's own
//   commit box apply is `AIJob.MessageParts` here, which the commit box calls.
// - The stream is read on a worker: its pieces are queued on the run and at most one drain is queued on the UI thread
//   at a time, at once while the preview shows nothing, then at most every 50 ms (the Mac throttles the preview's
//   update the same way on the main actor). The run's end drains what is left first.
// - The answer, the preview and the error are plain TextBlock text (selectable): model output is never parsed as XAML,
//   HTML or Markdown here, and never becomes a Hyperlink (the four jobs' answers are verbatim text on the Mac too).
// - In a window too short for the whole card (its MaxHeight) the preview box gives way, its text scrolling, so the
//   footer's buttons always show (M11 task 14.2); the Mac's preview keeps its fixed height.
using System.Diagnostics;
using System.Text;
using Histq.App.AI.Chat;
using Histq.App.Hosting;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Dispatching;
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

/// <summary>What an AI button of the result card asks for (the Mac's <c>AIJob</c> without Explain, which opens in the
/// chat).</summary>
internal abstract record AIJob
{
    private AIJob()
    {
    }

    /// <summary>The commit box's Generate Message. <paramref name="SummaryOnly"/>: Settings › AI › Summary only, taken at
    /// the click (Apply then keeps the description). <paramref name="Amend"/>: Amend was on, so the message describes the
    /// whole amended commit; <paramref name="CurrentMessage"/> is the commit box's message at the click (the one being
    /// amended; sent only with <paramref name="Amend"/>).</summary>
    internal sealed record CommitMessage(bool SummaryOnly, bool Amend, string CurrentMessage) : AIJob;

    /// <summary>A reword row's Improve (interactive rebase): <paramref name="Message"/> is the row's message at the
    /// click; Apply replaces it with the whole answer.</summary>
    internal sealed record ImproveMessage(string Hash, string Message) : AIJob;

    /// <summary>The squash message's Generate: <paramref name="Messages"/> are the squashed commits' full messages,
    /// oldest first; Apply fills its summary and description.</summary>
    internal sealed record SquashMessage(IReadOnlyList<string> Messages) : AIJob;

    /// <summary>The Create Pull Request form's Generate: <paramref name="Base"/> and <paramref name="Head"/> are the
    /// remote-tracking refs the host compares (full refs); the template is read at <paramref name="TemplateRef"/> (the
    /// default branch's, else the base), where <paramref name="Kind"/>'s host looks for it. Apply fills the title and
    /// the description.</summary>
    internal sealed record PullRequest(string Base, string Head, string TemplateRef, HostingKind Kind) : AIJob;

    /// <summary>The conflict editor's Suggest Resolution (and each region of Suggest All): <paramref name="Target"/> is
    /// the region as it was at the click; Apply replaces that region's Output only
    /// (<see cref="RepoTabSession.ApplyAIResolutions"/>).</summary>
    internal sealed record Resolution(AIResolutionTarget Target) : AIJob;

    /// <summary>The card's title (safe to show: a resolution's path is sanitized).</summary>
    internal string Title => this switch
    {
        CommitMessage => "Commit message",
        ImproveMessage => "Improve message",
        SquashMessage squash => $"Message of {squash.Messages.Count} squashed commits",
        PullRequest pullRequest => $"{pullRequest.Kind.PullRequestNoun} description",
        Resolution resolution =>
            $"Resolve conflict {resolution.Target.Conflict + 1} of {DisplayText.Sanitize(resolution.Target.Path)}",
        _ => "AI",
    };

    /// <summary>The job's name in the timing log and the QA lines.</summary>
    internal string LogName => this switch
    {
        CommitMessage => "commit-message",
        ImproveMessage => "improve-message",
        SquashMessage => "squash-message",
        PullRequest => "pull-request",
        Resolution => "resolution",
        _ => "ai",
    };

    /// <summary>Apply's tooltip.</summary>
    internal string ApplyHelp => this switch
    {
        CommitMessage { SummaryOnly: true } => "Fill the commit box's summary",
        CommitMessage => "Fill the commit box's summary and description",
        ImproveMessage => "Replace the row's new message",
        SquashMessage => "Fill the squash's summary and description",
        PullRequest pullRequest => $"Fill the {pullRequest.Kind.PullRequestNoun.ToLowerInvariant()}'s title and description",
        Resolution => "Replace this conflict's Output (not saved until you click Save)",
        _ => "",
    };

    /// <summary>The fixed sentence the model gets for a Continue in Chat seed of the job (no names or paths); the Mac's
    /// <c>seedModelText</c> (RepoSession+AIChat.swift 178-188 at ee39bcc).</summary>
    internal string SeedModelText
    {
        get
        {
            string what = this switch
            {
                CommitMessage => "a commit message",
                PullRequest => "a pull request description",
                SquashMessage => "a squash message",
                Resolution => "a conflict resolution",
                _ => "an improved commit message",
            };
            return $"Earlier you wrote {what} for the data below; your answer follows.";
        }
    }

    /// <summary>A commit message's parts as Apply fills them (the Mac's <c>applyAICommitMessage</c>, RepoSession.swift
    /// 5356-5365 at ee39bcc): the first line, trimmed of spaces, is the summary; the rest after the blank lines that
    /// follow it, trimmed, is the description. Line breaks are <c>\n</c> (a <c>\r</c> before one is dropped). With
    /// "summary only" the caller fills the summary alone and keeps the description the user typed.</summary>
    internal static (string Summary, string Description) MessageParts(string message)
    {
        List<string> lines = [.. message.Split('\n').Select(line => line.Trim('\r'))];
        string summary = lines.Count == 0 ? "" : lines[0].Trim(' ', '\t');
        int start = 1;
        while (start < lines.Count && lines[start].Trim(' ', '\t').Length == 0)
            start++;
        string description = start >= lines.Count ? "" : string.Join("\n", lines.Skip(start)).Trim();
        return (summary, description);
    }
}

/// <summary>
/// One conflict region as it was when Suggest Resolution (or Suggest All) was clicked (the Mac's
/// <c>AIResolutionTarget</c>): Apply replaces that region only, and only while the editor still shows the same load of
/// the same file. <paramref name="Path"/> is raw (root-relative, as git writes it); <paramref name="LoadId"/> the
/// editor's load; <paramref name="Conflict"/> "conflict k of N" (0-based); <paramref name="Region"/> its index in
/// <see cref="ThreeWayMerge.Regions"/>. <paramref name="Base"/> is null for an add/add conflict, which has none.
/// <paramref name="LineBreak"/> is the file's (<see cref="ThreeWayMerge.LineBreak"/>): the answer is converted to it;
/// <paramref name="NeedsFinalBreak"/> (<see cref="ThreeWayMerge.NeedsFinalBreak"/>) says whether the region ends with
/// one. <paramref name="Operation"/> and <paramref name="Labels"/>: the operation in progress and its pane labels as
/// read with the stages, what the prompt's intent and Explain Conflict's sides are read from.
/// </summary>
internal sealed record AIResolutionTarget(
    string Path, int LoadId, int Conflict, int Region, string? Base, string A, string B, string LineBreak,
    bool NeedsFinalBreak, RepoState.Operation Operation, ConflictLabels Labels);

/// <summary>Why a job could not start (the Mac's <c>AIJobError</c>): its message is the Mac's description, shown in the
/// result card or the chat as the job's error.</summary>
internal sealed class AIJobError : Exception
{
    internal enum Kind
    {
        NothingStaged,
        NoChanges,
        AllIgnored,
        FileIgnored,
        AIIgnoreUnreadable,
        NoCommits,

        /// <summary>Windows: git or the repo's folders are not resolved for the tab (a bare or network repo, or still
        /// not after 10 s), so nothing could be read.</summary>
        RepositoryUnreadable,
    }

    internal AIJobError(Kind kind)
        : base(Describe(kind)) => Reason = kind;

    internal Kind Reason { get; }

    internal static string Describe(Kind kind) => kind switch
    {
        Kind.NothingStaged => "Nothing is staged. Stage the changes the message should describe.",
        Kind.NoChanges => "There are no changes to explain (new untracked files are not included).",
        Kind.AllIgnored => "Every changed file is excluded by .aiignore; nothing was sent.",
        Kind.FileIgnored => "This file is excluded by .aiignore; nothing was sent.",
        Kind.AIIgnoreUnreadable =>
            "The .aiignore file can't be read (symlink, not a file, or over 64 KB); nothing was sent.",
        Kind.NoCommits => "The head branch has no commits past the base.",
        _ => "The repository can't be read; nothing was sent.",
    };
}

/// <summary>
/// A running or finished AI job of the result card: the prompt, the reply so far and the outcome. It runs on its own
/// token, which <see cref="Cancel"/> cancels (Cancel, Escape, Close, Apply, a tab change, closing the tab or the
/// window, a new job): the stream stops and nothing more is sent. UI thread, but for the prompt builder and the stream,
/// which run on workers.
/// </summary>
internal sealed class AIRun
{
    internal enum RunPhase
    {
        Preparing,
        Streaming,

        /// <summary>The answer (<see cref="Answer"/>) is ready to apply or copy.</summary>
        Finished,

        /// <summary><see cref="Error"/> says why.</summary>
        Failed,
    }

    /// <summary>The preview is written at most this often (while it shows nothing, at once).</summary>
    private static readonly TimeSpan Throttle = TimeSpan.FromMilliseconds(50);

    private readonly DispatcherQueue _dispatcher;

    /// <summary>The whole reply as drained so far (UI thread).</summary>
    private readonly StringBuilder _reply = new();

    /// <summary>The running pass; null once cancelled.</summary>
    private Pass? _pass;
    private bool _started;

    /// <param name="apply">The job's target: Apply hands it the answer (<see cref="AIPrompt.Answer"/>), then the card
    /// closes. UI thread.</param>
    internal AIRun(AIJob job, AIProvider provider, string model, Action<string> apply)
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        Job = job;
        Provider = provider;
        Model = model;
        Apply = apply;
    }

    /// <summary>Anything shown changed: <see cref="Phase"/>, <see cref="Preview"/>, <see cref="Answer"/> or
    /// <see cref="Error"/>. UI thread.</summary>
    internal event Action? Changed;

    internal Guid Id { get; } = Guid.NewGuid();

    internal AIJob Job { get; }

    internal AIProvider Provider { get; }

    internal string Model { get; }

    internal Action<string> Apply { get; }

    internal RunPhase Phase { get; private set; } = RunPhase.Preparing;

    /// <summary>What the card shows of the reply so far (the answer block only).</summary>
    internal string Preview { get; private set; } = "";

    /// <summary>A resolution's short reason (<see cref="AIPrompt.Reason"/>), updated with the preview: shown as plain
    /// text, never applied; null for the other jobs, or before the reply has one.</summary>
    internal string? Reason { get; private set; }

    /// <summary>The answer once <see cref="RunPhase.Finished"/>.</summary>
    internal string? Answer { get; private set; }

    /// <summary>The failure's text once <see cref="RunPhase.Failed"/> (<see cref="AIChatModel.ErrorText"/>: redacted,
    /// never the key).</summary>
    internal string? Error { get; private set; }

    /// <summary>The prompt once built: its data blocks seed the chat at Continue in Chat (<see cref="AIPrompt.Data"/>).</summary>
    internal AIPrompt? Prompt { get; private set; }

    /// <summary>The <see cref="AIIgnore.Digest"/> of the <c>.aiignore</c> <see cref="Prompt"/> was filtered with (null
    /// when unknown): the seeded context's stamp, so a later <c>.aiignore</c> change omits it from the chat's
    /// requests.</summary>
    internal string? IgnoreDigest { get; private set; }

    /// <summary>The reply's length so far, in UTF-16 units (QA lines).</summary>
    internal int ReplyLength => _reply.Length;

    internal bool IsRunning => Phase is RunPhase.Preparing or RunPhase.Streaming;

    /// <summary>
    /// Builds the prompt with <paramref name="prompt"/> off the UI thread (git reads, the <c>.aiignore</c> filter, the
    /// diff budget; it throws when nothing may be sent), reads the key, then streams the answer. Runs once; a new job is
    /// a new run. <paramref name="onFinish"/> runs once on the UI thread when the job ends, however it ends (answer,
    /// failure, <see cref="Cancel"/>): what Suggest All awaits before it asks the next region (the Mac's
    /// <c>onFinish</c>). UI thread.
    /// </summary>
    internal void Start(Func<CancellationToken, Task<(AIPrompt Prompt, string? IgnoreDigest)>> prompt, Action? onFinish = null)
    {
        if (_started)
            return;
        _started = true;
        var pass = new Pass();
        _pass = pass;
        _ = RunAsync(pass, prompt, onFinish);
    }

    /// <summary>Stops the job: its prompt builder, the key read and the stream are cancelled, and nothing it still
    /// queued is drawn. UI thread.</summary>
    internal void Cancel()
    {
        if (_pass is not { } pass)
            return;
        _pass = null;
        // At once, but its callbacks (a stream's abort, a git process killed) run on the pool, not in the click.
        _ = pass.Cancel.CancelAsync();
    }

    /// <summary>The job's body. Starts and resumes on the UI thread; the prompt and the stream run on workers.
    /// <paramref name="onFinish"/> runs last, whatever happened.</summary>
    private async Task RunAsync(
        Pass pass, Func<CancellationToken, Task<(AIPrompt Prompt, string? IgnoreDigest)>> build, Action? onFinish)
    {
        try
        {
            await RunPassAsync(pass, build);
        }
        finally
        {
            try
            {
                onFinish?.Invoke();
            }
            catch (Exception error)
            {
                // Not awaited: an exception here would go unobserved.
                CrashLog.Recovered("AIRun onFinish", error);
            }
        }
    }

    private async Task RunPassAsync(Pass pass, Func<CancellationToken, Task<(AIPrompt Prompt, string? IgnoreDigest)>> build)
    {
        CancellationToken ct = pass.Cancel.Token;
        try
        {
            (AIPrompt prompt, string? digest) = await Task.Run(() => build(ct), ct);
            if (_pass != pass)
                return;
            Prompt = prompt;
            IgnoreDigest = digest;
            AIChatClient client = await AISetup.Shared.MakeClientAsync(Provider);
            // The last point before anything leaves the machine: a run cancelled meanwhile sends nothing.
            if (_pass != pass || ct.IsCancellationRequested)
                return;
            Phase = RunPhase.Streaming;
            RaiseChanged();
            AIChatRequest request = prompt.Request(Model);
            Exception? failure = null;
            try
            {
                await Task.Run(
                    async () =>
                    {
                        await foreach (string piece in client.Stream(request, ct).ConfigureAwait(false))
                            Push(pass, piece);
                    },
                    ct);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                failure = error;
            }

            if (_pass != pass)
                return;
            // A failed stream shows what came with the error too: the throttle may have held back its end.
            DrainEnd(pass, prompt);
            if (failure is not null)
            {
                Fail(failure);
                return;
            }

            try
            {
                Answer = prompt.Answer(_reply.ToString());
                Phase = RunPhase.Finished;
                RaiseChanged();
            }
            catch (AIAnswerError error)
            {
                Fail(error);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cancelled (or the tab closed): the card is closing; nothing more is shown.
        }
        catch (Exception error)
        {
            if (_pass == pass)
                Fail(error);
        }
    }

    private void Fail(Exception error)
    {
        Error = AIChatModel.ErrorText(error);
        Phase = RunPhase.Failed;
        RaiseChanged();
    }

    // MARK: Stream (worker), drain (UI thread)

    /// <summary>Queues <paramref name="piece"/> and, unless a drain is queued already, queues one: at once while the
    /// preview shows nothing, else once 50 ms have passed since it was last written. Any thread.</summary>
    private void Push(Pass pass, string piece)
    {
        TimeSpan delay;
        lock (pass.Gate)
        {
            if (pass.Ended || pass.Cancel.IsCancellationRequested)
                return;
            pass.Pending.Append(piece);
            if (pass.DrainQueued)
                return;
            pass.DrainQueued = true;
            delay = DrainDelay(pass);
        }

        ScheduleDrain(pass, delay);
    }

    /// <summary>Under the pass's gate.</summary>
    private static TimeSpan DrainDelay(Pass pass) =>
        pass.TextShown ? Throttle - Stopwatch.GetElapsedTime(pass.ShownAt) : TimeSpan.Zero;

    private void ScheduleDrain(Pass pass, TimeSpan delay)
    {
        if (delay > TimeSpan.Zero)
            _ = DrainLaterAsync(pass, delay);
        else
            QueueDrain(pass);
    }

    private async Task DrainLaterAsync(Pass pass, TimeSpan delay)
    {
        await Task.Delay(delay).ConfigureAwait(false);
        QueueDrain(pass);
    }

    /// <summary>A queue that is shut down (the app closed) cancels the pass.</summary>
    private void QueueDrain(Pass pass)
    {
        if (!_dispatcher.TryEnqueue(() => Drain(pass)))
            pass.Cancel.Cancel();
    }

    /// <summary>Writes what the worker queued into the preview, if the pass still runs; queues the next drain when more
    /// came meanwhile. UI thread.</summary>
    private void Drain(Pass pass)
    {
        if (_pass != pass || Prompt is not { } prompt)
            return;
        string text;
        lock (pass.Gate)
        {
            if (pass.Ended)
                return;
            text = pass.Pending.ToString();
            pass.Pending.Clear();
        }

        _reply.Append(text);
        ShowReply(prompt);
        TimeSpan? delay = null;
        lock (pass.Gate)
        {
            pass.TextShown = Preview.Length > 0;
            pass.ShownAt = Stopwatch.GetTimestamp();
            pass.DrainQueued = pass.Pending.Length > 0 && !pass.Ended && !pass.Cancel.IsCancellationRequested;
            if (pass.DrainQueued)
                delay = DrainDelay(pass);
        }

        if (delay is { } wait)
            ScheduleDrain(pass, wait);
        RaiseChanged();
    }

    /// <summary>The stream ended: what it queued is written (later drains do nothing). UI thread.</summary>
    private void DrainEnd(Pass pass, AIPrompt prompt)
    {
        string text;
        lock (pass.Gate)
        {
            pass.Ended = true;
            text = pass.Pending.ToString();
            pass.Pending.Clear();
        }

        _reply.Append(text);
        ShowReply(prompt);
    }

    /// <summary>The preview and, for a resolution, its reason from the reply so far. UI thread.</summary>
    private void ShowReply(AIPrompt prompt)
    {
        string reply = _reply.ToString();
        Preview = prompt.Preview(reply);
        if (Job is AIJob.Resolution)
            Reason = prompt.Reason(reply);
    }

    private void RaiseChanged() => Changed?.Invoke();

    /// <summary>One start of the job: its token (cancelled by <see cref="Cancel"/>; never disposed, as the workers may
    /// still read it) and what the stream queued for the UI thread (under <see cref="Gate"/>).</summary>
    private sealed class Pass
    {
        public CancellationTokenSource Cancel { get; } = new();

        public Lock Gate { get; } = new();

        public StringBuilder Pending { get; } = new();

        /// <summary>A drain is queued (or waiting for the throttle): more text joins it.</summary>
        public bool DrainQueued { get; set; }

        /// <summary>The preview shows text: the next drain waits for the throttle.</summary>
        public bool TextShown { get; set; }

        /// <summary>When the preview was last written (<see cref="Stopwatch.GetTimestamp"/>).</summary>
        public long ShownAt { get; set; }

        /// <summary>The stream ended and its text was written: nothing more is queued or drained.</summary>
        public bool Ended { get; set; }
    }
}

/// <summary>
/// The card of an <see cref="AIRun"/> over the window: made and shown by <see cref="RepoTabSession.StartAI"/> in the
/// click's call, closed by <see cref="RepoTabSession.CloseAI"/>. UI thread.
/// </summary>
internal sealed partial class AIResultSheet : Grid
{
    private const double CardWidth = 560;

    /// <summary>Tall enough for a commit message or a short description without scrolling (the Mac's
    /// <c>AIResultMetrics.previewHeight</c>); in a window too short for the whole card the preview gives way, never the
    /// footer.</summary>
    private const double PreviewHeight = 240;

    /// <summary>The card's distance from the window's edges at least.</summary>
    private const double EdgeMargin = 24;

    private readonly XamlRoot _root;
    private readonly RepoTabSession _session;
    private readonly AIRun _run;
    private readonly ContentDialog? _form;
    private readonly Popup _popup;
    private readonly Border _card;
    private readonly Grid _skeleton;
    private readonly ProgressRing _spinner;
    private readonly ScrollViewer _scroll;
    private readonly StackPanel _content;
    private readonly TextBlock _reason;
    private readonly TextBlock _preview;
    private readonly TextBlock _error;
    private readonly Button _close;
    private readonly Button _copy;
    private readonly Button _regenerate;
    private readonly Button _continue;
    private readonly Button _apply;

    /// <summary>What had the focus when the card opened: it gets it back when the card closes.</summary>
    private readonly FrameworkElement? _restoreFocus;

    private bool _closed;
    private bool _copied;

    /// <summary>Why a resolution's Apply wrote nothing (the session's reason); shown as the card's error.</summary>
    private string? _applyError;
    private bool _firstWordsShown;
    private bool _endShown;

    /// <summary>The card holds the window's dialog gate (it opened over no form): released when it closes.</summary>
    private bool _holdsGate;

    /// <summary>The preview is scrolled to its end: streamed text keeps it there.</summary>
    private bool _follow = true;

    private AIResultSheet(XamlRoot root, RepoTabSession session, AIRun run, ContentDialog? form)
    {
        _root = root;
        _session = session;
        _run = run;
        _form = form;
        Background = new SolidColorBrush(PaletteResources.Color("ScrimColor"));
        TabFocusNavigation = KeyboardNavigationMode.Cycle;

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
        AutomationProperties.SetName(_card, run.Job.Title);
        // The preview's row takes what the header and the footer leave, up to PreviewHeight: in a short window (the
        // card's MaxHeight) the preview scrolls in less room and the footer's buttons stay in the card.
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _card.Child = layout;
        Children.Add(_card);

        // Header: the sparkles, the job's title and "Provider · model".
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Padding = new Thickness(16, 14, 16, 12) };
        FrameworkElement sparkles = AIChatBubble.Sparkles(16, new SolidColorBrush(Microsoft.UI.Colors.White));
        sparkles.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(sparkles);
        var titles = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        var title = new TextBlock { Text = run.Job.Title, FontSize = 15, FontWeight = FontWeights.SemiBold };
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
        titles.Children.Add(title);
        titles.Children.Add(new TextBlock
        {
            // The model is typed by the user: shown on one line.
            Text = $"{run.Provider.DisplayName} · {DisplayText.Sanitize(run.Model)}",
            FontSize = 12,
            Opacity = 0.6,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        header.Children.Add(titles);
        layout.Children.Add(header);

        // The preview box: the skeleton until the first words (or the error), then the text. An empty strut asks for
        // PreviewHeight, so the box is that tall when the window has the room and shorter (its text scrolling) when not;
        // a fixed Height would be clipped with its end out of reach.
        var box = new Grid
        {
            Margin = new Thickness(16, 0, 16, 0),
            CornerRadius = new CornerRadius(7),
            Background = new SolidColorBrush(PaletteResources.Color("InputSurfaceColor")),
        };
        Grid.SetRow(box, 1);
        var strut = new Border { Width = 0, Height = PreviewHeight, IsHitTestVisible = false };
        AutomationProperties.SetAccessibilityView(strut, AccessibilityView.Raw);
        box.Children.Add(strut);
        _skeleton = new Grid { IsHitTestVisible = false };
        AutomationProperties.SetName(_skeleton, "Waiting for the answer");
        var bars = new StackPanel { Padding = new Thickness(12), Spacing = 10 };
        foreach (double fraction in new[] { 0.7, 0.9, 0.55, 0.8 })
            bars.Children.Add(PrUi.SkeletonBar((CardWidth - 32 - 24) * fraction, 12));
        _skeleton.Children.Add(bars);
        _spinner = PrUi.Spinner();
        _spinner.Width = _spinner.Height = PaletteResources.Double("SpinnerSize") + 6;
        _spinner.HorizontalAlignment = HorizontalAlignment.Center;
        _spinner.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(_spinner, "Waiting for the answer");
        _skeleton.Children.Add(_spinner);
        box.Children.Add(_skeleton);

        // A resolution's reason: secondary, plain text (steered by repo content, never applied).
        _reason = PlainText();
        _reason.Opacity = 0.6;
        _preview = PlainText();
        // A resolution is code: monospaced, as the file shows it.
        if (run.Job is AIJob.Resolution)
            _preview.FontFamily = new FontFamily("Consolas");
        _error = PlainText();
        _error.Foreground = new SolidColorBrush(AIChatMessageView.ErrorTone);
        _content = new StackPanel { Spacing = 8, Padding = new Thickness(11, 8, 11, 8) };
        _content.Children.Add(_reason);
        _content.Children.Add(_preview);
        _content.Children.Add(_error);
        _scroll = new ScrollViewer
        {
            Content = _content,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        _content.SizeChanged += (_, _) =>
        {
            if (_follow)
                _scroll.ChangeView(null, _scroll.ScrollableHeight, null, disableAnimation: true);
        };
        _scroll.ViewChanged += (_, args) =>
        {
            if (!args.IsIntermediate)
                _follow = _scroll.VerticalOffset >= _scroll.ScrollableHeight - 2;
        };
        box.Children.Add(_scroll);
        layout.Children.Add(box);

        // The footer: Cancel or Close, Copy, Regenerate, Continue in Chat and Apply.
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(16, 14, 16, 16),
        };
        Grid.SetRow(footer, 2);
        _close = PrUi.TextButton("Cancel");
        _close.Click += (_, _) => Close();
        _copy = PrUi.TextButton("Copy");
        _copy.Click += (_, _) => _ = CopyAsync();
        _regenerate = PrUi.TextButton("Regenerate");
        ToolTipService.SetToolTip(_regenerate, "Ask again for a new answer");
        _regenerate.Click += (_, _) => Regenerate();
        _continue = PrUi.TextButton("Continue in Chat");
        ToolTipService.SetToolTip(_continue,
            form is null ? "Close this card and go on in the chat" : "Opens in the chat once this form closes");
        _continue.Click += (_, _) => ContinueInChat();
        _apply = PrUi.TextButton("Apply", prominent: true);
        ToolTipService.SetToolTip(_apply, run.Job.ApplyHelp);
        AutomationProperties.SetHelpText(_apply, run.Job.ApplyHelp);
        _apply.Click += (_, _) => Apply();
        foreach (Button button in new[] { _close, _copy, _regenerate, _continue, _apply })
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
        _run.Changed += OnRunChanged;
        _root.Changed += OnRootChanged;
        Resize();
        Show();
    }

    /// <summary>QA: the card was shown, in the click's call (the skeleton draws in the next frame).</summary>
    partial void QaShown();

    /// <summary>QA: the first words of the answer were drawn (<paramref name="length"/>: the preview's length).</summary>
    partial void QaFirstWords(int length);

    /// <summary>QA: the run ended (finished or failed) and its outcome was drawn.</summary>
    partial void QaEnded();

    /// <summary>QA: an action of the card (<c>apply</c>, <c>cancel</c>, <c>close</c>, <c>regenerate</c>,
    /// <c>continue</c>, <c>escape</c>), before it runs.</summary>
    partial void QaAction(string action);

    /// <summary>Opens the card of <paramref name="run"/> over <paramref name="root"/>'s window, in this call. A
    /// <paramref name="form"/> under it (the rebase sheet, the Create Pull Request form) stays open with its input;
    /// Continue in Chat then opens the chat once it closed. Without a form the card holds the window's
    /// <see cref="DialogGate"/> while it shows (the Mac counts the AI card in <c>hasModal</c>): Undo, Redo and the
    /// other dialogs wait for it, as for a dialog. The caller tells <see cref="AnnounceShown"/> once it holds the card
    /// and started its run.</summary>
    internal static AIResultSheet Show(XamlRoot root, RepoTabSession session, AIRun run, ContentDialog? form)
    {
        var sheet = new AIResultSheet(root, session, run, form);
        sheet._holdsGate = form is null && DialogGate.TryEnter(root);
        sheet._popup.IsOpen = true;
        return sheet;
    }

    /// <summary>The card shows and its run started (<see cref="RepoTabSession.StartAI"/>, in the click's call): the QA
    /// hook may close it, the tab or the window from here, as the Mac's seams do while the job reads its
    /// content.</summary>
    internal void AnnounceShown()
    {
        if (!_closed)
            QaShown();
    }

    /// <summary>The run this card shows.</summary>
    internal AIRun Run => _run;

    /// <summary>The preview box shows its skeleton (no words, no error yet).</summary>
    internal bool ShowsSkeleton => _skeleton.Visibility == Visibility.Visible;

    /// <summary>The card is closed (it is gone from the window).</summary>
    internal bool IsClosed => _closed;

    /// <summary>Why the last Apply of a resolution wrote nothing (the card stays open); null when none was refused.</summary>
    internal string? ApplyError => _applyError;

    // MARK: Actions (the buttons, Escape and Enter; QA seams call them as the buttons do)

    /// <summary>Cancel or Close: stops the stream and closes the card. Nothing once it closed: the session's card may be
    /// a newer one by then (a Regenerate), which a stale click must not close.</summary>
    internal void Close()
    {
        if (_closed)
            return;
        QaAction(_run.IsRunning ? "cancel" : "close");
        _session.CloseAI();
    }

    /// <summary>Apply: hands the answer to the job's target, then closes the card. A resolution's goes to the session
    /// (<see cref="RepoTabSession.ApplyAIResolutions"/>): when it writes nothing the card stays open with why. Nothing
    /// before the answer is ready.</summary>
    internal void Apply()
    {
        if (_closed || _run.Answer is not { } answer)
            return;
        QaAction("apply");
        if (_run.Job is AIJob.Resolution resolution)
        {
            _applyError = _session.ApplyAIResolutions([(resolution.Target, answer)]);
            if (_applyError is null)
                _session.CloseAI();
            else
                Show();
            return;
        }

        try
        {
            _run.Apply(answer);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("AI result apply", error);
        }

        _session.CloseAI();
    }

    /// <summary>Regenerate: the same job again in a new run and a fresh card. Only once this one ended.</summary>
    internal void Regenerate()
    {
        if (_closed || _run.IsRunning)
            return;
        QaAction("regenerate");
        _session.StartAI(_run.Job, _root, _run.Apply, _form);
    }

    /// <summary>Continue in Chat: closes the card and seeds the tab's chat with the job's data (once finished).</summary>
    internal void ContinueInChat()
    {
        if (_closed || _run.Answer is null || _run.Prompt is null)
            return;
        QaAction("continue");
        _session.ContinueInChat(_run, _form);
    }

    /// <summary>Takes the card out of the window and gives the focus back (<see cref="RepoTabSession.CloseAI"/>, which
    /// cancels the run first). Once.</summary>
    internal void Dismiss()
    {
        if (_closed)
            return;
        _closed = true;
        _run.Changed -= OnRunChanged;
        _root.Changed -= OnRootChanged;
        PrUi.SetSpinner(_spinner, false);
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
            _session.CloseAI();
        }
        else if (args.Key == VirtualKey.Enter && args.OriginalSource is not ButtonBase && _run.Answer is not null)
        {
            // A focused button takes its own Enter; anywhere else in the card Enter is Apply.
            args.Handled = true;
            Apply();
        }
    }

    private async Task CopyAsync()
    {
        if (_run.Answer is not { } answer)
            return;
        bool copied = await ToastHost.CopyAsync(answer);
        if (!copied || _closed)
            return;
        _copied = true;
        Show();
    }

    // MARK: Drawing

    private void OnRunChanged() => Show();

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Resize();

    private void Resize()
    {
        Width = _root.Size.Width;
        Height = _root.Size.Height;
        _card.MaxHeight = Math.Max(0, _root.Size.Height - 2 * EdgeMargin);
    }

    /// <summary>Draws the run as it is now.</summary>
    private void Show()
    {
        if (_closed)
            return;
        AIRun run = _run;
        string text = run.Answer ?? run.Preview;
        string? error = run.Error ?? _applyError;
        bool skeleton = text.Length == 0 && run.Reason is null && error is null;
        _skeleton.Visibility = skeleton ? Visibility.Visible : Visibility.Collapsed;
        PrUi.SetSpinner(_spinner, skeleton && run.IsRunning);
        _scroll.Visibility = skeleton ? Visibility.Collapsed : Visibility.Visible;
        SetText(_reason, run.Reason ?? "");
        SetText(_preview, text);
        SetText(_error, error ?? "");

        string close = run.IsRunning ? "Cancel" : "Close";
        if (!string.Equals(_close.Content as string, close, StringComparison.Ordinal))
        {
            _close.Content = close;
            AutomationProperties.SetName(_close, close);
            ToolTipService.SetToolTip(_close, run.IsRunning ? "Stop the answer and close" : "Close");
        }

        string copy = _copied ? "Copied" : "Copy";
        if (!string.Equals(_copy.Content as string, copy, StringComparison.Ordinal))
        {
            _copy.Content = copy;
            AutomationProperties.SetName(_copy, copy);
        }

        _copy.IsEnabled = run.Answer is not null;
        _regenerate.Visibility = run.IsRunning ? Visibility.Collapsed : Visibility.Visible;
        _continue.Visibility = run.Answer is not null && run.Prompt is not null ? Visibility.Visible : Visibility.Collapsed;
        _apply.IsEnabled = run.Answer is not null;

        if (!_firstWordsShown && text.Length > 0)
        {
            _firstWordsShown = true;
            QaFirstWords(text.Length);
        }

        if (!_endShown && !run.IsRunning)
        {
            _endShown = true;
            // Apply is the default action: the answer takes the focus from Cancel (now Close), so Enter applies it.
            if (run.Answer is not null && ReferenceEquals(FocusManager.GetFocusedElement(_root), _close))
                _apply.Focus(FocusState.Programmatic);
            QaEnded();
        }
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

    /// <summary>The card in UI Automation: a Window-like pane named by the job's title, so vmpal_tree finds its
    /// buttons under it.</summary>
    private sealed partial class SheetAutomationPeer(AIResultSheet owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;

        protected override string GetClassNameCore() => nameof(AIResultSheet);

        protected override string GetNameCore() => "AI result: " + owner._run.Job.Title;

        protected override bool IsControlElementCore() => true;
    }
}
