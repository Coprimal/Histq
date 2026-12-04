// Ported from App/Repo/OperationBanner.swift at 52c12c9 (the card, its texts and tones) and RepoSession.swift at
// 52c12c9 (5279 the Abort confirmation, 5291 the Skip confirmation); the git am parts from OperationBanner.swift at
// 888c259 (Skip in a patch apply and its help 46-50, the noun 98, the icon 109) and RepoSession.swift at 888c259
// (skipOperation's "Skip this patch?" 5528-5540); the title of every operation from OperationBanner.swift at d4011a0
// (55-57, title(_ state:) 79-90) with RepoState's labels (RepoState.swift 1-183 at d4011a0).
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Histq.App.Repo;

/// <summary>
/// The card at the top of panel 2 while a merge, rebase, cherry-pick, revert or patch apply (<c>git am</c>) is stopped
/// (<see cref="RepoTabSession.OperationState"/>): what is in progress, how many files still have conflicts, and its
/// buttons: Continue (disabled until no file is conflicted, no confirmation), Abort (confirmed) and, in a rebase or a
/// patch apply, Skip (confirmed). Each runs through the session's runner (its failure toast says why it was refused);
/// the status read after it updates the banner, or collapses it once the operation is over, in the frame the rows and
/// the WIP change. A running step shows a small spinner on its button, and every button waits until it ends. Collapsed
/// while nothing is in progress.
/// <para>
/// The title names both sides from the operation state's labels (<see cref="RepoState.Snapshot.Labels"/>, pane A and
/// pane B of the conflict editor; sanitized and capped): "Merging feature into main", "Rebasing onto main: replaying
/// 1a2b3c4 Fix it", "Cherry-picking 1a2b3c4 Fix it onto main", "Reverting 1a2b3c4 Fix it on main", "Applying patch
/// 2/3: Fix it onto main". A patch apply whose label has no counters (git am's files not read with the state) gets
/// them from <see cref="RepoTabSession.ReadAmProgressAsync"/> (read off the UI thread again each time the banner shows a
/// change). A rebase stopped at an edit row (no conflicts) shows Continue enabled, Abort and Skip.
/// </para>
/// </summary>
internal sealed partial class OperationBanner : Grid
{
    private const string MergeGlyph = "";
    private const string RebaseGlyph = "";
    private const string CherryPickGlyph = "";
    private const string RevertGlyph = "";
    private const string AmGlyph = "";

    private readonly RepoTabSession _session;
    private readonly Action _focusAway;
    private readonly Border _card;
    private readonly Grid _tint;
    private readonly FontIcon _icon;
    private readonly TextBlock _title;
    private readonly TextBlock _detail;
    private readonly StepButton _skip;
    private readonly StepButton _abort;
    private readonly StepButton _continue;
    private readonly SolidColorBrush _secondary;

    /// <summary>A git am's counters as last read (null: not read, or none), and the read's number: an older read's
    /// answer is dropped.</summary>
    private RepoTabSession.AmProgress? _amProgress;
    private int _amTurn;

    /// <param name="session">The tab's session: its operation state and steps.</param>
    /// <param name="focusAway">Moves the keyboard focus out (to what panel 2 shows) when the banner collapses with it
    /// inside.</param>
    public OperationBanner(RepoTabSession session, Action focusAway)
    {
        _session = session;
        _focusAway = focusAway;
        Visibility = Visibility.Collapsed;
        // The 8 epx gap between the banner's card and the panel under it (SectionCardMetrics.spacing).
        Margin = new Thickness(0, 0, 0, 8);
        _secondary = new SolidColorBrush(PaletteResources.Color("TabTitleColor"));

        _icon = new FontIcon { FontSize = 16, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAccessibilityView(_icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        _title = new TextBlock
        {
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        // The title is the banner's one element for UI Automation, named with the detail too (the Mac combines both
        // texts); polite, so its appearance is read out (Announce).
        AutomationProperties.SetLiveSetting(_title, AutomationLiveSetting.Polite);
        _detail = new TextBlock
        {
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        AutomationProperties.SetAccessibilityView(_detail, AccessibilityView.Raw);
        var texts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(_title);
        texts.Children.Add(_detail);
        Grid.SetColumn(texts, 1);

        _skip = new StepButton("Skip", prominent: false);
        _abort = new StepButton("Abort", prominent: false);
        _continue = new StepButton("Continue", prominent: true);
        _skip.Click += (_, _) => _ = SkipAsync();
        _abort.Click += (_, _) => _ = AbortAsync();
        _continue.Click += (_, _) => _ = ContinueAsync();
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        buttons.Children.Add(_skip);
        buttons.Children.Add(_abort);
        buttons.Children.Add(_continue);
        Grid.SetColumn(buttons, 2);

        _tint = new Grid { Padding = new Thickness(10), ColumnSpacing = 10 };
        _tint.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _tint.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _tint.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _tint.Children.Add(_icon);
        _tint.Children.Add(texts);
        _tint.Children.Add(buttons);
        // A sheet card (as the panels), tinted with its tone (NoticeTint: the surface mixed 12 % toward the tone, a 1 epx
        // edge of the tone at 30 %).
        _card = new Border
        {
            Background = PaletteResources.Brush("SheetCardBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = (CornerRadius)Application.Current.Resources["CardCornerRadius"],
            Child = _tint,
        };
        _tint.CornerRadius = _card.CornerRadius;
        Children.Add(_card);

        _session.OperationStateChanged += Show;
        Show();
    }

    /// <summary>Shows the session's operation state and running step (nothing while no operation is in progress). UI
    /// thread.</summary>
    private void Show()
    {
        if (_session.OperationState is not { IsOperationInProgress: true } state)
        {
            // The next git am starts without this one's counters.
            _amProgress = null;
            Hide();
            return;
        }

        RepoState.Operation operation = state.Operation;
        int conflicts = state.ConflictedPaths.Count;
        RepoTabSession.OperationStep? running = _session.RunningOperationStep;
        bool busy = running is not null;
        // While files are conflicted, the WIP's Conflicted card's gold (the Mac's banner takes its conflicted rows'
        // pink, which Windows has no token for); the accent blue once it can continue.
        Color tone = PaletteResources.Color(conflicts == 0 ? "BrandAccentColor" : "ConflictToneColor");
        var toneBrush = new SolidColorBrush(tone);
        _icon.Glyph = Glyph(operation);
        _icon.Foreground = toneBrush;
        _card.BorderBrush = new SolidColorBrush(WithAlpha(tone, 0.3));
        _tint.Background = new SolidColorBrush(WithAlpha(tone, 0.12));

        _detail.Text = conflicts == 0
            ? "All conflicts are resolved. Continue to finish."
            : conflicts == 1
                ? "1 conflicted file left. Resolve it to continue."
                : $"{conflicts} conflicted files left. Resolve them to continue.";
        _detail.Foreground = conflicts == 0 ? _secondary : toneBrush;
        if (operation == RepoState.Operation.Am)
        {
            ShowTitle(Title(state, _amProgress));
            _ = ReadAmProgressAsync();
        }
        else
        {
            _amProgress = null;
            ShowTitle(Title(state, null));
        }

        bool am = operation == RepoState.Operation.Am;
        _skip.Visibility = operation == RepoState.Operation.Rebase || am ? Visibility.Visible : Visibility.Collapsed;
        _skip.Show(running == RepoTabSession.OperationStep.Skip, enabled: !busy,
            am ? "Leave this patch out" : "Leave the commit being replayed out of the branch");
        _abort.Show(running == RepoTabSession.OperationStep.Abort, enabled: !busy,
            "Go back to before the " + Noun(operation));
        _continue.Show(running == RepoTabSession.OperationStep.Continue, enabled: _session.CanContinueOperation,
            conflicts == 0 ? "Finish this step" : "Resolve every conflicted file first");
        if (Visibility == Visibility.Visible)
            return;
        Visibility = Visibility.Visible;
        Announce();
    }

    /// <summary>The title line, its tooltip and the banner's automation name (the title and the detail).</summary>
    private void ShowTitle(string title)
    {
        _title.Text = title;
        ToolTipService.SetToolTip(_title, title);
        AutomationProperties.SetName(_title, title + ". " + _detail.Text);
    }

    /// <summary>Reads the git am's counters off the UI thread, then shows them in the title while that am is still the
    /// operation shown; a newer read wins. Never throws.</summary>
    private async Task ReadAmProgressAsync()
    {
        int turn = ++_amTurn;
        try
        {
            RepoTabSession.AmProgress? progress = await _session.ReadAmProgressAsync();
            if (turn != _amTurn || _session.OperationState is not { Operation: RepoState.Operation.Am } state
                || progress == _amProgress)
            {
                return;
            }

            _amProgress = progress;
            ShowTitle(Title(state, progress));
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Operation banner am progress (not shown)", error);
        }
    }

    /// <summary>The most text elements of a label in the title (a branch, a commit's short hash and subject, a
    /// patch's counters and subject); the title line trims what is left over.</summary>
    private const int LabelLength = 120;

    /// <summary>
    /// The title of <paramref name="state"/> (OperationBanner.title at d4011a0), each label sanitized: "Merging
    /// &lt;b&gt; into &lt;a&gt;", "Rebasing onto &lt;a&gt;: replaying &lt;b&gt;", "Cherry-picking &lt;b&gt; onto
    /// &lt;a&gt;", "Reverting &lt;b without "Revert "&gt; on &lt;a&gt;", "Applying &lt;b with "Patch" lower-cased&gt; onto
    /// &lt;a&gt;" (a patch label without counters takes <paramref name="progress"/>'s: "Applying patch 2/3 onto main").
    /// </summary>
    internal static string Title(RepoState.Snapshot state, RepoTabSession.AmProgress? progress)
    {
        string a = DisplayText.Sanitize(state.Labels.A, LabelLength);
        string b = state.Labels.B;
        return state.Operation switch
        {
            RepoState.Operation.Merge => $"Merging {DisplayText.Sanitize(b, LabelLength)} into {a}",
            RepoState.Operation.Rebase => $"Rebasing onto {a}: replaying {DisplayText.Sanitize(b, LabelLength)}",
            RepoState.Operation.CherryPick => $"Cherry-picking {DisplayText.Sanitize(b, LabelLength)} onto {a}",
            RepoState.Operation.Revert => $"Reverting {DisplayText.Sanitize(
                b.StartsWith("Revert ", StringComparison.Ordinal) ? b["Revert ".Length..] : b, LabelLength)} on {a}",
            RepoState.Operation.Am => $"Applying {AmLabel(b, progress)} onto {a}",
            _ => "",
        };
    }

    /// <summary>A patch's label as the title says it: "Patch 2/3: Fix it" → "patch 2/3: Fix it" (sanitized); a bare
    /// "Patch" (its counters not read) takes <paramref name="progress"/>'s counters.</summary>
    private static string AmLabel(string label, RepoTabSession.AmProgress? progress)
    {
        if (!label.StartsWith("Patch", StringComparison.Ordinal))
            return DisplayText.Sanitize(label, LabelLength);
        string rest = label["Patch".Length..];
        if (rest.Length == 0 && progress is { } at)
            rest = $" {at.Next}/{at.Last}";
        else if (rest.StartsWith(':') && progress is { } counted)
            rest = $" {counted.Next}/{counted.Last}" + rest;
        return DisplayText.Sanitize("patch" + rest, LabelLength);
    }

    /// <summary>Screen readers read the banner that just showed (its title's live region changed).</summary>
    private void Announce()
    {
        if (AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged)
            && FrameworkElementAutomationPeer.CreatePeerForElement(_title) is { } peer)
        {
            peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }

    /// <summary>Collapses the banner; the keyboard focus inside it goes to panel 2 first.</summary>
    private void Hide()
    {
        if (Visibility == Visibility.Collapsed)
            return;
        if (XamlRoot is { } root && Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) is DependencyObject focused
            && IsInside(focused))
        {
            _focusAway();
        }

        Visibility = Visibility.Collapsed;
    }

    private bool IsInside(DependencyObject element)
    {
        for (DependencyObject? at = element; at is not null; at = VisualTreeHelper.GetParent(at))
        {
            if (ReferenceEquals(at, this))
                return true;
        }

        return false;
    }

    /// <summary>Continue: no confirmation (RepoSession.continueOperation).</summary>
    private async Task ContinueAsync()
    {
        try
        {
            if (_session.OperationState is { IsOperationInProgress: true } state)
                await _session.ContinueOperationAsync(state.Operation);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Operation banner Continue (not run)", error);
        }
    }

    /// <summary>Abort, after the Mac's confirmation (RepoSession.abortOperation): "Abort the merge?".</summary>
    private async Task AbortAsync()
    {
        try
        {
            if (_session.OperationState is not { IsOperationInProgress: true } state
                || _session.RunningOperationStep is not null || XamlRoot is not { } root)
            {
                return;
            }

            RepoState.Operation operation = state.Operation;
            string button = RepoTabSession.StepTitle(RepoTabSession.OperationStep.Abort, operation);
            string noun = button["Abort ".Length..].ToLowerInvariant();
            if (await ConfirmDialog.AskAsync(root, $"Abort the {noun}?",
                    $"The branch and the working tree go back to how they were before the {noun}. The conflicts "
                    + "resolved so far are lost.",
                    button))
            {
                // The session checks again: the operation shown must still be the one in progress.
                await _session.AbortOperationAsync(operation);
            }
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Operation banner Abort (not run)", error);
        }
    }

    /// <summary>Skip in a rebase or a patch apply, after the Mac's confirmation (RepoSession.skipOperation at 888c259):
    /// "Skip this commit?", "Skip this patch?".</summary>
    private async Task SkipAsync()
    {
        try
        {
            if (_session.OperationState is not { Operation: RepoState.Operation.Rebase or RepoState.Operation.Am } state
                || _session.RunningOperationStep is not null || XamlRoot is not { } root)
            {
                return;
            }

            RepoState.Operation operation = state.Operation;
            bool am = operation == RepoState.Operation.Am;
            if (await ConfirmDialog.AskAsync(root, am ? "Skip this patch?" : "Skip this commit?",
                    am ? "The branch will not have its changes." : "The rebased branch will not have its changes.",
                    RepoTabSession.StepTitle(RepoTabSession.OperationStep.Skip, operation)))
            {
                // The session checks again: the operation shown must still be the one in progress.
                await _session.SkipOperationAsync(operation);
            }
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Operation banner Skip (not run)", error);
        }
    }

    /// <summary>The operation in Abort's tooltip (OperationBanner.noun at 52c12c9).</summary>
    private static string Noun(RepoState.Operation operation) => operation switch
    {
        RepoState.Operation.Merge => "merge",
        RepoState.Operation.Rebase => "rebase",
        RepoState.Operation.CherryPick => "cherry-pick",
        RepoState.Operation.Revert => "revert",
        RepoState.Operation.Am => "patch apply",
        _ => "operation",
    };

    private static string Glyph(RepoState.Operation operation) => operation switch
    {
        RepoState.Operation.Merge => MergeGlyph,
        RepoState.Operation.Rebase => RebaseGlyph,
        RepoState.Operation.CherryPick => CherryPickGlyph,
        RepoState.Operation.Revert => RevertGlyph,
        _ => AmGlyph,
    };

    private static Color WithAlpha(Color color, double alpha) =>
        Color.FromArgb((byte)Math.Round(alpha * 255), color.R, color.G, color.B);

    /// <summary>A banner button: its title, with a small spinner beside it while its step runs; Continue on the accent
    /// fill (the commit button's look).</summary>
    private sealed partial class StepButton : Button
    {
        private readonly ProgressRing _ring;

        public StepButton(string title, bool prominent)
        {
            _ring = new ProgressRing { Width = 12, Height = 12, IsActive = false, Visibility = Visibility.Collapsed };
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            content.Children.Add(_ring);
            content.Children.Add(new TextBlock { Text = title });
            Content = content;
            FontSize = 13;
            AutomationProperties.SetName(this, title);
            if (prominent)
            {
                Padding = new Thickness(12, 4, 12, 4);
                CornerRadius = new CornerRadius(12);
                Background = PaletteResources.Brush("BrandAccentBrush");
                Foreground = new SolidColorBrush(PaletteResources.Color("OnAccentColor"));
            }
        }

        /// <summary>Shows the spinner while <paramref name="running"/>, the enabled state and the tooltip.</summary>
        public void Show(bool running, bool enabled, string help)
        {
            _ring.IsActive = running;
            _ring.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
            IsEnabled = enabled;
            ToolTipService.SetToolTip(this, help);
        }
    }
}
