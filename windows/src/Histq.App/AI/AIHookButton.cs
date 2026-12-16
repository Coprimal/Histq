// An AI button of a card (the commit card's and the commit box's Explain; Generate and Improve come with phase 9):
// disabled, with a tooltip saying where to set one up, while the active provider is not set up; `Unavailable` disables
// it for a reason of its own (no changes to explain). A click only opens the tab's chat (or, later, the result card):
// nothing is sent before it. Draws nothing while Settings › AI › Show AI features is off. In a QA build, the hook a
// `-HistqAI <seam>` launch names is clicked once the button is shown and enabled, and its own reason is logged
// (`unavailable <seam>: <reason>`, once per reason) while it is off. Ported from AIResultSheet.swift at ee39bcc
// (AIHookButton, 508-566).
//
// Windows:
// - A Grid holding the Button: a disabled WinUI button shows no tooltip, so the holder carries the reason while it is
//   off (as GroupFlyout's rows), and the button dims itself (its sparkles are a path).
// - The host decides whether the button belongs on the card now (`Shown`, a commit shown and not a WIP row); it shows
//   only while that and "Show AI features" are on. It follows AISetup.Changed only while it is in the tree (Loaded to
//   Unloaded, and Release), so a card that is gone is not kept alive by the app-wide setup.
// - The QA seam is clicked on the next dispatcher turn, after the state change that enabled it, and only if the button
//   is still shown and enabled then (the Mac's `.task(id: reason)`).
using Histq.App.AI.Chat;
using Histq.App.Shell.Tabs;
using Histq.App.Theme;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.AI;

/// <summary>An AI button of a card. UI thread.</summary>
internal sealed partial class AIHookButton : Grid
{
    /// <summary>The glyph that draws the sparkles (Segoe Fluent has none): <see cref="AIChatBubble.Sparkles"/>.</summary>
    internal const string SparklesGlyph = "sparkles";

    private readonly AISetup _setup = AISetup.Shared;
    private readonly Button _button;
    private readonly Action _action;
    private string _help;
    private string? _unavailable;
    private bool _shown = true;
    private bool _attached;
    private bool _released;

    /// <param name="title">The button's text (its accessible name; in the tooltip of an icon-only one).</param>
    /// <param name="help">The tooltip while it is enabled.</param>
    /// <param name="seam">QA <c>-HistqAI &lt;seam&gt;</c>: the hook a QA launch clicks.</param>
    /// <param name="action">The click: opens the tab's chat or the result card; never blocks on I/O.</param>
    /// <param name="glyph">A Segoe Fluent glyph before the title, <see cref="SparklesGlyph"/> for the sparkles, or
    /// none.</param>
    /// <param name="unavailable">Why it is off for a reason of its own; null: it is not.</param>
    /// <param name="small">In a card header: a step smaller.</param>
    /// <param name="iconOnly">A narrow header's fallback: the glyph alone (the sparkles without one), the title in the
    /// tooltip.</param>
    internal AIHookButton(
        string title, string help, string seam, Action action, string? glyph = null, string? unavailable = null,
        bool small = false, bool iconOnly = false)
    {
        Title = title;
        Seam = seam;
        IconOnly = iconOnly;
        _help = help;
        _unavailable = unavailable;
        _action = action;
        Background = new SolidColorBrush(Colors.Transparent);
        VerticalAlignment = VerticalAlignment.Center;

        double size = small ? 12 : 13;
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        string? shownGlyph = iconOnly ? glyph ?? SparklesGlyph : glyph;
        if (shownGlyph is not null)
        {
            FrameworkElement icon = shownGlyph == SparklesGlyph
                ? AIChatBubble.Sparkles(size, new SolidColorBrush(Colors.White))
                : new FontIcon { Glyph = shownGlyph, FontSize = size };
            icon.VerticalAlignment = VerticalAlignment.Center;
            content.Children.Add(icon);
        }

        if (!iconOnly)
        {
            content.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = size,
                FontWeight = Microsoft.UI.Text.FontWeights.Medium,
                TextWrapping = TextWrapping.NoWrap,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        _button = new Button
        {
            Content = content,
            MinWidth = 0,
            MinHeight = 0,
            Height = small ? 22 : 24,
            Padding = iconOnly ? new Thickness(5, 0, 5, 0) : new Thickness(8, 0, 8, 0),
            CornerRadius = new CornerRadius(small ? 11 : 12),
            VerticalAlignment = VerticalAlignment.Center,
        };
        TabStrip.StyleButton(_button, new SolidColorBrush(Colors.Transparent),
            PaletteResources.Brush("HoverFillBrush"), PaletteResources.Brush("PressedFillBrush"));
        AutomationProperties.SetName(_button, title);
        _button.Click += (_, _) =>
        {
            if (Reason is null)
                _action();
        };
        Children.Add(_button);

        Loaded += (_, _) => Attach();
        Unloaded += (_, _) =>
        {
            // A move to another parent can load the element again before this: it stays attached then.
            if (!IsLoaded)
                Detach();
        };
        Update();
    }

    internal string Title { get; }

    /// <summary>QA <c>-HistqAI &lt;seam&gt;</c>.</summary>
    internal string Seam { get; }

    internal bool IconOnly { get; }

    /// <summary>The tooltip while it is enabled (a stash's card says "Explain this stash with AI").</summary>
    internal string Help
    {
        get => _help;
        set
        {
            if (string.Equals(_help, value, StringComparison.Ordinal))
                return;
            _help = value;
            Update();
        }
    }

    /// <summary>Why it is off for a reason of its own (never the set-up hint); null: it is not.</summary>
    internal string? Unavailable
    {
        get => _unavailable;
        set
        {
            if (string.Equals(_unavailable, value, StringComparison.Ordinal))
                return;
            _unavailable = value;
            Update();
        }
    }

    /// <summary>The host shows it now (a commit is shown); it draws only while this and "Show AI features" are
    /// on.</summary>
    internal bool Shown
    {
        get => _shown;
        set
        {
            if (_shown == value)
                return;
            _shown = value;
            Update();
        }
    }

    /// <summary>Why the button is off now: the set-up hint until the provider is ready, then its own reason; null when
    /// it is enabled.</summary>
    internal string? Reason => _setup.IsReady ? _unavailable : AISetup.SetUpHint;

    /// <summary>The card is gone: the button follows the setup no more.</summary>
    internal void Release()
    {
        _released = true;
        Detach();
    }

    private void Attach()
    {
        if (_attached || _released)
            return;
        _attached = true;
        _setup.Changed += OnSetupChanged;
        _setup.LoadKeysIfNeeded();
        Update();
    }

    private void Detach()
    {
        if (!_attached)
            return;
        _attached = false;
        _setup.Changed -= OnSetupChanged;
    }

    private void OnSetupChanged(object? sender, EventArgs e) => Update();

    private bool IsDrawn => _shown && _setup.ShowFeatures;

    private void Update()
    {
        bool drawn = IsDrawn;
        Visibility = drawn ? Visibility.Visible : Visibility.Collapsed;
        bool ready = _setup.IsReady;
        string? reason = ready ? _unavailable : AISetup.SetUpHint;
        _button.IsEnabled = reason is null;
        _button.Opacity = reason is null ? 1 : 0.45;
        string tip = IconOnly ? $"{Title}: {reason ?? _help}" : reason ?? _help;
        ToolTipService.SetToolTip(_button, tip);
        // A disabled button shows no tooltip: the holder carries the reason while it is off.
        ToolTipService.SetToolTip(this, reason is null ? null : tip);
        AutomationProperties.SetHelpText(_button, tip);
#if HISTQ_QA
        if (!drawn || !_attached || _released)
            return;
        if (reason is null)
        {
            if (AIStub.TakeSeam(Seam))
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (IsDrawn && _attached && !_released && Reason is null)
                        _action();
                });
            }
        }
        else if (ready)
        {
            // The button's own reason only (never the set-up hint): why a QA launch's hook did not click.
            AIStub.LogUnavailable(Seam, reason);
        }
#endif
    }
}
