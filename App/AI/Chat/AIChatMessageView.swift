// One line of the AI chat (structure from Dblore's `AIMessageView`): the user's text in a bubble on the right, the
// assistant's on the left, an error in the error tone. The assistant's text is inline Markdown with links stripped
// (`AIResultSheet.markdown`); fenced code blocks are split out into a monospaced box that scrolls sideways, with a
// Copy button. The user's, a tool's and an error's text are shown verbatim: they hold repository names and git's
// messages, which must never turn into Markdown. A settings tool call shows as a card (`AIChatSettingCard`) of catalog
// text only.
import AppKit
import HistqCore
import SwiftUI

struct AIChatMessageView: View {
    let entry: AIChatEntry
    /// The chat a setting card's Apply / Cancel act on.
    let model: AIChatModel
    /// Called when the "Thinking…" placeholder appears (the turn's timing log).
    var onThinking: () -> Void = {}
    /// A setting card's Show / Open in Settings: the row's Settings location.
    var onShowSetting: (SettingsSearchItem) -> Void = { _ in }

    private var isUser: Bool { entry.role == .user }

    var body: some View {
        if entry.role == .tool, let call = entry.toolCall {
            if AIChatSettingCard.shows(entry, call) {
                AIChatSettingCard(entry: entry, call: call, model: model, onShowSetting: onShowSetting)
            } else {
                AIChatToolRow(entry: entry, call: call)
            }
        } else if entry.role == .tool {
            Text(verbatim: entry.text)
                .font(.callout)
                .foregroundStyle(.secondary)
                .textSelection(.enabled)
                .frame(maxWidth: .infinity, alignment: .leading)
        } else {
            HStack(spacing: 0) {
                if isUser { Spacer(minLength: 32) }
                bubble
                if !isUser { Spacer(minLength: 32) }
            }
            .frame(maxWidth: .infinity, alignment: isUser ? .trailing : .leading)
        }
    }

    private var bubble: some View {
        content
            .padding(.horizontal, 10)
            .padding(.vertical, 8)
            .background(RoundedRectangle(cornerRadius: 12, style: .continuous)
                .fill(isUser ? Palette.inputSurface : Palette.bgCard))
            .overlay {
                if !isUser || entry.isError {
                    RoundedRectangle(cornerRadius: 12, style: .continuous)
                        .strokeBorder(entry.isError ? AIChatMetrics.errorTone.opacity(0.6) : Palette.surfaceBorder)
                }
            }
    }

    @ViewBuilder
    private var content: some View {
        if entry.isError {
            Label {
                Text(verbatim: entry.text)
            } icon: {
                Image(systemName: "exclamationmark.triangle.fill")
            }
            .foregroundStyle(AIChatMetrics.errorTone)
            .fixedSize(horizontal: false, vertical: true)
            .textSelection(.enabled)
        } else if isUser {
            Text(verbatim: entry.text)
                .fixedSize(horizontal: false, vertical: true)
                .textSelection(.enabled)
        } else if entry.text.allSatisfy(\.isWhitespace) {
            // The model's turn drops an answer that is still blank when it ends, so this shows only while it streams.
            Text("Thinking…")
                .foregroundStyle(.secondary)
                .onAppear(perform: onThinking)
        } else {
            VStack(alignment: .leading, spacing: 8) {
                ForEach(Array(AIChatSegment.split(entry.text).enumerated()), id: \.offset) { _, segment in
                    switch segment {
                    case .text(let text): AIChatMarkdownText(text: text)
                    case .code(let language, let code): AIChatCodeBlock(language: language, code: code)
                    }
                }
            }
        }
    }
}

private enum AIChatMetrics {
    /// The tone of `ErrorText`.
    static let errorTone = Color(nsColor: Palette.graphLanes[6])
}

/// A read-only git tool the model ran: one line, "Ran git log -S foo · 3 commits" (or "git_blame failed: …"), that
/// expands on click to the saved output. The call's arguments are model output: shown verbatim, never as Markdown.
private struct AIChatToolRow: View {
    let entry: AIChatEntry
    let call: AIToolCall
    @State private var expanded = false

    var body: some View {
        let title = Self.title(entry, call)
        let output = entry.toolOutput ?? ""
        VStack(alignment: .leading, spacing: 6) {
            Button {
                expanded.toggle()
            } label: {
                HStack(spacing: 6) {
                    Image(systemName: "chevron.right")
                        .font(.system(size: 10, weight: .bold))
                        .rotationEffect(.degrees(expanded ? 90 : 0))
                        .frame(width: 12)
                        .opacity(output.isEmpty ? 0 : 1)
                    Text(verbatim: title)
                        .lineLimit(1)
                        .truncationMode(.middle)
                }
                .font(.callout)
                .foregroundStyle(entry.isError ? AnyShapeStyle(AIChatMetrics.errorTone) : AnyShapeStyle(.secondary))
                .frame(maxWidth: .infinity, alignment: .leading)
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .disabled(output.isEmpty)
            .help(title)
            .accessibilityLabel(title)
            .accessibilityValue(expanded ? "Expanded" : "Collapsed")
            if expanded, !output.isEmpty {
                AIChatToolOutput(output: output)
            }
        }
    }

    /// "Ran git log -S foo · 3 commits"; a failed call: "git_blame failed: " and the first line of its error. One line.
    private static func title(_ entry: AIChatEntry, _ call: AIToolCall) -> String {
        let title: String
        if entry.isError {
            let reason = (entry.toolOutput ?? "").split(separator: "\n").first.map(String.init) ?? ""
            title = reason.isEmpty ? entry.text : entry.text + ": " + reason
        } else if call.name == "get_settings" {
            title = "Read settings"
        } else {
            let summary = entry.text.range(of: " · ").map { String(entry.text[$0.lowerBound...]) } ?? ""
            title = (["Ran", displayName(call.name)] + arguments(call)).joined(separator: " ") + summary
        }
        return title.components(separatedBy: .newlines).joined(separator: " ")
    }

    private static func displayName(_ name: String) -> String {
        name == "read_file" ? "read file" : name.replacingOccurrences(of: "git_", with: "git ")
    }

    /// The call's key arguments, git-style: `-S foo`, a revision, `from..to`, a path, `-L 3,9`.
    private static func arguments(_ call: AIToolCall) -> [String] {
        guard let input = try? JSONDecoder().decode([String: JSONValue].self, from: Data(call.inputJSON.utf8)) else {
            return []
        }
        func value(_ key: String) -> String? {
            switch input[key] {
            case .string(let text)?: text.contains(" ") ? "\"\(text)\"" : text
            case .int(let number)?: String(number)
            default: nil
            }
        }
        func flag(_ name: String, _ key: String) -> String? { value(key).map { "\(name) \($0)" } }
        let lines: String? = value("start_line") == nil && value("end_line") == nil
            ? nil : "-L \(value("start_line") ?? ""),\(value("end_line") ?? "")"
        let parts: [String?] = switch call.name {
        case "git_log": [flag("-S", "search"), flag("-G", "regex"), flag("-n", "max_count"), value("revision"),
                         value("path")]
        case "git_diff": [value("from").map { from in value("to").map { "\(from)..\($0)" } ?? from }, value("path")]
        case "git_blame", "read_file": [lines, value("revision"), value("path")]
        case "git_grep": [input["fixed_strings"] == .bool(true) ? "-F" : nil, value("pattern"), value("revision"),
                          value("path")]
        default: [value("revision"), value("path")]
        }
        return parts.compactMap { $0 }
    }
}

/// A settings tool call that went through (`propose_setting_change`, `show_setting`): the setting's title and Settings
/// path, and for a proposal waiting for the user the change "Regular → Compact" with Apply / Cancel. Every text comes
/// from `AISettingsCatalog` (the call's arguments only pick the row; a value the catalog no longer allows makes the
/// card "Can't be applied any more"), so no model text reaches it. A locked row shows a lock and Open in Settings.
private struct AIChatSettingCard: View {
    let entry: AIChatEntry
    let call: AIToolCall
    let model: AIChatModel
    let onShowSetting: (SettingsSearchItem) -> Void

    /// A successful settings call other than `get_settings` (a tool row "Read settings").
    static func shows(_ entry: AIChatEntry, _ call: AIToolCall) -> Bool {
        AISettingsTools.isSettingsTool(call.name) && call.name != "get_settings" && !entry.isError
    }

    private enum Status {
        case pending(current: String, new: String)
        case applied, cancelled, alreadySet, unavailable, locked
        /// `show_setting` on a changeable row, with its current value.
        case shown(current: String?)
    }

    var body: some View {
        // Observed: a preference change redraws the card with its current value.
        let _ = AISettingsCatalog.revision.value
        let arguments = Self.arguments(call)
        let row = arguments.setting.flatMap(AISettingsCatalog.row)
        let status = status(row: row, value: arguments.value)
        VStack(alignment: .leading, spacing: 8) {
            header(row: row, status: status)
            line(status)
            if let row { buttons(id: row.id, status: status) }
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 8)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(RoundedRectangle(cornerRadius: 12, style: .continuous).fill(Palette.bgCard))
        .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).strokeBorder(Palette.surfaceBorder))
    }

    private func status(row: AISettingsCatalog.Row?, value: String?) -> Status {
        guard let row else { return .unavailable }
        if row.descriptor.locked { return .locked }
        let current = row.read.map { row.label($0()) }
        switch entry.settingState {
        case .proposed?:
            guard !model.failedSettings.contains(entry.id), let current, let value,
                  let new = AISettingsCatalog.label(row.id, value: value)
            else { return .unavailable }
            return .pending(current: current, new: new)
        case .applied?: return .applied
        case .cancelled?: return .cancelled
        case .shown?, nil:
            if call.name == "propose_setting_change" {
                return entry.toolOutput == AISettingsTools.alreadySet ? .alreadySet : .unavailable
            }
            return .shown(current: current)
        }
    }

    private func header(row: AISettingsCatalog.Row?, status: Status) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 6) {
            Image(systemName: { if case .locked = status { "lock.fill" } else { "gearshape" } }())
                .foregroundStyle(.secondary)
            VStack(alignment: .leading, spacing: 2) {
                Text(verbatim: row?.descriptor.title ?? "Setting")
                    .font(.callout.weight(.semibold))
                if let row {
                    Text(verbatim: row.location.path)
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
            }
            .fixedSize(horizontal: false, vertical: true)
        }
    }

    @ViewBuilder
    private func line(_ status: Status) -> some View {
        switch status {
        case .pending(let current, let new):
            HStack(alignment: .firstTextBaseline, spacing: 6) {
                Text(verbatim: current).foregroundStyle(.secondary)
                Image(systemName: "arrow.right").font(.caption).foregroundStyle(.secondary)
                Text(verbatim: new).fontWeight(.medium)
            }
            .font(.callout)
            .fixedSize(horizontal: false, vertical: true)
            .accessibilityElement(children: .combine)
            .accessibilityLabel("\(current) to \(new)")
        case .applied: note("Applied", icon: "checkmark.circle.fill", tint: Palette.success)
        case .cancelled: note("Cancelled", icon: "xmark.circle", tint: nil)
        case .alreadySet: note("Already set", icon: "checkmark.circle", tint: nil)
        case .unavailable: note("Can't be applied any more", icon: "exclamationmark.circle", tint: nil)
        case .locked: note("Only you can change this in Settings", icon: nil, tint: nil)
        case .shown(let current?): note("Currently \(current)", icon: nil, tint: nil)
        case .shown(nil): EmptyView()
        }
    }

    private func note(_ text: String, icon: String?, tint: Color?) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 6) {
            if let icon { Image(systemName: icon).foregroundStyle(tint.map(AnyShapeStyle.init) ?? AnyShapeStyle(.secondary)) }
            Text(verbatim: text).foregroundStyle(.secondary)
        }
        .font(.callout)
        .fixedSize(horizontal: false, vertical: true)
    }

    /// Apply / Cancel / Show in Settings in a row, stacked when the card is too narrow for them.
    @ViewBuilder
    private func buttons(id: String, status: Status) -> some View {
        ViewThatFits(in: .horizontal) {
            HStack(spacing: 6) { buttonList(id: id, status: status) }
            VStack(alignment: .leading, spacing: 6) { buttonList(id: id, status: status) }
        }
    }

    @ViewBuilder
    private func buttonList(id: String, status: Status) -> some View {
        if case .pending = status {
            Button("Apply") { model.applySetting(entryID: entry.id) }
                .buttonStyle(RowTextButtonStyle(prominent: true))
                .help("Change this setting")
                .accessibilityLabel("Apply the setting change")
            Button("Cancel") { model.cancelSetting(entryID: entry.id) }
                .buttonStyle(RowTextButtonStyle())
                .help("Keep the setting as it is")
                .accessibilityLabel("Cancel the setting change")
        }
        let open = { if case .locked = status { true } else { false } }()
        Button(open ? "Open in Settings" : "Show in Settings") {
            // The location of now: the AI provider's rows follow the active provider.
            if let location = AISettingsCatalog.row(id)?.location { onShowSetting(location) }
        }
        .buttonStyle(RowTextButtonStyle())
        .help(open ? "Open this setting in Settings" : "Show this setting in Settings")
        .accessibilityLabel(open ? "Open this setting in Settings" : "Show this setting in Settings")
    }

    /// The call's `setting` and `value`: only used to look up the catalog row and check the value, never shown.
    private static func arguments(_ call: AIToolCall) -> (setting: String?, value: String?) {
        guard let input = try? JSONDecoder().decode([String: JSONValue].self, from: Data(call.inputJSON.utf8)) else {
            return (nil, nil)
        }
        func string(_ key: String) -> String? {
            if case .string(let text)? = input[key] { text } else { nil }
        }
        return (string("setting"), string("value"))
    }
}

/// A tool's saved output: monospaced, selectable, scrolling sideways; past a few lines it also scrolls down.
private struct AIChatToolOutput: View {
    let output: String

    var body: some View {
        let long = output.utf8.lazy.filter { $0 == UInt8(ascii: "\n") }.count >= 10
        ScrollView(long ? [.horizontal, .vertical] : .horizontal) {
            Text(verbatim: output)
                .font(.callout.monospaced())
                .fixedSize()
                .textSelection(.enabled)
                .padding(8)
        }
        .defaultScrollAnchor(.topLeading)
        .scrollIndicators(.hidden, axes: .horizontal)
        .frame(height: long ? 200 : nil)
        .background(RoundedRectangle(cornerRadius: 8, style: .continuous).fill(Palette.modalInput))
        .overlay(RoundedRectangle(cornerRadius: 8, style: .continuous).strokeBorder(Palette.surfaceBorder))
    }
}

/// A part of an assistant answer: Markdown text, or the body of a ``` fenced block.
private enum AIChatSegment {
    case text(String)
    case code(language: String?, code: String)

    private static let fence = "```"

    /// The parts in order. A fence still open at the end (the answer is streaming) is a code part; blank text parts
    /// are dropped.
    static func split(_ markdown: String) -> [AIChatSegment] {
        var segments: [AIChatSegment] = []
        var lines: [Substring] = []
        var language: String?
        var inCode = false

        func flushText() {
            let text = lines.joined(separator: "\n").trimmingCharacters(in: .whitespacesAndNewlines)
            if !text.isEmpty { segments.append(.text(text)) }
            lines = []
        }

        for line in markdown.split(separator: "\n", omittingEmptySubsequences: false) {
            let trimmed = line.trimmingCharacters(in: .whitespaces)
            if inCode {
                if trimmed == fence {
                    segments.append(.code(language: language, code: lines.joined(separator: "\n")))
                    lines = []
                    inCode = false
                } else {
                    lines.append(line)
                }
            } else if trimmed.hasPrefix(fence) {
                flushText()
                let info = trimmed.dropFirst(fence.count).trimmingCharacters(in: .whitespaces)
                language = info.split(separator: " ").first.map(String.init)
                inCode = true
            } else {
                lines.append(line)
            }
        }
        if inCode {
            segments.append(.code(language: language, code: lines.joined(separator: "\n")))
        } else {
            flushText()
        }
        return segments
    }
}

/// A text part. Its own view, so while the answer streams only the part whose text changed is parsed again.
/// Headings (`## …`, or a line that is all bold) are a little bigger, list items (`- `, `* `, `1. `) are rows apart
/// from each other, and the rest is inline Markdown in a softer white with taller lines.
private struct AIChatMarkdownText: View {
    let text: String

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            ForEach(Array(AIChatBlock.split(text).enumerated()), id: \.offset) { index, block in
                row(block)
                    .padding(.top, index == 0 ? 0 : block.gapAbove)
            }
        }
        .foregroundStyle(Color.white.opacity(0.86))
        .lineSpacing(4)
        .fixedSize(horizontal: false, vertical: true)
        .textSelection(.enabled)
    }

    @ViewBuilder
    private func row(_ block: AIChatBlock) -> some View {
        switch block.kind {
        case .heading:
            Text(AIResultSheet.markdown(block.text))
                .font(.system(size: 15, weight: .semibold))
                .foregroundStyle(.primary)
        case .item(let marker, let indent):
            HStack(alignment: .firstTextBaseline, spacing: 6) {
                Text(verbatim: marker).foregroundStyle(.secondary)
                Text(AIResultSheet.markdown(block.text))
            }
            .padding(.leading, CGFloat(indent) * 14)
        case .paragraph:
            Text(AIResultSheet.markdown(block.text))
        }
    }
}

/// A block of a text part: a heading, a list item or a paragraph, with the space above it.
private struct AIChatBlock {
    enum Kind {
        case heading
        /// `marker` is "•" or the item's number ("1."); `indent` its nesting level.
        case item(marker: String, indent: Int)
        case paragraph
    }

    let kind: Kind
    var text: String
    /// Set by `split`: a blank line before the block.
    var afterBlank = false

    var gapAbove: CGFloat {
        switch kind {
        case .heading: 14
        case .item: afterBlank ? 10 : 8
        case .paragraph: 10
        }
    }

    static func split(_ text: String) -> [AIChatBlock] {
        var blocks: [AIChatBlock] = []
        var blank = false
        for line in text.split(separator: "\n", omittingEmptySubsequences: false) {
            let trimmed = line.trimmingCharacters(in: .whitespaces)
            if trimmed.isEmpty {
                blank = true
                continue
            }
            var block: AIChatBlock
            if let heading = heading(trimmed) {
                block = AIChatBlock(kind: .heading, text: heading)
            } else if let (marker, rest) = item(trimmed) {
                let spaces = line.prefix { $0 == " " }.count
                block = AIChatBlock(kind: .item(marker: marker, indent: spaces / 2), text: rest)
            } else if !blank, let last = blocks.last, !(last.kind.isHeading) {
                // A line right under a paragraph or an item continues it.
                blocks[blocks.count - 1].text += "\n" + trimmed
                continue
            } else {
                block = AIChatBlock(kind: .paragraph, text: trimmed)
            }
            block.afterBlank = blank
            blank = false
            blocks.append(block)
        }
        return blocks
    }

    /// "## Title" → "Title"; a line that is all bold ("**Title**", "**Title:**") → "**Title**".
    private static func heading(_ line: String) -> String? {
        let hashes = line.prefix { $0 == "#" }.count
        if (1...6).contains(hashes), line.dropFirst(hashes).first == " " {
            return line.dropFirst(hashes).trimmingCharacters(in: .whitespaces)
        }
        if line.count > 4, line.hasPrefix("**"), line.hasSuffix("**") || line.hasSuffix("**:"),
           !line.dropFirst(2).dropLast(line.hasSuffix(":") ? 3 : 2).contains("**") {
            return line
        }
        return nil
    }

    /// "- text" / "* text" / "+ text" → ("•", "text"); "3. text" → ("3.", "text").
    private static func item(_ line: String) -> (String, String)? {
        if let first = line.first, "-*+".contains(first), line.dropFirst().first == " " {
            return ("•", line.dropFirst(2).trimmingCharacters(in: .whitespaces))
        }
        let digits = line.prefix(while: \.isNumber)
        if !digits.isEmpty, digits.count <= 3, line.dropFirst(digits.count).hasPrefix(". ") {
            return (digits + ".", line.dropFirst(digits.count + 2).trimmingCharacters(in: .whitespaces))
        }
        return nil
    }
}

private extension AIChatBlock.Kind {
    var isHeading: Bool { if case .heading = self { true } else { false } }
}

/// A fenced code block: its language and a Copy button over the code, which scrolls sideways and never wraps.
private struct AIChatCodeBlock: View {
    let language: String?
    let code: String
    @State private var copied = false

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 8) {
                Text(verbatim: language ?? "code")
                    .font(.caption)
                    .foregroundStyle(.secondary)
                Spacer(minLength: 0)
                Button(copied ? "Copied" : "Copy", action: copy)
                    .buttonStyle(RowTextButtonStyle())
                    .help("Copy the code")
                    .task(id: copied) {
                        guard copied, (try? await Task.sleep(for: .seconds(1.5))) != nil else { return }
                        copied = false
                    }
            }
            .padding(.horizontal, 8)
            .padding(.vertical, 4)
            Divider()
            ScrollView(.horizontal) {
                Text(verbatim: code)
                    .font(.callout.monospaced())
                    .fixedSize()
                    .textSelection(.enabled)
                    .padding(8)
            }
            .scrollIndicators(.hidden)
        }
        .background(RoundedRectangle(cornerRadius: 8, style: .continuous).fill(Palette.modalInput))
        .overlay(RoundedRectangle(cornerRadius: 8, style: .continuous).strokeBorder(Palette.surfaceBorder))
    }

    private func copy() {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(code, forType: .string)
        copied = true
    }
}
