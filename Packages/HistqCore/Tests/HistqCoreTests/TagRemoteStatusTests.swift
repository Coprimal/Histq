// The Tags tab's remote status: a tag is synced where a listed remote has it at its peeled commit (not the annotated
// tag's own object), local only when every remote is listed and none has it, a mismatch where a remote has it at
// another object, and unknown when no listing can tell; tags only a remote has are listed apart.
import HistqCore
import Testing

struct TagRemoteStatusTests {
    private static func tag(_ name: String, _ object: String) -> TagRef {
        TagRef(name: name, refName: "refs/tags/\(name)", target: object, isAnnotated: false, commit: object)
    }

    @Test("Synced, local only, mismatch, remote only and unknown, from the remotes' listings")
    func classifies() {
        let annotated = TagRef(
            name: "v1.0", refName: "refs/tags/v1.0", target: "tagobj", isAnnotated: true, commit: "c1")
        let local = [annotated, Self.tag("wip", "c2"), Self.tag("v2.0", "c3")]
        let listed = ["origin": ["v1.0": "c1", "v2.0": "c9", "v3.0": "c4"], "upstream": ["v1.0": "c1", "v3.0": "c4"]]

        let both = TagRemoteStatus.classify(local: local, remotes: ["upstream", "origin"], listed: listed)
        let none = TagRemoteStatus.classify(local: local, remotes: ["origin"], listed: [:])
        let partial = TagRemoteStatus.classify(
            local: local, remotes: ["origin", "upstream"], listed: ["origin": ["v1.0": "c1"]])

        #expect(both.local == [
            "v1.0": .synced(remotes: ["origin", "upstream"]),
            "wip": .localOnly(checked: ["origin", "upstream"]),
            "v2.0": .mismatch([.init(remote: "origin", remoteObject: "c9", localObject: "c3")]),
        ])
        #expect(both.remoteOnly.map { "\($0.name) \($0.remotes)" } == [#"v3.0 ["origin", "upstream"]"#])
        #expect(none.local.values.allSatisfy { $0 == .unknown } && none.local.count == 3 && none.remoteOnly.isEmpty)
        #expect(partial.local["wip"] == .unknown)
    }
}
