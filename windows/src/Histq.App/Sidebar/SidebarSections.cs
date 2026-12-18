// The sidebar's sections as the user orders and hides them (ported from App/Sidebar/SidebarSections.swift at 6fa6d40,
// the PRs tab and its lists at 76522de;
// PrefKey.SidebarSectionOrder, PrefKey.HiddenSidebarSections): the Branches tab's cards (Submodules only in a repo that
// has some), the Tags card and the PRs tab's lists. A section moves only inside its tab; a tab with nothing left to
// show goes away, except Branches, which then says all its sections are hidden. Also the cards' filter (FileSearch.matches
// in App/Detail/FileListView.swift).
using System.Globalization;
using System.Text;
using Histq.Core;

namespace Histq.App.Sidebar;

/// <summary>A sidebar tab: Branches, Tags, and Pull requests &amp; Issues (the code host's lists, M8).</summary>
internal enum SidebarTab
{
    Branches,
    Tags,
    Prs,
}

/// <summary>A sidebar section, by its id in the prefs (<see cref="SidebarSectionIds.Name"/>), in the default order.</summary>
internal enum SidebarSectionId
{
    Local,
    Remote,
    Worktrees,
    Submodules,
    Tags,
    Mine,
    ReviewRequested,
    AllOpen,
    Assigned,
}

internal static class SidebarSectionIds
{
    /// <summary>Every id, in the default order.</summary>
    public static IReadOnlyList<SidebarSectionId> All { get; } = Enum.GetValues<SidebarSectionId>();

    /// <summary>The id in the prefs, as on the Mac: <c>local</c>, <c>reviewRequested</c>.</summary>
    public static string Name(this SidebarSectionId id)
    {
        string name = id.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    public static SidebarTab Tab(this SidebarSectionId id) => id switch
    {
        SidebarSectionId.Local or SidebarSectionId.Remote or SidebarSectionId.Worktrees
            or SidebarSectionId.Submodules => SidebarTab.Branches,
        SidebarSectionId.Tags => SidebarTab.Tags,
        _ => SidebarTab.Prs,
    };

    /// <summary>The id named <paramref name="name"/> (spaces around it ignored); null for an unknown one.</summary>
    public static SidebarSectionId? Parse(string name)
    {
        string trimmed = name.Trim();
        foreach (SidebarSectionId id in All)
        {
            if (string.Equals(id.Name(), trimmed, StringComparison.Ordinal))
                return id;
        }

        return null;
    }
}

/// <summary>The visible sidebar sections in their order, parsed from the two prefs.</summary>
internal sealed class SidebarSections
{
    /// <summary>
    /// Unknown and repeated ids are dropped. An id missing from <paramref name="order"/> goes back after the nearest
    /// section that precedes it by default and is listed, else to the front.
    /// </summary>
    public SidebarSections(string order, string hidden)
    {
        var ids = new List<SidebarSectionId>();
        foreach (SidebarSectionId id in ParseList(order))
        {
            if (!ids.Contains(id))
                ids.Add(id);
        }

        IReadOnlyList<SidebarSectionId> defaults = SidebarSectionIds.All;
        for (int index = 0; index < defaults.Count; index++)
        {
            SidebarSectionId id = defaults[index];
            if (ids.Contains(id))
                continue;
            int before = -1;
            for (int earlier = index - 1; earlier >= 0 && before < 0; earlier--)
                before = ids.IndexOf(defaults[earlier]);
            ids.Insert(before + 1, id);
        }

        var hiddenIds = ParseList(hidden).ToHashSet();
        Ordered = ids;
        Hidden = hiddenIds;
        Visible = ids.Where(id => !hiddenIds.Contains(id)).ToList();
    }

    public IReadOnlyList<SidebarSectionId> Visible { get; }

    /// <summary>Every section, hidden ones too, in the user's order (the Mac's <c>SidebarSections(order:, hidden: "")</c>).</summary>
    public IReadOnlyList<SidebarSectionId> Ordered { get; }

    /// <summary>The hidden sections.</summary>
    public IReadOnlySet<SidebarSectionId> Hidden { get; }

    /// <summary>The order preference after <paramref name="id"/> swaps with its neighbor in its tab (up or down); null
    /// when it has none there (AppearanceSettings.move).</summary>
    public string? MovedOrder(SidebarSectionId id, bool up)
    {
        var order = Ordered.ToList();
        List<SidebarSectionId> tabIds = [.. order.Where(other => other.Tab() == id.Tab())];
        int index = tabIds.IndexOf(id);
        int neighbor = index + (up ? -1 : 1);
        if (index < 0 || neighbor < 0 || neighbor >= tabIds.Count)
            return null;
        int from = order.IndexOf(id);
        int to = order.IndexOf(tabIds[neighbor]);
        (order[from], order[to]) = (order[to], order[from]);
        return string.Join(',', order.Select(section => section.Name()));
    }

    /// <summary>The hidden preference after <paramref name="id"/> is hidden or shown (SidebarSections.setHidden).</summary>
    public string HiddenWith(SidebarSectionId id, bool hides) => HiddenList(section => section == id ? hides : Hidden.Contains(section));

    /// <summary>The hidden preference as stored: the hidden ids in the default order, comma-separated.</summary>
    public string HiddenText => HiddenList(Hidden.Contains);

    private static string HiddenList(Func<SidebarSectionId, bool> hidden) =>
        string.Join(',', SidebarSectionIds.All.Where(hidden).Select(section => section.Name()));

    /// <summary>The order preference as stored: <see cref="Ordered"/>, comma-separated.</summary>
    public string OrderText => string.Join(',', Ordered.Select(section => section.Name()));

    /// <summary>The sections as <paramref name="preferences"/> have them (read where the app reads its other prefs at
    /// launch, never on a UI thread that may wait on a write).</summary>
    public static SidebarSections Read(Preferences preferences) => new(
        preferences.Get<string>(PrefKey.SidebarSectionOrder), preferences.Get<string>(PrefKey.HiddenSidebarSections));

    /// <summary>The visible sections of <paramref name="tab"/>, in order.</summary>
    public IReadOnlyList<SidebarSectionId> Ids(SidebarTab tab) => Visible.Where(id => id.Tab() == tab).ToList();

    /// <summary>The tabs with a visible section, Branches always, in their order (Branches, Tags, PRs).</summary>
    public IReadOnlyList<SidebarTab> Tabs =>
        [.. Enum.GetValues<SidebarTab>().Where(tab => tab == SidebarTab.Branches || Ids(tab).Count > 0)];

    /// <summary>The PRs tab's visible lists, in order (the Mac's <c>pullRequestLists</c>).</summary>
    public IReadOnlyList<HostingList> PullRequestLists =>
        [.. Ids(SidebarTab.Prs).Select(id => HostingLists.All.First(list => list.RawValue == id.Name()))];

    /// <summary>The tab the sidebar shows for <paramref name="tab"/>: Branches when that one is hidden.</summary>
    public SidebarTab ShownTab(SidebarTab tab) => Tabs.Contains(tab) ? tab : SidebarTab.Branches;

    private static IEnumerable<SidebarSectionId> ParseList(string list) =>
        list.Split(',').Select(SidebarSectionIds.Parse).OfType<SidebarSectionId>();
}

/// <summary>
/// A sidebar card's filter (FileSearch.matches): a row matches when its text holds every word of the query, in any
/// order, case- and diacritic-insensitive, with spaces, "-", "_" and "/" alike.
/// </summary>
internal static class SidebarFilter
{
    /// <summary><paramref name="text"/> folded for <see cref="Matches"/>: lower case, no diacritics, each run of
    /// separators one space.</summary>
    public static string Fold(string text)
    {
        string lower = text.ToLowerInvariant();
        string decomposed;
        try
        {
            decomposed = lower.Normalize(NormalizationForm.FormD);
        }
        catch (ArgumentException)
        {
            // A lone surrogate (half an emoji) cannot be normalized.
            decomposed = lower;
        }

        var builder = new StringBuilder(decomposed.Length);
        bool separator = false;
        foreach (char character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
                continue;
            if (character is '-' or '_' or '/' || char.IsWhiteSpace(character))
            {
                separator = true;
                continue;
            }

            if (separator && builder.Length > 0)
                builder.Append(' ');
            separator = false;
            builder.Append(character);
        }

        return builder.ToString();
    }

    /// <summary>Whether <paramref name="folded"/> (a <see cref="Fold"/>ed text) holds every word of
    /// <paramref name="words"/> (the folded query split at spaces); true for no words.</summary>
    public static bool Matches(string folded, IReadOnlyList<string> words) =>
        words.All(word => folded.Contains(word, StringComparison.Ordinal));

    /// <summary>The words of <paramref name="query"/>, folded.</summary>
    public static string[] Words(string query) =>
        Fold(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
}
