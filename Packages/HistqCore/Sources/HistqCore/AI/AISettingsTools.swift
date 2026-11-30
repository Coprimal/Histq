// The settings tools the AI chat may call: `get_settings` (the catalog's rows with their current and allowed values),
// `propose_setting_change` (one new value for one row, shown to the user as a card) and `show_setting` (a card with
// the row's Settings location). Nothing here writes a setting: a proposal changes nothing until the user clicks Apply
// on its card, and Apply decodes the saved call again against the catalog of that moment. Tool calls are untrusted
// model output: arguments are strictly decoded (a JSON object, no unknown or missing keys, strings only, no control
// characters, line breaks or bidi controls, length caps), the id must be one of the catalog's rows and the value one
// the row allows ("on"/"off" for a toggle, one of a choice's values, one short text), so only catalog ids and allowed
// values can become a proposal. A locked row (one only the user may change, e.g. a key, a binary Histq runs, a
// prompt) has no values at all: proposing it only shows its location, and its current value is never listed.
//
// The App builds the rows (`AISettingDescriptor`) and runs the request; `AIToolLoop` wraps every tool result in a
// data block, so outputs here are not wrapped. Error results are fixed app sentences that never echo model input.
import Foundation

/// One allowed value of a choice row: `value` is what the model passes, `label` what Settings shows.
public struct AISettingOption: Sendable, Equatable {
    public let value: String
    public let label: String

    public init(value: String, label: String) {
        self.value = value
        self.label = label
    }
}

/// One row of the AI settings catalog. `id` is stable snake_case (saved in chats), `path` the row's Settings
/// location ("Appearance › Commit list › Row Height"). A locked row has no `kind`: nothing the model can set.
public struct AISettingDescriptor: Sendable, Equatable {
    public enum Kind: Sendable, Equatable {
        /// "on" or "off".
        case toggle
        case choice([AISettingOption])
        /// One short text of at most `maxLength` characters, without line breaks; empty clears it.
        case text(maxLength: Int)
    }

    public let id: String
    public let title: String
    public let path: String
    public let kind: Kind?

    public var locked: Bool { kind == nil }

    /// A row the model may propose a value for.
    public init(id: String, title: String, path: String, kind: Kind) {
        self.init(id: id, title: title, path: path, kind: Optional(kind))
    }

    private init(id: String, title: String, path: String, kind: Kind?) {
        self.id = id
        self.title = title
        self.path = path
        self.kind = kind
    }

    /// A row only the user may change in Settings: the model can only show where it is.
    public static func locked(id: String, title: String, path: String) -> AISettingDescriptor {
        AISettingDescriptor(id: id, title: title, path: path, kind: nil)
    }
}

public enum AISettingsTools {
    public static let names: Set<String> = ["get_settings", "propose_setting_change", "show_setting"]
    static let maxIDLength = 64
    /// Unicode scalars of any value before the row's own check (a text row's `maxLength` is smaller).
    static let maxValueLength = 256

    /// The result of a `.propose` shown as a card.
    public static let proposed = "Proposed to the user as a card; nothing changes until they click Apply."
    /// The result of a `.propose` whose value equals the current one.
    public static let alreadySet = "The setting already has that value; nothing was proposed."
    /// The result of a `.locked` (a proposal for a locked row): its location card was shown.
    public static let locked =
        "This setting can only be changed by the user in Settings; a card with its location was shown."
    /// The result of a `.show`.
    public static let shown = "The setting's location was shown to the user as a card with an Open in Settings button."

    public static func isSettingsTool(_ name: String) -> Bool { names.contains(name) }

    // MARK: - Specs

    /// The three tools; `ids` (the catalog's ids) is the `setting` enum of `propose_setting_change` and
    /// `show_setting`. `get_settings` takes any id, so its schema stays short.
    public static func specs(ids: [String]) -> [AIToolSpec] {
        [
            AIToolSpec(
                name: "get_settings",
                description: "List Histq's settings you can talk about: id, title, Settings location, and for each "
                    + "changeable one its current value and allowed values. Locked settings can only be changed by "
                    + "the user in Settings; their value is not listed.",
                schema: schema([
                    "setting": string("Only this setting's id (default: all).", maxLength: maxIDLength),
                ], required: [])),
            AIToolSpec(
                name: "propose_setting_change",
                description: "Propose a new value for one setting. The user sees a card with Apply and Cancel; the "
                    + "setting changes only when they click Apply. A locked setting is never changed: its location "
                    + "is shown instead. Call get_settings first for the allowed values.",
                schema: schema([
                    "setting": string("The setting's id.", maxLength: maxIDLength, oneOf: ids),
                    "value": string("The new value: \"on\" or \"off\" for a switch, one of the allowed values for a "
                        + "choice, or one short text.", maxLength: maxValueLength),
                ], required: ["setting", "value"])),
            AIToolSpec(
                name: "show_setting",
                description: "Show the user where a setting is: a card with its Settings location and an Open in "
                    + "Settings button. Use it for locked settings, or when the user asks where something is.",
                schema: schema([
                    "setting": string("The setting's id.", maxLength: maxIDLength, oneOf: ids),
                ], required: ["setting"])),
        ]
    }

    private static func schema(_ properties: [String: JSONValue], required: [String]) -> JSONValue {
        var object: [String: JSONValue] = [
            "type": .string("object"), "properties": .object(properties), "additionalProperties": .bool(false),
        ]
        if !required.isEmpty { object["required"] = .array(required.map(JSONValue.string)) }
        return .object(object)
    }

    private static func string(_ description: String, maxLength: Int, oneOf: [String]? = nil) -> JSONValue {
        var object: [String: JSONValue] = [
            "type": .string("string"), "description": .string(description), "maxLength": .int(maxLength),
        ]
        if let oneOf { object["enum"] = .array(oneOf.map(JSONValue.string)) }
        return .object(object)
    }

    // MARK: - Decode

    /// What a valid call asks for. `.propose` carries a changeable row and a value it allows; `.locked` is a proposal
    /// for a locked row (only its location may be shown).
    public enum Request: Sendable, Equatable {
        case list(AISettingDescriptor?)
        case propose(AISettingDescriptor, value: String)
        case locked(AISettingDescriptor)
        case show(AISettingDescriptor)
    }

    /// Why a call was refused: fixed app sentences, never the model's input.
    public enum Refusal: Error, Sendable, Equatable {
        case unknownTool, badArguments, unknownArgument, missingArgument, tooLong, unknownSetting, invalidValue

        public var message: String {
            switch self {
            case .unknownTool: AIToolLoop.unknownTool
            case .badArguments: "The arguments are not valid for this tool."
            case .unknownArgument: "The arguments include a name this tool does not take."
            case .missingArgument: "A required argument is missing."
            case .tooLong: "An argument is too long."
            case .unknownSetting: "There is no setting with that id; call get_settings for the ids."
            case .invalidValue: "That value is not allowed for this setting; call get_settings for its values."
            }
        }

        /// The error result answering `call`.
        public func result(for call: AIToolCall) -> AIToolResult {
            AIToolResult(id: call.id, content: message, isError: true)
        }
    }

    /// Decodes `call` against `rows` (the catalog). Pure: Apply calls it again with the rows of that moment.
    public static func decode(_ call: AIToolCall, rows: [AISettingDescriptor]) -> Result<Request, Refusal> {
        Result { try request(call, rows: rows) }.mapError { $0 as? Refusal ?? .badArguments }
    }

    private static func request(_ call: AIToolCall, rows: [AISettingDescriptor]) throws -> Request {
        switch call.name {
        case "get_settings":
            let a = try Arguments(call.inputJSON, allowed: ["setting"])
            return .list(try a.setting(rows))
        case "propose_setting_change":
            let a = try Arguments(call.inputJSON, allowed: ["setting", "value"])
            guard let row = try a.setting(rows), let value = try a.string("value", max: maxValueLength) else {
                throw Refusal.missingArgument
            }
            guard let kind = row.kind else { return .locked(row) }
            guard let allowed = allowed(kind, value) else { throw Refusal.invalidValue }
            return .propose(row, value: allowed)
        case "show_setting":
            let a = try Arguments(call.inputJSON, allowed: ["setting"])
            guard let row = try a.setting(rows) else { throw Refusal.missingArgument }
            return .show(row)
        default:
            throw Refusal.unknownTool
        }
    }

    /// The value `kind` allows for `value`, nil when it allows none: a choice gives its catalog value (String `==`
    /// matches canonically equivalent scalars, so the model's own scalars never pass on). Text length counts
    /// characters, so an emoji made of several scalars (a flag, a ZWJ family) is one.
    private static func allowed(_ kind: AISettingDescriptor.Kind, _ value: String) -> String? {
        switch kind {
        case .toggle: value == "on" || value == "off" ? value : nil
        case .choice(let options): options.first { $0.value == value }?.value
        case .text(let maxLength): value.count <= maxLength ? value : nil
        }
    }

    /// The call's arguments: a JSON object with only `allowed` keys (null counts as absent).
    private struct Arguments {
        /// LRM, RLM, the embeddings and overrides (LRE..RLO) and the isolates (LRI..PDI).
        static let bidiControls: Set<UInt32> = Set([0x200E, 0x200F]).union(0x202A...0x202E).union(0x2066...0x2069)

        let values: [String: JSONValue]

        init(_ json: String, allowed: Set<String>) throws {
            guard case .object(let object)? = try? JSONDecoder().decode(JSONValue.self, from: Data(json.utf8)) else {
                throw Refusal.badArguments
            }
            guard Set(object.keys).isSubset(of: allowed) else { throw Refusal.unknownArgument }
            values = object.filter { $0.value != .null }
        }

        /// A string of at most `max` scalars without control characters, line breaks or bidi controls (ZWJ stays
        /// legal, for emoji); it may be empty or start with `-` (a choice's value decides, not this).
        func string(_ key: String, max: Int) throws -> String? {
            guard let value = values[key] else { return nil }
            guard case .string(let text) = value,
                  !text.unicodeScalars.contains(where: {
                      [.control, .lineSeparator, .paragraphSeparator].contains($0.properties.generalCategory)
                          || Self.bidiControls.contains($0.value)
                  })
            else { throw Refusal.badArguments }
            guard text.unicodeScalars.count <= max else { throw Refusal.tooLong }
            return text
        }

        /// The catalog row named by `setting`; nil when absent.
        func setting(_ rows: [AISettingDescriptor]) throws -> AISettingDescriptor? {
            guard let id = try string("setting", max: AISettingsTools.maxIDLength) else { return nil }
            guard let row = rows.first(where: { $0.id == id }) else { throw Refusal.unknownSetting }
            return row
        }
    }

    // MARK: - Output

    /// `get_settings`' output: changeable rows with their current value (from `current`, keyed by id) and allowed
    /// values; locked rows with their location only, never a value, even when `current` has one.
    public static func listOutput(rows: [AISettingDescriptor], current: [String: String]) -> String {
        rows.map { row in
            let head = "\(row.id): \(row.title) (\(row.path))"
            guard let kind = row.kind else {
                return head + "\n  locked: change it yourself in Settings (show_setting shows the user where)"
            }
            let now = current[row.id].map(quoted) ?? "unknown"
            let allowed = switch kind {
            case .toggle: "\"on\", \"off\""
            case .choice(let options): options.map { "\(quoted($0.value)) (\($0.label))" }.joined(separator: ", ")
            case .text(let maxLength): "short text up to \(maxLength) characters (empty clears it)"
            }
            return head + "\n  current: \(now)\n  allowed: \(allowed)"
        }.joined(separator: "\n")
    }

    private static func quoted(_ value: String) -> String { "\"\(value)\"" }
}
