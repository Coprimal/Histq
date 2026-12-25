// The order rules of a window's tabs: worktree tabs of one repo sit side by side in a box, manual groups hold whole
// boxes and plain tabs, pinned tabs come first and are never grouped, and the archive's tabs (the popped-out archived
// tab, then every tab of its repo, one box) stay last. The rules are the Rust core's (core/histq-core/src/tabs.rs).
// Works on plain values, so the app maps its tabs in and reads the order, groups and pins back out. The Swift side is
// HistqCore's Tabs/TabArrangement.swift.
using System.Runtime.InteropServices;

namespace Histq.Core;

public static class TabArrangement
{
    /// <summary>One tab as the rules see it.</summary>
    /// <param name="Repo">The repository key its worktree tabs share; null for a tab with no repository.</param>
    /// <param name="Group">The manual group it is in.</param>
    /// <param name="Archived">
    /// The popped-out archived tab; the tabs of its repo join it in the archive (<see cref="Normalized"/>).
    /// </param>
    public readonly record struct Entry(
        Guid Id, string? Repo = null, Guid? Group = null, bool Pinned = false, bool Archived = false);

    /// <summary>The tabs in their new order, with their group and pin updated, and the groups that still have a tab.</summary>
    public sealed record Arrangement(IReadOnlyList<Entry> Tabs, IReadOnlySet<Guid> Groups)
    {
        public bool Equals(Arrangement? other) =>
            other is not null && Tabs.SequenceEqual(other.Tabs) && Groups.SetEquals(other.Groups);

        public override int GetHashCode() => HashCode.Combine(Tabs.Count, Groups.Count);
    }

    /// <summary>
    /// A part of the tab row: a manual group (of boxes and tabs), a worktree box (of tabs), or a plain tab.
    /// </summary>
    public abstract record Segment
    {
        private Segment()
        {
        }

        public sealed record Group(Guid Id, IReadOnlyList<Segment> Parts) : Segment
        {
            public bool Equals(Group? other) => other is not null && Id == other.Id && Parts.SequenceEqual(other.Parts);

            public override int GetHashCode() => HashCode.Combine(Id, Parts.Count);
        }

        public sealed record Box(string Repo, IReadOnlyList<Guid> Tabs) : Segment
        {
            public bool Equals(Box? other) =>
                other is not null && string.Equals(Repo, other.Repo, StringComparison.Ordinal)
                && Tabs.SequenceEqual(other.Tabs);

            public override int GetHashCode() => HashCode.Combine(StringComparer.Ordinal.GetHashCode(Repo), Tabs.Count);
        }

        public sealed record Tab(Guid Id) : Segment;
    }

    /// <summary>What a drag moves: one tab, a whole worktree box (the tabs of its repo), or a whole manual group.</summary>
    public abstract record Unit
    {
        private Unit()
        {
        }

        public sealed record Tab(Guid Id) : Unit;

        public sealed record Box(string Repo) : Unit;

        public sealed record Group(Guid Id) : Unit;
    }

    /// <summary>
    /// Puts <paramref name="tabs"/> in order. The archive's tabs go last, ungrouped and unpinned: the archived tab,
    /// then the other tabs of its repo, those after it first, then those before it, each in their order (a repo's tabs
    /// always stay together; a new one, added before it, comes last). Each repo's tabs gather right after its first
    /// tab, the others keeping their order; a box with a pinned tab is pinned whole, else it takes the group of its
    /// first grouped tab. Each group's boxes and tabs gather right after its first one. Pinned tabs lose their group
    /// and come first, each side keeping its order.
    /// </summary>
    public static Arrangement Normalized(IReadOnlyList<Entry> tabs)
    {
        var request = new Request();
        request.Add(tabs);
        return request.Arrange("""{"tabs.normalized":{}}"""u8, tabs);
    }

    /// <summary>
    /// The row's parts in order, read from neighbors only (pass tabs in <see cref="Normalized"/> order): a run of two
    /// or more tabs of one repo is a box (the archive's tabs too, the archived tab first), a run of one group's boxes
    /// and tabs is a group. Pinned and archived tabs are in no group.
    /// </summary>
    public static IReadOnlyList<Segment> Segments(IReadOnlyList<Entry> tabs)
    {
        var request = new Request();
        request.Add(tabs);
        // For each box or plain tab: its group and its number of tabs.
        var reply = request.Send("""{"tabs.segments":{}}"""u8);
        var segments = new List<Segment>();
        var parts = new List<Segment>();
        var start = 0;
        for (var at = 0; at < reply.Length; at += 2)
        {
            var count = (int)reply[at + 1];
            var run = tabs.Skip(start).Take(count).Select(entry => entry.Id);
            parts.Add(count > 1 ? new Segment.Box(tabs[start].Repo!, run.ToList()) : new Segment.Tab(tabs[start].Id));
            start += count;
            if (at + 2 < reply.Length && reply[at + 2] == reply[at])
            {
                continue; // The next part is of the same group.
            }

            if (request.Group(reply[at]) is { } id)
            {
                segments.Add(new Segment.Group(id, parts));
            }
            else
            {
                segments.AddRange(parts);
            }

            parts = [];
        }

        return segments;
    }

    /// <summary>
    /// The allowed places for <paramref name="unit"/> once moved (pass <paramref name="tabs"/> in
    /// <see cref="Normalized"/> order). A place is the index of the unit's first tab in the resulting order, that is
    /// where its tabs go among the other tabs. The unit stays in the pinned or unpinned area, before the archive's tabs;
    /// it never splits a box, nor a group other than <paramref name="targetGroup"/>; with <paramref name="targetGroup"/>
    /// set it stays inside that group's tabs (either edge joins it), with null it stays out of every group. A box tab's
    /// own unit only reorders inside its box. <paramref name="targetGroup"/> is ignored for a pinned unit, a box tab's
    /// own unit and a <see cref="Unit.Group"/> unit (always among top-level places), and when the move leaves the
    /// target group with no other tab (the unit then keeps it, at any top-level place). Empty for the archive's tabs.
    /// </summary>
    public static int[] Destinations(Unit unit, Guid? targetGroup, IReadOnlyList<Entry> tabs)
    {
        var request = new Request();
        request.Add(unit, targetGroup);
        request.Add(tabs);
        return Array.ConvertAll(request.Send("""{"tabs.destinations":{}}"""u8), place => (int)place);
    }

    /// <summary>
    /// Moves <paramref name="unit"/> to <paramref name="index"/>, one of <see cref="Destinations"/> with
    /// <c>targetGroup</c> = <paramref name="group"/> (pass <paramref name="tabs"/> in <see cref="Normalized"/> order;
    /// any other index leaves the order as it is). The unit's tabs take <paramref name="group"/>, except a pinned tab
    /// (never in a group), a <see cref="Unit.Group"/> unit (keeps its id) and a box tab's own unit (keeps its box's
    /// group).
    /// </summary>
    public static Arrangement Move(Unit unit, int index, Guid? group, IReadOnlyList<Entry> tabs)
    {
        var request = new Request();
        request.Add(unit, group);
        request.Add(index);
        request.Add(tabs);
        return request.Arrange("""{"tabs.move":{}}"""u8, tabs);
    }

    /// <summary>The ids of the archive's tabs: the archived tab and every other tab of its repo.</summary>
    public static IReadOnlySet<Guid> ArchiveIds(IReadOnlyList<Entry> tabs)
    {
        if (!tabs.Any(entry => entry.Archived))
        {
            return new HashSet<Guid>();
        }

        var request = new Request();
        request.Add(tabs);
        return request.Send("""{"tabs.archive":{}}"""u8).Select(place => tabs[(int)place].Id).ToHashSet();
    }

    /// <summary>The bytes of a call, with a number for each id, repo and group.</summary>
    private sealed class Request
    {
        /// <summary>Instead of the number of null.</summary>
        private const uint None = uint.MaxValue;

        private readonly Numbers<Guid> ids = new(null);
        private readonly Numbers<string> repos = new(StringComparer.Ordinal);
        private readonly Numbers<Guid> groups = new(null);
        private readonly List<uint> words = [];

        public void Add(IReadOnlyList<Entry> tabs)
        {
            words.EnsureCapacity(words.Count + (4 * tabs.Count));
            foreach (var tab in tabs)
            {
                words.Add(ids.Number(tab.Id));
                words.Add(tab.Repo is { } repo ? repos.Number(repo) : None);
                words.Add(GroupNumber(tab.Group));
                words.Add((tab.Pinned ? 1u : 0) | (tab.Archived ? 2u : 0));
            }
        }

        /// <summary>A drag and the group it goes into.</summary>
        public void Add(Unit unit, Guid? group)
        {
            var (kind, number) = unit switch
            {
                Unit.Tab tab => (0u, ids.Number(tab.Id)),
                Unit.Box box => (1u, repos.Number(box.Repo)),
                Unit.Group moved => (2u, groups.Number(moved.Id)),
                _ => throw new ArgumentOutOfRangeException(nameof(unit)),
            };
            words.AddRange([kind, number, GroupNumber(group)]);
        }

        /// <summary>A place, 8 bytes in the message.</summary>
        public void Add(int index) => words.AddRange([(uint)index, (uint)((long)index >> 32)]);

        public Guid? Group(uint number) => number == None ? null : groups[number];

        /// <summary>The numbers of the reply. The JSON of a call never changes.</summary>
        public uint[] Send(ReadOnlySpan<byte> json) =>
            NativeCore.Call(
                json, MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(words)),
                reply => reply.Array<uint>(0, reply.Bytes.Length / sizeof(uint)));

        /// <summary>Sends a call that gives <paramref name="tabs"/> in a new order.</summary>
        public Arrangement Arrange(ReadOnlySpan<byte> json, IReadOnlyList<Entry> tabs)
        {
            // For each tab: its place in the request, its group and its pin.
            var ordered = Send(json).Chunk(3)
                .Select(tab => tabs[(int)tab[0]] with { Group = Group(tab[1]), Pinned = tab[2] != 0 })
                .ToList();
            return new Arrangement(ordered, ordered.Select(entry => entry.Group).OfType<Guid>().ToHashSet());
        }

        private uint GroupNumber(Guid? group) => group is { } id ? groups.Number(id) : None;
    }

    /// <summary>Numbers values from 0, equal ones alike: the core only asks whether two are equal.</summary>
    private sealed class Numbers<T>(IEqualityComparer<T>? equality)
        where T : notnull
    {
        private readonly Dictionary<T, uint> numbers = new(equality);
        private readonly List<T> values = [];

        public T this[uint number] => values[(int)number];

        public uint Number(T value)
        {
            if (!numbers.TryGetValue(value, out var number))
            {
                number = (uint)values.Count;
                numbers.Add(value, number);
                values.Add(value);
            }

            return number;
        }
    }
}
