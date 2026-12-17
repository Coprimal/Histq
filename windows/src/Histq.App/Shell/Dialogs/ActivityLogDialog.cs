// The footer's Activity log. Ported from ActivityLogModal.swift at d4011a0 (the modal 1-56, RunningRow 58-80,
// ActivityRow 82-128) and the footer's button and its QA flag (MainView.swift 276-289 at d4011a0): the outcomes of the
// selected tab's operations (RepoTabSession.Activity), newest first, under the ones still running. Each row: the
// outcome's mark (green success, orange warning, red failure: the toast's lane colors), its title, its detail and, for a
// failure, git's message (its first lines), then the time in the dateFormat preference. Read-only; Escape or Close
// closes it; the log lives in memory for the tab's life (WindowManager keeps it per tab, so a layout unmounted to keep
// fewer alive keeps it; M11 task 10.3). Windows deviations: a ContentDialog behind the window's
// DialogGate in place of the Mac's modal card; a failure row has a Copy button (the toast's Copy Error text: title,
// detail and the whole message) beside its selectable text; the rows past the first screenful are added on the next
// dispatcher turns, so a full log (500) opens in the click's frame. Every text is shown sanitized
// (DisplayText.Sanitize) after the session stored it redacted (DisplayText.RedactUrlCredentials).
using System.Globalization;
using Histq.App.Graph;
using Histq.App.Repo;
using Histq.App.Settings;
using Histq.App.Shell.Tabs;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.Shell.Dialogs;

/// <summary>
/// The Activity log of a repo tab's session (ActivityLogModal at d4011a0): the operations still running (a ring and
/// "Running"), then the outcomes, newest first; an outcome logged while it is open goes on top, the running rows follow
/// <see cref="RepoTabSession.RunningChanged"/>. An empty log says what shows here. UI thread.
/// </summary>
internal sealed partial class ActivityLogDialog : ContentDialog
{
    /// <summary>The rows built in the click's frame; the rest follow, this many per dispatcher turn.</summary>
    private const int RowsPerTurn = 40;

    /// <summary>The most text elements of a title, of a detail line and of a message line shown.</summary>
    private const int TitleLength = 200;
    private const int DetailLength = 600;
    private const int MessageLineLength = 500;

    /// <summary>The message lines a failure row shows (the Mac's lineLimit 6); Copy copies all of it.</summary>
    private const int MessageLines = 6;

    /// <summary>Segoe Fluent Icons Copy and CheckMark (the toast's).</summary>
    private const string CopyGlyph = "";
    private const string CopiedGlyph = "";

    private readonly RepoTabSession _session;
    private readonly GraphDateFormatter _dates;
    private readonly StackPanel _running = new() { Spacing = 2 };
    private readonly StackPanel _rows = new() { Spacing = 2 };
    private readonly TextBlock _empty;

    /// <summary>The older outcomes still to add at the bottom (the log as it was at the open, past the first
    /// screenful).</summary>
    private readonly Queue<ActivityEntry> _waiting = new();
    private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _built = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The outcomes shown, newest first, as the rows are (QA).</summary>
    private readonly List<ActivityEntry> _shown = [];
    private bool _closed;

    private ActivityLogDialog(XamlRoot root, RepoTabSession session, string dateFormat)
    {
        _session = session;
        _dates = new GraphDateFormatter(dateFormat);
        XamlRoot = root;
        if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out object? style) && style is Style dialogStyle)
            Style = dialogStyle;
        // Room for the Mac's 600 pt card; the default dialog is narrower.
        Resources["ContentDialogMaxWidth"] = 640d;
        Title = "Activity Log";
        CloseButtonText = "Close";
        DefaultButton = ContentDialogButton.Close;
        AutomationProperties.SetName(this, "Activity Log");

        string folder = DisplayText.Sanitize(Path.GetFileName(
            session.WorktreeRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
        var subtitle = new TextBlock
        {
            Text = folder,
            Foreground = SettingsRows.Secondary,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Visibility = folder.Length == 0 ? Visibility.Collapsed : Visibility.Visible,
        };

        _empty = new TextBlock
        {
            Text = "No activity yet. The outcomes of this tab's operations (fetch, pull, push, commit…) show here.",
            FontSize = SettingsRows.CaptionSize,
            Foreground = SettingsRows.Secondary,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(24),
        };

        var list = new StackPanel { Spacing = 2, Padding = new Thickness(6) };
        list.Children.Add(_running);
        list.Children.Add(_rows);
        var content = new Grid();
        content.Children.Add(_empty);
        content.Children.Add(list);
        var scroller = new ScrollViewer
        {
            Content = content,
            Height = ListHeight(root),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        AutomationProperties.SetName(scroller, "Activity");
        var card = new Border
        {
            Child = scroller,
            CornerRadius = (CornerRadius)Application.Current.Resources["CardCornerRadius"],
            Background = PaletteResources.Brush("SheetCardBrush"),
            BorderBrush = PaletteResources.Brush("SheetCardBorderBrush"),
            BorderThickness = new Thickness(1),
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 560 };
        panel.Children.Add(subtitle);
        panel.Children.Add(card);
        Content = panel;

        // The first screenful now (the click's frame), the older rows on the next turns.
        IReadOnlyList<ActivityEntry> log = session.Activity;
        for (int i = 0; i < log.Count; i++)
        {
            if (i < RowsPerTurn)
                Append(log[i]);
            else
                _waiting.Enqueue(log[i]);
        }

        UpdateRunning();
        session.ActivityLogged += OnLogged;
        session.RunningChanged += UpdateRunning;
        Opened += (_, _) => _opened.TrySetResult();
        Closed += (_, _) =>
        {
            _closed = true;
            session.ActivityLogged -= OnLogged;
            session.RunningChanged -= UpdateRunning;
            _built.TrySetResult();
        };
        if (_waiting.Count == 0)
            _built.TrySetResult();
        else
            QueueMore();
    }

#if HISTQ_QA
    /// <summary>A log was made (before it shows): the QA probe drives it.</summary>
    internal static event Action<ActivityLogDialog>? QaOpened;

    /// <summary>The dialog opened (its Opened event).</summary>
    internal Task QaShown => _opened.Task;

    /// <summary>Every row of the log as it was at the open is built (or the dialog closed).</summary>
    internal Task QaBuilt => _built.Task;

    /// <summary>The outcomes the rows show, newest first.</summary>
    internal IReadOnlyList<ActivityEntry> QaEntries => _shown;

    /// <summary>The rows built (running rows aside).</summary>
    internal int QaRowCount => _rows.Children.Count;

    /// <summary>Closes it, as Close does.</summary>
    internal void QaClose() => Hide();
#endif

    /// <summary>
    /// Opens the Activity log of <paramref name="session"/> in the window of <paramref name="root"/>, the times in
    /// <paramref name="dateFormat"/> (the dateFormat preference); nothing while another dialog is up there (the window's
    /// <see cref="DialogGate"/>). Returns when it closes. UI thread.
    /// </summary>
    internal static async Task OpenAsync(XamlRoot? root, RepoTabSession session, string dateFormat)
    {
        if (root is null || !DialogGate.TryEnter(root))
            return;
        try
        {
            var dialog = new ActivityLogDialog(root, session, dateFormat);
#if HISTQ_QA
            QaOpened?.Invoke(dialog);
#endif
            await dialog.ShowAsync();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Activity log (not shown)", error);
        }
        finally
        {
            DialogGate.Exit(root);
        }
    }

    /// <summary>Tall enough for a dozen rows, never taller than the window leaves beside the dialog's title and
    /// buttons (the Mac's min(440, max(160, available - 170))).</summary>
    private static double ListHeight(XamlRoot root) => Math.Min(440, Math.Max(160, root.Size.Height - 260));

    /// <summary>An outcome logged while the log is open: on top.</summary>
    private void OnLogged(ActivityEntry entry)
    {
        if (_closed)
            return;
        _rows.Children.Insert(0, Row(entry));
        _shown.Insert(0, entry);
        UpdateEmpty();
    }

    private void Append(ActivityEntry entry)
    {
        _rows.Children.Add(Row(entry));
        _shown.Add(entry);
    }

    /// <summary>Adds the next <see cref="RowsPerTurn"/> older rows on a later dispatcher turn (below input and
    /// rendering), until none wait.</summary>
    private void QueueMore()
    {
        bool queued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_closed)
                return;
            for (int i = 0; i < RowsPerTurn && _waiting.TryDequeue(out ActivityEntry? entry); i++)
                Append(entry);
            if (_waiting.Count == 0)
                _built.TrySetResult();
            else
                QueueMore();
        });
        if (!queued)
            _built.TrySetResult();
    }

    /// <summary>The running rows follow the session's running operations, oldest first (as the Mac lists
    /// them).</summary>
    private void UpdateRunning()
    {
        if (_closed)
            return;
        _running.Children.Clear();
        foreach (string title in _session.RunningTitles)
            _running.Children.Add(RunningRow(title));
        UpdateEmpty();
    }

    private void UpdateEmpty() =>
        _empty.Visibility = _running.Children.Count == 0 && _rows.Children.Count == 0 && _waiting.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;

    /// <summary>An operation still running: a ring in the mark's place, its title, "Running".</summary>
    private static Grid RunningRow(string title)
    {
        string shown = DisplayText.Sanitize(title, TitleLength);
        Grid row = RowGrid();
        row.Children.Add(new ProgressRing
        {
            Width = 14,
            Height = 14,
            MinWidth = 0,
            MinHeight = 0,
            IsActive = true,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(1, 2, 1, 0),
        });
        var text = new TextBlock { Text = shown, TextWrapping = TextWrapping.Wrap, MaxLines = 2 };
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        var state = new TextBlock { Text = "Running", Foreground = SettingsRows.Secondary };
        Grid.SetColumn(state, 2);
        row.Children.Add(state);
        AutomationProperties.SetName(row, DisplayText.ForAutomation(shown + ". Running"));
        return row;
    }

    /// <summary>An outcome: its mark, title, detail and (a failure's) git's message, its time, and a failure's Copy
    /// button.</summary>
    private Grid Row(ActivityEntry entry)
    {
        string title = DisplayText.Sanitize(entry.Title, TitleLength);
        string? detail = entry.Detail is { } text ? ShownLines(text, int.MaxValue, DetailLength) : null;
        string? message = entry.Kind == ToastKind.Failure && entry.Message is { } whole
            ? ShownLines(whole, MessageLines, MessageLineLength)
            : null;
        string date = _dates.Format(entry.Date);

        Grid row = RowGrid();
        // The toast's lanes: green for a success, orange for a warning, red for a failure.
        int lane = entry.Kind switch { ToastKind.Success => 2, ToastKind.Warning => 1, _ => 6 };
        row.Children.Add(new FontIcon
        {
            Glyph = entry.Kind == ToastKind.Success ? "" : "",
            FontSize = 15,
            Foreground = TabColors.Brush(TabColors.Lane(lane)),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
        });

        var texts = new StackPanel { Spacing = 2 };
        texts.Children.Add(new TextBlock
        {
            Text = title,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            IsTextSelectionEnabled = true,
        });
        if (detail is not null)
        {
            texts.Children.Add(new TextBlock
            {
                Text = detail,
                FontSize = SettingsRows.CaptionSize,
                Foreground = SettingsRows.Secondary,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            });
        }

        if (message is not null)
        {
            texts.Children.Add(new TextBlock
            {
                Text = message,
                FontSize = SettingsRows.CaptionSize,
                FontFamily = new FontFamily(SettingsRows.MonoFont),
                Foreground = SettingsRows.Secondary,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = MessageLines + 1,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsTextSelectionEnabled = true,
            });
        }

        Grid.SetColumn(texts, 1);
        row.Children.Add(texts);

        var time = new TextBlock
        {
            Text = date,
            Foreground = SettingsRows.Secondary,
            VerticalAlignment = VerticalAlignment.Top,
        };
        Grid.SetColumn(time, 2);
        row.Children.Add(time);

        if (entry.Kind == ToastKind.Failure && entry.Message is { } copied)
        {
            Button copy = CopyButton(ToastHost.CopyText(title, detail, copied));
            Grid.SetColumn(copy, 3);
            row.Children.Add(copy);
        }

        string spoken = string.Join(". ", new[] { title, detail, message, date }.OfType<string>());
        AutomationProperties.SetName(row, DisplayText.ForAutomation(spoken));
        return row;
    }

    /// <summary>A row's grid: the mark, the texts, the time and (a failure's) Copy.</summary>
    private static Grid RowGrid()
    {
        var grid = new Grid { ColumnSpacing = 10, Padding = new Thickness(10, 6, 10, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        return grid;
    }

    /// <summary>Copy (a failure's): the toast's Copy Error text, put on the clipboard off the UI thread; its glyph turns
    /// into a check for a moment once copied, and its name says when the clipboard was busy.</summary>
    private static Button CopyButton(string text)
    {
        var glyph = new FontIcon { Glyph = CopyGlyph, FontSize = 11 };
        var button = new Button
        {
            Content = glyph,
            Padding = new Thickness(4),
            MinWidth = 0,
            MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
        };
        AutomationProperties.SetName(button, "Copy Error");
        ToolTipService.SetToolTip(button, "Copy Error");
        int copies = 0;
        button.Click += async (_, _) =>
        {
            int copy = ++copies;
            bool done = await ToastHost.CopyAsync(text);
            if (copy != copies)
                return;
            string name = done ? "Copy Error" : "Copy Error (the clipboard is in use by another app; try again)";
            AutomationProperties.SetName(button, name);
            ToolTipService.SetToolTip(button, name);
            if (!done)
                return;
            glyph.Glyph = CopiedGlyph;
            await Task.Delay(TimeSpan.FromSeconds(1.5));
            if (copy == copies)
                glyph.Glyph = CopyGlyph;
        };
        return button;
    }

    /// <summary><paramref name="text"/>'s first <paramref name="lines"/> lines, each sanitized and cut to
    /// <paramref name="length"/> text elements, joined by line breaks; the lines left out counted on one more.</summary>
    private static string ShownLines(string text, int lines, int length)
    {
        string[] all = text.Split('\n');
        IEnumerable<string> shown = all.Take(lines).Select(line => DisplayText.Sanitize(line.TrimEnd('\r'), length));
        int more = all.Length - lines;
        if (more > 0)
            shown = shown.Append(
                more == 1 ? "…and 1 more line" : string.Create(CultureInfo.InvariantCulture, $"…and {more} more lines"));
        return string.Join("\n", shown);
    }
}
