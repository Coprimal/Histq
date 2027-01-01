// Key feature and security tests for the write operations and RepoState (task 3.4), each on a private
// fixture copy with the hermetic environment: a conflicting merge gives a merging state and abort restores
// HEAD; a merge is reverted with `-m 1`; option-looking names and paths never become options; a
// force-with-lease push is refused once the origin moved (and accepted with the right sha); the rebase
// fixture's labels are swapped (A = upstream, B = the replayed commit); remotes round-trip; one file
// of a stash comes back.
import Foundation
import HistqCore
import Synchronization
import Testing

struct GitOperationsTests {
    /// A fixture copy, the operations on one of its repos and the read environment for it.
    struct Repo {
        let copy: FixtureCopy
        let repo: URL
        let ops: GitOperations

        init(_ name: String) async throws {
            copy = try await Fixtures.copy()
            repo = copy.repo(name)
            ops = GitOperations(
                runner: copy.runner, cwd: repo, env: GitInvocation.environment(profile: nil, base: copy.base),
                networkTimeout: .seconds(30))
        }

        @discardableResult
        func git(_ args: [String]) async throws -> String { try await copy.git(args, in: repo) }

        /// `folder`: of the repo, as when only that was opened.
        func state(in folder: String = "") async throws -> RepoState {
            let cwd = repo.appending(path: folder, directoryHint: .isDirectory)
            let env = try await GitInvocation.readEnvironment(
                profile: nil, base: copy.base, runner: copy.runner, cwd: cwd)
            return try await RepoState.read(runner: copy.runner, cwd: cwd, env: env)
        }

        func lines(_ args: [String]) async throws -> [String] {
            try await git(args).split(separator: "\n").map(String.init)
        }
    }

    @Test("a conflicting merge gives a merging state with long.txt conflicted, and abort restores HEAD")
    func mergeConflictThenAbort() async throws {
        let fx = try await Repo("conflict")
        defer { fx.copy.remove() }
        // The fixture is stopped in this same merge: abort it first, then merge again.
        try await fx.ops.abortOperation(.merge)
        #expect(try await fx.state().operation == .none)
        let head = try await fx.git(["rev-parse", "HEAD"])

        await #expect {
            try await fx.ops.merge("feature")
        } throws: { error in
            if case GitError.conflict = error { true } else { false }
        }
        let merging = try await fx.state()
        #expect(merging.operation == .merge)
        #expect(merging.conflictedPaths.contains("long.txt"))
        #expect(Set(merging.conflictedPaths) == ["add.txt", "gone.txt", "long.txt"])
        // A folder of the repository knows of the conflicts outside of it.
        try FileManager.default.createDirectory(at: fx.repo.appending(path: "sub"), withIntermediateDirectories: false)
        #expect(try await fx.state(in: "sub") == merging)
        #expect(merging.labels == ConflictLabels(a: "main", b: "feature"))

        try await fx.ops.abortOperation(.merge)
        let after = try await fx.state()
        #expect(after.operation == .none)
        #expect(after.conflictedPaths.isEmpty)
        #expect(try await fx.git(["rev-parse", "HEAD"]) == head)
        #expect(try await fx.git(["status", "--porcelain"]).isEmpty)
    }

    @Test("reverting a merge with -m 1 undoes the merged branch's changes on top of HEAD")
    func revertMergeWithMainline() async throws {
        let fx = try await Repo("graph")
        defer { fx.copy.remove() }
        // The fixture's index is dirty (staged and untracked WIP): revert refuses until it is stashed.
        try await fx.ops.stashPush(message: "before revert")
        #expect(try await fx.git(["status", "--porcelain"]).isEmpty)
        let head = try await fx.git(["rev-parse", "HEAD"])
        let merge = try await fx.git(["rev-parse", "v1.0^{commit}"])
        #expect(try await fx.lines(["rev-list", "--parents", "-n", "1", merge]).first?.split(separator: " ").count == 3)

        try await fx.ops.revert(merge, mainline: 1)
        #expect(try await fx.git(["rev-parse", "HEAD^"]) == head)
        #expect(try await fx.git(["log", "-1", "--format=%s"]) == "Revert \"Merge branch 'develop'\"")
        // The develop side (config, feature, changelog) is gone; main's later VERSION commit stays.
        let merged = ["src/config.swift", "src/feature.swift", "CHANGELOG.md"]
        _ = try await fx.copy.runner.run(
            ["diff", "--quiet", "\(merge)^1", "HEAD", "--"] + merged, cwd: fx.repo, env: fx.copy.base)
        #expect(try await fx.git(["show", "HEAD:VERSION"]) == "1.0.1")
    }

    @Test("one file of a stash comes back, a tracked and an untracked one, and the index stays")
    func stashRestoreFile() async throws {
        let fx = try await Repo("graph")
        defer { fx.copy.remove() }
        let content = { (path: String) in try Data(contentsOf: fx.repo.appending(path: path)) }
        let tracked = try content("README.md")
        let untracked = try content("untracked.txt")
        try await fx.ops.stashPush()
        let stash = try await fx.git(["rev-parse", "refs/stash"])
        #expect(try content("README.md") != tracked)

        try await fx.ops.stashRestoreFile(stash, path: "README.md", untracked: false)
        try await fx.ops.stashRestoreFile(stash, path: "untracked.txt", untracked: true)
        #expect(try content("README.md") == tracked)
        #expect(try content("untracked.txt") == untracked)
        #expect(try await fx.lines(["status", "--porcelain"]) == [" M README.md", "?? untracked.txt"])
    }

    @Test("names and revisions that look like options are rejected or never parsed as options")
    func optionLookingNamesAreRejected() async throws {
        let fx = try await Repo("graph")
        defer { fx.copy.remove() }
        let branchesBefore = try await fx.git(["for-each-ref", "--format=%(refname)"])

        await #expect(throws: GitOperationError.invalidBranchName("-x")) {
            try await fx.ops.createBranch("-x", from: "HEAD")
        }
        await #expect(throws: GitOperationError.invalidBranchName("-x")) {
            try await fx.ops.renameBranch("develop", to: "-x")
        }
        await #expect(throws: GitOperationError.invalidTagName("-x")) {
            try await fx.ops.createTag("-x", at: "HEAD")
        }
        await #expect(throws: GitOperationError.invalidBranchName("a..b")) {
            try await fx.ops.createBranch("a..b", from: "HEAD")
        }
        // A revision is never an option: `--orphan=evil` is an unknown revision, not a new branch.
        await #expect(throws: GitError.self) {
            try await fx.ops.checkout(commit: "--orphan=evil")
        }
        #expect(try await fx.git(["for-each-ref", "--format=%(refname)"]) == branchesBefore)
        #expect(try await fx.git(["rev-parse", "--abbrev-ref", "HEAD"]) == "main")
    }

    @Test("the file named -rf stages and unstages as a path, nothing else changes")
    func dashFileStagesAsPath() async throws {
        let fx = try await Repo("graph")
        defer { fx.copy.remove() }
        let stagedBefore = try await fx.lines(["diff", "--cached", "--name-only"])
        #expect(!stagedBefore.contains("-rf"))

        try await fx.ops.stage(["-rf"])
        let staged = try await fx.lines(["diff", "--cached", "--name-only"])
        #expect(Set(staged) == Set(stagedBefore + ["-rf"]))
        #expect(try await fx.lines(["ls-files", "--others", "--exclude-standard"]) == ["untracked.txt"])
        #expect(FileManager.default.fileExists(atPath: fx.repo.appending(path: "-rf").path))

        try await fx.ops.unstage(["-rf"])
        #expect(try await fx.lines(["diff", "--cached", "--name-only"]) == stagedBefore)
        await #expect(throws: GitOperationError.noPaths) { try await fx.ops.stage([]) }
    }

    @Test("force-with-lease is refused after the origin moved, and accepted with the origin's sha")
    func forceWithLeaseRefusesAfterOriginMoved() async throws {
        let fx = try await Repo("graph")
        defer { fx.copy.remove() }
        let origin = fx.copy.repo("graph-origin.git")
        let expected = try await fx.git(["rev-parse", "origin/main"])
        #expect(try await fx.git(["rev-parse", "main"]) == expected)

        // Someone else pushes to origin's main (origin/main here is not fetched, so it is stale).
        let moved = try await fx.git(["commit-tree", "-p", "main", "-m", "pushed elsewhere", "main^{tree}"])
        try await fx.git(["push", "-q", "origin", "\(moved):refs/heads/main"])
        // Local main is rewritten.
        let rewritten = try await fx.git(["commit-tree", "-p", "main", "-m", "rewritten", "main^{tree}"])
        try await fx.git(["update-ref", "refs/heads/main", rewritten])

        await #expect {
            try await fx.ops.push(branch: "main", to: "origin", forceWithLease: expected)
        } throws: { error in
            if case GitError.nonFastForward = error { true } else { false }
        }
        #expect(try await fx.copy.git(["rev-parse", "refs/heads/main"], in: origin) == moved)

        try await fx.ops.push(branch: "main", to: "origin", forceWithLease: moved)
        #expect(try await fx.copy.git(["rev-parse", "refs/heads/main"], in: origin) == rewritten)
        // A short id could be of something else by now.
        for lease in ["main", String(rewritten.prefix(7))] {
            await #expect(throws: GitOperationError.invalidObjectID(lease)) {
                try await fx.ops.push(branch: "main", to: "origin", forceWithLease: lease)
            }
        }
    }

    @Test("a push refuses what is no name of a branch or a tag before git runs")
    func pushRefusesBadNames() async throws {
        let fx = try await Repo("graph")
        defer { fx.copy.remove() }
        await #expect(throws: GitOperationError.invalidBranchName("a:b")) {
            try await fx.ops.push(branch: "main", to: "origin", as: "a:b")
        }
        await #expect(throws: GitOperationError.invalidBranchName("-d")) {
            try await fx.ops.deleteRemoteBranch("-d", on: "origin")
        }
        await #expect(throws: GitOperationError.invalidTagName("a b")) {
            try await fx.ops.pushTag("a b", to: "origin")
        }
    }

    @Test("the rebase fixture swaps the labels: A = the upstream, B = the commit being replayed")
    func rebaseSwapsLabels() async throws {
        let fx = try await Repo("conflict-rebase")
        defer { fx.copy.remove() }
        let state = try await fx.state()
        #expect(state.operation == .rebase)
        #expect(Set(state.conflictedPaths) == ["add.txt", "gone.txt", "long.txt"])
        let replayed = try await fx.git(["log", "-1", "--format=%h %s", "feature"])
        #expect(replayed.hasSuffix(" Feature changes"))
        #expect(state.labels == ConflictLabels(a: "main", b: replayed))
        // The labels match the stages: :2 holds main's long.txt, :3 the feature commit's.
        #expect(try await fx.git(["show", ":2:long.txt"]) == (try await fx.git(["show", "main:long.txt"])))
        #expect(try await fx.git(["show", ":3:long.txt"]) == (try await fx.git(["show", "feature:long.txt"])))

        try await fx.ops.abortOperation(.rebase)
        #expect(try await fx.state().operation == .none)
        #expect(try await fx.git(["rev-parse", "--abbrev-ref", "HEAD"]) == "feature")
    }

    @Test("remote add, rename and remove round-trip; bad remote names and URLs are rejected")
    func remoteRoundTrip() async throws {
        let fx = try await Repo("graph")
        defer { fx.copy.remove() }
        let url = "../graph-origin.git"

        try await fx.ops.addRemote("backup", url: url)
        #expect(try await fx.lines(["remote"]) == ["backup", "origin"])
        try await fx.ops.renameRemote("backup", to: "mirror.2")
        #expect(try await fx.lines(["remote"]) == ["mirror.2", "origin"])
        #expect(try await fx.git(["config", "remote.mirror.2.url"]) == url)
        try await fx.ops.setRemoteURL("mirror.2", url: "../elsewhere.git")
        #expect(try await fx.git(["config", "remote.mirror.2.url"]) == "../elsewhere.git")
        try await fx.ops.removeRemote("mirror.2")
        #expect(try await fx.lines(["remote"]) == ["origin"])

        for name in ["-x", "bad name", "a/b", "..", "x.lock"] {
            await #expect(throws: GitOperationError.invalidRemoteName(name)) {
                try await fx.ops.addRemote(name, url: url)
            }
        }
        await #expect(throws: GitOperationError.invalidRemoteURL("-oProxyCommand=touch /tmp/x")) {
            try await fx.ops.addRemote("evil", url: "-oProxyCommand=touch /tmp/x")
        }
        #expect(try await fx.lines(["remote"]) == ["origin"])
    }

    @Test("fast-forward moves a behind branch, refuses a diverged one, ff-merges HEAD's, never another worktree's")
    func fastForward() async throws {
        let fx = try await Repo("graph")
        defer { fx.copy.remove() }

        // feature is behind origin/feature by 1: it moves there, HEAD stays on main.
        try await fx.ops.fastForward("feature", to: "refs/remotes/origin/feature")
        #expect(try await fx.git(["rev-parse", "feature"]) == (try await fx.git(["rev-parse", "origin/feature"])))
        #expect(try await fx.git(["rev-parse", "--abbrev-ref", "HEAD"]) == "main")

        // develop is ahead of origin/develop: not a fast-forward.
        let develop = try await fx.git(["rev-parse", "develop"])
        await #expect {
            try await fx.ops.fastForward("develop", to: "refs/remotes/origin/develop")
        } throws: { error in
            if case GitError.nonFastForward = error { true } else { false }
        }
        #expect(try await fx.git(["rev-parse", "develop"]) == develop)

        // wt is checked out in graph-wt: refused, unchanged.
        let wt = try await fx.git(["rev-parse", "wt"])
        let next = try await fx.git(["commit-tree", "-p", "wt", "-m", "next", "wt^{tree}"])
        try await fx.git(["update-ref", "refs/heads/wt-next", next])
        await #expect(throws: (any Error).self) { try await fx.ops.fastForward("wt", to: "refs/heads/wt-next") }
        #expect(try await fx.git(["rev-parse", "wt"]) == wt)

        // The checked-out branch: merge --ff-only, the working tree follows.
        try await fx.git(["stash", "push", "-q", "-u"])
        let main = try await fx.git(["rev-parse", "main"])
        try await fx.git(["reset", "-q", "--hard", "main~1"])
        try await fx.ops.fastForward("main", to: "refs/remotes/origin/main")
        #expect(try await fx.git(["rev-parse", "main"]) == main)
        #expect(try await fx.git(["status", "--porcelain"]).isEmpty)

        await #expect(throws: GitOperationError.invalidBranchName("-x")) {
            try await fx.ops.fastForward("-x", to: "refs/heads/main")
        }
        await #expect(throws: GitOperationError.invalidBranchName("+refs/heads/main")) {
            try await fx.ops.fastForward("feature", to: "+refs/heads/main")
        }
    }

    @Test("Merge modes pass --ff, --ff-only or --no-ff")
    func mergeModes() async throws {
        let sandbox = try await Sandbox()
        defer { sandbox.remove() }
        let repo = try await sandbox.makeRepo("modes")
        let ops = GitOperations(
            runner: sandbox.runner, cwd: repo, env: GitInvocation.environment(profile: nil, base: sandbox.base))
        let base = try await sandbox.git(["rev-parse", "HEAD"], in: repo)
        try await sandbox.git(["checkout", "-q", "-b", "ahead"], in: repo)
        try Data("ahead\n".utf8).write(to: repo.appending(path: "ahead.txt"))
        try await sandbox.git(["add", "ahead.txt"], in: repo)
        try await sandbox.git(["commit", "-q", "-m", "ahead"], in: repo)
        let ahead = try await sandbox.git(["rev-parse", "HEAD"], in: repo)
        try await sandbox.git(["checkout", "-q", "main"], in: repo)

        // --ff: HEAD moves to the tip, no new commit.
        try await ops.merge("ahead", mode: .fastForward)
        #expect(try await sandbox.git(["rev-parse", "HEAD"], in: repo) == ahead)

        // --no-ff on a fast-forwardable branch: a two-parent merge commit.
        try await sandbox.git(["reset", "-q", "--hard", base], in: repo)
        try await ops.merge("ahead", mode: .noFastForward)
        #expect(try await sandbox.git(["rev-parse", "HEAD^1", "HEAD^2"], in: repo) == "\(base)\n\(ahead)")
        #expect(try await sandbox.git(["log", "-1", "--format=%s"], in: repo) == "Merge branch 'ahead' into main")

        // --ff-only on a diverged branch: refused, HEAD unchanged.
        try await sandbox.git(["reset", "-q", "--hard", base], in: repo)
        try await sandbox.git(["commit", "-q", "--allow-empty", "-m", "local"], in: repo)
        let local = try await sandbox.git(["rev-parse", "HEAD"], in: repo)
        await #expect {
            try await ops.merge("ahead", mode: .fastForwardOnly)
        } throws: { error in
            if case GitError.nonFastForward = error { true } else { false }
        }
        #expect(try await sandbox.git(["rev-parse", "HEAD"], in: repo) == local)

        #expect(try await ops.isAncestor(base, of: "ahead"))
        #expect(try await ops.isAncestor("ahead", of: "main") == false)
        await #expect(throws: GitError.self) { try await ops.isAncestor("no-such-rev", of: "main") }
    }

    @Test("ignore appends one line to the top level's .gitignore, keeping its bytes (CRLF, no final newline) and mode")
    func ignoreKeepsBytes() async throws {
        let fx = try await Repo("graph")
        defer { fx.copy.remove() }
        let file = fx.repo.appending(path: ".gitignore")
        let before = Data("a\r\nb".utf8)
        try before.write(to: file)
        try FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: file.path)
        // From a subfolder: the line still goes to the top level's .gitignore.
        let sub = fx.repo.appending(path: "sub", directoryHint: .isDirectory)
        try FileManager.default.createDirectory(at: sub, withIntermediateDirectories: false)
        let ops = GitOperations(
            runner: fx.copy.runner, cwd: sub, env: GitInvocation.environment(profile: nil, base: fx.copy.base))

        try await ops.ignore(pattern: "/x", in: .gitignore)
        #expect(try Data(contentsOf: file) == before + Data("\n/x\n".utf8))
        try await ops.ignore(pattern: "/y", in: .gitignore)
        #expect(try Data(contentsOf: file) == before + Data("\n/x\n/y\n".utf8))
        let mode = try FileManager.default.attributesOfItem(atPath: file.path)[.posixPermissions] as? Int
        #expect(mode == 0o600)
        #expect(!FileManager.default.fileExists(atPath: sub.appending(path: ".gitignore").path))
        // The exclude path git gives is relative to the subfolder.
        try await ops.ignore(pattern: "/z", in: .infoExclude)
        let exclude = try Data(contentsOf: fx.repo.appending(path: ".git/info/exclude"))
        #expect(exclude.suffix(3) == Data("/z\n".utf8))

        // A line break would add a second pattern: refused, nothing written.
        await #expect(throws: GitOperationError.self) { try await ops.ignore(pattern: "a\n*", in: .gitignore) }
        #expect(try Data(contentsOf: file) == before + Data("\n/x\n/y\n".utf8))
    }

    @Test("a file named \"#a*b \" is escaped so git ignores only it, none of its look-alikes")
    func ignoreEscapesSpecialNames() async throws {
        let fx = try await Repo("graph")
        defer { fx.copy.remove() }
        try FileManager.default.createDirectory(at: fx.repo.appending(path: "sub"), withIntermediateDirectories: false)
        let names = ["#a*b ", "#axb ", "#a*b", "#a*b  ", "x#a*b ", "sub/#a*b "]
        for name in names { try Data().write(to: fx.repo.appending(path: name)) }

        let pattern = GitOperations.ignorePattern(file: "#a*b ")
        #expect(pattern == "/\\#a\\*b\\ ")
        try await fx.ops.ignore(pattern: pattern, in: .gitignore)
        #expect(try await fx.git(["check-ignore", "--no-index", "--"] + names) == "#a*b ")
    }

    @Test("folder and extension patterns; .infoExclude writes the resolved exclude file, a linked worktree's too")
    func ignoreFolderExtensionAndExclude() async throws {
        #expect(GitOperations.ignorePattern(folder: "build/out") == "/build/out/")
        #expect(GitOperations.ignorePattern(extension: "log") == "*.log")
        #expect(GitOperations.ignorePattern(file: "!x?[1]\\") == "/\\!x\\?\\[1]\\\\")

        let fx = try await Repo("graph")
        defer { fx.copy.remove() }
        let fm = FileManager.default
        let info = fx.repo.appending(path: ".git/info", directoryHint: .isDirectory)
        let exclude = info.appending(path: "exclude")
        try? fm.removeItem(at: info)  // a missing info folder is made
        let gitignore = try? Data(contentsOf: fx.repo.appending(path: ".gitignore"))

        try await fx.ops.ignore(pattern: GitOperations.ignorePattern(extension: "tmp"), in: .infoExclude)
        try await fx.ops.ignore(pattern: GitOperations.ignorePattern(folder: "out"), in: .infoExclude)
        #expect(try Data(contentsOf: exclude) == Data("*.tmp\n/out/\n".utf8))
        #expect((try? Data(contentsOf: fx.repo.appending(path: ".gitignore"))) == gitignore)
        // A cwd URL without a trailing slash still resolves inside the repo, not its parent.
        let noSlash = GitOperations(
            runner: fx.copy.runner, cwd: URL(filePath: fx.repo.path, directoryHint: .notDirectory),
            env: GitInvocation.environment(profile: nil, base: fx.copy.base))
        try await noSlash.ignore(pattern: "/no-slash", in: .infoExclude)
        #expect(try Data(contentsOf: exclude) == Data("*.tmp\n/out/\n/no-slash\n".utf8))
        for folder in ["sub", "out", "sub/out"] {
            try fm.createDirectory(at: fx.repo.appending(path: folder), withIntermediateDirectories: false)
        }
        let names = ["a.tmp", "sub/b.tmp", "out/c", "sub/out/d", "keep.tmpx"]
        for name in names { try Data().write(to: fx.repo.appending(path: name)) }
        #expect(try await fx.git(["check-ignore", "--no-index", "--"] + names) == "a.tmp\nsub/b.tmp\nout/c")

        // The linked worktree graph-wt shares the main repo's info/exclude.
        let wt = GitOperations(
            runner: fx.copy.runner, cwd: fx.copy.repo("graph-wt"),
            env: GitInvocation.environment(profile: nil, base: fx.copy.base))
        try await wt.ignore(pattern: "/wt-only", in: .infoExclude)
        #expect(try Data(contentsOf: exclude) == Data("*.tmp\n/out/\n/no-slash\n/wt-only\n".utf8))
    }

    @Test("a symlinked .gitignore (dangling too) or info folder is refused and left untouched")
    func ignoreRefusesSymlinks() async throws {
        let fx = try await Repo("graph")
        defer { fx.copy.remove() }
        let fm = FileManager.default
        let outside = fx.copy.folder.appending(path: "outside.txt")
        try Data("keep\n".utf8).write(to: outside)
        let link = fx.repo.appending(path: ".gitignore")
        try? fm.removeItem(at: link)
        try fm.createSymbolicLink(atPath: link.path, withDestinationPath: outside.path)

        await #expect(throws: UndoError.self) { try await fx.ops.ignore(pattern: "/x", in: .gitignore) }
        #expect(try fm.destinationOfSymbolicLink(atPath: link.path) == outside.path)
        #expect(try Data(contentsOf: outside) == Data("keep\n".utf8))
        try fm.removeItem(at: outside)
        await #expect(throws: UndoError.self) { try await fx.ops.ignore(pattern: "/x", in: .gitignore) }
        #expect(!fm.fileExists(atPath: outside.path))
        #expect(try fm.destinationOfSymbolicLink(atPath: link.path) == outside.path)

        let info = fx.repo.appending(path: ".git/info")
        try? fm.removeItem(at: info)
        let elsewhere = fx.copy.folder.appending(path: "elsewhere", directoryHint: .isDirectory)
        try fm.createDirectory(at: elsewhere, withIntermediateDirectories: false)
        try fm.createSymbolicLink(atPath: info.path, withDestinationPath: elsewhere.path)
        await #expect(throws: UndoError.self) { try await fx.ops.ignore(pattern: "/x", in: .infoExclude) }
        #expect(try fm.contentsOfDirectory(atPath: elsewhere.path).isEmpty)
    }

    // MARK: - Clone

    /// Clones from nowhere with the git `script` (`$5` is the folder of the clone), in a folder of its own.
    private func clone(
        _ script: String, parent: URL, progress: @escaping @Sendable (String) -> Void
    ) async throws {
        let git = parent.appending(path: "git")
        try Fixtures.writeScript(script, to: git)
        try await GitOperations.clone(
            url: "https://h.invalid/a.git", into: parent.appending(path: "new"), runner: GitRunner(executable: git),
            env: Fixtures.hermeticEnvironment(home: parent), progress: progress)
    }

    @Test("a clone hands on git's progress alone, all of it before it ends; a failed one says why, and git's rest stays")
    func cloneProgress() async throws {
        let parent = try Fixtures.makeTempDirectory()
        defer { Fixtures.removeTempDirectory(parent) }
        let script = """
            mkdir "$5"
            echo "not progress"
            printf 'Cloning\\nReceiving 1%%\\rReceiving 2%%\\rfatal: no' >&2
            """
        let expected = ["Cloning", "Receiving 1%", "Receiving 2%", "fatal: no"]
        for exit in [0, 128] {
            let folder = parent.appending(path: "\(exit)", directoryHint: .isDirectory)
            try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: false)
            let lines = Mutex<[String]>([])
            let result: Result<Void, any Error>
            do {
                try await clone("\(script)\nexit \(exit)", parent: folder) { line in lines.withLock { $0.append(line) } }
                result = .success(())
            } catch {
                result = .failure(error)
            }
            #expect(lines.withLock { $0 } == expected)
            if exit == 0 {
                try result.get()
            } else {
                #expect {
                    try result.get()
                } throws: { error in
                    if case GitError.other(128, let tail) = error { tail.contains("fatal: no") } else { false }
                }
            }
            #expect(FileManager.default.fileExists(atPath: folder.appending(path: "new").path))
        }
    }

    @Test("a cancelled clone stops git and throws CancellationError, also when git leaves its folder")
    func cancelClone() async throws {
        let parent = try Fixtures.makeTempDirectory()
        defer { Fixtures.removeTempDirectory(parent) }
        let (started, start) = AsyncStream.makeStream(of: Void.self)
        let task = Task {
            try await clone("mkdir \"$5\"\necho started >&2\nexec sleep 60", parent: parent) { _ in start.finish() }
        }
        for await _ in started {}
        let clock = ContinuousClock()
        let cancelled = clock.now
        task.cancel()
        await #expect(throws: CancellationError.self) { try await task.value }
        // Not only the wait for it: git would sleep on.
        #expect(clock.now - cancelled < .seconds(30))
    }

    @Test("a clone goes into an empty folder; what is in another one stays, and without a parent no git starts")
    func cloneDestination() async throws {
        let fx = try await Repo("graph")
        defer { fx.copy.remove() }
        let clone = { (name: String) in
            let folder = fx.copy.folder.appending(path: name)
            try await GitOperations.clone(
                url: fx.repo.path, into: folder, runner: fx.copy.runner, env: fx.copy.base) { _ in }
        }
        let empty = fx.copy.folder.appending(path: "empty")
        try FileManager.default.createDirectory(at: empty, withIntermediateDirectories: false)
        try await clone("empty")
        #expect(FileManager.default.fileExists(atPath: empty.appending(path: ".git").path))

        try FileManager.default.removeItem(at: empty.appending(path: ".git"))
        let before = try FileManager.default.contentsOfDirectory(atPath: empty.path)
        await #expect {
            try await clone("empty")
        } throws: { error in
            if case GitError.other(128, let tail) = error { tail.contains("already exists") } else { false }
        }
        #expect(try FileManager.default.contentsOfDirectory(atPath: empty.path) == before)
        await #expect {
            try await clone("missing/new")
        } throws: { error in
            if case GitError.launchFailed = error { true } else { false }
        }
        await #expect(throws: GitOperationError.invalidRemoteURL("--upload-pack=x")) {
            try await GitOperations.clone(
                url: "--upload-pack=x", into: empty, runner: fx.copy.runner, env: fx.copy.base) { _ in }
        }
    }
}
