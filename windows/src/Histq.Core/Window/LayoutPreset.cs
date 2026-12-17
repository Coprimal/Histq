// Ported from AppState.swift at d4ecc67 (LayoutPreset: resolved, current, choose, reset) and RepoLayoutView.swift at
// d4ecc67 (RepoLayoutMetrics.minimumWindowSize, ColumnsWidths). The DEBUG `-HistqLayout` override stays in the App, as
// the Mac's launch flags do; Core has none.
using System.Globalization;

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
            var (next, remembered) = LayoutPreset.Chosen(
                LayoutPreset.Current(preferences),
                LayoutPreset.Resolve(preferences.Get<string>(PrefKey.PresetBeforeFocus)), preset);
            if (remembered is { } before)
            {
                preferences.Set(PrefKey.PresetBeforeFocus, before.RawValue);
            }

            preferences.Set(PrefKey.LayoutPreset, next.RawValue);
        }

        /// <summary>What <see cref="Choose"/> does, without the preferences (the App keeps both values in memory, so a
        /// click switches the layout before the write): choosing <paramref name="preset"/> while
        /// <paramref name="stored"/> shows, with <paramref name="before"/> the preset Focus returns to. The preset to
        /// show, and the one to remember as <see cref="PrefKey.PresetBeforeFocus"/> (null: it stays).</summary>
        public static (LayoutPreset Next, LayoutPreset? Remembered) Chosen(
            LayoutPreset stored, LayoutPreset before, LayoutPreset preset)
        {
            if (preset == LayoutPreset.Focus && stored == LayoutPreset.Focus)
            {
                return (before == LayoutPreset.Focus ? LayoutPreset.Classic : before, null);
            }

            return (preset, preset == LayoutPreset.Focus ? stored : null);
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
        /// vertical tabs when <paramref name="tabsOnLeft"/> (1078, Columns 1486). 520 tall: the header row and about 15
        /// list rows; the same for Classic, Stacked and Focus (Stacked's panes fit in it, and Focus keeps the side
        /// panels' room so leaving it never grows the window). Windows: the vertical tabs add their width alone (the
        /// sheet's left margin grows from its inset by the panel's 150, its selected row joined to the sheet), not the
        /// Mac's 150 and an inset (1086).
        /// </summary>
        public static (double Width, double Height) MinimumWindowSize(bool tabsOnLeft, LayoutPreset preset)
        {
            var tabs = tabsOnLeft ? RepoLayoutMetrics.VerticalTabsWidth : 0;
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

/// <summary>
/// Columns' widths, stored as "sidebar,detail,diff" in <see cref="PrefKey.ColumnsWidths"/>, apart from the other
/// presets' <see cref="PanelWidths"/> (ported from ColumnsWidths, App/Repo/RepoLayoutView.swift at d4ecc67). A diff of
/// 0 (the default) shares the width the side panels leave half and half with the graph.
/// </summary>
public readonly record struct ColumnsWidths(double Sidebar, double Detail, double Diff)
{
    /// <summary>Decodes the stored value as <see cref="PanelWidths.Decode"/> does, with three parts; else the side
    /// panels' defaults and a diff of 0.</summary>
    public static ColumnsWidths Decode(string? encoded)
    {
        var values = new List<double>(3);
        foreach (var part in (encoded ?? "").Split(','))
        {
            if (double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                && double.IsFinite(value))
            {
                values.Add(value);
            }
        }

        return values.Count == 3
            ? new ColumnsWidths(values[0], values[1], values[2])
            : new ColumnsWidths(RepoLayoutMetrics.Defaults.Sidebar, RepoLayoutMetrics.Defaults.Detail, 0);
    }

    /// <summary>"sidebar,detail,diff", each rounded to a whole number (halves away from zero).</summary>
    public string Encoded => string.Create(
        CultureInfo.InvariantCulture, $"{Rounded(Sidebar)},{Rounded(Detail)},{Rounded(Diff)}");

    /// <summary>
    /// As <see cref="PanelWidths.Fitted"/>, with column 4: <paramref name="available"/> is the width of the four
    /// columns, the graph keeps <see cref="RepoLayoutMetrics.GraphMin"/>, and the other three give up their width above
    /// their minimums in proportion to it (the diff at least <see cref="RepoLayoutMetrics.DiffColumnMin"/>, at most
    /// <paramref name="available"/>, so a hand-edited huge value stays finite). No finite, positive room: the
    /// minimums.
    /// </summary>
    public ColumnsWidths Fitted(double available)
    {
        var diffMin = RepoLayoutMetrics.DiffColumnMin;
        if (!(double.IsFinite(available) && available > 0))
        {
            return new ColumnsWidths(RepoLayoutMetrics.SidebarMin, RepoLayoutMetrics.DetailMin, diffMin);
        }

        var sidebar = Math.Clamp(Sidebar, RepoLayoutMetrics.SidebarMin, RepoLayoutMetrics.SidebarMax);
        var detail = Math.Clamp(Detail, RepoLayoutMetrics.DetailMin, RepoLayoutMetrics.DetailMax);
        var diff = Math.Clamp(
            Diff > 0 ? Diff : (available - sidebar - detail) / 2, diffMin, Math.Max(diffMin, available));
        var overflow = sidebar + detail + diff + RepoLayoutMetrics.GraphMin - available;
        if (!(overflow > 0))
        {
            return new ColumnsWidths(sidebar, detail, diff);
        }

        var sidebarSpare = sidebar - RepoLayoutMetrics.SidebarMin;
        var detailSpare = detail - RepoLayoutMetrics.DetailMin;
        var diffSpare = diff - diffMin;
        var spare = sidebarSpare + detailSpare + diffSpare;
        if (overflow <= spare)
        {
            return new ColumnsWidths(
                sidebar - overflow * sidebarSpare / spare, detail - overflow * detailSpare / spare,
                diff - overflow * diffSpare / spare);
        }

        var minimums = RepoLayoutMetrics.SidebarMin + RepoLayoutMetrics.DetailMin + diffMin
            + RepoLayoutMetrics.GraphMin;
        var scale = Math.Max(available, 0) / minimums;
        return new ColumnsWidths(
            RepoLayoutMetrics.SidebarMin * scale, RepoLayoutMetrics.DetailMin * scale, diffMin * scale);
    }

    /// <summary>The widths while the divider after the sidebar is dragged <paramref name="dx"/> epx (right is
    /// positive) from these widths, the graph keeping its minimum in <paramref name="available"/>.</summary>
    public ColumnsWidths DraggingSidebar(double dx, double available) => this with
    {
        Sidebar = Math.Clamp(
            Math.Min(Sidebar + dx, available - Detail - Diff - RepoLayoutMetrics.GraphMin),
            RepoLayoutMetrics.SidebarMin, RepoLayoutMetrics.SidebarMax),
    };

    /// <summary>As <see cref="DraggingSidebar"/>, for the divider before the detail: the detail grows as it moves
    /// left.</summary>
    public ColumnsWidths DraggingDetail(double dx, double available) => this with
    {
        Detail = Math.Clamp(
            Math.Min(Detail - dx, available - Sidebar - Diff - RepoLayoutMetrics.GraphMin),
            RepoLayoutMetrics.DetailMin, RepoLayoutMetrics.DetailMax),
    };

    /// <summary>As <see cref="DraggingSidebar"/>, for the divider before column 4: the diff grows as it moves left,
    /// with no maximum but the graph's minimum.</summary>
    public ColumnsWidths DraggingDiff(double dx, double available) => this with
    {
        Diff = Math.Max(
            Math.Min(Diff - dx, available - Sidebar - Detail - RepoLayoutMetrics.GraphMin),
            RepoLayoutMetrics.DiffColumnMin),
    };

    /// <summary>Clamped to a long's range first, so a huge stored value encodes as a number.</summary>
    private static long Rounded(double value) =>
        (long)Math.Round(Math.Clamp(value, long.MinValue, long.MaxValue), MidpointRounding.AwayFromZero);
}
