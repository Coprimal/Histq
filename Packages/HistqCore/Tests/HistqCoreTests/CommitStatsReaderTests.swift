// AI Catch Up's numstat reader (task 1.5), on one temp repo with a modify, a rename with an edit and a merge: a
// rename is one entry with its old path and only its changed lines (never a whole delete plus add), and a merge is
// flagged with no files.
import Foundation
import HistqCore
import Testing

struct CommitStatsReaderTests {
    @Test("a rename is one entry with its changed lines only, and a merge is flagged with no files")
    func modifyRenameMerge() async throws {
        let repo = try await AIChatReferenceTests.Repo()
        defer { repo.remove() }
        let lines = (1...20).map { "line \($0)\n" }
        try await repo.commit("base", ["a.txt": "one\ntwo\n", "b.txt": lines.joined()])
        let modify = try await repo.commit("modify", ["a.txt": "one\nTWO\n"])
        try await repo.git(["mv", "b.txt", "c.txt"])
        var edited = lines
        edited[9] = "line ten\n"
        let rename = try await repo.commit("rename", ["c.txt": edited.joined()])
        try await repo.git(["checkout", "-q", "-b", "side"])
        try await repo.commit("side", ["d.txt": "side\n"])
        try await repo.git(["checkout", "-q", "main"])
        try await repo.git(["merge", "-q", "--no-ff", "-m", "merge side", "side"])
        let merge = try await repo.git(["rev-parse", "HEAD"])

        let env = try await GitInvocation.readEnvironment(
            profile: nil, base: repo.base, runner: repo.runner, cwd: repo.repo)
        let stats = try await CommitStatsReader.read(
            [modify, rename, merge], runner: repo.runner, cwd: repo.repo, env: env)

        #expect(stats[modify] == CommitStats(files: [
            .init(path: "a.txt", oldPath: nil, added: 1, deleted: 1, isBinary: false),
        ]))
        #expect(stats[rename] == CommitStats(files: [
            .init(path: "c.txt", oldPath: "b.txt", added: 1, deleted: 1, isBinary: false),
        ]))
        #expect(stats[merge] == CommitStats(files: [], isMerge: true))
    }
}
