// The pull request's Conversation page: one locked-down `HostedHTMLView` holding the description, then the comments,
// the reviews and the threads of no shown review by date (`HostedTimelineOrder`), each review with its inline review
// threads under it (the path and lines, the commented diff rows, the comments), replies indented under the comment
// they answer, and native views drawn on the empty slots the page reserves for them (avatars, a chevron in
// each thread's header, a reply row under each thread; the same on general threads where the host replies to and
// resolves them). An issue's page is the same, with its description and comments only. The page is built off the main actor with the rest of the detail. Only GitHub's `body_html` goes in
// as is; every other value GitHub sent (logins, paths, diff lines, dates) is escaped. Slot ids come from GitHub's ids,
// never from positions, so a new comment never moves another one's view.
import AppKit
import HistqCore
import SwiftUI

/// The Conversation's HTML (a pull request's or an issue's): each item in a bordered box with its author, what they did
/// and when. Only GitHub's `body_html` is inserted as is; every other value is escaped.
enum PRTimeline {
    /// GitHub's HTML, or (when an answer has none) the markdown source as escaped plain text.
    nonisolated static func bodyHTML(_ html: String?, _ markdown: String?) -> String? {
        if let html, !html.isEmpty { return html }
        guard let markdown, !markdown.isEmpty else { return nil }
        return "<p class=\"plain\">\(HostedHTML.escape(markdown))</p>"
    }
}

/// The Conversation's page and what its slots show.
struct PRTimelineHTML: Sendable {
    var html: String
    /// The account drawn on each avatar slot, by slot id; a deleted account (ghost) has none.
    let avatars: [String: HostedUser]
    /// The comments and reviews it shows, the description aside.
    let count: Int
    /// The general threads with a reply row (and a chevron when resolvable), by root comment id.
    var general: [Int: PRGeneralThread] = [:]
    /// The comments with a "…" menu (and an in-place editor), by `PRCommentTarget.key`.
    var comments: [String: PRCommentTarget] = [:]
    /// Every comment's reactions, by `PRReactionTarget.key` (none where the host has no reactions), and the kinds the
    /// host lets the viewer add, in its picker's order. Not in `html`: a reaction toggled on a comment that keeps its
    /// row changes only these.
    var reactions: [String: PRReactionTarget] = [:]
    var reactionKinds: [String] = []
    /// The page folds each thread's replies under a summary (`PRPageLayout.collapsesReplies`): the collapse rule of its
    /// review threads (`PRTimeline.isCollapsed(_:expanded:collapsesReplies:)`).
    var collapsesReplies = false
    /// Every thread shows whole, resolved or not (an Activity whose replies do not fold: Bitbucket's), so its reply
    /// row (Reply, Reopen) stays.
    var threadsStayOpen = false
    /// Each comment's Edit is an icon in its header, out of its "…" menu (`PRPageLayout.headerEdit`).
    var headerEdit = false
    /// With `headerEdit`: the `cmenu-<key>` slot holds a Delete icon, not the "…" menu (`PRPageLayout.headerDelete`).
    var headerDelete = false
    /// The description has its reaction row (`creact-d`): the item's own reactions
    /// (`PRPageLayout.descriptionReactions`).
    var descriptionReactions = false
    /// The entries before any filter (the Activity's "Show everything (N)", `PRActivity.allTitle`).
    var entryCount = 0
    /// The comments hidden on the host that show collapsed (`PRGeneralOptions.hideReasons`), by
    /// `PRCommentTarget.key`: each has a Show toggle in its header (`cshow-<key>`).
    var hiddenComments: Set<String> = []
    /// The reply rows put their buttons under the box (`PRGeneralOptions.stackedReplies`).
    var stackedReplies = false
    /// The reaction chips are in the comments' headers (`PRGeneralOptions.reactionsInHeader`).
    var reactionsInHeader = false

    /// The description's page and the comments' page (`PRPageLayout.commentsCard`), split at the page's
    /// `PRTimeline.commentsMarker`; nil for a page without it. Each keeps every map: a page draws only its own slots.
    var split: (description: PRTimelineHTML, comments: PRTimelineHTML)? {
        // The last one: the page's own marker comes after the description's body, so a body that carried one could
        // not move its tail to the comments.
        guard let range = html.range(of: PRTimeline.commentsMarker, options: .backwards) else { return nil }
        var description = self
        description.html = String(html[..<range.lowerBound])
        var comments = self
        comments.html = String(html[range.upperBound...])
        return (description, comments)
    }
}

/// What a host's Activity page adds to the timeline (`PRPageLayout.activity`): its history entries (nil when their
/// read failed or was not made), the filter and sort, and whether replies fold under a summary.
struct PRActivityPage: Sendable {
    let layout: PRActivity
    var view: PRActivityView
    let events: [HostedTimelineEvent]?
    let collapsesReplies: Bool
    /// Each comment's Edit is an icon in its header (`cpen-<key>`), and its "…" menu only holds Delete.
    var headerEdit = false
    /// With `headerEdit`: Delete is an icon too, on the menu's slot (`cmenu-<key>`).
    var headerDelete = false
    /// The badges of each comment's header (`PRPageLayout.roleBadges`): "Author" on the item author's, and the
    /// member role (`roles`, by user id: "Owner", "Developer") the host gave; nil draws none.
    var roles: [Int: String]? = nil
    /// The token's user, whose comments the layout's `mine` category keeps; nil keeps none.
    var viewerID: Int? = nil
}

/// The ids an optimistic page gives what the host has not answered yet (a reply, a new inline thread and its comment):
/// above any comment or thread id a host gives, so they never meet a real one, and digits only, as the page's slot ids
/// are. Nothing on the page acts on such a comment or thread (no menu, no reactions, no reply row) until the reload
/// brings the host's id: a write would name an id the host does not know. Only for comment and thread ids: a
/// synthetic review or user id (`SyntheticIDs`) may be this high.
/// A pending review's comments (`HostedPendingReview.idBase`, the band just below) are treated the same by
/// `isPlaceholder` (Files changed's rows): no menu, reactions or reply row. The Conversation page tells the two apart
/// (`isOptimistic`, `isPending`): on a host-like layout a pending comment gets its chrome through the host's pending
/// calls (`PRGeneralOptions.pendingComments`), never the comment endpoints.
enum PRPlaceholderID {
    /// The models count up from it (`PullRequestDetailModel.optimisticID`, `IssueDetailModel.optimisticID`).
    nonisolated static let base = 1 << 62

    nonisolated static func isPlaceholder(_ id: Int) -> Bool { id >= HostedPendingReview.idBase }

    /// What the host has not answered yet: an optimistic comment or thread.
    nonisolated static func isOptimistic(_ id: Int) -> Bool { id >= base }

    /// A comment or thread of the viewer's pending review (`HostedPendingReview.isPending`).
    nonisolated static func isPending(_ id: Int) -> Bool { HostedPendingReview.isPending(id) }
}

/// A comment's reactions on the page, where the host has reactions (`PRGeneralOptions.reactions`): every comment but
/// the description and a review's body has an add button in its header (`cadd-<key>`, before the "…" menu), and one
/// with reactions a row of chips after its body (`creact-<key>`: emoji and count, the viewer's own highlighted; a
/// click toggles it), as on GitHub's page. A first reaction or the last one removed adds or drops the row, so only
/// those change the page's HTML.
struct PRReactionTarget: Equatable, Sendable {
    let kind: HostedCommentRef.Kind
    let id: Int
    let hostKey: String?
    var reactions: [HostedReaction]
    /// Its author's login, for VoiceOver.
    let author: String

    /// `PRCommentTarget.key`'s format: `g<id>` or `r<id>`.
    var key: String { "\(kind == .general ? "g" : "r")\(id)" }
    var ref: HostedCommentRef { HostedCommentRef(kind: kind, id: id, hostKey: hostKey) }
    /// Whether the page has a chip row for it.
    var hasRow: Bool { Self.hasRow(reactions) }
    /// A comment of the viewer's pending review: its reaction goes by its node id (GitHub's GraphQL), as every one.
    var isPending: Bool { kind == .review && PRPlaceholderID.isPending(id) }

    nonisolated static func hasRow(_ reactions: [HostedReaction]) -> Bool { reactions.contains { $0.count > 0 } }

    /// The width of the chips of `reactions` in a header (`PRGeneralOptions.reactionsInHeader`), a little more than
    /// `PRReactionChip`s take (7 pt padding each side, the emoji, 4 pt, about 7 pt a digit) with 6 pt between them: the
    /// row sits at the slot's trailing edge.
    nonisolated static func chipsWidth(_ reactions: [HostedReaction]) -> Int {
        let shown = reactions.filter { $0.count > 0 }
        guard !shown.isEmpty else { return 0 }
        return shown.reduce(0) { $0 + 36 + 7 * String($1.count).count } + 6 * (shown.count - 1)
    }

    /// The comment's reactions when `options` offer reactions; nil otherwise, for an optimistic comment, and for a
    /// pending one unless `options` give pending comments their chrome and the host lets the viewer react to it
    /// (`canReact`, `HostedReviewComment.viewerCanReact`: GitHub's pending comments yes, GitLab's drafts no).
    nonisolated init?(
        _ kind: HostedCommentRef.Kind, id: Int, hostKey: String?, reactions: [HostedReaction], user: HostedUser?,
        canReact: Bool? = nil, options: PRGeneralOptions
    ) {
        guard !options.reactions.isEmpty, !PRPlaceholderID.isOptimistic(id) else { return nil }
        if PRPlaceholderID.isPending(id), !(options.pendingComments && canReact == true) { return nil }
        self.kind = kind
        self.id = id
        self.hostKey = hostKey
        self.reactions = reactions
        author = user?.login ?? "ghost"
    }
}

/// A comment the viewer may edit or delete on the page (the host's `editComments`/`deleteComments` and the comment's
/// own rights), or quote in a reply (`quote`): it has a "…" menu in its header (slot `cmenu-<key>`) and, after its
/// body when it may be edited or deleted, the in-place editor's slot (`cedit-<key>`), shown only while it is edited.
struct PRCommentTarget: Equatable, Sendable {
    let kind: HostedCommentRef.Kind
    let id: Int
    let hostKey: String?
    /// The raw markdown the editor starts from (`HostedComment.body`).
    let body: String
    /// Its author's login, for VoiceOver.
    let author: String
    let canEdit: Bool
    let canDelete: Bool
    /// Where Quote reply puts its text (`PRGeneralOptions.quote`); nil: no Quote reply.
    let quote: PRQuoteTarget?
    /// What the menu offers on the comment's suggested change (`PRGeneralOptions.suggestions`); nil: nothing.
    var suggestion: PRCommentSuggestion?
    /// Apply suggestion is a button under the body with "Add suggestion to batch" (`csugg-<key>`,
    /// `PRGeneralOptions.suggestionButtons`), not in the "…" menu.
    var suggestionButtons = false
    /// Hide (with a reason) or Unhide in the menu (`PRGeneralOptions.hideReasons`); nil: neither.
    var hide: PRCommentHide?
    /// The item's own description, not a comment (`init(description:user:)`): Edit only, saved with
    /// `HostingProvider.editDescription`.
    var isDescription = false
    /// Copy Markdown in the menu: the raw `body` to the pasteboard (`PRGeneralOptions.copyMarkdown`, a comment with
    /// text; never the description, whose lone Edit stays a pencil).
    var copyMarkdown = false

    /// `g<id>` for a general comment, `r<id>` for a review comment: the two id spaces apart, digits after the letter,
    /// as the page's slot ids are; `d` for the description (`cpen-d`, `cmenu-d`, `cedit-d`).
    var key: String { isDescription ? "d" : "\(kind == .general ? "g" : "r")\(id)" }
    /// What its Edit says it edits, for help and VoiceOver.
    var subject: String { isDescription ? "the description" : "\(author)'s comment" }
    var ref: HostedCommentRef { HostedCommentRef(kind: kind, id: id, hostKey: hostKey) }
    /// A comment of the viewer's pending review: Edit and Delete go through the host's pending calls
    /// (`HostingProvider.editPendingComment`, `deletePendingComment`), never the comment endpoints.
    var isPending: Bool { kind == .review && !isDescription && PRPlaceholderID.isPending(id) }

    /// What `options` offer on a comment with these rights, quoted into `quote` (nil: the viewer cannot reply to it),
    /// with `suggestion` on its suggested change and `hide` on hiding it; nil when neither Edit, Delete, Quote reply,
    /// Copy Markdown, a suggestion's item nor Hide or Unhide. A comment without text has no Quote reply or Copy
    /// Markdown. An optimistic comment has none, nor a pending one unless `options` give pending comments their chrome
    /// (`pendingComments`).
    nonisolated init?(
        _ kind: HostedCommentRef.Kind, id: Int, hostKey: String?, body: String?, user: HostedUser?, canEdit: Bool,
        canDelete: Bool, quote: PRQuoteTarget? = nil, suggestion: PRCommentSuggestion? = nil,
        hide: PRCommentHide? = nil, options: PRGeneralOptions
    ) {
        guard !PRPlaceholderID.isOptimistic(id), options.pendingComments || !PRPlaceholderID.isPending(id) else {
            return nil
        }
        let edit = options.edit && canEdit, delete = options.delete && canDelete
        let hasText = body.map { !$0.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty } ?? false
        let quote = options.quote && hasText ? quote : nil
        let copy = options.copyMarkdown && hasText
        guard edit || delete || quote != nil || copy || suggestion != nil || hide != nil else { return nil }
        copyMarkdown = copy
        self.suggestion = suggestion
        self.hide = hide
        self.kind = kind
        self.id = id
        self.hostKey = hostKey
        self.body = body ?? ""
        author = user?.login ?? "ghost"
        self.canEdit = edit
        self.canDelete = delete
        self.quote = quote
    }

    /// The description of an item by `user`, edited from its raw markdown `body` (the host's, never its HTML).
    nonisolated init(description body: String?, user: HostedUser?) {
        kind = .general
        id = 0
        hostKey = nil
        self.body = body ?? ""
        author = user?.login ?? "ghost"
        canEdit = true
        canDelete = false
        quote = nil
        isDescription = true
    }
}

/// Where a comment's Quote reply puts its text: its review thread's reply box (`reply-<id>`), its general thread's
/// (`greply-<root>`), or the page's comment box (a general comment without a reply box).
enum PRQuoteTarget: Equatable, Sendable {
    case thread(Int)
    case general(root: Int)
    case composer

    /// The box's key in `PRGeneralThreadModel.quoteFocus`: its slot id, or `composer`.
    var focusKey: String {
        switch self {
        case .thread(let id): "reply-\(id)"
        case .general(let root): "greply-\(root)"
        case .composer: "composer"
        }
    }

    /// `draft` with `body` (the comment's raw markdown) quoted after it: `> ` before every line (`>` alone on an empty
    /// one), then a blank line for the reply; after a blank line when `draft` has text.
    static func appending(_ body: String, to draft: String) -> String {
        let lines = body.trimmingCharacters(in: .newlines)
            .split(omittingEmptySubsequences: false, whereSeparator: \.isNewline)
        let quoted = lines.map { $0.isEmpty ? ">" : "> " + $0 }.joined(separator: "\n") + "\n\n"
        let kept = draft.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
            ? "" : draft.replacingOccurrences(of: "\\s+$", with: "", options: .regularExpression) + "\n\n"
        return kept + quoted
    }
}

/// What a review comment's "…" menu offers on its suggested change: Apply suggestion on the host's suggestion `id`
/// (GitLab's apply endpoint), or "Apply on <host>", which opens the comment's page `url` (GitHub has no apply API).
enum PRCommentSuggestion: Equatable, Sendable {
    case apply(id: Int)
    case open(url: String)

    /// What `options` offer on `comment`: Apply suggestion on its first appliable, unapplied suggestion that shows as
    /// the host will commit it (`SuggestionGate`), Apply on <host> when it has some but none does; or Apply on <host> on
    /// a comment whose raw body holds a suggestion block and that has a page; nil otherwise.
    nonisolated init?(_ comment: HostedReviewComment, options: PRGeneralOptions) {
        switch options.suggestions {
        case .apply?:
            let open = comment.suggestions.indices.filter {
                comment.suggestions[$0].appliable && !comment.suggestions[$0].applied
            }
            if let index = open.first(where: { SuggestionGate.mayApply(comment, at: $0) }) {
                self = .apply(id: comment.suggestions[index].id)
            } else if !open.isEmpty, let url = comment.htmlURL, url.lowercased().hasPrefix("https://") {
                self = .open(url: url)
            } else {
                return nil
            }
        case .open?:
            guard let url = comment.htmlURL, let body = comment.body, !MarkdownHTML.suggestions(in: body).isEmpty
            else { return nil }
            self = .open(url: url)
        case nil:
            return nil
        }
    }

    /// Whether `options` show `comment`'s suggestions as applied (an "Applied" capsule in its header): every one the
    /// host lists is.
    nonisolated static func isApplied(_ comment: HostedReviewComment, options: PRGeneralOptions) -> Bool {
        options.suggestions == .apply && !comment.suggestions.isEmpty && comment.suggestions.allSatisfy(\.applied)
    }
}

/// What a host-like page offers on suggested changes (`PRGeneralOptions.suggestions`): applying them through the API
/// (`applySuggestions`), or only opening the comment on the host (`suggestions` without it).
enum PRSuggestionMenu: Sendable {
    case apply, open
}

/// What a comment's "…" menu offers on hiding it on the host for everyone (`PRGeneralOptions.hideReasons`): Hide with
/// one of the host's reasons, where the viewer may and it is shown, or Unhide, where they may and it is hidden.
enum PRCommentHide: Equatable, Sendable {
    case hide(reasons: [String])
    case unhide

    /// What `options` offer on a comment hidden or not (`isMinimized`) with these rights; nil without hiding (another
    /// host, `PRPageLayout.default`) or without the right.
    nonisolated init?(isMinimized: Bool, canMinimize: Bool, canUnminimize: Bool, options: PRGeneralOptions) {
        guard !options.hideReasons.isEmpty else { return nil }
        if isMinimized {
            guard canUnminimize else { return nil }
            self = .unhide
        } else {
            guard canMinimize else { return nil }
            self = .hide(reasons: options.hideReasons)
        }
    }
}

/// The words of a hidden comment's reason, read back (`HostedComment.minimizedReason`: GitHub's `outdated`,
/// `off-topic`, `low-quality`…) or offered by Hide (`HostingProvider.hideReasons`: GitHub's `OUTDATED`,
/// `LOW_QUALITY`…), from a fixed table: the host's string itself never reaches the page or a menu.
enum PRHiddenReason {
    private nonisolated static let words = [
        "abuse": "abuse", "off-topic": "off-topic", "outdated": "outdated", "resolved": "resolved",
        "duplicate": "duplicate", "spam": "spam", "low-quality": "low quality",
    ]

    /// A host value in the read-back form: lowercase, `-` for `_` (`OFF_TOPIC` is `off-topic`).
    nonisolated static func readBack(_ reason: String) -> String {
        reason.lowercased().replacingOccurrences(of: "_", with: "-")
    }

    /// "outdated", "low quality"; nil for no reason or one outside the table.
    nonisolated static func words(_ reason: String?) -> String? {
        reason.flatMap { words[readBack($0)] }
    }

    /// The page's header line: "This comment was hidden as outdated", or "This comment was hidden" without known
    /// words.
    nonisolated static func sentence(_ reason: String?) -> String {
        words(reason).map { "This comment was hidden as \($0)" } ?? "This comment was hidden"
    }

    /// Files changed's note after the author: "hidden as outdated", or "hidden".
    nonisolated static func note(_ reason: String?) -> String {
        words(reason).map { "hidden as \($0)" } ?? "hidden"
    }

    /// Hide's menu item for a reason: "Outdated", "Low quality"; nil outside the table (not offered).
    nonisolated static func title(_ reason: String) -> String? {
        words(reason).map { $0.prefix(1).uppercased() + $0.dropFirst() }
    }
}

/// A general (non-inline) thread's root on the page, with what its reply row offers.
struct PRGeneralThread: Sendable {
    let root: HostedComment
    /// The host resolves general threads (`resolveGeneralThreads`) and this root may be: its row offers Resolve, its
    /// header a chevron.
    let resolvable: Bool
    /// The Activity page's rule (`PRActivityPage.collapsesReplies`): true when its replies fold under a summary
    /// (collapsed unless expanded), false when it has none to fold (never collapsed: its reply row, with Resolve,
    /// stays); nil keeps today's rule.
    var foldsReplies: Bool? = nil

    var isResolved: Bool { resolvable && root.resolved == true }
}

/// What a page offers on its general threads (the host's `generalReplies` and `resolveGeneralThreads`), and the
/// resolved ones the user expanded or collapsed (`expanded`, by root comment id), and on every comment (the host's
/// `editComments` and `deleteComments`, and its reaction kinds where it has `reactions`). None by default.
struct PRGeneralOptions: Sendable {
    var replies = false
    var resolve = false
    var expanded: [Int: Bool] = [:]
    var edit = false
    var delete = false
    /// The kinds the viewer may add, in the host's order; empty without `reactions` (no reaction row at all).
    var reactions: [String] = []
    /// Quote reply on every comment the viewer may reply to (a host-like layout, never `PRPageLayout.default`).
    var quote = false
    /// Edit on the description, where the viewer may (`PRTimeline.mayEditDescription`): the host's `editDescription`
    /// on a host-like layout, never `PRPageLayout.default`.
    var editDescription = false
    /// The suggested changes' menu item (`PRCommentSuggestion`) and "Applied" capsule: the host's `applySuggestions`
    /// (`apply`) or `suggestions` (`open`) on a host-like layout, never `PRPageLayout.default`; nil: none.
    var suggestions: PRSuggestionMenu?
    /// The reasons Hide offers (`HostingProvider.hideReasons`, the host's `hideComments` on a host-like layout, never
    /// `PRPageLayout.default`); empty: no Hide or Unhide, and a comment hidden on the host shows as any other.
    var hideReasons: [String] = []
    /// Each reply row's buttons on a line of their own under its box (a host-like layout, never
    /// `PRPageLayout.default`, whose rows keep the buttons beside the box in a wide slot).
    var stackedReplies = false
    /// A comment whose "…" menu would hold Edit alone gets the Edit pencil instead (a host-like layout, never
    /// `PRPageLayout.default`).
    var editAloneAsIcon = false
    /// A comment's reaction chips sit in its header, before the add button, instead of on a row under its body (a
    /// host-like layout, never `PRPageLayout.default`; user, 2026-11-25).
    var reactionsInHeader = false
    /// Apply suggestion and "Add suggestion to batch" as buttons under a comment's body (GitLab's, where the host
    /// applies them: `suggestions == .apply`; user, 2026-11-25), not in its "…" menu.
    var suggestionButtons = false
    /// Copy Markdown in each comment's "…" menu (a host-like layout with a menu, never `PRPageLayout.default` nor
    /// Azure DevOps's icons, `headerDelete`).
    var copyMarkdown = false
    /// The viewer's pending comments (`HostedReviewComment.isPending`) get the others' chrome: Edit and Delete through
    /// the host's pending calls (`editPendingComments`), reactions where the host lets them react
    /// (`viewerCanReact`), Quote reply where their thread has a reply box, and Copy Markdown (a host-like layout,
    /// never `PRPageLayout.default`). Without it they have none: a write would send a draft's id to the comment
    /// endpoints.
    var pendingComments = false
    /// A thread of the pending review whose thread state the host gives gets its reply row, the reply going into the
    /// pending review (`HostingProvider.routesThroughPendingReview`: GitHub's; GitLab's page has no reply box on a
    /// draft).
    var pendingReplies = false
    /// The threads the viewer started in their pending review come first, right under the description (and the
    /// Comments card's comment box), as on the host's page (a host-like layout, never `PRPageLayout.default`).
    var pendingFirst = false

    init(replies: Bool = false, resolve: Bool = false, expanded: [Int: Bool] = [:], edit: Bool = false,
         delete: Bool = false, reactions: [String] = [], quote: Bool = false, editDescription: Bool = false) {
        self.replies = replies
        self.resolve = resolve
        self.expanded = expanded
        self.edit = edit
        self.delete = delete
        self.reactions = reactions
        self.quote = quote
        self.editDescription = editDescription
    }

    /// What `client` offers, with `expanded`.
    init(_ client: any HostingProvider, expanded: [Int: Bool]) {
        let capabilities = client.capabilities
        self.init(replies: capabilities.contains(.generalReplies),
                  resolve: capabilities.contains(.resolveGeneralThreads), expanded: expanded,
                  edit: capabilities.contains(.editComments), delete: capabilities.contains(.deleteComments),
                  reactions: capabilities.contains(.reactions) ? client.reactionKinds : [],
                  quote: PRPageLayout.for(client.kind) != .default,
                  editDescription: capabilities.contains(.editDescription) && PRPageLayout.for(client.kind) != .default)
        if PRPageLayout.for(client.kind) != .default {
            stackedReplies = true
            editAloneAsIcon = true
            reactionsInHeader = true
            copyMarkdown = !PRPageLayout.for(client.kind).headerDelete
            pendingComments = capabilities.contains(.editPendingComments)
            pendingReplies = pendingComments && client.routesThroughPendingReview
            pendingFirst = true
            suggestions = capabilities.contains(.applySuggestions) ? .apply
                : capabilities.contains(.suggestions) ? .open : nil
            if capabilities.contains(.hideComments) { hideReasons = client.hideReasons }
            suggestionButtons = suggestions == .apply
        }
    }
}

/// A comment action of the Conversation page, on a pull request or an issue (`PullRequestAction.general`,
/// `IssueAction.general`): a general thread's reply or resolve, an edit or delete of the viewer's own comment
/// (general or inline), or the viewer's reaction added to or removed from any comment.
enum PRGeneralAction: Equatable, Sendable {
    /// `root`: the thread's root comment, which the reply goes under.
    case reply(root: HostedComment, body: String)
    case resolve(root: HostedComment, resolved: Bool)
    /// `body`: the new raw markdown.
    case edit(PRCommentTarget, body: String)
    case delete(PRCommentTarget)
    /// `kind`: the host's name of the reaction; `add` false removes the viewer's.
    case react(PRReactionTarget, kind: String, add: Bool)
    /// Hides the comment on the host for everyone; `reason`: one of the host's (`HostingProvider.hideReasons`).
    case hide(PRCommentTarget, reason: String)
    case unhide(PRCommentTarget)

    /// What the host's write takes: the root, a general comment, with its host key (GitLab's discussion id), or the
    /// edited, deleted or reacted comment.
    var ref: HostedCommentRef {
        switch self {
        case .reply(let root, _), .resolve(let root, _):
            HostedCommentRef(kind: .general, id: root.id, hostKey: root.hostKey)
        case .edit(let target, _), .delete(let target), .hide(let target, _), .unhide(let target): target.ref
        case .react(let target, _, _): target.ref
        }
    }

    var progressTitle: String {
        switch self {
        case .reply: "Replying…"
        case .resolve(_, let resolved): resolved ? "Resolving…" : "Unresolving…"
        case .edit(let target, _): target.isDescription ? "Saving the description…" : "Saving the comment…"
        case .delete: "Deleting the comment…"
        case .react(_, _, let add): add ? "Adding the reaction…" : "Removing the reaction…"
        case .hide: "Hiding the comment…"
        case .unhide: "Unhiding the comment…"
        }
    }

    var failureTitle: String {
        switch self {
        case .reply: "The reply was not posted"
        case .resolve(_, let resolved): resolved ? "Resolve failed" : "Unresolve failed"
        case .edit(let target, _): target.isDescription ? "The description was not saved" : "The comment was not saved"
        case .delete: "The comment was not deleted"
        case .react(_, _, let add): add ? "The reaction was not added" : "The reaction was not removed"
        case .hide: "The comment was not hidden"
        case .unhide: "The comment was not unhidden"
        }
    }

    /// The failure's title when another item shows by the time it returns: it names `number` (`#12`, `!12`).
    func failureTitle(of number: String) -> String {
        switch self {
        case .reply: "The reply on \(number) was not posted"
        case .resolve(_, let resolved): resolved ? "Resolve on \(number) failed" : "Unresolve on \(number) failed"
        case .edit(let target, _):
            target.isDescription ? "The description of \(number) was not saved"
                : "The comment on \(number) was not saved"
        case .delete: "The comment on \(number) was not deleted"
        case .react(_, _, let add): add ? "The reaction on \(number) was not added"
            : "The reaction on \(number) was not removed"
        case .hide: "The comment on \(number) was not hidden"
        case .unhide: "The comment on \(number) was not unhidden"
        }
    }

    /// The timing log's word (`content pr 1 action greply ok`): the user's step for an edit (Save) or a delete (the
    /// confirmation), as the DEBUG launch actions name them.
    var timingName: String {
        switch self {
        case .reply: "greply"
        case .resolve(_, let resolved): resolved ? "gresolve" : "gunresolve"
        case .edit(let target, _):
            target.isDescription ? "edit-description" : target.isPending ? "pending-edit" : "edit-save"
        case .delete(let target): target.isPending ? "pending-delete" : "delete-confirm"
        case .react(let target, _, _): target.isPending ? "pending-react" : "react"
        case .hide: "hide"
        case .unhide: "unhide"
        }
    }

    /// Runs it on `item` (off the main actor, in the detail's `run`).
    func run(_ client: any HostingProvider, on item: HostedItem, in repository: HostedRepository) async throws {
        switch self {
        case .reply(_, let body): _ = try await client.reply(toGeneral: ref, on: item, in: repository, body: body)
        case .resolve(_, let resolved):
            _ = try await client.setGeneralThread(ref, on: item, in: repository, resolved: resolved)
        case .edit(let target, let body) where target.isDescription:
            try await client.editDescription(of: item, in: repository, body: body)
        // A pending comment's own calls (GitHub's GraphQL by node id, GitLab's draft notes): its id is no comment id.
        case .edit(let target, let body) where target.isPending:
            try await client.editPendingComment(ref, on: try Self.pullRequest(item), in: repository, body: body)
        case .delete(let target) where target.isPending:
            try await client.deletePendingComment(ref, on: try Self.pullRequest(item), in: repository)
        case .edit(_, let body): try await client.editComment(ref, on: item, in: repository, body: body)
        case .delete: try await client.deleteComment(ref, on: item, in: repository)
        case .react(_, let kind, true): try await client.addReaction(kind, to: ref, on: item, in: repository)
        case .react(_, let kind, false): try await client.removeReaction(kind, from: ref, on: item, in: repository)
        case .hide(_, let reason): try await client.hideComment(ref, on: item, in: repository, reason: reason)
        case .unhide: try await client.unhideComment(ref, on: item, in: repository)
        }
    }

    /// A pending comment's pull request number; an issue has no pending review.
    private static func pullRequest(_ item: HostedItem) throws -> Int {
        guard case .pullRequest(let number) = item else {
            throw HostingError.validationFailed(message: "an issue has no pending review")
        }
        return number
    }

    /// `message` (the error's text), and when GitHub refused a reaction, which permission a fine-grained token needs
    /// for it: Issues on a conversation comment (GitHub lists it there, not under Pull requests), Pull requests on a
    /// review comment (GitHub's fine-grained permission tables). The reaction is a GraphQL mutation, so the refusal may
    /// come as a 403 or as a GraphQL error naming the token's access. Another action, host or error: `message` alone.
    static func withPermissionHint(
        _ message: String, for action: PRGeneralAction, error: any Error, kind: HostingKind
    ) -> String {
        guard case .react(let target, _, _) = action, kind == .github else { return message }
        let refused = switch error {
        case HostingError.forbidden: true
        case HostingError.graphQL(let message):
            message.localizedCaseInsensitiveContains("not accessible")
                || message.localizedCaseInsensitiveContains("permission")
        default: false
        }
        guard refused else { return message }
        let permission = target.kind == .general ? "Issues" : "Pull requests"
        return message + (message.hasSuffix(".") ? " " : ". ")
            + "A fine-grained token needs the \(permission) permission (read and write) to react to this comment."
    }
}

#if DEBUG
extension PRGeneralAction {
    /// DEBUG `-HistqPRAction` or `-HistqIssueAction` `greply` (posts "stub reply" to the first general thread),
    /// `gresolve` (resolves the first resolvable one), `edit-save` (saves "edited" into the first own comment),
    /// `edit-description` (saves "Edited description" as the description, where the page offers its Edit),
    /// `react` (adds a reaction to the first comment with reactions; with one kind, toggles it as the like button
    /// does) or `react-new` (the first reaction of the first comment with none, whose row then comes in; both
    /// `launchReaction`), `hide` (hides the first comment offering Hide as outdated) or `unhide` (shows the first one
    /// offering Unhide again), `pending-edit` (saves "QA edited pending comment" into the first pending comment
    /// offering Edit), `pending-delete` (deletes the first one offering Delete, no confirmation) or `pending-react` (the
    /// first of the host's kinds the viewer has not given the first pending comment with reactions): the first root
    /// of `comments`, as the host
    /// listed them, or the first comment `page` offers Edit on (`launchTarget`); nil when none fits. `delete-confirm`
    /// goes through the confirmation (`launchDelete`).
    static func launchAction(
        _ name: String, in comments: [HostedComment], reviewComments: [HostedReviewComment] = [],
        page: PRTimelineHTML
    ) -> PRGeneralAction? {
        let roots = comments.filter { $0.parentID == nil }
        let target = launchTarget(name, in: comments, reviewComments: reviewComments, page: page)
        return switch name {
        case "greply": roots.first.map { .reply(root: $0, body: "stub reply") }
        case "gresolve": roots.first { $0.resolvable == true }.map { .resolve(root: $0, resolved: true) }
        case "edit-save": target.map { .edit($0, body: "edited") }
        // The description's Edit, offered where the viewer may (the page's `cpen-d`/`cmenu-d`/card title).
        case "edit-description": page.comments["d"].map { .edit($0, body: "Edited description") }
        case "react", "react-new":
            launchReaction(in: comments, reviewComments: reviewComments, page: page, hasRow: name == "react")
        // The first comment the page offers Hide on, hidden as outdated, or Unhide on, shown again.
        case "hide", "unhide":
            (comments.map { "g\($0.id)" } + reviewComments.map { "r\($0.id)" }).lazy.compactMap { page.comments[$0] }
                .compactMap { target -> PRGeneralAction? in
                    switch target.hide {
                    case .hide?: name == "hide" ? .hide(target, reason: "OUTDATED") : nil
                    case .unhide?: name == "unhide" ? .unhide(target) : nil
                    case nil: nil
                    }
                }.first
        // The viewer's pending comments (`-HistqStubPageSeed YES` seeds one on GitHub and GitLab), as the page offers
        // their chrome.
        case "pending-edit", "pending-delete":
            reviewComments.filter(\.isPending).lazy.compactMap { page.comments["r\($0.id)"] }
                .first { name == "pending-edit" ? $0.canEdit : $0.canDelete }
                .map { name == "pending-edit" ? .edit($0, body: "QA edited pending comment") : .delete($0) }
        case "pending-react":
            reviewComments.filter(\.isPending).lazy.compactMap { page.reactions["r\($0.id)"] }.first
                .flatMap { target in
                    let mine = Set(target.reactions.filter(\.viewerReacted).map(\.kind))
                    return page.reactionKinds.first { !mine.contains($0) }.map { .react(target, kind: $0, add: true) }
                }
        default: nil
        }
    }

    /// DEBUG `react` and `react-new`: the first comment with (`hasRow`) or without a reaction row (general comments as
    /// the host listed them, then review comments) gets the first of the host's kinds the viewer has not given it yet
    /// (on every stub the viewer already gave the first comment the first kind, which adding would only count twice);
    /// nil when none fits.
    private static func launchReaction(
        in comments: [HostedComment], reviewComments: [HostedReviewComment], page: PRTimelineHTML, hasRow: Bool
    ) -> PRGeneralAction? {
        let keys = comments.map { "g\($0.id)" } + reviewComments.map { "r\($0.id)" }
        guard let target = keys.lazy.compactMap({ page.reactions[$0] }).first(where: { $0.hasRow == hasRow })
        else { return nil }
        let mine = Set(target.reactions.filter(\.viewerReacted).map(\.kind))
        // One kind (`PRLikeButton`): as its click, a toggle, so `react` on a liked comment removes the like.
        if page.reactionKinds.count == 1, let kind = page.reactionKinds.first {
            return .react(target, kind: kind, add: !mine.contains(kind))
        }
        return page.reactionKinds.first { !mine.contains($0) }.map { .react(target, kind: $0, add: true) }
    }

    /// The comment the DEBUG launch action `name` (`edit`, `edit-save`, `delete`, `delete-confirm`) acts on: the first
    /// one `page` offers Edit (`edit…`) or Delete (`delete…`) on, general comments as the host listed them, then
    /// review comments; nil for another name or when none fits.
    static func launchTarget(
        _ name: String, in comments: [HostedComment], reviewComments: [HostedReviewComment] = [],
        page: PRTimelineHTML
    ) -> PRCommentTarget? {
        let editing = name.hasPrefix("edit")
        guard editing || name.hasPrefix("delete") else { return nil }
        let keys = comments.map { "g\($0.id)" } + reviewComments.map { "r\($0.id)" }
        return keys.lazy.compactMap { page.comments[$0] }.first { editing ? $0.canEdit : $0.canDelete }
    }
}

extension PRGeneralThreadModel {
    /// DEBUG `-HistqPRAction quote` / `-HistqIssueAction quote`: Quote reply on the first thread's first comment (the
    /// first general root's when it has a thread reply box, else the first review thread's, else the first general
    /// root's into the comment box, as the host listed them), logged `<kind> <number> action quote ok <the box's first
    /// line>` (60 characters at most), or `failed <reason>`.
    func launchQuote(
        in comments: [HostedComment], threads: [HostedReviewThread] = [], page: PRTimelineHTML, kind: String,
        number: Int
    ) {
        let general = comments.first { $0.parentID == nil }.map { "g\($0.id)" }
        let hasBox = general.flatMap { page.comments[$0]?.quote }.map { $0 != .composer } ?? false
        let key = hasBox ? general : threads.first?.comments.first.map { "r\($0.id)" } ?? general
        guard let key else { return UITiming.content("\(kind) \(number) action quote failed no comment") }
        guard let target = page.comments[key], target.quote != nil else {
            return UITiming.content("\(kind) \(number) action quote failed no quote reply on \(key)")
        }
        guard let text = quote(target) else {
            return UITiming.content("\(kind) \(number) action quote failed no box for \(key)")
        }
        let line = text.split(separator: "\n", omittingEmptySubsequences: false).first.map(String.init) ?? ""
        UITiming.content("\(kind) \(number) action quote ok \(line.prefix(60))")
    }
}

/// DEBUG `-HistqActionAfterShown YES` (stub runs only): a launch action (`-HistqPRAction`, `-HistqIssueAction`) waits
/// until the first timeline page is shown and measured (its `conversation html` line), as a real click does; without
/// it, the action runs as soon as the detail loads, before its page is shown.
@MainActor
enum PRLaunchActionGate {
    private static let waitsForPage = GitHubStub.isEnabled && AppState.launchFlag("-HistqActionAfterShown") == "YES"
    private static var pageShown = false
    private static var pending: [@MainActor () -> Void] = []

    static func run(_ action: @escaping @MainActor () -> Void) {
        guard waitsForPage, !pageShown else { return action() }
        pending.append(action)
    }

    /// A timeline page was shown: the waiting actions run, and the column scrolls once to `-HistqPRScrollTo`'s card.
    static func pageDidShow() {
        pageShown = true
        let actions = pending
        pending = []
        actions.forEach { $0() }
        scrollIfAsked()
    }

    /// DEBUG `-HistqPRScrollTo merge|activity` (stub launches only): the card the conversation column scrolls to on the
    /// next main-queue turn after the first page shows (its new height applied by then), and again a second later, so
    /// a shot can show content below the fold. A card the column has not registered is logged `scroll-to <target> missing`.
    private static let scrollTarget = GitHubStub.isEnabled ? AppState.launchFlag("-HistqPRScrollTo") : nil
    private static var scrolled = false
    private static var scroller: (ids: Set<String>, scroll: @MainActor (String) -> Void)?

    /// The conversation column's scroll ids (`PRConversationTab.mergeID`, `.activityID`) and how it scrolls to one.
    static func registerScroller(ids: Set<String>, scroll: @escaping @MainActor (String) -> Void) {
        scroller = (ids, scroll)
    }

    private static func scrollIfAsked() {
        guard let target = scrollTarget, !scrolled else { return }
        scrolled = true
        DispatchQueue.main.async {
            guard let scroller, scroller.ids.contains(target) else {
                return UITiming.content("scroll-to \(target) missing")
            }
            scroller.scroll(target)
            UITiming.content("scroll-to \(target)")
            // Once more a second later: a card above it (the merge box, as its checks arrive) may have grown since.
            DispatchQueue.main.asyncAfter(deadline: .now() + 1) { scroller.scroll(target) }
        }
    }
}
#endif

/// The detail a page's general threads act through: the pull request's or the issue's model.
@MainActor
protocol PRGeneralThreadModel: AnyObject {
    /// Each general thread's reply box, by its root comment id (an id space apart from the review threads').
    var generalReplyDrafts: [Int: String] { get set }
    /// The general threads the user expanded (true) or collapsed (false) against their default, by root comment id.
    var generalExpanded: [Int: Bool] { get set }
    /// The comments shown with their in-place editor, by `PRCommentTarget.key`: the page reads only this, so a
    /// keystroke in an editor (`commentEditDrafts`) updates the editor, not the page.
    var editingComments: Set<String> { get set }
    /// Each open editor's text, by `PRCommentTarget.key`.
    var commentEditDrafts: [String: String] { get set }
    /// The comments hidden on the host whose text the user showed here (their Show toggle), by
    /// `PRCommentTarget.key`; the host still hides them.
    var revealedComments: Set<String> { get set }
    /// The box a Quote reply filled (`PRQuoteTarget.focusKey`), until it shows and takes the focus: a thread it
    /// expanded draws its reply row only once the page is measured again.
    var quoteFocus: String? { get set }
    #if DEBUG
    /// DEBUG `-HistqPRAction`/`-HistqIssueAction` `delete` (`confirm` false) or `delete-confirm` (true): the comment
    /// whose delete confirmation the page opens (it holds the window's modal), and confirms when `confirm`.
    var launchDelete: (target: PRCommentTarget, confirm: Bool)? { get set }
    #endif
    /// Whether an action (any) runs on item `number`.
    func isBusy(_ number: Int) -> Bool
    /// The general thread action running on item `number`, if the running one is one.
    func runningGeneral(on number: Int) -> PRGeneralAction?
    func perform(_ action: PRGeneralAction, on number: Int, github: HostingStore)
    /// Quote reply on `target` (no network): its thread expanded, its text quoted into the reply box or the comment
    /// box (`PRQuoteTarget.appending`), which takes the focus; returns that box's text, nil when it has none here.
    @discardableResult func quote(_ target: PRCommentTarget) -> String?
    /// Apply suggestion in a review comment's menu (`PRCommentSuggestion.apply`): the pull request's; nothing on an
    /// issue.
    func applySuggestion(_ target: PRCommentTarget, on number: Int, github: HostingStore)
}

extension PRGeneralThreadModel {
    /// An issue has no suggested changes.
    func applySuggestion(_ target: PRCommentTarget, on number: Int, github: HostingStore) {}

    /// Edit in a comment's menu: its editor opens in place of its body, holding its raw markdown.
    func beginEdit(_ target: PRCommentTarget) {
        commentEditDrafts[target.key] = target.body
        editingComments.insert(target.key)
    }

    /// Cancel in the editor: it closes, its text goes. Save closes it only (the edit then shows on the page at once):
    /// its text goes once the write is in (`savedEdit`), or the editor opens again with it (`reopenEdit`).
    func endEdit(_ key: String) {
        editingComments.remove(key)
        commentEditDrafts[key] = nil
    }

    /// A saved edit is in: its text goes, unless the user opened the editor again meanwhile.
    func savedEdit(_ key: String) {
        if !editingComments.contains(key) { commentEditDrafts[key] = nil }
    }

    /// A saved edit failed: its editor opens again with `body`, the text the user saved (one the user opened again
    /// meanwhile keeps its text).
    func reopenEdit(_ key: String, body: String) {
        guard editingComments.insert(key).inserted else { return }
        commentEditDrafts[key] = body
    }
}

extension PRTimeline {
    /// How many levels replies indent at most; deeper ones stay at the last level.
    private nonisolated static let maxReplyDepth = 4

    /// Whether the viewer may edit an item's description: as the host says (`viewerCanEditDescription`), else only
    /// its author (the viewer `viewerID`, nil when unknown: no Edit).
    nonisolated static func mayEditDescription(_ hostSays: Bool?, author: HostedUser?, viewerID: Int?) -> Bool {
        hostSays ?? (viewerID != nil && author?.id == viewerID)
    }
    /// Between the description and the comments on a page with `commentFilter` (`PRTimelineHTML.split`).
    nonisolated static let commentsMarker = "<!--histq-comments-->"

    /// The page: the description (`author` did `action` on `date`, its `html` or else its `markdown`), then the
    /// comments, reviews and threads of no shown review oldest first (`HostedTimelineOrder`), each review with its
    /// threads, each general comment with its replies indented under it. A commented review GitHub only made to hold
    /// replies to other reviews' threads, with no text of its own, is hidden as on GitHub.
    /// Threads are collapsed per `isCollapsed(_:expanded:)`. Where `general` offers it, each general root and its
    /// replies end with a reply row (`greply-<root>`), and a resolvable root has a chevron (`gchevron-<root>`) and
    /// collapses like a thread when resolved (`gthread-<root>`). Where `general` offers reactions, every comment (not
    /// the description or a review's body) has an add-reaction button in its header (`cadd-<key>`), and one with
    /// reactions a row of chips after its body (`creact-<key>`). An issue's page has no
    /// reviews and no threads. Dates are relative to `now`, the detail load's (`PRPageDates`), with the absolute date in
    /// the user's date format (Settings › Appearance, 24 h by default) as their tooltip. With `descriptionEditable`
    /// the description has an Edit (`PRCommentTarget` `d`, from `markdown`): GitHub's "…" menu in its header
    /// (`cmenu-d`), GitLab's pencil there (`cpen-d`), the card title's own on a description under its card's title
    /// (`splitsDescription`, no slot), and in each case the editor's slot right after its body (`cedit-d`).
    nonisolated static func page(
        author: HostedUser?, action: String, date: Date?, html: String?, markdown: String?,
        comments: [HostedComment], reviews: [HostedReview] = [], threads: Loadable<PRThreads> = .idle,
        expanded: [Int: Bool] = [:], general options: PRGeneralOptions = PRGeneralOptions(), now: Date,
        activity: PRActivityPage? = nil, roles pageRoles: [Int: String]? = nil, authorOnly: Bool = false,
        descriptionReactions: Bool = false, events pageEvents: [HostedTimelineEvent]? = nil,
        commentFilter: PRCommentFilter? = nil, viewerID: Int? = nil, pin: HostedIssueExtras.Pin? = nil,
        splitsDescription: Bool = false, descriptionEditable: Bool = false, excerptsPending: Bool = false
    ) -> PRTimelineHTML {
        // GitHub's "Comments" card (`commentFilter`), Bitbucket's Description and Activity cards (`splitsDescription`):
        // the description's own page, then the rest's.
        let splits = commentFilter != nil || splitsDescription
        let dates = PRPageDates(now: now)
        // The badges' roles: the Activity's (GitLab), else the page's (GitHub's `author_association`); nil draws none.
        let roles = activity?.roles ?? pageRoles
        let folds = activity?.collapsesReplies ?? false
        var avatars: [String: HostedUser] = [:]
        var general: [Int: PRGeneralThread] = [:]
        var targets: [String: PRCommentTarget] = [:]
        var reactionTargets: [String: PRReactionTarget] = [:]
        var hiddenKeys: Set<String> = []
        // The reply rows' slot: taller where the buttons go under the box (`stackedReplies`).
        let replyClass = options.stackedReplies ? "slot-reply stack" : "slot-reply"

        /// A comment hidden on the host, where `options` show it collapsed (`hideReasons`): its key (`g<id>`, `r<id>`,
        /// kept for its Show toggle `cshow-<key>`) and its header line; nil otherwise.
        func hidden(_ kind: HostedCommentRef.Kind, id: Int, _ isMinimized: Bool, reason: String?)
            -> (key: String, note: String)?
        {
            guard isMinimized, !options.hideReasons.isEmpty, !PRPlaceholderID.isPlaceholder(id) else { return nil }
            let key = "\(kind == .general ? "g" : "r")\(id)"
            hiddenKeys.insert(key)
            let sentence = HostedHTML.escape(PRHiddenReason.sentence(reason))
            return (key, "<span class=\"hidden-as\" title=\"\(sentence)\">\(sentence)</span>")
        }

        /// The comment's menu and editor target when `options` offer Edit or Delete on it, kept for the overlays.
        func target(_ target: PRCommentTarget?) -> PRCommentTarget? {
            if let target { targets[target.key] = target }
            return target
        }

        /// The comment's reaction row's slot, after its body and editor: only when it has reactions. Its key is `g`
        /// or `r` and an integer id, the format the measuring script accepts.
        func reactionSlot(_ target: PRReactionTarget?) -> String {
            // One kind (Azure DevOps's like): its count is on the header's like button, no row.
            // In the header instead (`reactionsInHeader`, `head`).
            guard let target, target.hasRow, options.reactions.count != 1, !options.reactionsInHeader else { return "" }
            return "<div class=\"slot-react\" data-slot=\"creact-\(target.key)\"></div>"
        }

        /// The suggestion buttons' slot under the body (`suggestionButtons`), for a comment with a suggestion the
        /// host can apply; its target then keeps Apply suggestion out of the menu. Its key is `r` and an integer id,
        /// the format the measuring script accepts.
        func suggestionSlot(_ target: PRCommentTarget?) -> String {
            guard options.suggestionButtons, let target, case .apply? = target.suggestion else { return "" }
            targets[target.key]?.suggestionButtons = true
            return "<div class=\"slot-sugg\" data-slot=\"csugg-\(target.key)\"></div>"
        }

        /// The in-place editor's slot, right after the comment's body (the stylesheet hides that body while the slot
        /// is open): hidden, and so not measured, until the patch opens it.
        func editSlot(_ target: PRCommentTarget?) -> String {
            target.flatMap { $0.canEdit || $0.canDelete ? $0 : nil }
                .map { "<div class=\"slot-edit\" data-slot=\"cedit-\($0.key)\"></div>" } ?? ""
        }

        /// A date: relative, the absolute one as its tooltip.
        func when(_ date: Date?) -> String {
            date.map {
                "<span class=\"date\" title=\"\(HostedHTML.escape(dates.absolute($0)))\">"
                    + "\(HostedHTML.escape(dates.relative($0)))</span>"
            } ?? ""
        }

        /// A header's content: the avatar slot, the login, what they did (none for a thread's comment), `extra` (a
        /// capsule), when, the add-reaction button's slot when `reactions` (kept for the overlays), and the "…" menu's
        /// slot when `menu` (the viewer's own comment). `named`: the account's name then its `@login` (GitLab's),
        /// instead of the login alone. `hidden`: a comment hidden on the host, its line after the date and its Show
        /// toggle's slot first in the buttons (outside `.body`, whose slots the measuring script skips).
        func head(
            _ slot: String, _ user: HostedUser?, action: String?, badge: String? = nil, extra: String = "", date: Date?,
            menu: PRCommentTarget? = nil, reactions: PRReactionTarget? = nil, named: Bool = false,
            hidden: (key: String, note: String)? = nil
        ) -> String {
            avatars[slot] = user
            let what = action.map { action in
                " " + (badge.map { "<span class=\"badge \($0)\">\(HostedHTML.escape(action))</span>" }
                    ?? HostedHTML.escape(action))
            } ?? ""
            let whenHTML = when(date) + (hidden?.note ?? "")
            // A key is `g` or `r` and an integer id: the format the measuring script accepts.
            let show = hidden.map { "<span class=\"slot-show\" data-slot=\"cshow-\($0.key)\"></span>" } ?? ""
            // An Edit icon in the header (`headerEdit`, GitLab's; the description's too): the "…" menu is left only
            // for Delete.
            // A menu that would hold Edit alone is its pencil instead (`editAloneAsIcon`, GitHub's description).
            let editAlone = options.editAloneAsIcon && menu.map {
                $0.canEdit && !$0.canDelete && $0.quote == nil && !$0.copyMarkdown && $0.suggestion == nil
                    && $0.hide == nil
            } == true
            let pen = (named || menu?.isDescription == true) && activity?.headerEdit == true || editAlone
                ? menu.flatMap { $0.canEdit ? $0 : nil } : nil
            let menuTarget = pen == nil ? menu
                : menu.flatMap {
                    $0.canDelete || $0.quote != nil || $0.copyMarkdown || $0.suggestion != nil || $0.hide != nil
                        ? $0 : nil
                }
            // Azure DevOps's icons (`headerDelete`): Quote reply and Delete side by side on the menu's slot, wider.
            let pair = activity?.headerDelete == true && menuTarget.map { $0.canDelete && $0.quote != nil } == true
            // A key is `g` or `r` and an integer id: the format the measuring script accepts.
            let menu = menuTarget.map {
                "<span class=\"slot-menu\(pair ? " pair" : "")\" data-slot=\"cmenu-\($0.key)\"></span>"
            } ?? ""
            let penHTML = pen.map { "<span class=\"slot-menu\" data-slot=\"cpen-\($0.key)\"></span>" } ?? ""
            if let reactions { reactionTargets[reactions.key] = reactions }
            // One kind: the slot holds a like button with its count (`like`, wider).
            let addClass = options.reactions.count == 1 ? "slot-add like" : "slot-add"
            let add = reactions.map { "<span class=\"\(addClass)\" data-slot=\"cadd-\($0.key)\"></span>" } ?? ""
            // The chips before the add button (`reactionsInHeader`), as wide as they draw; a key is `g` or `r` and an
            // integer id, the format the measuring script accepts.
            let chips = reactions.flatMap { target -> String? in
                guard options.reactionsInHeader, options.reactions.count != 1, target.hasRow else { return nil }
                return "<span class=\"slot-chips\" data-slot=\"creact-\(target.key)\" "
                    + "style=\"width: \(PRReactionTarget.chipsWidth(target.reactions))px\"></span>"
            } ?? ""
            // Slot ids are `avatar-d` or an integer id after a prefix, the formats the measuring script accepts
            // (`GitHubHTMLPage`); one made from a String would have to go through `HostedHTML.escape`.
            let who = named ? Self.named(user, handle: activity?.layout.handles ?? true)
                : "<b>\(HostedHTML.escape(user?.login ?? "ghost"))</b>"
            if commentFilter != nil, slot == "avatar-d" {
                // The description's own card (`commentsCard`): "Created by <login> <time>", no avatar, its "…" menu
                // (Edit) at the end.
                let created = "<span>Created by</span> \(who)"
                    + whenHTML.replacingOccurrences(of: "class=\"date\"", with: "class=\"date near\"")
                let tools = penHTML + menu
                // The description's own reactions in its header (`reactionsInHeader`): a slot filling the room up to
                // the buttons, its row at the trailing end (the item's reactions are not in the page, so it has no
                // width of its own and adding or removing one never changes the HTML).
                let itemChips = descriptionReactions && options.reactionsInHeader
                    ? "<span class=\"slot-chips fill\" data-slot=\"creact-d\"></span>" : ""
                return tools.isEmpty && itemChips.isEmpty ? created
                    : created + itemChips + "<span class=\"tools\">\(tools)</span>"
            }
            let start = "<span class=\"slot-avatar\" data-slot=\"\(slot)\"></span>\(who)\(what)\(extra)\(whenHTML)"
            if !named, activity == nil, roles != nil {
                // GitHub's header (a page without an Activity): the date by the words, the badges and buttons at the
                // end (`date near`).
                let near = "<span class=\"slot-avatar\" data-slot=\"\(slot)\"></span>\(who)\(what)\(extra)"
                    + whenHTML.replacingOccurrences(of: "class=\"date\"", with: "class=\"date near\"")
                let tools = badges(user) + show + chips + add + penHTML + menu
                return tools.isEmpty ? near : near + "<span class=\"tools\">\(tools)</span>"
            }
            guard named, activity?.headerEdit == true || roles != nil else {
                return start + show + chips + add + penHTML + menu
            }
            // GitLab's right-hand group: the badges, then the reaction, Edit and "…" buttons.
            let tools = badges(user) + show + chips + add + penHTML + menu
            return tools.isEmpty ? start : start + "<span class=\"tools\">\(tools)</span>"
        }

        /// A comment header's badges (`roles`): "Author" when `user` wrote the item, then their role (not with
        /// "Author" where `authorOnly`, GitHub's).
        func badges(_ user: HostedUser?) -> String {
            guard let roles, let user else { return "" }
            var html = ""
            let isAuthor = author.map { $0.id == user.id } ?? false
            if isAuthor { html += "<span class=\"role\">Author</span>" }
            if !(isAuthor && authorOnly), let role = roles[user.id] {
                html += "<span class=\"role\">\(HostedHTML.escape(role))</span>"
            }
            return html
        }

        /// The capsule of a comment of the viewer's pending review (`HostedReviewComment.isPending`): only they see it.
        /// Plain HTML in the header, outside `.body`, no slot of its own (the comment's menu and reaction slots are
        /// the others', `pendingComments`).
        let pendingCap = "<span class=\"cap pending\">Pending</span>"

        /// Whether a review thread has its reply row (and so a Quote reply target): every thread the host answered,
        /// and a thread of the pending review whose thread state the host gives, where a reply goes into the pending
        /// review (`pendingReplies`); never one the host has not answered yet (`PRPlaceholderID.isOptimistic`).
        func repliable(_ thread: HostedReviewThread) -> Bool {
            guard PRPlaceholderID.isPlaceholder(thread.id) else { return true }
            return options.pendingReplies && PRPlaceholderID.isPending(thread.id)
                && thread.state.map { !$0.id.isEmpty } == true
        }

        /// The capsule of a review comment whose suggested changes were applied (`PRCommentSuggestion.isApplied`):
        /// plain HTML in the header, outside `.body`, no slot.
        func appliedCap(_ comment: HostedReviewComment) -> String {
            PRCommentSuggestion.isApplied(comment, options: options) ? "<span class=\"cap resolved\">Applied</span>" : ""
        }

        /// A review comment's menu and editor target, quoted into `quote`, with its suggested change's item.
        func reviewTarget(_ comment: HostedReviewComment, quote: PRQuoteTarget?) -> PRCommentTarget? {
            target(PRCommentTarget(
                .review, id: comment.id, hostKey: comment.hostKey, body: comment.body, user: comment.user,
                canEdit: comment.viewerCanEdit, canDelete: comment.viewerCanDelete, quote: quote,
                suggestion: PRCommentSuggestion(comment, options: options),
                hide: PRCommentHide(isMinimized: comment.isMinimized, canMinimize: comment.viewerCanMinimize,
                                    canUnminimize: comment.viewerCanUnminimize, options: options),
                options: options))
        }

        /// A comment in a thread or a reply: its header (avatar slot, login, the Pending capsule of a pending review's
        /// comment, date, the add-reaction and menu slots), its body, the editor's slot and the reaction row's. One
        /// hidden on the host (`hidden`) shows its header alone until its Show toggle opens (`minimized`).
        func commentHTML(
            _ slot: String, _ user: HostedUser?, date: Date?, body: String?, menu: PRCommentTarget? = nil,
            reactions: PRReactionTarget? = nil, pending: Bool = false, extra: String = "",
            hidden: (key: String, note: String)? = nil
        ) -> String {
            let body = body.map { "<div class=\"body\">\($0)</div>" } ?? ""
            let header = head(slot, user, action: nil, extra: (pending ? pendingCap : "") + extra, date: date, menu: menu,
                              reactions: reactions, named: activity != nil, hidden: hidden)
            let minimized = hidden == nil ? "" : " minimized"
            return "<div class=\"comment\(minimized)\"><div class=\"comment-head\">\(header)</div>\(body)"
                + "\(editSlot(menu))\(suggestionSlot(menu))\(reactionSlot(reactions))</div>"
        }

        /// Replies (their depth and HTML, each after the one it answers) in nested `replies` boxes, one per level up
        /// to `maxReplyDepth`, each drawing its thread line. Never inside a `.body`: the measuring script skips slots
        /// there.
        func replies(_ list: [(depth: Int, html: String)]) -> String {
            var html = ""
            var open = 0
            for reply in list {
                let level = min(max(reply.depth, 1), maxReplyDepth)
                while open < level { html += "<div class=\"replies\">"; open += 1 }
                while open > level { html += "</div>"; open -= 1 }
                html += reply.html
            }
            return html + String(repeating: "</div>", count: open)
        }

        /// A thread: its header (chevron slot, path, lines, state), then, unless collapsed, the commented diff rows,
        /// the first comment, the replies indented under it and the reply slot. Its id and `collapsed` class let the
        /// app expand it without a reload.
        func thread(_ thread: HostedReviewThread) -> String {
            let collapsed = isCollapsed(thread, expanded: expanded)
            let quote = repliable(thread) ? PRQuoteTarget.thread(thread.id) : nil
            let comments = thread.comments.map { comment in
                commentHTML("avatar-c\(comment.id)", comment.user, date: comment.createdAt,
                            body: bodyHTML(comment.bodyHTML, comment.body), menu: reviewTarget(comment, quote: quote),
                            reactions: PRReactionTarget(.review, id: comment.id, hostKey: comment.hostKey,
                                                        reactions: comment.reactions, user: comment.user,
                                                        canReact: comment.viewerCanReact, options: options),
                            pending: comment.isPending, extra: appliedCap(comment),
                            hidden: hidden(.review, id: comment.id, comment.isMinimized,
                                           reason: comment.minimizedReason))
            }
            // `thread.id` is an integer: it goes in unescaped (a String id would need `HostedHTML.escape`). A thread
            // the host has not answered yet has no reply row (`repliable`).
            let reply = repliable(thread)
                ? "<div class=\"\(replyClass)\" data-slot=\"reply-\(thread.id)\"></div>" : ""
            return "<div class=\"thread\(collapsed ? " collapsed" : "")\" id=\"thread-\(thread.id)\">"
                + threadHead(thread, isResolved: thread.state?.isResolved == true)
                + excerptTable(thread, waits: excerptsPending)
                + (comments.first ?? "") + replies(comments.dropFirst().map { (1, $0) }) + reply + "</div>"
        }

        /// `generalThread`: a general thread's root, which gets its reply row, and when resolvable its chevron, its
        /// Resolved capsule and an id the patch collapses it by. `menu`: a general comment's menu and editor target;
        /// `reactions`: its add-reaction button's and reaction row's.
        func item(
            _ slot: String, _ user: HostedUser?, _ action: String, badge: String? = nil, extra: String = "",
            date: Date?, body: String?, emptyText: String? = nil, threads: [HostedReviewThread] = [],
            replies: String = "", generalThread: PRGeneralThread? = nil, menu: PRCommentTarget? = nil,
            reactions: PRReactionTarget? = nil, pinned: Bool = false, hidden: (key: String, note: String)? = nil
        ) -> String {
            let content: String
            if let body, !body.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                content = "<div class=\"body\">\(body)</div>"
            } else if let emptyText {
                content = "<div class=\"body empty\">\(HostedHTML.escape(emptyText))</div>"
            } else {
                content = ""
            }
            let list = threads.isEmpty ? "" : "<div class=\"threads\">\(threads.map(thread).joined())</div>"
            let edit = editSlot(menu) + suggestionSlot(menu) + reactionSlot(reactions)
            guard let generalThread else {
                // A comment hidden on the host: its header alone until its Show toggle opens (`minimized`), its line in
                // place of what they did.
                let header = head(slot, user, action: hidden == nil ? action : nil, badge: badge, extra: extra,
                                  date: date, menu: menu, reactions: reactions, hidden: hidden)
                let classes = (pinned ? " pinned-item" : "") + (hidden == nil ? "" : " minimized")
                return "<section class=\"item\(classes)\"><div class=\"head\">\(header)</div>"
                    + "\(content)\(edit)\(replies)\(list)</section>"
            }
            // The root's id is an integer: it goes in unescaped (a String id would need `HostedHTML.escape`).
            let id = generalThread.root.id
            let chevron = generalThread.resolvable
                ? "<span class=\"slot-chevron\" data-slot=\"gchevron-\(id)\"></span>" : ""
            let cap = generalThread.isResolved ? "<span class=\"cap resolved\">✓ Resolved</span>" : ""
            let header = head(slot, user, action: action, badge: badge, extra: cap, date: date, menu: menu,
                              reactions: reactions)
            let collapsed = isCollapsed(generalThread, expanded: options.expanded) ? " collapsed" : ""
            return "<section class=\"item\(collapsed)\" id=\"gthread-\(id)\">"
                + "<div class=\"head\">\(chevron)\(header)</div>\(content)\(edit)\(replies)\(list)"
                + "<div class=\"\(replyClass)\" data-slot=\"greply-\(id)\"></div></section>"
        }

        /// A thread's status capsule as the Activity names it (`PRActivity.statusTitles`, green once resolved); nil
        /// without titles.
        func statusCap(_ status: String?, resolved: Bool) -> String? {
            Self.statusTitle(status, resolved: resolved, titles: activity?.layout.statusTitles ?? [:]).map {
                "<span class=\"cap\(resolved ? " resolved" : "")\">\(HostedHTML.escape($0))</span>"
            }
        }

        /// The Activity's "Resolved <time> by X" line under a resolved thread's header (its parts the host gave).
        func resolvedLine(by user: HostedUser?, at date: Date?) -> String {
            let by = user.map { " by " + Self.named($0, handle: false) } ?? ""
            return "<div class=\"resolved-line\">Resolved \(when(date))\(by)</div>"
        }

        /// The Activity's fold of a thread's replies (`id`, the element the patch collapses): a summary row with the
        /// chevron's slot, "N replies", the last replier's avatar, "Last reply by X <time>" while collapsed and
        /// "Collapse replies" while open, then the replies and the reply row. The summary's avatar shares the last
        /// reply's slot id: the stylesheet shows exactly one of the two at a time (the reply's is in the folded
        /// part), so one native avatar covers whichever has a box.
        func fold(
            id: String, chevron: String, collapsed: Bool, replies list: [(comment: HostedReviewComment?,
            general: HostedComment?, html: String)], slotPrefix: String, reply: String
        ) -> String {
            let users = list.map { $0.comment?.user ?? $0.general?.user }
            let lastIndex = list.indices.max { a, b in
                let da = list[a].comment?.createdAt ?? list[a].general?.createdAt ?? .distantPast
                let db = list[b].comment?.createdAt ?? list[b].general?.createdAt ?? .distantPast
                return (da, a) < (db, b)
            }
            let last = lastIndex.map { (user: users[$0], id: list[$0].comment?.id ?? list[$0].general?.id ?? 0,
                                        date: list[$0].comment?.createdAt ?? list[$0].general?.createdAt) }
            let count = list.count == 1 ? "1 reply" : "\(list.count) replies"
            // Integer ids only: the slot formats the measuring script accepts.
            let avatar = last.map { last -> String in
                avatars["\(slotPrefix)\(last.id)"] = last.user
                return "<span class=\"slot-avatar\" data-slot=\"\(slotPrefix)\(last.id)\"></span>"
            } ?? ""
            let lastBy = last.map { "Last reply by \(Self.named($0.user, handle: false)) \(when($0.date))" } ?? ""
            return "<div class=\"fold\(collapsed ? " collapsed" : "")\" id=\"\(id)\"><div class=\"summary\">"
                + "<span class=\"slot-chevron\" data-slot=\"\(chevron)\"></span>"
                + "<span class=\"folded\">\(avatar)<span class=\"count\">\(count)</span> \(lastBy)</span>"
                + "<span class=\"open\">Collapse replies</span></div>"
                + "<div class=\"replies\">\(list.map(\.html).joined())</div>\(reply)</div>"
        }

        /// A general thread or comment on the Activity: "<name> @login started a thread / commented <time>", the
        /// resolved line, the body, and its replies folded under a summary (none: the reply row alone).
        func activityItem(_ root: HostedComment, _ list: [HostedTimelineOrder.Reply]) -> String {
            var generalThread: PRGeneralThread?
            if options.replies || options.resolve, !PRPlaceholderID.isPlaceholder(root.id) {
                generalThread = PRGeneralThread(root: root, resolvable: options.resolve && root.resolvable == true,
                                                foldsReplies: folds && !list.isEmpty)
                general[root.id] = generalThread
            }
            let quote = options.replies ? PRQuoteTarget.general(root: root.id) : .composer
            let menu = target(Self.target(root, options, quote: quote))
            let reactions = Self.reactions(root, options)
            let started = root.resolvable == true && activity?.layout.fileVerb == nil
            let status = root.resolvable == true
                ? statusCap(root.threadStatus, resolved: root.resolved == true) : nil
            let header = head("avatar-i\(root.id)", root.user,
                              action: started ? "started a thread" : "commented", extra: status ?? "",
                              date: root.createdAt, menu: menu, reactions: reactions, named: true)
            let resolved = generalThread?.isResolved == true && status == nil
                ? resolvedLine(by: root.resolvedBy, at: root.resolvedAt) : ""
            let body = bodyHTML(root.bodyHTML, root.body).map { "<div class=\"body\">\($0)</div>" } ?? ""
            let replyRow = generalThread.map { "<div class=\"\(replyClass)\" data-slot=\"greply-\($0.root.id)\"></div>" }
                ?? ""
            let rows = list.map { reply in
                (comment: HostedReviewComment?.none, general: Optional(reply.comment),
                 html: commentHTML("avatar-i\(reply.comment.id)", reply.comment.user, date: reply.comment.createdAt,
                                   body: bodyHTML(reply.comment.bodyHTML, reply.comment.body),
                                   menu: target(Self.target(reply.comment, options, quote: quote)),
                                   reactions: Self.reactions(reply.comment, options)))
            }
            let tail: String
            if rows.isEmpty || !folds {
                tail = (rows.isEmpty ? "" : "<div class=\"replies\">\(rows.map(\.html).joined())</div>") + replyRow
            } else {
                let collapsed = generalThread.map { isCollapsed($0, expanded: options.expanded) } ?? true
                tail = fold(id: "gthread-\(root.id)", chevron: "gchevron-\(root.id)", collapsed: collapsed,
                            replies: rows, slotPrefix: "avatar-i", reply: replyRow)
            }
            return "<section class=\"item gl\"><div class=\"head\">\(header)</div>\(resolved)\(body)"
                + "\(editSlot(menu))\(suggestionSlot(menu))\(reactionSlot(reactions))\(tail)</section>"
        }

        /// A diff thread on the Activity: "<name> @login started a thread on the diff <time>" (the root comment's
        /// header), the resolved line, the file and lines with the commented rows, the root's body, and its replies
        /// folded under a summary (none: the reply row alone).
        func activityThread(_ thread: HostedReviewThread) -> String {
            guard let root = thread.comments.first else { return "" }
            let quote = repliable(thread) ? PRQuoteTarget.thread(thread.id) : nil
            let menu = reviewTarget(root, quote: quote)
            let reactions = PRReactionTarget(.review, id: root.id, hostKey: root.hostKey, reactions: root.reactions,
                                             user: root.user, canReact: root.viewerCanReact, options: options)
            let file = thread.path.split(separator: "/").last.map(String.init) ?? thread.path
            let verb = activity?.layout.fileVerb.map { "\($0) \(file)" } ?? "started a thread on the diff"
            let status = thread.state.flatMap { statusCap($0.status, resolved: $0.isResolved) }
            let header = head("avatar-c\(root.id)", root.user, action: verb,
                              extra: (status ?? "") + (root.isPending ? pendingCap : "") + appliedCap(root),
                              date: root.createdAt, menu: menu, reactions: reactions, named: true)
            let resolved = thread.state?.isResolved == true && status == nil
                ? resolvedLine(by: root.resolvedBy, at: root.resolvedAt) : ""
            let body = bodyHTML(root.bodyHTML, root.body).map { "<div class=\"body\">\($0)</div>" } ?? ""
            let snippet = "<div class=\"snippet\"><div class=\"thread\">"
                + threadHead(thread, isResolved: false, chevron: false) + excerptTable(thread, waits: excerptsPending)
                + "</div></div>"
            // `thread.id` is an integer: it goes in unescaped. A thread the host has not answered yet has no reply row
            // (`repliable`).
            let replyRow = repliable(thread)
                ? "<div class=\"\(replyClass)\" data-slot=\"reply-\(thread.id)\"></div>" : ""
            let rows = thread.comments.dropFirst().map { comment in
                (comment: Optional(comment), general: HostedComment?.none,
                 html: commentHTML("avatar-c\(comment.id)", comment.user, date: comment.createdAt,
                                   body: bodyHTML(comment.bodyHTML, comment.body),
                                   menu: reviewTarget(comment, quote: quote),
                                   reactions: PRReactionTarget(.review, id: comment.id, hostKey: comment.hostKey,
                                                               reactions: comment.reactions, user: comment.user,
                                                               canReact: comment.viewerCanReact, options: options),
                                   pending: comment.isPending, extra: appliedCap(comment)))
            }
            let tail = rows.isEmpty ? replyRow
                : !folds ? "<div class=\"replies\">\(rows.map(\.html).joined())</div>" + replyRow
                : fold(id: "thread-\(thread.id)", chevron: "chevron-\(thread.id)",
                       collapsed: isCollapsed(thread, expanded: expanded, collapsesReplies: true),
                       replies: Array(rows), slotPrefix: "avatar-c", reply: replyRow)
            return "<section class=\"item gl\"><div class=\"head\">\(header)</div>\(resolved)\(snippet)\(body)"
                + "\(editSlot(menu))\(suggestionSlot(menu))\(reactionSlot(reactions))\(tail)</section>"
        }

        /// A history entry: one line on the rail, its dot, the actor's name, the wording (the entry's `textHTML`, built
        /// in the client: a note through `MarkdownHTML`, Histq's words escaped; never raw) and when; no slot, menu or
        /// reaction.
        func eventHTML(_ event: HostedTimelineEvent) -> String {
            let text = event.textHTML ?? "<p>\(HostedHTML.escape(event.text))</p>"
            let actor = event.actor.map { Self.named($0, handle: false) + " " } ?? ""
            let detail = event.detailHTML.map { "<div class=\"detail\">\($0)</div>" } ?? ""
            return "<div class=\"event\"><span class=\"dot\"></span><div class=\"line\">\(actor)"
                + "<div class=\"body\">\(text)</div> \(when(event.createdAt))</div>\(detail)</div>"
        }

        /// "· Pinned by <login>" in the pinned comment's header (GitHub's).
        let pinnedTag = pin.map { pin in
            " <span class=\"pin-tag\">· Pinned by <b>\(HostedHTML.escape(pin.pinnedBy?.login ?? "ghost"))</b></span>"
        } ?? ""
        let replyOnly = threads.value?.replyOnlyReviewIDs ?? []
        // Only a commented one: an approval or a change request submitted with a reply and no text still shows.
        let shown = reviews.filter { review in
            review.state != "PENDING" && !(review.state == "COMMENTED" && replyOnly.contains(review.id)
                && bodyHTML(review.bodyHTML, review.body) == nil)
        }
        // A thread whose review is not shown (pending, or missing from the reviews) would vanish: it goes in the
        // timeline at its first comment's time, in a fixed order, so the same answer always builds the same page (a
        // reload then only measures it again).
        // The Activity drops the synthetic review items once the history loaded: its system notes say who approved.
        var entries = HostedTimelineOrder.entries(
            comments: comments, reviews: activity?.events == nil ? shown : [], threads: threads.value?.all ?? [],
            events: activity?.events ?? pageEvents ?? [])
        let entryCount = entries.count
        if let commentFilter, commentFilter != .all {
            entries = entries.compactMap { entry in
                Self.filtered(entry, commentFilter, viewerID: viewerID)
            }
        }
        if let activity {
            let filter = activity.view.filter
            if filter != PRActivity.all, filter == activity.layout.mine {
                // The viewer's own comments and threads (one of their comments in it).
                let viewer = activity.viewerID
                func mine(_ user: HostedUser?) -> Bool { viewer != nil && user?.id == viewer }
                entries = entries.filter { entry in
                    switch entry {
                    case .comment(let root, let replies): mine(root.user) || replies.contains { mine($0.comment.user) }
                    case .thread(let thread): thread.comments.contains { mine($0.user) }
                    case .review, .event: false
                    }
                }
            } else if filter != PRActivity.all {
                entries = entries.filter { entry in
                    switch entry {
                    case .comment, .thread: activity.layout.comments == filter
                    case .review: false
                    case .event(let event): activity.layout.category(ofEntry: event.action) == filter
                    }
                }
            }
            if activity.layout.newestFirst ?? activity.view.newestFirst { entries.reverse() }
        }
        // The viewer's pending threads first, under the description (the Comments card's box), after any filter or
        // reversal, as on the host's page; the rest in their order.
        if options.pendingFirst { entries = HostedTimelineOrder.pendingFirst(entries) }
        let sorted = entries.map { entry in
            if activity != nil {
                switch entry {
                case .comment(let root, let list): return activityItem(root, list)
                case .thread(let thread): return activityThread(thread)
                case .event(let event): return eventHTML(event)
                case .review: break
                }
            }
            switch entry {
            case .event(let event): return eventHTML(event)
            case .comment(let root, let list):
                var generalThread: PRGeneralThread?
                // A root the host has not answered yet gets no reply row or chevron (`PRPlaceholderID`).
                if options.replies || options.resolve, !PRPlaceholderID.isPlaceholder(root.id) {
                    generalThread = PRGeneralThread(root: root, resolvable: options.resolve && root.resolvable == true)
                    general[root.id] = generalThread
                }
                let isPinned = pin?.commentID == root.id
                let quote = options.replies ? PRQuoteTarget.general(root: root.id) : .composer
                return item(
                    "avatar-i\(root.id)", root.user, "commented", extra: isPinned ? pinnedTag : "",
                    date: root.createdAt, body: bodyHTML(root.bodyHTML, root.body), replies: replies(list.map { reply in
                        (reply.depth, commentHTML("avatar-i\(reply.comment.id)", reply.comment.user,
                                                  date: reply.comment.createdAt,
                                                  body: bodyHTML(reply.comment.bodyHTML, reply.comment.body),
                                                  menu: target(Self.target(reply.comment, options, quote: quote)),
                                                  reactions: Self.reactions(reply.comment, options)))
                    }), generalThread: generalThread, menu: target(Self.target(root, options, quote: quote)),
                    reactions: Self.reactions(root, options), pinned: isPinned,
                    hidden: hidden(.general, id: root.id, root.isMinimized, reason: root.minimizedReason))
            case .review(let review, let threads):
                let (action, badge): (String, String?) = switch review.state {
                case "APPROVED": ("approved these changes", "approved")
                case "CHANGES_REQUESTED": ("requested changes", "changes")
                case "DISMISSED": ("reviewed (dismissed)", nil)
                default: ("reviewed", nil)
                }
                return item(
                    "avatar-r\(review.id)", review.user, action, badge: badge, date: review.submittedAt,
                    body: bodyHTML(review.bodyHTML, review.body), threads: threads)
            case .thread(let loose):
                return "<div class=\"threads loose\">\(thread(loose))</div>"
            }
        }
        // The description's Edit, kept for the overlays (its menu or pencil, its editor).
        let descriptionTarget = descriptionEditable ? target(PRCommentTarget(description: markdown, user: author)) : nil
        var description = item(
            "avatar-d", author, action, date: date, body: bodyHTML(html, markdown),
            emptyText: "No description provided.", menu: descriptionTarget)
        if splitsDescription, commentFilter == nil {
            // Under its card's own title (Bitbucket's "Description"): the text alone, no header or frame; its Edit is
            // the card title's, its editor right after the text.
            let text = bodyHTML(html, markdown).map { "<div class=\"body\">\($0)</div>" }
                ?? "<div class=\"body empty\">No description provided.</div>"
            description = "<section class=\"item desc bare\">\(text)\(editSlot(descriptionTarget))</section>"
        } else if splits, description.hasPrefix("<section class=\"item\"") {
            // Alone in its card: no gap under it.
            description = "<section class=\"item desc\"" + String(description.dropFirst("<section class=\"item\"".count))
        }
        if descriptionReactions, !(options.reactionsInHeader && commentFilter != nil) {
            // The item's own reactions under the description, always a row (picker and chips), so adding the first
            // or removing the last never changes the page's HTML; its views read the detail's reactions.
            description = description.replacingOccurrences(
                of: "</section>", with: "<div class=\"slot-react\" data-slot=\"creact-d\"></div></section>",
                options: .backwards, range: description.range(of: "</section>", options: .backwards))
        }
        if let pin, let pinned = comments.first(where: { $0.id == pin.commentID }) {
            // The pinned comment again at the end of the description's card, on its own background (GitHub's):
            // "Pinned by X", its author and time, its text.
            let by = HostedHTML.escape(pin.pinnedBy?.login ?? "ghost")
            let author = "<b>\(HostedHTML.escape(pinned.user?.login ?? "ghost"))</b>"
            let body = bodyHTML(pinned.bodyHTML, pinned.body).map { "<div class=\"body\">\($0)</div>" } ?? ""
            let block = "<div class=\"pinned\"><div class=\"pin-by\">📌 Pinned by <b>\(by)</b></div>"
                + "<div class=\"pin-head\">\(author) \(when(pinned.createdAt))</div>\(body)</div>"
            if let range = description.range(of: "</section>", options: .backwards) {
                description.replaceSubrange(range, with: block + "</section>")
            }
        }
        var end = ""
        if case .failed(let message) = threads {
            end += "<p class=\"empty\">The inline review comments did not load: \(HostedHTML.escape(message))</p>"
        }
        var list = sorted.joined()
        let daySections = activity?.layout.dayHeadings == true && !sorted.isEmpty
        if let activity, daySections {
            // Bitbucket's days: each day's heading ("Today", "Yesterday", "Saturday", else "Wednesday, November 19,
            // 2025") above its own rail, in the Activity's order (newest first: user, 2026-11-24).
            var days: [(name: String?, date: Date?, items: [String])] = []
            for (entry, html) in zip(entries, sorted) {
                let date: Date? = switch entry {
                case .comment(let root, _): root.createdAt
                case .thread(let thread): thread.comments.first?.createdAt
                case .event(let event): event.createdAt
                case .review(let review, _): review.submittedAt
                }
                let name = date.map(Self.dayFormatter.string(from:))
                if days.isEmpty || (name != nil && name != days[days.count - 1].name) {
                    days.append((name, date, [html]))
                } else {
                    days[days.count - 1].items.append(html)
                }
            }
            list = days.map { day in
                var heading = ""
                if let full = day.name, let date = day.date {
                    heading = "<div class=\"day\" title=\"\(HostedHTML.escape(full))\">"
                        + "\(HostedHTML.escape(Self.dayName(date, now: now)))</div>"
                }
                return heading + "<div class=\"rail\">\(day.items.joined())</div>"
            }.joined()
        }
        if splits, sorted.isEmpty, activity == nil {
            list = "<p class=\"empty\">"
                + (commentFilter == .all || commentFilter == nil ? "No comments yet." : "Nothing to show with this filter.")
                + "</p>"
        }
        if activity != nil {
            if sorted.isEmpty { list = "<p class=\"empty\">Nothing to show with this filter.</p>" }
            if !daySections { list = "<div class=\"rail\">\(list)</div>" }
        } else if pageEvents?.isEmpty == false {
            // GitHub's Conversation: comments, reviews and history entries on one rail.
            list = "<div class=\"rail\">\(list)</div>"
        }
        return PRTimelineHTML(
            html: description + (splits ? commentsMarker : "") + list + end, avatars: avatars,
            // GitLab's Overview counts every note, the diff threads' too (`PRActivity.countsThreadNotes`), the
            // viewer's drafts aside.
            count: comments.count + (activity?.events == nil ? shown.count : 0)
                + (activity?.layout.countsThreadNotes == true
                    ? (threads.value?.all ?? []).reduce(0) { $0 + $1.comments.filter { !$0.isPending }.count } : 0),
            general: general, comments: targets, reactions: reactionTargets, reactionKinds: options.reactions,
            collapsesReplies: folds, threadsStayOpen: activity != nil && !folds,
            headerEdit: activity?.headerEdit ?? false, headerDelete: activity?.headerDelete ?? false,
            descriptionReactions: descriptionReactions, entryCount: entryCount, hiddenComments: hiddenKeys,
            stackedReplies: options.stackedReplies, reactionsInHeader: options.reactionsInHeader)
    }

    /// A day heading as Bitbucket words it, relative to `now`: "Today", "Yesterday", the weekday within the last week
    /// ("Saturday"), else the full date.
    nonisolated static func dayName(_ date: Date, now: Date) -> String {
        let calendar = Calendar.current
        let days = calendar.dateComponents([.day], from: calendar.startOfDay(for: date),
                                           to: calendar.startOfDay(for: now)).day ?? .max
        switch days {
        case 0: return "Today"
        case 1: return "Yesterday"
        case 2..<7: return weekdayFormatter.string(from: date)
        default: return dayFormatter.string(from: date)
        }
    }

    nonisolated static let weekdayFormatter: DateFormatter = {
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US")
        formatter.dateFormat = "EEEE"
        return formatter
    }()

    /// A day heading's words, in the page's English: "Wednesday, November 19, 2025".
    nonisolated static let dayFormatter: DateFormatter = {
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US")
        formatter.dateFormat = "EEEE, MMMM d, yyyy"
        return formatter
    }()

    /// `entry` as the "Comments" card's `filter` shows it, nil when it hides it: Unresolved keeps the review
    /// conversations not resolved (a review with only those of its threads, a thread of no shown review); Mine keeps
    /// what `viewerID` wrote (a comment or one of its replies, a review, a thread with one of their comments). Neither
    /// keeps history entries; without a viewer, Mine keeps nothing.
    private nonisolated static func filtered(
        _ entry: HostedTimelineOrder.Entry, _ filter: PRCommentFilter, viewerID: Int?
    ) -> HostedTimelineOrder.Entry? {
        func mine(_ user: HostedUser?) -> Bool { viewerID != nil && user?.id == viewerID }
        switch (filter, entry) {
        case (.all, _): return entry
        case (_, .event): return nil
        case (.unresolved, .comment): return nil
        // A thread whose state did not load (`PRThreads.statesFailed`) counts as not resolved: Unresolved then shows
        // every thread, as the merge box's Comments column says the resolution is unknown.
        case (.unresolved, .review(let review, let threads)):
            let open = threads.filter { $0.state?.isResolved != true }
            return open.isEmpty ? nil : .review(review, threads: open)
        case (.unresolved, .thread(let thread)):
            return thread.state?.isResolved == true ? nil : entry
        case (.mine, .comment(let root, let replies)):
            return mine(root.user) || replies.contains { mine($0.comment.user) } ? entry : nil
        case (.mine, .review(let review, _)):
            return mine(review.user) ? entry : nil
        case (.mine, .thread(let thread)):
            return thread.comments.contains { mine($0.user) } ? entry : nil
        }
    }

    /// A general comment's reaction row target, when `options` offer reactions.
    private nonisolated static func reactions(_ comment: HostedComment, _ options: PRGeneralOptions)
        -> PRReactionTarget?
    {
        PRReactionTarget(.general, id: comment.id, hostKey: comment.hostKey, reactions: comment.reactions,
                         user: comment.user, options: options)
    }

    /// A general comment's menu and editor target, when `options` offer Edit, Delete or Quote reply (into `quote`) on
    /// it.
    private nonisolated static func target(
        _ comment: HostedComment, _ options: PRGeneralOptions, quote: PRQuoteTarget
    ) -> PRCommentTarget? {
        PRCommentTarget(.general, id: comment.id, hostKey: comment.hostKey, body: comment.body, user: comment.user,
                        canEdit: comment.viewerCanEdit, canDelete: comment.viewerCanDelete, quote: quote,
                        hide: PRCommentHide(isMinimized: comment.isMinimized, canMinimize: comment.viewerCanMinimize,
                                            canUnminimize: comment.viewerCanUnminimize, options: options),
                        options: options)
    }

    /// GitHub's badge words for each author's `author_association` (the first said wins), by user id: "Owner",
    /// "Member", "Collaborator", "Contributor", "First-time contributor"; none for NONE, MANNEQUIN or an unknown value.
    nonisolated static func associationRoles(_ said: [(HostedUser?, String?)]) -> [Int: String] {
        var roles: [Int: String] = [:]
        for case let (user?, association?) in said where roles[user.id] == nil {
            let word: String? = switch association {
            case "OWNER": "Owner"
            case "MEMBER": "Member"
            case "COLLABORATOR": "Collaborator"
            case "CONTRIBUTOR": "Contributor"
            case "FIRST_TIME_CONTRIBUTOR", "FIRST_TIMER": "First-time contributor"
            default: nil
            }
            if let word { roles[user.id] = word }
        }
        return roles
    }

    /// A thread's resolve button: "Resolve thread" / "Reopen thread" where the host's layout words it so
    /// (`PRPageLayout.threadWords`, GitLab's), "Resolve" / "Reopen" (`shortResolveWords`, Bitbucket's; Azure DevOps's
    /// "Reactivate", `PRPageWords.reopenThread`), else "Resolve conversation" / "Unresolve conversation".
    static func resolveTitle(resolved: Bool, kind: HostingKind) -> String {
        let layout = PRPageLayout.for(kind)
        if layout.threadWords { return resolved ? "Reopen thread" : "Resolve thread" }
        if layout.shortResolveWords { return resolved ? layout.words.reopenThread ?? "Reopen" : "Resolve" }
        return resolved ? "Unresolve conversation" : "Resolve conversation"
    }

    /// A thread's status title (`titles`, by the host's raw `status`): the status's own while it agrees with
    /// `resolved`, else the resolved or active one, as an optimistic resolve or reopen flips `resolved` before the
    /// reload brings the host's status. nil without titles.
    nonisolated static func statusTitle(_ status: String?, resolved: Bool, titles: [String: String]) -> String? {
        guard !titles.isEmpty else { return nil }
        if let status, let title = titles[status], (status == "active" || status == "pending") != resolved {
            return title
        }
        return titles[resolved ? "fixed" : "active"]
    }

    /// Whether the general thread `thread` shows collapsed (its header only): only a resolvable one can be, a resolved
    /// one is, unless the user chose otherwise (`expanded`, by root comment id). On the Activity page
    /// (`foldsReplies` set) only its replies fold: collapsed unless expanded, and never one without replies.
    nonisolated static func isCollapsed(_ thread: PRGeneralThread, expanded: [Int: Bool]) -> Bool {
        if let folds = thread.foldsReplies { return folds && !(expanded[thread.root.id] ?? false) }
        return thread.resolvable && !(expanded[thread.root.id] ?? !thread.isResolved)
    }

    /// An account as GitLab's page names it: its name in bold, then its `@login` (`handle`); "ghost" without one.
    private nonisolated static func named(_ user: HostedUser?, handle: Bool = true) -> String {
        guard let user else { return "<b>ghost</b>" }
        let name = "<b>\(HostedHTML.escape(user.name ?? user.login))</b>"
        return handle ? name + " <span class=\"handle\">@\(HostedHTML.escape(user.login))</span>" : name
    }

    /// `comments` as they are once `action` is done, for the optimistic page: a reply appended under its root, by
    /// `viewer` (a copy of the root with the reply's values, id `replyID`, no menu until the host gives it its id),
    /// the root's `resolved` flipped, a general comment's new body (as plain text until the reload brings the host's
    /// HTML), a general comment removed: a comment with replies stays as "This comment was deleted" where the host
    /// keeps it (`keepsDeleted`: Bitbucket), or the viewer's reaction toggled on a general comment (`toggled`, in the
    /// order of the host's `kinds`).
    nonisolated static func patched(
        _ comments: [HostedComment], _ action: PRGeneralAction, viewer: HostedUser?, replyID: Int,
        keepsDeleted: Bool = false, kinds: [String] = []
    ) -> [HostedComment] {
        switch action {
        case .reply(let root, let body):
            var reply = root
            reply.id = replyID
            reply.user = viewer ?? HostedUser(id: 0, login: "you")
            reply.body = body
            reply.bodyHTML = nil
            reply.htmlURL = nil
            reply.createdAt = .now
            reply.updatedAt = nil
            reply.parentID = root.id
            reply.resolvable = nil
            reply.resolved = nil
            reply.resolvedBy = nil
            reply.resolvedAt = nil
            reply.viewerCanEdit = false
            reply.viewerCanDelete = false
            reply.reactions = []
            return comments + [reply]
        case .resolve(let root, let resolved):
            return comments.map { comment in
                var comment = comment
                if comment.id == root.id {
                    comment.resolved = resolved
                    // "Resolved just now by <viewer>" until the reload brings the host's.
                    comment.resolvedBy = resolved ? viewer : nil
                    comment.resolvedAt = resolved ? .now : nil
                }
                return comment
            }
        case .edit(let target, let body) where target.kind == .general && !target.isDescription:
            return comments.map { comment in
                guard comment.id == target.id else { return comment }
                var comment = comment
                comment.body = body
                comment.bodyHTML = nil
                comment.updatedAt = .now
                return comment
            }
        case .delete(let target) where target.kind == .general:
            guard keepsDeleted, comments.contains(where: { $0.parentID == target.id }) else {
                return comments.filter { $0.id != target.id }
            }
            return comments.map { comment in
                guard comment.id == target.id else { return comment }
                var comment = comment
                comment.body = "This comment was deleted"
                comment.bodyHTML = nil
                comment.resolvable = false
                comment.viewerCanEdit = false
                comment.viewerCanDelete = false
                comment.reactions = []
                return comment
            }
        case .react(let target, let kind, let add) where target.kind == .general:
            return comments.map { comment in
                guard comment.id == target.id else { return comment }
                var comment = comment
                comment.reactions = toggled(comment.reactions, kind, add: add, kinds: kinds)
                return comment
            }
        case .hide(let target, let reason) where target.kind == .general:
            return comments.map { comment in
                guard comment.id == target.id else { return comment }
                var comment = comment
                (comment.isMinimized, comment.minimizedReason) = (true, PRHiddenReason.readBack(reason))
                // Who may hide it may show it again (the reload brings the host's rights).
                comment.viewerCanUnminimize = true
                return comment
            }
        case .unhide(let target) where target.kind == .general:
            return comments.map { comment in
                guard comment.id == target.id else { return comment }
                var comment = comment
                (comment.isMinimized, comment.minimizedReason) = (false, nil)
                comment.viewerCanMinimize = true
                return comment
            }
        case .edit, .delete, .react, .hide, .unhide:
            return comments
        }
    }

    /// `reactions` with the viewer's `kind` added (count + 1, highlighted; a new kind goes where the host's `kinds`
    /// order puts it, one outside them last) or removed (count − 1, a chip at 0 gone). Already as asked: unchanged.
    nonisolated static func toggled(
        _ reactions: [HostedReaction], _ kind: String, add: Bool, kinds: [String]
    ) -> [HostedReaction] {
        var reactions = reactions
        if let index = reactions.firstIndex(where: { $0.kind == kind }) {
            guard reactions[index].viewerReacted != add else { return reactions }
            reactions[index].count += add ? 1 : -1
            reactions[index].viewerReacted = add
            if reactions[index].count <= 0 { reactions.remove(at: index) }
        } else if add {
            let rank = { (kind: String) in kinds.firstIndex(of: kind) ?? kinds.count }
            let index = reactions.firstIndex { rank($0.kind) > rank(kind) } ?? reactions.count
            reactions.insert(HostedReaction(kind: kind, count: 1, viewerReacted: true), at: index)
        }
        return reactions
    }

    /// `timeline` with a reaction toggled on its comment's row, for the optimistic page without a rebuild, when the
    /// comment keeps its row (the HTML stays); nil for another action, or for a first reaction or the last one
    /// removed, whose row comes or goes with a rebuilt page.
    nonisolated static func patched(_ timeline: PRTimelineHTML, _ action: PRGeneralAction) -> PRTimelineHTML? {
        guard case .react(let target, let kind, let add) = action else { return nil }
        var timeline = timeline
        let shown = timeline.reactions[target.key]?.reactions ?? target.reactions
        let reactions = toggled(shown, kind, add: add, kinds: timeline.reactionKinds)
        // One kind has no row (its count is on the like button): the HTML never changes.
        guard timeline.reactionKinds.count == 1 || PRReactionTarget.hasRow(shown) == PRReactionTarget.hasRow(reactions)
        else { return nil }
        // Chips in the header: their slot's width is in the HTML, so a change of width rebuilds the page.
        if timeline.reactionsInHeader, PRReactionTarget.chipsWidth(shown) != PRReactionTarget.chipsWidth(reactions) {
            return nil
        }
        timeline.reactions[target.key]?.reactions = reactions
        return timeline
    }

    /// `threads` as they are once an edit, delete or reaction of a review comment is done, for the optimistic page: the
    /// comment's new body, or the comment removed (a thread left empty with it); a thread's first comment with replies
    /// stays without a body where the host keeps it (`keepsDeleted`: Bitbucket); the viewer's reaction toggled (in the
    /// order of the host's `kinds`). Any other action leaves them as they are.
    nonisolated static func patched(
        _ threads: Loadable<PRThreads>, _ action: PRGeneralAction, keepsDeleted: Bool, kinds: [String] = []
    ) -> Loadable<PRThreads> {
        guard case .loaded(let loaded) = threads else { return threads }
        let patch: (HostedReviewThread) -> HostedReviewThread?
        switch action {
        case .edit(let target, let body) where target.kind == .review:
            patch = { thread in
                var thread = thread
                thread.comments = thread.comments.map { comment in
                    guard comment.id == target.id else { return comment }
                    var comment = comment
                    comment.body = body
                    comment.bodyHTML = nil
                    return comment
                }
                return thread
            }
        case .delete(let target) where target.kind == .review:
            patch = { thread in
                var thread = thread
                if keepsDeleted, thread.comments.first?.id == target.id, thread.comments.count > 1 {
                    thread.comments[0].body = nil
                    thread.comments[0].bodyHTML = nil
                    thread.comments[0].viewerCanEdit = false
                    thread.comments[0].viewerCanDelete = false
                } else {
                    thread.comments.removeAll { $0.id == target.id }
                }
                return thread.comments.isEmpty ? nil : thread
            }
        case .react(let target, let kind, let add) where target.kind == .review:
            patch = { thread in
                var thread = thread
                thread.comments = thread.comments.map { comment in
                    guard comment.id == target.id else { return comment }
                    var comment = comment
                    comment.reactions = toggled(comment.reactions, kind, add: add, kinds: kinds)
                    return comment
                }
                return thread
            }
        case .hide(let target, _) where target.kind == .review, .unhide(let target) where target.kind == .review:
            var hidden: (isMinimized: Bool, reason: String?) = (false, nil)
            if case .hide(_, let reason) = action { hidden = (true, PRHiddenReason.readBack(reason)) }
            patch = { thread in
                var thread = thread
                thread.comments = thread.comments.map { comment in
                    guard comment.id == target.id else { return comment }
                    var comment = comment
                    (comment.isMinimized, comment.minimizedReason) = hidden
                    // Who may hide it may show it again, and the other way round (the reload brings the host's).
                    if hidden.isMinimized {
                        comment.viewerCanUnminimize = true
                    } else {
                        comment.viewerCanMinimize = true
                    }
                    return comment
                }
                return thread
            }
        default:
            return threads
        }
        return .loaded(PRThreads(
            byReview: loaded.byReview.mapValues { $0.compactMap(patch) }.filter { !$0.value.isEmpty },
            replyOnlyReviewIDs: loaded.replyOnlyReviewIDs, unattached: loaded.unattached.compactMap(patch),
            resolveUnavailable: loaded.resolveUnavailable, statesFailed: loaded.statesFailed))
    }

    /// Whether `thread` shows collapsed (its header only): a resolved one is, an unresolved one is not, unless the user
    /// chose otherwise (`expanded`, by root comment id). The page and the native views on it agree on it.
    /// `collapsesReplies` (the Activity page): only a thread with replies folds them, collapsed unless expanded.
    nonisolated static func isCollapsed(
        _ thread: HostedReviewThread, expanded: [Int: Bool], collapsesReplies: Bool = false
    ) -> Bool {
        if collapsesReplies { return thread.comments.count > 1 && !(expanded[thread.id] ?? false) }
        return !(expanded[thread.id] ?? (thread.state?.isResolved != true))
    }

    /// The chevron slot, the path with its folders shortened in the middle when it is too long (the file name
    /// stays), "Line N" or "Lines a–b", and the Outdated and Resolved capsules (Resolved green with a check, so a
    /// resolved thread reads at a glance: user, 2026-11-20).
    private nonisolated static func threadHead(_ thread: HostedReviewThread, isResolved: Bool, chevron: Bool = true)
        -> String
    {
        let slash = thread.path.lastIndex(of: "/")
        let folder = slash.map { String(thread.path[..<$0]) } ?? ""
        let file = slash.map { String(thread.path[$0...]) } ?? thread.path
        let lines: String? = switch (thread.startLine, thread.line) {
        case let (start?, end?) where start != end: "Lines \(start)–\(end)"
        case let (_, end?): "Line \(end)"
        default: nil
        }
        // `thread.id` is an integer: it goes in unescaped (a String id would need `HostedHTML.escape`).
        let slot = chevron ? "<span class=\"slot-chevron\" data-slot=\"chevron-\(thread.id)\"></span>" : ""
        return "<div class=\"thread-head\">\(slot)"
            + "<span class=\"path\" title=\"\(HostedHTML.escape(thread.path))\">"
            + "<span class=\"folder\">\(HostedHTML.escape(folder))</span>"
            + "<span class=\"file\">\(HostedHTML.escape(file))</span></span>"
            + (lines.map { "<span class=\"lines\">\($0)</span>" } ?? "")
            + (thread.isOutdated ? "<span class=\"cap outdated\">Outdated</span>" : "")
            + (isResolved ? "<span class=\"cap resolved\">✓ Resolved</span>" : "") + "</div>"
    }

    /// The commented diff rows as the Files tab shows them: old and new line numbers, the sign, the text on a green or
    /// red band. While the hunks wait for the Files part (`waits`: GitLab, Bitbucket Cloud and Data Center send none,
    /// the page cuts them from the files), a thread that `awaitsHunk` shows four skeleton rows in their place.
    private nonisolated static func excerptTable(_ thread: HostedReviewThread, waits: Bool) -> String {
        if waits, thread.awaitsHunk {
            return "<div class=\"excerpt-wait\">" + String(repeating: "<span></span>", count: 4) + "</div>"
        }
        let rows = excerpt(thread).map { line in
            let (kind, sign) = switch line.kind {
            case .added: ("add", "+")
            case .removed: ("del", "−")
            case .context: ("ctx", "")
            }
            return "<tr class=\"\(kind)\"><td class=\"num\">\(line.oldLine.map(String.init) ?? "")</td>"
                + "<td class=\"num\">\(line.newLine.map(String.init) ?? "")</td><td class=\"sign\">\(sign)</td>"
                + "<td class=\"code\">\(HostedHTML.escape(line.text))</td></tr>"
        }
        return rows.isEmpty ? "" : "<table class=\"excerpt\">\(rows.joined())</table>"
    }

    /// The rows of `thread`'s diff hunk, which ends at the commented line: from its first line for a range (the rows
    /// of the other side in between included), else the last 4. The hunk goes through the Files tab's patch parser,
    /// `HostedPullRequestFile.diff`, the parser's only public way in, as the patch of a file.
    private nonisolated static func excerpt(_ thread: HostedReviewThread) -> ArraySlice<DiffLine> {
        let file: [String: Any] = [
            "filename": thread.path, "status": "modified", "additions": 0, "deletions": 0,
            "patch": thread.diffHunk ?? "",
        ]
        guard let data = try? JSONSerialization.data(withJSONObject: file),
              let lines = (try? JSONDecoder().decode(HostedPullRequestFile.self, from: data))?.diff?.hunks.last?.lines
        else { return [] }
        let left = thread.side == "LEFT"
        if let start = thread.startLine, start != thread.line,
           let first = lines.firstIndex(where: { (left ? $0.oldLine : $0.newLine) == start }) {
            return lines[first...]
        }
        return lines.suffix(4)
    }
}

/// The timeline page (a pull request's or an issue's) with native views on the slots it reserves, in the same scroll
/// content: each avatar, each thread's chevron (a click expands or collapses it), and the reply row under each
/// expanded thread, and the same on general threads where the host has general replies or resolving (`general`, the
/// pull request's or the issue's model). The views are clipped to the page's frame, and the slots live with the page,
/// so a new page never shows the old one's views. A quiet reload measures the page again (`measureKey`), so the views follow it even when
/// its HTML did not change. What changed since the page was built goes to it as a patch, without a reload: each
/// thread's `collapsed` class, by the page's own rule (`PRTimeline.isCollapsed`), and each reply slot's height, which
/// follows its row.
struct PRTimelinePage: View {
    let session: RepoSession
    /// The pull request's or the issue's number.
    let number: Int
    let timeline: PRTimelineHTML
    /// The detail's load: a new one measures the page again.
    let loadID: Int
    /// The pull request's review threads; none on an issue's page.
    var threads: PRThreads?
    /// The timing log's word for the page (`pr 1 conversation html`, `issue 2 conversation html`).
    var kind = "pr"
    let avatars: HostAvatars
    /// What the general threads' rows, and the comments' menus and editors, act through; nil draws none.
    var general: (any PRGeneralThreadModel)?
    /// The item's own reactions, for the description's row (`creact-d`, `PRTimelineHTML.descriptionReactions`).
    var itemReactions: PRItemReactions?
    @Environment(WindowModel.self) private var window
    @State private var slots: [HostedHTMLSlot] = []
    /// Each reply row's height with its margins, by slot id: its slot takes it, so a field grown to more lines pushes
    /// the rest of the page down instead of covering it.
    @State private var replyHeights: [String: CGFloat] = [:]

    var body: some View {
        let threads = Dictionary(
            (self.threads?.all ?? []).map { ($0.id, $0) }, uniquingKeysWith: { first, _ in first })
        let expanded = session.pullDetail.threadExpanded
        let generalExpanded = general?.generalExpanded ?? [:]
        // `thread-<integer id>` and `gthread-<integer id>`, the page's ids and the only ones the patch accepts
        // (`GitHubHTMLPage`).
        let folds = timeline.collapsesReplies
        let collapsed = Dictionary(uniqueKeysWithValues: threads.values.map { thread in
            ("thread-\(thread.id)", !timeline.threadsStayOpen
                && PRTimeline.isCollapsed(thread, expanded: expanded, collapsesReplies: folds))
        } + timeline.general.values.filter { $0.resolvable || $0.foldsReplies == true }.map { thread in
            ("gthread-\(thread.root.id)", PRTimeline.isCollapsed(thread, expanded: generalExpanded))
        })
        // `cedit-<key>`, the editor slots' format the patch accepts.
        let editing = Set((general?.editingComments ?? []).map { "cedit-\($0)" })
        // `cshow-<key>`: the hidden comments shown here (their Show toggle open).
        let shown = Set((general?.revealedComments ?? []).intersection(timeline.hiddenComments).map { "cshow-\($0)" })
        // Read once for every comment menu, not by each.
        let busy = general?.isBusy(number) ?? false
        HostedHTMLView(
            html: timeline.html, measureKey: loadID,
            patch: HostedHTMLPatch(slotHeights: replyHeights, collapsed: collapsed, editing: editing, shown: shown)
        ) { [kind, number] in
            UITiming.content("\(kind) \(number) conversation html")
            #if DEBUG
            PRLaunchActionGate.pageDidShow()
            #endif
        } onSlots: {
            slots = $0
        }
        .overlay(alignment: .topLeading) {
            // Its own top-leading stack: the overlay's implicit one centers its views in their union (the widest
            // one's box), which shifted every avatar off its slot.
            ZStack(alignment: .topLeading) {
                ForEach(slots, id: \.id) { slot in
                    overlay(slot, threads: threads, expanded: expanded, generalExpanded: generalExpanded, busy: busy)
                        .frame(width: slot.frame.width, height: slot.frame.height, alignment: .top)
                        .slotProbeFrame(slot.id)
                        .offset(x: slot.frame.minX, y: slot.frame.minY)
                }
            }
        }
        .clipped()
        #if DEBUG
        .onChange(of: probedReactions, initial: true) {
            // The chips are native, so no page snapshot shows them: the slot probe logs what each row holds.
            for (key, target) in probedReactions.sorted(by: { $0.key < $1.key }) {
                let chips = target.reactions.map { "\($0.kind):\($0.count)\($0.viewerReacted ? "*" : "")" }
                let text = chips.isEmpty ? "none" : chips.joined(separator: ",")
                UITiming.probe("slot-probe", "creact-\(key) reactions \(text)")
            }
        }
        .onChange(of: general?.launchDelete?.target, initial: true) {
            guard let general, let request = general.launchDelete else { return }
            general.launchDelete = nil
            let confirmation = PRCommentMenu.deleteConfirmation(
                request.target, number: number, model: general, github: session.github)
            window.presentModal(.confirmation(confirmation))
            UITiming.content("\(kind) \(number) action delete open")
            // As the modal's button does (`ModalHost`): the modal closes, then its action runs.
            if request.confirm {
                window.closeModal()
                confirmation.perform()
            } else {
                // Whether the modal is still up a second later (a tab or page change would have cancelled it).
                Task { [window, kind, number] in
                    try? await Task.sleep(for: .seconds(1))
                    UITiming.content("\(kind) \(number) action delete modal \(window.modal == nil ? "gone" : "shown")")
                }
            }
        }
        #endif
    }

    #if DEBUG
    /// The reaction rows the slot probe logs (none without it, so nothing is compared on a long page).
    private var probedReactions: [String: PRReactionTarget] {
        GitHubHTMLProbe.slotsEnabled ? timeline.reactions : [:]
    }
    #endif

    /// Only the slots this page's HTML made get a view: the avatars of `timeline.avatars` (a deleted account's as
    /// "ghost"), the chevrons and the reply rows, of review threads and of general threads (`timeline.general`), and
    /// each comment's menu, editor, reaction row and add-reaction button. A thread collapsed by a click drops its reply
    /// row at once, before the page is measured again without its slot.
    @ViewBuilder private func overlay(
        _ slot: HostedHTMLSlot, threads: [Int: HostedReviewThread], expanded: [Int: Bool],
        generalExpanded: [Int: Bool], busy: Bool
    ) -> some View {
        if slot.id.hasPrefix("avatar-") {
            let user = timeline.avatars[slot.id]
            GitHubUserAvatar(login: user?.login ?? "ghost", id: user?.id, avatarURL: user?.avatarURL,
                             size: slot.frame.width, avatars: avatars)
        } else if let thread = Self.thread(of: slot, "chevron-", in: threads) {
            chevron(thread, collapsed: PRTimeline.isCollapsed(
                thread, expanded: expanded, collapsesReplies: timeline.collapsesReplies),
                    fills: slot.frame.width > Self.chevronWidth)
        } else if let thread = Self.thread(of: slot, "reply-", in: threads),
                  timeline.threadsStayOpen
                    || !PRTimeline.isCollapsed(thread, expanded: expanded, collapsesReplies: timeline.collapsesReplies) {
            measured(PRReplyRow(session: session, number: number, thread: thread,
                                resolveUnavailable: self.threads?.resolveUnavailable, width: slot.frame.width,
                                stacked: timeline.stackedReplies),
                     slot: slot)
        } else if let general, let thread = Self.general(of: slot, "gchevron-", in: timeline.general) {
            let collapsed = PRTimeline.isCollapsed(thread, expanded: generalExpanded)
            PRThreadChevron(collapsed: collapsed, subject: "\(thread.root.user?.login ?? "ghost")'s comment",
                            fills: slot.frame.width > Self.chevronWidth) {
                general.generalExpanded[thread.root.id] = collapsed
            }
        } else if let general, let thread = Self.general(of: slot, "greply-", in: timeline.general),
                  !PRTimeline.isCollapsed(thread, expanded: generalExpanded) {
            measured(PRGeneralReplyRow(session: session, number: number, kind: kind, thread: thread, model: general,
                                       width: slot.frame.width, stacked: timeline.stackedReplies),
                     slot: slot)
        } else if let general, let target = Self.comment(of: slot, "cmenu-", in: timeline.comments),
                  timeline.headerDelete {
            // Azure DevOps's icons on the menu's slot: Quote reply, then Delete.
            HStack(spacing: 6) {
                if target.quote != nil {
                    PRCommentQuoteButton(target: target, model: general, busy: busy)
                }
                if target.canDelete {
                    PRCommentDeleteButton(session: session, number: number, target: target, model: general,
                                          window: window, busy: busy)
                }
            }
        } else if let general, let target = Self.comment(of: slot, "cmenu-", in: timeline.comments) {
            PRCommentMenu(session: session, number: number, kind: kind, target: target, model: general,
                          window: window, busy: busy, editsInHeader: timeline.headerEdit)
        } else if let general, let target = Self.comment(of: slot, "cpen-", in: timeline.comments) {
            PRCommentEditButton(number: number, kind: kind, target: target, model: general, busy: busy)
        } else if let general, let target = Self.comment(of: slot, "cedit-", in: timeline.comments),
                  general.editingComments.contains(target.key) {
            measured(PRCommentEditor(session: session, number: number, target: target, model: general), slot: slot)
        } else if let target = Self.comment(of: slot, "csugg-", in: timeline.comments), target.suggestionButtons {
            PRSuggestionButtons(session: session, number: number, target: target, busy: busy)
        } else if let general, slot.id.hasPrefix("cshow-") {
            let key = String(slot.id.dropFirst("cshow-".count))
            PRHiddenToggle(shown: general.revealedComments.contains(key)) {
                if general.revealedComments.remove(key) == nil { general.revealedComments.insert(key) }
            }
        } else if slot.id == "creact-d", let itemReactions {
            PRItemReactionRow(reactions: itemReactions, trailing: timeline.reactionsInHeader)
        } else if let general, let target = Self.reactions(of: slot, "creact-", in: timeline.reactions) {
            PRReactionRow(session: session, number: number, target: target, model: general, busy: busy,
                          trailing: timeline.reactionsInHeader)
        } else if let general, let target = Self.reactions(of: slot, "cadd-", in: timeline.reactions) {
            PRReactionAddButton(session: session, number: number, target: target, kinds: timeline.reactionKinds,
                                model: general, busy: busy)
        }
    }

    /// The comment of a `creact-<key>` or `cadd-<key>` slot.
    private static func reactions(
        of slot: HostedHTMLSlot, _ prefix: String, in reactions: [String: PRReactionTarget]
    ) -> PRReactionTarget? {
        guard slot.id.hasPrefix(prefix) else { return nil }
        return reactions[String(slot.id.dropFirst(prefix.count))]
    }

    /// The comment of a `cmenu-<key>`, `cpen-<key>` or `cedit-<key>` slot.
    private static func comment(
        of slot: HostedHTMLSlot, _ prefix: String, in comments: [String: PRCommentTarget]
    ) -> PRCommentTarget? {
        guard slot.id.hasPrefix(prefix) else { return nil }
        return comments[String(slot.id.dropFirst(prefix.count))]
    }

    /// A reply row on its slot: its own height, not the slot's, which takes it (`replyHeights`).
    private func measured(_ row: some View, slot: HostedHTMLSlot) -> some View {
        row
            .padding(.vertical, 8)
            .fixedSize(horizontal: false, vertical: true)
            .onGeometryChange(for: CGFloat.self) { ceil($0.size.height) } action: { height in
                replyHeights[slot.id] = height
                #if DEBUG
                if GitHubHTMLProbe.slotsEnabled {
                    UITiming.probe("slot-probe", "\(slot.id) row-height \(Int(height))")
                }
                #endif
            }
    }

    /// The general thread of a `gchevron-<root>` or `greply-<root>` slot.
    private static func general(
        of slot: HostedHTMLSlot, _ prefix: String, in threads: [Int: PRGeneralThread]
    ) -> PRGeneralThread? {
        guard slot.id.hasPrefix(prefix) else { return nil }
        return Int(slot.id.dropFirst(prefix.count)).flatMap { threads[$0] }
    }

    /// A chevron slot's width in a header (the stylesheet's); a wider one is an Activity summary row, all of it a
    /// click target.
    private static let chevronWidth: CGFloat = 20

    /// The thread of a `chevron-<root>` or `reply-<root>` slot.
    private static func thread(
        of slot: HostedHTMLSlot, _ prefix: String, in threads: [Int: HostedReviewThread]
    ) -> HostedReviewThread? {
        guard slot.id.hasPrefix(prefix) else { return nil }
        return Int(slot.id.dropFirst(prefix.count)).flatMap { threads[$0] }
    }

    /// The thread's chevron: a click expands or collapses it at once (the user's choice, kept across reloads), and
    /// the page follows with the patch.
    private func chevron(_ thread: HostedReviewThread, collapsed: Bool, fills: Bool) -> some View {
        PRThreadChevron(collapsed: collapsed, subject: thread.path, fills: fills) {
            session.pullDetail.threadExpanded[thread.id] = collapsed
        }
    }
}

/// A thread's chevron, review or general: `toggle` expands or collapses it.
private struct PRThreadChevron: View {
    let collapsed: Bool
    /// What the conversation is on, for VoiceOver (a path, "reviewer's comment").
    let subject: String
    /// On an Activity summary row's slot: the chevron at its leading edge, a click anywhere on the row toggles.
    var fills = false
    let toggle: () -> Void

    var body: some View {
        if fills {
            ZStack(alignment: .leading) {
                Color.clear
                    .contentShape(Rectangle())
                    .onTapGesture(perform: toggle)
                button
                    .padding(.leading, 10)
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
        } else {
            button
        }
    }

    private var button: some View {
        Button(action: toggle) {
            Image(systemName: "chevron.right")
                .font(.system(size: 10, weight: .bold))
                .rotationEffect(.degrees(collapsed ? 0 : 90))
                .foregroundStyle(.secondary)
                .frame(width: 16, height: 16)
        }
        .buttonStyle(RowIconButtonStyle())
        .help(collapsed ? "Show the conversation" : "Hide the conversation")
        .accessibilityLabel(collapsed ? "Expand the conversation on \(subject)"
                            : "Collapse the conversation on \(subject)")
    }
}

/// A review thread's reply row, on the slot under its comments: "Write a reply" (a text box: Return starts a new line,
/// ⌘↩ sends; 1 to 6 lines, then it scrolls), Reply, and "Resolve conversation" ("Unresolve conversation" on a resolved
/// thread) when GitHub lets the user do it. When the threads' states did not load, a caption says resolving is
/// unavailable and its tooltip says why. In a slot narrower than `oneLineWidth`, the buttons go on their own line under
/// the box, which takes the whole width. The draft is the model's (`replyDrafts`), written on every keystroke and read
/// here only, so a keystroke updates this row, not the page, and nothing is lost when the box loses focus. A click
/// shows its busy state at once (both buttons off, the box too while its reply posts), the spinner after
/// `DelayedSpinner.delay`.
private struct PRReplyRow: View {
    let session: RepoSession
    let number: Int
    let thread: HostedReviewThread
    let resolveUnavailable: String?
    /// The slot's width.
    let width: CGFloat
    /// The buttons always on their own line under the box (`PRGeneralOptions.stackedReplies`).
    var stacked = false
    @FocusState private var focused: Bool

    /// A box of about 200 pt beside Reply and "Unresolve conversation".
    private static let oneLineWidth: CGFloat = 440

    var body: some View {
        let model = session.pullDetail
        let draft = Binding {
            model.replyDrafts[thread.id] ?? ""
        } set: {
            model.replyDrafts[thread.id] = $0.isEmpty ? nil : $0
        }
        let text = draft.wrappedValue.trimmingCharacters(in: .whitespacesAndNewlines)
        let running = model.busy[number]
        // The pending review's: Reply goes into it where the host routes it (GitHub, while one exists), else a second
        // button adds to it ("Start a review", "Add review comment").
        let client = session.github.api?.client
        let detail = model.state.value
        let routes = client.map { detail?.routesIntoPending($0) ?? false } ?? false
        let pendingTitle = client.flatMap { detail?.pendingButton($0) }
        // One layout that changes, not two branches: the box keeps its focus when the slot crosses `oneLineWidth`.
        // Beside the box, the buttons sit on its last line, so they stay by the caret as it grows.
        let layout = stacked || width < Self.oneLineWidth
            ? AnyLayout(VStackLayout(alignment: .leading, spacing: 8))
            : AnyLayout(HStackLayout(alignment: .lastTextBaseline, spacing: 8))
        layout {
            PRReplyEditor(draft: draft, focused: $focused, isFocused: focused, disabled: replying(running),
                          label: "Reply to the conversation on \(thread.path)")
            HStack(spacing: 8) {
                Button {
                    guard !text.isEmpty else { return }
                    model.perform(.reply(rootID: thread.id, body: text), on: number, github: session.github)
                } label: {
                    HStack(spacing: 6) {
                        if replying(running) { DelayedSpinner(detail: "pr \(number) reply") }
                        Text(routes ? PullRequestDetail.addReviewComment : "Reply")
                    }
                }
                .buttonStyle(RowTextButtonStyle(formRow: true, prominent: true))
                // Each expanded thread has a Reply button: the shortcut is only the focused row's.
                .keyboardShortcut(focused ? KeyboardShortcut(.return, modifiers: .command) : nil)
                .disabled(text.isEmpty || running != nil)
                .help(routes ? "Add to your pending review (⌘↩)" : "Reply (⌘↩)")
                if let pendingTitle {
                    Button {
                        guard !text.isEmpty else { return }
                        model.perform(.pendingReply(rootID: thread.id, body: text), on: number, github: session.github)
                    } label: {
                        Text(pendingTitle)
                    }
                    .buttonStyle(RowTextButtonStyle(formRow: true))
                    .disabled(text.isEmpty || running != nil)
                    .help("Add to your pending review, published when you finish it")
                }
                if session.github.offers(.resolveThreads) { resolveControl(running) }
            }
            .fixedSize()
        }
        .onChange(of: model.quoteFocus, initial: true) { _, key in
            // Quote reply filled this box (`PullRequestDetailModel.quote`).
            guard key == PRQuoteTarget.thread(thread.id).focusKey else { return }
            focused = true
            model.quoteFocus = nil
        }
    }

    /// Resolve or Unresolve, as GitHub lets the user do it on this thread, or the caption saying why neither shows.
    @ViewBuilder private func resolveControl(_ running: PullRequestAction?) -> some View {
        if let reason = resolveUnavailable {
            Text("Resolving unavailable")
                .font(.settingsCaption)
                .foregroundStyle(.secondary)
                .fixedSize()
                .help(reason)
        } else if let state = thread.state, state.isResolved ? state.viewerCanUnresolve : state.viewerCanResolve {
            Button {
                session.pullDetail.perform(.resolve(thread: state, resolved: !state.isResolved), on: number,
                                           github: session.github)
            } label: {
                HStack(spacing: 6) {
                    if resolving(running) { DelayedSpinner(detail: "pr \(number) resolve") }
                    Text(PRTimeline.resolveTitle(resolved: state.isResolved, kind: session.github.kind))
                }
            }
            .buttonStyle(RowTextButtonStyle(formRow: true))
            .disabled(running != nil)
            .fixedSize()
        }
    }

    /// This thread's reply is posting (or going into the pending review).
    private func replying(_ action: PullRequestAction?) -> Bool {
        switch action {
        case .reply(let root, _)?, .pendingReply(let root, _)?: root == thread.id
        default: false
        }
    }

    /// This thread is being resolved or unresolved.
    private func resolving(_ action: PullRequestAction?) -> Bool {
        if case .resolve(let state, _)? = action { return state.id == thread.state?.id }
        return false
    }
}

/// A reply row's comment box: the comment box's look (`settingsTextEditor`), with the row's own focus (`focused`):
/// ⌘↩ belongs to the focused row only. A `TextEditor` has no height of its own, so a hidden copy of the draft gives it
/// one: 1 to 6 lines at its width (NSTextView's 5 pt line padding on each side; a trailing new line is a line), with
/// the editor drawn on it. Its scroller never shows, so its lines wrap where the copy's do.
private struct PRReplyEditor: View {
    let draft: Binding<String>
    let focused: FocusState<Bool>.Binding
    /// The row's focus as a value: the chrome redraws when it changes.
    let isFocused: Bool
    let disabled: Bool
    /// VoiceOver's name for the box.
    let label: String
    /// What the empty box says.
    var placeholder = "Write a reply"
    /// The most lines it grows to before it scrolls.
    var maxLines = 6
    @Environment(\.tabIsShown) private var tabIsShown

    var body: some View {
        let text = draft.wrappedValue
        Text(verbatim: text.isEmpty || text.hasSuffix("\n") ? text + " " : text)
            .font(.body)
            .lineLimit(1...maxLines)
            .padding(.horizontal, 5)
            .frame(maxWidth: .infinity, alignment: .leading)
            .hidden()
            .overlay {
                // Unmounted in a kept-alive tab that is not shown, out of the key view loop (`settingsTextEditor`).
                if tabIsShown {
                    TextEditor(text: draft)
                        .font(.body)
                        .scrollContentBackground(.hidden)
                        .scrollIndicators(.never)
                        .focused(focused)
                        .accessibilityLabel(label)
                }
            }
            .overlay(alignment: .topLeading) {
                if text.isEmpty {
                    Text(placeholder)
                        .foregroundStyle(.tertiary)
                        .lineLimit(1)
                        .padding(.horizontal, 5)
                        .allowsHitTesting(false)
                }
            }
            .padding(.horizontal, 6)
            .padding(.vertical, 6)
            .modifier(SettingsInputChrome(focused: isFocused))
            .disabled(disabled)
    }
}

/// A general thread's reply row, on the slot under its root and replies, laid out like `PRReplyRow`: "Write a reply",
/// Reply (where the host has general replies), and "Resolve conversation" ("Unresolve conversation" on a resolved
/// thread) on a resolvable root. It acts through `model`, the pull request's or the issue's detail, which patches the
/// page at once and writes off the main actor (`PRGeneralThreadModel`); the draft is the model's
/// (`generalReplyDrafts`). A click shows its busy state at once (both buttons off, the box too while its reply posts),
/// the spinner after `DelayedSpinner.delay`.
private struct PRGeneralReplyRow: View {
    let session: RepoSession
    let number: Int
    /// The timing log's word for the item (`pr`, `issue`).
    let kind: String
    let thread: PRGeneralThread
    let model: any PRGeneralThreadModel
    /// The slot's width.
    let width: CGFloat
    /// The buttons always on their own line under the box (`PRGeneralOptions.stackedReplies`).
    var stacked = false
    @FocusState private var focused: Bool

    /// A box of about 200 pt beside Reply and "Unresolve conversation" (`PRReplyRow`'s).
    private static let oneLineWidth: CGFloat = 440

    var body: some View {
        let root = thread.root
        let draft = Binding {
            model.generalReplyDrafts[root.id] ?? ""
        } set: {
            model.generalReplyDrafts[root.id] = $0.isEmpty ? nil : $0
        }
        let text = draft.wrappedValue.trimmingCharacters(in: .whitespacesAndNewlines)
        let busy = model.isBusy(number)
        let running = model.runningGeneral(on: number)
        let replying = if case .reply(let target, _)? = running { target.id == root.id } else { false }
        let resolving = if case .resolve(let target, _)? = running { target.id == root.id } else { false }
        let replies = session.github.offers(.generalReplies)
        let layout = stacked || width < Self.oneLineWidth
            ? AnyLayout(VStackLayout(alignment: .leading, spacing: 8))
            : AnyLayout(HStackLayout(alignment: .lastTextBaseline, spacing: 8))
        layout {
            if replies {
                PRReplyEditor(draft: draft, focused: $focused, isFocused: focused, disabled: replying,
                              label: "Reply to \(root.user?.login ?? "ghost")'s comment")
            }
            HStack(spacing: 8) {
                if replies {
                    Button {
                        guard !text.isEmpty else { return }
                        model.perform(.reply(root: root, body: text), on: number, github: session.github)
                    } label: {
                        HStack(spacing: 6) {
                            if replying { DelayedSpinner(detail: "\(kind) \(number) greply") }
                            Text("Reply")
                        }
                    }
                    .buttonStyle(RowTextButtonStyle(formRow: true, prominent: true))
                    .keyboardShortcut(focused ? KeyboardShortcut(.return, modifiers: .command) : nil)
                    .disabled(text.isEmpty || busy)
                    .help("Reply (⌘↩)")
                }
                if thread.resolvable {
                    Button {
                        model.perform(.resolve(root: root, resolved: !thread.isResolved), on: number,
                                      github: session.github)
                    } label: {
                        HStack(spacing: 6) {
                            if resolving { DelayedSpinner(detail: "\(kind) \(number) gresolve") }
                            Text(PRTimeline.resolveTitle(resolved: thread.isResolved, kind: session.github.kind))
                        }
                    }
                    .buttonStyle(RowTextButtonStyle(formRow: true))
                    .disabled(busy)
                    .fixedSize()
                }
            }
            .fixedSize()
        }
        .onChange(of: model.quoteFocus, initial: true) { _, key in
            // Quote reply filled this box (`PRGeneralThreadModel.quote`).
            guard replies, key == PRQuoteTarget.general(root: root.id).focusKey else { return }
            focused = true
            model.quoteFocus = nil
        }
    }
}

/// A comment's "…" menu, on the slot at the end of its header: Edit (its editor opens in place of its body at once),
/// Quote reply (`PRGeneralThreadModel.quote`), Copy Markdown (its raw text to the pasteboard), the suggestion's and
/// Hide's items and Delete… (the app's own confirmation first), as the layout, the host and the comment's rights allow;
/// a pending comment's Edit and Delete go through the host's pending calls (`PRGeneralAction.run`). Off while an
/// action runs on
/// the item. A glyph with a hover circle (`RowIconButtonStyle`'s look) that opens an `NSMenu` on click, not a `Menu` or
/// a `Button`: a long page has one on each of the viewer's comments, and on the 600-comment stub PR (300 of them) the
/// page settled about 125 ms later with `Menu`s or `Button`s, about 60 ms with this.
private struct PRCommentMenu: View {
    let session: RepoSession
    let number: Int
    /// The timing log's word for the item (`pr`, `issue`).
    let kind: String
    let target: PRCommentTarget
    let model: any PRGeneralThreadModel
    /// The page's window, for Delete's confirmation, and whether an action runs on the item: read once by the page,
    /// not by each menu.
    let window: WindowModel
    let busy: Bool
    /// Edit is the header's own icon (`PRCommentEditButton`): the menu holds Delete only.
    var editsInHeader = false

    @State private var hovered = false

    var body: some View {
        Image(systemName: "ellipsis")
            .font(.system(size: 11, weight: .bold))
            .foregroundStyle(.secondary)
            .frame(width: 18, height: 18)
            .background { Circle().fill(hovered && !busy ? Palette.hoverFill : .clear).padding(-3) }
            .contentShape(Rectangle())
            .opacity(busy ? 0.45 : 1)
            .onHover { hovered = $0 }
            .onTapGesture { if !busy { open() } }
            .help(help)
            .accessibilityElement()
            .accessibilityAddTraits(.isButton)
            .accessibilityLabel("Actions on \(target.subject)")
            .accessibilityAction { if !busy { open() } }
    }

    /// "Edit, quote, copy or delete the comment", with what the menu holds.
    private var help: String {
        let hide: String? = switch target.hide {
        case .hide?: "hide"
        case .unhide?: "unhide"
        case nil: nil
        }
        let verbs = [target.canEdit && !editsInHeader ? "edit" : nil, target.quote != nil ? "quote" : nil,
                     target.copyMarkdown ? "copy" : nil, target.suggestion != nil && !target.suggestionButtons ? "apply the suggestion of" : nil,
                     hide, target.canDelete ? "delete" : nil]
            .compactMap { $0 }
        let list = verbs.count > 1 ? verbs.dropLast().joined(separator: ", ") + " or " + verbs[verbs.count - 1]
            : verbs.first ?? ""
        let subject = target.isDescription ? " the description" : " the comment"
        return list.prefix(1).uppercased() + list.dropFirst() + subject
    }

    /// The menu, under the pointer (the click's place), in the host's order: Edit, Quote reply, Copy Markdown, the
    /// suggestion's item, Hide or Unhide, Delete.
    private func open() {
        var entries: [MenuEntry] = []
        if target.canEdit, !editsInHeader {
            entries.append(.action("Edit") { [model, target, kind, number] in
                model.beginEdit(target)
                UITiming.content("\(kind) \(number) action edit open")
            })
        }
        if target.quote != nil {
            entries.append(.action("Quote reply") { [model, target] in model.quote(target) })
        }
        if target.copyMarkdown {
            // The raw markdown as the host has it (never its HTML); no network.
            entries.append(.action("Copy Markdown") { [target] in
                NSPasteboard.general.clearContents()
                NSPasteboard.general.setString(target.body, forType: .string)
            })
        }
        switch target.suggestion {
        case .apply? where target.suggestionButtons: break
        case .apply?:
            entries.append(.action("Apply suggestion") { [model, target, number, session] in
                model.applySuggestion(target, on: number, github: session.github)
            })
        case .open(let url)?:
            entries.append(.action("Apply on \(session.github.kind.name)") { GitHubLinks.open(url) })
        case nil: break
        }
        switch target.hide {
        case .hide(let reasons)?:
            // The host's reasons (`PRHiddenReason`'s words); it collapses at once, its Show toggle closed.
            entries.append(.submenu("Hide", reasons.compactMap { reason in
                PRHiddenReason.title(reason).map { title in
                    .action(title) { [model, target, number, session] in
                        model.revealedComments.remove(target.key)
                        model.perform(.hide(target, reason: reason), on: number, github: session.github)
                    }
                }
            }))
        case .unhide?:
            entries.append(.action("Unhide") { [model, target, number, session] in
                model.perform(.unhide(target), on: number, github: session.github)
            })
        case nil: break
        }
        if target.canDelete {
            entries.append(.action("Delete…", destructive: true) { [window, model, target, number, session] in
                window.presentModal(.confirmation(Self.deleteConfirmation(
                    target, number: number, model: model, github: session.github)))
            })
        }
        MenuBuilder.menu(entries).popUp(positioning: nil, at: NSEvent.mouseLocation, in: nil)
    }

    /// Delete's confirmation, in the window's modal: its button deletes the comment (shown gone at once, then written).
    static func deleteConfirmation(
        _ target: PRCommentTarget, number: Int, model: any PRGeneralThreadModel, github: HostingStore
    ) -> ModalConfirmation {
        let host = github.kind.name
        return ModalConfirmation(
            title: "Delete this comment?",
            message: "The comment is deleted on \(host) for everyone. This cannot be undone.",
            button: "Delete Comment", isDestructive: true,
            perform: { model.perform(.delete(target), on: number, github: github) })
    }
}

/// The Show / Hide toggle of a comment hidden on the host, on its header's slot (`cshow-<key>`): a click shows or hides
/// its text here at once (the page's patch opens the slot), never on the host. A text with a tap, not a `Button`, as
/// `PRCommentMenu`: a long page has many.
private struct PRHiddenToggle: View {
    let shown: Bool
    let toggle: () -> Void

    @State private var hovered = false

    var body: some View {
        Text(shown ? "Hide" : "Show")
            .font(.system(size: 11, weight: .medium))
            .foregroundStyle(hovered ? .primary : .secondary)
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .contentShape(Rectangle())
            .onHover { hovered = $0 }
            .onTapGesture(perform: toggle)
            .help(shown ? "Hide the hidden comment's text again" : "Show the hidden comment's text")
            .accessibilityElement()
            .accessibilityAddTraits(.isButton)
            .accessibilityLabel(shown ? "Hide the comment's text" : "Show the hidden comment's text")
            .accessibilityAction { toggle() }
    }
}

/// A comment's Edit icon, on the slot in its header after the add-reaction button (GitLab's page, where the "…" menu
/// holds Delete only): a pencil with `PRCommentMenu`'s hover circle; a click opens the in-place editor at once. Off
/// while an action runs on the item. A glyph with a tap, not a `Button`, as `PRCommentMenu`: a long page has many.
struct PRCommentEditButton: View {
    let number: Int
    /// The timing log's word for the item (`pr`, `issue`).
    let kind: String
    let target: PRCommentTarget
    let model: any PRGeneralThreadModel
    let busy: Bool

    @State private var hovered = false

    var body: some View {
        Image(systemName: "pencil")
            .font(.system(size: 12, weight: .semibold))
            .foregroundStyle(.secondary)
            .frame(width: 18, height: 18)
            .background { Circle().fill(hovered && !busy ? Palette.hoverFill : .clear).padding(-3) }
            .contentShape(Rectangle())
            .opacity(busy ? 0.45 : 1)
            .onHover { hovered = $0 }
            .onTapGesture { if !busy { edit() } }
            .help(target.isDescription ? "Edit the description" : "Edit the comment")
            .accessibilityElement()
            .accessibilityAddTraits(.isButton)
            .accessibilityLabel("Edit \(target.subject)")
            .accessibilityAction { if !busy { edit() } }
    }

    private func edit() {
        model.beginEdit(target)
        UITiming.content("\(kind) \(number) action edit open")
    }
}

/// A comment's Quote reply icon, on its "…" menu's slot before Delete (Azure DevOps's page,
/// `PRPageLayout.headerDelete`): a quote glyph with `PRCommentMenu`'s hover circle; a click fills the reply box at
/// once (`PRGeneralThreadModel.quote`). Off while an action runs on the item.
private struct PRCommentQuoteButton: View {
    let target: PRCommentTarget
    let model: any PRGeneralThreadModel
    let busy: Bool

    @State private var hovered = false

    var body: some View {
        Image(systemName: "text.quote")
            .font(.system(size: 12, weight: .semibold))
            .foregroundStyle(.secondary)
            .frame(width: 18, height: 18)
            .background { Circle().fill(hovered && !busy ? Palette.hoverFill : .clear).padding(-3) }
            .contentShape(Rectangle())
            .opacity(busy ? 0.45 : 1)
            .onHover { hovered = $0 }
            .onTapGesture { if !busy { model.quote(target) } }
            .help("Quote reply")
            .accessibilityElement()
            .accessibilityAddTraits(.isButton)
            .accessibilityLabel("Quote \(target.author)'s comment in a reply")
            .accessibilityAction { if !busy { model.quote(target) } }
    }
}

/// A comment's Delete icon, on its "…" menu's slot (Azure DevOps's page, `PRPageLayout.headerDelete`): a trash with
/// `PRCommentMenu`'s hover circle; a click opens the menu's Delete confirmation. Off while an action runs on the item.
private struct PRCommentDeleteButton: View {
    let session: RepoSession
    let number: Int
    let target: PRCommentTarget
    let model: any PRGeneralThreadModel
    let window: WindowModel
    let busy: Bool

    @State private var hovered = false

    var body: some View {
        Image(systemName: "trash")
            .font(.system(size: 12, weight: .semibold))
            .foregroundStyle(.secondary)
            .frame(width: 18, height: 18)
            .background { Circle().fill(hovered && !busy ? Palette.hoverFill : .clear).padding(-3) }
            .contentShape(Rectangle())
            .opacity(busy ? 0.45 : 1)
            .onHover { hovered = $0 }
            .onTapGesture { if !busy { delete() } }
            .help("Delete the comment")
            .accessibilityElement()
            .accessibilityAddTraits(.isButton)
            .accessibilityLabel("Delete \(target.author)'s comment")
            .accessibilityAction { if !busy { delete() } }
    }

    private func delete() {
        window.presentModal(.confirmation(PRCommentMenu.deleteConfirmation(
            target, number: number, model: model, github: session.github)))
    }
}

/// The item's own reactions for the description's row: the host's kinds, the given ones, whether an action runs on
/// the item, the noun for VoiceOver ("pull request", "issue") and the write (a kind, add or remove).
struct PRItemReactions {
    let kinds: [String]
    let given: [HostedReaction]
    let busy: Bool
    let noun: String
    let perform: (String, Bool) -> Void
}

/// The description's reaction row (GitHub's): the picker, then a chip per given kind. A click changes the row at once
/// (the detail's optimistic `itemReaction`), off while an action runs on the item.
private struct PRItemReactionRow: View {
    let reactions: PRItemReactions
    /// In the description's header (`PRGeneralOptions.reactionsInHeader`): the chips, then the picker, at the trailing
    /// end, as a comment's header has them.
    var trailing = false

    var body: some View {
        HStack(spacing: 6) {
            if !trailing { picker }
            ForEach(reactions.given.filter { !trailing || $0.count > 0 }, id: \.kind) { reaction in
                PRReactionChip(reaction: reaction, busy: reactions.busy) {
                    guard !reactions.busy else { return }
                    reactions.perform(reaction.kind, !reaction.viewerReacted)
                }
            }
            if trailing { picker }
        }
        // Centered in the slot's height (22, a chip's): the picker alone (18) would sit at its top, above the header's
        // other buttons.
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: trailing ? .trailing : .leading)
    }

    private var picker: some View {
        PRReactionPicker(kinds: reactions.kinds, reactions: reactions.given, busy: reactions.busy,
                         label: "Add a reaction to the \(reactions.noun)") { kind, add in
            reactions.perform(kind, add)
        }
    }
}

/// A comment's (or the description's) in-place editor, on the slot after its body (hidden meanwhile): its raw markdown
/// in a box that grows to 12 lines, Cancel (Esc) and Save (⌘↩). Save shows the new body at once and writes it off the
/// main actor (`PRGeneralAction.edit`); it is off while the box is empty or an action runs on the item. The text is
/// the model's (`commentEditDrafts`), written on every keystroke and read here only.
private struct PRCommentEditor: View {
    let session: RepoSession
    let number: Int
    let target: PRCommentTarget
    let model: any PRGeneralThreadModel
    @FocusState private var focused: Bool

    var body: some View {
        let key = target.key
        let draft = Binding {
            model.commentEditDrafts[key] ?? ""
        } set: {
            model.commentEditDrafts[key] = $0
        }
        // Trimmed only to tell an empty box: Save sends the text as typed (indented code, trailing newlines).
        let isEmpty = draft.wrappedValue.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
        VStack(alignment: .trailing, spacing: 8) {
            PRReplyEditor(draft: draft, focused: $focused, isFocused: focused, disabled: false,
                          label: "Edit \(target.subject)",
                          placeholder: target.isDescription ? "Add a description" : "Write a comment", maxLines: 12)
            HStack(spacing: 8) {
                Button("Cancel") { model.endEdit(key) }
                    .buttonStyle(RowTextButtonStyle(formRow: true))
                    // Esc, only in the focused editor (as Save's ⌘↩).
                    .keyboardShortcut(focused ? .cancelAction : nil)
                    .help("Cancel (Esc)")
                Button("Save") {
                    model.perform(.edit(target, body: draft.wrappedValue), on: number, github: session.github)
                }
                    .buttonStyle(RowTextButtonStyle(formRow: true, prominent: true))
                    // Each open editor has a Save button: the shortcut is only the focused one's.
                    .keyboardShortcut(focused ? KeyboardShortcut(.return, modifiers: .command) : nil)
                    .disabled(isEmpty || model.isBusy(number))
                    .help("Save (⌘↩)")
            }
            .fixedSize()
        }
        // The keyboard in the box as it opens (next turn, once it is in the window), so Esc and ⌘↩ are its own.
        .onAppear { DispatchQueue.main.async { focused = true } }
    }
}

/// A comment's suggestion buttons, on the slot under its body (GitLab's, `PRGeneralOptions.suggestionButtons`):
/// "Apply suggestion" and "Add suggestion to batch"; once batched, "Apply suggestions (N)" (the whole batch as one
/// commit) and "Remove from batch". A batch toggle changes no HTML (`PullRequestDetailModel.suggestionBatch`). Off
/// while an action runs on the pull request.
private struct PRSuggestionButtons: View {
    let session: RepoSession
    let number: Int
    let target: PRCommentTarget
    let busy: Bool

    var body: some View {
        let model = session.pullDetail
        let batched = if case .apply(let id)? = target.suggestion { model.suggestionBatch[id] != nil } else { false }
        let count = model.suggestionBatch.count
        HStack(spacing: 8) {
            if batched {
                Button("Remove from batch") { model.toggleBatch(target) }
                    .buttonStyle(RowTextButtonStyle(formRow: true))
                Button(count == 1 ? "Apply suggestion" : "Apply suggestions (\(count))") {
                    model.applyBatch(on: number, github: session.github)
                }
                .buttonStyle(RowTextButtonStyle(formRow: true, prominent: true))
                .help("Commit every suggestion of the batch as one")
            } else {
                Button("Add suggestion to batch") { model.toggleBatch(target) }
                    .buttonStyle(RowTextButtonStyle(formRow: true))
                    .help("Apply it later with the others, as one commit")
                Button("Apply suggestion") { model.applySuggestion(target, on: number, github: session.github) }
                    .buttonStyle(RowTextButtonStyle(formRow: true, prominent: count == 0))
                    .help("Commit this suggestion on the source branch")
            }
        }
        .disabled(busy)
        .fixedSize()
        .frame(maxWidth: .infinity, alignment: .leading)
    }
}

/// A comment's reaction row, on the slot after its body (only a comment with reactions has one): a chip per kind
/// (its emoji and count, highlighted when the viewer gave it; a click adds or removes the viewer's own). Each click
/// changes the row at once and writes off the main actor through `model` (`PRGeneralAction.react`). Off while an
/// action runs on the item. Glyphs with a tap, not `Button`s, as `PRCommentMenu`: a long page has many.
private struct PRReactionRow: View {
    let session: RepoSession
    let number: Int
    let target: PRReactionTarget
    let model: any PRGeneralThreadModel
    let busy: Bool
    /// In a header (`PRGeneralOptions.reactionsInHeader`): at the slot's trailing edge, by the add button.
    var trailing = false

    var body: some View {
        HStack(spacing: 6) {
            ForEach(target.reactions.filter { !trailing || $0.count > 0 }, id: \.kind) { reaction in
                PRReactionChip(reaction: reaction, busy: busy) {
                    guard !busy else { return }
                    model.perform(.react(target, kind: reaction.kind, add: !reaction.viewerReacted), on: number,
                                  github: session.github)
                }
            }
        }
        .frame(maxWidth: .infinity, alignment: trailing ? .trailing : .leading)
    }
}

/// One reaction: its emoji and count in a capsule, in the accent color when the viewer gave it. The merge request's
/// award bar (`PRAwardBarCard`) uses it too.
struct PRReactionChip: View {
    let reaction: HostedReaction
    let busy: Bool
    let toggle: () -> Void
    @State private var hovered = false

    var body: some View {
        let mine = reaction.viewerReacted
        let name = PRReactionGlyph.name(reaction.kind)
        HStack(spacing: 4) {
            Text(PRReactionGlyph.glyph(reaction.kind))
                .font(.system(size: 12))
            Text("\(reaction.count)")
                .font(.system(size: 11, weight: .semibold))
                .monospacedDigit()
                .foregroundStyle(mine ? Color.accentColor : .secondary)
        }
        .padding(.horizontal, 7)
        .frame(height: 22)
        .background {
            Capsule().fill(mine ? Color.accentColor.opacity(0.18) : hovered && !busy ? Palette.hoverFill : .clear)
        }
        .overlay { Capsule().strokeBorder(mine ? Color.accentColor.opacity(0.7) : Palette.surfaceBorder) }
        .contentShape(Capsule())
        .opacity(busy ? 0.45 : 1)
        .onHover { hovered = $0 }
        .onTapGesture { toggle() }
        .help(mine ? "Remove your \(name) reaction" : "React with \(name)")
        .accessibilityElement()
        .accessibilityAddTraits(.isButton)
        .accessibilityLabel("\(name), \(reaction.count)\(mine ? ", including you" : "")")
        .accessibilityAction { toggle() }
    }
}

/// A comment's add-reaction button, on its slot in the header before the "…" menu: a smiley with `PRCommentMenu`'s
/// hover circle; a click opens the host's kinds under the pointer (the viewer's checked; a pick toggles one, through
/// `model` as a chip's click); a host with one kind gets `PRLikeButton` instead. Off while an action runs on the item.
private struct PRReactionAddButton: View {
    let session: RepoSession
    let number: Int
    let target: PRReactionTarget
    /// The host's kinds, in its picker's order.
    let kinds: [String]
    let model: any PRGeneralThreadModel
    let busy: Bool

    var body: some View {
        if kinds.count == 1, let kind = kinds.first {
            PRLikeButton(target: target, kind: kind, busy: busy) { add in
                model.perform(.react(target, kind: kind, add: add), on: number, github: session.github)
            }
        } else {
            PRReactionPicker(kinds: kinds, reactions: target.reactions, busy: busy,
                             label: "Add a reaction to \(target.author)'s comment") { kind, add in
                model.perform(.react(target, kind: kind, add: add), on: number, github: session.github)
            }
        }
    }
}

/// A host with one reaction kind (Azure DevOps's like): a thumbs-up with the count, in the accent color when the
/// viewer gave it; a click adds or removes the viewer's own at once, as a chip's click (no picker, no chip row).
/// Trailing in its slot (`slot-add like`, wider for the count). Off while `busy`.
private struct PRLikeButton: View {
    let target: PRReactionTarget
    let kind: String
    let busy: Bool
    let toggle: (_ add: Bool) -> Void
    @State private var hovered = false

    var body: some View {
        let reaction = target.reactions.first { $0.kind == kind }
        let mine = reaction?.viewerReacted ?? false
        let count = reaction?.count ?? 0
        HStack(spacing: 3) {
            // The kind's own emoji (yellow 👍 for a like), as the reaction chips draw it.
            Text(PRReactionGlyph.glyph(kind))
                .font(.system(size: 12))
            if count > 0 {
                Text("\(count)")
                    .font(.system(size: 11, weight: .semibold))
                    .monospacedDigit()
            }
        }
        .foregroundStyle(mine ? Color.accentColor : .secondary)
        .padding(.horizontal, 5)
        .frame(height: 18)
        .background {
            Capsule().fill(mine ? Color.accentColor.opacity(0.18) : hovered && !busy ? Palette.hoverFill : .clear)
        }
        .contentShape(Capsule())
        .opacity(busy ? 0.45 : 1)
        .onHover { hovered = $0 }
        .onTapGesture { if !busy { toggle(!mine) } }
        .help(mine ? "Remove your like" : "Like")
        .accessibilityElement()
        .accessibilityAddTraits(.isButton)
        .accessibilityLabel("Like \(target.author)'s comment, \(count)\(mine ? ", including you" : "")")
        .accessibilityAction { if !busy { toggle(!mine) } }
        // A count wider than the slot grows to the left, never clipped.
        .fixedSize()
        .frame(maxWidth: .infinity, alignment: .trailing)
    }
}

/// The add-reaction button of a comment (`PRReactionAddButton`) and of the merge request's award bar
/// (`PRAwardBarCard`): a smiley with `PRCommentMenu`'s hover circle; a click opens `kinds` under the pointer (the
/// viewer's, from `reactions`, checked); a pick calls `toggle` with the kind and whether to add it. Off while `busy`.
struct PRReactionPicker: View {
    /// The host's kinds, in its picker's order.
    let kinds: [String]
    let reactions: [HostedReaction]
    let busy: Bool
    /// VoiceOver's name for it.
    let label: String
    let toggle: (_ kind: String, _ add: Bool) -> Void
    @State private var hovered = false

    var body: some View {
        Image(systemName: "face.smiling")
            .font(.system(size: 12))
            .foregroundStyle(.secondary)
            .frame(width: 18, height: 18)
            .background { Circle().fill(hovered && !busy ? Palette.hoverFill : .clear).padding(-3) }
            .contentShape(Circle())
            .opacity(busy ? 0.45 : 1)
            .onHover { hovered = $0 }
            .onTapGesture { if !busy { open() } }
            .help("Add a reaction")
            .accessibilityElement()
            .accessibilityAddTraits(.isButton)
            .accessibilityLabel(label)
            .accessibilityAction { if !busy { open() } }
    }

    /// The host's kinds under the pointer (the click's place), the viewer's checked.
    private func open() {
        let mine = Set(reactions.filter(\.viewerReacted).map(\.kind))
        let entries = kinds.map { kind in
            MenuEntry.action("\(PRReactionGlyph.glyph(kind))  \(PRReactionGlyph.name(kind))",
                             checked: mine.contains(kind)) {
                guard !busy else { return }
                toggle(kind, !mine.contains(kind))
            }
        }
        MenuBuilder.menu(entries).popUp(positioning: nil, at: NSEvent.mouseLocation, in: nil)
    }
}

/// A reaction's emoji and name, by the host's name for it: GitHub's 8 kinds (REST `content`), GitLab's default 8 and
/// some other common GitLab emoji names. Another name shows as `:name:` (the host's own text for it, cut to
/// `maxUnknown` characters with "…"). For native views only (chips, menus, VoiceOver), never the page's HTML: an award
/// name is the host's text.
enum PRReactionGlyph {
    private nonisolated static let maxUnknown = 24

    private nonisolated static let table: [String: (glyph: String, name: String)] = [
        "+1": ("👍", "Thumbs up"), "-1": ("👎", "Thumbs down"), "laugh": ("😄", "Laugh"), "hooray": ("🎉", "Hooray"),
        "thumbsup": ("👍", "Thumbs up"), "thumbsdown": ("👎", "Thumbs down"), "laughing": ("😆", "Laughing"),
        "tada": ("🎉", "Tada"), "confused": ("😕", "Confused"), "heart": ("❤️", "Heart"), "rocket": ("🚀", "Rocket"),
        "eyes": ("👀", "Eyes"), "smile": ("😄", "Smile"), "smiley": ("😃", "Smiley"), "joy": ("😂", "Joy"),
        "slight_smile": ("🙂", "Slight smile"), "thinking": ("🤔", "Thinking"), "fire": ("🔥", "Fire"),
        "clap": ("👏", "Clap"), "raised_hands": ("🙌", "Raised hands"), "pray": ("🙏", "Pray"),
        "ok_hand": ("👌", "OK hand"), "muscle": ("💪", "Muscle"), "wave": ("👋", "Wave"), "100": ("💯", "100"),
        "star": ("⭐", "Star"), "sparkles": ("✨", "Sparkles"), "white_check_mark": ("✅", "Check mark"),
        "heavy_check_mark": ("✔️", "Check mark"), "x": ("❌", "Cross"), "warning": ("⚠️", "Warning"),
    ]

    nonisolated static func glyph(_ kind: String) -> String { table[kind]?.glyph ?? ":\(shown(kind)):" }
    nonisolated static func name(_ kind: String) -> String { table[kind]?.name ?? shown(kind) }

    /// An unknown name as shown: at most `maxUnknown` characters, the last one "…" when cut.
    private nonisolated static func shown(_ kind: String) -> String {
        kind.count > maxUnknown ? String(kind.prefix(maxUnknown - 1)) + "…" : kind
    }
}
