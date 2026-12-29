// The file editor's codec and open gate, both in the Rust core (core/histq-core/src/editable.rs): `EditableText` turns a
// working-tree file's bytes into the text that is edited and back, byte exact when unedited (strict UTF-8, BOM kept
// aside, CRLF files edited as LF), and `EditableFile.read` opens a worktree path for editing without creating or
// following anything, refusing symlinks, special files, big, binary and non-UTF-8 files with a typed `Refusal`.
import Foundation

/// How a file's bytes are edited as text and written back.
public struct EditableText: Sendable {
    /// How line breaks are written back.
    public enum LineEnding: String, Sendable, Equatable, Codable {
        /// Every line break of the file is CRLF (and there is at least one): edited as LF, written as CRLF.
        case crlf
        /// Anything else (LF, mixed, lone CR, no line break at all): the text is edited and written as is.
        case verbatim
    }

    /// The text to edit: the decoded bytes without the BOM, with CRLF turned into LF for `.crlf`.
    public let text: String
    /// The file starts with a UTF-8 BOM, which `encode` writes back exactly once.
    public let hasBOM: Bool
    public let lineEnding: LineEnding

    /// The bytes as editable text, or nil when they are not valid UTF-8 (never decoded lossily).
    public init?(decoding data: Data) {
        struct None: Encodable {}
        let text = RustCore.must {
            let request = try CoreMessage("editable.decode", None(), bytes: data)
            return try RustCore.call(request) { Self(try $0.decode(Reply.self), $0) }
        }
        guard let text else { return nil }
        self = text
    }

    /// Of `editable.decode` and `editable.read`.
    fileprivate struct Reply: Decodable {
        let data: [Int]?
        let text: [Int]?
        let has_bom: Bool
        let line_ending: LineEnding
    }

    fileprivate init?(_ reply: Reply, _ view: CoreView) {
        guard let range = reply.text else { return nil }
        text = view.text(at: range[0], count: range[1])
        hasBOM = reply.has_bom
        lineEnding = reply.line_ending
    }

    /// The bytes to write for `text`: a U+FEFF left at its start is dropped, the BOM put back when the file had one,
    /// and for `.crlf` every line break written as CRLF (a pasted CRLF first turned into LF, so it never doubles).
    public func encode(_ text: String) -> Data {
        struct Codec: Encodable {
            let has_bom: Bool
            let line_ending: LineEnding
        }
        let codec = Codec(has_bom: hasBOM, line_ending: lineEnding)
        return RustCore.must {
            try RustCore.call(CoreMessage("editable.encode", codec, bytes: Data(text.utf8))) { Data($0.bytes) }
        }
    }
}

public enum EditableFile {
    /// Why a worktree file cannot be opened for editing.
    public enum Refusal: Error, Sendable, Equatable {
        /// Not a plain relative path inside the worktree (`..`, `.git`, absolute), or a parent folder that is not a
        /// folder (a file or a symlink).
        case unsafePath
        /// The file or one of its parent folders does not exist.
        case missing
        /// The path is a symlink; it is never followed.
        case symlink
        /// Not a regular file (a folder, a FIFO, a device…).
        case notRegular
        /// Bigger than the limit; the size in bytes.
        case tooLarge(Int)
        /// A NUL byte in the first 8000 bytes.
        case binary
        /// Not valid UTF-8.
        case notUTF8
        /// Any other failure to look up, open or read the file; the `errno`.
        case unreadable(Int32)
    }

    /// Reads the worktree file `path` (relative to `cwd`) for editing: `data` is the raw bytes read, the base for
    /// later compares. Nothing is created: a missing parent folder is `.missing`. No symlink is followed, the
    /// file's own or a parent folder's.
    public static func read(path: String, cwd: URL, limit: Int) throws(Refusal) -> (data: Data, text: EditableText) {
        struct Request: Encodable {
            let cwd: String
            let path: String
            let path_rules = GitInvocation.Platform().path_rules
            let limit: Int
        }
        do {
            let request = Request(cwd: cwd.path, path: path, limit: limit)
            return try RustCore.call(CoreMessage("editable.read", request)) { view in
                let reply = try view.decode(EditableText.Reply.self)
                return (view.data(reply.data!), EditableText(reply, view)!)
            }
        } catch {
            throw Refusal(error)
        }
    }
}

extension EditableFile.Refusal {
    fileprivate init(_ error: any Error) {
        struct Fields: Decodable {
            let size: Int?
            let code: Int32?
        }
        let failure = error as? CoreFailure
        let fields = failure?.fields(Fields.self)
        self = switch failure?.kind {
        case "unsafe_path": .unsafePath
        case "missing": .missing
        case "symlink": .symlink
        case "not_regular": .notRegular
        case "too_large": .tooLarge(fields?.size ?? 0)
        case "binary": .binary
        case "not_utf8": .notUTF8
        default: .unreadable(fields?.code ?? 0)
        }
    }
}
