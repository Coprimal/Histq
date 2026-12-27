// The git binary Histq runs: the path set in Settings, else the first `git` in a fixed list of folders (Homebrew on
// Apple silicon, then Intel, then `/usr/bin`), so no read waits for the login shell (see `LoginShellPath`). The Rust
// core (core/histq-core/src/toolchain.rs) looks for it and checks that it runs and is recent enough. `/usr/bin/git` is
// only a shim, which pops an installer without the Command Line Tools: the core asks `xcode-select -p` first, and then
// takes the real binary in the developer folder that names.
import Foundation

/// A git version such as `2.39.5`.
public struct GitVersion: Comparable, Sendable, CustomStringConvertible {
    public let major: Int
    public let minor: Int
    public let patch: Int

    public init(_ major: Int, _ minor: Int, _ patch: Int = 0) {
        self.major = major
        self.minor = minor
        self.patch = patch
    }

    /// Parses `git --version` output: `git version 2.39.5 (Apple Git-154)`, `git version 2.47.0.rc1`,
    /// `git version 2.45.0.windows.1`.
    public init?(parsing output: String) {
        struct Reply: Decodable { let version: [Int]? }
        let reply = RustCore.must {
            try RustCore.call(CoreMessage("git.version", ["output": output])) { try $0.decode(Reply.self) }
        }
        guard let version = reply.version else { return nil }
        self.init(version)
    }

    /// Major, minor and patch, as the core sends a version.
    fileprivate init(_ numbers: [Int]) {
        self.init(numbers[0], numbers[1], numbers[2])
    }

    public var description: String { "\(major).\(minor).\(patch)" }

    public static func < (lhs: GitVersion, rhs: GitVersion) -> Bool {
        (lhs.major, lhs.minor, lhs.patch) < (rhs.major, rhs.minor, rhs.patch)
    }
}

/// Why no usable git was found.
public enum GitExecutableError: Error, Equatable, Sendable {
    /// Only `/usr/bin/git` is available and the Command Line Tools are not installed.
    case commandLineToolsMissing
    /// No `git` in any of `GitExecutable.searchDirectories`.
    case notFound
    /// The path set in Settings is not an executable file (or could not be started).
    case notExecutable(path: String)
    /// The git found is older than `GitExecutable.minimumVersion`.
    case tooOld(GitVersion)
    /// `git --version` failed or printed something unexpected (its output, trimmed).
    case unrecognizedVersion(String)
}

/// A git binary that was checked to run and to be recent enough.
public struct GitExecutable: Sendable, Equatable {
    /// For the texts that name it: the core checks against its own `GitVersion::MINIMUM`, which must be the same.
    public static let minimumVersion = GitVersion(2, 36)

    public let url: URL
    public let version: GitVersion

    /// Where `resolve` looks for git, in order, when no override is set.
    public static let searchDirectories = ["/opt/homebrew/bin", "/usr/local/bin", "/usr/bin"]

    /// The fixed PATH of automatic reads: known at once, unlike the login shell's (`LoginShellPath`).
    public static let fixedPath = "/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin"

    /// `override` (a path from Settings, `~` allowed) when set, else the first executable `git` in
    /// `directories` (`searchDirectories` by default). An override that is not executable throws instead of
    /// falling back, so Settings can show the problem. A `/usr/bin/git` found while the Command Line Tools are
    /// missing is skipped; if nothing else is found the result is `.commandLineToolsMissing`. It never waits
    /// for the login shell: it takes a `git --version` (and `xcode-select -p` for `/usr/bin/git`). In a cancelled
    /// task it stops them and throws `CancellationError`.
    public static func resolve(
        override: String? = nil, directories: [String] = searchDirectories
    ) async throws -> GitExecutable {
        if let override = override?.trimmingCharacters(in: .whitespacesAndNewlines), !override.isEmpty {
            let path = (override as NSString).expandingTildeInPath
            // A relative path would be looked up in the app's current folder.
            var isDirectory: ObjCBool = false
            guard path.hasPrefix("/"),
                  FileManager.default.fileExists(atPath: path, isDirectory: &isDirectory), !isDirectory.boolValue,
                  FileManager.default.isExecutableFile(atPath: path)
            else { throw GitExecutableError.notExecutable(path: path) }
            return try await validate(at: URL(filePath: path))
        }
        return try await find(["folders": directories])
    }

    /// Checks the git at `url`: the Command Line Tools first when it is `/usr/bin/git` (symlinks resolved), which
    /// is then replaced by the git of the developer folder `xcode-select -p` names when there is one; then
    /// `git --version` against `minimumVersion`.
    public static func validate(at url: URL) async throws -> GitExecutable {
        try await find(["paths": [url.path]])
    }

    /// `search` is the one in `FIND` of histq_core.h.
    private static func find(_ search: [String: [String]]) async throws -> GitExecutable {
        struct Request: Encodable {
            let search: [String: [String]]
            let on_unusable = "stop"
            let stop_mode = "interrupt"
        }
        struct Reply: Decodable {
            let path: String
            let version: [Int]
        }
        do {
            let reply: Reply = try await RustCore.run(CoreMessage("git.find", Request(search: search))).decode()
            return GitExecutable(
                url: URL(filePath: reply.path, directoryHint: .notDirectory), version: GitVersion(reply.version))
        } catch {
            throw Self.error(error)
        }
    }

    /// The core's error as a `GitExecutableError`; one that says nothing about a git is a `GitError`.
    private static func error(_ error: any Error) -> any Error {
        struct Reply: Decodable {
            struct Fields: Decodable {
                let path: String?
                let version: [Int]?
                let output: String?
            }
            let fields: Fields
        }
        guard let failure = error as? CoreFailure else { return error }
        let fields = (try? JSONDecoder().decode(Reply.self, from: failure.json))?.fields
        switch (failure.kind, fields?.path, fields?.version, fields?.output) {
        case ("git_tools_missing", _, _, _): return GitExecutableError.commandLineToolsMissing
        case ("git_not_found", _, _, _): return GitExecutableError.notFound
        case ("git_not_executable", let path?, _, _): return GitExecutableError.notExecutable(path: path)
        case ("git_too_old", _, let version?, _): return GitExecutableError.tooOld(GitVersion(version))
        case ("git_unrecognized", _, _, let output?):
            return GitExecutableError.unrecognizedVersion(output.trimmingCharacters(in: .whitespacesAndNewlines))
        default: return GitError.from(failure)
        }
    }
}
