// The interactive rebase and squash sheets. Ported from InteractiveRebaseView.swift at d4011a0 (RebaseRequest 13-27,
// InteractiveRebaseView 29-264: title, subtitle, problem, load, start and the squash description; RebaseRow 266-324;
// RebaseSkeleton 326-344; setAction and the action titles and help 346-389), hosted as ModalHost.swift 249 hosts it (a
// modal over the window: here a ContentDialog behind the window's DialogGate). "Interactive Rebase from Here…" lists
// that commit and every later one of the current branch, oldest first (the order git replays them); "Interactive Rebase
// <current> onto <branch>…" the current branch's commits that branch lacks: each row has an action (pick, reword, edit,
// squash, fixup, drop), rows drag (or Alt+Up / Alt+Down) to a new order, and a reword row edits its message in place.
// "Squash N Commits…" lists the squashed commits read only and the message the squashed commit gets, as the commit box's
// two fields. The sheet opens in the click's frame with skeleton rows (the spinner only after SpinnerDelay); the session
// builds the todo off the UI thread. Start runs it as the session's write and closes the sheet: a conflict or an edit
// stop leaves the rebase in progress for the operation banner and the conflict editor. AI (InteractiveRebaseView.swift
// 160-170, 227-260 and 279-320 at ee39bcc): a reword row's Improve floats in its editor's top-right corner, the text kept
// clear of it, and sends the edited message (the original while the editor is blank); the squash's Message card has
// Generate, which sends the squashed commits' original messages (never the fields). Both open the result card over the
// sheet in the click's call (RepoTabSession.StartAI with the sheet as its form); Apply replaces the row's new message
// (nothing when the row is gone or no longer reword), or fills the squash's summary and description. Windows
// deviations: ContentDialog buttons have no tooltip, so the reason Start is off shows as a line under the rows (as the
// Mac's ErrorText); each row's view owns an Improve button that shows only while its row is reword (the views are
// reused for other rows), and the squash's Generate shows once its commits are read. Every text from the repository
// (subjects, the branch name, git's refusal) is shown sanitized as plain text; a reword editor holds the raw message (a
// TextBox, never markup).
using System.Collections.ObjectModel;
using Histq.App.AI;
using Histq.App.Detail;
using Histq.App.Repo;
using Histq.App.Settings;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using CoreVirtualKeyStates = Windows.UI.Core.CoreVirtualKeyStates;
using VirtualKey = Windows.System.VirtualKey;

namespace Histq.App.Rebase;

/// <summary>A rebase sheet asked for by a menu or a QA flag (RebaseRequest at d4011a0). Every commit is a full object
/// id; the branch name is raw (the sheet sanitizes it).</summary>
internal abstract record RebaseRequest
{
    private RebaseRequest()
    {
    }

    /// <summary>Every commit from <paramref name="Commit"/> to HEAD; <paramref name="Reword"/> (a full id) is a row
    /// that starts as reword (Edit Message on an older commit).</summary>
    internal sealed record FromCommit(string Commit, string? Reword = null) : RebaseRequest;

    /// <summary>The selected commits, folded into the oldest.</summary>
    internal sealed record Squash(IReadOnlyList<string> Commits) : RebaseRequest;

    /// <summary>The current branch's commits that <paramref name="Commit"/> (the tip of branch <paramref name="Name"/>)
    /// lacks, replayed onto it.</summary>
    internal sealed record Onto(string Commit, string Name) : RebaseRequest;
}

/// <summary>
/// The interactive rebase (or squash) sheet of a repo tab's session: it opens at once with skeleton rows while the
/// session builds the todo off the UI thread (<see cref="RepoTabSession.LoadRebaseTodoAsync"/>), then shows the rows or
/// why it cannot (<see cref="RebaseTodoError"/>'s words). Start ("Start Rebase", "Squash"; never the default button: a
/// rebase rewrites the branch) is off with its reason under the rows while the todo is invalid; it starts the session's
/// write in the click's turn (<see cref="RepoTabSession.StartRebaseAsync"/>, its running status in the footer) and closes
/// the sheet. Cancel and Esc close it; closing cancels a read still running. UI thread.
/// </summary>
internal sealed partial class InteractiveRebaseView : ContentDialog
{
    /// <summary>The squash summary's suggested length (InteractiveRebaseView.summaryLimit).</summary>
    private const int SummaryLimit = 72;

    /// <summary>The rows' list at most (the Mac's 380 pt); more scroll.</summary>
    private const double ListMaxHeight = 380;

    /// <summary>The most text elements of a subject, a branch name or a reason shown.</summary>
    private const int SubjectLength = 200;
    private const int NameLength = 100;
    private const int MessageLength = 600;

    private static readonly double[] s_skeleton = [0.7, 0.5, 0.85, 0.6];

    private readonly RepoTabSession _session;
    private readonly RebaseRequest _request;
    private readonly CancellationTokenSource _cancel = new();
    private readonly TaskCompletionSource _loadEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly StackPanel _skeleton = new() { Spacing = 14, Padding = new Thickness(0, 4, 0, 4) };
    private readonly ProgressRing _spinner;
    private readonly DispatcherQueueTimer _spinnerTimer;
    private readonly TextBlock _count = new() { FontSize = SettingsRows.CaptionSize, Foreground = SettingsRows.Secondary };
    private readonly ListView _list;
    private readonly StackPanel _squashRows = new() { Spacing = 6, Visibility = Visibility.Collapsed };
    private readonly StackPanel _messageCard = new() { Spacing = 8, Visibility = Visibility.Collapsed };
    private readonly TextBox _summary;
    private readonly TextBlock _summaryCounter = new()
    {
        FontSize = SettingsRows.CaptionSize,
        VerticalAlignment = VerticalAlignment.Center,
        MinWidth = 24,
        TextAlignment = TextAlignment.Right,
    };
    private readonly TextBox _description;

    /// <summary>The squash Message card's Generate: shown once the squashed commits are read.</summary>
    private readonly AIHookButton _generate;
    private readonly TextBlock _failure = SettingsRows.ErrorText();
    private readonly TextBlock _problem = SettingsRows.ErrorText();
    private readonly Brush _counterBrush = SettingsRows.Secondary;
    private readonly Brush _overBrush = new SolidColorBrush(PaletteResources.Color("Lane6Color"));

    /// <summary>The rows as the user arranged them (each with its action and new message).</summary>
    private readonly ObservableCollection<RebaseRowModel> _rows = [];

    /// <summary>The todo as read; null while it loads or when it could not be built.</summary>
    private RebaseTodo? _todo;
    private bool _loading;
    private bool _started;
    private bool _closed;

    private InteractiveRebaseView(XamlRoot root, RepoTabSession session, RebaseRequest request)
    {
        _session = session;
        _request = request;
        XamlRoot = root;
        if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out object? style) && style is Style dialogStyle)
            Style = dialogStyle;
        // Room for the Mac's 600 pt card; the default dialog is narrower.
        Resources["ContentDialogMaxWidth"] = 680d;
        Title = TitleText();
        PrimaryButtonText = IsSquash ? "Squash" : "Start Rebase";
        CloseButtonText = "Cancel";
        // Never one Return away: a rebase rewrites the branch.
        DefaultButton = ContentDialogButton.None;
        IsPrimaryButtonEnabled = false;
        AutomationProperties.SetName(this, IsSquash ? "Squash commits" : "Interactive rebase");

        var subtitle = new TextBlock
        {
            Text = IsSquash
                ? "The commits become one, with the message below; the commits after them are replayed on top."
                : "Oldest first: the top row is replayed first. Drag the rows (or Alt+Up and Alt+Down) to reorder them.",
            Foreground = SettingsRows.Secondary,
            TextWrapping = TextWrapping.Wrap,
        };

        _spinner = new ProgressRing
        {
            Width = PaletteResources.Double("SpinnerSize"),
            Height = PaletteResources.Double("SpinnerSize"),
            IsActive = true,
            Opacity = 0,
            OpacityTransition = new ScalarTransition { Duration = PaletteResources.TimeSpan("MotionStandardDuration") },
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(_spinner, "Reading the commits");
        _spinnerTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _spinnerTimer.Interval = PaletteResources.TimeSpan("SpinnerDelay");
        _spinnerTimer.IsRepeating = false;
        _spinnerTimer.Tick += (_, _) =>
        {
            if (_loading && !_closed)
                _spinner.Opacity = 1;
        };
        BuildSkeleton(IsSquash && request is RebaseRequest.Squash squash ? squash.Commits.Count : 4);

        _list = new ListView
        {
            SelectionMode = ListViewSelectionMode.None,
            IsItemClickEnabled = false,
            CanDragItems = true,
            CanReorderItems = true,
            AllowDrop = true,
            MaxHeight = ListMaxHeight,
            MinHeight = 76,
            Visibility = Visibility.Collapsed,
            ItemsSource = _rows,
        };
        AutomationProperties.SetName(_list, "Commits");
        _list.ChoosingItemContainer += OnChoosingItemContainer;
        _list.ContainerContentChanging += OnContainerContentChanging;
        _list.PreviewKeyDown += OnListKeyDown;
        // A drag's drop moves a row in _rows: the reasons follow.
        _rows.CollectionChanged += (_, _) => Refresh();

        _summary = new TextBox { PlaceholderText = "Summary", AcceptsReturn = false };
        AutomationProperties.SetName(_summary, "Summary");
        _summary.TextChanged += (_, _) => Refresh();
        _description = new TextBox
        {
            PlaceholderText = "Description",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 120,
        };
        AutomationProperties.SetName(_description, "Description");
        ScrollViewer.SetVerticalScrollBarVisibility(_description, ScrollBarVisibility.Auto);
        var summaryLine = new Grid { ColumnSpacing = 8 };
        summaryLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        summaryLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_summaryCounter, 1);
        ToolTipService.SetToolTip(_summaryCounter, $"Keep the summary within {SummaryLimit} characters");
        summaryLine.Children.Add(_summary);
        summaryLine.Children.Add(_summaryCounter);
        _generate = new AIHookButton(
            "Generate", "Write the squash's message from the squashed commits' messages with AI", "squash-message",
            GenerateSquash, AIHookButton.SparklesGlyph, small: true)
        {
            Shown = false,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var messageHeading = new Grid();
        messageHeading.Children.Add(Heading("Message", null));
        messageHeading.Children.Add(_generate);
        _messageCard.Children.Add(messageHeading);
        _messageCard.Children.Add(summaryLine);
        _messageCard.Children.Add(_description);

        _failure.Visibility = Visibility.Collapsed;
        _failure.IsTextSelectionEnabled = true;
        AutomationProperties.SetLiveSetting(_failure, AutomationLiveSetting.Assertive);
        _problem.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(_problem, AutomationLiveSetting.Polite);

        var loading = new Grid();
        loading.Children.Add(_skeleton);
        loading.Children.Add(_spinner);
        var content = new StackPanel { Spacing = 10, MinWidth = 480, MaxWidth = 620 };
        content.Children.Add(subtitle);
        content.Children.Add(Heading("Commits", _count));
        content.Children.Add(loading);
        content.Children.Add(_failure);
        content.Children.Add(_list);
        content.Children.Add(_squashRows);
        content.Children.Add(_messageCard);
        content.Children.Add(_problem);
        Content = content;

        PrimaryButtonClick += (_, args) => args.Cancel = !Start();
        Closed += (_, _) =>
        {
            _closed = true;
            _spinnerTimer.Stop();
            _cancel.Cancel();
            _loadEnded.TrySetResult();
            // A result card over the sheet goes with it (its Apply would land nowhere).
            if (_session.AIResultRun is not null)
                _session.CloseAI();
        };
        SetLoading(true);
    }

    /// <summary>
    /// Opens the sheet for <paramref name="request"/> at once (the click's frame), in its loading state, and starts the
    /// todo's read; ends once it closed. Nothing while another dialog is up in <paramref name="root"/>'s window or
    /// without a window. UI thread.
    /// </summary>
    internal static async Task OpenAsync(XamlRoot? root, RepoTabSession session, RebaseRequest request)
    {
        if (root is null || !DialogGate.TryEnter(root))
            return;
        try
        {
            var view = new InteractiveRebaseView(root, session, request);
            // Started before the sheet shows: the rows come as soon as git has read them.
            _ = view.LoadAsync();
#if HISTQ_QA
            QaOpened?.Invoke(view);
#endif
            await view.ShowAsync();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Interactive rebase sheet (not shown)", error);
        }
        finally
        {
            DialogGate.Exit(root);
        }
    }

    private bool IsSquash => _request is RebaseRequest.Squash;

    /// <summary>The squash todo picks the oldest and squashes the others; the commits after them stay picks.</summary>
    private int SquashCount => _request is RebaseRequest.Squash squash ? Math.Min(squash.Commits.Count, _rows.Count) : 0;

    /// <summary>"Interactive rebase of main from 1a2b3c4", "Squash 3 commits", "Interactive rebase of main onto
    /// feature" (the names sanitized).</summary>
    private string TitleText()
    {
        string current = DisplayText.Sanitize(
            _session.ShownRefs?.Head is Head.Branch branch ? branch.Name : "HEAD", NameLength);
        return _request switch
        {
            RebaseRequest.FromCommit from => $"Interactive rebase of {current} from {Short(from.Commit)}",
            RebaseRequest.Squash squash => $"Squash {squash.Commits.Count} commits",
            RebaseRequest.Onto onto => $"Interactive rebase of {current} onto {DisplayText.Sanitize(onto.Name, NameLength)}",
            _ => "Interactive rebase",
        };
    }

    private static string Short(string hash) => hash[..Math.Min(7, hash.Length)];

    // Loading.

    /// <summary>Reads the todo off the UI thread, then shows the rows (a reword request's row on reword) or why it
    /// cannot run. Never throws.</summary>
    private async Task LoadAsync()
    {
        RebaseTodo todo;
        try
        {
            todo = await _session.LoadRebaseTodoAsync(_request, _cancel.Token);
        }
        catch (OperationCanceledException)
        {
            _loadEnded.TrySetResult();
            return;
        }
        catch (Exception error)
        {
            if (!_closed)
            {
                SetLoading(false);
                // RebaseTodoError's own words, or git's (redacted) for a failed read.
                ShowFailure(RepoTabSession.WriteMessage(error));
            }

            _loadEnded.TrySetResult();
            return;
        }

        try
        {
            if (_closed)
                return;
            _todo = todo;
            foreach (RebaseTodo.Item item in todo.Items)
                _rows.Add(new RebaseRowModel(item));
            if (_request is RebaseRequest.FromCommit { Reword: { } reword }
                && _rows.FirstOrDefault(row => string.Equals(row.Item.Commit, reword, StringComparison.Ordinal)) is { } row)
            {
                row.SetAction(RebaseTodo.Action.Reword);
            }

            SetLoading(false);
            if (IsSquash)
                ShowSquash();
            else
                ShowRows();
            Refresh();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Interactive rebase sheet (rows not shown)", error);
        }
        finally
        {
            _loadEnded.TrySetResult();
        }
    }

    /// <summary>The rebase rows: action, short id, subject; a reword row adds its message editor.</summary>
    private void ShowRows()
    {
        _count.Text = _rows.Count.ToString(System.Globalization.CultureInfo.CurrentCulture);
        _list.Visibility = Visibility.Visible;
        // The keyboard starts in the list (Enter must not reach a button).
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!_closed && _list.ContainerFromIndex(0) is ListViewItem first)
                first.Focus(FocusState.Programmatic);
        });
    }

    /// <summary>The squashed commits (read only), then the message card filled as the Mac fills it: "Squash N commits
    /// with detailed messages in body" and every squashed commit's message (<see cref="SquashDescription"/>).</summary>
    private void ShowSquash()
    {
        int count = SquashCount;
        _count.Text = count.ToString(System.Globalization.CultureInfo.CurrentCulture);
        foreach (RebaseRowModel row in _rows.Take(count))
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            line.Children.Add(IdText(row.Item.Commit));
            line.Children.Add(new TextBlock
            {
                Text = DisplayText.Sanitize(row.Item.Subject, SubjectLength),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 520,
            });
            _squashRows.Children.Add(line);
        }

        _summary.Text = $"Squash {count} commits with detailed messages in body";
        _description.Text = SquashDescription(_rows.Take(count).Select(row => row.Item));
        _squashRows.Visibility = Visibility.Visible;
        _messageCard.Visibility = Visibility.Visible;
        _generate.Shown = true;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!_closed)
                _summary.Focus(FocusState.Programmatic);
        });
    }

    /// <summary>The squashed commits' messages, oldest first: each subject as a bullet, its body indented under it
    /// (InteractiveRebaseView.squashDescription at d4011a0).</summary>
    internal static string SquashDescription(IEnumerable<RebaseTodo.Item> items) =>
        string.Join("\n", items.Select(item =>
        {
            string text = RepoTabSession.NormalizeMessage(item.Message).Trim();
            int blank = text.IndexOf("\n\n", StringComparison.Ordinal);
            string body = blank < 0 ? "" : text[(blank + 2)..];
            IEnumerable<string> lines = body.Length == 0
                ? []
                : body.Split('\n').Select(line => line.Length == 0 ? "" : "  " + line);
            return string.Join("\n", new[] { "* " + item.Subject }.Concat(lines));
        }));

    // State.

    /// <summary>What keeps Start off (the Core refuses the same), shown under the rows; null when it can start.</summary>
    private string? Problem()
    {
        if (_todo is null)
            return null;
        // In both modes: the first kept row has nothing to fold into when it is a squash or a fixup.
        if (_rows.FirstOrDefault(row => row.Item.Action != RebaseTodo.Action.Drop) is { } first
            && first.Item.Action is RebaseTodo.Action.Squash or RebaseTodo.Action.Fixup)
        {
            return new RebaseTodoError(RebaseTodoErrorKind.NothingToFoldInto, first.Item.Commit).Message;
        }

        if (IsSquash)
        {
            return RepoTabSession.NormalizeMessage(_summary.Text).Trim().Length == 0
                ? new RebaseTodoError(RebaseTodoErrorKind.EmptyMessage, _rows.FirstOrDefault()?.Item.Commit ?? "").Message
                : null;
        }

        return _rows.FirstOrDefault(row => row.Item.Action == RebaseTodo.Action.Reword
                && string.IsNullOrWhiteSpace(row.Item.NewMessage)) is { } empty
            ? new RebaseTodoError(RebaseTodoErrorKind.EmptyMessage, empty.Item.Commit).Message
            : null;
    }

    /// <summary>Start's state, its reason line and the squash summary's counter, from the rows now.</summary>
    private void Refresh()
    {
        if (_closed)
            return;
        string? problem = Problem();
        IsPrimaryButtonEnabled = !_started && _todo is not null && problem is null;
        _problem.Text = problem is null ? "" : DisplayText.Sanitize(problem, MessageLength);
        _problem.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
        if (IsSquash)
            CommitBox.ShowCounter(_summaryCounter, _summary.Text, _counterBrush, _overBrush);
    }

    /// <summary>The summary, a blank line and the description (when there is one), each normalised and trimmed, as the
    /// commit box writes them.</summary>
    private string SquashMessage()
    {
        string summary = RepoTabSession.NormalizeMessage(_summary.Text).Trim();
        string description = RepoTabSession.NormalizeMessage(_description.Text).Trim();
        return description.Length == 0 ? summary : summary + "\n\n" + description;
    }

    // AI.

    /// <summary>A reword row's Improve (InteractiveRebaseView.improve at ee39bcc): the result card opens over the sheet
    /// in this call with the row's edited message, or its original one while the editor is blank; Apply replaces the
    /// row's new message, nothing when the row is gone or no longer reword.</summary>
    private void Improve(RebaseRowModel row)
    {
        if (_closed || XamlRoot is not { } root || row.Item.Action != RebaseTodo.Action.Reword)
            return;
        string edited = row.Item.NewMessage ?? "";
        string message = edited.Trim().Length == 0 ? row.Item.Message : edited;
        _session.StartAI(new AIJob.ImproveMessage(row.Item.Commit, message), root, answer =>
        {
            int index = _rows.IndexOf(row);
            if (_closed || index < 0 || row.Item.Action != RebaseTodo.Action.Reword)
                return;
            row.SetNewMessage(answer);
            if (_list.ContainerFromIndex(index) is ListViewItem { Tag: RebaseRowView view } container)
                view.Show(row, container);
            Refresh();
        }, this);
    }

    /// <summary>The squash Message card's Generate (InteractiveRebaseView.generate at ee39bcc): the result card opens
    /// over the sheet in this call with the squashed commits' original messages, oldest first (never the fields, whose
    /// default summary would only be echoed); Apply puts the answer's first line in the summary and the rest in the
    /// description.</summary>
    private void GenerateSquash()
    {
        if (_closed || XamlRoot is not { } root || _todo is null)
            return;
        List<string> messages = [.. _rows.Take(SquashCount).Select(row => row.Item.Message)];
        _session.StartAI(new AIJob.SquashMessage(messages), root, answer =>
        {
            if (_closed)
                return;
            (string summary, string description) = AIJob.MessageParts(answer);
            _summary.Text = summary;
            _description.Text = description;
            Refresh();
        }, this);
    }

    /// <summary>Start when it can run now: the rows (and a squash's message on its first row) go into the todo and the
    /// session's write starts in this turn; true then, and the sheet closes.</summary>
    private bool Start()
    {
        if (_started || _todo is not { } todo || Problem() is not null)
            return false;
        List<RebaseTodo.Item> items = [.. _rows.Select(row => row.Item)];
        if (IsSquash && items.Count > 0)
            items[0] = items[0] with { NewMessage = SquashMessage() };
        todo.Items = items;
        _started = true;
        Started = _session.StartRebaseAsync(todo);
        Refresh();
        return true;
    }

    /// <summary>The write Start began; null before.</summary>
    private Task<OperationResult<GitOperations.RebaseOutcome>>? Started { get; set; }

    // Rows.

    /// <summary>Moves the row at <paramref name="from"/> to <paramref name="to"/> (a drag does it through the list
    /// itself); the reasons follow.</summary>
    private void MoveRow(int from, int to)
    {
        if (from == to || from < 0 || to < 0 || from >= _rows.Count || to >= _rows.Count)
            return;
        _rows.Move(from, to);
    }

    /// <summary>Alt+Up and Alt+Down (or Ctrl+Up and Ctrl+Down) on a row move it one place, its keyboard focus kept;
    /// not inside a message editor, where the arrows move the caret.</summary>
    private void OnListKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Up or VirtualKey.Down) || e.OriginalSource is TextBox)
            return;
        bool alt = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down);
        bool control = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        if (!alt && !control)
            return;
        ListViewItem? container = null;
        for (DependencyObject? at = e.OriginalSource as DependencyObject; at is not null; at = VisualTreeHelper.GetParent(at))
        {
            if (at is ListViewItem item)
            {
                container = item;
                break;
            }
        }

        int index = container is null ? -1 : _list.IndexFromContainer(container);
        if (index < 0)
            return;
        e.Handled = true;
        int to = e.Key == VirtualKey.Up ? index - 1 : index + 1;
        if (to < 0 || to >= _rows.Count)
            return;
        MoveRow(index, to);
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!_closed && _list.ContainerFromIndex(to) is ListViewItem moved)
                moved.Focus(FocusState.Keyboard);
        });
    }

    /// <summary>Each container is made here with its own row element (kept in its Tag; no XAML template) and reused as
    /// it is.</summary>
    private void OnChoosingItemContainer(ListViewBase sender, ChoosingItemContainerEventArgs args)
    {
        if (args.ItemContainer is not ListViewItem { Tag: RebaseRowView })
        {
            var row = new RebaseRowView(Refresh, Improve);
            args.ItemContainer = new ListViewItem
            {
                Content = row,
                Tag = row,
                Padding = new Thickness(4, 2, 4, 2),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
            };
        }

        args.IsContainerPrepared = true;
    }

    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not RebaseRowModel model || args.ItemContainer is not ListViewItem container)
            return;
        if (container.Tag is not RebaseRowView row)
        {
            row = new RebaseRowView(Refresh, Improve);
            container.Tag = row;
        }

        if (!ReferenceEquals(container.Content, row))
            container.Content = row;
        row.Show(model, container);
        args.Handled = true;
    }

    // Parts.

    /// <summary>A card's heading: its title, and the count beside it.</summary>
    private static StackPanel Heading(string title, TextBlock? count)
    {
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var text = new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        AutomationProperties.SetHeadingLevel(text, AutomationHeadingLevel.Level2);
        heading.Children.Add(text);
        if (count is not null)
        {
            count.VerticalAlignment = VerticalAlignment.Center;
            heading.Children.Add(count);
        }

        return heading;
    }

    /// <summary>A commit's short id, monospaced and secondary.</summary>
    private static TextBlock IdText(string commit) => new()
    {
        Text = Short(commit),
        FontFamily = new FontFamily(SettingsRows.MonoFont),
        Foreground = SettingsRows.Secondary,
        VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>The rows' shape while the commits load (RebaseSkeleton): action capsule, id, subject.</summary>
    private void BuildSkeleton(int rows)
    {
        AutomationProperties.SetName(_skeleton, "Loading");
        Brush fill = new SolidColorBrush(PaletteResources.Color("SkeletonFillColor"));
        for (int row = 0; row < Math.Max(rows, 1); row++)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, IsHitTestVisible = false };
            line.Children.Add(Bar(fill, 70, 14));
            line.Children.Add(Bar(fill, 52, 12));
            line.Children.Add(Bar(fill, 380 * s_skeleton[row % s_skeleton.Length], 12));
            _skeleton.Children.Add(line);
        }
    }

    private static Border Bar(Brush fill, double width, double height) => new()
    {
        Width = width,
        Height = height,
        CornerRadius = new CornerRadius(height / 2),
        Background = fill,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private void SetLoading(bool loading)
    {
        _loading = loading;
        _spinnerTimer.Stop();
        _spinner.Opacity = 0;
        _spinner.IsActive = loading;
        _skeleton.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        _spinner.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        if (loading)
            _spinnerTimer.Start();
    }

    private void ShowFailure(string message)
    {
        _failure.Text = DisplayText.Sanitize(message, MessageLength);
        _failure.Visibility = Visibility.Visible;
    }

#if HISTQ_QA
    /// <summary>A sheet was made and is about to show, its skeleton up (the probe's handle; raised in the open's
    /// call).</summary>
    internal static event Action<InteractiveRebaseView>? QaOpened;

    /// <summary>The skeleton rows are up (the loading state).</summary>
    internal bool QaShowsSkeleton => _skeleton.Visibility == Visibility.Visible;

    /// <summary>The skeleton's element: it is in the visual tree once the sheet's content is laid out.</summary>
    internal FrameworkElement QaSkeleton => _skeleton;

    /// <summary>Ends once the rows show, the read failed or the sheet closed.</summary>
    internal Task QaLoaded => _loadEnded.Task;

    /// <summary>Why the rows could not be read (as shown); null when they were.</summary>
    internal string? QaLoadError => _failure.Visibility == Visibility.Visible ? _failure.Text : null;

    /// <summary>The rows in their order now.</summary>
    internal IReadOnlyList<RebaseTodo.Item> QaRows => [.. _rows.Select(row => row.Item)];

    /// <summary>Why Start is off now; null when it is on.</summary>
    internal string? QaProblem => IsPrimaryButtonEnabled ? null : _problem.Text.Length > 0 ? _problem.Text : "Start is off";

    /// <summary>Moves a row as Alt+Up / Alt+Down (and a drag's drop) move it.</summary>
    internal void QaMove(int from, int to) => MoveRow(from, to);

    /// <summary>Sets row <paramref name="index"/>'s action as its action menu sets it.</summary>
    internal void QaSetAction(int index, RebaseTodo.Action action)
    {
        _rows[index].SetAction(action);
        // The row's own view follows (its editor shows or goes) as the menu's change does.
        if (_list.ContainerFromIndex(index) is ListViewItem { Tag: RebaseRowView row } container)
            row.Show(_rows[index], container);
        Refresh();
    }

    /// <summary>Sets a reword row's new message as typing it into its editor does.</summary>
    internal void QaSetMessage(int index, string text)
    {
        _rows[index].SetNewMessage(text);
        if (_list.ContainerFromIndex(index) is ListViewItem { Tag: RebaseRowView row } container)
            row.Show(_rows[index], container);
        Refresh();
    }

    /// <summary>Start as its button does; the sheet closes. The write's task, or null when Start was off.</summary>
    internal Task<OperationResult<GitOperations.RebaseOutcome>>? QaStart()
    {
        if (!Start())
            return null;
        Hide();
        return Started;
    }
#endif

    /// <summary>One row's state: the todo item with its action and new message (InteractiveRebaseView's items).</summary>
    private sealed class RebaseRowModel(RebaseTodo.Item item)
    {
        public RebaseTodo.Item Item { get; private set; } = item;

        /// <summary>The action menu's change (setAction at d4011a0): a row that becomes reword starts from its message;
        /// a row that leaves it drops the new message, which the todo would otherwise still apply to a pick.</summary>
        public void SetAction(RebaseTodo.Action action)
        {
            Item = action == RebaseTodo.Action.Reword
                ? Item with
                {
                    Action = action,
                    NewMessage = Item.NewMessage ?? RepoTabSession.NormalizeMessage(Item.Message).Trim('\n'),
                }
                : Item with { Action = action, NewMessage = null };
        }

        /// <summary>A reword row's editor: its text, normalised (a multi-line box stores <c>\r</c>).</summary>
        public void SetNewMessage(string text) => Item = Item with { NewMessage = RepoTabSession.NormalizeMessage(text) };
    }

    /// <summary>One commit of the todo (RebaseRow): the drag grip, its action (a menu), short id and subject (struck
    /// through when dropped); a reword row shows its message editor under it, with Improve floating in the editor's
    /// top-right corner (RebaseRow at ee39bcc), the text kept clear of it.</summary>
    private sealed partial class RebaseRowView : Grid
    {
        /// <summary>About six lines of the editor's text, as the commit box's description grows to eight.</summary>
        private const double EditorMaxHeight = 136;

        private static readonly string[] Titles = ["Pick", "Reword", "Edit", "Squash", "Fixup", "Drop"];

        private readonly Action _changed;
        private readonly Action<RebaseRowModel> _improveRow;
        private readonly ComboBox _action = new() { MinWidth = 104, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _id = IdText("");
        private readonly TextBlock _subject = new()
        {
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        private readonly Grid _editor = new() { Visibility = Visibility.Collapsed };
        /// <summary>The message editor: 64 epx tall as on the Mac, growing with its lines up to
        /// <see cref="EditorMaxHeight"/>, then it scrolls. Windows (M11 task 14.2): a fixed height cut an improved
        /// message's second line at its bottom edge.</summary>
        private readonly TextBox _message = new()
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 64,
            MaxHeight = EditorMaxHeight,
        };

        /// <summary>The Improve button's slot (the editor's top-right corner, 8945f59): the editor's text keeps clear of
        /// its width (none while the button is hidden, with "Show AI features" off).</summary>
        private readonly Border _improveSlot = new()
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(6),
        };

        /// <summary>Improve: shown only while the row shown is reword.</summary>
        private readonly AIHookButton _improve;

        private RebaseRowModel? _model;
        private ListViewItem? _container;
        private bool _showing;

        public RebaseRowView(Action changed, Action<RebaseRowModel> improve)
        {
            _changed = changed;
            _improveRow = improve;
            _improve = new AIHookButton(
                "Improve", "Improve this commit message with AI", "improve-message", OnImprove,
                AIHookButton.SparklesGlyph, small: true)
            {
                Shown = false,
            };
            _improveSlot.Child = _improve;
            RowSpacing = 6;
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var line = new Grid { ColumnSpacing = 8 };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var grip = new FontIcon
            {
                Glyph = "",
                FontSize = 12,
                Foreground = SettingsRows.Secondary,
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(grip, "Drag to reorder (Alt+Up, Alt+Down)");
            AutomationProperties.SetAccessibilityView(grip, AccessibilityView.Raw);
            foreach (string title in Titles)
                _action.Items.Add(title);
            AutomationProperties.SetName(_action, "Action");
            _action.SelectionChanged += (_, _) => OnActionChanged();
            Grid.SetColumn(_action, 1);
            Grid.SetColumn(_id, 2);
            Grid.SetColumn(_subject, 3);
            line.Children.Add(grip);
            line.Children.Add(_action);
            line.Children.Add(_id);
            line.Children.Add(_subject);
            Children.Add(line);

            AutomationProperties.SetName(_message, "New message");
            ScrollViewer.SetVerticalScrollBarVisibility(_message, ScrollBarVisibility.Auto);
            // Enter is a line break here (AcceptsReturn): Start is never the default button.
            _message.TextChanged += (_, _) => OnMessageChanged();
            _improveSlot.SizeChanged += (_, e) => _message.Padding = new Thickness(
                _message.Padding.Left, _message.Padding.Top, 10 + e.NewSize.Width, _message.Padding.Bottom);
            _editor.Children.Add(_message);
            _editor.Children.Add(_improveSlot);
            SetRow(_editor, 1);
            Children.Add(_editor);
        }

        /// <summary>Shows <paramref name="model"/> (a container reused for another row too).</summary>
        public void Show(RebaseRowModel model, ListViewItem container)
        {
            _model = model;
            _container = container;
            _showing = true;
            try
            {
                RebaseTodo.Item item = model.Item;
                _action.SelectedIndex = (int)item.Action;
                ToolTipService.SetToolTip(_action, Help(item.Action));
                _id.Text = Short(item.Commit);
                string subject = DisplayText.Sanitize(item.Subject, SubjectLength);
                _subject.Text = subject;
                ToolTipService.SetToolTip(_subject, subject.Length == 0 ? null : subject);
                bool drop = item.Action == RebaseTodo.Action.Drop;
                _subject.TextDecorations = drop ? Windows.UI.Text.TextDecorations.Strikethrough : Windows.UI.Text.TextDecorations.None;
                if (drop)
                    _subject.Foreground = SettingsRows.Secondary;
                else
                    _subject.ClearValue(TextBlock.ForegroundProperty);
                bool reword = item.Action == RebaseTodo.Action.Reword;
                _editor.Visibility = reword ? Visibility.Visible : Visibility.Collapsed;
                _improve.Shown = reword;
                string text = item.NewMessage ?? "";
                if (reword && !string.Equals(RepoTabSession.NormalizeMessage(_message.Text), text, StringComparison.Ordinal))
                    _message.Text = text;
                AutomationProperties.SetName(container, DisplayText.ForAutomation(
                    $"{Titles[(int)item.Action]}, {Short(item.Commit)} {item.Subject}"));
            }
            finally
            {
                _showing = false;
            }
        }

        /// <summary>Improve's click: the row shown now (a reused view's model is read at the click).</summary>
        private void OnImprove()
        {
            if (_model is { Item.Action: RebaseTodo.Action.Reword } model)
                _improveRow(model);
        }

        private void OnActionChanged()
        {
            if (_showing || _model is null || _container is null || _action.SelectedIndex < 0)
                return;
            var action = (RebaseTodo.Action)_action.SelectedIndex;
            if (action == _model.Item.Action)
                return;
            _model.SetAction(action);
            Show(_model, _container);
            _changed();
        }

        /// <summary>The editor's text into the row (the box raises this later than a programmatic set: a text that
        /// already reads as the row's is no change).</summary>
        private void OnMessageChanged()
        {
            if (_showing || _model is not { Item.Action: RebaseTodo.Action.Reword } model)
                return;
            string text = RepoTabSession.NormalizeMessage(_message.Text);
            if (string.Equals(text, model.Item.NewMessage, StringComparison.Ordinal))
                return;
            model.SetNewMessage(text);
            _changed();
        }

        /// <summary>An action's tooltip (RebaseTodo.Action.help at d4011a0).</summary>
        private static string Help(RebaseTodo.Action action) => action switch
        {
            RebaseTodo.Action.Pick => "Keep the commit as it is.",
            RebaseTodo.Action.Reword => "Keep the commit with a new message.",
            RebaseTodo.Action.Edit => "Stop after this commit to amend it; Continue goes on.",
            RebaseTodo.Action.Squash => "Fold into the commit above, keeping both messages.",
            RebaseTodo.Action.Fixup => "Fold into the commit above, keeping only its message.",
            _ => "Leave the commit out.",
        };
    }
}
