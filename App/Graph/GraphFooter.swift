// The row under the commit graph, in the graph's card: the author picker (with its clear button) leading, the
// "N hidden · Show All" chip trailing. It shows only while it has something to say: branches hidden or soloed, an
// author filtered, or the picker open (`GraphFooter.isShown`).
import SwiftUI

/// The graph card's footer: a hairline on top, then the author picker, a clear button while an author is filtered, and
/// `GraphVisibilityChip`. Shown while `isShown(_:)` holds.
struct GraphFooter: View {
    let session: RepoSession

    /// The footer shows: branches hidden or soloed, an author filtered, or the author picker open (the popover keeps
    /// its anchor while open).
    static func isShown(_ session: RepoSession) -> Bool {
        let filter = session.authorFilter
        return session.hiddenCount > 0 || session.isSoloActive || filter.author != nil || filter.isPickerOpen
    }

    var body: some View {
        let filter = session.authorFilter
        HStack(spacing: 6) {
            FilterCapsulePicker(
                label: "Author",
                selection: Binding(get: { filter.author?.id ?? "" }, set: { filter.select(id: $0) }),
                items: [""] + (filter.authors?.map(\.id) ?? [filter.author?.id].compactMap(\.self)),
                title: { id in id.isEmpty ? "All Authors" : filter.author(id: id)?.name ?? id },
                isOpen: Binding(get: { filter.isPickerOpen },
                                set: { $0 ? filter.openPicker() : (filter.isPickerOpen = false) }),
                rowTitle: { id in
                    if id.isEmpty { return "All Authors" }
                    guard let author = filter.author(id: id) else { return id }
                    return author.email.isEmpty ? author.name : "\(author.name) <\(author.email)>"
                },
                loadingText: filter.didListFail ? "The authors could not be read"
                    : filter.authors == nil ? "Loading authors…" : nil,
                systemImage: "person")
            if filter.author != nil {
                Button { filter.clear() } label: {
                    Image(systemName: "xmark")
                        .font(.system(size: 11, weight: .semibold))
                        .foregroundStyle(.secondary)
                }
                .buttonStyle(RowIconButtonStyle())
                .padding(.horizontal, 4)
                .help("Clear Author Filter")
                .accessibilityLabel("Clear Author Filter")
            }
            Spacer(minLength: 8)
            GraphVisibilityChip(session: session)
        }
        .padding(8)
        .frame(maxWidth: .infinity)
        .overlay(alignment: .top) { Rectangle().fill(Color(nsColor: .separatorColor)).frame(height: 1) }
    }
}

/// At the trailing end of `GraphFooter` while branches are left out: "2 hidden · Show All", "Solo · Show All" or
/// both; a click shows every branch (`RepoSession.showAll`).
struct GraphVisibilityChip: View {
    let session: RepoSession

    var body: some View {
        let hidden = session.hiddenCount
        if hidden > 0 || session.isSoloActive {
            let summary = [hidden > 0 ? "\(hidden) hidden" : nil, session.isSoloActive ? "Solo" : nil]
                .compactMap(\.self).joined(separator: " · ")
            Button { session.showAll() } label: {
                Text("\(summary) · \(Text("Show All").foregroundStyle(Color.accentColor))")
                    .font(.caption)
            }
            .buttonStyle(RaisedButtonStyle(height: 22, horizontalPadding: 10))
            .help("Show every branch in the graph")
        }
    }
}
