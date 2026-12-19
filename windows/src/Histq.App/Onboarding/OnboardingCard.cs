// The onboarding's card over the window: a scrim over the whole window and a card sized to its step (progress dots and
// the step's title, the step's body, which scrolls when the window is short, and a footer: Skip onboarding, Skip this
// step, Back, Next). Enter = Next, Left / Right = Back / Next and Esc = Skip this step, when no text box has the focus
// (Enter = Start using on the last step). Welcome, the tour's demo state and finish have their bodies here; the other
// steps plug theirs in through the partial methods SetupStepBody (OnboardingSetupSteps.cs) and AppearanceStepBody
// (OnboardingAppearanceSteps.cs). Ported from App/Onboarding/OnboardingCard.swift at dc864cb.
//
// Windows:
// - A child of MainWindow's RootGrid spanning its three rows (MainWindow.ShowOnboardingCard), not a Popup: its scrim
//   takes every pointer event over the title bar's tab strip, the vertical tabs, the sheet and the footer (the Mac's
//   card disables what is behind it, WindowModel.isShowingModal). The title bar's Passthrough rects are cleared while
//   it shows (TitleBar.BlocksInput), so only the caption buttons (and the bar's drag) stay live. Toasts show under it,
//   as on the Mac; dialogs (the Skip onboarding confirmation) show above it.
// - The keyboard stays in the card: Tab cycles inside it, and focus moving to the window's content (a demo tab that
//   opens under it) is refused. The step's primary button (Start, Next, Start using) takes the focus on each step,
//   unless the step's body put it in a text box.
// - No app icon on the welcome step (the icon is only the exe's resource); the line says Windows where the Mac's says
//   macOS (as About Histq). The tour step's status says the demo is open once made: the spotlight (phase 7) starts there.
using Histq.App.Hosting;
using Histq.App.Shell;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using VirtualKey = Windows.System.VirtualKey;

namespace Histq.App.Onboarding;

/// <summary>
/// The onboarding's card over one window (the Mac's <c>OnboardingCard</c>): made by MainWindow when
/// <see cref="MainWindow.Onboarding"/> is set, and <see cref="Detach"/>ed and removed when it is cleared. Shows
/// <see cref="OnboardingModel.Current"/> and follows <see cref="OnboardingModel.Changed"/>. UI thread.
/// </summary>
internal sealed partial class OnboardingCard : Grid
{
    private const double CardWidth = 640;

    /// <summary>The body's height at least, so a short step keeps the card's shape.</summary>
    private const double BodyMinHeight = 240;

    /// <summary>The card's distance from the window's edges at least.</summary>
    private const double EdgeMargin = 24;

    private const string WarningGlyph = "";
    private const string SettingsGlyph = "";
    private const string KeyboardGlyph = "";

    private readonly MainWindow _window;
    private readonly OnboardingModel _model;
    private readonly UIElement _root;
    private readonly StackPanel _dots;
    private readonly TextBlock _title;
    private readonly Border _bodyFrame;
    private readonly ScrollViewer _bodyScroll;
    private readonly Button _skipAll;
    private readonly Button _skipStep;
    private readonly Button _back;
    private readonly Button _next;

    /// <summary>The step whose body shows; null before the first.</summary>
    private OnboardingModel.Step? _shownStep;

    /// <summary>The shown body's primary button (Start, Start using); null for the footer's Next.</summary>
    private Button? _bodyPrimary;

    /// <summary>The shown body's own update on <see cref="OnboardingModel.Changed"/> (the welcome's Skip, the tour's
    /// demo state, the finish's spinner); null when it has none.</summary>
    private Action? _refreshBody;

    private bool _detached;

    /// <param name="window">The window the card covers; its content root is where focus may not go meanwhile.</param>
    /// <param name="model">The window's onboarding.</param>
    internal OnboardingCard(MainWindow window, OnboardingModel model)
    {
        _window = window;
        _model = model;
        _root = (UIElement)window.Content;
        Background = new SolidColorBrush(PaletteResources.Color("ScrimColor"));
        TabFocusNavigation = KeyboardNavigationMode.Cycle;
        Grid.SetRowSpan(this, 3);

        var card = new Border
        {
            // Stretched up to its width, so it stays centered and narrows with a narrow window.
            MaxWidth = CardWidth,
            Margin = new Thickness(EdgeMargin),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            BorderBrush = PaletteResources.Brush("RaisedRimBrush"),
            Background = new SolidColorBrush(PaletteResources.Color("SheetCardOpaqueColor")),
        };
        AutomationProperties.SetName(card, "Onboarding");
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        card.Child = layout;
        Children.Add(card);

        // Header: the progress dots (read as "Step 2 of 11") and the step's title.
        var header = new StackPanel { Spacing = 10, Padding = new Thickness(28, 22, 28, 14) };
        _dots = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        header.Children.Add(_dots);
        _title = new TextBlock { FontSize = 20, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetHeadingLevel(_title, AutomationHeadingLevel.Level1);
        header.Children.Add(_title);
        layout.Children.Add(header);

        // Body: the step's view in a scroller, so a body taller than the window scrolls inside the card and the header
        // and the buttons stay in view.
        _bodyScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        _bodyFrame = new Border { Margin = new Thickness(16, 0, 16, 0), Child = _bodyScroll };
        Grid.SetRow(_bodyFrame, 1);
        layout.Children.Add(_bodyFrame);

        // Footer: the skips on the left, Back and Next on the right; welcome and finish carry their buttons in the body.
        var footer = new Grid { ColumnSpacing = 8, Padding = new Thickness(16, 14, 16, 16), MinHeight = 60 };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _skipAll = FooterButton(footer, "Skip onboarding", 0, () => _model.RequestSkipAll());
        _skipStep = FooterButton(footer, "Skip this step", 1, () => _model.SkipStep());
        _back = FooterButton(footer, "Back", 3, () => _model.Back());
        _next = FooterButton(footer, "Next", 4, () => _model.Next(), prominent: true);
        Grid.SetRow(footer, 2);
        layout.Children.Add(footer);

        // Nothing behind the card reacts to the pointer: the scrim takes the events and they stop here.
        PointerPressed += Swallow;
        PointerReleased += Swallow;
        PointerWheelChanged += Swallow;
        RightTapped += (_, e) => e.Handled = true;
        DoubleTapped += (_, e) => e.Handled = true;
        ContextRequested += (_, e) => e.Handled = true;

        KeyDown += OnKeyDown;
        _root.GettingFocus += OnRootGettingFocus;
        _model.Changed += Show;
        Loaded += (_, _) => TakeFocus();
        Show();
    }

    /// <summary>Stops following the model and lets the keyboard go to the window again; MainWindow removes the card
    /// next.</summary>
    internal void Detach()
    {
        if (_detached)
            return;
        _detached = true;
        _model.Changed -= Show;
        _root.GettingFocus -= OnRootGettingFocus;
    }

    // Step bodies of the other files (partial class parts with access to _window and _model): each sets body for the
    // steps it draws and leaves it null for the others; a step with none shows an empty body.

    /// <summary>The git, profile, GitHub, clone and AI steps' bodies (OnboardingSetupSteps.cs).</summary>
    partial void SetupStepBody(OnboardingModel.Step step, ref UIElement? body);

    /// <summary>The appearance steps' bodies (OnboardingAppearanceSteps.cs).</summary>
    partial void AppearanceStepBody(OnboardingModel.Step step, ref UIElement? body);

    // Showing the model.

    private void Show()
    {
        if (_detached)
            return;
        OnboardingModel.Step step = _model.Current;
        bool newStep = _shownStep != step;
        if (newStep)
            ShowBody(step);
        ShowHeader(step);
        ShowFooter(step);
        _refreshBody?.Invoke();
        if (newStep)
            DispatcherQueue.TryEnqueue(TakeFocus);
    }

    private void ShowHeader(OnboardingModel.Step step)
    {
        IReadOnlyList<OnboardingModel.Step> steps = _model.Steps;
        int index = _model.Index;
        _dots.Children.Clear();
        for (int position = 0; position < steps.Count; position++)
        {
            bool current = steps[position] == step;
            _dots.Children.Add(new Border
            {
                Width = current ? 18 : 6,
                Height = 6,
                CornerRadius = new CornerRadius(3),
                Background = current
                    ? PaletteResources.Brush("BrandAccentBrush")
                    : position < index
                        ? PaletteResources.Brush("GraphSecondaryTextBrush")
                        : new SolidColorBrush(PaletteResources.Color("SwitchOffFillColor")),
            });
        }

        AutomationProperties.SetName(_dots, $"Step {index + 1} of {steps.Count}");
        _title.Text = OnboardingModel.TitleOf(step);
    }

    private void ShowFooter(OnboardingModel.Step step)
    {
        bool own = step is OnboardingModel.Step.Welcome or OnboardingModel.Step.Finish;
        _skipAll.Visibility = own ? Visibility.Collapsed : Visibility.Visible;
        _skipAll.IsEnabled = !_model.TourStarting;
        _skipStep.Visibility = own ? Visibility.Collapsed : Visibility.Visible;
        _back.Visibility = _model.CanGoBack && step != OnboardingModel.Step.Finish ? Visibility.Visible : Visibility.Collapsed;
        _next.Visibility = own ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>A new body for <paramref name="step"/>, shown in this call: welcome and finish bare on the card, the
    /// others in a rounded card of their own.</summary>
    private void ShowBody(OnboardingModel.Step step)
    {
        _shownStep = step;
        _bodyPrimary = null;
        _refreshBody = null;
        UIElement? body = step switch
        {
            OnboardingModel.Step.Welcome => WelcomeBody(),
            OnboardingModel.Step.Tour => TourBody(),
            OnboardingModel.Step.Finish => FinishBody(),
            _ => null,
        };
        if (body is null)
            SetupStepBody(step, ref body);
        if (body is null)
            AppearanceStepBody(step, ref body);

        bool framed = step is not (OnboardingModel.Step.Welcome or OnboardingModel.Step.Finish);
        _bodyFrame.Background = framed ? PaletteResources.Brush("SheetCardBrush") : null;
        _bodyFrame.BorderBrush = framed ? PaletteResources.Brush("SheetCardBorderBrush") : null;
        _bodyFrame.BorderThickness = framed ? new Thickness(1) : default;
        _bodyFrame.CornerRadius = framed ? (CornerRadius)Application.Current.Resources["CardCornerRadius"] : default;
        _bodyScroll.Content = new Grid { MinHeight = BodyMinHeight, Children = { body ?? new Grid() } };
        _bodyScroll.ChangeView(null, 0, null, disableAnimation: true);
    }

    // Bodies.

    private UIElement WelcomeBody()
    {
        var panel = new StackPanel
        {
            Spacing = 14,
            Padding = new Thickness(16),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        panel.Children.Add(new TextBlock
        {
            Text = "A native Windows git client that drives the git you already have.",
            FontSize = 17,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock
        {
            Text = "Set it up and take a short tour. Takes about 3 minutes.",
            Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        });
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0),
        };
        Button skip = BodyButton(buttons, "Skip onboarding", () => _model.RequestSkipAll());
        _bodyPrimary = BodyButton(buttons, "Start", () => _model.Next(), prominent: true);
        panel.Children.Add(buttons);
        _refreshBody = () => skip.IsEnabled = !_model.TourStarting;
        return panel;
    }

    /// <summary>The tour's intro: why it can't run, a spinner while git makes the demo and the demo tab opens (faded in
    /// after SpinnerDelay; the body keeps its shape; "Opening the demo…" for the opening), the demo open, or git's error
    /// (Next then goes on).</summary>
    private UIElement TourBody()
    {
        var panel = new StackPanel { Spacing = 12, Padding = new Thickness(16) };
        FrameworkElement note = Warning(out TextBlock noteText);
        panel.Children.Add(note);
        var intro = new TextBlock
        {
            Text = "We made a small demo repository to show you around: the tour points at each part of the window in "
                   + "turn. Nothing in it touches your own repositories.",
            TextWrapping = TextWrapping.Wrap,
        };
        panel.Children.Add(intro);
        var status = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        ProgressRing spinner = PrUi.Spinner();
        spinner.Width = 16;
        spinner.Height = 16;
        spinner.VerticalAlignment = VerticalAlignment.Center;
        status.Children.Add(spinner);
        var statusText = new TextBlock
        {
            Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        status.Children.Add(statusText);
        panel.Children.Add(status);
        // git's own words (sanitized by the model), as plain selectable text.
        var failure = new TextBlock
        {
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 12,
            Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
            IsTextSelectionEnabled = true,
            TextWrapping = TextWrapping.Wrap,
        };
        panel.Children.Add(failure);

        _refreshBody = () =>
        {
            string? tourNote = _model.TourNote;
            bool failed = tourNote is null && _model.Demo == OnboardingModel.DemoStatus.Failed;
            bool creating = tourNote is null && _model.Demo == OnboardingModel.DemoStatus.Creating;
            bool ready = tourNote is null && _model.Demo == OnboardingModel.DemoStatus.Ready;
            noteText.Text = tourNote
                ?? "The demo repository could not be made, so the tour can't run. Next goes on.";
            note.Visibility = tourNote is not null || failed ? Visibility.Visible : Visibility.Collapsed;
            intro.Visibility = tourNote is null && !failed ? Visibility.Visible : Visibility.Collapsed;
            bool opening = ready && _model.TourStarting;
            statusText.Text = opening ? "Opening the demo…"
                : ready ? "The demo is open in its own tab."
                : "Making the demo repository…";
            status.Visibility = creating || ready ? Visibility.Visible : Visibility.Collapsed;
            PrUi.SetSpinner(spinner, creating || opening);
            failure.Text = failed ? _model.DemoFailure ?? "" : "";
            failure.Visibility = failed && failure.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        };
        return panel;
    }

    /// <summary>The two notes, then Back, Open Settings and Start using; a spinner (after SpinnerDelay) while the picks
    /// are written and the window lays them out.</summary>
    private UIElement FinishBody()
    {
        ShortcutStore shortcuts = _window.Manager.Shortcuts;
        var panel = new StackPanel
        {
            Spacing = 16,
            Padding = new Thickness(16),
            VerticalAlignment = VerticalAlignment.Center,
        };
        panel.Children.Add(Note(SettingsGlyph,
            shortcuts.Help("You can change all of this later in Settings", ShortcutCommand.Settings) + "."));
        string palette = shortcuts.Display(ShortcutCommand.CommandPalette) is { } key
            ? $"Press {key} for the command palette"
            : "Open the command palette from the command bar's search button";
        panel.Children.Add(Note(KeyboardGlyph,
            palette + ": switch layout, row height, lane colors, avatars and more in a few keys."));

        var buttons = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 4, 0, 0) };
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Button back = FooterButton(buttons, "Back", 0, () => _model.Back());
        ProgressRing spinner = PrUi.Spinner();
        spinner.Width = 16;
        spinner.Height = 16;
        spinner.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(spinner, "Finishing");
        Grid.SetColumn(spinner, 2);
        buttons.Children.Add(spinner);
        Button settings = FooterButton(buttons, "Open Settings", 3, () => _window.Manager.OpenSettings());
        _bodyPrimary = FooterButton(buttons, "Start using", 4, () => _model.StartUsing(), prominent: true);
        Button start = _bodyPrimary;
        panel.Children.Add(buttons);
        _refreshBody = () =>
        {
            bool finishing = _model.IsFinishing;
            back.IsEnabled = !finishing;
            settings.IsEnabled = !finishing;
            start.IsEnabled = !finishing;
            PrUi.SetSpinner(spinner, finishing);
        };
        return panel;
    }

    private static FrameworkElement Note(string glyph, string text)
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var icon = new FontIcon
        {
            Glyph = glyph,
            FontSize = 15,
            Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
        };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        row.Children.Add(icon);
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(label, 1);
        row.Children.Add(label);
        return row;
    }

    /// <summary>A warning line: the triangle in the conflict tone and <paramref name="text"/>.</summary>
    private static FrameworkElement Warning(out TextBlock text)
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var icon = new FontIcon
        {
            Glyph = WarningGlyph,
            FontSize = 15,
            Foreground = new SolidColorBrush(PaletteResources.Color("ConflictToneColor")),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
        };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        row.Children.Add(icon);
        text = new TextBlock { TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        return row;
    }

    /// <summary>A capsule button in <paramref name="grid"/>'s column <paramref name="column"/>, named for UI
    /// Automation by its title.</summary>
    private static Button FooterButton(Grid grid, string title, int column, Action click, bool prominent = false)
    {
        Button button = PrUi.TextButton(title, prominent);
        button.VerticalAlignment = VerticalAlignment.Center;
        button.Click += (_, _) => click();
        Grid.SetColumn(button, column);
        grid.Children.Add(button);
        return button;
    }

    private static Button BodyButton(Panel panel, string title, Action click, bool prominent = false)
    {
        Button button = PrUi.TextButton(title, prominent);
        button.Click += (_, _) => click();
        panel.Children.Add(button);
        return button;
    }

    // Keys and focus.

    /// <summary>
    /// Enter = Next (Start using on the last step), Left / Right = Back / Next, Esc = Skip this step (nothing on the last
    /// step); nothing while the picks are written, nor while a text box has the focus (its own Enter, arrows and Esc), and
    /// Right does nothing on the last step. A focused button takes Enter itself (it clicks), and a control that uses the
    /// arrows (a radio group, a list) keeps them: only what they leave reaches here. Repeats are ignored.
    /// </summary>
    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_detached || _model.IsEnded || _model.IsFinishing || e.KeyStatus.WasKeyDown || TextHasFocus())
            return;
        bool last = _model.Current == OnboardingModel.Step.Finish;
        switch (e.Key)
        {
            case VirtualKey.Enter:
                if (last)
                    _model.StartUsing();
                else
                    _model.Next();
                break;
            case VirtualKey.Left:
                _model.Back();
                break;
            case VirtualKey.Right when !last:
                _model.Next();
                break;
            case VirtualKey.Escape when !last:
                _model.SkipStep();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private bool TextHasFocus() =>
        XamlRoot is { } root
        && FocusManager.GetFocusedElement(root) is TextBox or PasswordBox or RichEditBox or AutoSuggestBox;

    /// <summary>The step's primary button takes the keyboard, unless the step's body put it in a text box of the card
    /// (a profile name, a key, a URL).</summary>
    private void TakeFocus()
    {
        if (_detached || XamlRoot is not { } root)
            return;
        if (FocusManager.GetFocusedElement(root) is DependencyObject focused && IsUnderCard(focused) == true
            && TextHasFocus())
            return;
        Button? primary = _bodyPrimary ?? (_next.Visibility == Visibility.Visible ? _next : null);
        if (primary is not null && primary.Focus(FocusState.Programmatic))
            return;
        (FocusManager.FindFirstFocusableElement(this) as Control)?.Focus(FocusState.Programmatic);
    }

    /// <summary>Focus may not go to the window's content under the card (a demo tab that opens, a click's leftover):
    /// only to the card, or to a popup (a dialog, a list's dropdown), which is not under the window's root.</summary>
    private void OnRootGettingFocus(UIElement sender, GettingFocusEventArgs args)
    {
        if (!_detached && args.NewFocusedElement is DependencyObject target && IsUnderCard(target) == false)
            args.TryCancel();
    }

    /// <summary>Whether <paramref name="element"/> is in this card's tree (true) or elsewhere under the window's
    /// root (false); null for an element in a popup (a dialog, a list's dropdown), whose tree ends outside the root.
    /// </summary>
    private bool? IsUnderCard(DependencyObject element)
    {
        for (DependencyObject? node = element; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, this))
                return true;
            if (ReferenceEquals(node, _root))
                return false;
        }

        return null;
    }

    private static void Swallow(object sender, PointerRoutedEventArgs e) => e.Handled = true;
}
