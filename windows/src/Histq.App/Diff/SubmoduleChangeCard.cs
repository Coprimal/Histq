// A submodule row's pointer change in the diff panel. Ported from SubmodulePanel.swift at d4011a0 (SubmoduleChangeCard
// 320-511: its title, state, uncommitted line, buttons and commits; SubmoduleCommitRow 513-547 through
// SubmodulePanel.CommitRow) and DiffView.swift 183-186 and 648-650 at d4011a0 (the card as the placeholder while it
// loads and as the content once loaded). Windows deviations: a WIP target is one side here (the Mac stacks one card per
// side); the unstaged side's Discard… is left out (Stage and Open Submodule are the plan's); a checkout on the recorded
// commit (only uncommitted files) says so instead of showing no card. Every text is sanitized; git's messages have their
// URL userinfo removed first. The card shown is read again when the submodules are (M11 task 10.4: a moved checkout or
// a new .gitmodules shows without another click).
using Histq.App.Detail;
using Histq.App.Graph;
using Histq.App.Repo;
using Histq.App.Settings;
using Histq.App.Shell;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.Diff;

/// <summary>
/// The pointer change of a gitlink file (a commit's, a stash's, a compare's or a WIP side's): "Submodule vendor/lib:
/// abc1234 → def5678", how it moved ("3 commits ahead", "Added at def5678", "Removed"), the checkout's uncommitted
/// files, Open Submodule (once checked out) and, for an unstaged move, Stage (SubmodulePanel.swift 416 at d4ecc67);
/// then the commits between with their refs. <see cref="Show"/> puts its skeleton in place in the call's frame (unless
/// quiet) and reads the pointer off the UI thread (<see cref="RepoTabSession.ReadSubmodulePointerAsync"/>); the spinner
/// fades in after SpinnerDelay; the next <see cref="Show"/> or <see cref="Cancel"/> drops the read. While loaded, a
/// <see cref="RepoTabSession.SubmodulesChanged"/> reads the target shown again in place (quiet). Code only. UI thread.
/// </summary>
internal sealed partial class SubmoduleChangeCard : Grid
{
    private const int PathLength = 200;
    private const int MessageLength = 600;

    private readonly RepoTabSession _session;
    private readonly WindowManager _manager;
    private readonly StackPanel _skeleton = new() { Spacing = 12, Padding = new Thickness(0, 2, 0, 0) };
    private readonly ProgressRing _spinner = new()
    {
        Width = 24,
        Height = 24,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        IsActive = false,
        Opacity = 0,
        IsHitTestVisible = false,
    };
    private readonly DispatcherQueueTimer _spinnerTimer;
    /// <summary>The lines and buttons, then the commits in the height left (a star row, so they scroll).</summary>
    private readonly Grid _content = new() { RowSpacing = 4, Visibility = Visibility.Collapsed };
    private readonly TextBlock _title = new()
    {
        FontSize = 14,
        FontWeight = FontWeights.SemiBold,
        // No middle trimming in WinUI: up to 2 lines, so the "abc1234 → def5678" end is not cut.
        TextTrimming = TextTrimming.CharacterEllipsis,
        TextWrapping = TextWrapping.Wrap,
        MaxLines = 2,
        IsTextSelectionEnabled = true,
    };
    private readonly TextBlock _state = new() { FontSize = SettingsRows.CaptionSize };
    private readonly TextBlock _uncommitted = new() { FontSize = SettingsRows.CaptionSize, Foreground = SettingsRows.Secondary };
    private readonly StackPanel _buttons = new() { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _note = new()
    {
        FontSize = 13,
        Foreground = SettingsRows.Secondary,
        TextWrapping = TextWrapping.Wrap,
        IsTextSelectionEnabled = true,
        Margin = new Thickness(0, 6, 0, 0),
    };
    private readonly StackPanel _commits = new() { Margin = new Thickness(-6, 6, 0, 0) };

    private CancellationTokenSource? _read;
    private int _token;

    /// <summary>The target shown or being read; null after <see cref="Cancel"/>.</summary>
    private FileTarget? _target;

    internal SubmoduleChangeCard(RepoTabSession session, WindowManager manager)
    {
        _session = session;
        _manager = manager;
        Padding = new Thickness(12, 6, 12, 8);
        AutomationProperties.SetName(this, "Submodule pointer change");

        foreach (double width in new[] { 300d, 160d })
            _skeleton.Children.Add(Bar(width));
        _skeleton.Children.Add(new Border { Height = 22 });
        foreach (double width in new[] { 280d, 220d, 320d })
            _skeleton.Children.Add(Bar(width));

        FrameworkElement[] parts = [_title, _state, _uncommitted, _buttons, _note];
        for (int row = 0; row < parts.Length; row++)
        {
            _content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(parts[row], row);
            _content.Children.Add(parts[row]);
        }

        _content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var commits = new ScrollViewer
        {
            Content = _commits,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        Grid.SetRow(commits, parts.Length);
        _content.Children.Add(commits);
        Children.Add(_skeleton);
        Children.Add(_spinner);
        Children.Add(_content);

        _spinnerTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _spinnerTimer.Interval = PaletteResources.TimeSpan("SpinnerDelay");
        _spinnerTimer.IsRepeating = false;
        _spinnerTimer.Tick += (_, _) =>
        {
            if (_skeleton.Visibility != Visibility.Visible)
                return;
            _spinner.IsActive = true;
            _spinner.Opacity = 1;
        };

        // Followed while in the tree only: the session never keeps an unloaded card alive.
        Loaded += (_, _) =>
        {
            _session.SubmodulesChanged -= OnSubmodulesChanged;
            _session.SubmodulesChanged += OnSubmodulesChanged;
        };
        Unloaded += (_, _) =>
        {
            // A quick remove and add (a layout change) can deliver this Unloaded after the new Loaded: still followed.
            if (!IsLoaded)
                _session.SubmodulesChanged -= OnSubmodulesChanged;
        };
    }

    /// <summary>Shows <paramref name="target"/>'s pointer change: its skeleton now (what shows stays with
    /// <paramref name="quiet"/>, a read again after a status change), the read off the UI thread, then the card or why
    /// there is none. UI thread.</summary>
    internal void Show(FileTarget target, bool quiet = false) => _ = ShowAsync(target, quiet);

    /// <summary>The submodules were read again (a moved checkout, a new <c>.gitmodules</c>): the target shown is read
    /// again in place, what shows staying until the new read lands.</summary>
    private void OnSubmodulesChanged()
    {
        if (_target is { } target && Visibility == Visibility.Visible)
            Show(target, quiet: true);
    }

    private async Task ShowAsync(FileTarget target, bool quiet)
    {
        _target = target;
        int token = ++_token;
        CancelRead();
        if (!quiet || _content.Visibility != Visibility.Visible)
            ShowSkeleton();
        var cancel = new CancellationTokenSource();
        _read = cancel;
        SubmodulePointer? pointer = null;
        string? failure = null;
        try
        {
            // Its git reads run off the UI thread.
            pointer = await _session.ReadSubmodulePointerAsync(target, cancel.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (GitError error)
        {
            failure = string.IsNullOrWhiteSpace(error.StderrTail) ? "git failed." : error.StderrTail;
        }
        catch (Exception error)
        {
            CrashLog.Recovered("SubmoduleChangeCard (pointer not read)", error);
            failure = error.Message;
        }

        if (token != _token)
            return;
        if (ReferenceEquals(_read, cancel))
            _read = null;
        cancel.Dispose();
        try
        {
            if (failure is not null)
            {
                ShowNote("Histq couldn't read the submodule's pointer: "
                    + DisplayText.Sanitize(DisplayText.RedactUrlCredentials(failure), MessageLength));
            }
            else if (pointer is null)
            {
                ShowNote("This submodule's pointer did not change here.");
            }
            else
            {
                ShowPointer(target.File.Path, pointer);
            }
        }
        catch (Exception error)
        {
            // Not left on its skeleton: the card says it failed.
            CrashLog.Recovered("SubmoduleChangeCard (pointer not shown)", error);
            ShowNote("Histq couldn't show the submodule's pointer: "
                + DisplayText.Sanitize(DisplayText.RedactUrlCredentials(error.Message), MessageLength));
        }
    }

    /// <summary>Nothing shows any more: the read is dropped and the spinner stops. UI thread.</summary>
    internal void Cancel()
    {
        _target = null;
        _token++;
        CancelRead();
        StopSpinner();
    }

    // Text (SubmoduleChangeCard.title and state at d4011a0)

    /// <summary>"Submodule vendor/lib: abc1234 → def5678"; one id when added or removed.</summary>
    internal static string Title(string path, SubmodulePointer pointer) =>
        "Submodule " + path + ": " + string.Join(" → ", new[] { pointer.From, pointer.To }.OfType<string>().Select(Short));

    /// <summary>How the pointer moved: "Removed", "Added at def5678", "3 commits ahead", "2 commits behind (rewind)",
    /// both, "Moved to another commit" when the checkout can't tell; "On the recorded commit" for a checkout that did not
    /// move (Windows: its uncommitted files alone).</summary>
    internal static string State(SubmodulePointer pointer)
    {
        if (pointer.To is not { } to)
            return "Removed";
        if (pointer.From is null)
            return "Added at " + Short(to);
        if (string.Equals(pointer.From, to, StringComparison.Ordinal))
            return "On the recorded commit";
        if (pointer.Change is not { Available: true } change)
            return "Moved to another commit";
        string ahead = Count(change.Ahead, "commit") + " ahead";
        return (change.Ahead > 0, change.Behind > 0) switch
        {
            (true, false) => ahead,
            (false, true) => Count(change.Behind, "commit") + " behind (rewind)",
            (true, true) => $"{ahead}, {change.Behind} behind",
            _ => "Moved to another commit",
        };
    }

    private static string Count(int value, string noun) => value == 1 ? $"1 {noun}" : $"{value} {noun}s";

    private static string Short(string id) => id[..Math.Min(7, id.Length)];

    // Showing

    private void ShowPointer(string path, SubmodulePointer pointer)
    {
        HideSkeleton();
        string title = DisplayText.Sanitize(Title(path, pointer), PathLength);
        _title.Text = title;
        ToolTipService.SetToolTip(_title, title);
        _state.Text = State(pointer);
        _state.Visibility = Visibility.Visible;
        _uncommitted.Text = pointer.Uncommitted == 1 ? "1 uncommitted file" : $"{pointer.Uncommitted} uncommitted files";
        _uncommitted.Visibility = pointer.Uncommitted > 0 ? Visibility.Visible : Visibility.Collapsed;

        _buttons.Children.Clear();
        if (pointer.IsCheckedOut)
        {
            _buttons.Children.Add(Action("Open Submodule", "Open the submodule's folder in a new tab", prominent: false,
                () => OpenSubmodule(path)));
        }

        if (pointer is { Side: DiffSide.Unstaged, From: { } from, To: { } to } && !string.Equals(from, to, StringComparison.Ordinal))
        {
            _buttons.Children.Add(Action("Stage", "Record the checked-out commit in this repository's index",
                prominent: true, () => _ = _session.StageSubmodulePointerAsync(path)));
        }

        _buttons.Visibility = _buttons.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        _commits.Children.Clear();
        string? note = null;
        if (pointer.To is null)
        {
            note = null;
        }
        else if (!pointer.IsCheckedOut)
        {
            note = "Not checked out: the commits between can't be listed.";
        }
        else if (pointer.Change is { Available: true } change)
        {
            GraphDateFormatter dates = new(_manager.GraphLook.DateFormat);
            foreach (SubmoduleChange.Commit commit in change.Commits)
            {
                _commits.Children.Add(SubmodulePanel.CommitRow(commit, dates,
                    "In the new pointer, not in the old one", "In the old pointer, not in the new one"));
            }
        }
        else if (!string.Equals(pointer.From, pointer.To, StringComparison.Ordinal))
        {
            note = "These commits are not in the submodule's clone: fetch it to see them.";
        }

        _note.Text = note ?? string.Empty;
        _note.Visibility = note is null ? Visibility.Collapsed : Visibility.Visible;
        _content.Visibility = Visibility.Visible;
        AutomationProperties.SetName(this, DisplayText.ForAutomation(title + ". " + _state.Text));
    }

    /// <summary>Why there is no card (no gitlink change, or the read failed).</summary>
    private void ShowNote(string text)
    {
        HideSkeleton();
        _title.Text = string.Empty;
        _state.Visibility = Visibility.Collapsed;
        _uncommitted.Visibility = Visibility.Collapsed;
        _buttons.Children.Clear();
        _buttons.Visibility = Visibility.Collapsed;
        _commits.Children.Clear();
        _note.Text = text;
        _note.Visibility = Visibility.Visible;
        _content.Visibility = Visibility.Visible;
        AutomationProperties.SetName(this, DisplayText.ForAutomation(text));
    }

    /// <summary>Open Submodule: the submodule's folder as a repo of its own in a new tab of this tab's window
    /// (SidebarView.OpenSubmodule: only a folder <see cref="RepoTabSession.SubmoduleFolder"/> accepts).</summary>
    private async void OpenSubmodule(string path)
    {
        try
        {
            if (await _session.SubmoduleFolderCheckedAsync(path) is { } folder && _manager.TabOf(_session) is { } tab)
                _manager.OpenRepo(tab.Window, folder);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            CrashLog.Recovered("SubmoduleChangeCard open submodule", error);
        }
    }

    private void ShowSkeleton()
    {
        _content.Visibility = Visibility.Collapsed;
        _skeleton.Visibility = Visibility.Visible;
        StopSpinner();
        _spinnerTimer.Start();
        AutomationProperties.SetName(this, "Submodule pointer change, loading");
    }

    private void HideSkeleton()
    {
        StopSpinner();
        _skeleton.Visibility = Visibility.Collapsed;
    }

    private void StopSpinner()
    {
        _spinnerTimer.Stop();
        _spinner.IsActive = false;
        _spinner.Opacity = 0;
    }

    private void CancelRead()
    {
        if (_read is not { } read)
            return;
        _read = null;
        read.Cancel();
        read.Dispose();
    }

    /// <summary>A button of the card (SubmodulePanel's look); its help as the tooltip.</summary>
    private static Button Action(string title, string help, bool prominent, System.Action perform)
    {
        var button = new Button
        {
            Content = title,
            FontSize = 12,
            Padding = new Thickness(10, 2, 10, 2),
            CornerRadius = new CornerRadius(11),
        };
        if (prominent && Application.Current.Resources.TryGetValue("AccentButtonStyle", out object? accent)
            && accent is Style style)
        {
            button.Style = style;
        }

        ToolTipService.SetToolTip(button, help);
        button.Click += (_, _) => perform();
        return button;
    }

    /// <summary>A skeleton bar of a text line.</summary>
    private static Border Bar(double width) => new()
    {
        Width = width,
        Height = 11,
        CornerRadius = new CornerRadius(5.5),
        Background = new SolidColorBrush(PaletteResources.Color("SkeletonFillColor")),
        HorizontalAlignment = HorizontalAlignment.Left,
    };
}
