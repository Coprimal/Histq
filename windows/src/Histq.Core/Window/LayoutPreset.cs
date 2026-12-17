// Ported from AppState.swift at d4ecc67 (LayoutPreset: resolved, current, choose, reset) and RepoLayoutView.swift at
// d4ecc67 (RepoLayoutMetrics.minimumWindowSize). The DEBUG `-HistqLayout` override stays in the App, as the Mac's
// launch flags do; Core has none.
namespace Histq.Core;

/// <summary>How a repo tab lays out its panels (<see cref="PrefKey.LayoutPreset"/>). Classic: sidebar | graph | detail,
/// a file opens over the graph. Stacked: a file opens in a pane under the graph. Focus: sidebar and detail collapse,
/// panel 2 goes full width. Columns: a file opens in a 4th column next to the detail, the graph stays visible.</summary>
public enum LayoutPreset
{
    Classic,
    Stacked,
    Focus,
    Columns,
}

public static class LayoutPresets
{
    extension(LayoutPreset)
    {
        /// <summary>The preset for a stored <see cref="PrefKey.LayoutPreset"/> value; anything unknown (or null) reads
        /// as <see cref="LayoutPreset.Classic"/>.</summary>
        public static LayoutPreset Resolve(string? stored) => stored switch
        {
            "stacked" => LayoutPreset.Stacked,
            "focus" => LayoutPreset.Focus,
            "columns" => LayoutPreset.Columns,
            _ => LayoutPreset.Classic,
        };

        /// <summary>The preset stored in <paramref name="preferences"/> now.</summary>
        public static LayoutPreset Current(Preferences preferences) =>
            LayoutPreset.Resolve(preferences.Get<string>(PrefKey.LayoutPreset));

        /// <summary>Switches to <paramref name="preset"/> (View menu, palette, Settings › Appearance). Focus while in
        /// Focus (Ctrl+Alt+F again) returns to the preset used before it, which turning Focus on remembers in
        /// <see cref="PrefKey.PresetBeforeFocus"/>; a remembered Focus or unknown value returns to Classic.</summary>
        public static void Choose(Preferences preferences, LayoutPreset preset)
        {
            var stored = LayoutPreset.Current(preferences);
            var next = preset;
            if (preset == LayoutPreset.Focus && stored == LayoutPreset.Focus)
            {
                var before = LayoutPreset.Resolve(preferences.Get<string>(PrefKey.PresetBeforeFocus));
                next = before == LayoutPreset.Focus ? LayoutPreset.Classic : before;
            }
            else if (preset == LayoutPreset.Focus)
            {
                preferences.Set(PrefKey.PresetBeforeFocus, stored.RawValue);
            }

            preferences.Set(PrefKey.LayoutPreset, next.RawValue);
        }

        /// <summary>View › Reset Layout: the keys to return to their defaults (the panel widths, the file history's and
        /// Columns' too, the Stacked split, both side panels shown). The preset stays, and so does the one Focus returns
        /// to. <see cref="Preferences"/> has no remove: the App writes each key's <see cref="PrefKeys"/> default.</summary>
        public static IReadOnlyList<PrefKey> ResetKeys =>
        [
            PrefKey.PanelWidths, PrefKey.HistoryPanelWidth, PrefKey.StackedSplit, PrefKey.ColumnsWidths,
            PrefKey.ShowSidebar, PrefKey.ShowDetail,
        ];

        /// <summary>
        /// The window's minimum client size in epx: the three panels at their minimums with the panels' row chrome and
        /// the sheet's inset from the window's edges (928 wide), plus column 4 and its gap in Columns (1336), plus the
        /// vertical tabs and their inset when <paramref name="tabsOnLeft"/> (1086, Columns 1494). 520 tall: the header
        /// row and about 15 list rows; the same for Classic, Stacked and Focus (Stacked's panes fit in it, and Focus
        /// keeps the side panels' room so leaving it never grows the window).
        /// </summary>
        public static (double Width, double Height) MinimumWindowSize(bool tabsOnLeft, LayoutPreset preset)
        {
            var tabs = tabsOnLeft ? RepoLayoutMetrics.VerticalTabsWidth + RepoLayoutMetrics.Inset : 0;
            var diffColumn = preset == LayoutPreset.Columns ? RepoLayoutMetrics.Gap + RepoLayoutMetrics.DiffColumnMin : 0;
            var width = RepoLayoutMetrics.SidebarMin + RepoLayoutMetrics.GraphMin + RepoLayoutMetrics.DetailMin
                + RepoLayoutMetrics.Chrome + 2 * RepoLayoutMetrics.Inset + tabs + diffColumn;
            return (width, 520);
        }
    }

    extension(LayoutPreset preset)
    {
        /// <summary>The stored value: <c>classic</c>, <c>stacked</c>, <c>focus</c> or <c>columns</c>.</summary>
        public string RawValue => preset.ToString().ToLowerInvariant();
    }
}
