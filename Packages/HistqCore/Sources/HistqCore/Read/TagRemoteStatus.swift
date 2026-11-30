// Where each tag lives: compares the local tags with the remotes' tag listings (`git ls-remote --tags`, peeled) and
// names the tags only a remote has. A remote without a listing is unknown, never guessed.
import Foundation

public enum TagRemoteStatus: Equatable, Sendable {
    /// No listed remote has the tag while some remote has no listing, or no remote is listed at all.
    case unknown
    /// The listed remotes that have the tag (sorted by name) all have it at the local object.
    case synced(remotes: [String])
    /// Every remote in `remotes` is listed (sorted by name) and none has the tag: not pushed, or deleted there.
    case localOnly(checked: [String])
    /// One entry per listed remote that has the tag at another object, sorted by remote name.
    case mismatch([Mismatch])
    /// Not a local tag; the listed remotes that have it, sorted by name.
    case remoteOnly(remotes: [String])

    public struct Mismatch: Equatable, Sendable {
        public let remote: String
        /// The peeled object id the remote lists for the tag.
        public let remoteObject: String
        /// The local tag's peeled object: its commit, else its target (a tag of a tree or blob).
        public let localObject: String

        public init(remote: String, remoteObject: String, localObject: String) {
            self.remote = remote
            self.remoteObject = remoteObject
            self.localObject = localObject
        }
    }

    /// Classifies `local` against `listed` (remote name → tag name → peeled object id). `remotes` is every remote of
    /// the repo whose listing can tell (not those that push elsewhere than they fetch); a key of `listed` that is not
    /// in `remotes` is ignored. Returns the status of each local tag by name
    /// and the tags only a remote has, sorted by name, each with its remotes sorted by name.
    public static func classify(
        local: [TagRef], remotes: [String], listed: [String: [String: String]]
    ) -> (local: [String: TagRemoteStatus], remoteOnly: [(name: String, remotes: [String])]) {
        let checked = remotes.filter { listed[$0] != nil }.sorted()
        let allListed = !remotes.isEmpty && Set(checked) == Set(remotes)
        var statuses: [String: TagRemoteStatus] = [:]
        for tag in local {
            let object = tag.commit ?? tag.target
            var having: [String] = []
            var mismatches: [Mismatch] = []
            for remote in checked {
                guard let remoteObject = listed[remote]?[tag.name] else { continue }
                having.append(remote)
                if remoteObject != object {
                    mismatches.append(Mismatch(remote: remote, remoteObject: remoteObject, localObject: object))
                }
            }
            statuses[tag.name] = if !mismatches.isEmpty {
                .mismatch(mismatches)
            } else if !having.isEmpty {
                .synced(remotes: having)
            } else if allListed {
                .localOnly(checked: checked)
            } else {
                .unknown
            }
        }
        var remoteOnly: [String: [String]] = [:]
        for remote in checked {
            for name in listed[remote, default: [:]].keys where statuses[name] == nil {
                remoteOnly[name, default: []].append(remote)
            }
        }
        return (statuses, remoteOnly.sorted { $0.key < $1.key }.map { (name: $0.key, remotes: $0.value) })
    }
}
