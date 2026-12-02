// One repo tab's AI chat (structure from Dblore's `AIAssistantViewModel`): the conversation shown, the draft, the
// turn being streamed and the saved chats for the history list. A click (Send, Explain) appends its entries in its
// own frame; the hidden context is built off the main actor, then the answer streams into the assistant entry,
// shown at most every 50 ms as `AIRun` does. Attached references (chips) are only kept until a send, an Explain or a
// quick action resolves them off the main actor; the entry keeps them, and their resolved text as its hidden context. Every turn carries a generation token: Stop, New Chat, opening or
// deleting a chat and a new Explain bump it, so an old stream's text never lands anywhere. Switching while a turn
// runs stops it first and saves its partial answer in its own conversation. The store is only called from tasks,
// one after another in call order, and its errors are logged, never shown in the chat.
//
// A turn runs through `AIToolLoop`: the model may always call the settings tools (`AISettingsTools`: list the
// settings, propose a change, show where one is), and with Settings › AI's "Let the chat read the repository" on also
// the read-only git tools (`AIGitTools`); each call becomes a tool entry before the answer, saved with its output cut
// to 4 KB and replayed on later turns as data blocks (`AIChatHistory`), never re-run. Only the last step's text is the
// answer: a tool call clears what its step wrote (in the text protocol, the ```tool block itself). A proposal changes
// nothing: its entry waits in `settingState` `.proposed` until the user clicks Apply (`applySetting`, which validates
// it again against the catalog) or Cancel, even while a turn streams.
import Foundation
import HistqCore
import os

@Observable
@MainActor
final class AIChatModel {
    /// A saved chat as the history list shows it.
    struct Summary: Identifiable, Equatable {
        let id: UUID
        let title: String
        let updatedAt: Date
    }

    /// A turn's hidden context and the `AIIgnore.digest` of the `.aiignore` it was filtered with.
    typealias Context = (text: String, ignoreDigest: String)
    /// A tool call's answer, its tool row count (`AIGitToolOutput.summary`; nil for a settings tool) and the
    /// `AIIgnore.digest` of the `.aiignore` it was filtered with (nil when none was read, as for a settings tool).
    typealias ToolRun = (result: AIToolResult, summary: String?, ignoreDigest: String?)

    private(set) var entries: [AIChatEntry] = []
    var draft = ""
    /// The references attached to the next message (chips above the composer); nothing is read until it is sent.
    private(set) var attachments: [AIChatReference] = []
    private(set) var isGenerating = false
    /// The card is open. Opening it (the logo, the header button, Explain, the AI menus) shows a hidden bubble.
    var isExpanded = false {
        didSet { if isExpanded { AISetup.shared.setChatBubbleHidden(false) } }
    }
    /// The proposals whose Apply was refused (the catalog no longer allows them): their cards can't be applied any
    /// more.
    private(set) var failedSettings: Set<UUID> = []
    /// The saved chats, newest first (loaded by `loadConversations()`, refreshed by each save or delete).
    private(set) var conversations: [Summary] = []
    /// The first load of `conversations` finished (the history list shows a placeholder until then).
    private(set) var conversationsLoaded = false
    private(set) var conversationID = UUID()

    /// Bumped by every stop or switch: a turn whose token is not the current one changes nothing.
    @ObservationIgnored private(set) var generation = 0

    private static let logger = Logger(subsystem: "com.math2it.histq", category: "ai-chat")

    private let store: AIConversationStore
    /// The system prompt of a turn, read at its click (Settings › AI's language and instructions as they are then).
    private let system: @MainActor () -> String
    /// The worktree's current `AIIgnore.digest`, read at each send (throws when `.aiignore` can't be read, so the turn
    /// sends nothing): a saved hidden context filtered with other rules is never sent again.
    private let ignoreDigest: @Sendable () async throws -> String?
    /// The hidden context of `references` (data blocks), with the digest of the `.aiignore` it was filtered with;
    /// throws when nothing may be sent. Called at send, off the main actor.
    private let resolve: @Sendable ([AIChatReference]) async throws -> Context
    /// Runs one tool call: a settings tool on the main actor (the catalog), a git tool off it (`AIGitTools.run` with
    /// the read environment and the `.aiignore` read for that call).
    private let runTool: @Sendable (AIToolCall) async -> ToolRun
    /// The running turn's tool rows and digests by call id, from `runTool` until the loop reports the result.
    @ObservationIgnored private var toolRuns: [String: ToolRun] = [:]
    /// The saved chats by id, so opening one needs no read.
    @ObservationIgnored private var saved: [UUID: AIConversation] = [:]
    /// Not observed, so `deinit` (nonisolated) can cancel it.
    @ObservationIgnored private var task: Task<Void, Never>?
    /// The last store call: each new one waits for it, so saves and deletes land in call order.
    @ObservationIgnored private var storeTask: Task<Void, Never>?
    #if DEBUG
    /// `-HistqAIChatCard show`: the panel's Show in Settings, set before its `-HistqAIChatAsk` question is asked.
    @ObservationIgnored var debugShowSetting: ((SettingsSearchItem) -> Void)?
    #endif
    /// The running turn's whole reply and its entry: the throttle may hold back the end, which a stop, an error or
    /// the end of the stream writes into the entry.
    @ObservationIgnored private var reply = ""
    @ObservationIgnored private var replyID: UUID?
    /// When the streamed text was last written into the entry (the throttle).
    @ObservationIgnored private var shown = ContinuousClock.now
    /// The running turn's timing name (`ai <logName>`) and whether its placeholder and content were logged.
    @ObservationIgnored private var turnDetail = ""
    @ObservationIgnored private var placeholderLogged = false
    @ObservationIgnored private var contentLogged = false

    init(
        storeURL: URL, system: @escaping @MainActor () -> String,
        ignoreDigest: @escaping @Sendable () async throws -> String?,
        resolve: @escaping @Sendable ([AIChatReference]) async throws -> Context,
        runTool: @escaping @Sendable (AIToolCall) async -> ToolRun
    ) {
        store = AIConversationStore(url: storeURL)
        self.system = system
        self.ignoreDigest = ignoreDigest
        self.resolve = resolve
        self.runTool = runTool
        #if DEBUG
        // `-HistqAIChatAsk`: the card expands one hop later (the chat is created during a view update); the panel
        // asks once the AI is ready.
        if AIStub.takeChatAskExpand() {
            Task { @MainActor [weak self] in self?.isExpanded = true }
        }
        #endif
    }

    deinit {
        // The task holds only a weak reference: without this, a chat dropped with its tab would still send.
        task?.cancel()
    }

    // MARK: Actions

    /// The quick actions the attachments offer (none without one).
    var quickActions: [AIQuickAction] { AIQuickAction.actions(for: attachments) }

    /// Sends the draft as a follow-up in the current conversation, with the attachments (resolved off the main actor).
    func send() {
        let text = draft.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !isGenerating, !text.isEmpty else { return }
        draft = ""
        let references = attachments
        attachments = []
        send(text: text, references: references)
    }

    /// Sends `text` (a suggestion chip) as a follow-up in the current conversation; the draft and the attachments stay.
    func ask(_ text: String) {
        let text = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !isGenerating, !text.isEmpty else { return }
        send(text: text, references: [])
    }

    private func send(text: String, references: [AIChatReference]) {
        let user = AIChatEntry(role: .user, text: text, references: references.isEmpty ? nil : references)
        let assistant = AIChatEntry(role: .assistant, text: "")
        entries += [user, assistant]
        var context: (@Sendable () async throws -> Context)?
        if !references.isEmpty {
            let resolve = resolve
            context = { try await resolve(references) }
        }
        startTurn(userID: user.id, assistantID: assistant.id, logName: "chat-send", context: context)
    }

    /// Apply on the proposal card `entryID`: its saved call is validated again against the catalog of now and written
    /// (`AISettingsCatalog.apply`), in this call. A call the catalog no longer allows writes nothing: the entry stays
    /// proposed and joins `failedSettings`.
    func applySetting(entryID: UUID) {
        guard let index = proposalIndex(entryID) else { return }
        guard let (id, value) = Self.proposal(entries[index].toolCall),
              let change = AISettingsCatalog.apply(id: id, value: value)
        else {
            #if DEBUG
            AIStub.log("setting apply refused \(Self.proposal(entries[index].toolCall)?.0 ?? "?")")
            #endif
            failedSettings.insert(entryID)
            return
        }
        #if DEBUG
        AIStub.log("setting applied \(id) \(change.old)->\(change.new)")
        #else
        _ = change
        #endif
        failedSettings.remove(entryID)
        entries[index].settingState = .applied
        save()
    }

    /// Cancel on the proposal card `entryID`: nothing is written.
    func cancelSetting(entryID: UUID) {
        guard let index = proposalIndex(entryID) else { return }
        #if DEBUG
        AIStub.log("setting cancelled \(Self.proposal(entries[index].toolCall)?.0 ?? "?")")
        #endif
        failedSettings.remove(entryID)
        entries[index].settingState = .cancelled
        save()
    }

    /// The index of `entryID` while it is a `propose_setting_change` entry waiting for Apply or Cancel.
    private func proposalIndex(_ entryID: UUID) -> Int? {
        entries.firstIndex {
            $0.id == entryID && $0.settingState == .proposed && $0.toolCall?.name == "propose_setting_change"
        }
    }

    /// The setting id and value of a saved proposal's arguments; the catalog validates them.
    private static func proposal(_ call: AIToolCall?) -> (String, String)? {
        guard let call,
              let arguments = try? JSONDecoder().decode([String: String].self, from: Data(call.inputJSON.utf8)),
              let id = arguments["setting"], let value = arguments["value"]
        else { return nil }
        return (id, value)
    }

    /// Add to AI Chat: `references` become chips of the next message (each once); nothing is read or sent.
    func attach(_ references: [AIChatReference]) {
        for reference in references where !attachments.contains(reference) {
            attachments.append(reference)
        }
    }

    /// A chip's x: `reference` is no longer attached.
    func detach(_ reference: AIChatReference) {
        attachments.removeAll { $0 == reference }
    }

    /// Explain on references: a new conversation that sends at once, the Explain rules before the resolved blocks.
    func explain(_ references: [AIChatReference]) {
        guard !references.isEmpty else { return }
        let resolve = resolve
        startExplain(
            label: Self.explainLabel(references), modelText: "Explain the changes in the data blocks.",
            logName: "explain-refs", references: references
        ) {
            let resolved = try await resolve(references)
            return (AIPrompts.chatExplainReferencesContext(resolved.text), resolved.ignoreDigest)
        }
    }

    /// A quick action chip: a new conversation that sends at once with the action's label as the user's line, its
    /// fixed instruction for the model and the attachments (which it uses up) as the hidden context.
    func runQuickAction(_ action: AIQuickAction) {
        let references = attachments
        guard !references.isEmpty else { return }
        attachments = []
        let resolve = resolve
        startExplain(
            label: action.label, modelText: action.instruction, logName: "quick-\(action.rawValue)",
            references: references
        ) { try await resolve(references) }
    }

    /// The user's line of an Explain on references (UI only).
    private static func explainLabel(_ references: [AIChatReference]) -> String {
        guard references.count == 1, let reference = references.first else {
            return "Explain these \(references.count) references"
        }
        return switch reference {
        case .commits(let hashes) where hashes.count > 1: "Explain these \(hashes.count) commits"
        case .commits(let hashes): "Explain commit \(hashes.first?.prefix(7) ?? "")"
        case .wip(let staged): staged ? "Explain staged changes" : "Explain unstaged changes"
        case .branch, .fileInCommit, .pullRequest: "Explain \(reference.label)"
        }
    }

    /// An Explain (or any action that starts its own chat): a new conversation with `label` shown as the user's line
    /// and the empty answer, in this call. `modelText` is the fixed sentence the model gets in place of `label`;
    /// `context` builds the hidden context (data blocks) off the main actor, with the digest of the `.aiignore` it
    /// was filtered with, and throws when nothing may be sent; `references` are kept on the user entry.
    /// `logName` names the turn in the timing log (`ai <logName>`). `budget` (Catch Up only) is the user entry's
    /// `contextBudget`, which raises the chat's request budget while that entry is sent (`AIChatHistory.budget`).
    func startExplain(
        label: String, modelText: String, logName: String, references: [AIChatReference]? = nil,
        context: @escaping @Sendable () async throws -> Context, budget: Int? = nil
    ) {
        leaveConversation()
        conversationID = UUID()
        let user = AIChatEntry(
            role: .user, text: label, modelText: modelText, references: references, contextBudget: budget)
        let assistant = AIChatEntry(role: .assistant, text: "")
        entries = [user, assistant]
        startTurn(userID: user.id, assistantID: assistant.id, logName: logName, context: context)
    }

    /// Continue in Chat: a new conversation holding an earlier one-turn job, in this call, and saved; nothing is sent
    /// until the user follows up. `label` is the user's line (UI only), `modelText` the fixed sentence the model gets
    /// in its place, `context` the job's data blocks (`AIPrompts.chatSeedContext`) and `answer` the job's answer, as
    /// the assistant's entry. `ignoreDigest` is the digest of the `.aiignore` the job's prompt was filtered with
    /// (`AIRun.ignoreDigest`), never the current one: a `.aiignore` changed since the job omits the context from every
    /// request, and nil (unknown) always does (never sent unchecked).
    func seed(label: String, modelText: String, context: String, answer: String, ignoreDigest: String?) {
        leaveConversation()
        conversationID = UUID()
        let user = AIChatEntry(
            role: .user, text: label, modelText: modelText, hiddenContext: context, ignoreDigest: ignoreDigest)
        entries = [user, AIChatEntry(role: .assistant, text: answer)]
        save()
    }

    /// Stops the turn (its partial answer stays) and saves the conversation.
    func stop() {
        guard isGenerating else { return }
        endTurn()
        save()
    }

    /// An empty conversation; the current one is already saved (or saved here when a turn was running).
    func newChat() {
        leaveConversation()
        entries = []
        conversationID = UUID()
    }

    /// Shows the saved chat `id` (from `conversations`).
    func open(id: UUID) {
        guard id != conversationID, let conversation = saved[id] else { return }
        leaveConversation()
        entries = conversation.entries
        conversationID = id
    }

    /// Deletes the saved chat `id`; the current one is replaced by an empty conversation.
    func delete(id: UUID) {
        if id == conversationID {
            // Its partial answer is not saved: the chat is deleted anyway.
            if isGenerating { endTurn() }
            entries = []
            conversationID = UUID()
        }
        conversations.removeAll { $0.id == id }
        saved[id] = nil
        enqueue(loads: false) { try await $0.delete(id: id) }
    }

    /// Reads the saved chats (the history list opened).
    func loadConversations() {
        enqueue(loads: true) { try await $0.load() }
    }

    // MARK: Turn

    private func startTurn(
        userID: UUID, assistantID: UUID, logName: String, context: (@Sendable () async throws -> Context)?
    ) {
        let setup = AISetup.shared
        let provider = setup.provider
        let model = setup.model(for: provider)
        let systemPrompt = system()
        let ignoreDigest = ignoreDigest
        let runTool = runTool
        let loop = AIToolLoop(tools: Self.offeredTools(), nativeTools: provider.supportsNativeTools)
        generation += 1
        let token = generation
        isGenerating = true
        reply = ""
        replyID = assistantID
        toolRuns = [:]
        turnDetail = "ai \(logName)"
        placeholderLogged = false
        contentLogged = false
        UITiming.select(turnDetail)
        task = Task { [weak self] in
            do {
                let hidden = try await context?()
                // Read after the context, so a `.aiignore` changed meanwhile omits that context too.
                let digest = try await ignoreDigest()
                try Task.checkCancellation()
                guard let request = self?.request(
                    token: token, userID: userID, hidden: hidden, ignoreDigest: digest, model: model,
                    system: systemPrompt
                ) else { return }
                let client = try await AISetup.shared.makeClient(for: provider)
                // The last point before anything leaves the Mac: a turn stopped meanwhile sends nothing.
                guard self?.generation == token, !Task.isCancelled else { return }
                let outcome = try await loop.run(
                    request: request,
                    step: { [weak self] request in
                        // Between steps: a turn stopped meanwhile sends nothing more.
                        guard await self?.clearReply(token: token) == true else { throw CancellationError() }
                        return client.events(request)
                    },
                    runTool: { [weak self] call in
                        let run = await runTool(call)
                        await self?.keepToolRun(run, for: call.id, token: token)
                        return run.result
                    },
                    onEvent: { [weak self] event in await self?.handle(event, token: token, logName: logName) })
                try Task.checkCancellation()
                self?.finishTurn(token: token, answer: outcome.text)
            } catch {
                guard !Task.isCancelled else { return }
                // A context builder that gave up (its session gone) ends the turn without an error entry.
                if error is CancellationError {
                    self?.finishTurn(token: token)
                } else {
                    self?.failTurn(token: token, error: error)
                }
            }
        }
    }

    /// The tools every turn offers: the settings tools read no repository, so always; the git tools only while
    /// `aiChatReadsRepository` is on. Also counted by Catch Up's estimate (`RepoSession.catchUpOverheadBytes`).
    static func offeredTools() -> [AIToolSpec] {
        var tools = AISettingsTools.specs(ids: AISettingsCatalog.descriptors.map(\.id))
        if Preferences.defaults.bool(forKey: PrefKey.aiChatReadsRepository.rawValue) { tools += AIGitTools.specs }
        return tools
    }

    /// The turn's request: the hidden context and its digest are kept on the user entry (saved and replayed), then
    /// the history is taken from the entries (the empty answer is never in it), every context whose digest is not
    /// `ignoreDigest` omitted. Nil when the turn was stopped meanwhile.
    private func request(
        token: Int, userID: UUID, hidden: Context?, ignoreDigest: String?, model: String, system: String
    ) -> AIChatRequest? {
        guard generation == token else { return nil }
        if let hidden, let index = entries.firstIndex(where: { $0.id == userID }) {
            entries[index].hiddenContext = hidden.text
            entries[index].ignoreDigest = hidden.ignoreDigest
        }
        // The budget of the last `entryLimit` entries, so a catch-up's raised budget ends once it leaves the window.
        // `messages` drops skipped entries (the empty answer, errors) before its own suffix, so this window is never
        // longer than the sent one: the raise can end a few entries before the catch-up entry is actually dropped.
        let budget = AIChatHistory.budget(for: Array(entries.suffix(AIChatHistory.entryLimit)))
        let messages = AIChatHistory.messages(from: entries, budget: budget, ignoreDigest: ignoreDigest)
        return AIChatRequest(model: model, system: system, messages: messages)
    }

    // MARK: Loop events

    private func handle(_ event: AIToolLoopEvent, token: Int, logName: String) {
        guard generation == token, let replyID else { return }
        switch event {
        case .text(let piece):
            reply += piece
            // At once while nothing shows (the first words' timing), then at most ~20 times a second.
            guard text(of: replyID).isEmpty || ContinuousClock.now - shown >= .milliseconds(50) else { return }
            flushReply()
            shown = .now
            #if DEBUG
            if AIStub.takeChatOption("cancel") {
                AIStub.log("cancel \(logName) after reply chars \(reply.count)")
                stop()
            }
            #endif
        case .toolCall:
            // The step's text is not the answer (in the text protocol it holds the ```tool block).
            _ = clearReply(token: token)
        case .toolResult(let call, let result):
            let run = toolRuns.removeValue(forKey: call.id)
            let summary = result.isError ? nil : run?.summary
            let row = result.isError ? "\(call.name) failed" : "Ran \(call.name)" + (summary.map { " · \($0)" } ?? "")
            let entry = AIChatEntry.tool(
                call, output: result.content, text: row, ignoreDigest: run?.ignoreDigest, isError: result.isError,
                settingState: Self.settingState(call, result))
            entries.insert(entry, at: entries.firstIndex { $0.id == replyID } ?? entries.endIndex)
            #if DEBUG
            if entry.settingState != nil { debugSettingEntry(entry) }
            #endif
        case .stepLimit, .finished:
            break
        }
    }

    #if DEBUG
    /// A settings entry appeared (a proposal is logged): `-HistqAIChatCard apply|cancel` acts on the first proposal and
    /// `show` reveals the first entry's row, as its card's buttons would.
    private func debugSettingEntry(_ entry: AIChatEntry) {
        let isProposal = entry.settingState == .proposed
        if isProposal, let (id, value) = Self.proposal(entry.toolCall) { AIStub.log("setting proposed \(id) \(value)") }
        switch AIStub.takeChatCard(proposal: isProposal) {
        case "apply": applySetting(entryID: entry.id)
        case "cancel": cancelSetting(entryID: entry.id)
        case "show":
            let arguments = entry.toolCall.flatMap {
                try? JSONDecoder().decode([String: String].self, from: Data($0.inputJSON.utf8))
            }
            if let location = arguments?["setting"].flatMap(AISettingsCatalog.row)?.location {
                debugShowSetting?(location)
            }
        default: break
        }
    }
    #endif

    /// A settings tool entry's card: a real proposal waits for Apply; a shown location, a locked row or a value already
    /// set has no pending card (shown). `get_settings`, git tools and failed calls have none.
    private static func settingState(_ call: AIToolCall, _ result: AIToolResult) -> AIChatEntry.SettingState? {
        guard AISettingsTools.isSettingsTool(call.name), call.name != "get_settings", !result.isError else {
            return nil
        }
        return result.content == AISettingsTools.proposed ? .proposed : .shown
    }

    /// A new step or a tool call: what the step wrote so far is dropped from the answer. False when the turn ended.
    private func clearReply(token: Int) -> Bool {
        guard generation == token else { return false }
        reply = ""
        if let replyID, let index = entries.firstIndex(where: { $0.id == replyID }) { entries[index].text = "" }
        return true
    }

    private func keepToolRun(_ run: ToolRun, for id: String, token: Int) {
        guard generation == token else { return }
        toolRuns[id] = run
    }

    // MARK: Turn end

    /// The loop's answer (the last step's text, or the step-limit note) replaces what streamed.
    private func finishTurn(token: Int, answer: String? = nil) {
        guard generation == token else { return }
        if let answer {
            _ = clearReply(token: token)
            reply = answer
        }
        endTurn()
        logContent()
        save()
        #if DEBUG
        AIStub.log("chat finished \(turnDetail) chars \(reply.count)")
        if let text = AIStub.takeChatSend() {
            AIStub.log("chat-send \(AIStub.quoted(text))")
            draft = text
            send()
        }
        #endif
    }

    /// The partial answer stays; the error shows in its own entry after it (an answer still empty is removed).
    private func failTurn(token: Int, error: any Error) {
        guard generation == token else { return }
        endTurn()
        entries.append(AIChatEntry(role: .assistant, text: String(describing: error), isError: true))
        logContent()
        save()
        #if DEBUG
        AIStub.log("chat failed \(turnDetail): \(error)")
        #endif
    }

    /// Cancels the turn, bumps the token, keeps what came of the answer and drops an answer still empty.
    private func endTurn() {
        task?.cancel()
        task = nil
        generation += 1
        flushReply()
        replyID = nil
        isGenerating = false
        entries.removeAll { $0.role == .assistant && !$0.isError && $0.text.allSatisfy(\.isWhitespace) }
    }

    /// Before a new or another conversation: a running turn stops and is saved in its own conversation.
    private func leaveConversation() {
        if isGenerating { stop() }
    }

    private func flushReply() {
        guard let replyID, !reply.isEmpty, let index = entries.firstIndex(where: { $0.id == replyID }) else { return }
        entries[index].text = reply
        logContent()
    }

    private func text(of id: UUID) -> String {
        entries.first { $0.id == id }?.text ?? ""
    }

    /// The turn's "Thinking…" row showed: logged once per turn, and not once its content showed.
    func logPlaceholder() {
        guard !placeholderLogged, !contentLogged, !turnDetail.isEmpty else { return }
        placeholderLogged = true
        UITiming.placeholder(turnDetail)
    }

    /// The first words (or the turn's answer or error) showed: logged once per turn, never for a stop.
    private func logContent() {
        guard !contentLogged, !turnDetail.isEmpty else { return }
        contentLogged = true
        UITiming.content(turnDetail)
    }

    // MARK: Store

    /// Saves the conversation as it is now (nothing without a user entry).
    private func save() {
        guard entries.contains(where: { $0.role == .user }) else { return }
        let conversation = AIConversation(id: conversationID, entries: entries)
        enqueue(loads: false) { try await $0.upsert(conversation) }
    }

    /// Runs `work` after the previous store call, off the main actor (the store's actor), then shows the list it
    /// returns. Failures are logged; `loads` marks the list loaded even then (so the placeholder never stays).
    private func enqueue(
        loads: Bool, _ work: @escaping @Sendable (AIConversationStore) async throws -> [AIConversation]
    ) {
        let previous = storeTask
        let store = store
        storeTask = Task { [weak self] in
            await previous?.value
            do {
                let list = try await work(store)
                self?.show(list)
            } catch {
                let action = loads ? "load" : "save"
                Self.logger.error("Chats \(action, privacy: .public) failed: \(String(describing: error))")
                if loads { self?.conversationsLoaded = true }
            }
        }
    }

    private func show(_ list: [AIConversation]) {
        conversations = list.map { Summary(id: $0.id, title: $0.title, updatedAt: $0.updatedAt) }
        saved = Dictionary(list.map { ($0.id, $0) }, uniquingKeysWith: { first, _ in first })
        conversationsLoaded = true
    }
}
