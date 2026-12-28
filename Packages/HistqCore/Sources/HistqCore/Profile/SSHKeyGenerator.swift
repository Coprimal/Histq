// Backs "Generate key" in the SSH settings: runs `ssh-keygen -t ed25519 -C <comment> -f <path> -N ''` and
// returns the new public key for the user to copy. The key has no passphrase on purpose: `-N <passphrase>` would
// put the passphrase in argv, where any local process can read it, so the UI tells the user to add one later
// with `ssh-keygen -p -f <path>` and `ssh-add --apple-use-keychain <path>`.
//
// It never replaces a key: an existing private or public key file (even a dangling symlink, which ssh-keygen
// would write through) stops it before anything runs. The comment and path are checked first too, so neither can
// pass for an option nor split the one-line public key. The core does all that (histq_core.h, "NEW SSH KEYS").
// `ssh-keygen` is found on the PATH of the environment it is given, as in `HostKeyTrust`.
import Foundation

public struct SSHKeyGenerator: Sendable {
    public enum GenerateError: Error, Equatable, Sendable {
        /// Starting with `-`, or containing a control character (a newline would split the public key line).
        case invalidComment(String)
        /// Not absolute, a folder, a file name starting with `-`, or containing a control character.
        case invalidPath(String)
        /// The private key or its `.pub` already exists.
        case keyExists(path: String)
        case toolNotFound(String)
        /// ssh-keygen failed or wrote no readable public key.
        case failed(String)
    }

    /// The complete environment of `ssh-keygen` (its PATH finds it).
    public let environment: [String: String]

    public init(environment: [String: String]) {
        self.environment = environment
    }

    /// Creates an unencrypted ed25519 key pair at `privateKey` and `privateKey.pub` and returns the public key
    /// line (`ssh-ed25519 <base64> <comment>`, no final newline). `privateKey` must be an absolute file path (the
    /// UI expands `~`); a missing folder is created with mode 700. ssh-keygen writes the private key with mode 600.
    public func generate(privateKey: URL, comment: String) async throws -> String {
        try Self.validate(comment: comment)
        let path = privateKey.path(percentEncoded: false)
        try Self.validate(path: path)
        struct Request: Encodable {
            let program: String?
            let env: [String: String]
            let stop_mode = "interrupt"
            let path: String
            let path_rules = "macos"
            let comment: String
            let refuse_link_folder = false
        }
        struct Reply: Decodable {
            let exit_code: Int32
            let stderr_tail: String
        }
        let request = Request(program: tool("ssh-keygen")?.path, env: environment, path: path, comment: comment)
        let result: Reply
        do {
            result = try await RustCore.run(CoreMessage("ssh_key.generate", request)).decode()
        } catch let failure as CoreFailure {
            throw Self.error(from: failure, comment: comment, path: path)
        }
        guard result.exit_code == 0 else { throw GenerateError.failed(result.stderr_tail) }
        let publicPath = path + ".pub"
        guard let data = FileManager.default.contents(atPath: publicPath),
              let text = String(data: data, encoding: .utf8)
        else { throw GenerateError.failed("no public key at \(publicPath)") }
        return text.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    private static func error(from failure: CoreFailure, comment: String, path: String) -> any Error {
        struct Reply: Decodable {
            struct Fields: Decodable {
                let path: String?
                let message: String?
            }
            let fields: Fields
        }
        let fields = (try? JSONDecoder().decode(Reply.self, from: failure.json))?.fields
        return switch failure.kind {
        case "invalid_comment": GenerateError.invalidComment(comment)
        case "invalid_path": GenerateError.invalidPath(path)
        case "key_exists": GenerateError.keyExists(path: fields?.path ?? path)
        case "program_missing": GenerateError.toolNotFound("ssh-keygen")
        case "disk_failed":
            CocoaError(.fileWriteUnknown, userInfo: [NSLocalizedDescriptionKey: fields?.message ?? failure.kind])
        default: GitError.from(failure)
        }
    }

    // MARK: - Validation

    /// Throws unless `comment` is safe as the `-C` value and as the last field of the public key line. Empty is
    /// allowed (ssh-keygen then writes no comment).
    public static func validate(comment: String) throws {
        guard !comment.hasPrefix("-"), !hasControlCharacter(comment) else { throw GenerateError.invalidComment(comment) }
    }

    /// Throws unless `path` is an absolute file path with no control character whose file name does not start
    /// with `-`.
    public static func validate(path: String) throws {
        let name = (path as NSString).lastPathComponent
        guard path.hasPrefix("/"), !path.hasSuffix("/"), !name.isEmpty, !name.hasPrefix("-"),
              !hasControlCharacter(path)
        else { throw GenerateError.invalidPath(path) }
    }

    /// Checked on scalars, not Characters: `\r\n` is one Character, and NUL and DEL must be caught too.
    private static func hasControlCharacter(_ text: String) -> Bool {
        text.unicodeScalars.contains { $0.value < 0x20 || $0.value == 0x7F || (0x80...0x9F).contains($0.value) }
    }

    // MARK: - Helpers

    /// The first executable `name` on the environment's PATH.
    private func tool(_ name: String) -> URL? {
        for folder in (environment["PATH"] ?? "").split(separator: ":") where folder.hasPrefix("/") {
            let url = URL(filePath: String(folder), directoryHint: .isDirectory).appending(path: name)
            if FileManager.default.isExecutableFile(atPath: url.path) { return url }
        }
        return nil
    }
}
