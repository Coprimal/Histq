// The onboarding's appearance step bodies, plugged into OnboardingCard through AppearanceStepBody: tab position, layout,
// commit avatars, row height, lane colors and the other worktrees' fading. Each says what it sets in a line and lists
// its options; a pick selects the option in the onboarding's draft (OnboardingModel.Appearance) in the click's frame,
// and the model writes the draft when the tour opens its demo or the onboarding finishes, so the window behind stays as
// it is while picking. Ported from OnboardingAppearanceStep in App/Onboarding/OnboardingAppearanceSteps.swift at
// dc864cb.
//
// Windows:
// - The options are Settings › Appearance's (AppearancePane's lists and titles, in its order); the fading, a switch
//   there, takes the Mac's two choices, Don't fade and Fade.
// - The Mac's option tiles are a RadioButtons group (the app's radio choices, as in the Reset dialog): one selection,
//   UIA names and selection for free. The group keeps the arrow keys, also at its first and last option, so Left /
//   Right never leave it for the card's Back / Next.
// - Not ported: the Mac's large preview of the picks (MiniWindowPreview, GraphPreview); Windows has no sketch or sample
//   graph to draw, so the fading's hint leaves out the sentence about the sample's branches.
using Histq.App.Settings;
using Histq.App.Shell.Tabs;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using VirtualKey = Windows.System.VirtualKey;

namespace Histq.App.Onboarding;

internal sealed partial class OnboardingCard
{
    private static readonly IReadOnlyList<(string Value, string Title)> FadeOptions =
        [("false", "Don't fade"), ("true", "Fade")];

    /// <summary>The appearance steps' bodies; null for the others.</summary>
    partial void AppearanceStepBody(OnboardingModel.Step step, ref UIElement? body)
    {
        body = step switch
        {
            OnboardingModel.Step.TabPosition => AppearanceBody(step,
                "Where the tabs show: a strip in the title bar, or a column beside the panels.",
                AppearancePane.TabPositionOptions,
                picks => picks.TabPosition == TabPosition.Left ? "left" : "top",
                (picks, value) => picks with { TabPosition = value == "left" ? TabPosition.Left : TabPosition.Top }),
            OnboardingModel.Step.Layout => AppearanceBody(step,
                "How a repository's panels sit, and where a file you open shows.",
                AppearancePane.Layouts,
                picks => picks.Layout.RawValue,
                (picks, value) => picks with { Layout = LayoutPreset.Resolve(value) }),
            OnboardingModel.Step.Avatars => AppearanceBody(step,
                "What each commit's node in the graph shows for its author.",
                [.. AvatarModes.Offered.Select(mode => (AvatarModes.Name(mode), AppearancePane.AvatarTitle(mode)))],
                picks => picks.AvatarMode,
                (picks, value) => picks with { AvatarMode = value }),
            OnboardingModel.Step.RowHeight => AppearanceBody(step,
                "How tall each row of the commit list is. Compact fits more commits on screen.",
                AppearancePane.RowDensities,
                picks => picks.RowDensity,
                (picks, value) => picks with { RowDensity = value }),
            OnboardingModel.Step.LaneColors => AppearanceBody(step,
                "How the graph colors its lines: one color per branch, or a rainbow column by column.",
                AppearancePane.LaneColorOptions,
                picks => picks.LaneColors,
                (picks, value) => picks with { LaneColors = value }),
            OnboardingModel.Step.FadeWorktrees => AppearanceBody(step,
                "Branches checked out in another worktree can fade, so this tab's own history stands out.",
                FadeOptions,
                picks => picks.FadesWorktrees ? "true" : "false",
                (picks, value) => picks with { FadesWorktrees = value == "true" },
                hint: "Selecting a commit of another worktree's branch lights that worktree up again."),
            _ => null,
        };
    }

    /// <summary>
    /// One appearance step: <paramref name="explanation"/>, then <paramref name="options"/> as a radio group named by
    /// the step's title showing <paramref name="current"/>'s value of the draft, then <paramref name="hint"/> if any.
    /// Only a user's pick writes the draft (<paramref name="pick"/> on the live record); showing a value, or one the
    /// options lack (nothing selected), never does, so <see cref="OnboardingModel.HasUnappliedAppearance"/> stays
    /// false until a pick.
    /// </summary>
    private UIElement AppearanceBody(
        OnboardingModel.Step step, string explanation, IReadOnlyList<(string Value, string Title)> options,
        Func<OnboardingAppearance, string> current, Func<OnboardingAppearance, string, OnboardingAppearance> pick,
        string? hint = null)
    {
        var panel = new StackPanel { Spacing = 12, Padding = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = explanation, TextWrapping = TextWrapping.Wrap });

        var choices = new RadioButtons
        {
            // Two per row for the four layouts (the Mac's grid), the others in one row.
            MaxColumns = step == OnboardingModel.Step.Layout ? 2 : options.Count,
        };
        foreach ((_, string title) in options)
            choices.Items.Add(title);
        AutomationProperties.SetName(choices, OnboardingModel.TitleOf(step));

        bool syncing = false;
        void Sync()
        {
            string value = current(_model.Appearance);
            int index = -1;
            for (int position = 0; position < options.Count; position++)
            {
                if (string.Equals(options[position].Value, value, StringComparison.Ordinal))
                    index = position;
            }

            if (choices.SelectedIndex == index)
                return;
            syncing = true;
            try
            {
                choices.SelectedIndex = index;
            }
            finally
            {
                syncing = false;
            }
        }

        Sync();
        choices.SelectionChanged += (_, _) =>
        {
            int index = choices.SelectedIndex;
            if (syncing || index < 0 || index >= options.Count)
                return;
            _model.Appearance = pick(_model.Appearance, options[index].Value);
        };
        // The arrows stay in the group, also at its ends (the card would take them for Back / Next).
        choices.KeyDown += (_, e) =>
        {
            if (e.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down)
                e.Handled = true;
        };
        panel.Children.Add(choices);

        if (hint is not null)
            panel.Children.Add(SettingsRows.Caption(hint));

        _refreshBody = Sync;
        return panel;
    }
}
