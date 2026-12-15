// The graph line drawn through one commit, so a click on a lane line can focus it and fade the rest.
// Ported from LaneLine.swift at ee39bcc.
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
        // Gathered in a list and hashed into the set once at its final size: a line can hold most of a 1M-commit log,
        // and growing the set insert by insert rehashes it about 20 times.
        var line = new List<int> { through };

        // Down: first parents in the same lane; a parent always comes after its child. When every hash is unique (one
        // `commitIndex` entry per commit), the lane's next row is tried first, without hashing: the first parent
        // continues the lane there. Else `commitIndex` decides.
        var unique = commitIndex.Count == commits.Count;
        var bottom = through;
        while (commits[bottom].Parents is [var parent, ..])
        {
            var at = unique ? bottom + 1 : rows.Count;
            while (at < rows.Count && rows[at].Lane != lane)
                at++;
            if (at == rows.Count || commits[at].Hash != parent)
            {
                if (!commitIndex.TryGetValue(parent, out var found) || found <= bottom || found >= commits.Count
                    || commits[found].Hash != parent || rows[found].Lane != lane)
                {
                    break;
                }

                at = found;
            }

            line.Add(at);
            bottom = at;
        }

        // Up: the child above whose first parent is the line's top, in the same lane. One pass, O(through).
        var topHash = commits[through].Hash;
        for (var i = through - 1; i >= 0; i--)
        {
            if (rows[i].Lane == lane && commits[i].Parents is [var first, ..] && first == topHash)
            {
                line.Add(i);
                topHash = commits[i].Hash;
            }
        }

        return new HashSet<int>(line);
    }
}
