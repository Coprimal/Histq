// The graph line drawn through one commit, so a click on a lane line can focus it and fade the rest.
// Ported from LaneLine.swift at 52c12c9.
namespace Histq.Core;

public static class LaneLine
{
    /// <summary>
    /// The <paramref name="commits"/> positions on the line through <c>commits[through]</c>: the first-parent edges
    /// that stay in its lane, up and down, as <see cref="GraphLayout"/> draws them (the first parent continues the
    /// lane). The line stops above a fork point in another lane and at a parent outside the log. <c>rows[i]</c> is
    /// <c>commits[i]</c>'s row and <paramref name="commitIndex"/> each hash's position in <paramref name="commits"/>
    /// (log order, children first). Empty for an index out of range or mismatched input.
    /// </summary>
    public static HashSet<int> Commits(
        int through, IReadOnlyList<Commit> commits, IReadOnlyList<GraphRow> rows,
        IReadOnlyDictionary<string, int> commitIndex)
    {
        if (rows.Count != commits.Count || through < 0 || through >= commits.Count)
        {
            return [];
        }

        var lane = rows[through].Lane;
        var line = new HashSet<int> { through };

        // Down: first parents in the same lane; a parent always comes after its child.
        var bottom = through;
        while (commits[bottom].Parents is [var parent, ..]
               && commitIndex.TryGetValue(parent, out var at) && at > bottom && at < commits.Count
               && commits[at].Hash == parent && rows[at].Lane == lane)
        {
            line.Add(at);
            bottom = at;
        }

        // Up: the child above whose first parent is the line's top, in the same lane. One pass, O(through).
        var top = through;
        for (var i = through - 1; i >= 0; i--)
        {
            if (rows[i].Lane == lane && commits[i].Parents is [var first, ..] && first == commits[top].Hash)
            {
                line.Add(i);
                top = i;
            }
        }

        return line;
    }
}
