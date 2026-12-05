// The Conversation timeline's order: comments, reviews, threads and history entries in one list by time with a fixed
// tie order, general replies nested under their root at any depth, and the pending threads moved to the front. Pure,
// no host. Ported from HostedTimelineOrderTests.swift at 76522de.
namespace Histq.Core.Tests;

public sealed class HostedTimelineOrderTests
{
    private static T Decode<T>(string json) => HostingHttp.Decode<T>(System.Text.Encoding.UTF8.GetBytes(json));

    private static string At(string time) => $"\"created_at\": \"2026-11-12T{time}:00Z\"";

    /// <summary>Each entry as a short text: <c>c&lt;id&gt; reply/depth...</c>, <c>r&lt;id&gt; t&lt;thread&gt;...</c>,
    /// <c>t&lt;id&gt; &lt;comments&gt;</c>, <c>e-&lt;id&gt;</c>.</summary>
    private static string[] Describe(IEnumerable<HostedTimelineOrder.Entry> entries) =>
    [
        .. entries.Select(entry => entry switch
        {
            HostedTimelineOrder.Entry.Comment comment =>
                $"c{comment.Value.Id}" + string.Concat(comment.Replies.Select(reply => $" {reply.Comment.Id}/{reply.Depth}")),
            HostedTimelineOrder.Entry.Review review =>
                $"r{review.Value.Id}" + string.Concat(review.Threads.Select(thread => $" t{thread.Id}")),
            HostedTimelineOrder.Entry.Thread thread =>
                $"t{thread.Value.Id} " + string.Join(",", thread.Value.Comments.Select(comment => comment.Id)),
            HostedTimelineOrder.Entry.Event historyEntry => "e-" + historyEntry.Value.Id,
            _ => throw new InvalidOperationException(),
        }),
    ];

    // One list by time: threads of no shown review at their first comment's time, a fixed tie order, general replies
    // nested under their root at any depth.
    [Fact]
    public void OrderAndNesting()
    {
        // General comments (Bitbucket-like): 801 → 806 → 807 and 801 → 808, a deleted-style root 809 with reply 810,
        // 805, a reply 830 whose parent is not in the answer (a root then), and 840 without a date (the earliest).
        var parents = new Dictionary<long, long> { [806] = 801, [807] = 806, [808] = 801, [810] = 809, [830] = 999 };
        var comments = Decode<List<HostedComment>>($$"""
            [{"id": 807, {{At("14:20")}}}, {"id": 805, {{At("15:30")}}}, {"id": 801, {{At("14:00")}}},
             {"id": 806, {{At("14:10")}}}, {"id": 830, {{At("15:40")}}}, {"id": 810, {{At("15:10")}}},
             {"id": 809, {{At("15:00")}}}, {"id": 808, {{At("14:05")}}}, {"id": 840}]
            """)
            .Select(comment => comment with { ParentID = parents.TryGetValue(comment.Id, out var parent) ? parent : null })
            .ToList();
        // Reviews 701 and 703 are shown; 702 and 704 (pending, say) are not.
        var reviews = Decode<List<HostedReview>>("""
            [{"id": 703, "state": "COMMENTED", "submitted_at": "2026-11-12T15:30:00Z"},
             {"id": 701, "state": "APPROVED", "submitted_at": "2026-11-12T15:00:00Z"}]
            """);
        // Threads: 811 with no review (and reply 812), 813 of hidden review 702, 10 of shown 701, 20 of hidden 704.
        var reviewComments = Decode<List<HostedReviewComment>>($$"""
            [{"id": 812, "in_reply_to_id": 811, "path": "a", {{At("15:20")}}},
             {"id": 811, "path": "a", {{At("14:55")}}},
             {"id": 813, "pull_request_review_id": 702, "path": "a", {{At("14:57")}}},
             {"id": 10, "pull_request_review_id": 701, "path": "b", {{At("14:56")}}},
             {"id": 20, "pull_request_review_id": 704, "path": "c", {{At("15:30")}}}]
            """);
        var grouped = HostedReviewThread.Group(reviewComments, []);
        List<HostedReviewThread> threads = [.. grouped.ThreadsByReview.Values.SelectMany(list => list), .. grouped.Unattached];

        string[] expected =
        [
            "c840",
            "c801 808/1 806/1 807/2",
            "t811 811,812",
            "t813 813",
            // 15:00: the comment before the review.
            "c809 810/1",
            "r701 t10",
            // 15:30: comment, review, thread.
            "c805",
            "r703",
            "t20 20",
            "c830",
        ];
        Assert.Equal(expected, Describe(HostedTimelineOrder.Entries(comments, reviews, threads)));
        // The input's order never changes the answer.
        Assert.Equal(
            expected,
            Describe(HostedTimelineOrder.Entries(
                [.. Enumerable.Reverse(comments)], [.. Enumerable.Reverse(reviews)], [.. Enumerable.Reverse(threads)])));

        // History entries go in at their date, after a comment, review and thread of the same time (then by id), a
        // dateless one with the earliest (after a dateless comment); the others keep their order.
        static HostedTimelineEvent Event(string id, string? time) => new(
            id, null,
            time is null ? null : DateTimeOffset.Parse($"2026-11-12T{time}:00Z", System.Globalization.CultureInfo.InvariantCulture),
            id);
        HostedTimelineEvent[] events =
            [Event("s3", "15:30"), Event("s1", "14:02"), Event("s0", null), Event("s2", "15:30"), Event("s4", "16:00")];
        string[] withEvents =
        [
            "c840", "e-s0",
            "c801 808/1 806/1 807/2",
            "e-s1",
            "t811 811,812",
            "t813 813",
            "c809 810/1",
            "r701 t10",
            "c805",
            "r703",
            "t20 20",
            "e-s2", "e-s3",
            "c830",
            "e-s4",
        ];
        Assert.Equal(withEvents, Describe(HostedTimelineOrder.Entries(comments, reviews, threads, events)));
        Assert.Equal(
            withEvents,
            Describe(HostedTimelineOrder.Entries(
                [.. Enumerable.Reverse(comments)], [.. Enumerable.Reverse(reviews)], [.. Enumerable.Reverse(threads)],
                [.. Enumerable.Reverse(events)])));
    }

    // A loop of replies (each one's parent another of them) has no root: its earliest comment heads it, and no comment
    // is dropped or shown twice.
    [Fact]
    public void AReplyLoopIsHeadedByItsEarliestComment()
    {
        var comments = Decode<List<HostedComment>>($$"""
            [{"id": 2, {{At("10:02")}}}, {"id": 1, {{At("10:01")}}}, {"id": 3, {{At("10:03")}}}]
            """)
            .Select(comment => comment with { ParentID = comment.Id == 1 ? 3 : comment.Id - 1 })
            .ToList();

        var entries = HostedTimelineOrder.Entries(comments, [], []);

        Assert.Equal(["c1 2/1 3/2"], Describe(entries));
    }

    // Pending first: the threads whose root is a pending comment move to the front in their order, the rest keep
    // theirs; a pending reply in a published thread leaves it in place.
    [Fact]
    public void PendingFirst()
    {
        var comments = Decode<List<HostedReviewComment>>("""
            [{"id": 10, "path": "a", "created_at": "2026-11-12T10:00:00Z"},
             {"id": 11, "in_reply_to_id": 10, "path": "a", "created_at": "2026-11-12T13:00:00Z"},
             {"id": 20, "path": "b", "created_at": "2026-11-12T12:00:00Z"},
             {"id": 30, "path": "c", "created_at": "2026-11-12T11:00:00Z"}]
            """)
            // 11 (a pending reply into published thread 10) and roots 20, 30 are pending.
            .Select(comment => comment.Id == 10 ? comment : comment with { IsPending = true })
            .ToList();
        var general = Decode<List<HostedComment>>("""
            [{"id": 5, "created_at": "2026-11-12T09:00:00Z"}, {"id": 6, "created_at": "2026-11-12T14:00:00Z"}]
            """);
        var threads = HostedReviewThread.Group(comments, []).Unattached;
        static string[] Short(IEnumerable<HostedTimelineOrder.Entry> entries) =>
            [.. Describe(entries).Select(text => text.Split(' ')[0])];

        var entries = HostedTimelineOrder.Entries(general, [], threads);

        Assert.Equal(["c5", "t10", "t30", "t20", "c6"], Short(entries));
        Assert.Equal(["t30", "t20", "c5", "t10", "c6"], Short(HostedTimelineOrder.PendingFirst(entries)));
        Assert.Equal(["t20", "t30", "c6", "t10", "c5"], Short(HostedTimelineOrder.PendingFirst([.. entries.Reverse()])));
        var published = HostedTimelineOrder.Entries(general, [], []);
        Assert.Equal(published, HostedTimelineOrder.PendingFirst(published));
    }
}
