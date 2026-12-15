// DEBUG `-HistqUIWalk`: repeats one UI action n times on a loaded repo, one `ui-step` line per action, so the main-stall
// watchdog's lines can be matched to the action that caused them.
#if DEBUG
import AppKit
import os
import SwiftUI

/// A `-HistqUIWalk` step. The model-side steps run here; a view-side step is posted as `requested`
/// (`RepoSession.requestViewStep`) for the view that owns it to perform.
enum UIWalkStep: String {
    /// Selects a ref, round-robin over the local branches, the remote branches and the tags, as a sidebar row's tap.
    case ref
    /// Flips Wrap Long Lines (`PrefKey.diffWrapLines`).
    case wrap
    /// Grows the tab's window 200 pt wider on odd steps, back to its width on even ones.
    case resize
    /// One key into the WIP commit summary (`CommitBox`, shown only with a staged file): the `<arg>` text's next
    /// character (wrapping), else `e`.
    case typeCommit = "type-commit"
    /// One key into the commit detail's Files search (`CommitFilesCard`, opened by the first step), as `typeCommit`.
    case typeFilter = "type-filter"
    /// One key at the end of the conflict editor's Output (`ConflictOutputController`), as `typeCommit`.
    case typeConflict = "type-conflict"
    /// A click on the blame's gutter at row `<arg>` + i − 1 (0-based, `<arg>` 0 by default) (`BlameTableController`).
    case blameGutter = "blame-gutter"
    /// Arms the graph's line focus through the commit at table row `<arg>`, as the hover's dwell does
    /// (`GraphTableController`).
    case lineArm = "line-arm"

    /// A view-side step for the session in `object`: `userInfo` `step` (`UIWalkStep.rawValue`), `index` (1-based) and
    /// `arg` (the spec's fourth part, when given).
    static let requested = Notification.Name("UIWalkStep.requested")

    /// The step, index and arg of a `requested` notification.
    static func request(_ note: Notification) -> (step: UIWalkStep, index: Int, arg: String?)? {
        guard let raw = note.userInfo?["step"] as? String, let step = UIWalkStep(rawValue: raw),
              let index = note.userInfo?["index"] as? Int
        else { return nil }
        return (step, index, note.userInfo?["arg"] as? String)
    }

    /// The key a typing step `index` (from 1) types: `arg`'s characters in turn, else `e`.
    static func key(_ index: Int, arg: String?) -> String {
        guard let arg, !arg.isEmpty else { return "e" }
        return String(arg[arg.index(arg.startIndex, offsetBy: (index - 1) % arg.count)])
    }

    /// Types `key` as a keystroke reaches a focused field: `insertText` at the end of `window`'s first responder, a
    /// text view (a text field's field editor, a text editor's own view) holding `current`. False while the focus is
    /// not there.
    @MainActor static func type(_ key: String, in window: NSWindow?, holding current: String) -> Bool {
        guard let textView = window?.firstResponder as? NSTextView, textView.string == current else { return false }
        let end = (textView.string as NSString).length
        textView.setSelectedRange(NSRange(location: end, length: 0))
        textView.insertText(key, replacementRange: NSRange(location: end, length: 0))
        return true
    }

    /// What a view-side step did, to `operations.txt` (not `timing.log`, which the stats read): `ui-did <step> <index>
    /// <outcome>`.
    @MainActor func done(_ index: Int, _ outcome: String) {
        RepoMenus.debugLog("ui-did \(rawValue) \(index) \(outcome)")
    }
}

extension EnvironmentValues {
    /// DEBUG `-HistqUIWalk`: the tab's session, for the views of a view-side step that do not hold it.
    @Entry var uiWalkSession: RepoSession?
}

extension View {
    /// Performs `action` on each view-side `-HistqUIWalk` step for `session` (none without a session).
    func onUIWalkStep(_ session: RepoSession?,
                      perform action: @escaping (_ step: UIWalkStep, _ index: Int, _ arg: String?) -> Void) -> some View
    {
        onReceive(NotificationCenter.default.publisher(for: UIWalkStep.requested, object: session)) { note in
            guard session != nil, let request = UIWalkStep.request(note) else { return }
            action(request.step, request.index, request.arg)
        }
    }
}

private let logger = Logger(subsystem: "com.math2it.histq", category: "repo")

extension RepoSession {
    /// DEBUG `-HistqUIWalk <step>,<n>[,<ms>[,<arg>]]`: once the refs, the whole log and the worktrees are read, logs
    /// `walk start ui <step> <n> every <ms> ms`, then n times logs `ui-step <step> <i>` and performs the step, `ms`
    /// apart (default 300), and logs `walk done`. A `wrap` walk puts the setting back as it was before `walk done`
    /// (QA runs share one preferences suite). A view-side step waits until its view can act (`walkReady`, up to the
    /// same 2 min), then is posted for its view (`requestViewStep`), which logs `ui-did` to `operations.txt`.
    func runUIWalk(_ spec: String) async {
        let parts = spec.split(separator: ",", maxSplits: 3).map { $0.trimmingCharacters(in: .whitespaces) }
        guard parts.count > 1, let step = UIWalkStep(rawValue: parts[0]), let count = Int(parts[1]), count > 0 else {
            return logger.error("-HistqUIWalk: expected <step>,<n>[,<ms>[,<arg>]], got \(spec, privacy: .public)")
        }
        let interval = (parts.count > 2 ? Int(parts[2]) : nil) ?? 300
        let arg = parts.count > 3 ? parts[3] : nil
        for _ in 0..<1200 {
            if refs.value != nil, log.value?.isComplete == true, worktrees.isSettled, walkReady(step) { break }
            try? await Task.sleep(for: .milliseconds(100))
        }
        // Lets the launch's last frames go by, so the first step is not timed against them.
        try? await Task.sleep(for: .milliseconds(500))
        let refItems = step == .ref ? walkRefItems(count) : []
        let window = step == .resize ? (NSApp.delegate as? AppDelegate)?.window(of: self) : nil
        let original = window?.frame
        let wrapKey = PrefKey.diffWrapLines.rawValue
        let wrapped = Preferences.defaults.bool(forKey: wrapKey)
        guard step != .ref || !refItems.isEmpty else { return logger.error("-HistqUIWalk: no refs") }
        guard step != .resize || window != nil else { return logger.error("-HistqUIWalk: no window") }
        UITiming.walk("start ui \(step.rawValue) \(count) every \(interval) ms")
        for index in 1...count {
            // Logged first: a stall the step causes ends (and is logged) after it.
            UITiming.uiStep(step.rawValue, index)
            switch step {
            case .ref:
                selectRef(refItems[index - 1])
            case .wrap:
                Preferences.defaults.set(!Preferences.defaults.bool(forKey: wrapKey), forKey: wrapKey)
            case .resize:
                if let window, let original {
                    window.setFrame(index % 2 == 1 ? original.insetBy(dx: -100, dy: 0) : original, display: true)
                }
            case .typeCommit, .typeFilter, .typeConflict, .blameGutter, .lineArm:
                requestViewStep(step, index, arg: arg)
            }
            try? await Task.sleep(for: .milliseconds(interval))
        }
        if step == .wrap {
            let changed = Preferences.defaults.bool(forKey: wrapKey) != wrapped
            // At its default, the key is removed rather than written, so the suite is left as the walk found it.
            if wrapped == PrefKey.diffWrapLines.defaultValue as? Bool {
                Preferences.defaults.removeObject(forKey: wrapKey)
            } else {
                Preferences.defaults.set(wrapped, forKey: wrapKey)
            }
            if changed { try? await Task.sleep(for: .milliseconds(interval)) }
        }
        UITiming.walk("done")
    }

    /// Posts a view-side step (`UIWalkStep.requested`) for this session's views.
    func requestViewStep(_ step: UIWalkStep, _ index: Int, arg: String?) {
        var info: [String: Any] = ["step": step.rawValue, "index": index]
        if let arg { info["arg"] = arg }
        NotificationCenter.default.post(name: UIWalkStep.requested, object: self, userInfo: info)
    }

    /// The view a view-side step goes to can act: the WIP status read, the commit's files read, the conflict loaded,
    /// the blame on screen and wholly read, the graph on screen. `wrap` and `resize` wait for the open file's diff
    /// (read or failed), and for a file to open at all while a launch `-HistqSelect file:`/`commitfile:` is pending;
    /// with no file to wait for they are ready at once.
    private func walkReady(_ step: UIWalkStep) -> Bool {
        switch step {
        case .ref: true
        case .wrap, .resize:
            if openFile != nil {
                fileDiff.isSettled
            } else if let kind = AppState.launchSelection?.kind, [.file, .commitfile].contains(kind) {
                false
            } else {
                true
            }
        case .typeCommit: status.value != nil
        case .typeFilter: detail.value?.isReady == true
        case .typeConflict: conflict.value != nil
        case .blameGutter:
            if blameTable != nil, case .loaded(.blame(let map)) = toolState { map.blamed >= map.owners.count } else {
                false
            }
        case .lineArm: graphSearch.table != nil
        }
    }

    /// `count` sidebar items, round-robin over the non-empty kinds (local, remote, tags), each kind's refs spread over
    /// its whole list (wrapping when a kind has fewer than its share).
    private func walkRefItems(_ count: Int) -> [SidebarItem] {
        guard let refs = refs.value else { return [] }
        let kinds: [[SidebarItem]] = [
            refs.localBranches.map { .local($0.name) },
            refs.remoteBranches.map { .remote($0.name) },
            refs.tags.map { .tag($0.name) },
        ].filter { !$0.isEmpty }
        guard !kinds.isEmpty else { return [] }
        let share = (count + kinds.count - 1) / kinds.count
        return (0..<count).map { i in
            let items = kinds[i % kinds.count]
            let stride = max(items.count / share, 1)
            return items[(i / kinds.count * stride) % items.count]
        }
    }
}

private extension Loadable {
    /// Read or failed: nothing more to wait for.
    var isSettled: Bool {
        switch self {
        case .loaded, .failed: true
        case .idle, .loading: false
        }
    }
}
#endif
