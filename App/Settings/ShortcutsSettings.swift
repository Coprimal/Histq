// Settings › Keyboard Shortcuts: every command of the registry (`ShortcutCommand`) by group, its keys as caps. A click
// on a cap records a new key for it, "+" adds one, the arrow puts the command's defaults back; In Context rows are
// read-only. Each change is saved at once (`ShortcutStore`): the menus, tooltips and the palette follow it live.
import AppKit
import HistqCore
import SwiftUI

struct ShortcutsSettings: View {
    @Environment(WindowModel.self) private var model
    @Environment(\.isEnabled) private var isEnabled
    /// The cap recording a key, if any.
    @State private var recording: Slot?
    /// Why the last key typed was refused: shown under its row while the cap still records.
    @State private var refusal: Refusal?
    @State private var recorder = KeyRecorder()

    private var store: ShortcutStore { .shared }

    var body: some View {
        SettingsPageGate(section: .shortcuts, isLoaded: true) {
            header
            ForEach(ShortcutGroup.allCases, id: \.self) { group in
                SettingsGroup(group.title, description: group == .context ? "These keys can't be changed." : nil) {
                    let commands = ShortcutCommand.allCases.filter { $0.group == group }
                    ForEach(commands, id: \.self) { command in
                        if command != commands.first { SettingsDivider() }
                        row(command)
                    }
                }
            }
        } skeleton: {
            EmptyView()
        }
        // Hidden behind another section or the search results, or covered by a modal: the keys go back to the app.
        .onChange(of: isEnabled) { _, enabled in
            if !enabled { stopRecording() }
        }
        .onDisappear(perform: stopRecording)
    }

    /// How the caps work, and Reset All while any command has keys of its own.
    private var header: some View {
        HStack(spacing: 12) {
            Text("Click a key to change it; while it records, Esc cancels and ⌫ removes it.")
                .foregroundStyle(.secondary)
            Spacer(minLength: 0)
            if !store.bindings.overrides.isEmpty {
                Button("Reset All", action: store.resetAll)
                    .buttonStyle(RowTextButtonStyle(formRow: true))
                    .help("Give every command its default keys")
            }
        }
        .frame(minHeight: 24)
        .padding(.horizontal, SettingsMetrics.cardPadding)
    }

    private func row(_ command: ShortcutCommand) -> some View {
        LabeledContent {
            HStack(spacing: 8) {
                keys(command)
            }
        } label: {
            Text(command.title)
            // J / K / ⌘↑ / ⌘↓ move the graph's selection; S / U also work in the open diff.
            if command.scope == .table {
                SettingsHint(command.group == .graph ? "In the graph" : "In the graph or the open diff")
            }
            if let refusal, refusal.command == command {
                Text(refusal.text)
                    .font(.settingsCaption)
                    .foregroundStyle(.red)
            }
        }
        .settingsSearchAnchor(command.title)
    }

    /// A cap per key, then "+" (only while it has none on a `firstKeyOnly` command) and, when the keys differ from the
    /// defaults, the reset arrow. Plain caps on a read-only row.
    @ViewBuilder
    private func keys(_ command: ShortcutCommand) -> some View {
        let combos = store.combos(command)
        if command.scope == .context {
            ForEach(combos, id: \.self) { combo in
                Text(combo.display)
                    .foregroundStyle(.secondary)
                    .padding(.horizontal, 12)
                    .frame(height: 24)
                    .background(Capsule().fill(Palette.inputSurface))
            }
        } else {
            ForEach(Array(combos.enumerated()), id: \.offset) { index, combo in
                cap(Slot(command: command, index: index), title: combo.display)
            }
            let added = Slot(command: command, index: combos.count)
            if recording == added {
                cap(added, title: "")
            } else if combos.isEmpty || !Self.firstKeyOnly.contains(command) {
                Button { record(added) } label: {
                    Image(systemName: "plus").font(.system(size: 11, weight: .semibold))
                }
                .buttonStyle(RowTextButtonStyle(formRow: true, circle: true))
                .help(combos.isEmpty ? "Add a key" : "Add another key")
                .accessibilityLabel(combos.isEmpty ? "Add a key" : "Add another key")
            }
            if store.bindings.isOverridden(command) {
                Button { reset(command) } label: {
                    Image(systemName: "arrow.counterclockwise").font(.system(size: 11, weight: .semibold))
                }
                .buttonStyle(RowTextButtonStyle(formRow: true, circle: true))
                .help("Reset to Default")
                .accessibilityLabel("Reset to Default")
            }
        }
    }

    /// A key's cap (or the new key's while it records): blue while it records.
    private func cap(_ slot: Slot, title: String) -> some View {
        let isRecording = recording == slot
        return Button { record(slot) } label: {
            Text(isRecording ? "Press a key" : title)
        }
        .buttonStyle(RowTextButtonStyle(formRow: true, prominent: isRecording))
        .help(isRecording ? "Esc cancels, ⌫ removes the key" : "Change \(title)")
    }

    // MARK: Recording

    private func record(_ slot: Slot) {
        stopRecording()
        recording = slot
        model.isRecordingShortcut = true
        recorder.start(window: NSApp.keyWindow) { combo in
            take(combo, for: slot)
        } onEnd: {
            stopRecording()
        }
    }

    private func stopRecording() {
        recorder.stop()
        recording = nil
        refusal = nil
        model.isRecordingShortcut = false
    }

    /// A key typed while `slot` records. Esc cancels, ⌫ removes the slot's key; a refused key keeps the cap recording
    /// with the reason under the row; a key another command has asks before it moves here.
    private func take(_ combo: KeyCombo?, for slot: Slot) {
        let command = slot.command
        var combos = store.combos(command)
        guard let combo else {
            refusal = Refusal(command: command, text: "This key can't be used.")
            return
        }
        if combo.modifiers.isEmpty, combo.key == "escape" { return stopRecording() }
        if combo.modifiers.isEmpty, combo.key == "delete" {
            stopRecording()
            if slot.index < combos.count {
                combos.remove(at: slot.index)
                store.set(combos, for: command)
            }
            return
        }
        if let text = store.bindings.refusal(for: combo, command: command) {
            refusal = Refusal(command: command, text: text)
            return
        }
        stopRecording()
        // Already one of the command's keys: nothing changes.
        guard !combos.contains(combo) else { return }
        if slot.index < combos.count { combos[slot.index] = combo } else { combos.append(combo) }
        guard let other = store.bindings.conflict(for: combo, excluding: command) else {
            return store.set(combos, for: command)
        }
        confirmReassign([(combo, other)], to: command) { [store] in store.set(combos, for: command) }
    }

    /// The row's reset arrow: the defaults come back, after asking when another command has one of them now.
    private func reset(_ command: ShortcutCommand) {
        let taken = command.defaults.compactMap { combo in
            store.bindings.conflict(for: combo, excluding: command).map { (combo, $0) }
        }
        guard !taken.isEmpty else { return store.reset(command) }
        confirmReassign(taken, to: command) { [store] in store.reset(command) }
    }

    /// Asks before `taken`'s keys move to `command` ("⇧⌘S is used by Stage All. Reassign?"); Reassign takes each key
    /// off the command that has it, then runs `assign`.
    private func confirmReassign(_ taken: [(combo: KeyCombo, command: ShortcutCommand)], to command: ShortcutCommand,
                                 assign: @escaping @MainActor () -> Void) {
        let title = taken.count == 1
            ? "\(taken[0].combo.display) is used by \(Self.name(taken[0].command))"
            : "\(taken.map(\.combo.display).joined(separator: " and ")) are used by other commands"
        let store = store
        model.presentModal(.confirmation(ModalConfirmation(
            title: title, message: "Reassign to \(Self.name(command))?", button: "Reassign", isDestructive: false
        ) {
            for (combo, other) in taken {
                store.set(store.combos(other).filter { $0 != combo }, for: other)
            }
            assign()
        }))
    }

    /// The WIP panel's controls carry only a command's first key (`ShortcutStore.swiftUI`): no "+" for another one.
    private static let firstKeyOnly: Set<ShortcutCommand> = [
        .commit, .stageAllAndCommit, .stageAll, .unstageAll, .focusCommitMessage,
    ]

    /// A command's title in a sentence, without the menu's ellipsis.
    private static func name(_ command: ShortcutCommand) -> String {
        command.title.replacingOccurrences(of: "…", with: "")
    }

    /// A cap: the command and the key's place in its keys (one past the last for "+").
    private struct Slot: Equatable {
        let command: ShortcutCommand
        let index: Int
    }

    private struct Refusal {
        let command: ShortcutCommand
        let text: String
    }
}

/// While a cap records: takes every key-down of the app but ⌘Q, so no menu chord, ⌘W or Escape acts meanwhile, and
/// hands it over as a combo (nil for a key the registry has no token for). A click anywhere or the window losing the
/// key status ends it. `stop` removes the monitors and the observer.
@MainActor
private final class KeyRecorder {
    private var onKey: (KeyCombo?) -> Void = { _ in }
    private var onEnd: () -> Void = {}
    private var monitors: [Any] = []
    private var observer: NSObjectProtocol?

    func start(window: NSWindow?, onKey: @escaping (KeyCombo?) -> Void, onEnd: @escaping () -> Void) {
        stop()
        self.onKey = onKey
        self.onEnd = onEnd
        if let monitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown, handler: { [weak self] event in
            let characters = event.charactersIgnoringModifiers ?? ""
            let flags = event.modifierFlags.intersection(.deviceIndependentFlagsMask)
            if flags.subtracting([.capsLock, .function, .numericPad]) == .command, characters.lowercased() == "q" {
                return event
            }
            // A recorder gone without `stop()` must not keep eating the app's keys.
            let taken: Bool = MainActor.assumeIsolated {
                guard let self else { return false }
                self.onKey(KeyCombo(characters: characters, modifiers: ShortcutStore.modifiers(flags)))
                return true
            }
            return taken ? nil : event
        }) {
            monitors.append(monitor)
        }
        if let monitor = NSEvent.addLocalMonitorForEvents(
            matching: [.leftMouseDown, .rightMouseDown, .otherMouseDown], handler: { [weak self] event in
                MainActor.assumeIsolated { self?.onEnd() }
                return event
            })
        {
            monitors.append(monitor)
        }
        if let window {
            observer = NotificationCenter.default.addObserver(
                forName: NSWindow.didResignKeyNotification, object: window, queue: .main
            ) { [weak self] _ in
                MainActor.assumeIsolated { self?.onEnd() }
            }
        }
    }

    func stop() {
        monitors.forEach(NSEvent.removeMonitor)
        monitors = []
        if let observer { NotificationCenter.default.removeObserver(observer) }
        observer = nil
        onKey = { _ in }
        onEnd = {}
    }
}
