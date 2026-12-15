// The Conversation timeline's order: general comments, reviews, inline threads and history entries (system notes,
// state, label and milestone changes) in one list by time, each general comment's replies grouped under it. Pure: the
// detail runs it off the UI thread while it builds the page, and the description (always first) is the app's.
//
// Ported from HostedTimelineOrder.swift at 76522de. The Swift enum is an abstract record with one sealed record per
// case (each list compared by its items, as Swift's Equatable does); the sorts are stable, and an entry's string key
// compares ordinally.
namespace Histq.Core;

public static class HostedTimelineOrder
{
    /// <summary>A reply under a general root, <paramref name="Depth"/> 1 for a direct reply, 2 for a reply to that
    /// reply, and so on.</summary>
    public sealed record Reply(HostedComment Comment, int Depth);

    public abstract record Entry
    {
        private Entry()
        {
        }

        /// <summary>A general root and its replies, each after the one it answers (siblings oldest first).</summary>
        public sealed record Comment(HostedComment Value, IReadOnlyList<Reply> Replies) : Entry
        {
            public bool Equals(Comment? other) =>
                other is not null && Equals(Value, other.Value) && Replies.SequenceEqual(other.Replies);

            public override int GetHashCode() => HashCode.Combine(Value, Replies.Count);
        }

        /// <summary>A shown review and its threads, oldest root first.</summary>
        public sealed record Review(HostedReview Value, IReadOnlyList<HostedReviewThread> Threads) : Entry
        {
            public bool Equals(Review? other) =>
                other is not null && Equals(Value, other.Value) && Threads.SequenceEqual(other.Threads);

            public override int GetHashCode() => HashCode.Combine(Value, Threads.Count);
        }

        /// <summary>A thread of no shown review (a GitLab or Bitbucket thread, a pending GitHub review's), at its first
        /// comment's time.</summary>
        public sealed record Thread(HostedReviewThread Value) : Entry;

        /// <summary>A history entry (<see cref="HostedTimelineEvent"/>), at its date.</summary>
        public sealed record Event(HostedTimelineEvent Value) : Entry;
    }

    /// <summary>
    /// The entries by time: a general root at its date, a review at its submission, a thread of no shown review at its
    /// first comment's, a history entry at its date. Equal times go comments, then reviews, then threads, then entries,
    /// each by id, and a missing date counts as the earliest, so the same answer always gives the same order. A thread
    /// whose <see cref="HostedReviewThread.ReviewID"/> is one of <paramref name="reviews"/> (the shown ones, the
    /// caller's choice) goes under it. A general comment with a <see cref="HostedComment.ParentID"/> goes under its
    /// parent; one whose parent is not in <paramref name="comments"/> is a root, so no comment is ever dropped.
    /// </summary>
    public static IReadOnlyList<Entry> Entries(
        IReadOnlyList<HostedComment> comments, IReadOnlyList<HostedReview> reviews,
        IReadOnlyList<HostedReviewThread> threads, IReadOnlyList<HostedTimelineEvent>? events = null)
    {
        ArgumentNullException.ThrowIfNull(comments);
        ArgumentNullException.ThrowIfNull(reviews);
        ArgumentNullException.ThrowIfNull(threads);
        var ids = comments.Select(comment => comment.Id).ToHashSet();
        var children = new Dictionary<long, List<HostedComment>>();
        var roots = new List<HostedComment>();
        foreach (var comment in comments)
        {
            if (comment.ParentID is { } parent && parent != comment.Id && ids.Contains(parent))
            {
                if (!children.TryGetValue(parent, out var list))
                    children[parent] = list = [];
                list.Add(comment);
            }
            else
            {
                roots.Add(comment);
            }
        }

        foreach (var parent in children.Keys.ToList())
            children[parent] = children[parent].OrderBy(KeyOf).ToList();

        // Depth first, each reply after the one it answers; `seen` guards against a parent loop.
        var seen = new HashSet<long>();
        List<Reply> Replies(long id, int depth)
        {
            var result = new List<Reply>();
            if (!children.TryGetValue(id, out var list))
                return result;
            foreach (var child in list)
            {
                if (!seen.Add(child.Id))
                    continue;
                result.Add(new Reply(child, depth));
                result.AddRange(Replies(child.Id, depth + 1));
            }

            return result;
        }

        var keyed = new List<(SortKey Key, Entry Entry)>();
        foreach (var root in roots)
        {
            seen.Add(root.Id);
            keyed.Add((new SortKey(root.CreatedAt, 0, root.Id), new Entry.Comment(root, Replies(root.Id, 1))));
        }

        // A loop of replies has no root: its earliest comment heads it.
        foreach (var comment in comments.OrderBy(KeyOf))
        {
            if (seen.Contains(comment.Id))
                continue;
            seen.Add(comment.Id);
            keyed.Add((new SortKey(comment.CreatedAt, 0, comment.Id),
                new Entry.Comment(comment, Replies(comment.Id, 1))));
        }

        var shown = reviews.Select(review => review.Id).ToHashSet();
        var byReview = new Dictionary<long, List<HostedReviewThread>>();
        foreach (var thread in threads)
        {
            if (thread.ReviewID is { } review && shown.Contains(review))
            {
                if (!byReview.TryGetValue(review, out var list))
                    byReview[review] = list = [];
                list.Add(thread);
            }
            else
            {
                keyed.Add((ThreadKey(thread), new Entry.Thread(thread)));
            }
        }

        foreach (var review in reviews)
        {
            var reviewThreads = byReview.TryGetValue(review.Id, out var list)
                ? list.OrderBy(ThreadKey).ToList()
                : [];
            keyed.Add((new SortKey(review.SubmittedAt, 1, review.Id), new Entry.Review(review, reviewThreads)));
        }

        foreach (var historyEntry in events ?? [])
            keyed.Add((new SortKey(historyEntry.CreatedAt, 3, 0, historyEntry.Id), new Entry.Event(historyEntry)));
        return keyed.OrderBy(pair => pair.Key).Select(pair => pair.Entry).ToList();
    }

    /// <summary>
    /// <see cref="Entries"/> with the threads whose root is a pending comment
    /// (<see cref="HostedReviewComment.IsPending"/> of the thread's first comment, the viewer's new threads of their
    /// pending review) moved to the front, as the host's own page lists them right under the description; both parts
    /// keep their order (a stable partition), so it goes after any filter or reversal.
    /// </summary>
    public static IReadOnlyList<Entry> PendingFirst(IReadOnlyList<Entry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        static bool IsPending(Entry entry) =>
            entry is Entry.Thread thread && thread.Value.Comments.FirstOrDefault()?.IsPending == true;
        return [.. entries.Where(IsPending), .. entries.Where(entry => !IsPending(entry))];
    }

    /// <summary>Comments rank 0, reviews 1, threads 2, entries 3; <see cref="Key"/> is an entry's id (the others' is
    /// <see cref="Id"/>).</summary>
    private readonly record struct SortKey(DateTimeOffset? Date, int Rank, long Id, string Key = "")
        : IComparable<SortKey>
    {
        public int CompareTo(SortKey other)
        {
            var byDate = (Date ?? DateTimeOffset.MinValue).CompareTo(other.Date ?? DateTimeOffset.MinValue);
            if (byDate != 0)
                return byDate;
            if (Rank != other.Rank)
                return Rank.CompareTo(other.Rank);
            if (Id != other.Id)
                return Id.CompareTo(other.Id);
            return string.CompareOrdinal(Key, other.Key);
        }
    }

    private static SortKey KeyOf(HostedComment comment) => new(comment.CreatedAt, 0, comment.Id);

    private static SortKey ThreadKey(HostedReviewThread thread) =>
        new(thread.Comments.FirstOrDefault()?.CreatedAt, 2, thread.Id);
}
