// The complete environment of every git child process (GitRunner inherits nothing), the gate that decides which command
// may carry an account's token, and the shell environment of the terminal. All rules are in the Rust core
// (core/histq-core/src/git_env, described there and at THE GIT ENVIRONMENT of histq_core.h). This file sends it what
// the Mac's rules are (`Platform`) and puts the tokens in: a request holds them, but no reply does, only the names of
// the variables that need one (`build`). So no request goes into a log, an error or a crash report.
//
// In short: a profile is command-scope config and `GIT_SSH_COMMAND`, `.git/config` is never edited, and git never
// prompts. A read runs nothing that a downloaded repo's config, attributes or hooks name, and has no transport. A write
// is a user action and behaves as the git CLI. A fetch nobody clicked runs no hook, no proxy command and only the
// user's own credential helpers. A token reaches git only for a command whose every URL, after the user's rewrites, is
// https on the host of an account, in a repo that cannot send it elsewhere, and no program the repo configures runs
// with it. The core never reads the Keychain: the caller passes the credentials in.
import Foundation

public enum GitInvocation {
    public enum Access: Sendable, Equatable {
        /// A user action: the repo's hooks, filters and helpers run as with the git CLI.
        case write
        /// A user action that talks to a remote and passed the token gate (`networkToken(for:...)`): `.write`
        /// plus the hardened block of `kind` and the profile's token helper.
        case network(NetworkKind)
        /// An automatic read in a folder whose config names `filterDrivers` and `diffDrivers` (see
        /// `drivers(runner:cwd:env:)`).
        case read(filterDrivers: [String], diffDrivers: [String] = [])
        /// A fetch nobody clicked, with what `credentialHelpers(runner:cwd:env:)` gave: the user's own helpers, and
        /// the entries that turn off each hook in the config.
        case backgroundFetch(credentialHelpers: [ConfigEntry])
    }

    /// What a token-carrying command runs as.
    public enum NetworkKind: Sendable, Equatable {
        /// A fetch or a clone: no hook runs.
        case fetch
        /// A push: `core.hooksPath` is `hooksPath`, a folder whose only hook runs the repo's own pre-push hook
        /// without the token (`prePushHooksFolder(runner:cwd:env:)`), so the
        /// reference-transaction hook git runs as it updates `refs/remotes/...` stays off.
        case push(hooksPath: String)
    }

    /// One config entry as git lists it: `credential.https://github.com.helper` and its value.
    public struct ConfigEntry: Sendable, Equatable {
        public var key: String
        public var value: String

        public init(key: String, value: String) {
            self.key = key
            self.value = value
        }
    }

    /// The base every invocation starts from: `path` as PATH, HOME, and the few inherited variables ssh and gpg
    /// need to reach their agents. Reads use the default, the fixed `GitExecutable.fixedPath`, so they never wait
    /// for the login shell; writes and network commands pass `LoginShellPath.value()` (a GUI app only gets
    /// launchd's PATH, which misses git-lfs, gpg and the tools hooks call).
    public static func baseEnvironment(
        path: String = GitExecutable.fixedPath, home: String = NSHomeDirectory(),
        inherited: [String: String] = ProcessInfo.processInfo.environment
    ) -> [String: String] {
        struct Request: Encodable {
            let inherited: [String: String]
            let base_rules = "mac"
            let path: String
            let home: String
            let user_folder: String
            let platform = Platform()
        }
        struct Reply: Decodable { let env: [String: String] }
        let request = Request(inherited: inherited, path: path, home: home, user_folder: home)
        return call("git_env.base", request, Reply.self).env
    }

    /// `base` plus the profile and, for reads, background fetches and token-carrying commands, their safety block.
    /// Config entries are appended after any `GIT_CONFIG_*` entries already in `base`; within command scope the last
    /// one wins.
    ///
    /// `credentials` are the tokens git may use. Only `.network` and `.backgroundFetch` use them, and of those only the
    /// ones that are nothing more than a host, a name and a token; every other access drops them. They do not check the
    /// URLs: pass only the set the gate matched (`networkToken(for:...)`, `.attach`), as `GitOperations`
    /// (`backgroundFetchAll` too) and `cloneEnvironment` do.
    public static func environment(
        profile: Profile?, base: [String: String], access: Access = .write, credentials: [GitCredential] = []
    ) -> [String: String] {
        build(profile: profile, base: base, access: SentAccess(access: access), credentials: credentials)
    }

    private static func build(
        profile: Profile?, base: [String: String], access: SentAccess, credentials: [GitCredential]
    ) -> [String: String] {
        struct Request: Encodable {
            let profile: OrNull<Profile>
            let base: [String: String]
            let access: SentAccess
            let credentials: [SentCredential]
            let platform = Platform()
        }
        struct Reply: Decodable {
            struct Secret: Decodable {
                enum Form: String, Decodable { case token, username, bearer }
                let name: String
                let credential: Int
                let form: Form
            }
            let env: [String: String]
            let secrets: [Secret]
        }
        let request = Request(
            profile: sent(profile), base: base, access: access, credentials: credentials.map(SentCredential.init))
        let reply = call("git_env.build", request, Reply.self)
        var env = reply.env
        for secret in reply.secrets {
            // Stops the app when there is no such credential.
            let credential = credentials[secret.credential]
            env[secret.name] = switch secret.form {
            case .token: credential.token
            case .username: credential.gitUsername
            case .bearer: "Authorization: Bearer \(credential.token)"
            }
        }
        return env
    }

    /// The variables a terminal opened for `profile` adds to the user's own environment: identity and signing as
    /// command-scope config (`GIT_CONFIG_COUNT` from 0: they replace an inherited list) and, for a key file, the
    /// ssh command. Never a token or a credential helper. Unlike `environment(profile:base:access:credentials:)` it
    /// keeps ssh and git interactive (no `BatchMode`, no `GIT_TERMINAL_PROMPT=0`), since the user can answer a prompt
    /// there; with the SSH agent it sets no ssh command, so the user's own `core.sshCommand` and ssh config apply.
    public static func terminalEnvironment(profile: Profile?) -> [String: String] {
        terminal(base: [:], profile: profile).added
    }

    /// The whole environment of a terminal's shell: `base` (Histq's own, the user's launchd environment) without what
    /// belongs to Histq or to a git command it runs, then the terminal's type, a UTF-8 `LANG` when there is none, and
    /// `terminalEnvironment(profile:)`. No variable of Histq, credential helper or askpass program ever reaches it.
    public static func terminalProcessEnvironment(base: [String: String], profile: Profile?) -> [String: String] {
        terminal(base: base, profile: profile).env
    }

    private struct Terminal: Decodable {
        let added: [String: String]
        let env: [String: String]
    }

    private static func terminal(base: [String: String], profile: Profile?) -> Terminal {
        struct Request: Encodable {
            let profile: OrNull<Profile>
            let base: [String: String]
            let base_rules = "mac"
            let language: String
            let platform = Platform()
        }
        let request = Request(profile: sent(profile), base: base, language: defaultLanguage())
        return call("git_env.terminal", request, Terminal.self)
    }

    /// The system locale as a UTF-8 `LANG` (`en_US.UTF-8`), as Terminal.app sets it; en_US when the system has no
    /// such locale (a region without its own, `en_VN`).
    private static func defaultLanguage() -> String {
        let identifier = Locale.current.identifier.split(separator: "@").first.map(String.init) ?? ""
        let candidate = "\(identifier).UTF-8"
        return !identifier.isEmpty && FileManager.default.fileExists(atPath: "/usr/share/locale/\(candidate)")
            ? candidate : "en_US.UTF-8"
    }

    /// The environment of a clone of `url`: `.network(.fetch)` with the token of the URL's host when the gate lets
    /// the URL have it (`NetworkTarget.clone`), else the plain write environment, so the user's own helpers answer.
    public static func cloneEnvironment(
        url: String, profile: Profile?, base: [String: String], credentials: [GitCredential], runner: GitRunner
    ) async -> [String: String] {
        let decision = await networkToken(
            for: .clone(url: url), credentials: credentials, base: base, runner: runner, cwd: URL(filePath: "/"))
        guard case .attach(let matched) = decision else {
            return build(profile: profile, base: base, access: SentAccess(access: nil), credentials: [])
        }
        return environment(profile: profile, base: base, access: .network(.fetch), credentials: matched)
    }

    /// What a background fetch adds to the config. First the `credential.helper` and `credential.<url>.helper` entries
    /// (empty resets included, in git's order) of every scope git reads in `cwd` but the repo's own (`local`,
    /// `worktree`): system, global, command and `unknown`, which is where Apple's git keeps Xcode's `osxkeychain`. Then
    /// `hook.<name>.enabled` as false for each hook in the config of any scope: git 2.54 and later run those whatever
    /// `core.hooksPath` says. A value that is not valid UTF-8 and any git failure but "no match" throw, so a fetch
    /// never runs with a partial list.
    ///
    /// Throws `BackgroundFetchError.repoSetsNetworkConfig` when the repo's own scopes set any `http.*` key
    /// (`http.<url>.*` too) or a `remote.<name>.proxy`: a repo's proxy, `sslVerify=false`, `sslCAInfo` or `extraHeader`
    /// could make a fetch nobody clicked hand the user's stored credentials to a third party. A fetch the user clicks
    /// still runs with them. Remote groups do not block it: `GitOperations.backgroundFetchAll` leaves out only the
    /// remotes named like a group (`remoteGroups(runner:cwd:env:)`).
    public static func credentialHelpers(runner: GitRunner, cwd: URL, env: [String: String]) async throws
        -> [ConfigEntry]
    {
        struct Reply: Decodable { let credential_helpers: [[String]] }
        let reply = try await run("git_env.credential_helpers", runner: runner, cwd: cwd, env: env, Reply.self)
        return reply.credential_helpers.map { ConfigEntry(key: $0[0], value: $0[1]) }
    }

    public enum BackgroundFetchError: Error, Equatable, Sendable {
        /// The repo's own config sets these `http.*` or `remote.<name>.proxy` keys, so it is not fetched unless
        /// the user asks.
        case repoSetsNetworkConfig(keys: [String])
    }

    // MARK: - Token gate

    /// What a network command contacts, for `networkToken(for:credentials:base:runner:cwd:)`. It encodes as the TARGET
    /// of histq_core.h.
    public enum NetworkTarget: Sendable, Equatable, Encodable {
        /// A fetch from these remotes (by name): every fetch URL of each.
        case fetch(remotes: [String])
        /// A push to this remote (by name): every push URL (`pushurl`, else `url`).
        case push(remote: String)
        /// A clone of this URL: there is no repository yet.
        case clone(url: String)
        /// A fetch (or clone) of the submodule at this path (relative to the top of the repo's worktree, as in
        /// `.gitmodules`), one level only: the URL the repo's config gives it and, once it has a git folder, every
        /// fetch URL of that repo.
        case submodule(path: String)
    }

    /// Whether a network command gets credentials, which, and why not.
    public enum TokenDecision: Sendable, Equatable {
        /// Every URL is `https://<host>/…` for the host of one of these credentials (the usable ones whose host a URL
        /// reaches, no other; hosts as `HostingHTTP.validatedHost` gives them; an `<org>.visualstudio.com` URL gets
        /// the Azure DevOps credential with that host) and the repo sets no network key of its own.
        case attach([GitCredential])
        /// No credential is usable.
        case noToken
        /// The repo's own config sets these keys (`credential.*`, `http.*`, `hook.*`, `remote.<name>.proxy`,
        /// `url.<base>.insteadof`, `url.<base>.pushinsteadof`), any of which could send the token elsewhere or run a
        /// command that sees it.
        case repoNetworkConfig(keys: [String])
        /// A fetch of the remote `name`, which a remote group of the same name (`remotes.<name>`, in any config scope)
        /// shadows: `git fetch <name>` would fetch the group's members, URLs the gate did not check.
        case remoteGroup(name: String)
        /// A URL the command contacts is not `https://<host>/…` for any credential's host (or there is none).
        case otherURL
        /// Git could not list the config or the URLs: no token, as for any doubt.
        case lookupFailed
        /// The repo has submodules and these recursion keys are on (`submodule.recurse`,
        /// `fetch.recursesubmodules`, `push.recursesubmodules`): a token-carrying command never recurses, so it runs
        /// without the token, recursing as the user set.
        case submoduleRecursion(keys: [String])
    }

    /// The gate of the credentials: any doubt is no token. `.attach` only when a credential is usable, the repo in
    /// `cwd` sets no network key of its own nor, with submodules, a recursion key that is on (not for a clone, nor for
    /// a submodule fetch, whose caller never recurses), no remote a fetch names is also the name of a remote group in
    /// any config scope, and every URL `target` contacts, as typed and after the rewrites git applies, passes
    /// `isTokenURL(_:host:allowsUsername:)` for the host of one credential (a bare username for a Bitbucket or Azure
    /// DevOps account), or is an Azure account's legacy `https://<org>.visualstudio.com/…`. All or nothing: one URL on
    /// no credential's host and the command gets none. `.attach` carries the credentials of the hosts the URLs reach
    /// alone. The git runs read config only, under a read environment (no transport at all), so the gate never touches
    /// the network. A cancelled task gets `.lookupFailed`.
    public static func networkToken(
        for target: NetworkTarget, credentials: [GitCredential], base: [String: String], runner: GitRunner, cwd: URL
    ) async -> TokenDecision {
        struct Request: Encodable {
            let target: NetworkTarget
            let credentials: [SentCredential]
            let platform = Platform()
        }
        // One of them.
        struct Reply: Decodable {
            struct Attached: Decodable {
                let credential: Int
                let host: String
            }
            struct Keys: Decodable { let keys: [String] }
            struct Name: Decodable { let name: String }
            struct Empty: Decodable {}
            let attach: [Attached]?
            let no_token: Empty?
            let repo_network_config: Keys?
            let remote_group: Name?
            let other_url: Empty?
            let submodule_recursion: Keys?
        }
        guard !credentials.isEmpty else { return .noToken }
        let request = Request(target: target, credentials: credentials.map(SentCredential.init))
        guard let reply = try? await run(
            "git_env.network_token", request, runner: runner, cwd: cwd, env: base, Reply.self)
        else { return .lookupFailed }
        if let attached = reply.attach {
            return .attach(attached.map {
                var credential = credentials[$0.credential]
                credential.host = $0.host
                return credential
            })
        }
        if let config = reply.repo_network_config { return .repoNetworkConfig(keys: config.keys) }
        if let group = reply.remote_group { return .remoteGroup(name: group.name) }
        if let recursion = reply.submodule_recursion { return .submoduleRecursion(keys: recursion.keys) }
        if reply.no_token != nil { return .noToken }
        return reply.other_url != nil ? .otherURL : .lookupFailed
    }

    /// Whether git may send the token for `host` (as `HostingHTTP.validatedHost` gives it) to `url`: exactly
    /// `https://<host>/…`, with the scheme in lowercase, the same port as `host` (none when it has none) and only
    /// printable ASCII. The authority is everything up to the first `/` and must equal `host` once validated, so
    /// `?`, `#`, `%`, `\` and a trailing dot all fail. No userinfo, except with `allowsUsername` a bare username
    /// (`https://me@<host>/…`, as Bitbucket's clone links have): letters, digits, `.`, `_` and `-` only, so no
    /// password, no second `@` and nothing percent-encoded. The token helper still answers its own username.
    public static func isTokenURL(_ url: String, host: String, allowsUsername: Bool = false) -> Bool {
        struct Request: Encodable {
            let url: String
            let host: String
            let allows_username: Bool
        }
        let request = Request(url: url, host: host, allows_username: allowsUsername)
        return call("git_env.is_token_url", request, Valid.self).valid
    }

    /// The names of the remote groups git reads in `cwd`, from every config scope (system, global, the repo's, the
    /// files they include, command): `<name>` of each `remotes.<name>` key, valueless ones too, as git canonicalizes it
    /// (the variable part lowercase). `git fetch <name>` compares the same key with the name it is given, so a remote
    /// whose name is in this set is fetched as the group (two members or more) instead of as the remote.
    static func remoteGroups(runner: GitRunner, cwd: URL, env: [String: String]) async throws -> Set<String> {
        struct Reply: Decodable { let groups: Set<String> }
        return try await run("git_env.remote_groups", runner: runner, cwd: cwd, env: env, Reply.self).groups
    }

    /// The remotes of the repo in `cwd` (`git remote`), as `git fetch --all` goes through them.
    public static func remoteNames(runner: GitRunner, cwd: URL, env: [String: String]) async throws -> [String] {
        struct Reply: Decodable { let remotes: [String] }
        return try await run("git_env.remotes", runner: runner, cwd: cwd, env: env, Reply.self).remotes
    }

    // MARK: - Pre-push hook

    /// A new folder for `core.hooksPath` during a token-carrying push. Its only hook, `pre-push`, stands for the
    /// repo's own pre-push hook (found where git finds it with `env`, the write environment: the repo's
    /// `core.hooksPath` or `.git/hooks`), so no other hook runs: the reference-transaction hook that a push runs as
    /// it updates `refs/remotes/...` stays off. The caller removes the folder after the push.
    ///
    /// The repo's hook never sees a token: it runs with the same arguments and input, and with `env` again, as in a
    /// push without the tokens. Only git-lfs's generated stub (`isLFSPrePushStub(_:)`, in a repo whose own config names
    /// no program git-lfs would run) gets them, for git-lfs's upload: the wrapper then runs the stub's two commands
    /// itself. `credentials` is the set the push runs with.
    public static func prePushHooksFolder(
        runner: GitRunner, cwd: URL, env: [String: String], credentials: [GitCredential]
    ) async throws -> URL {
        struct Request: Encodable {
            let credentials: Int
            let platform = Platform()
            let folder: String
        }
        struct Reply: Decodable { let script: String }
        let folder = FileManager.default.temporaryDirectory
            .appending(path: "HistqHooks-\(UUID().uuidString)", directoryHint: .isDirectory)
        do {
            let request = Request(credentials: credentials.count, folder: folder.path)
            _ = try await run("git_env.pre_push", request, runner: runner, cwd: cwd, env: env, Reply.self)
        } catch {
            // The core may have made it just before a cancel.
            try? FileManager.default.removeItem(at: folder)
            throw error
        }
        return folder
    }

    /// Whether `contents` is the pre-push hook `git lfs install` writes, once lines are trimmed of spaces and tabs
    /// and blank and `#` lines (the shebang too) dropped. What is left must be exactly `git lfs pre-push "$@"`,
    /// after (git-lfs 1.x and later) at most one line that only looks for git-lfs and prints a text in which the shell
    /// expands nothing.
    public static func isLFSPrePushStub(_ contents: String) -> Bool {
        call("git_env.is_lfs_stub", [String: String](), bytes: Data(contents.utf8), Valid.self).valid
    }

    // MARK: - Reads

    /// The read environment for a read run in `cwd`: lists the filter and diff drivers configured there first (one
    /// listing), or takes them from `cache` while none of the files that listing read has changed (see
    /// `ReadEnvironmentCache`).
    public static func readEnvironment(
        profile: Profile?, base: [String: String], runner: GitRunner, cwd: URL, cache: ReadEnvironmentCache? = nil
    ) async throws -> [String: String] {
        let listingEnv = environment(profile: profile, base: base, access: .read(filterDrivers: []))
        let listed = if let cache {
            try await cache.drivers(runner: runner, cwd: cwd, env: listingEnv)
        } else {
            try await drivers(runner: runner, cwd: cwd, env: listingEnv)
        }
        return environment(
            profile: profile, base: base, access: .read(filterDrivers: listed.filters, diffDrivers: listed.diffs))
    }

    /// The filter driver names (`filter.<name>.*`) and diff driver names (`diff.<name>.*`) of every config
    /// scope git reads in `cwd`, including includes and the worktree's `config.worktree`, from one listing.
    /// `git config` itself runs nothing. Any git failure but "no match" (exit 1) throws, so a read never runs
    /// without its overrides.
    public static func drivers(runner: GitRunner, cwd: URL, env: [String: String]) async throws
        -> (filters: [String], diffs: [String])
    {
        let reply = try await run("git_env.read", runner: runner, cwd: cwd, env: env, DriversReply.self)
        return (reply.filter_drivers, reply.diff_drivers)
    }

    /// `drivers(runner:cwd:env:)`, but no git runs while nothing changed since `cache` got them.
    static func drivers(cache: CoreHandle, runner: GitRunner, cwd: URL, env: [String: String]) async throws
        -> (filters: [String], diffs: [String])
    {
        let reply = try await run(
            "read_env.drivers", ["cache": cache.id], runner: runner, cwd: cwd, env: env, DriversReply.self)
        return (reply.filter_drivers, reply.diff_drivers)
    }

    private struct DriversReply: Decodable {
        let filter_drivers: [String]
        let diff_drivers: [String]
    }

    public enum ReadSafetyError: Error, Equatable, Sendable {
        /// The config names a filter driver whose name is not valid UTF-8, so it cannot be disabled.
        case filterDriverNotUTF8
        /// The config names a diff driver whose name is not valid UTF-8, so it cannot be disabled.
        case diffDriverNotUTF8
        /// The user's config has a credential helper entry that is not valid UTF-8, so it cannot be passed on.
        case credentialHelperNotUTF8
        /// `git config` printed something that is not whole records, or the name of a hook that is not valid UTF-8, so
        /// its listing cannot be trusted.
        case configListingMalformed
    }

    /// POSIX single quoting: `'` becomes `'\''`. By Unicode scalars: as Characters, a `'` with a combining mark is none,
    /// but it ends the quotes for the shell, which would then run the rest.
    static func shellQuoted(_ text: String) -> String {
        let parts = text.unicodeScalars.split(separator: "'", omittingEmptySubsequences: false)
        return "'" + parts.map { String($0) }.joined(separator: "'\\''") + "'"
    }

    // MARK: - The core

    /// The PLATFORM of histq_core.h: the rules of the Mac.
    private struct Platform: Encodable {
        let hooks_off = "/dev/null"
        let ssh_program = "ssh"
        let ask_pass = "/usr/bin/false"
        let unc_rules = "posix"
        let path_rules = "posix"
        let ignore_env_case = false
        /// A clone without a token gets whatever git allows.
        let clone_protocols = OrNull<String>(value: nil)
        let root_folder = "/"
        let git_folder = OrNull<String>(value: nil)
    }

    /// The core wants every key, also those whose value is null.
    private struct OrNull<Value: Encodable>: Encodable {
        let value: Value?

        func encode(to encoder: any Encoder) throws {
            var container = encoder.singleValueContainer()
            if let value { try container.encode(value) } else { try container.encodeNil() }
        }
    }

    /// What an environment needs of `profile`: not its accounts, which say nothing here.
    private static func sent(_ profile: Profile?) -> OrNull<Profile> {
        OrNull(value: profile.map {
            Profile(
                id: $0.id, name: $0.name, color: $0.color, identity: $0.identity, signing: $0.signing,
                signByDefault: $0.signByDefault, ssh: $0.ssh)
        })
    }

    /// The ACCESS of histq_core.h; nil for a clone without a token.
    private struct SentAccess: Encodable {
        let access: Access?

        func encode(to encoder: any Encoder) throws {
            var container = encoder.singleValueContainer()
            switch access {
            case nil: try container.encode("clone")
            case .write: try container.encode("write")
            case .read(let filterDrivers, let diffDrivers):
                try container.encode(["read": ["filter_drivers": filterDrivers, "diff_drivers": diffDrivers]])
            case .network(.fetch): try container.encode(["network": "fetch"])
            case .network(.push(let hooksPath)):
                try container.encode(["network": ["push": ["hooks_path": hooksPath]]])
            case .backgroundFetch(let entries):
                try container.encode(
                    ["background_fetch": ["credential_helpers": entries.map { [$0.key, $0.value] }]])
            }
        }
    }

    /// The CREDENTIAL of histq_core.h. Printed, it shows what `GitCredential` does: no token.
    private struct SentCredential: Encodable {
        private enum Key: CodingKey { case kind, host, username, token }

        let credential: GitCredential

        func encode(to encoder: any Encoder) throws {
            var container = encoder.container(keyedBy: Key.self)
            try container.encode(credential.kind, forKey: .kind)
            try container.encode(credential.host, forKey: .host)
            try container.encode(credential.username, forKey: .username)
            try container.encode(credential.token, forKey: .token)
        }
    }

    private struct Valid: Decodable { let valid: Bool }

    /// A call that no input can make fail. Should it ever, the app stops with the kind of the error and nothing else.
    private static func call<R: Decodable>(
        _ name: String, _ request: some Encodable, bytes: Data = Data(), _ type: R.Type
    ) -> R {
        RustCore.must { try RustCore.call(CoreMessage(name, request, bytes: bytes)) { try $0.decode() } }
    }

    /// An op whose gits run in `cwd` with `env`; `fields`: what its request has besides the GIT. Throws `GitError`,
    /// `ReadSafetyError`, `BackgroundFetchError` and, when the task is cancelled, `CancellationError`.
    private static func run<R: Decodable>(
        _ name: String, _ fields: some Encodable = [String: String](), runner: GitRunner, cwd: URL,
        env: [String: String], _ type: R.Type
    ) async throws -> R {
        let observer = GitRunner.processObserver
        let git = runner.logRequest(cwd: cwd, env: env, observed: observer != nil)
        do {
            let request = try CoreMessage(name, ReaderRequest(git: git, fields: fields))
            return try await RustCore.run(request) { try GitRunner.report($0, to: observer) }.decode()
        } catch let failure as CoreFailure {
            throw error(from: failure)
        }
    }

    private static func error(from failure: CoreFailure) -> any Error {
        struct Reply: Decodable {
            struct Fields: Decodable {
                let keys: [String]?
                let message: String?
            }
            let fields: Fields
        }
        let fields = (try? JSONDecoder().decode(Reply.self, from: failure.json))?.fields
        return switch failure.kind {
        case "filter_driver_not_utf8": ReadSafetyError.filterDriverNotUTF8
        case "diff_driver_not_utf8": ReadSafetyError.diffDriverNotUTF8
        case "credential_helper_not_utf8": ReadSafetyError.credentialHelperNotUTF8
        case "listing_malformed": ReadSafetyError.configListingMalformed
        case "repo_sets_network_config": BackgroundFetchError.repoSetsNetworkConfig(keys: fields?.keys ?? [])
        // The pre-push hook's file.
        case "write_failed":
            CocoaError(.fileWriteUnknown, userInfo: [NSLocalizedDescriptionKey: fields?.message ?? failure.kind])
        default: GitError.from(failure)
        }
    }
}

/// One account's token for git over https on `host` (see `GitInvocation`). Its description and mirror never show the
/// token, so a log, `dump` or test failure that prints it leaks nothing.
public struct GitCredential: Sendable, Equatable, CustomStringConvertible, CustomDebugStringConvertible,
    CustomReflectable
{
    public var kind: HostingKind
    /// The host as the account has it, `HostingHTTP.validatedHost` style (with a port if it has one).
    public var host: String
    /// The username git sends with the token for kinds that need one; it must pass `isSafeUsername(_:)`, else the
    /// credential is never used. Not for Azure DevOps, whose token reaches git as a header without it.
    public var username: String
    public var token: String

    public init(kind: HostingKind, host: String, username: String, token: String) {
        self.kind = kind
        self.host = host
        self.username = username
        self.token = token
    }

    /// What the token helper answers as the username: GitHub's `x-access-token`, whatever `username` says; for
    /// GitLab `username` (any name works with a personal access token; an OAuth account saves `oauth2`), else
    /// `oauth2`; Bitbucket Cloud's `x-token-auth`, which its API tokens and OAuth tokens both accept (Atlassian docs,
    /// phase 11.0); Bitbucket Data Center's `username`, the account's own name, which its HTTP access tokens go with;
    /// Azure DevOps' `username` too, which git never gets: its token goes in an `Authorization: Bearer` header. Only a
    /// name `isSafeUsername(_:)` accepts is ever answered.
    var gitUsername: String {
        switch kind {
        case .github: "x-access-token"
        case .gitlab: Self.isSafeUsername(username) ? username : "oauth2"
        case .bitbucketCloud: "x-token-auth"
        case .bitbucketDataCenter, .azureDevOps: username
        }
    }

    /// Printable ASCII without a space, `:`, `@`, `/`, quote, `$`, backslash or backquote, and not empty: nothing a
    /// shell, a URL or the credential protocol could read as more than a name.
    public static func isSafeUsername(_ username: String) -> Bool {
        !username.isEmpty && username.unicodeScalars.allSatisfy {
            (0x21...0x7E).contains($0.value) && !":@/'\"$\\`".unicodeScalars.contains($0)
        }
    }

    public var description: String { "GitCredential(\(kind), \(host), \(username), token: <redacted>)" }
    public var debugDescription: String { description }
    public var customMirror: Mirror {
        Mirror(self, children: ["kind": kind, "host": host, "username": username, "token": "<redacted>"])
    }
}
