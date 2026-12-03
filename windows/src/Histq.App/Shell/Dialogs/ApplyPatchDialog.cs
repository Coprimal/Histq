// The Apply Patch preview. Ported from ApplyPatchModal.swift at 888c259 (whole): the source as the subtitle, the
// loading state (rows in the file rows' shape, the spinner only when the read is slow), the patch's files with their
// added and removed line counts or "binary", "3 files · 2 commits", the verdict, Cancel (Esc), Apply as Commits (a
// mail series only) and Apply to Working Tree (Enter), each off with its reason; the Repository menu's Apply Patch…
// and Apply Patch from Clipboard open it (GraphMenus.swift 1140-1166 at 888c259, RepoSession+Patch.swift 89-117 at
// 888c259: the file picker, then the preview at once in its loading state). Everything shown from the patch (paths,
// git's reason) is untrusted text: sanitized, plain runs. Windows deviations: ContentDialog buttons have no tooltip, so
// the reason a button is off because of the repository's state shows as a line under the verdict; the path is cut at
// its end (no middle truncation), whole in its tooltip.
using Histq.App.Repo;
using Histq.App.Settings;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using VirtualKey = Windows.System.VirtualKey;

namespace Histq.App.Shell.Dialogs;

/// <summary>
/// The Apply Patch dialog of a repo tab's session: it opens at once in its loading state (the click reacts first) while
/// the patch is read, checked (<see cref="PatchFile.Validate"/>) and previewed off the UI thread, then shows the
/// preview or why it cannot be applied. Apply to Working Tree (the default: Enter) and Apply as Commits (a mail series)
/// start the session's write in the click's own turn (its running status in the footer) and close the dialog; Cancel
/// and Esc close it, and closing cancels a read still running. The buttons follow the session's status and operation
/// state while the dialog is up. UI thread.
/// </summary>
internal sealed partial class ApplyPatchDialog : ContentDialog
{
    /// <summary>A file row's height (ApplyPatchMetrics.rowHeight).</summary>
    private const double RowHeight = 24;

    /// <summary>About eight rows; more scroll (ApplyPatchMetrics.listMaxHeight).</summary>
    private const double ListMaxHeight = 192;

    /// <summary>The most text elements of the source shown (a file's name).</summary>
    private const int SourceLength = 200;

    /// <summary>The most text elements of a path shown (its tooltip has the same cap).</summary>
    private const int PathLength = 400;

    /// <summary>The most text elements of a reason shown (git's, a read's).</summary>
    private const int MessageLength = 600;

    private const string CleanGlyph = "";
    private const string ThreeWayGlyph = "";
    private const string FailsGlyph = "";

    private static readonly double[] s_skeleton = [0.7, 0.5, 0.6];

    private readonly RepoTabSession _session;
    private readonly CancellationTokenSource _cancel = new();
    private readonly StackPanel _loading = new() { Spacing = 10 };
    private readonly ProgressRing _spinner;
    private readonly DispatcherQueueTimer _spinnerTimer;
    private readonly StackPanel _loaded = new() { Spacing = 10, Visibility = Visibility.Collapsed };
    private readonly TextBlock _summary = new() { FontSize = SettingsRows.CaptionSize, Foreground = SettingsRows.Secondary };
    private readonly ListView _files;
    private readonly StackPanel _verdict = new() { Spacing = 4 };
    private readonly TextBlock _reason = new()
    {
        FontSize = SettingsRows.CaptionSize,
        Foreground = SettingsRows.Secondary,
        TextWrapping = TextWrapping.Wrap,
        Visibility = Visibility.Collapsed,
    };
    private readonly TextBlock _error = SettingsRows.ErrorText();

    /// <summary>The read's result; null while it runs.</summary>
    private PatchPreviewLoad? _load;
    private bool _reading;
    private bool _applied;
    private bool _closed;

    private ApplyPatchDialog(XamlRoot root, RepoTabSession session, string source)
    {
        _session = session;
        XamlRoot = root;
        if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out object? style) && style is Style dialogStyle)
            Style = dialogStyle;
        Title = "Apply Patch";
        PrimaryButtonText = "Apply to Working Tree";
        SecondaryButtonText = "";
        CloseButtonText = "Cancel";
        DefaultButton = ContentDialogButton.Primary;
        IsPrimaryButtonEnabled = false;
        AutomationProperties.SetName(this, "Apply Patch");

        var subtitle = new TextBlock
        {
            Text = DisplayText.Sanitize(source, SourceLength),
            Foreground = SettingsRows.Secondary,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        _spinner = new ProgressRing
        {
            Width = PaletteResources.Double("SpinnerSize"),
            Height = PaletteResources.Double("SpinnerSize"),
            IsActive = true,
            Opacity = 0,
            OpacityTransition = new ScalarTransition { Duration = PaletteResources.TimeSpan("MotionStandardDuration") },
        };
        AutomationProperties.SetName(_spinner, "Reading the patch");
        _spinnerTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _spinnerTimer.Interval = PaletteResources.TimeSpan("SpinnerDelay");
        _spinnerTimer.IsRepeating = false;
        _spinnerTimer.Tick += (_, _) =>
        {
            if (_reading)
                _spinner.Opacity = 1;
        };
        BuildPlaceholder();

        _files = new ListView
        {
            SelectionMode = ListViewSelectionMode.None,
            IsItemClickEnabled = false,
            MaxHeight = ListMaxHeight,
        };
        AutomationProperties.SetName(_files, "Files");
        _files.ChoosingItemContainer += OnChoosingItemContainer;
        _files.ContainerContentChanging += OnContainerContentChanging;
        _loaded.Children.Add(_summary);
        _loaded.Children.Add(_files);
        _loaded.Children.Add(_verdict);
        _error.Visibility = Visibility.Collapsed;
        _error.IsTextSelectionEnabled = true;
        AutomationProperties.SetLiveSetting(_error, AutomationLiveSetting.Assertive);

        var content = new StackPanel { Spacing = 10, MinWidth = 440, MaxWidth = 520 };
        content.Children.Add(subtitle);
        content.Children.Add(_loading);
        content.Children.Add(_loaded);
        content.Children.Add(_error);
        content.Children.Add(_reason);
        // Enter applies (the default button) wherever the focus is in the content, the file list too.
        content.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Enter)
                return;
            e.Handled = true;
            if (ApplyToWorkingTree())
                Hide();
        };
        Content = content;

        PrimaryButtonClick += (_, args) => args.Cancel = !ApplyToWorkingTree();
        SecondaryButtonClick += (_, args) => args.Cancel = !ApplyCommits();
        _session.WritesChanged += Refresh;
        _session.OperationStateChanged += Refresh;
        _session.Loaded += OnLoaded;
        Closed += (_, _) =>
        {
            _closed = true;
            _spinnerTimer.Stop();
            _cancel.Cancel();
            _session.WritesChanged -= Refresh;
            _session.OperationStateChanged -= Refresh;
            _session.Loaded -= OnLoaded;
        };
        SetReading(true);
    }

    /// <summary>Repository › Apply Patch…: the file picker (a <c>.patch</c>, <c>.diff</c> or <c>.txt</c> file), then
    /// the dialog at once on that file's read (<see cref="RepoTabSession.ReadPatchFileAsync"/>). Nothing when the
    /// picker is cancelled, an operation started meanwhile, or another dialog is up. UI thread.</summary>
    public static async Task FromFileAsync(MainWindow window, RepoTabSession session)
    {
        if (session.ApplyPatchMenuReason is not null || await session.PickPatchFileAsync(window) is not { } path)
            return;
        await ShowAsync(window, session, Path.GetFileName(path), ct => session.ReadPatchFileAsync(path, ct));
    }

    /// <summary>Repository › Apply Patch from Clipboard: the dialog at once on the clipboard's text, read in this turn
    /// (the user's click; <see cref="RepoTabSession.ReadClipboardPatchAsync"/>). UI thread.</summary>
    public static Task FromClipboardAsync(MainWindow window, RepoTabSession session) =>
        session.ApplyPatchMenuReason is null
            ? ShowAsync(window, session, "Clipboard", session.ReadClipboardPatchAsync)
            : Task.CompletedTask;

    /// <summary>Takes the window's dialog gate, starts <paramref name="read"/> and shows the dialog in its loading
    /// state; ends once it closed. Nothing while another dialog is up in the window. UI thread.</summary>
    private static async Task ShowAsync(
        MainWindow window, RepoTabSession session, string source, Func<CancellationToken, Task<PatchPreviewLoad>> read)
    {
        if (window.Content?.XamlRoot is not { } root || !DialogGate.TryEnter(root))
            return;
        try
        {
            var dialog = new ApplyPatchDialog(root, session, source);
            // Started before the dialog shows: the clipboard is read in the click's turn.
            _ = dialog.LoadAsync(read);
            await dialog.ShowAsync();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Apply Patch dialog (not shown)", error);
        }
        finally
        {
            DialogGate.Exit(root);
        }
    }

    /// <summary>Waits for <paramref name="read"/>, then shows its preview or its reason. Never throws.</summary>
    private async Task LoadAsync(Func<CancellationToken, Task<PatchPreviewLoad>> read)
    {
        PatchPreviewLoad load;
        try
        {
            load = await read(_cancel.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Apply Patch read", error);
            load = new PatchPreviewLoad(null, null, "The patch could not be read.");
        }

        if (_closed)
            return;
        try
        {
            _load = load;
            SetReading(false);
            if (load.Preview is { } preview && load.Data is not null)
                ShowPreview(preview);
            else
                ShowError(load.Error ?? "This patch cannot be applied.");
            Refresh();
            FocusAfterLoad();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Apply Patch preview (not shown)", error);
        }
    }

    /// <summary>The dialog opened with Apply to Working Tree off, so the focus is not on it: once it turns on, it takes
    /// the focus (Enter applies); else the file list does, so Enter does not press Cancel.</summary>
    private void FocusAfterLoad()
    {
        if (IsPrimaryButtonEnabled && GetTemplateChild("PrimaryButton") is Button primary)
            primary.Focus(FocusState.Programmatic);
        else if (_files.Items.Count > 0)
            _files.Focus(FocusState.Programmatic);
    }

    // Actions.

    /// <summary>Apply to Working Tree when it can run now: the write starts (its running status in this turn); true
    /// then, and the dialog closes.</summary>
    private bool ApplyToWorkingTree()
    {
        if (_applied || WorkingTreeReason() is not null || _load?.Data is not { } data)
            return false;
        _applied = true;
        _ = _session.ApplyPatchToWorkingTreeAsync(data);
        return true;
    }

    /// <summary>Apply as Commits when it can run now, as <see cref="ApplyToWorkingTree"/>.</summary>
    private bool ApplyCommits()
    {
        if (_applied || CommitsReason() is not null || _load is not { Data: { } data, Preview: { } preview })
            return false;
        _applied = true;
        _ = _session.ApplyPatchCommitsAsync(data, preview.MailCount);
        return true;
    }

    // State (ApplyPatchModal's workingTreeReason and commitsReason).

    /// <summary>Why Apply to Working Tree is off; null when it is on.</summary>
    private string? WorkingTreeReason()
    {
        if (_load is null)
            return "Reading the patch…";
        if (_load.Data is null || _load.Preview is not { } preview)
            return "This patch cannot be applied.";
        if (preview.Result is PatchPreview.Verdict.Fails)
            return "This patch does not apply to the working tree.";
        return _session.ApplyPatchReason(asCommits: false);
    }

    /// <summary>Why Apply as Commits is off; null when it is on.</summary>
    private string? CommitsReason() =>
        _load is not { Data: not null, Preview.IsMailbox: true }
            ? "This patch is not a mail series."
            : _session.ApplyPatchReason(asCommits: true);

    /// <summary>The buttons' state and the repository's reason line, from the read and the session's state now.</summary>
    private void Refresh()
    {
        if (_closed)
            return;
        bool mailbox = _load is { Data: not null, Preview.IsMailbox: true };
        IsPrimaryButtonEnabled = !_applied && WorkingTreeReason() is null;
        SecondaryButtonText = mailbox ? "Apply as Commits" : "";
        IsSecondaryButtonEnabled = !_applied && mailbox && CommitsReason() is null;
        string? reason = null;
        if (_load is { Data: not null, Preview: not null })
        {
            reason = _session.ApplyPatchReason(asCommits: false)
                ?? (mailbox && _session.ApplyPatchReason(asCommits: true) is { } commits ? "Apply as Commits: " + commits : null);
        }

        _reason.Text = reason ?? string.Empty;
        _reason.Visibility = reason is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnLoaded(Graph.GraphData data) => Refresh();

    // Parts.

    /// <summary>The loading state: the spinner (after SpinnerDelay) with "Reading the patch…", then rows in the file
    /// rows' shape.</summary>
    private void BuildPlaceholder()
    {
        var status = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        status.Children.Add(_spinner);
        status.Children.Add(new TextBlock { Text = "Reading the patch…", Foreground = SettingsRows.Secondary });
        _loading.Children.Add(status);
        var rows = new StackPanel { IsHitTestVisible = false };
        AutomationProperties.SetAccessibilityView(rows, AccessibilityView.Raw);
        Brush fill = new SolidColorBrush(PaletteResources.Color("SkeletonFillColor"));
        foreach (double fraction in s_skeleton)
        {
            var row = new Grid { Height = RowHeight, ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Border path = Bar(fill);
            path.Width = 380 * fraction;
            path.HorizontalAlignment = HorizontalAlignment.Left;
            Border counts = Bar(fill);
            counts.Width = 56;
            Grid.SetColumn(counts, 1);
            row.Children.Add(path);
            row.Children.Add(counts);
            rows.Children.Add(row);
        }

        _loading.Children.Add(rows);
    }

    private static Border Bar(Brush fill) => new()
    {
        Height = 11,
        CornerRadius = new CornerRadius(5),
        Background = fill,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private void SetReading(bool reading)
    {
        _reading = reading;
        _spinnerTimer.Stop();
        _spinner.Opacity = 0;
        _spinner.IsActive = reading;
        _loading.Visibility = reading ? Visibility.Visible : Visibility.Collapsed;
        if (reading)
            _spinnerTimer.Start();
    }

    /// <summary>The preview: "3 files" ("· 2 commits" for a mail series), the file rows (as tall as their rows, up to
    /// <see cref="ListMaxHeight"/>), the verdict.</summary>
    private void ShowPreview(PatchPreview preview)
    {
        string files = preview.Files.Count == 1 ? "1 file" : $"{preview.Files.Count} files";
        _summary.Text = preview.IsMailbox
            ? files + " · " + (preview.MailCount == 1 ? "1 commit" : $"{preview.MailCount} commits")
            : files;
        _files.Height = Math.Min(preview.Files.Count * RowHeight, ListMaxHeight);
        _files.ItemsSource = preview.Files.ToList();
        ShowVerdict(preview.Result);
        _loaded.Visibility = Visibility.Visible;
    }

    /// <summary>"Applies cleanly", "Needs a 3-way merge: …", or "Does not apply" with git's reason (redacted,
    /// sanitized, selectable).</summary>
    private void ShowVerdict(PatchPreview.Verdict verdict)
    {
        (string glyph, string text, string color) = verdict switch
        {
            PatchPreview.Verdict.Clean => (CleanGlyph, "Applies cleanly", "DiffAddedSignColor"),
            PatchPreview.Verdict.ThreeWay => (ThreeWayGlyph, "Needs a 3-way merge: the result is staged and may conflict",
                "BrandAccentColor"),
            _ => (FailsGlyph, "Does not apply", "Lane6Color"),
        };
        var tone = new SolidColorBrush(PaletteResources.Color(color));
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var icon = new FontIcon { Glyph = glyph, FontSize = 14, Foreground = tone };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        line.Children.Add(icon);
        line.Children.Add(new TextBlock { Text = text, Foreground = tone, TextWrapping = TextWrapping.Wrap });
        _verdict.Children.Clear();
        _verdict.Children.Add(line);
        if (verdict is PatchPreview.Verdict.Fails { Message: { Length: > 0 } message })
        {
            _verdict.Children.Add(new TextBlock
            {
                // GitResult already redacted the tail; again here, as every shown git message.
                Text = DisplayText.Sanitize(DisplayText.RedactUrlCredentials(message), MessageLength),
                FontSize = SettingsRows.CaptionSize,
                Foreground = SettingsRows.Secondary,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            });
        }
    }

    private void ShowError(string message)
    {
        _error.Text = DisplayText.Sanitize(message, MessageLength);
        _error.Visibility = Visibility.Visible;
    }

    /// <summary>Each container is made here with its own row element (kept in its Tag; no XAML template) and reused
    /// as it is.</summary>
    private static void OnChoosingItemContainer(ListViewBase sender, ChoosingItemContainerEventArgs args)
    {
        if (args.ItemContainer is not ListViewItem { Tag: FileRow })
        {
            var row = new FileRow();
            args.ItemContainer = new ListViewItem
            {
                Content = row,
                Tag = row,
                MinHeight = RowHeight,
                Height = RowHeight,
                Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
            };
        }

        args.IsContainerPrepared = true;
    }

    private static void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not PatchPreview.File file || args.ItemContainer is not ListViewItem container)
            return;
        if (container.Tag is not FileRow row)
        {
            row = new FileRow();
            container.Tag = row;
        }

        if (!ReferenceEquals(container.Content, row))
            container.Content = row;
        row.Show(file);
        AutomationProperties.SetName(container, DisplayText.ForAutomation(file.IsBinary
            ? file.Path + ", binary"
            : $"{file.Path}, {file.Additions} added, {file.Deletions} removed"));
        args.Handled = true;
    }

    /// <summary>One file of the preview (FileRow): its path, then its added and removed line counts, or
    /// "binary".</summary>
    private sealed partial class FileRow : Grid
    {
        private readonly TextBlock _path = new()
        {
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        private readonly TextBlock _added = Count("DiffAddedSignColor");
        private readonly TextBlock _removed = Count("DiffRemovedSignColor");
        private readonly StackPanel _counts = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
        private readonly Border _binary;

        public FileRow()
        {
            ColumnSpacing = 12;
            Padding = new Thickness(4, 0, 4, 0);
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _counts.Children.Add(_added);
            _counts.Children.Add(_removed);
            _counts.VerticalAlignment = VerticalAlignment.Center;
            _binary = new Border
            {
                BorderThickness = new Thickness(1),
                BorderBrush = SettingsRows.Secondary,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(6, 0, 6, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = "binary",
                    FontSize = 11,
                    FontWeight = Microsoft.UI.Text.FontWeights.Medium,
                    Foreground = SettingsRows.Secondary,
                },
            };
            Grid.SetColumn(_counts, 1);
            Grid.SetColumn(_binary, 1);
            Children.Add(_path);
            Children.Add(_counts);
            Children.Add(_binary);
        }

        public void Show(PatchPreview.File file)
        {
            string path = DisplayText.Sanitize(file.Path, PathLength);
            _path.Text = path;
            ToolTipService.SetToolTip(_path, path);
            _counts.Visibility = file.IsBinary ? Visibility.Collapsed : Visibility.Visible;
            _binary.Visibility = file.IsBinary ? Visibility.Visible : Visibility.Collapsed;
            _added.Text = "+" + file.Additions.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _removed.Text = "−" + file.Deletions.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        private static TextBlock Count(string color) => new()
        {
            FontWeight = Microsoft.UI.Text.FontWeights.Medium,
            Foreground = new SolidColorBrush(PaletteResources.Color(color)),
            VerticalAlignment = VerticalAlignment.Center,
        };
    }
}
