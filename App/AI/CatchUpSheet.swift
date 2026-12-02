// Catch Up's card (`ModalHost`): the branches and authors of the candidate commits (all checked by default), what the
// filters keep (commits, files, lines, about how many tokens) and Summarize, which sends the list to the tab's AI chat
// (`RepoSession.catchUpInChat`). It opens on the click with a same-shape placeholder; the content shows once the first
// build (`CatchUpRequest`) finished.
import HistqCore
import SwiftUI

struct CatchUpSheet: View {
    let session: RepoSession
    let request: CatchUpRequest
    let onClose: () -> Void
    /// The content showed: logged once.
    @State private var contentLogged = false
    /// The AI may run git reads in the chat: each one resends the list too.
    @AppStorage(PrefKey.aiChatReadsRepository.rawValue, store: Preferences.defaults) private var readsRepository = true

    private static let detail = "ai catch-up"
    /// Each list's height, loaded or not, so a repo with many branches scrolls and the placeholder has the same shape.
    private static let listHeight: CGFloat = 160

    private var setup: AISetup { .shared }

    var body: some View {
        let ready = setup.isReady
        ModalCard(title: "Catch Up", systemImage: "sparkles", width: 560, takesFocus: true) {
            VStack(alignment: .leading, spacing: SectionCardMetrics.spacing) {
                HStack(alignment: .top, spacing: SectionCardMetrics.spacing) {
                    branchesCard
                    authorsCard
                }
                summary
                VStack(alignment: .leading, spacing: 2) {
                    if !ready {
                        Text(AISetup.setUpHint)
                    }
                    Text("Hidden branches are not included.")
                    Text(readsRepository
                         ? "Follow-up questions and each git read the AI makes resend this list; they are not counted here."
                         : "Follow-up questions resend this list; they are not counted here.")
                }
                .font(.settingsCaption)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
            }
            .padding(.horizontal, ModalFooterMetrics.trailingPadding)
        } actions: {
            Button("Cancel", action: onClose)
                .buttonStyle(RowTextButtonStyle(formRow: true))
                .keyboardShortcut(.cancelAction)
            Button(request.overThreshold ? "Send Anyway" : "Summarize") { session.catchUpInChat() }
                .buttonStyle(RowTextButtonStyle(formRow: true, prominent: true))
                .keyboardShortcut(.defaultAction)
                .disabled(!request.canSend || !ready)
                .help(ready ? "Send this list to the AI chat and summarize it" : AISetup.setUpHint)
        }
        .onAppear {
            UITiming.placeholder(Self.detail)
            if request.loaded { logContent() }
        }
        .onChange(of: request.loaded) { _, loaded in
            if loaded { logContent() }
        }
        #if DEBUG
        // `-HistqAI catch-up`: presses the primary button once it can send, after logging what it sends.
        .task(id: request.canSend && ready) {
            guard request.canSend, ready, let context = request.context, AIStub.takeSeam("catch-up") else { return }
            AIStub.log("catch-up commits=\(request.included) bytes=\(context.text.utf8.count) "
                + "tokens=\(request.estimatedTokens)")
            session.catchUpInChat()
        }
        #endif
    }

    private func logContent() {
        guard !contentLogged else { return }
        contentLogged = true
        UITiming.content(Self.detail)
    }

    // MARK: Lists

    private var branchesCard: some View {
        listCard("Branches", systemImage: "lucide-git-branch", count: request.branches.count,
                 checkAll: request.checkAllBranches) {
            ForEach(request.branches, id: \.refName) { tip in
                Toggle(isOn: Binding(get: { request.isChecked(branch: tip.refName) },
                                     set: { _ in request.toggleBranch(tip.refName) })) {
                    // Plain text: branch names are repo content.
                    Text(verbatim: tip.name)
                        .foregroundStyle(tip.refName.hasPrefix("refs/remotes/") ? .secondary : .primary)
                        .lineLimit(1)
                        .truncationMode(.middle)
                }
                .toggleStyle(.checkbox)
                .help(tip.name)
            }
        }
    }

    private var authorsCard: some View {
        listCard("Authors", systemImage: "person.2", count: request.authors.count,
                 checkAll: request.checkAllAuthors) {
            ForEach(request.authors, id: \.key) { author in
                Toggle(isOn: Binding(get: { request.isChecked(author: author.key) },
                                     set: { _ in request.toggleAuthor(author.key) })) {
                    HStack(spacing: 6) {
                        Text(verbatim: author.name)
                            .lineLimit(1)
                            .truncationMode(.tail)
                        Spacer(minLength: 4)
                        Text(author.count.formatted())
                            .foregroundStyle(.secondary)
                            .monospacedDigit()
                    }
                }
                .toggleStyle(.checkbox)
                .help(author.email)
            }
        }
    }

    /// A titled card with All / None and a scrolling list of `rows`, `listHeight` tall; until the first build
    /// finished, the same card with an empty body.
    private func listCard<Rows: View>(
        _ title: String, systemImage: String, count: Int, checkAll: @escaping @MainActor (Bool) -> Void,
        @ViewBuilder rows: @escaping () -> Rows
    ) -> some View {
        SectionCard(title, systemImage: systemImage, count: request.loaded ? count : nil,
                    countIsLoading: !request.loaded) {
            Group {
                if request.loaded {
                    ScrollView {
                        LazyVStack(alignment: .leading, spacing: 4) {
                            rows()
                        }
                        .frame(maxWidth: .infinity, alignment: .leading)
                    }
                } else {
                    Color.clear
                }
            }
            .frame(height: Self.listHeight)
        } accessory: {
            HStack(spacing: 2) {
                Button("All") { checkAll(true) }
                    .buttonStyle(RowTextButtonStyle(compact: true))
                Button("None") { checkAll(false) }
                    .buttonStyle(RowTextButtonStyle(compact: true))
            }
            .disabled(!request.loaded || count == 0)
        }
        .frame(maxWidth: .infinity)
    }

    // MARK: Summary

    /// What the filters keep, or why nothing can be sent; dimmed while a filter change rebuilds it. Until the first
    /// build finished, a placeholder line and a spinner that shows after `DelayedSpinner.delay`.
    @ViewBuilder private var summary: some View {
        VStack(alignment: .leading, spacing: 4) {
            if let error = request.error {
                ErrorText(message: error)
            } else if let context = request.context, request.loaded {
                if context.included == 0 {
                    Text("No commit matches these branches and authors.")
                        .foregroundStyle(.secondary)
                } else {
                    Text(Self.summary(context, tokens: request.estimatedTokens))
                        .monospacedDigit()
                    if request.included < request.total {
                        Text("Summarizing the newest \(request.included.formatted()) of "
                            + "\(request.total.formatted()) commits.")
                            .foregroundStyle(.secondary)
                    }
                    if request.overThreshold {
                        Label {
                            Text("About \(request.estimatedTokens.formatted()) tokens, above your warning level of "
                                + "\(Self.warnTokens.formatted()) (Settings › AI › Chat).")
                        } icon: {
                            Image(systemName: "exclamationmark.triangle")
                                .foregroundStyle(Palette.conflictTone)
                        }
                        .foregroundStyle(Palette.conflictTone)
                    }
                }
            } else {
                HStack(spacing: 8) {
                    DelayedSpinner(detail: Self.detail)
                    SkeletonLine(fraction: 0.6, height: 12)
                }
            }
        }
        .opacity(request.loaded && request.building ? 0.5 : 1)
        .fixedSize(horizontal: false, vertical: true)
        .frame(maxWidth: .infinity, alignment: .leading)
    }

    private static var warnTokens: Int {
        Preferences.defaults.integer(forKey: PrefKey.aiCatchUpWarnTokens.rawValue)
    }

    /// "12 commits · 40 files · +1,200 −300 · about 9,000 tokens".
    private static func summary(_ context: AIPrompts.CatchUpContext, tokens: Int) -> String {
        func count(_ value: Int, _ noun: String) -> String {
            "\(value.formatted()) \(noun)\(value == 1 ? "" : "s")"
        }
        return [
            count(context.included, "commit"), count(context.files, "file"),
            "+\(context.added.formatted()) −\(context.deleted.formatted())", "about \(tokens.formatted()) tokens",
        ].joined(separator: " · ")
    }
}
