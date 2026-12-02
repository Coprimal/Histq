// The footer's Activity log: the outcomes of the selected tab's operations (`RepoSession.activity`), newest first,
// under the ones still running. Each row: the outcome's mark (green success, orange warning, red failure), its title,
// its detail and, for a failure, git's message, then the time in Settings' date format. Read-only; Escape, Close or a
// click on the scrim closes it. The log lives in memory for the tab's life.
import SwiftUI

struct ActivityLogModal: View {
    let session: RepoSession
    let onClose: () -> Void
    @AppStorage(PrefKey.dateFormat.rawValue, store: Preferences.defaults) private var dateFormat = "MM/dd/yy @ HH:mm"
    @Environment(\.modalAvailableHeight) private var availableHeight

    var body: some View {
        ModalCard(title: "Activity Log", subtitle: session.url.lastPathComponent, systemImage: "list.bullet.rectangle",
                  width: 600, takesFocus: true) {
            list
        } actions: {
            Button("Close", action: onClose)
                .buttonStyle(RowTextButtonStyle(formRow: true, prominent: true))
                .keyboardShortcut(.cancelAction)
        }
    }

    /// Tall enough for a dozen rows, never taller than the window leaves (the header and the buttons aside).
    private var listHeight: CGFloat {
        min(440, max(160, (availableHeight ?? 640) - 170))
    }

    private var list: some View {
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: Locale.current.identifier)
        formatter.dateFormat = dateFormat
        return ScrollView {
            if session.running.isEmpty && session.activity.isEmpty {
                Text("No activity yet. The outcomes of this tab's operations (fetch, pull, push, commit…) show here.")
                    .font(.settingsCaption)
                    .foregroundStyle(.secondary)
                    .multilineTextAlignment(.center)
                    .padding(24)
                    .frame(maxWidth: .infinity, minHeight: listHeight - 2 * PanelContainerMetrics.padding)
            } else {
                LazyVStack(alignment: .leading, spacing: 2) {
                    ForEach(session.running) { operation in
                        RunningRow(title: operation.title)
                    }
                    ForEach(session.activity) { entry in
                        ActivityRow(entry: entry, date: formatter.string(from: entry.date))
                    }
                }
                .padding(PanelContainerMetrics.padding)
            }
        }
        .scrollContentBackground(.hidden)
        .frame(maxWidth: .infinity)
        .frame(height: listHeight)
        .clipShape(RoundedRectangle(cornerRadius: SettingsMetrics.cardRadius, style: .continuous))
        .modifier(GlassCard(cornerRadius: SettingsMetrics.cardRadius))
    }
}

/// An operation still running: a spinner in the mark's place.
private struct RunningRow: View {
    let title: String

    var body: some View {
        HStack(alignment: .firstTextBaseline, spacing: 10) {
            ProgressView()
                .controlSize(.mini)
                .frame(width: 16)
            Text(title)
                .lineLimit(2)
            Spacer(minLength: 8)
            Text("Running")
                .font(.callout)
                .foregroundStyle(.secondary)
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 6)
        .accessibilityElement(children: .combine)
    }
}

/// An outcome: its mark, title, detail and git's message, and its time.
private struct ActivityRow: View {
    let entry: ActivityEntry
    let date: String
    @State private var hovered = false

    var body: some View {
        // The toast's colors: green for a success, orange for a warning, red for a failure.
        let lane = switch entry.kind { case .success: 2; case .warning: 1; case .failure: 6 }
        HStack(alignment: .firstTextBaseline, spacing: 10) {
            Image(systemName: entry.kind == .success ? "checkmark.circle.fill" : "exclamationmark.triangle.fill")
                .foregroundStyle(Color(nsColor: Palette.graphLanes[lane]))
                .frame(width: 16)
                .accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 2) {
                Text(entry.title)
                    .lineLimit(2)
                if let detail = entry.detail {
                    Text(detail)
                        .font(.settingsCaption)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
                if let message = entry.message, entry.kind == .failure {
                    Text(message)
                        .font(.settingsCaption.monospaced())
                        .foregroundStyle(.secondary)
                        .lineLimit(6)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
            .textSelection(.enabled)
            .frame(maxWidth: .infinity, alignment: .leading)
            Text(date)
                .font(.callout.monospacedDigit())
                .foregroundStyle(.secondary)
                .lineLimit(1)
                .fixedSize()
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 6)
        .background(RoundedRectangle(cornerRadius: 10, style: .continuous).fill(hovered ? Palette.hoverFill : .clear))
        .onHover { hovered = $0 }
        .accessibilityElement(children: .combine)
    }
}
