// A workspace file (`*.histqws`): a working set of windows, their app tabs, the profiles those tabs use and each
// repo's graph view. Paths are stored twice: `path` relative to the file's folder and `home` in the `~/…` form, so
// the file opens on another Mac or after a move. The app works with absolute paths: `resolved` maps the file to them,
// `init(windows:…)` maps them back, reusing the stored strings of every path the file already had, so an unchanged
// workspace encodes to the same model on every launch and every Mac. Files can come from a download or a cloned
// repo: nothing read here is trusted, and a path only counts when the caller's `isRepository` holds. The Rust core
// (core/histq-core/src/state/workspace.rs) reads the JSON and maps the paths. What it must know of the disk it asks,
// and `ask` answers. The write and the identity key are done here.
import Foundation

public struct WorkspaceFile: Codable, Sendable, Equatable {
    /// The file format; a file of another version is refused.
    public static let currentVersion = 1

    public var version: Int
    public var windows: [Window]
    public var repos: [Repo]
    public var profiles: [Profile]

    public init(version: Int = Self.currentVersion, windows: [Window], repos: [Repo] = [], profiles: [Profile] = []) {
        self.version = version
        self.windows = windows
        self.repos = repos
        self.profiles = profiles
    }

    /// A window: its manual tab groups (nil when none), its app tabs, archived ones last, and its closed groups (nil
    /// when none).
    public struct Window: Codable, Sendable, Equatable {
        public var id: UUID
        public var tabGroups: [TabGroup]?
        public var tabs: [Tab]
        public var closedTabGroups: [ClosedTabGroup]?

        public init(id: UUID, tabGroups: [TabGroup]? = nil, tabs: [Tab], closedTabGroups: [ClosedTabGroup]? = nil) {
            self.id = id
            self.tabGroups = tabGroups
            self.tabs = tabs
            self.closedTabGroups = closedTabGroups
        }
    }

    /// A manual tab group stowed by its Close Group, as `SavedClosedTabGroup`, with its tabs stored as `Tab`.
    public struct ClosedTabGroup: Codable, Sendable, Equatable {
        public var id: UUID
        public var name: String?
        /// 0 is grey, 1–8 a lane color, as `SavedTabGroup.color`.
        public var color: Int
        public var tabs: [Tab]

        public init(id: UUID, name: String? = nil, color: Int, tabs: [Tab]) {
            self.id = id
            self.name = name
            self.color = color
            self.tabs = tabs
        }
    }

    /// A manual tab group. Whether it is collapsed is machine-local (`WorkspaceLayout.Window.collapsedGroups`).
    public struct TabGroup: Codable, Sendable, Equatable {
        public var id: UUID
        public var name: String?
        /// 0 is grey, 1–8 a lane color, as `SavedTabGroup.color`.
        public var color: Int

        public init(id: UUID, name: String? = nil, color: Int) {
            self.id = id
            self.name = name
            self.color = color
        }
    }

    /// An app tab, as `SavedTab` with the repo stored as `path` / `home`; both nil for a Welcome tab.
    public struct Tab: Codable, Sendable, Equatable {
        public var path: String?
        public var home: String?
        public var profile: SavedProfile?
        public var alias: String?
        public var emoji: String?
        /// The uploaded image's file name, set instead of `emoji`; nil for none.
        public var icon: String?
        public var pinned: Bool?
        public var iconColor: Int?
        public var archived: Bool?
        /// The id of its window's manual tab group; nil for none.
        public var group: UUID?

        public init(path: String? = nil, home: String? = nil, profile: SavedProfile? = nil, alias: String? = nil,
                    emoji: String? = nil, icon: String? = nil, pinned: Bool? = nil, iconColor: Int? = nil,
                    archived: Bool? = nil, group: UUID? = nil) {
            self.path = path
            self.home = home
            self.profile = profile
            self.alias = alias
            self.emoji = emoji
            self.icon = icon
            self.pinned = pinned
            self.iconColor = iconColor
            self.archived = archived
            self.group = group
        }
    }

    /// A repo's graph view.
    public struct Repo: Codable, Sendable, Equatable {
        public var path: String?
        public var home: String?
        public var view: RepoViewState?

        public init(path: String? = nil, home: String? = nil, view: RepoViewState? = nil) {
            self.path = path
            self.home = home
            self.view = view
        }
    }

    /// A window with absolute paths, as the app holds it: what `resolved` returns and `init(windows:…)` takes.
    public struct LiveWindow: Sendable, Equatable {
        public var id: UUID
        public var tabGroups: [TabGroup]?
        /// The tabs with absolute repo paths (`tabGroup` is the tab's `group`).
        public var tabs: [SavedTab]
        /// The closed groups, their tabs with absolute repo paths.
        public var closedTabGroups: [SavedClosedTabGroup]?

        public init(id: UUID, tabGroups: [TabGroup]? = nil, tabs: [SavedTab],
                    closedTabGroups: [SavedClosedTabGroup]? = nil) {
            self.id = id
            self.tabGroups = tabGroups
            self.tabs = tabs
            self.closedTabGroups = closedTabGroups
        }
    }

    /// The `path` / `home` strings a tab or repo was stored with.
    public struct Original: Sendable, Equatable {
        public var path: String?
        public var home: String?

        public init(path: String?, home: String?) {
            self.path = path
            self.home = home
        }
    }

    public enum FileError: Error, Equatable {
        /// The file is not a workspace this build can decode.
        case undecodable
        /// The file has another `version`.
        case unsupportedVersion(Int)
        /// A workspace is never written with no window, or with a window that has no tab.
        case empty
    }

    // MARK: - Identity

    /// The one key of a workspace file: `realpath(3)` of the file when it exists, else `realpath(3)` of its folder plus
    /// its name, so a symlink, `/tmp` and `/private/tmp`, and the file before and after it is created share one key.
    public static func identityKey(for url: URL) -> String {
        let path = standardized(url.path(percentEncoded: false))
        if let real = realPath(path) { return real }
        let folder = (path as NSString).deletingLastPathComponent
        let name = (path as NSString).lastPathComponent
        return ((realPath(folder) ?? folder) as NSString).appendingPathComponent(name)
    }

    private static func realPath(_ path: String) -> String? {
        guard let resolved = realpath(path, nil) else { return nil }
        defer { free(resolved) }
        return String(cString: resolved)
    }

    // MARK: - Reading

    /// A decoded file and whether this build keeps everything in it.
    public struct Read: Sendable, Equatable {
        public var file: WorkspaceFile
        /// False when re-encoding drops a key the file has (a later build's field): the workspace opens read-only.
        public var isLossless: Bool

        public init(file: WorkspaceFile, isLossless: Bool) {
            self.file = file
            self.isLossless = isLossless
        }
    }

    /// Reads the file at `url`. Throws `FileError.unsupportedVersion` for another version and `.undecodable` for
    /// anything else that is not a workspace. Duplicate ids in the file are gone: the first profile of an id stays, a
    /// window whose id an earlier window has gets another one, and in a window the first tab group and the first closed
    /// group of an id stay.
    public static func read(_ url: URL) throws -> Read {
        let data = try Data(contentsOf: url)
        struct Reply: Decodable {
            let file: WorkspaceFile
            let lossless: Bool
        }
        do {
            let reply: Reply = try data.withUnsafeBytes { data in
                try RustCore.call(Data(#"{"workspace.read":{}}"#.utf8), data) { try $0.decode() }
            }
            return Read(file: reply.file, isLossless: reply.lossless)
        } catch {
            throw FileError(error)
        }
    }

    // MARK: - Resolving

    /// The file in absolute paths. Every key is standardized (`standardized(_:)`).
    public struct Resolved: Sendable, Equatable {
        /// The windows in file order.
        public var windows: [LiveWindow]
        /// The views of the repos that resolved, by absolute path; a repo stored without a view reads as `.empty`.
        public var views: [String: RepoViewState]
        /// The absolute paths of the tabs that did not resolve ("Repo not found").
        public var missing: Set<String>
        /// The `repos[]` entries that did not resolve, by absolute path, written back verbatim.
        public var carried: [String: Repo]
        /// The stored strings of every tab and repo by the absolute path it resolved to, or its missing key.
        public var originals: [String: Original]
        /// The absolute path of each `repos[]` entry, in file order.
        public var repoOrder: [String]
        /// The profile ids in file order.
        public var profileOrder: [UUID]

        public init(windows: [LiveWindow], views: [String: RepoViewState], missing: Set<String>,
                    carried: [String: Repo], originals: [String: Original], repoOrder: [String],
                    profileOrder: [UUID]) {
            self.windows = windows
            self.views = views
            self.missing = missing
            self.carried = carried
            self.originals = originals
            self.repoOrder = repoOrder
            self.profileOrder = profileOrder
        }
    }

    /// Maps the file saved at `fileURL` to absolute paths: `path` first (relative to the file's folder), then `home`
    /// (`~` meaning `homeURL`); a candidate counts only when `isRepository` holds. A tab or repo where neither holds is
    /// missing, keyed by its expanded `home` when it has one, else by its `path` against the file's folder.
    public func resolved(fileURL: URL, homeURL: URL, isRepository: (String) -> Bool) -> Resolved {
        struct Found: Decodable {
            let windows: [CodedWindow]
            let views: [String: RepoViewState]
            let missing: Set<String>
            let carried: [String: Repo]
            let originals: [String: CodedOriginal]
            let repo_order: [String]
            let profile_order: [UUID]
        }
        let found: Found = Self.ask("resolve", ["file": self], fileURL: fileURL, homeURL: homeURL,
                                    isRepository: isRepository)
        return Resolved(windows: found.windows.map(\.live), views: found.views, missing: found.missing,
                        carried: found.carried, originals: found.originals.mapValues(\.original),
                        repoOrder: found.repo_order, profileOrder: found.profile_order)
    }

    // MARK: - Building

    /// Builds the file saved at `fileURL` from absolute paths. A path in `originals` keeps its stored strings; any
    /// other gets fresh ones: `path` relative to the file's folder, `home` as `~/…` under `homeURL`, else absolute.
    /// `repos` holds one entry per key of `views` and `carried` (a live view wins), in `repoOrder`, new ones appended
    /// sorted by `path` (by Unicode scalars); `profiles` follow `profileOrder`, new ones appended sorted by id.
    public init(windows: [LiveWindow], views: [String: RepoViewState], profiles: [Profile],
                carried: [String: Repo], originals: [String: Original], repoOrder: [String], profileOrder: [UUID],
                fileURL: URL, homeURL: URL) {
        struct Live: Encodable {
            let windows: [CodedWindow]
            let views: [String: RepoViewState]
            let profiles: [Profile]
            let carried: [String: Repo]
            let originals: [String: CodedOriginal]
            let repo_order: [String]
            let profile_order: [UUID]
        }
        let live = Live(windows: windows.map(CodedWindow.init), views: views, profiles: profiles, carried: carried,
                        originals: originals.mapValues(CodedOriginal.init), repo_order: repoOrder,
                        profile_order: profileOrder)
        self = Self.ask("build", ["live": live], fileURL: fileURL, homeURL: homeURL)
    }

    /// The stored strings for a workspace saved again at `fileURL` (Save As): the entries of resolved paths are dropped
    /// (they get fresh strings), and each missing tab and carried repo keeps its `home` and gets a `path` from its
    /// absolute path relative to the new folder. Only the keys in `missing` stay in `originals`.
    public static func rebased(originals: [String: Original], missing: Set<String>, carried: [String: Repo],
                               fileURL: URL, homeURL: URL) -> (originals: [String: Original], carried: [String: Repo]) {
        struct Fields: Encodable {
            let originals: [String: CodedOriginal]
            let missing: Set<String>
            let carried: [String: Repo]
        }
        struct Rebased: Decodable {
            let originals: [String: CodedOriginal]
            let carried: [String: Repo]
        }
        let fields = Fields(originals: originals.mapValues(CodedOriginal.init), missing: missing, carried: carried)
        let rebased: Rebased = ask("rebase", fields, fileURL: fileURL, homeURL: homeURL)
        return (rebased.originals.mapValues(\.original), rebased.carried)
    }

    // MARK: - Writing

    /// Writes the file to `url`, or to its target when `url` is a symlink, atomically (a temp file in the same folder,
    /// then `rename(2)`) with mode 600. Throws `FileError.empty` for no window or a window with no tab.
    public func write(to url: URL) throws {
        guard !windows.isEmpty, windows.allSatisfy({ !$0.tabs.isEmpty }) else { throw FileError.empty }
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]
        let data = try encoder.encode(self)
        let file = URL(fileURLWithPath: Self.identityKey(for: url), isDirectory: false)
        let temp = file.deletingLastPathComponent()
            .appending(path: ".\(file.lastPathComponent).\(UUID().uuidString).tmp")
        let fd = open(temp.path, O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, 0o600)
        guard fd >= 0 else { throw CocoaError(.fileWriteUnknown, userInfo: [NSFilePathErrorKey: temp.path]) }
        do {
            let handle = FileHandle(fileDescriptor: fd, closeOnDealloc: true)
            try handle.write(contentsOf: data)
            try handle.synchronize()
            try handle.close()
            guard rename(temp.path, file.path) == 0 else {
                throw CocoaError(.fileWriteUnknown, userInfo: [NSFilePathErrorKey: file.path])
            }
        } catch {
            unlink(temp.path)
            throw error
        }
    }

    // MARK: - Paths

    /// The one form of every absolute key: no `.` or `..`, no trailing slash.
    public static func standardized(_ path: String) -> String {
        URL(fileURLWithPath: path, isDirectory: true).standardizedFileURL.path
    }
}

// MARK: - The calls "workspace.*" of histq_core.h

extension WorkspaceFile {
    /// A `LiveWindow` as the calls write it.
    private struct CodedWindow: Codable {
        let id: UUID
        let tabGroups: [TabGroup]?
        let tabs: [SavedTab]
        let closedTabGroups: [SavedClosedTabGroup]?

        init(_ window: LiveWindow) {
            (id, tabGroups, tabs) = (window.id, window.tabGroups, window.tabs)
            closedTabGroups = window.closedTabGroups
        }

        var live: LiveWindow {
            LiveWindow(id: id, tabGroups: tabGroups, tabs: tabs, closedTabGroups: closedTabGroups)
        }
    }

    /// An `Original` as the calls write it.
    private struct CodedOriginal: Codable {
        let path: String?
        let home: String?

        init(_ original: Original) {
            (path, home) = (original.path, original.home)
        }

        var original: Original { Original(path: path, home: home) }
    }

    private struct Place: Encodable {
        let file: String
        let home: String
        let rules = "macos"
    }

    private struct Answers: Encodable {
        var is_repository: [String: Bool] = [:]
        var real_path: [String: String?] = [:]
        var link_target: [String: String?] = [:]
        var is_last = false
    }

    /// `fields`, "place" and "answers" in one object.
    private struct Request<Fields: Encodable>: Encodable {
        private enum CodingKeys: CodingKey { case place, answers }

        let fields: Fields
        let place: Place
        let answers: Answers

        func encode(to encoder: any Encoder) throws {
            try fields.encode(to: encoder)
            var container = encoder.container(keyedBy: CodingKeys.self)
            try container.encode(place, forKey: .place)
            try container.encode(answers, forKey: .answers)
        }
    }

    private struct Reply<Done: Decodable>: Decodable {
        struct Needs: Decodable {
            let is_repository: [String]
            let real_path: [String]
            let link_target: [String]
        }

        let done: Done?
        let needs: Needs?
    }

    /// The core needs a round for each link the file is behind, 16 at most, and up to three for the paths.
    private static let maxRounds = 24

    /// Sends a call again with every answer so far until it is done. In the last round the core asks nothing more, so
    /// a result always comes.
    private static func ask<Done: Decodable>(
        _ call: String, _ fields: some Encodable, fileURL: URL, homeURL: URL,
        isRepository: (String) -> Bool = { _ in false }
    ) -> Done {
        let place = Place(file: fileURL.path(percentEncoded: false), home: homeURL.path(percentEncoded: false))
        var answers = Answers()
        // The core always asks for this one. Known up front, it saves the first round, which would send all `fields`.
        answers.link_target.updateValue(linkTarget(place.file), forKey: place.file)
        for round in 1...maxRounds {
            answers.is_last = round == maxRounds
            let reply: Reply<Done> = RustCore.must {
                let request = Request(fields: fields, place: place, answers: answers)
                return try RustCore.call(CoreMessage("workspace." + call, request)) { try $0.decode() }
            }
            if let done = reply.done { return done }
            for path in reply.needs?.is_repository ?? [] { answers.is_repository[path] = isRepository(path) }
            // `updateValue` also stores a nil, which is an answer.
            for path in reply.needs?.real_path ?? [] { answers.real_path.updateValue(realPath(path), forKey: path) }
            for path in reply.needs?.link_target ?? [] {
                answers.link_target.updateValue(linkTarget(path), forKey: path)
            }
        }
        fatalError("the Rust core gave no result in the last round of workspace.\(call)")
    }

    private static func linkTarget(_ path: String) -> String? {
        try? FileManager.default.destinationOfSymbolicLink(atPath: path)
    }
}

extension WorkspaceFile.FileError {
    /// The error of "workspace.read", or of the decoder that read its reply.
    fileprivate init(_ error: any Error) {
        struct Failure: Decodable {
            struct Fields: Decodable { let version: Int }

            let fields: Fields
        }
        if let failure = error as? CoreFailure, failure.kind == "unsupported_version",
           let failure = try? JSONDecoder().decode(Failure.self, from: failure.json) {
            self = .unsupportedVersion(failure.fields.version)
        } else {
            self = .undecodable
        }
    }
}

/// The machine-local layout of an open or recently closed workspace, kept in `session.json`: window frames, native
/// tab groups, selection and collapsed manual groups, so arranging windows never rewrites the shared file.
public struct WorkspaceLayout: Codable, Equatable, Sendable {
    /// The workspace file's identity key (`WorkspaceFile.identityKey(for:)`).
    public var path: String
    /// The workspace was open when the app quit, so the next launch reopens it.
    public var open: Bool
    public var windows: [Window]

    public init(path: String, open: Bool, windows: [Window]) {
        self.path = path
        self.open = open
        self.windows = windows
    }

    /// A workspace window by its id in the file.
    public struct Window: Codable, Equatable, Sendable {
        public var id: UUID
        /// Screen points, origin at the bottom left, as `SavedWindow`.
        public var x: Double
        public var y: Double
        public var width: Double
        public var height: Double
        /// The native tab group, numbered with the Untitled windows' groups.
        public var group: Int
        public var tabIndex: Int
        public var isSelectedInGroup: Bool
        /// The selected tab's absolute repo path; nil for a Welcome tab or none.
        public var selectedPath: String?
        /// The ids of the window's collapsed manual tab groups; nil when none.
        public var collapsedGroups: [UUID]?

        public init(id: UUID, x: Double, y: Double, width: Double, height: Double, group: Int, tabIndex: Int,
                    isSelectedInGroup: Bool, selectedPath: String? = nil, collapsedGroups: [UUID]? = nil) {
            self.id = id
            self.x = x
            self.y = y
            self.width = width
            self.height = height
            self.group = group
            self.tabIndex = tabIndex
            self.isSelectedInGroup = isSelectedInGroup
            self.selectedPath = selectedPath
            self.collapsedGroups = collapsedGroups
        }
    }
}
