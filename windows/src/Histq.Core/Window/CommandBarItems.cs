// Ported from HeaderToolbar.swift at d4ecc67 (ID, toolbarDefaultItemIdentifiers, toolbarAllowedItemIdentifiers): the
// items the title bar's command bar can show, and the user's order and hidden ones (View › Customize Command Bar…), as
// the Mac's Customize Toolbar keeps them. Windows: the Mac's `repo` is `repository`, its `search` is `palette`; the
// logo, the Update button, the groups and the spaces are not items (the logo stays first and can neither move nor go).
namespace Histq.Core;

/// <summary>One command bar item and whether it shows.</summary>
public readonly record struct CommandBarItem(string Id, bool Shown);

/// <summary>
/// The command bar's items, stored in <see cref="PrefKey.CommandBarItems"/> as their ids, comma-separated, in the
/// user's order, a hidden one prefixed with <see cref="HiddenMarker"/> (<c>workspace,-repository,branch,...</c>). Empty
/// is the default order, every item shown.
/// </summary>
public static class CommandBarItems
{
    /// <summary>Before a hidden item's id.</summary>
    public const char HiddenMarker = '-';

    /// <summary>Every item's id, in the default order (the Mac's default toolbar).</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        "workspace", "repository", "branch", "profile", "undo", "redo", "pull", "push", "fetch", "createBranch", "stash",
        "pop", "rowHeight", "aiChat", "terminal", "palette", "settings",
    ];

    /// <summary>Every item in the default order, shown.</summary>
    public static IReadOnlyList<CommandBarItem> Defaults { get; } = [.. All.Select(id => new CommandBarItem(id, true))];

    /// <summary>The items of a stored value in its order: unknown ids (a later build's, the logo) and repeats are
    /// dropped, and the items it does not name (new since it was stored) follow, shown, in the default order.</summary>
    public static IReadOnlyList<CommandBarItem> Parse(string? stored)
    {
        var items = new List<CommandBarItem>();
        foreach (var part in (stored ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var shown = part[0] != HiddenMarker;
            var id = shown ? part : part[1..];
            if (All.Contains(id, StringComparer.Ordinal) && !items.Exists(item => string.Equals(item.Id, id, StringComparison.Ordinal)))
                items.Add(new CommandBarItem(id, shown));
        }

        items.AddRange(Defaults.Where(item => !items.Exists(known => string.Equals(known.Id, item.Id, StringComparison.Ordinal))));
        return items;
    }

    /// <summary>The value stored for <paramref name="items"/>: every item, so a hidden one is never read as new.</summary>
    public static string Encode(IEnumerable<CommandBarItem> items) =>
        string.Join(',', items.Select(item => item.Shown ? item.Id : HiddenMarker + item.Id));
}
