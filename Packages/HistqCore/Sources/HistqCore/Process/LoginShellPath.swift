// The login shell's PATH, for writes and network commands (clone, fetch, push, commit with hooks), so git-lfs,
// gpg, credential helpers and hooks find the user's tools. A GUI app only gets launchd's minimal PATH, and the
// login shell (`$SHELL -ilc`) takes seconds, so the last PATH is kept in a cache file whose location the app
// injects: a launch uses it at once and refreshes it in the background. Without a cache, `value()` waits for
// the shell. Automatic reads never use this PATH: they use `GitExecutable.fixedPath`. The Rust core
// (core/histq-core/src/login_shell.rs) runs the shell, and checks and merges PATHs; the cache is kept here.
//
// The cache is data only: one PATH string, never executed nor evaluated by a shell. A file that is not a
// valid PATH (see `isValid(_:)`) is ignored.
import Foundation

public actor LoginShellPath {
    /// The largest cache file read; a bigger one is ignored.
    static let maxCacheSize = 64 * 1024

    private let cacheFile: URL?
    private let resolver: @Sendable () async -> String?
    /// The newest valid PATH: the cache's, then the shell's.
    private var latest: String?
    private var cacheLoaded = false
    private var refresh: Task<String, Never>?

    /// `cacheFile`: where the last PATH is kept (nil: no cache). `resolver`: the raw PATH of the login shell, or
    /// nil when it could not be read (tests inject one; the default runs `$SHELL -ilc`).
    public init(
        cacheFile: URL?, resolver: @escaping @Sendable () async -> String? = { await LoginShellPath.shellPath() }
    ) {
        self.cacheFile = cacheFile
        self.resolver = resolver
    }

    /// Loads the cache and starts the one shell refresh of this instance without waiting: call at launch.
    public nonisolated func prepare() {
        Task.detached(priority: .utility) { _ = await self.value() }
    }

    /// The cached PATH at once when there is a valid one (the shell refresh then runs in the background), else
    /// the shell's, once it answered. If the shell fails, the inherited PATH plus Homebrew's folders.
    public func value() async -> String {
        loadCacheIfNeeded()
        let refresh = startRefresh()
        if let latest { return latest }
        return await refresh.value
    }

    /// A cache value is a PATH: not empty, no empty entry, every entry an absolute path, no newline, carriage
    /// return or NUL. The folders need not exist (a PATH may name missing ones).
    public static func isValid(_ path: String) -> Bool {
        struct Reply: Decodable { let valid: Bool }
        return RustCore.must {
            try RustCore.call(CoreMessage("login_shell.is_valid", ["path": path])) {
                try $0.decode(Reply.self).valid
            }
        }
    }

    // MARK: - Cache

    private func loadCacheIfNeeded() {
        guard !cacheLoaded else { return }
        cacheLoaded = true
        guard latest == nil, let cacheFile else { return }
        latest = Self.readCache(cacheFile)
    }

    /// The file's PATH, or nil when it is missing, not a regular file, too big, not UTF-8 or not a valid PATH.
    static func readCache(_ file: URL) -> String? {
        guard let attributes = try? FileManager.default.attributesOfItem(atPath: file.path),
              attributes[.type] as? FileAttributeType == .typeRegular,
              let size = attributes[.size] as? Int, size <= maxCacheSize,
              let data = try? Data(contentsOf: file),
              let text = String(validating: data, as: UTF8.self), isValid(text)
        else { return nil }
        return text
    }

    private static func writeCache(_ path: String, to file: URL) {
        try? FileManager.default.createDirectory(
            at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        try? Data(path.utf8).write(to: file, options: .atomic)
    }

    // MARK: - Refresh

    private func startRefresh() -> Task<String, Never> {
        if let refresh { return refresh }
        let resolver = resolver
        let task = Task.detached(priority: .utility) {
            let raw = await resolver()
            return await self.finishRefresh(raw)
        }
        refresh = task
        return task
    }

    /// Keeps and caches the shell's PATH. A failed shell keeps the cached PATH, else falls back to the inherited
    /// PATH, which is not cached.
    private func finishRefresh(_ raw: String?) -> String {
        if let path = raw.map(Self.mergedPath), Self.isValid(path) {
            latest = path
            if let cacheFile { Self.writeCache(path, to: cacheFile) }
            return path
        }
        if let latest { return latest }
        return Self.mergedPath(ProcessInfo.processInfo.environment["PATH"] ?? "/usr/bin:/bin:/usr/sbin:/sbin")
    }

    /// `base` plus Homebrew's folders, without duplicates, empty or relative entries (a relative entry such as `.`
    /// would run a program from the repo git works in).
    static func mergedPath(_ base: String) -> String {
        struct Reply: Decodable { let path: String }
        return RustCore.must {
            try RustCore.call(CoreMessage("login_shell.merged", ["path": base])) { try $0.decode(Reply.self).path }
        }
    }

    // MARK: - Login shell

    /// The PATH printed by `$SHELL -ilc`, or nil when the shell failed or timed out (8 s).
    public static func shellPath() async -> String? {
        struct Reply: Decodable { let path: String? }
        // The environment can hold secrets, so no error of this request leaves here.
        let request = ["env": ProcessInfo.processInfo.environment]
        let reply = try? await RustCore.run(CoreMessage("login_shell.path", request)).decode(Reply.self)
        return reply?.path
    }
}
