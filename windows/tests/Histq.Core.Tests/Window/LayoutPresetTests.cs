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
}
