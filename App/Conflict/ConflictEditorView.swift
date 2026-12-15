// A conflicted file in panel2, in place of the graph, each part in its own card: the header (the
// file, its conflict count, the encoding, "Open in external merge tool", Save, close), then panes A and B side by
// side in one card (the two sides' whole files, conflict lines tinted with checkboxes) above Output (the merge,
// editable, with "conflict k of N", the AI buttons Explain Conflict, Suggest Resolution and Suggest All, and Undo
// AI). A binary file, a file over the size limit or a file deleted on one side gets a chooser card instead. The stages
// load off the main actor; until then the cards are skeletons.
import HistqCore
import SwiftUI

extension FileTarget {
    /// A WIP file with unmerged index entries: it opens the conflict editor, not a diff.
    var isConflict: Bool { source == .wip && file.kind == .conflicted }
}

/// A loaded conflicted file: its stages, the merge with the resolution so far, and what the pane headers name.
struct ConflictDocument: Sendable {
    let loadID: Int
    let source: ConflictSource
    /// The 3-way merge of a text conflict, with the ticks and edits; nil for a binary or modify/delete conflict.
    var merge: ThreeWayMerge?
    /// Panes A and B's lines without their line breaks (display only).
    let aLines: [String]
    let bLines: [String]
    /// The short hashes of the commits A and B come from, when known.
    let aCommit: String?
    let bCommit: String?
    /// "UTF-8", or "Not UTF-8" when a side has bytes that are not: they show as U+FFFD, ticks save their bytes, and
    /// Output is read-only (a typed edit is saved as UTF-8). A file over the size limit was not read: its size instead.
    let encoding: String

    var isUTF8: Bool { encoding == "UTF-8" }
    /// Changes with every tick or edit, so the panes redraw.
    var revision = 0
    /// The conflict "conflict k of N" names (0-based).
    var current = 0
    /// The worktree's `.aiignore` excludes this file, or can't be read (`aiIgnoreUnreadable`, fail closed): Suggest
    /// Resolution is unavailable. Read with the stages.
    var isAIIgnored = false
    var aiIgnoreUnreadable = false

    nonisolated init(loadID: Int, source: ConflictSource, aCommit: String?, bCommit: String?) {
        self.loadID = loadID
        self.source = source
        self.aCommit = aCommit
        self.bCommit = bCommit
        let merge = source.merge()
        self.merge = merge
        aLines = merge?.aLines.map(Self.display) ?? []
        bLines = merge?.bLines.map(Self.display) ?? []
        let sides: [Data?] = switch source.content {
        case .text(let base, let a, let b), .binary(let base, let a, let b): [base, a, b]
        case .modifyDelete(let base, let a, let b): [base, a, b]
        case .tooLarge: []
        }
        if case .tooLarge(let size, _) = source.content {
            encoding = ByteCountFormatter.string(fromByteCount: Int64(size), countStyle: .file)
        } else {
            encoding = sides.allSatisfy { $0.map { String(data: $0, encoding: .utf8) != nil } ?? true }
                ? "UTF-8" : "Not UTF-8"
        }
    }

    /// A line without its `\n` (and the `\r` of a CRLF line).
    private nonisolated static func display(_ line: String) -> String {
        var line = Substring(line)
        if line.hasSuffix("\n") { line = line.dropLast() }
        if line.hasSuffix("\r") { line = line.dropLast() }
        return String(line)
    }
}

/// Equal when they are the same load with the same choices, without reading a line: SwiftUI compares the document (in
/// every view and closure that holds it) at each update, and a file can have tens of thousands of lines. `revision`
/// changes with every change of `merge`; the rest is read once per load.
extension ConflictDocument: Equatable {
    nonisolated static func == (a: Self, b: Self) -> Bool {
        a.loadID == b.loadID && a.revision == b.revision && a.current == b.current
            && a.isAIIgnored == b.isAIIgnored && a.aiIgnoreUnreadable == b.aiIgnoreUnreadable
    }
}

/// The merge a view of the editor shows: equal by its load and revision, as the document is, never line by line.
/// `revision` changes with every tick or edit; `loadID` with every load.
struct ConflictMerge: Equatable {
    let merge: ThreeWayMerge
    let loadID: Int
    let revision: Int

    nonisolated static func == (a: Self, b: Self) -> Bool { a.loadID == b.loadID && a.revision == b.revision }
}

/// Panel2 while a conflicted file is open: the header card at once, then the editor's cards (skeletons until loaded).
struct ConflictEditorView: View {
    let session: RepoSession
    let target: FileTarget
    @Environment(WindowModel.self) private var model
    /// Links the three panes' scrolling; rebuilt with the view, the panes register again.
    @State private var sync = ScrollSync()

    var body: some View {
        VStack(spacing: SectionCardMetrics.spacing) {
            ConflictHeaderCard(session: session, target: target)
            Group {
                switch session.conflict {
                case .idle:
                    // Only while the editor closes (a select sets `.loading` at once): no placeholder, no timing line.
                    Color.clear
                case .loading:
                    PlaceholderCard(
                        token: session.fileToken, detail: session.fileDetail,
                        isCurrent: { [model, session] in model.selectedSession === session && session.openFile != nil }
                    ) {
                        ConflictPlaceholder()
                    }
                case .loaded(let document):
                    ConflictContent(session: session, document: document, sync: sync)
                        .onAppear {
                            UITiming.content(session.fileDetail)
                            UITiming.conflictLoaded()
                        }
                case .failed(let message):
                    SectionCard("Conflict", systemImage: "exclamationmark.triangle") {
                        Text(message)
                            .foregroundStyle(.secondary)
                            .fixedSize(horizontal: false, vertical: true)
                            .textSelection(.enabled)
                    }
                    .onAppear { UITiming.content("\(session.fileDetail) failed") }
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
        }
    }
}

/// The ⚠ file name and "(N conflicts)", the encoding, the merge tool button, Save and close. The count and the
/// encoding are skeletons until the stages are in; a failed save shows under the row.
private struct ConflictHeaderCard: View {
    let session: RepoSession
    let target: FileTarget

    var body: some View {
        let document = session.conflict.value
        let isBusy = session.conflictBusy != nil
        SectionCard(nil, contentPadding: 8) {
            VStack(alignment: .leading, spacing: 4) {
                HStack(spacing: 8) {
                    Image(systemName: "exclamationmark.triangle.fill")
                        .foregroundStyle(Color(nsColor: Palette.conflictB))
                        .padding(.leading, 4)
                        .accessibilityLabel("Conflicted")
                    Text(target.file.name)
                        .font(.body.weight(.semibold))
                        .lineLimit(1)
                        .truncationMode(.middle)
                        .help(target.path)
                    if let document {
                        if let merge = document.merge {
                            Text(merge.conflictCount == 1 ? "(1 conflict)" : "(\(merge.conflictCount) conflicts)")
                                .foregroundStyle(.secondary)
                                .lineLimit(1)
                                .fixedSize()
                        }
                    } else {
                        SkeletonLine(width: 72, height: 11)
                    }
                    Spacer(minLength: 8)
                    if let document {
                        Text(document.encoding)
                            .font(.settingsCaption)
                            .foregroundStyle(.secondary)
                            .fixedSize()
                    } else {
                        SkeletonLine(width: 36, height: 9)
                    }
                    Button {
                        session.openMergeTool()
                    } label: {
                        Label("Open in external merge tool", systemImage: "arrow.up.forward.app")
                            .lineLimit(1)
                    }
                    .buttonStyle(RowTextButtonStyle())
                    .fixedSize()
                    .disabled(isBusy || document == nil)
                    .help("Runs git mergetool on this file (the tool set in Settings, else git's merge.tool)")
                    if let merge = document?.merge {
                        Button {
                            session.saveConflict()
                        } label: {
                            Label(session.conflictBusy ?? "Save", systemImage: "square.and.arrow.down")
                                .lineLimit(1)
                        }
                        .buttonStyle(RowTextButtonStyle(prominent: true))
                        .fixedSize()
                        .disabled(isBusy || (merge.unresolvedCount > 0 && !merge.hasResolutions))
                        .help(merge.unresolvedCount == 0
                              ? "Save the Output and mark the file resolved (git add)"
                              : merge.hasResolutions
                              ? "Save: asks how to write the conflicts left unresolved"
                              : "Resolve a conflict first: tick lines in A or B, or edit Output")
                    }
                    Button {
                        session.closeConflictEditor()
                    } label: {
                        Image(systemName: "xmark")
                            .foregroundStyle(.secondary)
                    }
                    .buttonStyle(RowIconButtonStyle())
                    .disabled(isBusy)
                    .help("Close (back to the graph; asks first when there are unsaved choices)")
                    .accessibilityLabel("Close the conflict editor")
                    .padding(.trailing, 4)
                }
                .frame(height: 28)
                if let error = session.conflictError {
                    ErrorText(message: error)
                        .padding(.horizontal, 4)
                }
            }
        }
    }
}

/// The loaded editor: one card with A | B over Output for a text conflict, else the chooser card.
private struct ConflictContent: View {
    let session: RepoSession
    let document: ConflictDocument
    let sync: ScrollSync

    var body: some View {
        if let merge = document.merge {
            let _ = sync.merge = merge
            let shown = ConflictMerge(merge: merge, loadID: document.loadID, revision: document.revision)
            VStack(spacing: SectionCardMetrics.spacing) {
                // A and B in one card, side by side, split by a 1 pt line (a `Divider` in an HStack is vertical).
                SectionCard(nil, contentPadding: 0) {
                    HStack(spacing: 0) {
                        pane(.a, shown)
                        Divider()
                        pane(.b, shown)
                    }
                }
                .frame(maxHeight: .infinity)
                ConflictOutputCard(session: session, document: document, shown: shown, sync: sync)
                    .frame(maxHeight: .infinity)
            }
            .task(id: document.loadID) {
                // The first conflict in view in all three panes once they are laid out.
                try? await Task.sleep(for: .milliseconds(50))
                sync.jump(toConflict: document.current)
            }
        } else {
            ConflictChooserCard(session: session, document: document)
        }
    }

    /// One side's header (its tick-all checkbox, badge and title) over its lines.
    private func pane(_ side: ThreeWayMerge.Side, _ shown: ConflictMerge) -> some View {
        let isA = side == .a
        let merge = shown.merge
        let hasLines = merge.conflictLineCount(side) > 0
        let allTicked = merge.allConflictLinesTicked(side)
        return VStack(spacing: 0) {
            HStack(spacing: 8) {
                Toggle(isOn: Binding(
                    get: { allTicked },
                    set: { [session] ticked in session.setConflictTickedAll(ticked, side: side) })
                ) { EmptyView() }
                    .toggleStyle(.checkbox)
                    .labelsHidden()
                    .disabled(!hasLines || session.conflictBusy != nil)
                    .help(isA ? "Take every conflict line of A" : "Take every conflict line of B")
                SideBadge(side: side)
                PaneTitle(commit: isA ? document.aCommit : document.bCommit,
                          label: isA ? document.source.labels.a : document.source.labels.b, side: side)
                Spacer(minLength: 0)
            }
            .padding(.horizontal, 10)
            .frame(height: 34)
            Divider()
            ConflictLinePane(
                side: side, lines: isA ? document.aLines : document.bLines, shown: shown, sync: sync,
                onTickLines: { [session] ticked, lines in session.setConflictTicked(ticked, side: side, lines: lines) })
                .frame(maxHeight: .infinity)
        }
        // Both panes get half the card, whatever their titles' widths.
        .frame(maxWidth: .infinity)
    }
}

/// "A" or "B" in a square of the side's color.
private struct SideBadge: View {
    let side: ThreeWayMerge.Side

    var body: some View {
        let color = Color(nsColor: side == .a ? Palette.conflictA : Palette.conflictB)
        Text(side == .a ? "A" : "B")
            .font(.callout.weight(.bold))
            .foregroundStyle(color)
            .frame(width: 20, height: 20)
            .overlay(RoundedRectangle(cornerRadius: 4, style: .continuous).strokeBorder(color, lineWidth: 1.5))
            .accessibilityLabel(side == .a ? "Side A" : "Side B")
    }
}

/// "Commit f0e8205 on main"; a label that already starts with the hash (a replayed commit's "abc1234 subject") shows
/// as "Commit abc1234 subject".
private struct PaneTitle: View {
    let commit: String?
    let label: String
    let side: ThreeWayMerge.Side

    var body: some View {
        let color = Color(nsColor: side == .a ? Palette.conflictA : Palette.conflictB)
        HStack(spacing: 4) {
            if let commit, label.hasPrefix(commit) {
                Text("Commit \(label)")
            } else {
                if let commit { Text("Commit \(commit) on") }
                Text(label)
                    .fontWeight(.semibold)
                    .italic()
                    .foregroundStyle(color)
            }
        }
        .lineLimit(1)
        .truncationMode(.tail)
        .help(label)
    }
}

/// Output's card: its title, "conflict k of N" with ▲ ▼ (all three panes jump there), and the editable merge.
private struct ConflictOutputCard: View {
    let session: RepoSession
    let document: ConflictDocument
    let shown: ConflictMerge
    let sync: ScrollSync
    private var merge: ThreeWayMerge { shown.merge }

    var body: some View {
        let count = merge.conflictCount
        let current = min(document.current, max(0, count - 1))
        SectionCard(nil, contentPadding: 0) {
            VStack(spacing: 0) {
                // Never wider than the editor: the AI pair turns icon-only first, then "N unresolved" gives way.
                ViewThatFits(in: .horizontal) {
                    header(count: count, current: current, iconOnly: false)
                    header(count: count, current: current, iconOnly: true)
                }
                .padding(.horizontal, 12)
                .frame(height: 34)
                Divider()
                ConflictOutputView(
                    shown: shown, sync: sync,
                    isEditable: document.isUTF8,
                    onEdit: { [session] text, regions in session.editConflictOutput(text, regions: regions) })
                    .frame(maxHeight: .infinity)
            }
        }
    }

    /// Output's header line; `iconOnly` draws the AI pair as icons for a narrow panel.
    @ViewBuilder
    private func header(count: Int, current: Int, iconOnly: Bool) -> some View {
        HStack(spacing: 10) {
            Text("Output")
                .font(.body.weight(.semibold))
                .fixedSize()
            if merge.hasResolutions {
                Button {
                    session.resetConflict()
                    sync.jump(toConflict: 0)
                } label: {
                    Image(systemName: "arrow.counterclockwise")
                        .font(.subheadline.weight(.medium))
                }
                .buttonStyle(RowTextButtonStyle())
                .fixedSize()
                .disabled(session.conflictBusy != nil)
                .help("Drop every tick and edit: Output as loaded (the file is not changed)")
                .accessibilityLabel("Reset")
            }
            // Not an AI button: an applied suggestion can be taken back with AI features hidden.
            if session.canUndoAIResolutions {
                Button {
                    session.undoAIResolutions()
                } label: {
                    Image(systemName: "arrow.uturn.backward")
                        .font(.subheadline.weight(.medium))
                }
                .buttonStyle(RowTextButtonStyle())
                .fixedSize()
                .disabled(session.conflictBusy != nil)
                .help("Put back the Output as it was before the last AI Apply")
                .accessibilityLabel("Undo AI")
            }
            Spacer(minLength: 0)
            if count > 0 {
                // AI: opens the tab's chat on this conflict; nothing is written. An `.aiignore` match shows its
                // error in the chat (checked off the main actor), so only a file that is not UTF-8 disables it.
                AIHookButton(title: "Explain Conflict", systemImage: iconOnly ? "questionmark.bubble" : nil,
                             help: "Explain conflict \(current + 1) with AI",
                             unavailable: document.isUTF8 ? nil : "The file is not UTF-8",
                             seam: "explain-conflict", small: true, iconOnly: iconOnly) {
                    if let target = session.aiResolutionTarget() { session.explainConflictInChat(target) }
                }
                // AI (task 12.3): replaces only this conflict's Output, as a manual edit, once applied.
                AIHookButton(title: "Suggest Resolution", systemImage: "sparkles",
                             help: "Suggest a resolution of conflict \(current + 1) with AI",
                             unavailable: unavailableReason, seam: "resolve", small: true, iconOnly: iconOnly) {
                    if let target = session.aiResolutionTarget() { session.startAI(.resolution(target)) }
                }
                let requests = merge.unresolvedCount == 1 ? "1 request" : "\(merge.unresolvedCount) requests"
                AIHookButton(title: "Suggest All", systemImage: iconOnly ? "wand.and.stars" : nil,
                             help: "One request per region, \(requests)",
                             unavailable: merge.unresolvedCount == 0 ? "No conflict is left unresolved"
                                 : unavailableReason,
                             seam: "resolve-all", small: true, iconOnly: iconOnly) {
                    session.startAIBatch()
                }
            }
            if count > 0 {
                // One line that never widens the editor: "N unresolved" (and its gap) gives way after the AI labels.
                let counter = Text("conflict \(current + 1) of \(count)")
                    .monospacedDigit()
                    .lineLimit(1)
                    .layoutPriority(1)
                    .foregroundStyle(Color(nsColor: Palette.conflictA))
                ViewThatFits(in: .horizontal) {
                    HStack(spacing: 10) {
                        counter
                        if merge.unresolvedCount > 0 {
                            Text("\(merge.unresolvedCount) unresolved")
                                .font(.settingsCaption.monospacedDigit())
                                .lineLimit(1)
                                .foregroundStyle(Color(nsColor: Palette.conflictUnresolved))
                        }
                    }
                    counter
                }
                .layoutPriority(1)
                navigationButton("chevron.up", help: "Previous conflict", to: current - 1, count: count)
                navigationButton("chevron.down", help: "Next conflict", to: current + 1, count: count)
            } else {
                Text("No conflicts")
                    .foregroundStyle(.secondary)
            }
        }
    }

    /// Suggest Resolution and Suggest All need a file `.aiignore` does not exclude, an editable Output and a free
    /// editor.
    private var unavailableReason: String? {
        if document.aiIgnoreUnreadable { return "The .aiignore file can't be read" }
        if document.isAIIgnored { return "This file is excluded by .aiignore" }
        if !document.isUTF8 { return "Output is read-only: the file is not UTF-8" }
        if session.conflictBusy != nil { return "Wait for the save to finish" }
        return nil
    }

    private func navigationButton(_ systemImage: String, help: String, to k: Int, count: Int) -> some View {
        Button {
            session.showConflict(k)
            sync.jump(toConflict: k)
        } label: {
            Image(systemName: systemImage)
                .font(.system(size: 11, weight: .semibold))
                .foregroundStyle(.secondary)
        }
        .buttonStyle(RowIconButtonStyle())
        .disabled(k < 0 || k >= count)
        .help(help)
        .accessibilityLabel(help)
    }
}

/// Save with conflicts left unresolved: Save Output writes Output as shown and marks the file
/// resolved, Create Conflict Chunks writes git's conflict markers for the unresolved ones and leaves the file
/// conflicted, Cancel (Escape) changes nothing. No button is one Return away: both writes change the file.
struct ConflictSaveModal: View {
    let session: RepoSession

    var body: some View {
        ModalCard(title: "You have unresolved conflicts", subtitle: "How would you like to proceed?",
                  systemImage: "exclamationmark.triangle", width: 500, takesFocus: true) {
            EmptyView()
        } actions: {
            Button("Cancel") { session.cancelConflictSave() }
                .buttonStyle(RowTextButtonStyle(formRow: true))
                .keyboardShortcut(.cancelAction)
            Button("Create Conflict Chunks") { session.saveConflictChunks() }
                .buttonStyle(RowTextButtonStyle(formRow: true, prominent: true, destructive: true))
                .help("Write Git's conflict markers for the unresolved conflicts; the file stays conflicted")
            Button("Save Output") { session.saveConflictOutput() }
                .buttonStyle(RowTextButtonStyle(formRow: true, prominent: true))
                .help("Write the Output as shown (unresolved conflicts keep the base text) and mark the file resolved")
        }
    }
}

/// Leaving the conflict editor with unsaved ticks or edits (another file, graph row, ref or pull request, the close
/// button): Save runs the editor's Save (the save prompt follows when conflicts are left) and then leaves, Don't Save
/// drops them and leaves, Cancel (Escape) stays. No button is one Return away: Save writes the file, Don't Save loses
/// the choices. The file editor's unsaved text asks the same, worded for its text.
struct ConflictLeaveModal: View {
    let session: RepoSession
    let fileName: String

    var body: some View {
        // The prompt's own flag, not the live `editor.isDirty`: a compare may clear that while the prompt is up.
        let isEditor = session.conflictLeave?.isEditor == true
        ModalCard(title: "Save changes to `\(fileName)`?",
                  subtitle: isEditor ? "Your changes to this file will be lost if you don't save them."
                      : "Your conflict resolutions will be lost if you don't save them.",
                  systemImage: "exclamationmark.triangle", width: 460, takesFocus: true) {
            EmptyView()
        } actions: {
            Button("Cancel") { session.cancelConflictLeave() }
                .buttonStyle(RowTextButtonStyle(formRow: true))
                .keyboardShortcut(.cancelAction)
            Button("Don't Save") { session.leaveConflictDiscarding() }
                .buttonStyle(RowTextButtonStyle(formRow: true))
                .help(isEditor ? "Drop the changes, then go on" : "Drop the ticks and edits, then go on")
            Button("Save") { session.leaveConflictSaving() }
                .buttonStyle(RowTextButtonStyle(formRow: true, prominent: true))
                .help(isEditor ? "Save the file, then go on"
                    : "Save the Output (asks how when conflicts are left), then go on")
        }
    }
}

/// A conflict without a line merge: a file deleted on one side (keep it or delete it) or a binary file (take A or B). A
/// file over the size limit gets the same choice; its side is read when clicked.
private struct ConflictChooserCard: View {
    let session: RepoSession
    let document: ConflictDocument

    var body: some View {
        let labels = document.source.labels
        let isBusy = session.conflictBusy != nil
        switch document.source.content {
        case .modifyDelete(_, let a, let b):
            SectionCard("Deleted on one side", systemImage: "trash.slash") {
                VStack(alignment: .leading, spacing: 10) {
                    Text(Self.modifyDeleteText(hasA: a != nil, hasB: b != nil, labels: labels))
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                    HStack(spacing: 8) {
                        Button("Keep File") {
                            session.resolveConflict(keeping: a ?? b, title: "Keeping…")
                        }
                        .buttonStyle(RowTextButtonStyle(formRow: true, prominent: true))
                        .disabled(isBusy || (a == nil && b == nil))
                        Button("Delete File") {
                            session.resolveConflict(keeping: nil, title: "Deleting…")
                        }
                        .buttonStyle(RowTextButtonStyle(formRow: true))
                        .disabled(isBusy)
                        if let busy = session.conflictBusy {
                            Text(busy).foregroundStyle(.secondary)
                        }
                    }
                }
                // Fills panel2 like the panes it stands in for.
                .frame(maxHeight: .infinity, alignment: .topLeading)
            }
        case .binary(_, let a, let b):
            SectionCard("Binary file", systemImage: "doc.zipper") {
                VStack(alignment: .leading, spacing: 10) {
                    Text("Histq cannot merge binary files line by line. Keep one side's version.")
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                    HStack(spacing: 8) {
                        Button("Take A (\(labels.a))") { session.resolveConflict(keeping: a, title: "Saving…") }
                            .buttonStyle(RowTextButtonStyle(formRow: true))
                        Button("Take B (\(labels.b))") { session.resolveConflict(keeping: b, title: "Saving…") }
                            .buttonStyle(RowTextButtonStyle(formRow: true))
                    }
                    .disabled(isBusy)
                }
                .frame(maxHeight: .infinity, alignment: .topLeading)
            }
        case .tooLarge(let size, let stages) where !stages.contains(2) || !stages.contains(3):
            // Deleted on one side: Keep File reads the side that has it.
            let hasA = stages.contains(2)
            let hasB = stages.contains(3)
            SectionCard("Deleted on one side", systemImage: "trash.slash") {
                VStack(alignment: .leading, spacing: 10) {
                    Text(Self.tooLargeText(size) + " " + Self.modifyDeleteText(hasA: hasA, hasB: hasB, labels: labels))
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                    HStack(spacing: 8) {
                        Button("Keep File") {
                            session.resolveConflict(keepingStage: hasA ? 2 : 3, title: "Keeping…")
                        }
                        .buttonStyle(RowTextButtonStyle(formRow: true, prominent: true))
                        .disabled(isBusy || (!hasA && !hasB))
                        Button("Delete File") {
                            session.resolveConflict(keeping: nil, title: "Deleting…")
                        }
                        .buttonStyle(RowTextButtonStyle(formRow: true))
                        .disabled(isBusy)
                        mergeToolButton(isBusy: isBusy)
                        if let busy = session.conflictBusy {
                            Text(busy).foregroundStyle(.secondary)
                        }
                    }
                }
                .frame(maxHeight: .infinity, alignment: .topLeading)
            }
        case .tooLarge(let size, _):
            SectionCard("Large file", systemImage: "doc.badge.ellipsis") {
                VStack(alignment: .leading, spacing: 10) {
                    Text(Self.tooLargeText(size) + " Keep one side's version, or merge it in the external merge tool.")
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                    HStack(spacing: 8) {
                        Button("Take A (\(labels.a))") {
                            session.resolveConflict(keepingStage: 2, title: "Saving…")
                        }
                        .buttonStyle(RowTextButtonStyle(formRow: true))
                        Button("Take B (\(labels.b))") {
                            session.resolveConflict(keepingStage: 3, title: "Saving…")
                        }
                        .buttonStyle(RowTextButtonStyle(formRow: true))
                        mergeToolButton(isBusy: isBusy)
                        if let busy = session.conflictBusy {
                            Text(busy).foregroundStyle(.secondary)
                        }
                    }
                    .disabled(isBusy)
                }
                .frame(maxHeight: .infinity, alignment: .topLeading)
            }
        case .text:
            EmptyView()
        }
    }

    /// "Open in external merge tool", as in the header card.
    private func mergeToolButton(isBusy: Bool) -> some View {
        Button("Open in external merge tool") { session.openMergeTool() }
            .buttonStyle(RowTextButtonStyle(formRow: true))
            .disabled(isBusy)
            .help("Runs git mergetool on this file (the tool set in Settings, else git's merge.tool)")
    }

    /// Why a file over the size limit has no line merge.
    private static func tooLargeText(_ size: Int) -> String {
        let limit = ByteCountFormatter.string(fromByteCount: Int64(RepoSession.fileSizeLimit), countStyle: .file)
        return "This file is too large to merge here (\(ByteCountFormatter.string(fromByteCount: Int64(size), countStyle: .file)), "
            + "over the \(limit) limit)."
    }

    /// Which side changed the file and which deleted it ("main modified it; feature deleted it").
    private static func modifyDeleteText(hasA: Bool, hasB: Bool, labels: ConflictLabels) -> String {
        switch (hasA, hasB) {
        case (true, false): "\(labels.a) changed this file; \(labels.b) deleted it. Keep it with \(labels.a)'s changes, or delete it."
        case (false, true): "\(labels.a) deleted this file; \(labels.b) changed it. Keep it with \(labels.b)'s changes, or delete it."
        default: "Both sides deleted or renamed this file."
        }
    }
}

/// The editor's skeleton: panes A and B in one card (a header with a checkbox and a title, then numbered lines) over
/// Output.
private struct ConflictPlaceholder: View {
    var body: some View {
        VStack(spacing: SectionCardMetrics.spacing) {
            SectionCard(nil, contentPadding: 0) {
                HStack(spacing: 0) {
                    paneSkeleton(titleWidth: 140)
                    Divider()
                    paneSkeleton(titleWidth: 150)
                }
            }
            .frame(maxHeight: .infinity)
            SectionCard(nil, contentPadding: 0) {
                VStack(alignment: .leading, spacing: 0) {
                    HStack(spacing: 10) {
                        SkeletonLine(width: 52, height: 12)
                        Spacer(minLength: 8)
                        SkeletonLine(width: 96, height: 11)
                    }
                    .padding(.horizontal, 12)
                    .frame(height: 34)
                    Divider()
                    lines([0.4, 0.45, 0.42, 0.5, 0.38, 0.44, 0.47, 0.41])
                }
            }
            .frame(maxHeight: .infinity, alignment: .top)
        }
    }

    private func paneSkeleton(titleWidth: CGFloat) -> some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 8) {
                SkeletonLine(width: 14, height: 14)
                SkeletonLine(width: 20, height: 20)
                SkeletonLine(width: titleWidth, height: 11)
            }
            .padding(.horizontal, 10)
            .frame(height: 34)
            Divider()
            lines([0.55, 0.6, 0.5, 0.62, 0.58, 0.52, 0.6, 0.48])
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
    }

    private func lines(_ widths: [CGFloat]) -> some View {
        VStack(alignment: .leading, spacing: 0) {
            ForEach(widths.indices, id: \.self) { index in
                HStack(spacing: 10) {
                    SkeletonLine(width: 20, height: 9)
                    SkeletonLine(fraction: widths[index], height: 10)
                }
                .padding(.horizontal, 12)
                .frame(height: ConflictLayout.lineHeight)
            }
        }
        .padding(.vertical, 4)
        .frame(maxHeight: .infinity, alignment: .top)
    }
}
