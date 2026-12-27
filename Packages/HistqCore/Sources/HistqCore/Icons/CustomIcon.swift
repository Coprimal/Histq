// Uploaded images used as tab icons. A tab icon slot holds one String: an emoji or a reference `icon:<name>`, where
// `<name>` is the lowercase hex SHA-256 of the image's bytes plus the extension of its detected type. The images live
// in one folder (`Library`). Uploads and the references read from session and workspace files are untrusted: a
// reference is parsed strictly before it names a file, so it never leaves the folder, and an upload is size-checked
// before it is read. The rules are the Rust core's (core/histq-core/src/icons.rs): it takes the type and size of a
// bitmap from its header and decodes nothing, so only the app, which draws the image, finds a damaged one. An SVG is
// recognised here, by its root element `<svg>` (parsed without resolving external entities), and has no pixel size to
// check.
import CryptoKit
import Foundation

public enum CustomIcon {
    private struct Rules: Decodable {
        let max_bytes: Int
        let min_side: Int
        let max_side: Int
        let prefix: String
        let svg_extension: String
    }

    private static let rules: Rules = RustCore.must {
        try RustCore.call(CoreMessage("icons.rules", [String: String]())) { try $0.decode() }
    }

    /// The largest file accepted, in bytes.
    public static let maxBytes = rules.max_bytes
    /// The accepted width and height, in pixels.
    public static let sides = rules.min_side...rules.max_side
    /// The marker that starts a reference.
    public static let prefix = rules.prefix
    /// The extension an SVG is stored with.
    public static let svgExtension = rules.svg_extension

    /// The reference for a stored file name.
    public static func ref(fileName: String) -> String {
        prefix + fileName
    }

    /// The file name a reference names, or nil when the value is not a valid reference.
    public static func fileName(ref: String) -> String? {
        var ref = ref
        return ref.withUTF8 { ref in
            RustCore.must {
                try RustCore.call(fileNameCall, UnsafeRawBufferPointer(ref)) {
                    $0.bytes.isEmpty ? nil : String(decoding: $0.bytes, as: UTF8.self)
                }
            }
        }
    }

    /// The JSON never changes, and a tab asks for its icon in every draw.
    private static let fileNameCall = Data(#"{"icons.file_name":{}}"#.utf8)

    /// Whether the value is a valid reference.
    public static func isRef(_ value: String?) -> Bool {
        value.flatMap { fileName(ref: $0) } != nil
    }

    /// Exactly 64 lowercase hex digits, a dot and one accepted extension: nothing that can leave the folder.
    public static func isValidFileName(_ name: String) -> Bool {
        fileName(ref: ref(fileName: name)) != nil
    }

    /// Why an image was refused.
    public enum Problem: Error, Equatable {
        case tooLarge(bytes: Int)
        case unsupportedType
        case sizeOutOfRange(width: Int, height: Int)
        case unreadable

        /// A user-facing explanation.
        public var message: String {
            struct Reply: Decodable { let message: String }
            let problem: any Encodable = switch self {
            case let .tooLarge(bytes): ["too_large": ["bytes": bytes]]
            case .unsupportedType: "unsupported_type"
            case let .sizeOutOfRange(width, height): ["size_out_of_range": ["width": width, "height": height]]
            case .unreadable: "unreadable"
            }
            return RustCore.must {
                try RustCore.call(CoreMessage("icons.message", problem)) { try $0.decode(Reply.self).message }
            }
        }
    }

    /// Whether `data` is an XML document whose root element is `svg`. Only the start of the document is parsed.
    static func isSVG(_ data: Data) -> Bool {
        let parser = XMLParser(data: data)
        parser.shouldResolveExternalEntities = false
        let root = RootElement()
        parser.delegate = root
        parser.parse()
        return root.name == "svg"
    }

    /// Records the local name of the root element, then stops the parse.
    private final class RootElement: NSObject, XMLParserDelegate {
        var name: String?

        func parser(_ parser: XMLParser, didStartElement elementName: String, namespaceURI: String?,
                    qualifiedName: String?, attributes: [String: String] = [:]) {
            name = elementName.split(separator: ":").last.map(String.init)
            parser.abortParsing()
        }
    }

    /// The extension to store a bitmap with; throws the `Problem` its header shows.
    private static func bitmapExtension(of data: Data) throws -> String {
        struct Reply: Decodable {
            struct Bitmap: Decodable {
                let `extension`: String
                let width: Int
                let height: Int
            }

            /// Nil for "size_out_of_range", an object, whose numbers are those of `bitmap`.
            struct Refusal: Decodable {
                let name: String?

                init(from decoder: any Decoder) throws {
                    name = try? decoder.singleValueContainer().decode(String.self)
                }
            }

            let bitmap: Bitmap?
            let problem: Refusal?
        }
        let reply: Reply = RustCore.must {
            try data.withUnsafeBytes { data in
                try RustCore.call(Data(#"{"icons.sniff":{}}"#.utf8), data) { try $0.decode() }
            }
        }
        guard let bitmap = reply.bitmap else {
            throw reply.problem?.name == "unsupported_type" ? Problem.unsupportedType : .unreadable
        }
        guard reply.problem == nil else {
            throw Problem.sizeOutOfRange(width: bitmap.width, height: bitmap.height)
        }
        return bitmap.extension
    }

    /// The folder of uploaded images, one file per distinct image.
    public struct Library: Sendable {
        public let directory: URL

        public init(directory: URL) {
            self.directory = directory
        }

        /// Checks the image at `url`, stores it unless the same image is already stored (then marks it as the newest)
        /// and returns its reference. Throws a `Problem` for a refused image, or the error of a failed write.
        /// Only a bitmap's header is checked: the caller must decode the stored file and remove one that fails.
        public func add(contentsOf url: URL) throws -> String {
            guard let size = try? url.resourceValues(forKeys: [.fileSizeKey]).fileSize else { throw Problem.unreadable }
            guard size <= CustomIcon.maxBytes else { throw Problem.tooLarge(bytes: size) }
            guard let data = try? Data(contentsOf: url) else { throw Problem.unreadable }
            guard data.count <= CustomIcon.maxBytes else { throw Problem.tooLarge(bytes: data.count) }
            if CustomIcon.isSVG(data) { return try store(data, ext: CustomIcon.svgExtension) }
            let ext = try CustomIcon.bitmapExtension(of: data)
            return try store(data, ext: ext)
        }

        /// Stores `data` under the SHA-256 of its bytes unless it is already stored (then marks it as the newest) and
        /// returns its reference.
        private func store(_ data: Data, ext: String) throws -> String {
            let hash = SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined()
            let name = hash + "." + ext
            let file = directory.appendingPathComponent(name, isDirectory: false)
            let fileManager = FileManager.default
            try fileManager.createDirectory(at: directory, withIntermediateDirectories: true)
            if fileManager.fileExists(atPath: file.path) {
                try fileManager.setAttributes([.modificationDate: Date()], ofItemAtPath: file.path)
            } else {
                try data.write(to: file, options: .atomic)
            }
            return CustomIcon.ref(fileName: name)
        }

        /// The references of the stored images, newest first; [] when the folder does not exist.
        public func refs() -> [String] {
            let keys: [URLResourceKey] = [.contentModificationDateKey]
            guard let files = try? FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: keys)
            else { return [] }
            let stored = files.compactMap { file -> (name: String, date: Date)? in
                let name = file.lastPathComponent
                guard CustomIcon.isValidFileName(name) else { return nil }
                let date = (try? file.resourceValues(forKeys: Set(keys)).contentModificationDate) ?? .distantPast
                return (name, date)
            }
            return stored
                .sorted { $0.date != $1.date ? $0.date > $1.date : $0.name < $1.name }
                .map { CustomIcon.ref(fileName: $0.name) }
        }

        /// Deletes the stored image of a reference; nothing for an invalid reference or a missing file.
        public func remove(ref: String) {
            guard let file = url(for: ref) else { return }
            try? FileManager.default.removeItem(at: file)
        }

        /// The file a reference names, or nil for an invalid reference. The file may not exist.
        public func url(for ref: String) -> URL? {
            CustomIcon.fileName(ref: ref).map { directory.appendingPathComponent($0, isDirectory: false) }
        }
    }
}
