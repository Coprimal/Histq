// Key feature test for the layout presets (LayoutPreset in App/Support/AppState.swift at d4ecc67, untested on the Mac):
// choosing Focus remembers the preset it leaves and choosing it again returns there; Reset Layout clears exactly the
// panel sizes and side panels' visibility, never the preset.
namespace Histq.Core.Tests;

public sealed class LayoutPresetTests
{
    [Fact]
    public void FocusRemembersThePresetItLeavesAndReturnsToIt()
    {
        var root = Fixtures.MakeTempDirectory("HistqLayoutPreset");
        try
        {
            var preferences = Preferences.Load(Path.Join(root, Preferences.FileName));
            LayoutPreset.Choose(preferences, LayoutPreset.Columns);
            LayoutPreset.Choose(preferences, LayoutPreset.Focus);
            Assert.Equal(LayoutPreset.Focus, LayoutPreset.Current(preferences));
            Assert.Equal("columns", preferences.Get<string>(PrefKey.PresetBeforeFocus));

            LayoutPreset.Choose(preferences, LayoutPreset.Focus);
            Assert.Equal(LayoutPreset.Columns, LayoutPreset.Current(preferences));

            // A remembered Focus (or unknown value) returns to Classic.
            preferences.Set(PrefKey.LayoutPreset, "focus");
            preferences.Set(PrefKey.PresetBeforeFocus, "focus");
            LayoutPreset.Choose(preferences, LayoutPreset.Focus);
            Assert.Equal(LayoutPreset.Classic, LayoutPreset.Current(preferences));
        }
        finally
        {
            Fixtures.RemoveTempDirectory(root);
        }
    }

    [Fact]
    public void ResetClearsExactlyTheSizesAndSidePanels() =>
        Assert.Equal(
            [
                PrefKey.PanelWidths, PrefKey.HistoryPanelWidth, PrefKey.StackedSplit, PrefKey.ColumnsWidths,
                PrefKey.ShowSidebar, PrefKey.ShowDetail,
            ],
            LayoutPreset.ResetKeys);

    /// <summary>Columns' widths: decoded or defaulted, round-tripped whole, and fitted so the graph keeps its minimum,
    /// every width finite and within its bounds, also for a hand-edited huge value (it once overflowed to
    /// Infinity/NaN, which crashed the layout on every launch).</summary>
    [Fact]
    public void ColumnsWidthsDecodeEncodeAndFitStayFiniteAndInBounds()
    {
        Assert.Equal(new ColumnsWidths(300, 400, 500), ColumnsWidths.Decode("300,400,500"));
        Assert.Equal(new ColumnsWidths(252, 360, 0), ColumnsWidths.Decode("252,abc"));
        Assert.Equal("301,400,500", new ColumnsWidths(300.5, 400.4, 500).Encoded);
        Assert.Equal(new ColumnsWidths(301, 400, 500), ColumnsWidths.Decode(new ColumnsWidths(300.5, 400.4, 500).Encoded));
        var huge = ColumnsWidths.Decode(ColumnsWidths.Decode("1e308,1e308,1e308").Encoded);
        Assert.True(double.IsFinite(huge.Sidebar) && double.IsFinite(huge.Detail) && double.IsFinite(huge.Diff));

        // stored value, available, expected (null: only the bounds and the graph's minimum are checked)
        (string Stored, double Available, ColumnsWidths? Expected)[] cases =
        [
            ("252,360,0", 2000, new ColumnsWidths(252, 360, 694)),
            ("420,640,800", 1800, null),
            ("252,360,500", 640, new ColumnsWidths(100, 160, 200)),
            ("252,360,1e200", 2000, null),
            ("1e308,1e308,1e308", 2000, null),
        ];
        foreach (var (stored, available, expected) in cases)
        {
            var fitted = ColumnsWidths.Decode(stored).Fitted(available);
            if (expected is { } exact)
            {
                Assert.Equal(exact, fitted);
                continue;
            }

            Assert.InRange(fitted.Sidebar, RepoLayoutMetrics.SidebarMin, RepoLayoutMetrics.SidebarMax);
            Assert.InRange(fitted.Detail, RepoLayoutMetrics.DetailMin, RepoLayoutMetrics.DetailMax);
            Assert.InRange(fitted.Diff, RepoLayoutMetrics.DiffColumnMin, available);
            Assert.Equal(available, fitted.Sidebar + fitted.Detail + fitted.Diff + RepoLayoutMetrics.GraphMin, 6);
        }
    }

    /// <summary>The window's minimum: the panels' minimums and chrome, plus column 4 in Columns and the vertical tabs;
    /// the same height for every preset.</summary>
    [Theory]
    [InlineData(LayoutPreset.Classic, false, 928)]
    [InlineData(LayoutPreset.Columns, false, 1336)]
    [InlineData(LayoutPreset.Classic, true, 1078)]
    [InlineData(LayoutPreset.Columns, true, 1486)]
    public void MinimumWindowSizeAddsColumnFourAndTheVerticalTabs(LayoutPreset preset, bool tabsOnLeft, double width) =>
        Assert.Equal((width, 520d), LayoutPreset.MinimumWindowSize(tabsOnLeft, preset));
}
