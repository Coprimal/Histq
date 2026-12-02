// Catch Up's sheet model: the candidate commits captured at the click (the rows above a commit, or the selected ones),
// the branches and authors that reach them with their check state, and the hidden context the send path sends. Each
// filter change rebuilds it off the main actor (`CatchUp.select`, the numstat of the capped commits not read yet,
// `.aiignore`, `AIPrompts.chatCatchUpContext`), so the estimate is of the exact text sent.
import Foundation
import HistqCore

/// One Catch Up sheet's state. The init only stores what was captured at the click and starts the first build; a
/// filter change cancels the build in flight and starts a new one, and only the latest build's result is applied
/// (`generation`). The sheet calls `cancel()` when it closes.
@Observable
@MainActor
final class CatchUpRequest: Identifiable {
    let id = UUID()

    /// The fixed sentence the model gets in place of the turn's label (no repository text); counted by the estimate.
    static let modelText = "Summarize what happened in these commits for someone catching up after time away."

    /// The branches that reach a candidate (`CatchUp.Selection.branches`); empty until the first build selected.
    private(set) var branches: [CatchUp.BranchTip] = []
    /// Every candidate's author, most commits first.
    private(set) var authors: [CatchUp.Author] = []
    /// The unchecked branches (full ref names) and authors (`CatchUp.Author.key`): empty, the default, is all checked.
    private(set) var uncheckedBranches: Set<String> = []
    private(set) var uncheckedAuthors: Set<String> = []
    /// A build finished (with a context or an error): the sheet shows its content from then on.
    private(set) var loaded = false
    /// True from a filter change until that state's build finishes.
    private(set) var building = true
    /// Why nothing can be sent (the stats could not be read, `.aiignore` is unreadable); nil otherwise.
    private(set) var error: String?
    /// The latest build's hidden context: its commits, files and lines are what the sheet shows.
    private(set) var context: AIPrompts.CatchUpContext?
    /// The `AIIgnore.digest` of the `.aiignore` `context` was filtered with.
    private(set) var ignoreDigest: String?
    /// How many commits the filters keep before the cap (`CatchUp.Selection.total`).
    private(set) var total = 0
    /// The UTF-8 bytes every chat request sends besides the turn (`RepoSession.catchUpOverheadBytes`).
    private(set) var overheadBytes = 0

    /// What a build reads, captured at the click.
    private struct Source: Sendable {
        let commits: [Commit]
        let commitIndex: [String: Int]
        let candidates: [Int]
        let refs: Refs?
        let hidden: Set<String>
        let solo: [String]
    }

    @ObservationIgnored private let source: Source
    @ObservationIgnored private let cwd: URL
    @ObservationIgnored private weak var session: RepoSession?
    /// The numstat read so far, by hash: a filter change reads only the commits not in it.
    @ObservationIgnored private var stats: [String: CommitStats] = [:]
    @ObservationIgnored private var generation = 0
    /// Not observed, so `deinit` (nonisolated) can cancel it.
    @ObservationIgnored private var task: Task<Void, Never>?

    /// `candidates` are indices into `log.commits` (`0..<clicked` for From Here, or the selected commits'); `log` and
    /// `refs` are the ones captured at the click. Stats are read with `session`'s backend in `session.url`.
    init(log: LogSnapshot, refs: Refs?, candidates: [Int], session: RepoSession) {
        source = Source(
            commits: log.commits, commitIndex: log.commitIndex, candidates: candidates, refs: refs,
            hidden: log.filter.hidden, solo: log.filter.solo)
        cwd = session.url
        self.session = session
        rebuild()
    }

    deinit {
        task?.cancel()
    }

    // MARK: Derived

    /// How many commits `context` holds (the newest; fewer than `total` when capped or over the ceiling).
    var included: Int { context?.included ?? 0 }

    /// About how many tokens the first request sends: ceil(bytes / 4) of the overhead, `modelText` and `context`.
    var estimatedTokens: Int {
        guard let context else { return 0 }
        return (overheadBytes + Self.modelText.utf8.count + context.text.utf8.count + 3) / 4
    }

    /// The estimate is over Settings › AI's Catch Up warning (`PrefKey.aiCatchUpWarnTokens`).
    var overThreshold: Bool {
        context != nil && estimatedTokens > Preferences.defaults.integer(forKey: PrefKey.aiCatchUpWarnTokens.rawValue)
    }

    var canSend: Bool { loaded && !building && error == nil && included > 0 }

    /// What the send path sends: the prebuilt hidden context and its `.aiignore` digest; nil while it can't send.
    var prebuilt: AIChatModel.Context? {
        guard canSend, let context, let ignoreDigest else { return nil }
        return (context.text, ignoreDigest)
    }

    func isChecked(branch refName: String) -> Bool { !uncheckedBranches.contains(refName) }
    func isChecked(author key: String) -> Bool { !uncheckedAuthors.contains(key) }

    // MARK: Filters

    func toggleBranch(_ refName: String) {
        if uncheckedBranches.remove(refName) == nil { uncheckedBranches.insert(refName) }
        rebuild()
    }

    func toggleAuthor(_ key: String) {
        if uncheckedAuthors.remove(key) == nil { uncheckedAuthors.insert(key) }
        rebuild()
    }

    func checkAllBranches(_ on: Bool) {
        uncheckedBranches = on ? [] : Set(branches.map(\.refName))
        rebuild()
    }

    func checkAllAuthors(_ on: Bool) {
        uncheckedAuthors = on ? [] : Set(authors.map(\.key))
        rebuild()
    }

    /// Stops the build in flight; called when the sheet closes. `building` stays as it was, so a context built for
    /// earlier filters is never sendable.
    func cancel() {
        task?.cancel()
        task = nil
        generation += 1
    }

    // MARK: Build

    /// Cancels the build in flight and starts one for the current check state.
    private func rebuild() {
        task?.cancel()
        generation += 1
        let token = generation
        building = true
        let checkedBranches = uncheckedBranches.isEmpty
            ? nil : Set(branches.map(\.refName)).subtracting(uncheckedBranches)
        let checkedAuthors = uncheckedAuthors.isEmpty ? nil : Set(authors.map(\.key)).subtracting(uncheckedAuthors)
        task = Task { [weak self] in
            await self?.build(token, checkedBranches: checkedBranches, checkedAuthors: checkedAuthors)
        }
    }

    private func build(_ token: Int, checkedBranches: Set<String>?, checkedAuthors: Set<String>?) async {
        overheadBytes = RepoSession.catchUpOverheadBytes()
        do {
            let (selection, refNames) = await Self.select(
                source, checkedBranches: checkedBranches, checkedAuthors: checkedAuthors)
            guard token == generation else { return }
            branches = selection.branches
            authors = selection.authors
            total = selection.total
            guard let backend = try await session?.backend() else { throw CancellationError() }
            let missing = selection.commits.map(\.hash).filter { stats[$0] == nil }
            if !missing.isEmpty {
                let read = try await RepoSession.catchUpStats(missing, backend: backend, cwd: cwd)
                stats.merge(read) { $1 }
            }
            guard token == generation else { return }
            let (built, digest) = try await Self.context(
                selection, stats: stats, refs: refNames, worktree: backend.directories.worktree)
            guard token == generation else { return }
            context = built
            ignoreDigest = digest
            error = nil
        } catch {
            guard token == generation else { return }
            context = nil
            ignoreDigest = nil
            self.error = (error as? AIJobError)?.description ?? RepoSession.message(for: error)
        }
        loaded = true
        building = false
    }

    /// `CatchUp.select` on the captured log, with the branch tips of `refs` (local then remote; the checked-out one
    /// is HEAD), and the ref names at each commit for the commit list: branches and tags (`tag: v1`), hidden ones
    /// left out.
    @concurrent
    private nonisolated static func select(
        _ source: Source, checkedBranches: Set<String>?, checkedAuthors: Set<String>?
    ) async -> (CatchUp.Selection, [String: [String]]) {
        var tips: [CatchUp.BranchTip] = []
        var names: [String: [String]] = [:]
        if let refs = source.refs {
            let headName: String? = if case .branch(let name, _) = refs.head { name } else { nil }
            tips = refs.localBranches.map {
                CatchUp.BranchTip(
                    name: $0.name, refName: $0.refName, hash: $0.commit, isHead: $0.isHead || $0.name == headName)
            } + refs.remoteBranches.map { CatchUp.BranchTip(name: $0.name, refName: $0.refName, hash: $0.commit) }
            for tip in tips where tip.isHead || !source.hidden.contains(tip.refName) {
                names[tip.hash, default: []].append(tip.name)
            }
            for tag in refs.tags where !source.hidden.contains(tag.refName) {
                if let commit = tag.commit { names[commit, default: []].append("tag: " + tag.name) }
            }
        }
        let selection = CatchUp.select(
            commits: source.commits, commitIndex: source.commitIndex, candidates: source.candidates, tips: tips,
            hidden: source.hidden, solo: source.solo, checkedBranches: checkedBranches, checkedAuthors: checkedAuthors,
            authorKey: { AvatarStore.identity(email: $0, name: $1) })
        return (selection, names)
    }

    /// The hidden context of `selection` filtered with the worktree's `.aiignore`, and that `.aiignore`'s digest;
    /// throws `aiIgnoreUnreadable` when it can't be read, so nothing unfiltered is built.
    @concurrent
    private nonisolated static func context(
        _ selection: CatchUp.Selection, stats: [String: CommitStats], refs: [String: [String]], worktree: URL
    ) async throws -> (AIPrompts.CatchUpContext, String) {
        let ignore = try RepoSession.aiIgnore(worktree: worktree)
        let context = AIPrompts.chatCatchUpContext(
            commits: selection.commits, legend: selection.legend, stats: stats, branches: selection.branches,
            refs: refs, ignore: ignore, total: selection.total)
        return (context, AIIgnore.digest(ignore))
    }
}
