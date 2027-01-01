// Key feature tests for the undo journal (task 9.1), each on a private copy of the dirty `graph` fixture (staged,
// unstaged, renamed, binary and untracked changes, an untracked file named `-rf`): undo of a commit, a discard and
// a branch delete puts the whole state back (HEAD, branch, index, files), a discard made from a subfolder too; redo
// replays a commit; undo and redo of tags (an annotated one comes back as the same tag object) and of a stage; a stage
// between two commits is undone in turn, and one the index moved on from (a staged line, a terminal `git add`) is
// skipped, by redo and in the history Undo shows too, but never lets a checkout under it run; an unstage all that ends
// a stopped pull names the stash git saved; undo of a stash save puts the stashed paths back (a partial one leaves another
// staged and edited file alone) and drops only that stash, undo of a drop stores it back (during a stopped merge too),
// an empty push and an auto-stash record nothing; undo of a stash apply keeps a staged edit in another hunk of the
// applied file and other files' changes, brings back a path the stash renamed, and redo applies again; undo of a pop
// stores the stash back once; a conflicting apply or pop, or one whose edit lands in a file renamed since, records
// nothing (a pop keeps its stash), and one during a stopped merge keeps the merge's pending undo; undo refuses once a
// commit was made outside Histq or a stashed or applied file was edited, and refuses a tampered journal (a path into
// `.git`, an upstream that is no remote name, a bad tag name or hash, a short stash hash) unchanged. A message edit of
// HEAD keeps its tree, parents, author and the uncommitted changes and is undone; one of a stale hash throws, and one
// with commit.gpgSign on signs (a failing gpg.program makes it throw). On the `conflict` fixture: undo of a resolved
// file brings back its stages and markers and redo resolves it again, undo refuses once the resolved file was edited,
// and resolves undone and redone during a merge Histq started keep the merge's own undo. Undo and redo of a cherry-pick
// (a commit, a merge with its mainline, one that stopped on a conflict and was continued) keep a local edit. The
// journals of 0.9.1 that the Rust core wrote again hold the same entries. The history is read with operations that have
// no journal, as the app does. A cancelled checkout whose stash cannot go back names that stash. A file and a tag with
// composed letters in their name reach git as they are.
import Foundation
import HistqCore
import Testing

struct UndoJournalTests {
    /// A fixture copy and journaled operations on one of its repos (`graph` by default); the journal file lives
    /// outside the repo.
    struct Repo {
        let copy: FixtureCopy
        let repo: URL
        let journal: UndoJournal
        let ops: GitOperations

        /// `folder`: the operations run in this subfolder of the repo (as when a subfolder was opened).
        init(folder: String? = nil, fixture: String = "graph") async throws {
            copy = try await Fixtures.copy()
            let repo = copy.repo(fixture)
            self.repo = repo
            journal = UndoJournal(file: copy.folder.appending(path: "state/undo/graph.json"))
            ops = GitOperations(
                runner: copy.runner, cwd: folder.map { repo.appending(path: $0, directoryHint: .isDirectory) } ?? repo,
                env: GitInvocation.environment(profile: nil, base: copy.base), networkTimeout: .seconds(30),
                journal: journal)
        }

        /// Edits the journal file as an attacker could: every string value `old` becomes `new`.
        func tamper(_ old: String, with new: String) throws {
            func swap(_ value: Any) -> Any {
                switch value {
                case let text as String: text == old ? new : text
                case let array as [Any]: array.map(swap)
                case let object as [String: Any]: object.mapValues(swap)
                default: value
                }
            }
            let json = try JSONSerialization.jsonObject(with: Data(contentsOf: journal.file))
            try JSONSerialization.data(withJSONObject: swap(json)).write(to: journal.file)
        }

        func exists(_ path: String) -> Bool {
            var info = stat()
            return lstat(repo.appending(path: path).path, &info) == 0
        }

        @discardableResult
        func git(_ args: [String]) async throws -> String { try await copy.git(args, in: repo) }

        /// HEAD, the branch it is on, the status (staged, unstaged and untracked) and both diffs: equal states
        /// mean the index and the files came back too, not just the commit.
        func state() async throws -> [String] {
            [
                try await git(["rev-parse", "HEAD"]),
                try await git(["symbolic-ref", "-q", "HEAD"]),
                try await git(["status", "--porcelain"]),
                try await git(["diff", "--cached", "--no-ext-diff", "--binary"]),
                try await git(["diff", "--no-ext-diff", "--binary"]),
            ]
        }

        func bytes(_ path: String) throws -> Data { try Data(contentsOf: repo.appending(path: path)) }

        func stashes() async throws -> [String] {
            try await git(["stash", "list", "--format=%H"]).split(separator: "\n").map(String.init)
        }

        /// Stages the first changed line of `path` as line staging does (`PatchBuilder`, not journaled).
        func stageFirstLine(_ path: String) async throws {
            let readEnv = try await GitInvocation.readEnvironment(
                profile: nil, base: copy.base, runner: copy.runner, cwd: repo)
            let file = try #require(
                try await DiffReader.unstaged(runner: copy.runner, cwd: repo, env: readEnv, paths: [path]).first)
            let patch = try PatchBuilder.patch(for: file, selecting: Set(file.changedLineIDs.prefix(1)), action: .stage)
            try await PatchBuilder.apply(patch, action: .stage, runner: copy.runner, cwd: repo, env: ops.env)
        }
    }

    @Test("undo of a commit moves the branch back and the committed changes are staged again")
    func undoCommit() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        let before = try await fx.state()

        try await fx.ops.commit(message: "Commit to undo")
        #expect(try await fx.git(["log", "-1", "--format=%s"]) == "Commit to undo")
        let recorded = try #require(try fx.journal.load().nextUndo)
        #expect(recorded.kind == .commit)

        let undone = try await fx.ops.undo()
        #expect(undone.id == recorded.id && undone.title == recorded.title && undone.date == recorded.date)
        #expect(undone.kind == .commit)
        #expect(try await fx.state() == before)
        #expect(try fx.journal.load().nextRedo?.id == undone.id)
    }

    @Test("a message edit of HEAD keeps its tree, parents, author and the uncommitted changes; undo puts HEAD back")
    func editHeadMessageKeepsChanges() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        try Data("1.0.2\n".utf8).write(to: fx.repo.appending(path: "VERSION"))
        try await fx.git(["add", "--", "VERSION"])
        let guide = String(decoding: try fx.bytes("docs/guide.md"), as: UTF8.self)
        try Data((guide + "unstaged\n").utf8).write(to: fx.repo.appending(path: "docs/guide.md"))
        let before = try await fx.state()
        let head = before[0]
        let authorFormat = ["log", "-1", "--format=%an%x00%ae%x00%ad", "--date=raw"]
        let author = try await fx.git(authorFormat)
        let tree = try await fx.git(["rev-parse", "HEAD^{tree}"])
        let parents = try await fx.git(["log", "-1", "--format=%P"])
        // HEAD's author is not the repo's identity, so a copied author is not just the default one.
        let fields = author.split(separator: "\0").map(String.init)
        #expect(try await !fx.git(["var", "GIT_AUTHOR_IDENT"]).hasPrefix("\(fields[0]) <\(fields[1])>"))

        try await fx.ops.editHeadMessage(head, message: "Edited subject\n\nBody")
        #expect(try await fx.git(["log", "-1", "--format=%s"]) == "Edited subject")
        #expect(try await fx.git(["rev-parse", "HEAD"]) != head)
        #expect(try await fx.git(["rev-parse", "HEAD^{tree}"]) == tree)
        #expect(try await fx.git(["log", "-1", "--format=%P"]) == parents)
        #expect(try await fx.git(authorFormat) == author)
        #expect(Array(try await fx.state().dropFirst()) == Array(before.dropFirst()), "staged and unstaged stay as they were")
        #expect(try fx.journal.load().nextUndo?.kind == .amend)

        try await fx.ops.undo()
        #expect(try await fx.state() == before)
    }

    @Test("a message edit of a commit that is no longer HEAD throws and changes nothing")
    func editHeadMessageRefusesStaleHash() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        let parent = try await fx.git(["rev-parse", "HEAD~1"])
        let before = try await fx.state()

        await #expect(throws: (any Error).self) { try await fx.ops.editHeadMessage(parent, message: "Edited subject") }
        #expect(try await fx.state() == before)
    }

    @Test("a message edit of HEAD signs when commit.gpgSign is true (commit-tree alone ignores it)")
    func editHeadMessageSignsByDefault() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        // The fixture base turns signing off at command scope (key 0); turn it on there, and make signing fail.
        var base = fx.copy.base
        #expect(base["GIT_CONFIG_KEY_0"] == "commit.gpgSign")
        base["GIT_CONFIG_VALUE_0"] = "true"
        try await fx.git(["config", "gpg.program", "false"])
        let ops = GitOperations(
            runner: fx.copy.runner, cwd: fx.repo, env: GitInvocation.environment(profile: nil, base: base),
            networkTimeout: .seconds(30), journal: fx.journal)
        let before = try await fx.state()

        // Guards: `.profileDefault` reads commit.gpgSign and passes --gpg-sign, so the failing gpg.program runs.
        await #expect(throws: (any Error).self) { try await ops.editHeadMessage(before[0], message: "Edited subject") }
        #expect(try await fx.state() == before)
    }

    @Test("undo of a discard of everything brings back the tracked and untracked files and the index")
    func undoDiscard() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        let before = try await fx.state()
        let paths = ["README.md", "src/app.swift", "image.bin", "untracked.txt", "-rf"]
        let contents = try paths.map(fx.bytes)

        try await fx.ops.discardAll(includingUntracked: true)
        #expect(try await fx.git(["status", "--porcelain"]).isEmpty)

        try await fx.ops.undo()
        #expect(try await fx.state() == before)
        #expect(try paths.map(fx.bytes) == contents)
    }

    @Test("undo of a discard of everything made from a subfolder brings back the changes outside it too")
    func undoDiscardFromSubfolder() async throws {
        let fx = try await Repo(folder: "src")
        defer { fx.copy.remove() }
        try Data("untracked in src\n".utf8).write(to: fx.repo.appending(path: "src/new.txt"))
        let before = try await fx.state()
        let paths = ["README.md", "no-newline.txt", "image.bin", "src/app.swift", "src/new.txt", "untracked.txt", "-rf"]
        let contents = try paths.map(fx.bytes)

        try await fx.ops.discardAll(includingUntracked: true)
        // `reset --hard` reset the whole worktree, `clean` only the subfolder.
        #expect(try await fx.git(["status", "--porcelain"]).split(separator: "\n").sorted() == ["?? -rf", "?? untracked.txt"])

        try await fx.ops.undo()
        #expect(try await fx.state() == before)
        #expect(try paths.map(fx.bytes) == contents)
    }

    @Test("undo of a discard of one file made from a subfolder brings that file back")
    func undoPartialDiscardFromSubfolder() async throws {
        let fx = try await Repo(folder: "src")
        defer { fx.copy.remove() }
        let before = try await fx.state()
        let readme = try fx.bytes("README.md")
        let app = try fx.bytes("src/app.swift")

        try await fx.ops.discard(["app.swift"])
        #expect(try fx.bytes("src/app.swift") != app)
        #expect(try fx.bytes("README.md") == readme)

        try await fx.ops.undo()
        #expect(try await fx.state() == before)
        #expect(try fx.bytes("src/app.swift") == app)
    }

    @Test("undo refuses a tampered journal whose untracked file would land in a .git folder, writing nothing",
          arguments: [".GIT/hooks/x", "sub/.git/hooks/x"])
    func undoRefusesGitFolderPath(_ path: String) async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        // A discard that also moved the index: a refusal after `read-tree` would show in `state()`.
        try await fx.ops.discardAll(includingUntracked: true)
        try fx.tamper("untracked.txt", with: path)
        let after = try await fx.state()

        await #expect(throws: UndoError.unsafePath(path)) { try await fx.ops.undo() }
        #expect(try await fx.state() == after)
        #expect(!fx.exists(".git/hooks/x") && !fx.exists("sub") && !fx.exists("untracked.txt"))
        #expect(try fx.journal.load().nextUndo != nil)
    }

    @Test("undo refuses a tampered journal whose branch upstream is not a remote name, writing nothing")
    func undoRefusesBadUpstreamRemote() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        try await fx.ops.deleteBranch("feature", force: true)
        try fx.tamper("origin", with: "ext::sh -c touch% pwned")

        await #expect(throws: UndoError.unreadableJournal) { try await fx.ops.undo() }
        #expect(try await fx.git(["branch", "--list", "feature"]).isEmpty)
        #expect((try? await fx.git(["config", "--get", "branch.feature.remote"])) == nil)
        #expect(try fx.journal.load().nextUndo != nil)
    }

    @Test("a cancelled checkout whose stash cannot go back names the stash", .timeLimit(.minutes(5)))
    func cancelledCheckoutNamesItsStash() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        let git = fx.copy.folder.appending(path: "git")
        let reached = fx.copy.folder.appending(path: "reached")
        // The checkout hangs before it has changed anything.
        try Fixtures.writeScript(
            """
            case " $* " in *" checkout "*) touch '\(reached.path)'; exec sleep 60;; esac
            exec '\(Fixtures.git.path)' "$@"
            """, to: git)
        let ops = GitOperations(
            runner: GitRunner(executable: git), cwd: fx.repo, env: fx.ops.env, networkTimeout: .seconds(30),
            journal: fx.journal)
        let older = try await fx.stashes()
        let untracked = String(decoding: try fx.bytes("untracked.txt"), as: UTF8.self)

        let task = Task { try await ops.checkout(branch: "develop", autostash: true) }
        while !FileManager.default.fileExists(atPath: reached.path) {
            try await Task.sleep(for: .milliseconds(20))
        }
        // In the way of the one in the stash.
        try Data("new\n".utf8).write(to: fx.repo.appending(path: "untracked.txt"))
        task.cancel()
        let result = await task.result

        let stash = try await fx.git(["rev-parse", "refs/stash"])
        #expect(throws: GitError.autostashKept(stash)) { try result.get() }
        #expect(try await fx.stashes() == [stash] + older)
        #expect(try await fx.git(["show", "\(stash)^3:untracked.txt"]) + "\n" == untracked)
        #expect(try fx.bytes("untracked.txt") == Data("new\n".utf8))
        #expect(try await fx.git(["symbolic-ref", "HEAD"]) == "refs/heads/main")
    }

    // The core has the tests of what these do. Here only: each argument is where the core reads it.
    @Test("commits, branches and checkouts get what they were asked for")
    func argumentsOfTheOperations() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        func hash(_ revision: String) async throws -> String { try await fx.git(["rev-parse", "--verify", revision]) }
        func head() async throws -> String { try await fx.git(["rev-parse", "--symbolic-full-name", "HEAD"]) }
        func subject() async throws -> String { try await fx.git(["log", "-1", "--format=%s"]) }

        try await fx.ops.stageAll()
        #expect(try await fx.git(["ls-files", "--others", "--modified", "--exclude-standard"]) == "")
        try await fx.ops.commit(message: "All", signing: .noSign)
        try await fx.ops.amend(message: nil)
        #expect(try await subject() == "All")
        try await fx.ops.amend(message: "Again", signing: .noSign)
        #expect(try await subject() == "Again")
        let main = try await hash("HEAD")

        try await fx.ops.createBranch("made", from: "HEAD~1")
        #expect(try await hash("made") == hash("main~1"))
        #expect(try await head() == "refs/heads/main")
        try await fx.ops.renameBranch("made", to: "renamed")
        #expect(try await fx.git(["for-each-ref", "--format=%(refname)", "refs/heads/made", "refs/heads/renamed"])
            == "refs/heads/renamed")
        try await fx.ops.createBranch("here", from: "main~1", checkout: true)
        #expect(try await head() == "refs/heads/here")

        try await fx.git(["remote", "add", "other", fx.repo.path])
        try await fx.git(["fetch", "-q", "other"])
        try await fx.ops.checkoutTracking(remoteBranch: "other/main", as: "followed")
        #expect(try await head() == "refs/heads/followed")
        #expect(try await fx.git(["rev-parse", "--symbolic-full-name", "@{upstream}"]) == "refs/remotes/other/main")
        try await fx.ops.checkout(commit: "main~1")
        #expect(try await head() == "HEAD")
        #expect(try await hash("HEAD") == hash("\(main)~1"))
    }

    @Test("resets, rebases, picks, steps and upstreams get what they were asked for")
    func argumentsOfTheHistoryOperations() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        func hash(_ revision: String) async throws -> String { try await fx.git(["rev-parse", "--verify", revision]) }
        func operation() async throws -> RepoState.Operation {
            try await RepoState.read(runner: fx.copy.runner, cwd: fx.repo, env: fx.ops.env).operation
        }
        func commit(_ text: String, to path: String) async throws {
            try Data(text.utf8).write(to: fx.repo.appending(path: path))
            try await fx.git(["add", "--", path])
            try await fx.git(["commit", "-q", "-m", "Change \(path)"])
        }
        try await fx.git(["reset", "-q", "--hard"])
        try await fx.git(["clean", "-fdq"])

        try await commit("topic\n", to: "both.txt")
        let first = try await hash("HEAD")
        try await fx.ops.reset(to: "HEAD~1", mode: .soft)
        #expect(try await hash("HEAD") == hash("\(first)~1"))
        #expect(try await fx.git(["status", "--porcelain"]) == "A  both.txt")
        try await fx.ops.reset(to: "HEAD", mode: .mixed)
        #expect(try await fx.git(["status", "--porcelain"]) == "?? both.txt")

        try await fx.ops.createBranch("topic", from: "HEAD", checkout: true)
        try await commit("topic\n", to: "both.txt")
        try await commit("topic\n", to: "topic.txt")
        try await fx.ops.setUpstream(of: "topic", to: "origin/main")
        #expect(try await fx.git(["rev-parse", "--abbrev-ref", "topic@{upstream}"]) == "origin/main")
        let topic = try await hash("HEAD")
        try await fx.git(["switch", "-q", "main"])
        try await commit("main\n", to: "both.txt")
        try await fx.git(["switch", "-q", "topic"])

        await #expect {
            try await fx.ops.rebase(onto: "main")
        } throws: { error in
            if case GitError.conflict = error { true } else { false }
        }
        // Nothing is stashed while an operation has stopped: that could end it.
        await #expect(throws: GitOperationError.unsupported(
            "stashing your changes first while a rebase is in progress")) {
            try await fx.ops.rebase(onto: "main", autostash: true)
        }
        #expect(try await operation() == .rebase)
        try await fx.ops.skipOperation(.rebase)
        #expect(try await operation() == .none)
        #expect(try await hash("topic~1") == hash("main"))
        #expect(try await fx.git(["show", "topic:topic.txt"]) == "topic")
        #expect(try await fx.ops.undo().title == "Rebase onto main")
        #expect(try await hash("topic") == topic)

        try await fx.ops.revert("HEAD")
        #expect(try await fx.git(["log", "-1", "--format=%P %s"]) == "\(topic) Revert \"Change topic.txt\"")

        await #expect(throws: GitOperationError.invalidBranchName("-x")) {
            try await fx.ops.setUpstream(of: "-x", to: "origin/main")
        }
        await #expect(throws: GitOperationError.invalidMainline(0)) { try await fx.ops.revert("HEAD", mainline: 0) }
        await #expect(throws: GitOperationError.unsupported("cherry-pick without commits")) {
            try await fx.ops.cherryPick([])
        }
        await #expect(throws: GitOperationError.noOperationInProgress) { try await fx.ops.continueOperation(.none) }
        await #expect(throws: GitOperationError.unsupported("git merge --skip")) {
            try await fx.ops.skipOperation(.merge)
        }
        await #expect {
            try await fx.ops.addRemote("bad", url: "https://user:secret@example.com/a\u{7}.git")
        } throws: { error in
            guard case GitOperationError.invalidRemoteURL(let url) = error else { return false }
            return url.contains("example.com") && !url.contains("secret")
        }
    }

    @Test("a name with composed letters reaches git as it is, not decomposed")
    func composedNames() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        let name = "b\u{ED}-m\u{1EAD}t"
        // Else git composes some arguments again itself.
        try await fx.git(["config", "core.precomposeUnicode", "false"])
        // Not with Foundation, which decomposes the name of a new file.
        let file = open(fx.repo.path + "/" + name, O_CREAT | O_WRONLY, 0o644)
        #expect(file >= 0 && write(file, "old\n", 4) == 4 && close(file) == 0)

        try await fx.ops.stage([name])
        // Bytes, because Swift takes both forms for the same text.
        let staged = try await fx.git(["diff", "--cached", "--name-only", "-z"]).utf8.split(separator: 0)
        #expect(staged.contains { $0.elementsEqual(name.utf8) })

        try await fx.ops.commit(message: "Add it")
        try await fx.ops.createTag(name, at: "HEAD")
        // The file system finds a loose tag under both forms.
        try await fx.git(["pack-refs", "--all"])
        try Data("new\n".utf8).write(to: fx.repo.appending(path: name))
        try await fx.ops.checkoutFiles([name], from: name)
        #expect(try fx.bytes(name) == Data("old\n".utf8))
    }

    @Test("undo of a branch delete recreates the branch at its commit with its upstream")
    func undoBranchDelete() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        let commit = try await fx.git(["rev-parse", "refs/heads/feature"])
        let upstream = try await fx.git(["rev-parse", "--abbrev-ref", "feature@{upstream}"])

        try await fx.ops.deleteBranch("feature", force: true)
        #expect(try await fx.git(["branch", "--list", "feature"]).isEmpty)

        try await fx.ops.undo()
        #expect(try await fx.git(["rev-parse", "refs/heads/feature"]) == commit)
        #expect(try await fx.git(["rev-parse", "--abbrev-ref", "feature@{upstream}"]) == upstream)
    }

    @Test("undo of a tag create deletes the tag; redo creates it again at the same commit")
    func undoRedoCreateTag() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        let head = try await fx.git(["rev-parse", "HEAD"])

        try await fx.ops.createTag("undo-me", at: "HEAD")
        #expect(try fx.journal.load().nextUndo?.title == "Create tag undo-me")

        #expect(try await fx.ops.undo().kind == .createTag)
        #expect(try await fx.git(["tag", "--list", "undo-me"]).isEmpty)
        #expect(try await fx.ops.redo().kind == .createTag)
        #expect(try await fx.git(["rev-parse", "refs/tags/undo-me"]) == head)
    }

    @Test("undo of an annotated tag create deletes it; redo puts back the same tag object")
    func undoRedoCreateAnnotatedTag() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        try await fx.ops.createTag("annotated", at: "HEAD", message: "Release notes")
        let object = try await fx.git(["rev-parse", "refs/tags/annotated"])
        #expect(try await fx.git(["cat-file", "-t", object]) == "tag")

        try await fx.ops.undo()
        #expect(try await fx.git(["tag", "--list", "annotated"]).isEmpty)
        try await fx.ops.redo()
        #expect(try await fx.git(["rev-parse", "refs/tags/annotated"]) == object)
    }

    @Test("undo of an annotated tag delete puts back the same tag object")
    func undoDeleteAnnotatedTag() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        let object = try await fx.git(["rev-parse", "refs/tags/v1.0"])
        #expect(try await fx.git(["cat-file", "-t", object]) == "tag")

        try await fx.ops.deleteTag("v1.0")
        #expect(try await fx.git(["tag", "--list", "v1.0"]).isEmpty)

        #expect(try await fx.ops.undo().kind == .deleteTag)
        #expect(try await fx.git(["rev-parse", "refs/tags/v1.0"]) == object)
    }

    @Test("undo refuses a tampered journal with a bad tag name or tag hash, writing nothing",
          arguments: ["refs/tags/a..b", "refs/tags/-x", "refs/tags/x\nupdate refs/heads/main HEAD", "not-a-hash"])
    func undoRefusesBadTag(_ bad: String) async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        let object = try await fx.git(["rev-parse", "refs/tags/v1.0"])
        try await fx.ops.deleteTag("v1.0")
        try fx.tamper(bad.hasPrefix("refs/") ? "refs/tags/v1.0" : object, with: bad)
        let after = try await fx.git(["for-each-ref"])

        await #expect(throws: UndoError.unreadableJournal) { try await fx.ops.undo() }
        #expect(try await fx.git(["for-each-ref"]) == after)
        #expect(try fx.journal.load().nextUndo != nil)
    }

    @Test("redo after undoing a commit puts the same commit back with the same state")
    func redoCommit() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        try await fx.ops.commit(message: "Commit to redo")
        let committed = try await fx.state()

        try await fx.ops.undo()
        #expect(try await fx.state() != committed)
        let redone = try await fx.ops.redo()
        #expect(redone.kind == .commit)
        #expect(try await fx.state() == committed)
        #expect(try fx.journal.load().nextRedo == nil)
    }

    @Test("undo of a clean cherry-pick puts the state back, a local edit included; redo picks again (a commit, a merge with its mainline)",
          arguments: [nil, 1])
    func undoRedoCherryPick(mainline: Int?) async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        // A branch from before both picked commits: `series` adds docs/step-5.md, develop's merge src/feature.swift.
        try await fx.git(["reset", "-q", "--hard"])
        try await fx.git(["switch", "-q", "-c", "pick", "v0.1"])
        try Data("local edit\n".utf8).write(to: fx.repo.appending(path: "README.md"))
        let commit = try await fx.git(["rev-parse", mainline == nil ? "series" : "develop~2"])
        #expect(try await fx.git(["log", "-1", "--format=%P", commit]).split(separator: " ").count == (mainline == nil ? 1 : 2))
        let before = try await fx.state()

        try await fx.ops.cherryPick([commit], mainline: mainline)
        #expect(try await fx.git(["log", "-1", "--format=%P"]) == before[0], "one new commit, no merge")
        #expect(fx.exists(mainline == nil ? "docs/step-5.md" : "src/feature.swift"))
        let picked = try await fx.state()

        #expect(try await fx.ops.undo().kind == .cherryPick)
        #expect(try await fx.state() == before)
        #expect(try await fx.ops.redo().kind == .cherryPick)
        #expect(try await fx.state() == picked)
    }

    @Test("a cherry-pick that stops on a conflict is one entry once continued: undo puts the state back, redo picks again")
    func undoRedoContinuedCherryPick() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        // A local commit on feature conflicts with origin/feature's; README.md stays edited.
        try await fx.git(["reset", "-q", "--hard"])
        try await fx.git(["switch", "-q", "feature"])
        try Data("local\n".utf8).write(to: fx.repo.appending(path: "src/feature.swift"))
        try await fx.git(["commit", "-q", "-am", "Local feature change"])
        try Data("local edit\n".utf8).write(to: fx.repo.appending(path: "README.md"))
        let before = try await fx.state()

        await #expect(throws: GitError.self) { try await fx.ops.cherryPick(["origin/feature"]) }
        #expect(try fx.journal.load().nextUndo == nil)
        try await fx.ops.resolve(path: "src/feature.swift", content: Data("resolved\n".utf8))
        try await fx.ops.continueOperation(.cherryPick)
        #expect(try await fx.git(["log", "-1", "--format=%P %s"]) == "\(before[0]) Polish feature (pushed)")
        let picked = try await fx.state()

        let undone = try await fx.ops.undo()
        #expect(undone.kind == .cherryPick && undone.title == "Cherry-pick origin/feature")
        #expect(try await fx.state() == before)
        #expect(try await fx.ops.redo().kind == .cherryPick)
        #expect(try await fx.state() == picked)
        #expect(try fx.bytes("src/feature.swift") == Data("resolved\n".utf8))
    }

    @Test("a journal of 0.9.1, of either app, holds the same entries once the Rust core wrote it again",
          arguments: ["swift", "cs"])
    func journalWrittenByTheCore(app: String) throws {
        let folder = Fixtures.script.deletingLastPathComponent().deletingLastPathComponent()
            .appending(path: "core/histq-core/tests/fixtures/undo")
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        encoder.outputFormatting = .sortedKeys
        let states = try ["\(app)-0.9.1.json", "\(app)-0.9.1.rust.json"].map {
            let state = try UndoJournal(file: folder.appending(path: $0)).load()
            #expect(state.undo.count == 36 && state.redo.count == 3, "\($0)")
            return String(decoding: try encoder.encode(state), as: UTF8.self)
        }
        #expect(states[0] == states[1])
    }

    @Test("a stage between two commits is undone in turn: commit, stage, commit")
    func undoCommitsAcrossStaging() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        let head = try await fx.git(["rev-parse", "HEAD"])
        let stagedBefore = try await fx.git(["diff", "--cached", "--name-only"])
        #expect(!stagedBefore.contains("README.md"))

        try await fx.ops.commit(message: "First commit")
        // Journaled too: its entry sits between the two commits.
        try await fx.ops.stage(["README.md"])
        try await fx.ops.commit(message: "Second commit")

        #expect(try await fx.ops.undo().title == "Commit \"Second commit\"")
        #expect(try await fx.ops.undo().kind == .stage)
        #expect(try await fx.ops.undo().title == "Commit \"First commit\"")
        #expect(try await fx.git(["rev-parse", "HEAD"]) == head)
        #expect(try await fx.git(["diff", "--cached", "--name-only"]) == stagedBefore)
    }

    @Test("undo of a stage puts the index back; redo stages again")
    func undoRedoStage() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        let before = try await fx.git(["write-tree"])
        try await fx.ops.stage(["README.md"])
        let staged = try await fx.git(["write-tree"])
        #expect(staged != before)

        #expect(try await fx.ops.undo().kind == .stage)
        #expect(try await fx.git(["write-tree"]) == before)
        #expect(try await fx.ops.redo().kind == .stage)
        #expect(try await fx.git(["write-tree"]) == staged)
    }

    @Test("a stage the index moved on from (a staged line, a terminal git add) is skipped: undo takes the commit under it",
          arguments: [true, false])
    func undoSkipsStaleStage(lineStage: Bool) async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        let head = try await fx.git(["rev-parse", "HEAD"])
        try await fx.ops.commit(message: "First commit")
        try await fx.ops.stage(["no-newline.txt"])
        if lineStage { try await fx.stageFirstLine("README.md") } else { try await fx.git(["add", "--", "README.md"]) }
        let index = try await fx.git(["write-tree"])

        #expect(try await fx.ops.undo().title == "Commit \"First commit\"")
        #expect(try await fx.git(["rev-parse", "HEAD"]) == head)
        #expect(try await fx.git(["write-tree"]) == index, "what was staged stays staged")
        #expect(try fx.journal.load().nextUndo == nil)
        #expect(try fx.journal.load().nextRedo?.kind == .commit)
    }

    @Test("redo skips an undone stage the index moved on from and redoes the commit under it")
    func redoSkipsStaleStage() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        try await fx.ops.stage(["README.md"])
        try await fx.ops.commit(message: "Staged commit")
        let committed = try await fx.git(["rev-parse", "HEAD"])
        try await fx.ops.undo()
        #expect(try await fx.ops.undo().kind == .stage)
        try await fx.git(["add", "--", "no-newline.txt"])
        let index = try await fx.git(["write-tree"])

        #expect(try await fx.ops.redo().title == "Commit \"Staged commit\"")
        #expect(try await fx.git(["rev-parse", "HEAD"]) == committed)
        #expect(try await fx.git(["write-tree"]) == index)
        #expect(try fx.journal.load().nextRedo == nil)
    }

    @Test("the history Undo shows names the commit under a stale stage, and a fresh stage as itself")
    func historySkipsStaleStage() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        try await fx.ops.commit(message: "First commit")
        try await fx.ops.stage(["no-newline.txt"])
        #expect(try await fx.journal.load(fx.ops).nextUndo?.kind == .stage)

        try await fx.stageFirstLine("README.md")
        let file = try Data(contentsOf: fx.journal.file)
        #expect(try await fx.journal.load(fx.ops).nextUndo?.title == "Commit \"First commit\"")
        // As the app reads it: with the read environment, and without a journal in the operations.
        let readEnv = try await GitInvocation.readEnvironment(
            profile: nil, base: fx.copy.base, runner: fx.copy.runner, cwd: fx.repo)
        let reader = GitOperations(runner: fx.copy.runner, cwd: fx.repo, env: readEnv)
        #expect(try await fx.journal.load(reader).nextUndo?.title == "Commit \"First commit\"")
        #expect(try fx.journal.load().nextUndo?.kind == .stage, "reading drops nothing from the file")
        #expect(try Data(contentsOf: fx.journal.file) == file)
    }

    @Test("a stale stage over a checkout is skipped, but the checkout still refuses and nothing changes")
    func staleStageOverCheckoutRefuses() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        try await fx.git(["reset", "-q", "--hard"])
        try await fx.git(["clean", "-fdq"])
        try await fx.ops.checkout(branch: "feature")
        try Data("notes\n".utf8).write(to: fx.repo.appending(path: "notes.txt"))
        try Data("more\n".utf8).write(to: fx.repo.appending(path: "more.txt"))
        try await fx.ops.stage(["notes.txt"])
        try await fx.git(["add", "--", "more.txt"])
        let state = try await fx.state()
        let journal = try Data(contentsOf: fx.journal.file)

        await #expect(throws: UndoError.repositoryChanged) { try await fx.ops.undo() }
        #expect(try await fx.state() == state)
        #expect(try Data(contentsOf: fx.journal.file) == journal)
    }

    @Test("unstage all ending a stopped pull names the stash git saved its held changes in; stage and unstage do not")
    func unstageAllEndingStoppedPullKeepsStash() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        try await fx.git(["reset", "-q", "--hard"])
        try await fx.git(["clean", "-fdq"])
        // As in `AutoStashTests`: a local commit on feature conflicts with origin/feature's; README.md is held.
        try await fx.git(["switch", "-q", "feature"])
        let feature = String(decoding: try fx.bytes("src/feature.swift"), as: UTF8.self)
        try Data(feature.replacing("print(\"feature\")", with: "print(\"local\")").utf8)
            .write(to: fx.repo.appending(path: "src/feature.swift"))
        try await fx.git(["commit", "-q", "-am", "Local feature change"])
        let older = try await fx.git(["stash", "list", "--format=%H"])
        let readme = String(decoding: try fx.bytes("README.md"), as: UTF8.self)
        try Data((readme + "local edit\n").utf8).write(to: fx.repo.appending(path: "README.md"))
        #expect(try await fx.ops.pull(.fastForward, autostash: true) == .autostashPending)

        try Data("notes\n".utf8).write(to: fx.repo.appending(path: "notes.txt"))
        try await fx.ops.stage(["notes.txt"])
        try await fx.ops.unstage(["notes.txt"])
        #expect(try await fx.git(["stash", "list", "--format=%H"]) == older)

        // `reset` drops the merge's state, which saves MERGE_AUTOSTASH as a new stash.
        do {
            try await fx.ops.unstageAll()
            Issue.record("expected GitError.autostashKept")
        } catch GitError.autostashKept(let hash) {
            #expect(try await fx.git(["stash", "list", "--format=%H"]) == ([hash] + [older]).joined(separator: "\n"))
            #expect(try await fx.git(["show", "\(hash):README.md"]).contains("local edit"))
        }
    }

    @Test("undo of a stash drop stores it back at the top with its message; redo drops it again")
    func undoRedoStashDrop() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        let older = try await fx.stashes()
        let message = try await fx.git(["log", "-g", "--format=%gs", "refs/stash"]).split(separator: "\n")[1]

        try await fx.ops.stashDrop(older[1])
        #expect(try await fx.stashes() == [older[0]])
        #expect(try fx.journal.load().nextUndo?.kind == .stashDrop)

        #expect(try await fx.ops.undo().kind == .stashDrop)
        #expect(try await fx.stashes() == [older[1], older[0]])
        #expect(try await fx.git(["log", "-g", "-1", "--format=%gs", "refs/stash"]) == message)
        #expect(try await fx.ops.redo().kind == .stashDrop)
        #expect(try await fx.stashes() == [older[0]])
    }

    @Test("undo of a stash save brings back the staged and untracked changes and drops only that stash; redo saves again",
          arguments: [nil, "src"])
    func undoRedoStashSave(folder: String?) async throws {
        let fx = try await Repo(folder: folder)
        defer { fx.copy.remove() }
        // The fixture's WIP: staged, unstaged, renamed, binary and untracked changes, an untracked file named `-rf`.
        let before = try await fx.state()
        let paths = ["README.md", "src/app.swift", "image.bin", "staged.txt", "new-name.txt", "untracked.txt", "-rf"]
        let contents = try paths.map(fx.bytes)
        let older = try await fx.stashes()

        try await fx.ops.stashPush(message: "to undo")
        let saved = try await fx.state()
        let stashes = try await fx.stashes()
        #expect(stashes.count == older.count + 1 && Array(stashes.dropFirst()) == older)
        #expect(!fx.exists("untracked.txt") && !fx.exists("staged.txt"))
        #expect(try fx.journal.load().nextUndo?.kind == .stashSave)

        #expect(try await fx.ops.undo().kind == .stashSave)
        #expect(try await fx.state() == before, "staged stays staged, unstaged and untracked come back")
        #expect(try paths.map(fx.bytes) == contents)
        #expect(try await fx.stashes() == older)

        #expect(try await fx.ops.redo().kind == .stashSave)
        #expect(try await fx.state() == saved)
        #expect(try await fx.stashes() == stashes)
    }

    @Test("a partial stash, undone and redone, leaves another file's staged and unstaged content as they were")
    func partialStashKeepsOtherStagedFile() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        // `src/app.swift` is staged and also edited after (`MM`).
        let staged = try await fx.git(["show", ":src/app.swift"])
        let app = try fx.bytes("src/app.swift")
        #expect(try await fx.git(["diff", "--name-only", "--", "src/app.swift"]) == "src/app.swift")
        #expect(staged != String(decoding: app, as: UTF8.self))
        let before = try await fx.state()
        let readme = try fx.bytes("README.md")

        try await fx.ops.stashPush(paths: ["README.md"])
        let saved = try await fx.state()
        #expect(try await fx.git(["diff", "--name-only", "--", "README.md"]).isEmpty)
        #expect(try await fx.git(["show", ":src/app.swift"]) == staged && fx.bytes("src/app.swift") == app)

        try await fx.ops.undo()
        #expect(try await fx.state() == before)
        #expect(try fx.bytes("README.md") == readme)
        #expect(try await fx.git(["show", ":src/app.swift"]) == staged && fx.bytes("src/app.swift") == app)

        try await fx.ops.redo()
        #expect(try await fx.state() == saved)
        #expect(try await fx.git(["show", ":src/app.swift"]) == staged && fx.bytes("src/app.swift") == app)
    }

    @Test("an empty stash push and an auto-stash record no stash entry")
    func emptyStashAndAutostashRecordNothing() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        try await fx.git(["reset", "-q", "--hard"])
        try await fx.git(["clean", "-fdq"])
        let older = try await fx.stashes()

        try await fx.ops.stashPush()
        #expect(try await fx.stashes() == older)
        #expect(try fx.journal.load().nextUndo == nil)

        try Data("notes\n".utf8).write(to: fx.repo.appending(path: "notes.txt"))
        try await fx.ops.checkout(branch: "develop", autostash: true)
        #expect(try await fx.stashes() == older)
        #expect(try fx.journal.load().undo.map(\.kind) == [.checkout])
    }

    @Test("a stash drop while a merge is stopped keeps the merge's pending undo")
    func stashDropDuringMergeKeepsPending() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        try await fx.git(["reset", "-q", "--hard"])
        try await fx.git(["clean", "-fdq"])
        try await fx.git(["switch", "-q", "-c", "other"])
        try Data("other\n".utf8).write(to: fx.repo.appending(path: "README.md"))
        try await fx.git(["commit", "-qam", "Other"])
        try await fx.git(["switch", "-q", "main"])
        try Data("main\n".utf8).write(to: fx.repo.appending(path: "README.md"))
        try await fx.git(["commit", "-qam", "Main"])
        let main = try await fx.git(["rev-parse", "HEAD"])
        let older = try await fx.stashes()
        await #expect(throws: GitError.self) { try await fx.ops.merge("other") }

        try await fx.ops.stashDrop(older[0])
        try Data("resolved\n".utf8).write(to: fx.repo.appending(path: "README.md"))
        try await fx.git(["add", "--", "README.md"])
        try await fx.ops.continueOperation(.merge)
        #expect(try await fx.git(["rev-parse", "HEAD^1"]) == main)

        #expect(try await fx.ops.undo().kind == .merge)
        #expect(try await fx.git(["rev-parse", "HEAD"]) == main)
        #expect(try await fx.ops.undo().kind == .stashDrop)
        #expect(try await fx.stashes() == older)
    }

    @Test("a stash push that ends a stopped merge records nothing (with a held auto-stash, git's entry stays on top)",
          arguments: [true, false])
    func stashPushEndingStoppedMergeRecordsNothing(autostash: Bool) async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        try await fx.git(["reset", "-q", "--hard"])
        try await fx.git(["clean", "-fdq"])
        // As in `AutoStashTests`: a local commit on feature conflicts with origin/feature's; README.md is held.
        try await fx.git(["switch", "-q", "feature"])
        let feature = String(decoding: try fx.bytes("src/feature.swift"), as: UTF8.self)
        try Data(feature.replacing("print(\"feature\")", with: "print(\"local\")").utf8)
            .write(to: fx.repo.appending(path: "src/feature.swift"))
        try await fx.git(["commit", "-q", "-am", "Local feature change"])
        let older = try await fx.stashes()
        if autostash {
            let readme = String(decoding: try fx.bytes("README.md"), as: UTF8.self)
            try Data((readme + "local edit\n").utf8).write(to: fx.repo.appending(path: "README.md"))
            #expect(try await fx.ops.pull(.fastForward, autostash: true) == .autostashPending)
        } else {
            await #expect(throws: GitError.self) { try await fx.ops.merge("origin/feature") }
        }
        // A push fails on a conflict: resolve it first. Editing README.md again puts the auto-stash's one path in the
        // pushed state too, so only the stash list and the ended merge tell git's entry from this push's.
        try Data("resolved\n".utf8).write(to: fx.repo.appending(path: "src/feature.swift"))
        try await fx.git(["add", "--", "src/feature.swift"])
        try Data("second edit\n".utf8).write(to: fx.repo.appending(path: "README.md"))

        // The user is told where the changes are that git held.
        var kept: String?
        do { try await fx.ops.stashPush() } catch GitError.autostashKept(let hash) { kept = hash }
        let stashes = try await fx.stashes()
        #expect(kept == (autostash ? stashes[0] : nil))
        #expect(Array(stashes.dropFirst(autostash ? 2 : 1)) == older)
        if autostash { #expect(try await fx.git(["show", "\(stashes[0]):README.md"]).contains("local edit")) }
        #expect(try fx.journal.load().undo.allSatisfy { $0.kind != .stashSave })
    }

    @Test("undo of a stash save refuses and changes nothing once a stashed file was edited")
    func undoStashSaveRefusesAfterEdit() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        try await fx.ops.stashPush()
        try Data("edited\n".utf8).write(to: fx.repo.appending(path: "README.md"))
        let state = try await fx.state()
        let stashes = try await fx.stashes()
        let journal = try Data(contentsOf: fx.journal.file)

        await #expect(throws: UndoError.repositoryChanged) { try await fx.ops.undo() }
        #expect(try await fx.state() == state)
        #expect(try await fx.stashes() == stashes)
        #expect(try Data(contentsOf: fx.journal.file) == journal)
    }

    @Test("undo refuses a tampered stash entry (a short stash hash, a path into .git) and changes nothing",
          arguments: [false, true])
    func undoRefusesTamperedStash(path: Bool) async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        try await fx.ops.stashPush()
        let stashes = try await fx.stashes()
        try fx.tamper(path ? "README.md" : stashes[0], with: path ? ".git/hooks/x" : String(stashes[0].prefix(12)))
        let state = try await fx.state()
        let journal = try Data(contentsOf: fx.journal.file)

        await #expect(throws: path ? UndoError.unsafePath(".git/hooks/x") : UndoError.unreadableJournal) {
            try await fx.ops.undo()
        }
        #expect(try await fx.state() == state)
        #expect(try await fx.stashes() == stashes)
        #expect(try Data(contentsOf: fx.journal.file) == journal)
        #expect(!fx.exists(".git/hooks/x"))
    }

    @Test("undo of a stash apply keeps a staged edit in another hunk of that file and an unrelated change; redo applies again")
    func undoRedoStashApplyKeepsStagedHunk() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        try await fx.git(["reset", "-q", "--hard"])
        try await fx.git(["clean", "-fdq"])
        let lines = (1...60).map { "line \($0)\n" }
        func write(_ lines: [String]) throws {
            try Data(lines.joined().utf8).write(to: fx.repo.appending(path: "long.txt"))
        }
        try write(lines)
        try await fx.git(["add", "--", "long.txt"])
        try await fx.git(["commit", "-qm", "Long file"])
        // The stash edits line 1; then line 50 is staged (an undo must not drop such an edit) and README.md edited.
        try write(["line one\n"] + lines.dropFirst())
        try await fx.git(["stash", "push", "-q", "-m", "first line"])
        let stashes = try await fx.stashes()
        try write(lines.prefix(49) + ["line fifty\n"] + lines.dropFirst(50))
        try await fx.git(["add", "--", "long.txt"])
        try Data("unrelated\n".utf8).write(to: fx.repo.appending(path: "README.md"))
        let before = try await fx.state()
        let staged = try await fx.git(["show", ":long.txt"])

        let outcome = try await fx.ops.stashApply(stashes[0])
        #expect(outcome.applied && outcome.undoable)
        let applied = try await fx.state()
        let both = try fx.bytes("long.txt")
        #expect(String(decoding: both, as: UTF8.self).hasPrefix("line one\n"))
        #expect(String(decoding: both, as: UTF8.self).contains("line fifty\n"))

        #expect(try await fx.ops.undo().kind == .stashApply)
        #expect(try await fx.state() == before)
        #expect(try await fx.git(["show", ":long.txt"]) == staged, "the staged hunk stays staged")
        #expect(try fx.bytes("README.md") == Data("unrelated\n".utf8))
        #expect(try await fx.stashes() == stashes, "an apply leaves the stash list alone")

        #expect(try await fx.ops.redo().kind == .stashApply)
        #expect(try await fx.state() == applied)
        #expect(try fx.bytes("long.txt") == both)
        #expect(try await fx.stashes() == stashes)
    }

    @Test("undo of a stash apply that renames a file brings the old path back and removes the new one")
    func undoStashApplyRename() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        try await fx.git(["reset", "-q", "--hard"])
        try await fx.git(["clean", "-fdq"])
        let guide = try fx.bytes("docs/guide.md")
        try await fx.git(["mv", "docs/guide.md", "docs/manual.md"])
        try await fx.git(["stash", "push", "-q"])
        let before = try await fx.state()

        try await fx.ops.stashApply(try await fx.stashes()[0])
        #expect(fx.exists("docs/manual.md") && !fx.exists("docs/guide.md"))

        try await fx.ops.undo()
        #expect(try await fx.state() == before)
        #expect(try fx.bytes("docs/guide.md") == guide)
        #expect(!fx.exists("docs/manual.md"))
    }

    @Test("undo of a stash apply refuses and changes nothing once the applied file was edited")
    func undoStashApplyRefusesAfterEdit() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        try await fx.git(["reset", "-q", "--hard"])
        try await fx.git(["clean", "-fdq"])
        // stash@{1} edits docs/guide.md.
        try await fx.ops.stashApply(try await fx.stashes()[1])
        try Data("edited\n".utf8).write(to: fx.repo.appending(path: "docs/guide.md"))
        let state = try await fx.state()
        let journal = try Data(contentsOf: fx.journal.file)

        await #expect(throws: UndoError.repositoryChanged) { try await fx.ops.undo() }
        #expect(try await fx.state() == state)
        #expect(try Data(contentsOf: fx.journal.file) == journal)
    }

    @Test("undo of a stash pop stores the stash back once with its message; redo pops it again")
    func undoRedoStashPop() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        try await fx.git(["reset", "-q", "--hard"])
        try await fx.git(["clean", "-fdq"])
        let before = try await fx.state()
        let older = try await fx.stashes()
        let message = try await fx.git(["log", "-g", "-1", "--format=%gs", "refs/stash"])

        // stash@{0} edits VERSION and holds the untracked scratch.txt.
        let outcome = try await fx.ops.stashPop(older[0])
        #expect(outcome.applied && outcome.undoable)
        #expect(try await fx.stashes() == [older[1]])
        #expect(fx.exists("scratch.txt"))
        let popped = try await fx.state()

        #expect(try await fx.ops.undo().kind == .stashPop)
        #expect(try await fx.stashes() == older)
        #expect(try await fx.git(["log", "-g", "-1", "--format=%gs", "refs/stash"]) == message)
        #expect(try await fx.state() == before)
        #expect(!fx.exists("scratch.txt"))
        #expect(try fx.journal.load().nextUndo == nil)

        #expect(try await fx.ops.redo().kind == .stashPop)
        #expect(try await fx.stashes() == [older[1]])
        #expect(try await fx.state() == popped)
        #expect(try await fx.ops.undo().kind == .stashPop)
        #expect(try await fx.stashes() == older)
    }

    @Test("a conflicting stash apply or pop (from the top or a subfolder) records nothing and is not undoable; a pop keeps the stash",
          arguments: [false, true], [nil, "src"])
    func conflictingStashApplyRecordsNothing(pop: Bool, folder: String?) async throws {
        let fx = try await Repo(folder: folder)
        defer { fx.copy.remove() }
        try await fx.git(["reset", "-q", "--hard"])
        try await fx.git(["clean", "-fdq"])
        // stash@{0} changes VERSION from 1.0.1 to 1.0.2.
        try Data("1.0.3\n".utf8).write(to: fx.repo.appending(path: "VERSION"))
        try await fx.git(["commit", "-qam", "Competing version"])
        let older = try await fx.stashes()

        let outcome = pop ? try await fx.ops.stashPop(older[0]) : try await fx.ops.stashApply(older[0])
        #expect(!outcome.applied && !outcome.undoable)
        #expect(try await !fx.git(["ls-files", "--unmerged"]).isEmpty)
        #expect(try await fx.stashes() == older)
        #expect(try fx.journal.load().undo.allSatisfy { $0.kind != .stashApply && $0.kind != .stashPop })
    }

    @Test("a stash apply whose edit lands in a file renamed since records nothing")
    func stashApplyIntoRenamedFileRecordsNothing() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        try await fx.git(["reset", "-q", "--hard"])
        try await fx.git(["clean", "-fdq"])
        try await fx.git(["mv", "docs/guide.md", "docs/manual.md"])
        try await fx.git(["commit", "-qm", "Rename guide"])

        // stash@{1} edits docs/guide.md: merge-ort follows the rename into docs/manual.md, outside the stash's paths.
        let outcome = try await fx.ops.stashApply(try await fx.stashes()[1])
        #expect(outcome.applied && !outcome.undoable)
        #expect(try await fx.git(["status", "--porcelain"]) == " M docs/manual.md")
        #expect(try fx.journal.load().nextUndo == nil)
    }

    @Test("a stash apply or pop while a merge is stopped keeps the merge's pending undo", arguments: [false, true])
    func stashApplyDuringMergeKeepsPending(pop: Bool) async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        try await fx.git(["reset", "-q", "--hard"])
        try await fx.git(["clean", "-fdq"])
        try await fx.git(["switch", "-q", "-c", "other"])
        try Data("other\n".utf8).write(to: fx.repo.appending(path: "README.md"))
        try await fx.git(["commit", "-qam", "Other"])
        try await fx.git(["switch", "-q", "main"])
        try Data("main\n".utf8).write(to: fx.repo.appending(path: "README.md"))
        try await fx.git(["commit", "-qam", "Main"])
        let main = try await fx.git(["rev-parse", "HEAD"])
        let guide = try fx.bytes("docs/guide.md")
        let older = try await fx.stashes()
        await #expect(throws: GitError.self) { try await fx.ops.merge("other") }
        // A stash applies on an index without conflicts only.
        try Data("resolved\n".utf8).write(to: fx.repo.appending(path: "README.md"))
        try await fx.git(["add", "--", "README.md"])

        // stash@{1} edits docs/guide.md, which the merge leaves alone.
        let outcome = pop ? try await fx.ops.stashPop(older[1]) : try await fx.ops.stashApply(older[1])
        #expect(outcome.applied && outcome.undoable)
        try await fx.ops.continueOperation(.merge)
        #expect(try await fx.git(["rev-parse", "HEAD^1"]) == main)

        #expect(try await fx.ops.undo().kind == .merge)
        #expect(try await fx.git(["rev-parse", "HEAD"]) == main)
        #expect(try await fx.ops.undo().kind == (pop ? .stashPop : .stashApply))
        // A popped stash comes back at the top.
        #expect(try await fx.stashes() == (pop ? [older[1], older[0]] : older))
        #expect(try fx.bytes("docs/guide.md") == guide)
        #expect(try await fx.git(["status", "--porcelain"]).isEmpty)
    }

    @Test("undo refuses and changes nothing after a commit made outside Histq")
    func undoRefusesAfterOutsideCommit() async throws {
        let fx = try await Repo()
        defer { fx.copy.remove() }
        try await fx.ops.commit(message: "Journaled commit")
        try await fx.git(["commit", "--allow-empty", "-q", "-m", "Terminal commit"])
        let outside = try await fx.state()

        await #expect(throws: UndoError.repositoryChanged) { try await fx.ops.undo() }
        #expect(try await fx.state() == outside)
        #expect(try fx.journal.load().nextUndo != nil)
    }

    @Test("undo of a resolved file brings back its three stages and markers; redo resolves it again")
    func undoRedoResolve() async throws {
        let fx = try await Repo(fixture: "conflict")
        defer { fx.copy.remove() }
        let resolved = Data("resolved\n".utf8)

        // Written without a resolve: still in conflict, and nothing goes outside the repository.
        let chunks = Data("<<<<<<< A\n".utf8)
        try GitOperations.writeResolution(chunks, to: "long.txt", cwd: fx.repo)
        #expect(try fx.bytes("long.txt") == chunks)
        #expect(try await fx.git(["status", "--porcelain", "--", "long.txt"]) == "UU long.txt")
        #expect(throws: UndoError.unsafePath("../x")) {
            try GitOperations.writeResolution(chunks, to: "../x", cwd: fx.repo)
        }

        try await fx.ops.resolve(path: "long.txt", content: resolved)
        #expect(try await fx.git(["status", "--porcelain", "--", "long.txt"]) == "M  long.txt")
        #expect(try fx.journal.load().nextUndo == nil)

        #expect(try await fx.ops.undo().kind == .resolve)
        #expect(try await fx.git(["status", "--porcelain", "--", "long.txt"]) == "UU long.txt")
        #expect(try await fx.git(["ls-files", "-u", "--", "long.txt"]).split(separator: "\n").count == 3)
        #expect(String(decoding: try fx.bytes("long.txt"), as: UTF8.self).contains("<<<<<<<"))

        #expect(try await fx.ops.redo().kind == .resolve)
        #expect(try await fx.git(["status", "--porcelain", "--", "long.txt"]) == "M  long.txt")
        #expect(try fx.bytes("long.txt") == resolved)
    }

    @Test("undo of a resolved file refuses and changes nothing once the file was edited")
    func undoResolveRefusesAfterEdit() async throws {
        let fx = try await Repo(fixture: "conflict")
        defer { fx.copy.remove() }
        try await fx.ops.resolve(path: "long.txt", content: Data("resolved\n".utf8))
        try Data("edited\n".utf8).write(to: fx.repo.appending(path: "long.txt"))
        let edited = try await fx.state()

        await #expect(throws: UndoError.repositoryChanged) { try await fx.ops.undo() }
        #expect(try await fx.state() == edited)
        #expect(try fx.bytes("long.txt") == Data("edited\n".utf8))
    }

    @Test("resolves undone and redone during a merge Histq started keep the merge's undo: continue, then undo it whole")
    func resolveUndoKeepsMergeUndo() async throws {
        let fx = try await Repo(fixture: "conflict")
        defer { fx.copy.remove() }
        // The fixture's merge started outside Histq (no pending entry): start it again through the journal.
        try await fx.git(["merge", "--abort"])
        let main = try await fx.git(["rev-parse", "HEAD"])
        await #expect(throws: GitError.self) { try await fx.ops.merge("feature") }

        try await fx.ops.resolve(path: "long.txt", content: Data("first\n".utf8))
        #expect(try await fx.ops.undo().kind == .resolve)
        try await fx.ops.resolve(path: "long.txt", content: Data("second\n".utf8))
        try await fx.ops.resolve(path: "add.txt", content: Data("add\n".utf8))
        try await fx.ops.resolve(path: "gone.txt", content: nil)
        try await fx.ops.continueOperation(.merge)
        #expect(try await fx.git(["rev-parse", "HEAD^1"]) == main)

        #expect(try await fx.ops.undo().kind == .merge)
        #expect(try await fx.git(["rev-parse", "HEAD"]) == main)
        #expect(try await fx.git(["status", "--porcelain"]).isEmpty)
    }
}
