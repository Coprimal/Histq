// What the decoders of the hosting clients read, written down before the core reads in their place, and the models as the
// core sends them: core/histq-core/tests/fixtures/hosting/golden.json, which CoreHostingModelTests.cs and
// hosting_models.rs read too.
import Foundation
@testable import HistqCore
import Testing

struct CoreHostingModelTests {
    private struct Golden: Decodable {
        /// By reader: the JSON of a value, what the Mac makes of it, and what Windows does when that is something else.
        let decoders: [String: [[String]]]
        let squash_options: [String]
    }

    private static var goldenFile: URL {
        let root = URL(filePath: #filePath).deletingLastPathComponent().deletingLastPathComponent()
            .deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
        return root.appending(path: "core/histq-core/tests/fixtures/hosting/golden.json")
    }

    private static func golden() throws -> Golden {
        try JSONDecoder().decode(Golden.self, from: Data(contentsOf: goldenFile))
    }

    private struct Timestamp: Decodable { var at: Double? }

    /// In microseconds since 1970.
    private static func shown(_ date: Date?) -> String {
        date.map { String(format: "%.0f", ($0.timeIntervalSince1970 * 1e6).rounded()) } ?? "none"
    }

    private static func read<T: Decodable>(_ json: String, _ shown: (T) -> String) -> String {
        guard let value: T = try? HostingHTTP.decode(Data(json.utf8)) else { return "refused" }
        return shown(value)
    }

    private static func read(_ reader: String, _ text: String) -> String? {
        switch reader {
        case "github_date":
            read(#"{"date":\#(text)}"#) { (value: HostedCommit.Signature) in shown(value.date) }
        case "gitlab_date":
            shown(GitLabDate.parse(try? JSONDecoder().decode(String.self, from: Data(text.utf8))))
        case "milliseconds":
            read(#"{"at":\#(text)}"#) { (value: Timestamp) in shown(BitbucketDCClient.date(value.at)) }
        case "id":
            read(#"{"login":"a","id":\#(text)}"#) { (value: HostedUser) in "\(value.id)" }
        case "count":
            read(#"{"filename":"a","status":"b","deletions":0,"additions":\#(text)}"#) {
                (value: HostedPullRequestFile) in "\(value.additions)"
            }
        case "flag":
            read(
                #"{"id":1,"name":"a","full_name":"a","clone_url":"a","owner":{"id":1,"login":"a"},"private":\#(text)}"#
            ) { (value: HostedCloneRepository) in "\(value.isPrivate)" }
        case "text":
            read(#"{"name":\#(text)}"#) { (value: HostedLabel) in
                "text " + value.name.unicodeScalars.map { String($0.value, radix: 16) }.joined(separator: " ")
            }
        case "list":
            read(text) { (value: [HostedLabel]) in "[" + value.map(\.name).joined(separator: ",") + "]" }
        default: nil
        }
    }

    @Test("dates, numbers, texts and lists are read as written down")
    func decoders() throws {
        for (reader, rows) in try Self.golden().decoders {
            #expect(!rows.isEmpty)
            for row in rows {
                #expect(Self.read(reader, row[0]) == row[1], "\(reader): \(row[0])")
            }
        }
    }

    // MARK: - Models

    /// By name, two of each as the core sends them.
    private static func models() throws -> [String: [Any]] {
        let golden = try JSONSerialization.jsonObject(with: Data(contentsOf: goldenFile)) as? [String: Any]
        return try #require(golden?["models"] as? [String: [Any]])
    }

    private static func read<T: CoreModel>(_: T.Type, _ json: Data) throws -> Any {
        let value: CoreValue<T> = try HostingHTTP.decode(json)
        return value.model
    }

    private static var types: [String: any CoreModel.Type] { [
        "user": HostedUser.self, "repository_info": HostedRepositoryInfo.self,
        "clone_repository": HostedCloneRepository.self, "label": HostedLabel.self,
        "pull_request": HostedPullRequest.self, "issue": HostedIssue.self, "comment": HostedComment.self,
        "review": HostedReview.self, "review_comment": HostedReviewComment.self, "commit": HostedCommit.self,
        "pull_request_file": HostedPullRequestFile.self, "check_run": HostedCheckRun.self,
        "approvals": HostedApprovals.self, "timeline_event": HostedTimelineEvent.self,
        "review_thread_state": HostedReviewThreadState.self, "pending_review": HostedPendingReview.self,
        "issue_extras": HostedIssueExtras.self, "pull_request_extras": HostedPullRequestExtras.self,
        "task": HostedTask.self, "report": HostedReport.self, "merge_check": HostedMergeCheck.self,
    ] }

    /// A line for each field of a model of the core that is not null, as `lines(of:_:)` gives it.
    private static func lines(ofCore value: Any, _ path: String) -> [String] {
        switch value {
        case is NSNull: []
        case let fields as [String: Any]:
            fields.flatMap { name, value in
                // Names of the core that are others here.
                let own = switch name {
                case "node_id": "hostkey"
                case "private": "isprivate"
                default: name.replacing("_", with: "")
                }
                return lines(ofCore: value, name == "extra" ? path : "\(path).\(own)")
            }
        case let list as [Any]:
            ["\(path): \(list.count)"] + list.enumerated().flatMap { lines(ofCore: $1, "\(path)[\($0)]") }
        case let number as NSNumber where CFGetTypeID(number) == CFBooleanGetTypeID():
            ["\(path): \(number.boolValue)"]
        default: ["\(path): \(value)"]
        }
    }

    /// The same for a model of the app, by its stored properties.
    private static func lines(of value: Any, _ path: String) -> [String] {
        let mirror = Mirror(reflecting: value)
        // First: Swift also takes an optional for what is in it.
        if mirror.displayStyle == .optional { return mirror.children.flatMap { lines(of: $0.value, path) } }
        switch value {
        case let date as Date:
            let isWhole = date.timeIntervalSince1970.rounded() == date.timeIntervalSince1970
            return ["\(path): \(date.formatted(Date.ISO8601FormatStyle(includingFractionalSeconds: !isWhole)))"]
        case let option as HostedSquashOption: return ["\(path): \(option.rawValue)"]
        case is String, is URL, is any BinaryInteger, is Bool, is HostedMergeMethod: return ["\(path): \(value)"]
        default: break
        }
        switch mirror.displayStyle {
        case .collection:
            return ["\(path): \(mirror.children.count)"]
                + mirror.children.enumerated().flatMap { lines(of: $1.value, "\(path)[\($0)]") }
        default: return mirror.children.flatMap { lines(of: $0.value, "\(path).\($0.label!.lowercased())") }
        }
    }

    @Test("a model of the core comes with every field, also those of a user in it")
    func coreModels() throws {
        let models = try Self.models()
        #expect(models.keys.sorted() == Self.types.keys.sorted())
        for (name, type) in Self.types {
            let both = try #require(models[name])
            #expect(both.count == 2)
            for model in both {
                let value = try Self.read(type, JSONSerialization.data(withJSONObject: model))
                #expect(Self.lines(of: value, name).sorted() == Self.lines(ofCore: model, name).sorted())
            }
        }
    }

    @Test("each squash option of the core is read")
    func squashOptions() throws {
        for option in try Self.golden().squash_options {
            let json = #"{"full_name":null,"default_branch":"","extra":{"merge_commit":null,"squash_option":"\#(option)"}}"#
            let info = try Self.read(HostedRepositoryInfo.self, Data(json.utf8)) as? HostedRepositoryInfo
            #expect(info?.squashOption?.rawValue == option)
        }
    }

    @Test("what a code host calls extra is not read")
    func extraOfACodeHost() throws {
        let user: HostedUser = try HostingHTTP.decode(
            Data(#"{"id":1,"login":"a","extra":{"reviewer_id":"x"}}"#.utf8))
        #expect(user.reviewerID == nil)
    }
}
