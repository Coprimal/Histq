// Key feature test for Settings' search (SettingsSearchItem in App/Settings/SettingsSearch.swift at d4ecc67, untested
// on the Mac): the query is one term matched ignoring case and diacritics, and the sidebar lists only the panes with a
// match, in their order. Plus the PrefKey coverage contract (M11 task 7.2): every preference has a Settings row or is
// listed in SettingsSearch.NotRows with a reason.
namespace Histq.Core.Tests;

public sealed class SettingsSearchTests
{
    [Fact]
    public void OneTermMatchesIgnoringCaseAndDiacritics()
    {
        Assert.Equal(["Prune on fetch"], SettingsSearch.Matching("  PRÜNE ", SettingsSearch.All).Select(item => item.Title));
        // One term: the words are not matched apart.
        Assert.Empty(SettingsSearch.Matching("prune bold", SettingsSearch.All));
        Assert.Empty(SettingsSearch.Matching("   ", SettingsSearch.All));
    }

    [Fact]
    public void SectionsWithHitsAreThePanesWithAMatchInOrder()
    {
        Assert.Equal(["terminal"], SettingsSearch.SectionsWithHits("scrollback", SettingsSearch.All));
        Assert.Equal(["integrations", "ai"], SettingsSearch.SectionsWithHits("token", SettingsSearch.All));
    }

    [Fact]
    public void EveryPrefKeyIsARowOrListedOnceWithAReason()
    {
        HashSet<PrefKey> rows = [.. SettingsSearch.All.Select(item => item.Key).OfType<PrefKey>()];
        PrefKey[] listed = [.. SettingsSearch.NotRows.Select(entry => entry.Key)];

        Assert.DoesNotContain(Enum.GetValues<PrefKey>(), key => !rows.Contains(key) && !listed.Contains(key));
        Assert.DoesNotContain(listed, rows.Contains);
        Assert.Equal(listed.Length, listed.Distinct().Count());
        Assert.All(SettingsSearch.NotRows, entry => Assert.False(string.IsNullOrWhiteSpace(entry.Reason)));
    }
}
