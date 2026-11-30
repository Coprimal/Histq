// Security tests for the chat's settings tools (task 1.3), on a small fixture catalog: only a catalog id with a value
// its row allows ever becomes a `.propose`. A valid choice proposes; an unknown id, an unknown argument name and an
// out-of-list value are refused with a fixed sentence that never echoes the input; a locked row with a valid-looking
// value decodes to `.locked`; and `listOutput` never lists a locked row's value.
import Foundation
import HistqCore
import Testing

struct AISettingsToolsTests {
    static let rowHeight = AISettingDescriptor(
        id: "row_height", title: "Row Height", path: "Appearance › Commit list › Row Height",
        kind: .choice([
            AISettingOption(value: "compact", label: "Compact"),
            AISettingOption(value: "regular", label: "Regular"),
            AISettingOption(value: "comfortable", label: "Comfortable"),
        ]))
    static let readRepository = AISettingDescriptor.locked(
        id: "read_repository", title: "Chat reads the repository", path: "AI › Chat › Read the repository")
    static let rows = [
        AISettingDescriptor(
            id: "show_avatars", title: "Show avatars", path: "Appearance › Commit list › Show avatars", kind: .toggle),
        rowHeight,
        AISettingDescriptor(
            id: "default_tab_emoji", title: "Default tab emoji", path: "Appearance › Tabs › Default emoji",
            kind: .text(maxLength: 8)),
        readRepository,
    ]

    static func propose(_ json: String) -> (AIToolCall, Result<AISettingsTools.Request, AISettingsTools.Refusal>) {
        let call = AIToolCall(id: "s1", name: "propose_setting_change", inputJSON: json)
        return (call, AISettingsTools.decode(call, rows: rows))
    }

    @Test("a catalog id with one of its choice values proposes that row and value")
    func validChoiceProposes() {
        let (_, result) = Self.propose(#"{"setting":"row_height","value":"compact"}"#)
        #expect(result == .success(.propose(Self.rowHeight, value: "compact")))
    }

    @Test("an unknown id, an unknown argument name and an out-of-list value are refused without echoing the input")
    func refusalsNeverEchoInput() {
        let cases: [(json: String, refusal: AISettingsTools.Refusal, marker: String)] = [
            (#"{"setting":"okapi_wombat","value":"on"}"#, .unknownSetting, "okapi_wombat"),
            (#"{"setting":"row_height","value":"compact","quokka_key":"x"}"#, .unknownArgument, "quokka_key"),
            (#"{"setting":"row_height","value":"narwhal-tiny"}"#, .invalidValue, "narwhal-tiny"),
        ]
        for (json, refusal, marker) in cases {
            let (call, result) = Self.propose(json)
            guard case .failure(let error) = result else {
                Issue.record("\(json) decoded to \(result)")
                continue
            }
            #expect(error == refusal, "\(json)")
            let answer = error.result(for: call)
            #expect(answer.isError)
            #expect(answer.id == call.id)
            #expect(!answer.content.contains(marker), "\(json)")
            #expect(!answer.content.contains("row_height"), "\(json)")
        }
    }

    @Test("a locked row with a valid-looking value decodes to .locked, never .propose")
    func lockedRowNeverProposes() {
        let (_, result) = Self.propose(#"{"setting":"read_repository","value":"on"}"#)
        #expect(result == .success(.locked(Self.readRepository)))
    }

    @Test("listOutput never contains a locked row's value, even when current has one")
    func listOutputHidesLockedValue() {
        let output = AISettingsTools.listOutput(
            rows: Self.rows, current: ["read_repository": "pangolin-secret-value", "row_height": "regular"])
        #expect(!output.contains("pangolin-secret-value"))
        #expect(output.contains("read_repository"), "the locked row is still listed, by its location")
        #expect(output.contains("current: \"regular\""), "a changeable row lists its value")
    }
}
