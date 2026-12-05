// Groups a pull request's inline review comments (REST) into the threads GitHub shows under each review, and joins
// each thread's resolved state (GraphQL) to them. Pure: the detail model runs it off the UI thread once both parts are
// loaded, and a missing state only leaves a thread without one.
//
// Ported from GitHubReviewThreads.swift at 76522de (the HostedReviewThread record is in HostedModels.Reviews.cs). The
// Swift tuple is a named C# tuple.
namespace Histq.Core;

public sealed partial record HostedReviewThread
{
    /// <summary>
    /// Groups <paramref name="comments"/> into threads keyed by the review of each thread's root, each review's threads
    /// ordered by their root's date, and joins <paramref name="states"/> on the root comment's id. A thread is a root
    /// comment and the replies that point at it (<see cref="HostedReviewComment.InReplyToID"/>). When GitHub did not
    /// return a reply's root, the replies to that root still make one thread, headed by the earliest of them, whose
    /// <see cref="Id"/> stays the missing root's (the id a reply posts to); its state joins on that id, else on the
    /// head's. A thread whose head has no review id goes to <c>Unattached</c>, ordered the same way, for the caller to
    /// show at its root's time: dropping it would hide an inline comment. <c>ReplyOnlyReviewIDs</c> are the reviews
    /// whose comments all went into threads of other reviews: GitHub makes such a review for each later reply and
    /// hides it from the timeline. It is read from the comments alone; whether such a review still shows when it has a
    /// body of its own is the caller's choice.
    /// </summary>
    public static (
        IReadOnlyDictionary<long, IReadOnlyList<HostedReviewThread>> ThreadsByReview,
        IReadOnlySet<long> ReplyOnlyReviewIDs,
        IReadOnlyList<HostedReviewThread> Unattached) Group(
        IReadOnlyList<HostedReviewComment> comments, IReadOnlyList<HostedReviewThreadState> states)
    {
        ArgumentNullException.ThrowIfNull(comments);
        ArgumentNullException.ThrowIfNull(states);
        // Paging can return a comment twice when one is added meanwhile.
        var seen = new HashSet<long>();
        var unique = comments.Where(comment => seen.Add(comment.Id)).ToList();
        var stateByRoot = new Dictionary<long, HostedReviewThreadState>();
        foreach (var state in states)
        {
            if (state.RootCommentID is { } root)
                stateByRoot.TryAdd(root, state);
        }

        var threadsByReview = new Dictionary<long, List<HostedReviewThread>>();
        var unattached = new List<HostedReviewThread>();
        foreach (var members in unique.GroupBy(comment => comment.InReplyToID ?? comment.Id))
        {
            var rootID = members.Key;
            var sorted = members.ToList();
            sorted.Sort(Compare);
            var head = sorted.FirstOrDefault(comment => comment.Id == rootID) ?? sorted[0];
            var state = stateByRoot.GetValueOrDefault(rootID) ?? stateByRoot.GetValueOrDefault(head.Id);
            var current = head.Line is not null;
            var thread = new HostedReviewThread
            {
                Id = rootID,
                ReviewID = head.PullRequestReviewID,
                Path = head.Path,
                StartLine = current ? head.StartLine : head.OriginalStartLine,
                Line = current ? head.Line : head.OriginalLine,
                Side = head.Side,
                IsOutdated = state?.IsOutdated ?? !current,
                DiffHunk = head.DiffHunk,
                Comments = [head, .. sorted.Where(comment => comment.Id != head.Id)],
                State = state,
            };
            if (head.PullRequestReviewID is { } reviewID)
            {
                if (!threadsByReview.TryGetValue(reviewID, out var threads))
                    threadsByReview[reviewID] = threads = [];
                threads.Add(thread);
            }
            else
            {
                unattached.Add(thread);
            }
        }

        static int ByRootDate(HostedReviewThread a, HostedReviewThread b) => Compare(a.Comments[0], b.Comments[0]);
        foreach (var threads in threadsByReview.Values)
            threads.Sort(ByRootDate);
        unattached.Sort(ByRootDate);
        var replyOnly = unique.Select(comment => comment.PullRequestReviewID).OfType<long>().ToHashSet();
        replyOnly.ExceptWith(threadsByReview.Keys);
        return (
            threadsByReview.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<HostedReviewThread>)pair.Value),
            replyOnly, unattached);
    }

    /// <summary>Oldest first, then by id when the dates tie or are missing, so the order is the same on every run; a
    /// pending comment (<see cref="HostedReviewComment.IsPending"/>, which may have no date) after every published
    /// one. (The Swift <c>isEarlier</c> as a comparison.)</summary>
    private static int Compare(HostedReviewComment a, HostedReviewComment b)
    {
        if (a.IsPending != b.IsPending)
            return a.IsPending ? 1 : -1;
        var byDate = (a.CreatedAt ?? DateTimeOffset.MinValue).CompareTo(b.CreatedAt ?? DateTimeOffset.MinValue);
        return byDate != 0 ? byDate : a.Id.CompareTo(b.Id);
    }
}
