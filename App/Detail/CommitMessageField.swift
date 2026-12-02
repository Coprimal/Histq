import AppKit
import SwiftUI

/// A commit message input (the Commit box and Edit Message: summary and description): one line tall while the text
/// fits, growing with line breaks and wrapped lines up to `maxLines`, then it scrolls; the scroller shows only then, at
/// the field's right edge.
struct CommitMessageField: View {
    let placeholder: String
    @Binding var text: String
    let maxLines: Int
    var focus: FocusState<Bool>.Binding

    /// The editor's inset on the left only (none on the right, so the scroller sits at the edge) and 6 pt above and
    /// below (a one-line field as tall as a `.settings` field); the text view adds its 5 pt line padding on each side.
    private static let leadingMargin: CGFloat = 6
    private static let linePadding: CGFloat = 5
    private static let verticalInset: CGFloat = 6

    /// The whole text's height and the shown (at most `maxLines`) height: the scroller shows only past `maxLines`.
    @State private var fullHeight: CGFloat = 0
    @State private var shownHeight: CGFloat = 0

    var body: some View {
        // A hidden copy of the text, as wide and inset as the editor's, sets the height (1 to `maxLines` lines); a
        // trailing line break or an empty field still counts a line. A second, unlimited copy tells whether it
        // overflows.
        sizingText
            .lineLimit(maxLines)
            // Its own height even in a stack short of room (the WIP column's cards).
            .fixedSize(horizontal: false, vertical: true)
            .onGeometryChange(for: CGFloat.self, of: \.size.height) { shownHeight = $0 }
            .background(alignment: .top) {
                sizingText
                    .fixedSize(horizontal: false, vertical: true)
                    .onGeometryChange(for: CGFloat.self, of: \.size.height) { fullHeight = $0 }
            }
            .overlay {
                TextEditor(text: $text)
                    .font(.body)
                    .scrollIndicators(fullHeight > shownHeight + 1 ? .automatic : .never)
                    .accessibilityLabel(placeholder)
                    .focused(focus)
                    // Tab and Shift-Tab move on, as in a one-line field, instead of typing a tab.
                    .onKeyPress(keys: [.tab, KeyEquivalent("\u{19}")], phases: .down) { press in
                        if press.modifiers.contains(.shift) || press.key == KeyEquivalent("\u{19}") {
                            NSApp.keyWindow?.selectPreviousKeyView(nil)
                        } else {
                            NSApp.keyWindow?.selectNextKeyView(nil)
                        }
                        return .handled
                    }
                    .padding(.leading, Self.leadingMargin)
                    .settingsTextEditor(verticalInset: Self.verticalInset, horizontalInset: 0)
                    .overlay(alignment: .topLeading) {
                        if text.isEmpty {
                            Text(placeholder)
                                .foregroundStyle(.tertiary)
                                .padding(.leading, Self.leadingMargin + Self.linePadding)
                                .padding(.vertical, Self.verticalInset)
                                .allowsHitTesting(false)
                        }
                    }
            }
    }

    private var sizingText: some View {
        Text(text.isEmpty || text.hasSuffix("\n") ? text + " " : text)
            .font(.body)
            .padding(.leading, Self.leadingMargin + Self.linePadding)
            .padding(.trailing, Self.linePadding)
            .padding(.vertical, Self.verticalInset)
            .frame(maxWidth: .infinity, alignment: .leading)
            .hidden()
    }
}

/// How tall the commit message fields grow before they scroll.
enum CommitMessageMetrics {
    static let summaryLines = 3
    static let descriptionLines = 8
}

/// The characters left of the summary's 72: counts down as the summary grows, below 0 in the warning color.
struct CommitSummaryCounter: View {
    let summary: String

    static let limit = 72

    var body: some View {
        let left = Self.limit - summary.count
        Text("\(left)")
            .font(.settingsCaption)
            .monospacedDigit()
            .foregroundStyle(left < 0 ? Color(nsColor: Palette.graphLanes[1]) : .secondary)
            .help("Keep the summary within \(Self.limit) characters")
    }
}
