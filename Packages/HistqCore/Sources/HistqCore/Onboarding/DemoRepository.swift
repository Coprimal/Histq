// The throwaway demo repository the onboarding tour runs on: branches, a merge, a tag, a stash, a linked worktree and
// uncommitted changes. The Rust core (core/histq-core/src/ops/demo.rs) makes it without the user's git config and
// hooks, and removes it again only when the folder carries its marker.
import Foundation

public enum DemoRepository {
    /// Why `remove` refused to delete a folder.
    public enum RemoveError: Error, Equatable, Sendable {
        /// No `.histq-demo` marker file (or the folder is not a real directory).
        case notADemo(String)
        /// The folder does not sit directly inside the expected parent.
        case wrongParent(String)
        /// `/`, the home folder or a folder that holds it.
        case protectedFolder(String)
        /// A folder on the way to it is a link.
        case linkOnPath(String)
    }

    /// The marker file at the top of a demo base folder.
    public static let marker = ".histq-demo"
    /// The main repository's folder name inside the base folder.
    public static let repoName = "histq-demo"

    /// Makes `<parent>/demo-<id>/` holding the marker, the repository `histq-demo` and its linked worktree, and returns
    /// the repository's URL. On any failure (cancellation included) the half-built folder is removed. A cancel that
    /// comes once it is done still returns it: the caller removes it then.
    public static func create(in parent: URL, runner: GitRunner, baseEnv: [String: String]) async throws -> URL {
        struct Fields: Encodable {
            let parent: String
            let dates: [String]
        }
        struct Reply: Decodable { let folder: String }
        // A folder that is missing has no links to resolve.
        try FileManager.default.createDirectory(at: parent, withIntermediateDirectories: true)
        let fields = Fields(parent: resolved(parent).path, dates: dates())
        do {
            let reply: Reply = try await runner.runOp(
                "demo.create", fields, cwd: parent, env: baseEnv, writes: true
            ).decode()
            return parent.appending(path: URL(filePath: reply.folder).lastPathComponent, directoryHint: .isDirectory)
                .appending(path: repoName, directoryHint: .isDirectory)
        } catch {
            throw GitError.from(error)
        }
    }

    /// Deletes a demo base folder (and so its worktree registration, since both folders live in it). Refuses
    /// unless `base` is a real directory holding the `.histq-demo` marker as a regular file, sits directly inside
    /// `parent`, and is neither `/` nor the home folder. It can wait for the disk: keep it off the main thread.
    public static func remove(base: URL, parent: URL) throws {
        let base = base.standardizedFileURL
        // Not the links of `base` itself: a demo is never one.
        let folder = resolved(base.deletingLastPathComponent()).appending(path: base.lastPathComponent)
        try call("demo.remove", folder: folder.path, parent: parent) { _ in }
    }

    /// Deletes every demo that an earlier run left in `parent`, and returns why others stay there. It can wait for the
    /// disk: keep it off the main thread.
    public static func sweep(in parent: URL) throws -> [any Error] {
        // The links on the way to a missing folder do not resolve, and the core refuses those.
        guard FileManager.default.fileExists(atPath: parent.path) else { return [] }
        return try call("demo.sweep", parent: parent) { reply in
            let reply = try JSONSerialization.jsonObject(with: Data(reply.json)) as? [String: Any]
            return (reply?["left"] as? [[String: Any]] ?? []).map { CoreFailure.nested($0["error"]) }
        }
    }

    // MARK: - Helpers

    /// The core refuses a demo behind a link, but the user may have moved the app's folder to another disk with one.
    private static func resolved(_ folder: URL) -> URL {
        folder.standardizedFileURL.resolvingSymlinksInPath()
    }

    private struct Request: Encodable {
        let folder: String?
        let parent: String
        let homes: [String]
    }

    private static func call<R>(
        _ name: String, folder: String? = nil, parent: URL, _ read: (CoreView) throws -> R
    ) throws -> R {
        let homes = [URL(filePath: NSHomeDirectory()), FileManager.default.homeDirectoryForCurrentUser]
        let request = Request(folder: folder, parent: resolved(parent).path, homes: homes.map { resolved($0).path })
        do {
            return try RustCore.call(CoreMessage(name, request), read)
        } catch {
            throw GitError.from(error)
        }
    }

    /// When the 18 dated steps of the demo ran: one hour apart, the last one about an hour before now, each as
    /// `<unix seconds> <±hhmm>` in the local time zone.
    private static func dates() -> [String] {
        let count = 18
        let start = Date.now.addingTimeInterval(-Double(count + 1) * 3600)
        return (1...count).map { step in
            let date = start.addingTimeInterval(Double(step) * 3600)
            let offset = TimeZone.current.secondsFromGMT(for: date) / 60
            let zone = String(format: "%@%02d%02d", offset < 0 ? "-" : "+", abs(offset) / 60, abs(offset) % 60)
            return "\(Int(date.timeIntervalSince1970)) \(zone)"
        }
    }
}
