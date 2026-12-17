#if HISTQ_QA
// QA builds `-HistqAI test|load-models|save-key|custom-key-origin` (M9 task 6.4; the Mac's Settings › AI seams, AISettings.swift and
// AIStub.swift at ee39bcc): Settings › AI's Test Connection, Load models and Save on the AI stub, through the pane's own
// handlers, written to `<stateDir>\Probes\ai.json` and graded by `windows/scripts/qa-data.sh check-ai`. Windows-only:
// the probe file, the `refused` probe and the request counts (the Mac's evidence is ai.log alone, which the stub and the
// pane write here too).
// `-HistqAI explain|explain-wip|explain-unstaged[,cancel|,close-tab|,close-window|,close-tab-streaming|
// ,close-window-streaming]` (M9 task 8.4, gate V3): the explain run (QaAIExplainRun at the end of this file) selects
// HEAD or the WIP row so the button's seam clicks Explain (explain-unstaged: the WIP row's AI › Explain Unstaged), then
// closes the tab or the window right after the click (as on the Mac), or stops the turn or closes them once the
// answer's first words show, into `<stateDir>\Probes\ai-explain.json`; its request bodies are graded by
// `qa-data.sh check-ai-canary`.
// `-HistqAI generate|improve-message|squash-message|pr-describe[,amend][,apply][,cancel][,regenerate][,close-tab|
// ,close-window]` (M9 task 9.6): the result card's run (QaAICardRun at the end of this file) selects the WIP row, opens
// the rebase sheet (`-HistqRewordRow <n>`), the squash sheet (`-HistqOpenSquash`) or the Create Pull Request form
// (`-HistqOpenCreatePR <branch>`, `-HistqGitHubStub YES`) so the button's seam clicks it, does the Mac's card seams
// (AIResultSheet.swift 431-497 at ee39bcc) through the card's QA hooks, and writes `<stateDir>\Probes\ai.json`, graded by
// `qa-data.sh check-ai` and its request bodies by `qa-data.sh check-ai-canary`.
// `-HistqAI resolve|resolve-all|explain-conflict[,apply][,undo][,close-tab|,close-window][,excluded]` (M9 task 10.4):
// the conflict run (QaAIConflictRun at the end of this file) opens the `-HistqConflictRun <path>:state` conflict as the
// conflict run does, waits for its `.aiignore` check, and lets the button's seam click Suggest Resolution, Suggest All
// or Explain Conflict (`excluded`: checks the three are off with the `.aiignore` text, then asks through the session
// as the buttons would, which must send nothing), into `<stateDir>\Probes\ai.json`, graded by `qa-data.sh check-ai` and
// its request bodies by `qa-data.sh check-ai-canary`.
// `-HistqAI catch-up[,escape]|catch-up-selection|ask-ai[,typed]` (M9 task 11.4): the chat hook run (QaAIChatHookRun at
// the end of this file) opens Catch Up From Here on the log's fourth row, selects HEAD and its parent so the selection
// panel's Catch Up seam clicks, or commits the staged changes from the commit box so the fixture's pre-commit hook fails
// and the failure toast's Ask AI seam clicks (`typed`: text typed into the box while the commit runs); Summarize is pressed once it can send (`catch-up commits=<n> bytes=<b> tokens=<t>`, the Mac's line),
// `escape` presses Escape as the sheet shows; into `<stateDir>\Probes\ai.json`, graded by `qa-data.sh check-ai` and its
// request bodies by `qa-data.sh check-ai-canary`.
// `-HistqAIChatAsk <text> -HistqAIChatCard apply|cancel|show` (M9 task 12.4): the setting card run (QaAISettingCardRun
// at the end of this file, which the chat run hands over to) asks once the AI is ready, lets AIStub's seam act on the
// turn's first settings entry, and records the proposal, the action's result, the values read back from
// preferences.json and the Settings reveal into `<stateDir>\Probes\ai.json`, graded by `qa-data.sh check-ai --setting`
// and its request bodies by `qa-data.sh check-ai-canary`.
// `-HistqAI pr-resolve-ai|pr-explain` (M11 task 13.1): the pull request run (QaAIPrRun at the end of this file) opens
// the GitHub stub's #1 (`-HistqGitHubStub YES`, the `-HistqPrRun stub` runs' host, with `-HistqPRMergeable false` for
// pr-resolve-ai) by its PRs tab row's click path; then Resolve with AI's own seam clicks it once it can start (the merge
// of the base into the head branch stops on conflicts, the conflict editor opens and Suggest All starts by itself on the
// stub's answers; nothing is applied), or the header's AI menu is built as its click builds it and its Explain run; into
// `<stateDir>\Probes\ai.json`, graded by `qa-data.sh check-ai` and its request bodies by `qa-data.sh check-ai-canary`.
// `-HistqAIChatAsk <text>` (M9 task 7.5, gate V2): the chat run (QaAIChatRun below) clicks the first tab's AI bubble,
// asks once the AI is ready and times the stream against the stub's chunk stamps into `<stateDir>\Probes\ai-chat.json`,
// graded by `qa-data.sh check-ai-chat`. The chat views' QA hooks (AIChatBubble, AIChatPanel, AIChatMessageView) are
// implemented at the end of this file.
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Histq.App.AI;
using Histq.App.AI.Chat;
using Histq.App.Graph;
using Histq.App.Repo;
using Histq.App.Settings;
using Histq.App.Shell;
using Histq.App.Support;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using CoreVirtualKeyStates = Windows.UI.Core.CoreVirtualKeyStates;
using VirtualKey = Windows.System.VirtualKey;

namespace Histq.App
{
    /// <summary>
    /// <c>-HistqAI &lt;hook&gt;[,options]</c> (QA builds only; the AI flags are parsed by <see cref="QaAIFlags"/>). With
    /// the stub on (<c>-HistqAIStub YES|error</c> in a <c>-HistqStateDir</c> run, <see cref="AIStub"/>) the Settings ›
    /// AI hooks run once the launch's windows settled: Settings opens at AI, waits for the pane and its key read, then
    /// <list type="bullet">
    /// <item><c>test</c>: Test Connection (once the provider is ready); <c>outcome</c> <c>ok</c> with
    /// <c>testText</c>, or <c>failed</c> with <c>errorText</c> (the 401 of <c>-HistqAIStub error</c>).</item>
    /// <item><c>load-models</c>: Load models (once it can run); <c>outcome</c> <c>loaded</c> with <c>ids</c>, the
    /// picker's title (<c>pickerTitle</c>) and <c>filters</c> (the pane's own fuzzy filter run on <c>b</c> and
    /// <c>model-b</c>), or <c>failed</c> with <c>errorText</c> (then it exits as <c>test</c> does). Once loaded, the
    /// app stays up for the interactive filter
    /// check and the real clicks: each filter typed in the picker is added to <c>typedFilters</c> (query and ids), each
    /// provider switch to <c>providerSwitches</c> (<c>detailsShownInCall</c>: the details group shows the new provider
    /// in the switch's own call; <c>frameMs</c>: to the next frame) and each base URL edit to <c>baseUrlCaptions</c>
    /// (the row's error text, or none for the hint), the file written again each time; closing the window ends the
    /// run, else it exits 0 after 30 minutes (the file already written).</item>
    /// <item><c>save-key</c> (<c>-HistqKeychain memory</c> only): the provider's key removed (<c>keyStoredBeforeSave</c>
    /// and <c>keyGoneBeforeSave</c>: the memory store read after the remove), then the fake key typed and Save;
    /// <c>outcome</c> <c>saved</c> (with <c>keyStoredAfter</c>, <c>keyIsFakeKey</c>: the store read again; booleans,
    /// never the key) or <c>notSaved</c> with <c>errorText</c>.</item>
    /// <item><c>custom-key-origin</c> (<c>-HistqKeychain memory</c> only; Windows-only, no Mac seam): the custom
    /// provider is selected with the base URL <see cref="FirstOrigin"/> (and the model <c>stub-model-a</c> when none is
    /// typed), its key removed, the fake key saved there (<c>keyStoredAtFirst</c>) and Test Connection run
    /// (<c>testAtFirst</c>); then the base URL becomes <see cref="SecondOrigin"/> (<c>keyStoredAtSecond</c>,
    /// <c>keyBoxShownAtSecond</c>, <c>removeShownAtSecond</c>: Remove still offered for the stored key,
    /// <c>keyNoteAtSecond</c>: the key row's caption names the first origin) and Test
    /// Connection runs again (<c>testAtSecond</c>). The stub's <c>stub request ... key-header present|none</c> lines say
    /// which request carried a key; <c>outcome</c> <c>checked</c>. The state dir's preferences keep the custom
    /// provider.</item>
    /// </list>
    /// Each hook records the provider and model, <c>runningAtClick</c> (the row's running state set in the click's own
    /// call, so it shows in that frame), <c>clickToFrameMs</c> (the click to the next CompositionTarget.Rendering),
    /// <c>steps</c> (Stopwatch ms since the run began) and the request counts (<c>requests</c>: <c>ai</c> every AI
    /// request since launch, <c>stubAnswered</c>, <c>nonStub</c>, <c>hosting</c> the HostingHttp requests). <c>test</c>,
    /// <c>save-key</c> and a <c>load-models</c> that did not load then quit as File › Exit saves and exit 0, or 1 when a
    /// step failed or threw (3 when not done in 3 minutes).
    /// <para>
    /// Without the stub (no flag, another value, or no state dir), or <c>save-key</c> without <c>-HistqKeychain
    /// memory</c>, the run refuses before Settings opens or any key is read: <c>refused</c> true, its reason, the counts
    /// (all 0) and exit 2. <c>explain</c>, <c>explain-wip</c> and <c>explain-unstaged</c> are the explain run's
    /// (<see cref="QaAIExplainRun"/>,
    /// <c>Probes\ai-explain.json</c>); <c>generate</c>, <c>improve-message</c>, <c>squash-message</c> and
    /// <c>pr-describe</c> the result card's run (<see cref="QaAICardRun"/>, <c>Probes\ai.json</c> too); <c>resolve</c>,
    /// <c>resolve-all</c> and <c>explain-conflict</c> the conflict run (<see cref="QaAIConflictRun"/>, <c>Probes\ai.json</c>
    /// too); <c>catch-up</c>, <c>catch-up-selection</c> and <c>ask-ai</c> the chat hook run
    /// (<see cref="QaAIChatHookRun"/>, <c>Probes\ai.json</c> too). A hook of a later
    /// phase with the stub on is left to its button's seam: no probe here. Never a key: texts are the pane's own (the provider's error text is redacted and
    /// never holds the key), the rest booleans, counts and ms.
    /// </para>
    /// </summary>
    internal sealed class QaAIRun
    {
        /// <summary>The hooks this run drives (Settings › AI).</summary>
        private static readonly string[] SettingsHooks = ["test", "load-models", "save-key", "custom-key-origin"];

        /// <summary>The custom-key-origin probe's base URLs: the key is saved at the first, never sent to the
        /// second.</summary>
        private const string FirstOrigin = "https://a.stub.invalid/v1";

        private const string SecondOrigin = "https://b.stub.invalid/v1";

        /// <summary>The filter queries the load-models probe runs through the pane's filter.</summary>
        private static readonly string[] FilterQueries = ["b", "model-b"];

        private const int MaxTypedFilters = 20;

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan StayUpLimit = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan StepLimit = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(25);
        private static readonly TimeSpan FrameLimit = TimeSpan.FromSeconds(2);

        private readonly AIProbe _result = new();
        private readonly Lock _gate = new();
        private readonly Stopwatch _clock = new();
        private string _file = string.Empty;
        private string _step = "load";
        private int _finished;
        private volatile bool _stayingUp;
        private AIPane? _pane;
        private AIProvider _shownProvider;
        private string _shownBaseUrl = string.Empty;

        private QaAIRun()
        {
        }

        /// <summary>The run of <paramref name="arguments"/>; null without <c>-HistqAI</c>.</summary>
        public static QaAIRun? Read(IReadOnlyList<string> arguments) =>
            arguments.Contains(QaAIFlags.HookFlag, StringComparer.Ordinal) ? new QaAIRun() : null;

        /// <summary>Runs once <paramref name="ready"/> (never faulting) ends. UI thread.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            string? hook = QaAIFlags.Hook;
            if (hook is "explain" or "explain-wip" or "explain-unstaged")
            {
                // The Explain buttons' run (gate V3): its own probe file.
                new QaAIExplainRun(hook).Start(windows, ready, paths);
                return;
            }

            if (hook is not null && QaAICardRun.Hooks.Contains(hook, StringComparer.Ordinal))
            {
                // The result card's buttons (M9 task 9.6): its own run, the same probe file name.
                new QaAICardRun(hook).Start(windows, ready, paths);
                return;
            }

            if (hook is not null && QaAIFlags.ConflictHooks.Contains(hook, StringComparer.Ordinal))
            {
                // The conflict editor's AI buttons (M9 task 10.4): its own run, the same probe file name.
                new QaAIConflictRun(hook).Start(windows, ready, paths);
                return;
            }

            if (hook is not null && QaAIFlags.ChatHooks.Contains(hook, StringComparer.Ordinal))
            {
                // Catch Up and Ask AI on a failure toast (M9 task 11.4): their own run, the same probe file name.
                new QaAIChatHookRun(hook).Start(windows, ready, paths);
                return;
            }

            if (hook is not null && QaAIFlags.PrHooks.Contains(hook, StringComparer.Ordinal))
            {
                // The pull request page's Resolve with AI and AI menu (M11 task 13.1): their own run, the same probe file.
                new QaAIPrRun(hook).Start(windows, ready, paths);
                return;
            }

            _file = Path.Combine(paths.Root, "Probes", "ai.json");
            _result.Hook = hook is null ? null : DisplayText.Sanitize(hook, 64);
            _result.Options = [.. QaAIFlags.Options.Order(StringComparer.Ordinal).Select(option => DisplayText.Sanitize(option, 64))];
            _result.StubFlag = QaAIFlags.StubGiven;
            _result.StubMode = AIStub.Mode;
            _result.StateDirMode = paths.IsStateDirMode;
            _result.MemoryKeychain = AIKeys.IsInMemory;

            string? refusal = !paths.IsStateDirMode
                ? $"refused: {StatePaths.StateDirFlag} <dir> is required: the AI hooks run only in state-dir runs"
                : !AIStub.IsEnabled
                    ? $"refused: {QaAIFlags.StubFlag} YES|error is required: without it an AI hook would reach a real provider"
                : hook is ("save-key" or "custom-key-origin") && !AIKeys.IsInMemory
                    ? $"refused: {hook} needs {QaAIFlags.KeychainFlag} memory: it removes and saves a key, never in Credential Manager"
                : null;
            if (refusal is null && (hook is null || !SettingsHooks.Contains(hook, StringComparer.Ordinal)))
            {
                // Another phase's hook (its button takes the seam), or none: nothing to run here.
                if (hook is null)
                    _ = RefuseAsync(ready, $"{QaAIFlags.HookFlag} needs a hook (test, load-models, save-key, ...)", refused: false);
                return;
            }

            if (refusal is not null)
            {
                _ = RefuseAsync(ready, refusal, refused: true);
                return;
            }

            _ = Task.Delay(Watchdog).ContinueWith(
                _ =>
                {
                    if (!_stayingUp)
                        Finish($"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes", 3);
                },
                TaskScheduler.Default);
            Application.Current.UnhandledException += (_, e) => Finish(e.Exception.GetType().Name, 1);
            _ = RunAsync(windows, ready, hook!);
        }

        /// <summary>A refused (or flag-less) run: nothing opens, no key is read and nothing is sent; the counts are
        /// taken once the launch's windows are up, then the file is written and the process exits 2.</summary>
        private async Task RefuseAsync(Task ready, string reason, bool refused)
        {
            await ready;
            AIStub.Log($"refused {_result.Hook ?? "none"}: {reason}");
            lock (_gate)
            {
                _result.Refused = refused;
                _result.Outcome = refused ? "refused" : null;
                _result.Refusal = reason;
            }

            RecordCounts();
            await AIStub.FlushLogAsync();
            await Task.Run(() => Finish(reason, 2));
        }

        private async Task RunAsync(WindowManager windows, Task ready, string hook)
        {
            string? failure = null;
            try
            {
                // Resumes on the UI thread (its SynchronizationContext), as every await below.
                await ready;
                await windows.QaSettleAsync(SettleLimit);
                _clock.Start();
                AIPane pane = await OpenAsync(windows);
                switch (hook)
                {
                    case "test":
                        await TestAsync(pane);
                        break;
                    case "load-models":
                        await LoadModelsAsync(pane);
                        break;
                    case "custom-key-origin":
                        await CustomKeyOriginAsync(pane);
                        break;
                    default:
                        await SaveKeyAsync(pane);
                        break;
                }
            }
            catch (Exception error)
            {
                failure = $"{_step}: {error.GetType().Name}: {DisplayText.Sanitize(error.Message, 300)}";
                lock (_gate)
                    _result.FailedStep = _step;
            }

            RecordCounts();
            await AIStub.FlushLogAsync();
            if (failure is null && hook == "load-models" && string.Equals(_result.Outcome, "loaded", StringComparison.Ordinal))
            {
                // The interactive filter check: the app stays up, each typed filter rewrites the file.
                _stayingUp = true;
                lock (_gate)
                    _result.StaysUp = true;
                AIPane.QaFilterTyped = OnFilterTyped;
                _shownProvider = AISetup.Shared.Provider;
                _shownBaseUrl = AISetup.Shared.CustomBaseUrl;
                AISetup.Shared.Changed += OnSetupChanged;
                await Task.Run(() => Record(null, 0));
                // An upper limit off the UI thread, so a hung UI still ends the run.
                _ = Task.Run(async () =>
                {
                    await Task.Delay(StayUpLimit).ConfigureAwait(false);
                    try
                    {
                        RecordCounts();
                        await AIStub.FlushLogAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        // The run always ends, even when the log tail faulted.
                        Finish(null, 0);
                    }
                });
                return;
            }

            windows.QaQuit();
            await Task.Run(() => Finish(failure, failure is null ? 0 : 1));
        }

        /// <summary>Settings at AI, its pane built and its keys and preferences read.</summary>
        private async Task<AIPane> OpenAsync(WindowManager windows)
        {
            _step = "window";
            if (windows.Windows.Count == 0)
                throw new InvalidOperationException("no window is open");
            Step("window");

            _step = "settings";
            // For the whole run: the latest pane (Settings closed and opened again builds a new one) is the one the
            // stay-up records read.
            AIPane.QaCreated += OnPaneCreated;
            windows.OpenSettings("ai");
            SettingsWindow settings = windows.QaSettings ?? throw new InvalidOperationException("the Settings window did not open");
            await WaitAsync(() => settings.Content?.XamlRoot is not null && _pane?.QaLoaded == true, StepLimit,
                "the AI pane did not show with its keys read");

            AISetup setup = AISetup.Shared;
            lock (_gate)
            {
                _result.Provider = setup.Provider.RawValue;
                _result.Model = DisplayText.Sanitize(setup.Model(setup.Provider), 200);
                _result.Ready = setup.IsReady;
            }

            Step("settings");
            return _pane!;
        }

        /// <summary>A pane was built (UI thread): it is the one shown. In the stay-up run the switch and caption records
        /// are taken again after its own Changed handler, so they read it updated.</summary>
        private void OnPaneCreated(AIPane made)
        {
            _pane = made;
            if (!_stayingUp)
                return;
            AISetup.Shared.Changed -= OnSetupChanged;
            AISetup.Shared.Changed += OnSetupChanged;
        }

        private async Task TestAsync(AIPane pane)
        {
            _step = "test";
            AISetup setup = AISetup.Shared;
            if (setup.SetupProblem(setup.Provider) is { } problem)
            {
                AIStub.LogUnavailable("test", problem);
                throw new InvalidOperationException($"Test Connection is unavailable: {problem}");
            }

            if (!AIStub.TakeSeam("test"))
                throw new InvalidOperationException("the test seam was taken already");
            long start = Stopwatch.GetTimestamp();
            Task<double?> frame = NextFrameAsync(start);
            pane.QaClickTest();
            bool running = pane.QaTestState == AITestState.Running;
            double? frameMs = await frame;
            lock (_gate)
            {
                _result.RunningAtClick = running;
                _result.ClickToFrameMs = frameMs;
            }

            await WaitAsync(() => pane.QaTestState is AITestState.Succeeded or AITestState.Failed, StepLimit,
                "Test Connection did not end");
            lock (_gate)
            {
                bool ok = pane.QaTestState == AITestState.Succeeded;
                _result.Outcome = ok ? "ok" : "failed";
                if (ok)
                    _result.TestText = DisplayText.Sanitize(pane.QaTestText, 300);
                else
                    _result.ErrorText = DisplayText.Sanitize(pane.QaTestText, 300);
            }

            Step("test");
        }

        private async Task LoadModelsAsync(AIPane pane)
        {
            _step = "load-models";
            if (!pane.QaCanLoadModels)
            {
                string reason = AISetup.Shared.SetupProblem(AISetup.Shared.Provider) ?? "Load models cannot run";
                AIStub.LogUnavailable("load-models", reason);
                throw new InvalidOperationException($"Load models is unavailable: {reason}");
            }

            if (!AIStub.TakeSeam("load-models"))
                throw new InvalidOperationException("the load-models seam was taken already");
            long start = Stopwatch.GetTimestamp();
            Task<double?> frame = NextFrameAsync(start);
            pane.QaClickLoadModels();
            bool loading = pane.QaModelList == AIModelListState.Loading;
            double? frameMs = await frame;
            lock (_gate)
            {
                _result.RunningAtClick = loading;
                _result.ClickToFrameMs = frameMs;
            }

            await WaitAsync(() => pane.QaModelList is AIModelListState.Loaded or AIModelListState.Failed, StepLimit,
                "Load models did not end");
            IReadOnlyList<string> ids = pane.QaModelIds;
            var filters = new List<FilterProbe>();
            foreach (string query in FilterQueries)
            {
                IReadOnlyList<string> kept = await Task.Run(() => AIPane.FilterModels(ids, query));
                filters.Add(new FilterProbe { Query = query, Ids = [.. kept.Select(id => DisplayText.Sanitize(id, 200))] });
            }

            lock (_gate)
            {
                bool loaded = pane.QaModelList == AIModelListState.Loaded;
                _result.Outcome = loaded ? "loaded" : "failed";
                _result.Ids = [.. ids.Select(id => DisplayText.Sanitize(id, 200))];
                _result.Filters = filters;
                _result.PickerShown = pane.QaModelsPickerShown;
                _result.PickerTitle = pane.QaModelsPickerTitle;
                if (!loaded)
                    _result.ErrorText = DisplayText.Sanitize(pane.QaModelListError, 300);
            }

            Step("load-models");
        }

        private async Task SaveKeyAsync(AIPane pane)
        {
            _step = "save-key";
            AISetup setup = AISetup.Shared;
            AIProvider provider = setup.Provider;
            if (!provider.RequiresApiKey || !AIKeys.IsInMemory)
            {
                string reason = provider.RequiresApiKey ? "the key store is not the memory one" : "the provider takes no key";
                AIStub.LogUnavailable("save-key", reason);
                throw new InvalidOperationException($"save-key is unavailable: {reason}");
            }

            if (!AIStub.TakeSeam("save-key"))
                throw new InvalidOperationException("the save-key seam was taken already");
            // The in-memory store only: the seam never removes a real key.
            await pane.QaRemoveKeyAsync();
            // The store itself (memory), not the setup's flag the remove clears first; only booleans are kept.
            bool storedBefore = await AIKeys.KeyAsync(provider) is not null;
            lock (_gate)
            {
                _result.KeyStoredBeforeSave = storedBefore;
                _result.KeyGoneBeforeSave = !storedBefore;
            }

            long start = Stopwatch.GetTimestamp();
            Task<double?> frame = NextFrameAsync(start);
            pane.QaSaveKey(AIStub.FakeKey);
            bool busy = pane.QaKeyBusy;
            bool cleared = pane.QaKeyBoxEmpty;
            double? frameMs = await frame;
            lock (_gate)
            {
                _result.RunningAtClick = busy;
                _result.KeyFieldClearedAtClick = cleared;
                _result.ClickToFrameMs = frameMs;
            }

            await WaitAsync(() => pane.QaSaveDone && !pane.QaKeyBusy, StepLimit, "Save did not end");
            // Read from the store and compared in memory; only the booleans are kept.
            string? stored = await AIKeys.KeyAsync(provider);
            bool isFake = string.Equals(stored, AIStub.FakeKey, StringComparison.Ordinal);
            lock (_gate)
            {
                _result.Outcome = pane.QaSaveFailure is null ? "saved" : "notSaved";
                if (pane.QaSaveFailure is { } failure)
                    _result.ErrorText = DisplayText.Sanitize(failure, 300);
                _result.KeyStoredAfter = stored is not null;
                _result.KeyIsFakeKey = isFake;
            }

            Step("save-key");
        }

        /// <summary>Windows: the custom key saved at <see cref="FirstOrigin"/> is sent there and not to
        /// <see cref="SecondOrigin"/> (see the class summary). Only booleans and the pane's texts are kept.</summary>
        private async Task CustomKeyOriginAsync(AIPane pane)
        {
            _step = "custom-key-origin";
            AISetup setup = AISetup.Shared;
            if (!AIKeys.IsInMemory)
            {
                AIStub.LogUnavailable("custom-key-origin", "the key store is not the memory one");
                throw new InvalidOperationException("custom-key-origin is unavailable: the key store is not the memory one");
            }

            if (!AIStub.TakeSeam("custom-key-origin"))
                throw new InvalidOperationException("the custom-key-origin seam was taken already");
            setup.SetProvider(AIProvider.Custom);
            if (setup.Model(AIProvider.Custom).Length == 0)
                setup.SetTypedModel("stub-model-a", AIProvider.Custom);
            setup.SetCustomBaseUrl(FirstOrigin);
            // The in-memory store only: the seam never removes a real key.
            await pane.QaRemoveKeyAsync();
            lock (_gate)
            {
                _result.Provider = setup.Provider.RawValue;
                _result.Model = DisplayText.Sanitize(setup.Model(setup.Provider), 200);
            }

            long start = Stopwatch.GetTimestamp();
            Task<double?> frame = NextFrameAsync(start);
            pane.QaSaveKey(AIStub.FakeKey);
            bool busy = pane.QaKeyBusy;
            double? frameMs = await frame;
            await WaitAsync(() => pane.QaSaveDone && !pane.QaKeyBusy, StepLimit, "Save did not end");
            bool storedAtFirst = setup.KeyStored.TryGetValue(AIProvider.Custom, out bool first) && first;
            lock (_gate)
            {
                _result.RunningAtClick = busy;
                _result.ClickToFrameMs = frameMs;
                _result.KeyStoredAtFirst = storedAtFirst;
                if (pane.QaSaveFailure is { } failure)
                    _result.ErrorText = DisplayText.Sanitize(failure, 300);
            }

            string testAtFirst = await RunTestAsync(pane);
            setup.SetCustomBaseUrl(SecondOrigin);
            bool storedAtSecond = setup.KeyStored.TryGetValue(AIProvider.Custom, out bool second) && second;
            bool boxShown = pane.QaKeyBoxShown;
            bool removeShown = pane.QaRemoveShown;
            bool noted = pane.QaKeyCaption.Contains("a.stub.invalid", StringComparison.Ordinal);
            string testAtSecond = await RunTestAsync(pane);
            lock (_gate)
            {
                _result.TestAtFirst = testAtFirst;
                _result.KeyStoredAtSecond = storedAtSecond;
                _result.KeyBoxShownAtSecond = boxShown;
                _result.RemoveShownAtSecond = removeShown;
                _result.KeyNoteAtSecond = noted;
                _result.TestAtSecond = testAtSecond;
                _result.Outcome = "checked";
            }

            Step("custom-key-origin");
        }

        /// <summary>Test Connection through the pane, to its end: <c>ok</c> or <c>failed</c>.</summary>
        private static async Task<string> RunTestAsync(AIPane pane)
        {
            pane.QaClickTest();
            await WaitAsync(() => pane.QaTestState is AITestState.Succeeded or AITestState.Failed, StepLimit,
                "Test Connection did not end");
            return pane.QaTestState == AITestState.Succeeded ? "ok" : "failed";
        }

        /// <summary>A filter typed in the loaded models' picker (load-models stays up): kept and written. UI
        /// thread.</summary>
        private void OnFilterTyped(string query, IReadOnlyList<string> ids)
        {
            lock (_gate)
            {
                _result.TypedFilters ??= [];
                if (_result.TypedFilters.Count >= MaxTypedFilters)
                    _result.TypedFilters.RemoveAt(0);
                _result.TypedFilters.Add(new FilterProbe
                {
                    Query = DisplayText.Sanitize(query, 64),
                    Ids = [.. ids.Select(id => DisplayText.Sanitize(id, 200))],
                    Ms = Math.Round(_clock.Elapsed.TotalMilliseconds, 1),
                });
            }

            RecordCounts();
            _ = Task.Run(() => Record(null, 0));
        }

        /// <summary>The real clicks of the stay-up run (load-models): a provider switch (the pane's details already show
        /// the new provider in the switch's own call, then the ms to the next frame) and a base URL change (the pane's
        /// caption then: its error text, or null for the hint). Each one written to the file. UI thread.</summary>
        private void OnSetupChanged(object? sender, EventArgs e)
        {
            AISetup setup = AISetup.Shared;
            if (_pane is not { } pane)
                return;
            if (setup.Provider != _shownProvider)
            {
                _shownProvider = setup.Provider;
                long start = Stopwatch.GetTimestamp();
                var record = new SwitchProbe
                {
                    Provider = setup.Provider.RawValue,
                    DetailsShownInCall = string.Equals(pane.QaDetailsTitle, setup.Provider.DisplayName, StringComparison.Ordinal),
                    Ms = Math.Round(_clock.Elapsed.TotalMilliseconds, 1),
                };
                _ = RecordSwitchAsync(record, start);
            }

            if (!string.Equals(setup.CustomBaseUrl, _shownBaseUrl, StringComparison.Ordinal))
            {
                _shownBaseUrl = setup.CustomBaseUrl;
                lock (_gate)
                {
                    _result.BaseUrlCaptions ??= [];
                    if (_result.BaseUrlCaptions.Count >= MaxTypedFilters)
                        _result.BaseUrlCaptions.RemoveAt(0);
                    _result.BaseUrlCaptions.Add(new CaptionProbe
                    {
                        Error = pane.QaBaseUrlError is { } error ? DisplayText.Sanitize(error, 300) : null,
                        Ms = Math.Round(_clock.Elapsed.TotalMilliseconds, 1),
                    });
                }

                _ = Task.Run(() => Record(null, 0));
            }
        }

        private async Task RecordSwitchAsync(SwitchProbe record, long start)
        {
            record.FrameMs = await NextFrameAsync(start);
            lock (_gate)
            {
                _result.ProviderSwitches ??= [];
                if (_result.ProviderSwitches.Count >= MaxTypedFilters)
                    _result.ProviderSwitches.RemoveAt(0);
                _result.ProviderSwitches.Add(record);
            }

            await Task.Run(() => Record(null, 0));
        }

        /// <summary>The ms from <paramref name="start"/> to the next CompositionTarget.Rendering; null when no frame
        /// came within <see cref="FrameLimit"/>. UI thread.</summary>
        private static async Task<double?> NextFrameAsync(long start)
        {
            var drawn = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<object>? handler = null;
            handler = (_, _) =>
            {
                CompositionTarget.Rendering -= handler;
                drawn.TrySetResult(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            };
            CompositionTarget.Rendering += handler;
            Task first = await Task.WhenAny(drawn.Task, Task.Delay(FrameLimit));
            if (first != drawn.Task)
            {
                CompositionTarget.Rendering -= handler;
                return null;
            }

            return Math.Round(await drawn.Task, 2);
        }

        private void RecordCounts()
        {
            lock (_gate)
            {
                _result.Requests = new RequestCounts
                {
                    Ai = AIHttp.RequestCount,
                    StubAnswered = AIStub.Answered,
                    NonStub = AIStub.NonStub,
                    Hosting = AIStub.HostingRequests,
                };
            }
        }

        private void Step(string id)
        {
            lock (_gate)
                _result.Steps.Add(new StepProbe { Id = id, Ms = Math.Round(_clock.Elapsed.TotalMilliseconds, 1) });
        }

        private static async Task WaitAsync(Func<bool> done, TimeSpan limit, string what)
        {
            var clock = Stopwatch.StartNew();
            while (!done())
            {
                if (clock.Elapsed >= limit)
                    throw new TimeoutException($"{what} within {limit.TotalSeconds} s");
                await Task.Delay(Poll);
            }
        }

        /// <summary><see cref="Record"/>, then exits with <paramref name="code"/>; only the first call (any
        /// thread).</summary>
        private void Finish(string? error, int code)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            Record(error, code);
            Environment.Exit(code);
        }

        /// <summary>Writes ai.json (<c>ok</c> without <paramref name="error"/>, <c>exit</c> the code the run ends
        /// with). A failed write is only traced: the exit code still tells. Any thread.</summary>
        private void Record(string? error, int code)
        {
            try
            {
                lock (_gate)
                {
                    _result.Ok = error is null;
                    _result.Error = error;
                    _result.Exit = code;
                    Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                    File.WriteAllText(_file, JsonSerializer.Serialize(_result, QaFlags.JsonOptions));
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                Trace.WriteLine($"Histq: ai.json not written: {failure.GetType().Name}");
            }
        }

        /// <summary>Probes\ai.json.</summary>
        private sealed class AIProbe
        {
            public string? Hook { get; set; }
            public List<string> Options { get; set; } = [];
            public bool StubFlag { get; set; }
            public string? StubMode { get; set; }
            public bool StateDirMode { get; set; }
            public bool MemoryKeychain { get; set; }
            public bool Refused { get; set; }
            public string? Refusal { get; set; }
            public bool Ok { get; set; }
            public string? Error { get; set; }
            public int Exit { get; set; }
            public string? FailedStep { get; set; }
            public bool StaysUp { get; set; }
            public string? Provider { get; set; }
            public string? Model { get; set; }
            public bool? Ready { get; set; }
            public string? Outcome { get; set; }
            public string? TestText { get; set; }
            public string? ErrorText { get; set; }
            public bool? RunningAtClick { get; set; }
            public double? ClickToFrameMs { get; set; }
            public List<string>? Ids { get; set; }
            public List<FilterProbe>? Filters { get; set; }
            public List<FilterProbe>? TypedFilters { get; set; }
            public List<SwitchProbe>? ProviderSwitches { get; set; }
            public List<CaptionProbe>? BaseUrlCaptions { get; set; }
            public bool? PickerShown { get; set; }
            public string? PickerTitle { get; set; }
            public bool? KeyStoredBeforeSave { get; set; }
            public bool? KeyGoneBeforeSave { get; set; }
            public bool? KeyFieldClearedAtClick { get; set; }
            public bool? KeyStoredAfter { get; set; }
            public bool? KeyIsFakeKey { get; set; }
            public bool? KeyStoredAtFirst { get; set; }
            public string? TestAtFirst { get; set; }
            public bool? KeyStoredAtSecond { get; set; }
            public bool? KeyBoxShownAtSecond { get; set; }
            public bool? RemoveShownAtSecond { get; set; }
            public bool? KeyNoteAtSecond { get; set; }
            public string? TestAtSecond { get; set; }
            public RequestCounts? Requests { get; set; }
            public List<StepProbe> Steps { get; set; } = [];
        }

        private sealed class FilterProbe
        {
            public string Query { get; set; } = string.Empty;
            public List<string> Ids { get; set; } = [];
            public double? Ms { get; set; }
        }

        private sealed class SwitchProbe
        {
            public string Provider { get; set; } = string.Empty;
            public bool DetailsShownInCall { get; set; }
            public double? FrameMs { get; set; }
            public double Ms { get; set; }
        }

        private sealed class CaptionProbe
        {
            public string? Error { get; set; }
            public double Ms { get; set; }
        }

        private sealed class RequestCounts
        {
            public long Ai { get; set; }
            public long StubAnswered { get; set; }
            public long NonStub { get; set; }
            public long Hosting { get; set; }
        }

        private sealed class StepProbe
        {
            public string Id { get; set; } = string.Empty;
            public double Ms { get; set; }
        }
    }
}

namespace Histq.App.Settings
{
    /// <summary>What <see cref="QaAIRun"/> drives in Settings › AI, through the pane's own handlers.</summary>
    internal sealed partial class AIPane
    {
        /// <summary>A pane was built (UI thread): the run takes it.</summary>
        internal static Action<AIPane>? QaCreated;

        /// <summary>A filter typed in the loaded models' picker, with the ids it keeps (UI thread).</summary>
        internal static Action<string, IReadOnlyList<string>>? QaFilterTyped;

        private bool _qaSaveDone;
        private string? _qaSaveFailure;

        partial void QaCreatedHook() => QaCreated?.Invoke(this);

        partial void QaFiltered(string query, IReadOnlyList<string> ids) => QaFilterTyped?.Invoke(query, ids);

        partial void QaSaveStarted()
        {
            _qaSaveDone = false;
            _qaSaveFailure = null;
        }

        partial void QaSaveEnded(string? failure)
        {
            _qaSaveFailure = failure;
            _qaSaveDone = true;
        }

        /// <summary>The pane shows its groups: its keys and preferences are read.</summary>
        internal bool QaLoaded => _setup.KeysLoaded && _preferencesLoaded && _content.Visibility == Visibility.Visible;

        internal AITestState QaTestState => _testState;

        /// <summary>Test connection's success or failure text (the pane's own wording).</summary>
        internal string QaTestText => _testText;

        /// <summary>Test Connection, as its button runs it.</summary>
        internal void QaClickTest() => RunTest(Provider);

        internal AIModelListState QaModelList => _modelList;

        internal IReadOnlyList<string> QaModelIds => _modelIds;

        internal string QaModelListError => _modelListError;

        /// <summary>Load models can run for the provider shown.</summary>
        internal bool QaCanLoadModels => CanLoadModels(Provider);

        /// <summary>Load models, as its button runs it.</summary>
        internal void QaClickLoadModels() => LoadModels(Provider);

        /// <summary>The "N models" picker shows.</summary>
        internal bool QaModelsPickerShown => _modelsButton.Visibility == Visibility.Visible;

        internal string? QaModelsPickerTitle => _modelsButton.Content as string;

        /// <summary>The provider details group's title (the provider shown).</summary>
        internal string QaDetailsTitle => _detailsTitle.Text;

        /// <summary>The base URL row's error text; null while it shows the hint.</summary>
        internal string? QaBaseUrlError =>
            string.Equals(_baseUrlCaption.Text, BaseUrlHint, StringComparison.Ordinal) ? null : _baseUrlCaption.Text;

        /// <summary>Removes the provider's key as the Mac's seam does (the setup's own remove, not the button).</summary>
        internal async Task QaRemoveKeyAsync()
        {
            await _setup.RemoveKeyAsync(Provider);
            Refresh();
        }

        /// <summary>Types <paramref name="key"/> in the key box and presses Save, as the user does.</summary>
        internal void QaSaveKey(string key)
        {
            _keyBox.Password = key;
            SaveKey(Provider);
        }

        internal bool QaKeyBusy => _keyBusy;

        internal bool QaKeyBoxEmpty => _keyBox.Password.Length == 0;

        /// <summary>The key box shows (no key counts as stored for the provider).</summary>
        internal bool QaKeyBoxShown => _keyBox.Visibility == Visibility.Visible;

        /// <summary>The key row offers Remove.</summary>
        internal bool QaRemoveShown => _removeKey.Visibility == Visibility.Visible;

        /// <summary>The key row's caption (hint, note or error).</summary>
        internal string QaKeyCaption => _keyCaption.Text;

        /// <summary>The last Save ended (saved or refused).</summary>
        internal bool QaSaveDone => _qaSaveDone;

        /// <summary>Why the last Save failed (the toast's text); null when it saved.</summary>
        internal string? QaSaveFailure => _qaSaveFailure;
    }
}

namespace Histq.App
{
    /// <summary>
    /// <c>-HistqAIChatAsk &lt;text&gt;</c> (QA builds only; M9 task 7.5, gate V2; the Mac's chat seam, AIStub.swift
    /// 135-163 and AIChatPanel.swift at ee39bcc): the AI chat on the AI stub, measured into
    /// <c>&lt;stateDir&gt;\Probes\ai-chat.json</c> and graded by <c>windows/scripts/qa-data.sh check-ai-chat</c>. Once
    /// the launch's windows settled, the front window's selected tab's bubble is clicked through its own click handler
    /// (the card opens in that call), then, once the AI is ready, <c>chat-ask "&lt;text&gt;"</c> is logged and the text
    /// asked; the run waits until no turn runs (the stub sends <c>-HistqAIChatSend</c> from the first answer's end), then
    /// quits as File › Exit saves and exits 0 (1 when a step failed, 3 when not done in 3 minutes). An empty text only
    /// opens the card: the app then stays up for real clicks (each turn and click writes the file again) until its window
    /// closes, or 30 minutes.
    /// <para>
    /// From one persistent CompositionTarget.Rendering handler and Stopwatch stamps (the stub's clock,
    /// <see cref="AIStub.StreamRecord"/>) it records: each bubble click that opens the card (<c>bubbleClicks</c>: the card
    /// shown in the click's own call for the scripted click, the card visible at the next Rendering, <c>sameFrame</c>,
    /// <c>frameMs</c>); for the first chat answer stream (<c>streaming</c>): its first chunk write to the next Rendering
    /// after the answer entry's first words drawn (<c>firstWordsMs</c>, <c>AIChatMessageView.QaTextDrawn</c> with text
    /// for the entry the answer streams into, never another entry drawn again meanwhile), the text updates
    /// while it streams (<c>updates</c>, <c>updatesPerSecondMax</c> over any 1 s, <c>updatesPerSecondMean</c>), the
    /// longest gap between Rendering events from its first chunk to its turn's end (<c>longestFrameGapMs</c>); the turns
    /// (<c>turns</c>), the tool rows as drawn (<c>toolRows</c>), the answer's code cards (<c>codeCards</c>) and length
    /// (<c>answerLength</c>), each chat stream of the stub (<c>streams</c>) and the request counts (<c>requests</c>).
    /// </para>
    /// <para>
    /// A turn stopped (<c>stop</c>): Stop (a real click, or <c>-HistqAIChatStop &lt;n&gt;</c>: the run clicks Stop after
    /// the answer's nth text update), the tab closed (Ctrl+W / Ctrl+F4 stamped from the root's shortcut handler, before it runs) or the window closed (AppWindow.Closing): <c>trigger</c> (<c>stop-button</c>,
    /// <c>scripted</c>, <c>tab</c>, <c>window</c>; with no request stamped, <c>tab-released</c> when the bubble was
    /// released, else <c>other</c>), <c>requestStamped</c> (true only when a Stop click, a close request or Ctrl+W /
    /// Ctrl+F4 set the request's time; else it is the stop's own), the request's and the stop's time, then the last stub
    /// chunk write of any stream after the request (<c>stopToLastChunkMs</c>, negative when none came after it),
    /// <c>chunksAfterStop</c> and whether the answer's stream was dropped (<c>streamStopped</c>). The file is written at
    /// the stop and when the window closes, in that call, and once more as the process exits (ai.log flushed first), so a
    /// closed window keeps it; a stopped run then quits after a second.
    /// </para>
    /// <para>
    /// Without the stub (no flag, another value, or no state dir) the run refuses before anything is clicked or asked:
    /// <c>refused</c> true, its reason, the counts and exit 2. Never a key: texts are the chat's own (sanitized), the
    /// rest booleans, counts and ms.
    /// </para>
    /// </summary>
    internal sealed class QaAIChatRun
    {
        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan StayUpLimit = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan StepLimit = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan TurnLimit = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan StopSettle = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan StopFallback = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(25);

        private const int MaxFrames = 20_000;
        private const int MaxUpdates = 5_000;
        private const int MaxDraws = 5_000;
        private const int MaxClicks = 20;
        private const int MaxTurns = 20;

        private readonly ChatProbe _result = new();
        private readonly Lock _gate = new();
        private readonly long _origin = Stopwatch.GetTimestamp();
        private readonly List<long> _frames = [];
        private readonly List<long> _updates = [];
        private readonly List<long> _turnEnds = [];
        private readonly List<Draw> _draws = [];
        private readonly List<Draw> _pendingDraws = [];
        private readonly List<(BubbleClickProbe Click, AIChatBubble Bubble, long At)> _pendingClicks = [];
        private DispatcherQueue? _dispatcher;
        private string _file = string.Empty;
        private string _step = "load";
        private int _finished;
        private volatile bool _stayingUp;
        private bool _oneMoreFrame;
        private bool _scriptedClick;
        private bool _scriptedStop;
        private bool _stopQueued;
        private int _answerUpdates;
        private long _stopClickAt;
        private bool _stopClickScripted;
        private long _closingAt;
        private long _tabCloseKeyAt;
        private AIChatBubble? _bubble;
        private AIChatModel? _model;
        private Guid? _answerEntry;
        private StopProbe? _stop;
        private long _stopRequestedAt;
        private long _stoppedAt;
        private int _sentAtStop;

        private QaAIChatRun()
        {
        }

        /// <summary>The run of <paramref name="arguments"/>; null without <c>-HistqAIChatAsk</c>.</summary>
        public static QaAIChatRun? Read(IReadOnlyList<string> arguments) =>
            arguments.Contains(QaAIFlags.ChatAskFlag, StringComparer.Ordinal) ? new QaAIChatRun() : null;

        /// <summary>Runs once <paramref name="ready"/> (never faulting) ends. UI thread.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            if (QaAIFlags.ChatCardGiven)
            {
                // A setting card (M9 task 12.4): its own run and probe file (Probes\ai.json), never ai-chat.json.
                new QaAISettingCardRun().Start(windows, ready, paths);
                return;
            }

            _file = Path.Combine(paths.Root, "Probes", "ai-chat.json");
            _dispatcher = DispatcherQueue.GetForCurrentThread();
            lock (_gate)
            {
                _result.StubFlag = QaAIFlags.StubGiven;
                _result.StubMode = AIStub.Mode;
                _result.StateDirMode = paths.IsStateDirMode;
                _result.MemoryKeychain = AIKeys.IsInMemory;
                _result.AskGiven = QaAIFlags.ChatAsk is { } ask && ask.Trim().Length > 0;
                _result.SendGiven = QaAIFlags.ChatSend is not null;
                _result.AnswerFileGiven = QaAIFlags.StubAnswer is not null;
                _result.StopAfterUpdates = QaAIFlags.ChatStop;
            }

            string? refusal = !paths.IsStateDirMode
                ? $"refused: {StatePaths.StateDirFlag} <dir> is required: the AI chat run works only in state-dir runs"
                : !AIStub.IsEnabled
                    ? $"refused: {QaAIFlags.StubFlag} YES|error is required: without it the chat would reach a real provider"
                    : null;
            if (refusal is not null)
            {
                _ = RefuseAsync(ready, refusal);
                return;
            }

            AIChatBubble.QaToggled += OnToggled;
            AIChatPanel.QaStopping += OnStopClicked;
            AIChatMessageView.QaDrawn += OnDrawn;
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            _ = Task.Delay(Watchdog).ContinueWith(
                _ =>
                {
                    if (!_stayingUp)
                        Finish($"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes", 3, "watchdog");
                },
                TaskScheduler.Default);
            Application.Current.UnhandledException += (_, e) => Finish(e.Exception.GetType().Name, 1, "crash");
            _ = RunAsync(windows, ready);
        }

        /// <summary>A refused run: nothing is clicked or asked; the counts are taken once the launch's windows are up,
        /// then the file is written and the process exits 2.</summary>
        private async Task RefuseAsync(Task ready, string reason)
        {
            await ready;
            AIStub.Log($"refused chat-ask: {reason}");
            lock (_gate)
            {
                _result.Refused = true;
                _result.Refusal = reason;
            }

            RecordCounts();
            await AIStub.FlushLogAsync();
            await Task.Run(() => Finish(reason, 2, "refused"));
        }

        private async Task RunAsync(WindowManager windows, Task ready)
        {
            string? failure = null;
            try
            {
                // Resumes on the UI thread (its SynchronizationContext), as every await below.
                await ready;
                await windows.QaSettleAsync(SettleLimit);
                _step = "window";
                if (windows.Windows.Count == 0)
                    throw new InvalidOperationException("no window is open");
                foreach (MainWindow window in windows.Windows)
                    Watch(window);
                CompositionTarget.Rendering += OnRendering;
                Step("window");

                _step = "bubble";
                if (!await UntilAsync(() => FirstBubble(windows) is { QaLogoShown: true }, StepLimit))
                {
                    throw new InvalidOperationException(
                        "the first tab's AI bubble did not show (no repo tab, AI features off or the bubble hidden)");
                }

                AIChatBubble bubble = FirstBubble(windows)!;
                AIChatModel model = bubble.Model;
                _bubble = bubble;
                _model = model;
                model.TextUpdated += OnTextUpdated;
                model.TurnEnded += OnTurnEnded;
                Step("bubble");

                _step = "open";
                if (!model.IsExpanded)
                {
                    _scriptedClick = true;
                    try
                    {
                        bubble.QaClickLogo();
                    }
                    finally
                    {
                        _scriptedClick = false;
                    }

                    lock (_gate)
                    {
                        if (_result.BubbleClicks.LastOrDefault() is { Scripted: true } click)
                            click.CardShownInCall = bubble.QaCardShown;
                    }

                    if (!await UntilAsync(() => { lock (_gate) return _pendingClicks.Count == 0; }, StepLimit))
                        throw new TimeoutException("no frame came after the bubble click");
                }

                Step("open");

                _step = "ready";
                AISetup setup = AISetup.Shared;
                if (!await UntilAsync(() => setup.IsReady, StepLimit))
                {
                    string problem = setup.SetupProblem(setup.Provider) ?? "not ready";
                    AIStub.Log($"unavailable chat-ask: {problem}");
                    throw new InvalidOperationException($"the AI is not ready: {problem}");
                }

                lock (_gate)
                {
                    _result.Provider = setup.Provider.RawValue;
                    _result.Model = DisplayText.Sanitize(setup.Model(setup.Provider), 200);
                    _result.NativeTools = setup.Provider.SupportsNativeTools;
                }

                Step("ready");

                string text = AIStub.TakeChatAsk() ?? throw new InvalidOperationException("the chat-ask text was taken already");
                if (text.Trim().Length == 0)
                {
                    StayUp();
                    return;
                }

                _step = "ask";
                AIStub.Log($"chat-ask {AIStub.Quoted(text)}");
                model.Ask(text);
                if (!model.IsGenerating)
                    throw new InvalidOperationException("the ask started no turn");
                Step("ask");

                _step = "turns";
                // The ask's turn, then the -HistqAIChatSend follow-up the stub sends from its end, until none runs.
                if (!await UntilAsync(() => _result.Turns.Count > 0 && !model.IsGenerating, TurnLimit))
                    throw new TimeoutException($"the chat turns did not end within {TurnLimit.TotalSeconds} s");
                Step("turns");
                if (_stop is not null)
                {
                    // A chunk the stop did not prevent shows up in this second.
                    await Task.Delay(StopSettle);
                }

                Snapshot();
                // On the UI thread, never blocked on: the chat file is written before the quit.
                await model.PendingStore;
            }
            catch (Exception error)
            {
                failure = $"{_step}: {error.GetType().Name}: {DisplayText.Sanitize(error.Message, 300)}";
                lock (_gate)
                    _result.FailedStep = _step;
            }

            RecordCounts();
            await AIStub.FlushLogAsync();
            windows.QaQuit();
            string endedBy = _stop is null ? "finished" : "stopped";
            await Task.Run(() => Finish(failure, failure is null ? 0 : 1, endedBy));
        }

        /// <summary>The front window's selected tab's bubble; null while its repo layout is not mounted.</summary>
        private static AIChatBubble? FirstBubble(WindowManager windows)
        {
            if (windows.Windows.Count == 0 || windows.Windows[0] is not { } window || window.Tabs.SelectedTabId is not { } id)
                return null;
            return window.QaContentHost.MenuHostOf(id) is RepoLayoutView layout ? layout.ChatBubble : null;
        }

        /// <summary>An empty <c>-HistqAIChatAsk</c>: the card only opened; the app stays up for real clicks.</summary>
        private void StayUp()
        {
            _stayingUp = true;
            lock (_gate)
                _result.StaysUp = true;
            Step("stay-up");
            RecordCounts();
            _ = Task.Run(() => Record(null, null, null));
            // An upper limit off the UI thread, so a hung UI still ends the run.
            _ = Task.Run(async () =>
            {
                await Task.Delay(StayUpLimit).ConfigureAwait(false);
                try
                {
                    RecordCounts();
                    await AIStub.FlushLogAsync().ConfigureAwait(false);
                }
                finally
                {
                    Finish(null, 0, "stay-up-limit");
                }
            });
        }

        /// <summary>The window's close request (alt+F4, its close button), Ctrl+W / Ctrl+F4 and its close.</summary>
        private void Watch(MainWindow window)
        {
            window.AppWindow.Closing += (_, _) => Interlocked.Exchange(ref _closingAt, Stopwatch.GetTimestamp());
            // From the shortcut handler itself, before it runs Close Tab: a handler of this run's own on the window's root
            // comes after it (added later on the same element), so the turn had already stopped by then (M11 phase 3).
            Accelerators.QaKeyDown += (from, key) =>
            {
                if (ReferenceEquals(from, window))
                    OnKeyDown(key);
            };
            window.Closed += (_, _) => OnWindowClosed();
        }

        private void OnKeyDown(VirtualKey key)
        {
            if (key is VirtualKey.W or VirtualKey.F4
                && InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down))
            {
                Interlocked.Exchange(ref _tabCloseKeyAt, Stopwatch.GetTimestamp());
            }
        }

        /// <summary>A window closed (UI thread): the file is written in this call, as the run's end (<c>window-closed</c>,
        /// exit 0; a later end writes its own), as the process may end next.</summary>
        private void OnWindowClosed()
        {
            lock (_gate)
                _result.WindowClosed = true;
            RecordCounts();
            if (Volatile.Read(ref _finished) == 0)
                Record(null, 0, "window-closed");
        }

        /// <summary>The process ends (the last window closed, or Finish): ai.log flushed (at most a second), then the
        /// file written for the last time, unless the run finished already.</summary>
        private void OnProcessExit(object? sender, EventArgs e)
        {
            if (Volatile.Read(ref _finished) == 1)
                return;
            try
            {
                AIStub.FlushLogAsync().Wait(TimeSpan.FromSeconds(1));
            }
            catch (AggregateException)
            {
                // The log's own failures are traced by AIStub.
            }

            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            RecordCounts();
            bool closed;
            lock (_gate)
                closed = _result.WindowClosed;
            Record(null, 0, closed ? "window-closed" : "process-exit");
        }

        // Hooks (UI thread).

        private void OnRendering(object? sender, object e)
        {
            long now = Stopwatch.GetTimestamp();
            List<BubbleClickProbe>? measured = null;
            lock (_gate)
            {
                foreach ((BubbleClickProbe click, AIChatBubble bubble, long at) in _pendingClicks)
                {
                    click.FrameMs = Ms(now - at);
                    click.CardVisibleAtFrame = bubble.QaCardShown;
                    click.PlaceholderAtFrame = bubble.Panel?.ShowsPlaceholder;
                    click.SameFrame = click.CardVisibleAtFrame;
                    (measured ??= []).Add(click);
                }

                _pendingClicks.Clear();
                foreach (Draw draw in _pendingDraws)
                    draw.FrameAt = now;
                _pendingDraws.Clear();
                bool streaming = _model?.IsGenerating == true;
                if ((streaming || _oneMoreFrame) && _frames.Count < MaxFrames)
                    _frames.Add(now);
                _oneMoreFrame = streaming;
            }

            if (measured is not null && _stayingUp)
                _ = Task.Run(() => Record(null, null, null));
        }

        /// <summary>A bubble's logo was clicked, about to toggle its card (the scripted click or a real one).</summary>
        private void OnToggled(AIChatBubble bubble, bool expanding)
        {
            if (!expanding)
                return;
            long now = Stopwatch.GetTimestamp();
            lock (_gate)
            {
                if (_result.BubbleClicks.Count >= MaxClicks)
                    return;
                var click = new BubbleClickProbe { Ms = Rel(now), Scripted = _scriptedClick };
                _result.BubbleClicks.Add(click);
                _pendingClicks.Add((click, bubble, now));
            }
        }

        private void OnDrawn(Guid entryId, int length)
        {
            if (length <= 0)
                return;
            long now = Stopwatch.GetTimestamp();
            lock (_gate)
            {
                if (_draws.Count >= MaxDraws)
                    return;
                var draw = new Draw(now, entryId, length);
                _draws.Add(draw);
                _pendingDraws.Add(draw);
            }
        }

        private void OnTextUpdated(Guid entryId)
        {
            if (_model is not { IsGenerating: true })
                return;
            long now = Stopwatch.GetTimestamp();
            lock (_gate)
            {
                if (_updates.Count < MaxUpdates)
                    _updates.Add(now);
                // The entry the first answer streams into: its first update after the answer's first chunk.
                if (_answerEntry is null && FirstAnswer() is { FirstChunkAt: > 0 } streamed && now >= streamed.FirstChunkAt)
                    _answerEntry = entryId;
            }

            // -HistqAIChatStop <n>: Stop after the answer's nth update, on its own dispatcher turn (as a click).
            if (QaAIFlags.ChatStop is not { } n || _stopQueued || FirstAnswer() is not { FirstChunkAt: > 0 } answer
                || now < answer.FirstChunkAt || ++_answerUpdates < n)
            {
                return;
            }

            _stopQueued = true;
            _dispatcher?.TryEnqueue(() =>
            {
                if (_bubble?.Panel is not { } panel || _model is not { IsGenerating: true })
                    return;
                _scriptedStop = true;
                try
                {
                    panel.QaClickStop();
                }
                finally
                {
                    _scriptedStop = false;
                }
            });
        }

        private void OnStopClicked(AIChatPanel panel)
        {
            Interlocked.Exchange(ref _stopClickAt, Stopwatch.GetTimestamp());
            _stopClickScripted = _scriptedStop;
        }

        private void OnTurnEnded(AIChatTurnEnd end)
        {
            long now = Stopwatch.GetTimestamp();
            bool stopped = end.Outcome == AIChatTurnOutcome.Stopped;
            lock (_gate)
            {
                _turnEnds.Add(now);
                if (_result.Turns.Count < MaxTurns)
                {
                    _result.Turns.Add(new TurnProbe
                    {
                        LogName = DisplayText.Sanitize(end.LogName, 64),
                        Outcome = end.Outcome switch
                        {
                            AIChatTurnOutcome.Finished => "finished",
                            AIChatTurnOutcome.Failed => "failed",
                            _ => "stopped",
                        },
                        ReplyLength = end.ReplyLength,
                        Error = end.Error is { } error ? DisplayText.Sanitize(error, 300) : null,
                        EndMs = Rel(now),
                    });
                }

                if (stopped && _stop is null)
                    _stop = StopOf(now);
            }

            Snapshot();
            RecordCounts();
            if (!stopped)
            {
                _ = Task.Run(() => Record(null, null, null));
                return;
            }

            // In this call: a closing window may end the process next.
            Record(null, null, null);
            if (_stayingUp)
                return;
            // The UI path quits after StopSettle; this ends a run whose UI thread is gone (its window closed).
            _ = Task.Run(async () =>
            {
                await Task.Delay(StopFallback).ConfigureAwait(false);
                try
                {
                    RecordCounts();
                    await AIStub.FlushLogAsync().ConfigureAwait(false);
                }
                finally
                {
                    Finish(null, 0, "stopped");
                }
            });
        }

        /// <summary>The first stop's record: its trigger is the latest request at most a few seconds old (a Stop click,
        /// the window's close, Ctrl+W), with <c>requestStamped</c> true; none: the request time is the stop's own and the
        /// trigger <c>tab-released</c> when its bubble is released on the next turn, else <c>other</c> (never a stamped
        /// trigger). Under the gate.</summary>
        private StopProbe StopOf(long now)
        {
            long second = Stopwatch.Frequency;
            (string Trigger, long At)? request = null;
            void Consider(string trigger, long at, long limit)
            {
                if (at != 0 && at <= now && now - at <= limit && (request is null || at > request.Value.At))
                    request = (trigger, at);
            }

            Consider(_stopClickScripted ? "scripted" : "stop-button", Interlocked.Read(ref _stopClickAt), second);
            Consider("window", Interlocked.Read(ref _closingAt), 5 * second);
            Consider("tab", Interlocked.Read(ref _tabCloseKeyAt), 5 * second);
            var stop = new StopProbe { Trigger = request?.Trigger ?? "other", RequestStamped = request is not null };
            _stopRequestedAt = request?.At ?? now;
            _stoppedAt = now;
            _sentAtStop = AIStub.Streams().Sum(stream => stream.Sent);
            if (request is null)
            {
                // A tab closed by its close button: its layout released the bubble by the next turn.
                _dispatcher?.TryEnqueue(DispatcherQueuePriority.Low, () =>
                {
                    lock (_gate)
                        stop.Trigger = _bubble?.QaReleased == true ? "tab-released" : "other";
                });
            }

            return stop;
        }

        /// <summary>What the card shows now: the tool rows as drawn, the code cards and the answer's length. UI
        /// thread.</summary>
        private void Snapshot()
        {
            if (_model is not { } model)
                return;
            List<string>? rows = null;
            int? cards = null;
            if (_bubble?.Panel is { } panel)
            {
                rows = [.. panel.QaToolRows().Select(row => DisplayText.Sanitize(row, 200))];
                cards = panel.QaCodeCards();
            }

            int? answerLength = model.Entries.LastOrDefault(entry =>
                entry is { Role: AIChatEntryRole.Assistant, IsError: false })?.Text.Length;
            lock (_gate)
            {
                if (rows is not null)
                    _result.ToolRows = rows;
                if (cards is not null)
                    _result.CodeCards = cards;
                _result.AnswerLength = answerLength;
            }
        }

        private static AIStub.StreamRecord? FirstAnswer() =>
            AIStub.Streams().FirstOrDefault(stream => stream.Chat && stream.Kind == "answer");

        // Record.

        private void RecordCounts()
        {
            lock (_gate)
            {
                _result.Requests = new ChatRequestCounts
                {
                    Ai = AIHttp.RequestCount,
                    StubAnswered = AIStub.Answered,
                    NonStub = AIStub.NonStub,
                    Hosting = AIStub.HostingRequests,
                };
            }
        }

        private void Step(string id)
        {
            lock (_gate)
                _result.Steps.Add(new ChatStepProbe { Id = id, Ms = Rel(Stopwatch.GetTimestamp()) ?? 0 });
        }

        private static async Task<bool> UntilAsync(Func<bool> done, TimeSpan limit)
        {
            var clock = Stopwatch.StartNew();
            while (!done())
            {
                if (clock.Elapsed >= limit)
                    return false;
                await Task.Delay(Poll);
            }

            return true;
        }

        /// <summary><see cref="Record"/> as the run's end, then exits with <paramref name="code"/>; only the first call
        /// (any thread).</summary>
        private void Finish(string? error, int code, string endedBy)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            Record(error, code, endedBy);
            Environment.Exit(code);
        }

        /// <summary>Works out the timings and writes ai-chat.json through a <c>.partial</c> file; with
        /// <paramref name="code"/>, as the run's end (<c>ok</c> without <paramref name="error"/>, <c>exit</c>,
        /// <c>endedBy</c>). A failed write is only traced. Any thread.</summary>
        private void Record(string? error, int? code, string? endedBy)
        {
            try
            {
                lock (_gate)
                {
                    if (code is { } exit)
                    {
                        _result.Ok = error is null;
                        _result.Error = error;
                        _result.Exit = exit;
                        _result.EndedBy = endedBy;
                    }

                    Measure();
                    Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                    string partial = _file + ".partial";
                    File.WriteAllText(partial, JsonSerializer.Serialize(_result, QaFlags.JsonOptions));
                    File.Move(partial, _file, overwrite: true);
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                Trace.WriteLine($"Histq: ai-chat.json not written: {failure.GetType().Name}");
            }
        }

        /// <summary>The streams, the first answer's timings and the stop's, from the stamps so far. Under the
        /// gate.</summary>
        private void Measure()
        {
            IReadOnlyList<AIStub.StreamRecord> streams = AIStub.Streams();
            _result.Streams = [.. streams.Where(stream => stream.Chat).Select(stream => new StreamProbe
            {
                N = stream.Number,
                Kind = stream.Kind,
                Wire = stream.Wire.ToString(),
                Chunks = stream.Total,
                Sent = stream.Sent,
                ChunkMs = stream.ChunkMs,
                FirstChunkMs = Rel(stream.FirstChunkAt),
                LastChunkMs = Rel(stream.LastChunkAt),
                StoppedMs = Rel(stream.StoppedAt),
            })];

            if (streams.FirstOrDefault(stream => stream.Chat && stream.Kind == "answer" && stream.FirstChunkAt != 0) is { } answer)
            {
                long start = answer.FirstChunkAt;
                long end = _turnEnds.FirstOrDefault(at => at >= start) is var turnEnd and > 0
                    ? turnEnd
                    : Math.Max(start, answer.LastChunkAt);
                // Only the answer entry's draws: another entry drawn again after the first chunk is not its first words.
                Draw? first = _answerEntry is { } entry
                    ? _draws.FirstOrDefault(draw => draw.At >= start && draw.Entry == entry)
                    : null;
                List<long> updates = [.. _updates.Where(at => at >= start && at <= end)];
                double windowMs = Ms(end - start);
                long gap = 0;
                int frames = 0;
                List<SlowFrameProbe> slow = [];
                int slowCount = 0;
                for (int index = 0; index < _frames.Count; index++)
                {
                    long at = _frames[index];
                    if (at >= start && at <= end)
                        frames++;
                    if (index > 0 && at >= start && _frames[index - 1] <= end)
                    {
                        long step = at - _frames[index - 1];
                        gap = Math.Max(gap, step);
                        // Diagnostics: the gaps over the gate's 50 ms, with the answer length drawn last before them.
                        if (Ms(step) > 50)
                        {
                            slowCount++;
                            if (slow.Count < 40)
                            {
                                Draw? drawn = _draws.LastOrDefault(draw => draw.At <= at && draw.Entry == _answerEntry);
                                slow.Add(new SlowFrameProbe
                                {
                                    AtMs = Ms(_frames[index - 1] - start),
                                    GapMs = Ms(step),
                                    DrawnLength = drawn?.Length,
                                });
                            }
                        }
                    }
                }

                _result.Streaming = new StreamingProbe
                {
                    AnswerChunks = answer.Total,
                    AnswerSent = answer.Sent,
                    ChunkMs = answer.ChunkMs,
                    StreamMs = Ms(answer.LastChunkAt - start),
                    WindowMs = windowMs,
                    FirstDrawMs = first is null ? null : Ms(first.At - start),
                    FirstWordsMs = first is { FrameAt: > 0 } ? Ms(first.FrameAt - start) : null,
                    Updates = updates.Count,
                    UpdatesPerSecondMax = MaxPerSecond(updates),
                    UpdatesPerSecondMean = Math.Round(updates.Count / Math.Max(1.0, windowMs / 1000), 2),
                    Frames = frames,
                    LongestFrameGapMs = frames == 0 ? null : Ms(gap),
                    SlowFrames = slowCount,
                    SlowFrameList = slow,
                };
            }

            if (_stop is { } stop)
            {
                long last = AIStub.LastChunkAt;
                AIStub.StreamRecord? stopped = streams.LastOrDefault(stream =>
                    stream.Chat && stream.FirstChunkAt != 0 && stream.FirstChunkAt <= _stoppedAt);
                stop.RequestedMs = Rel(_stopRequestedAt);
                stop.StoppedMs = Rel(_stoppedAt);
                stop.LastChunkMs = Rel(last);
                stop.StopToLastChunkMs = last == 0 ? null : Ms(last - _stopRequestedAt);
                stop.StoppedToLastChunkMs = last == 0 ? null : Ms(last - _stoppedAt);
                stop.ChunksAfterStop = streams.Sum(stream => stream.Sent) - _sentAtStop;
                stop.StreamKind = stopped?.Kind;
                stop.StreamSent = stopped?.Sent;
                stop.StreamChunks = stopped?.Total;
                stop.StreamStopped = stopped is { StoppedAt: > 0 };
                stop.StreamStopMs = stopped is { StoppedAt: > 0 } ? Ms(stopped.StoppedAt - _stopRequestedAt) : null;
                _result.Stop = stop;
            }
        }

        /// <summary>The most stamps in any half-open second (sorted stamps).</summary>
        private static int MaxPerSecond(List<long> stamps)
        {
            int most = 0;
            for (int from = 0, to = 0; to < stamps.Count; to++)
            {
                while (stamps[to] - stamps[from] >= Stopwatch.Frequency)
                    from++;
                most = Math.Max(most, to - from + 1);
            }

            return most;
        }

        private static double Ms(long ticks) => Math.Round(ticks * 1000.0 / Stopwatch.Frequency, 2);

        /// <summary>A stamp as ms since the run was made; null for 0 (none).</summary>
        private double? Rel(long stamp) => stamp == 0 ? null : Ms(stamp - _origin);

        /// <summary>An entry's text drawn (with text) and the next Rendering after it.</summary>
        private sealed class Draw(long at, Guid entry, int length)
        {
            public long At { get; } = at;

            public Guid Entry { get; } = entry;

            /// <summary>The drawn text's length (UTF-16 units).</summary>
            public int Length { get; } = length;

            public long FrameAt { get; set; }
        }

        /// <summary>Probes\ai-chat.json.</summary>
        private sealed class ChatProbe
        {
            public bool StubFlag { get; set; }
            public string? StubMode { get; set; }
            public bool StateDirMode { get; set; }
            public bool MemoryKeychain { get; set; }
            public bool AskGiven { get; set; }
            public bool SendGiven { get; set; }
            public bool AnswerFileGiven { get; set; }
            public int? StopAfterUpdates { get; set; }
            public bool Refused { get; set; }
            public string? Refusal { get; set; }
            public bool? Ok { get; set; }
            public string? Error { get; set; }
            public int? Exit { get; set; }
            public string? EndedBy { get; set; }
            public string? FailedStep { get; set; }
            public bool StaysUp { get; set; }
            public bool WindowClosed { get; set; }
            public string? Provider { get; set; }
            public string? Model { get; set; }
            public bool? NativeTools { get; set; }
            public List<BubbleClickProbe> BubbleClicks { get; set; } = [];
            public List<TurnProbe> Turns { get; set; } = [];
            public List<string>? ToolRows { get; set; }
            public int? CodeCards { get; set; }
            public int? AnswerLength { get; set; }
            public StreamingProbe? Streaming { get; set; }
            public StopProbe? Stop { get; set; }
            public List<StreamProbe> Streams { get; set; } = [];
            public ChatRequestCounts? Requests { get; set; }
            public List<ChatStepProbe> Steps { get; set; } = [];
        }

        private sealed class BubbleClickProbe
        {
            public double? Ms { get; set; }
            public bool Scripted { get; set; }
            public bool? CardShownInCall { get; set; }
            public bool? CardVisibleAtFrame { get; set; }
            public bool? PlaceholderAtFrame { get; set; }
            public bool? SameFrame { get; set; }
            public double? FrameMs { get; set; }
        }

        private sealed class TurnProbe
        {
            public string LogName { get; set; } = string.Empty;
            public string Outcome { get; set; } = string.Empty;
            public int ReplyLength { get; set; }
            public string? Error { get; set; }
            public double? EndMs { get; set; }
        }

        private sealed class StreamingProbe
        {
            public int AnswerChunks { get; set; }
            public int AnswerSent { get; set; }
            public int ChunkMs { get; set; }
            public double StreamMs { get; set; }
            public double WindowMs { get; set; }
            public double? FirstDrawMs { get; set; }
            public double? FirstWordsMs { get; set; }
            public int Updates { get; set; }
            public int UpdatesPerSecondMax { get; set; }
            public double UpdatesPerSecondMean { get; set; }
            public int Frames { get; set; }
            public double? LongestFrameGapMs { get; set; }

            /// <summary>Diagnostics: how many Rendering gaps were over 50 ms, and the first 40 of them.</summary>
            public int SlowFrames { get; set; }

            public List<SlowFrameProbe> SlowFrameList { get; set; } = [];
        }

        /// <summary>A Rendering gap over 50 ms: where it began in the answer stream (negative when it began before the
        /// first answer chunk), how long, and the answer's drawn length then.</summary>
        private sealed class SlowFrameProbe
        {
            public double AtMs { get; set; }

            public double GapMs { get; set; }

            public int? DrawnLength { get; set; }
        }

        private sealed class StopProbe
        {
            public string Trigger { get; set; } = string.Empty;
            public bool RequestStamped { get; set; }
            public double? RequestedMs { get; set; }
            public double? StoppedMs { get; set; }
            public double? LastChunkMs { get; set; }
            public double? StopToLastChunkMs { get; set; }
            public double? StoppedToLastChunkMs { get; set; }
            public int ChunksAfterStop { get; set; }
            public string? StreamKind { get; set; }
            public int? StreamSent { get; set; }
            public int? StreamChunks { get; set; }
            public bool StreamStopped { get; set; }
            public double? StreamStopMs { get; set; }
        }

        private sealed class StreamProbe
        {
            public int N { get; set; }
            public string Kind { get; set; } = string.Empty;
            public string Wire { get; set; } = string.Empty;
            public int Chunks { get; set; }
            public int Sent { get; set; }
            public int ChunkMs { get; set; }
            public double? FirstChunkMs { get; set; }
            public double? LastChunkMs { get; set; }
            public double? StoppedMs { get; set; }
        }

        private sealed class ChatRequestCounts
        {
            public long Ai { get; set; }
            public long StubAnswered { get; set; }
            public long NonStub { get; set; }
            public long Hosting { get; set; }
        }

        private sealed class ChatStepProbe
        {
            public string Id { get; set; } = string.Empty;
            public double Ms { get; set; }
        }
    }
}

namespace Histq.App.AI.Chat
{
    /// <summary>What <see cref="QaAIChatRun"/> reads and drives of the bubble, through its own click handler.</summary>
    internal sealed partial class AIChatBubble
    {
        /// <summary>A logo click is about to toggle the card (UI thread): the bubble and whether it expands.</summary>
        internal static Action<AIChatBubble, bool>? QaToggled;

        partial void QaToggling(bool expanding) => QaToggled?.Invoke(this, expanding);

        /// <summary>The layout closed (its tab closed or unmounted).</summary>
        internal bool QaReleased => _released;

        /// <summary>The logo shows, in a loaded layout.</summary>
        internal bool QaLogoShown =>
            Visibility == Visibility.Visible && _logo.Visibility == Visibility.Visible && XamlRoot is not null;

        /// <summary>The card is made and visible.</summary>
        internal bool QaCardShown => _card is { Visibility: Visibility.Visible };

        /// <summary>A click on the logo, as its Click handler runs it.</summary>
        internal void QaClickLogo()
        {
            _suppressClick = false;
            OnLogoClick(_logo, new RoutedEventArgs());
        }
    }

    /// <summary>What <see cref="QaAIChatRun"/> reads and drives of the card.</summary>
    internal sealed partial class AIChatPanel
    {
        /// <summary>Stop was clicked, before the model stops (UI thread).</summary>
        internal static Action<AIChatPanel>? QaStopping;

        partial void QaStopClicked() => QaStopping?.Invoke(this);

        /// <summary>Stop, as its button's Click runs it.</summary>
        internal void QaClickStop()
        {
            QaStopClicked();
            _model.Stop();
        }

        /// <summary>The tool rows' text as drawn, in order (the entries with a view: the list makes views only for
        /// the entries in view or near it).</summary>
        internal List<string> QaToolRows() =>
            [.. ShownViews().Select(view => view.QaToolRowTitle).OfType<string>()];

        /// <summary>The code cards drawn in the answers (of the entries with a view).</summary>
        internal int QaCodeCards() => ShownViews().Sum(view => view.QaCodeCards);
    }

    /// <summary>What <see cref="QaAIChatRun"/> reads of an entry's view.</summary>
    internal sealed partial class AIChatMessageView
    {
        /// <summary>An entry's text was drawn (UI thread): its id and length.</summary>
        internal static Action<Guid, int>? QaDrawn;

        partial void QaTextDrawn(Guid entryId, int length) => QaDrawn?.Invoke(entryId, length);

        /// <summary>The answer's code cards.</summary>
        internal int QaCodeCards => _pieceViews.Count(view => view is CodeCard);

        /// <summary>A tool row's title as drawn (its button's name); null for another entry.</summary>
        internal string? QaToolRowTitle =>
            _kind == Kind.ToolRow && Children.Count > 0 && Children[0] is ToolRow { Children.Count: > 0 } row
                ? AutomationProperties.GetName(row.Children[0])
                : null;
    }
}

namespace Histq.App
{
    /// <summary>
    /// <c>-HistqAI explain|explain-wip|explain-unstaged[,option]</c> (QA builds only; M9 task 8.4, gate V3; the Mac's
    /// Explain seams, AIStub.swift 21-49 and RepoLayoutView.swift 270-285 at ee39bcc): once the launch's windows settled
    /// and the front window's tab shows its complete log, HEAD's row (<c>explain</c>, the commit card's Explain) or the
    /// WIP row (<c>explain-wip</c>, the commit box's Explain, shown only with staged files) is selected as a click
    /// selects it; the button's own seam (<see cref="AI.AIHookButton"/>) then clicks it once it shows enabled.
    /// Windows-only <c>explain-unstaged</c> selects the WIP row and does its AI › Explain Unstaged (GraphMenus'
    /// working-tree target: <c>ExplainInChat</c> of the unstaged changes) once that item would be enabled (AI shown and
    /// set up, unstaged files listed). The run waits for the turn's end, saves the chat, then quits as File › Exit saves
    /// and exits 0 (1 when a step failed, 3 when not done in 3 minutes), the outcome in
    /// <c>&lt;stateDir&gt;\Probes\ai-explain.json</c>.
    /// <para>
    /// The options: <c>close-tab</c> closes the tab as Ctrl+W does (its window too when it was the last tab) and
    /// <c>close-window</c> the window as Ctrl+Shift+W does, as on the Mac: on the dispatcher turn after the click started
    /// the turn (the chat's first change with it generating), before anything is sent
    /// (<c>close-tab|close-window chat &lt;hook&gt; generating true</c>, the Mac's line); ai.log then shows no stub
    /// request. On the dispatcher turn after the answer's first words show (mid-stream): <c>cancel</c> stops the turn
    /// (<c>cancel &lt;logName&gt; after reply chars &lt;n&gt;</c>, the Mac's line), and the Windows additions
    /// <c>close-tab-streaming</c> and <c>close-window-streaming</c> close the tab or the window
    /// (<c>close-tab-streaming|close-window-streaming chat &lt;hook&gt; generating true after reply chars &lt;n&gt;</c>):
    /// stop on close during a stream. The file is written at the turn's stop and when the window closes (both interim:
    /// <c>ok</c> and <c>exit</c> null), in that call, and once more as the process exits, with the run's verdict (the
    /// button clicked, the option done, no failed step), so a closed window keeps it; a closed run then ends after 5 s
    /// at the latest. Give a long answer (<c>-HistqAIStubAnswer</c>) so <c>cancel</c> and the streaming closes land
    /// mid-stream.
    /// </para>
    /// <para>
    /// It records the selected row, whether the seam clicked (<c>clicked</c>, and <c>clickedBeforeSelect</c>), the
    /// option done (<c>action</c>: the reply's length then), the turns (<c>turns</c>: log name, outcome, reply length,
    /// error), the stub's chat streams (<c>toolCallStreams</c>, <c>answerStreams</c>) and the request counts
    /// (<c>requests</c>, as the chat run's). Without the stub (no flag, another value, or no state dir) it refuses before
    /// anything is selected: <c>refused</c> true, its reason, the counts and exit 2. Never a key or repository text but
    /// the commit id: the rest are the chat's own texts (sanitized), booleans, counts and ms.
    /// </para>
    /// </summary>
    internal sealed class QaAIExplainRun
    {
        private static readonly string[] Options =
            ["cancel", "close-tab", "close-window", "close-tab-streaming", "close-window-streaming"];
        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan LoadLimit = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan StepLimit = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan TurnLimit = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan CloseFallback = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(25);

        private const int MaxTurns = 20;

        private readonly string _hook;
        private readonly string? _option;
        private readonly ExplainProbe _result = new();
        private readonly Lock _gate = new();
        private readonly Stopwatch _clock = new();
        private DispatcherQueue? _dispatcher;
        private string _file = string.Empty;
        private string _step = "load";
        private int _finished;
        private bool _acted;
        private MainWindow? _window;
        private Guid _tabId;
        private AIChatModel? _model;

        /// <param name="hook"><c>explain</c>, <c>explain-wip</c> or <c>explain-unstaged</c>.</param>
        internal QaAIExplainRun(string hook)
        {
            _hook = hook;
            _option = Options.FirstOrDefault(option => QaAIFlags.Options.Contains(option));
        }

        /// <summary>The turn's log name (the chat's <c>ai &lt;logName&gt;</c>).</summary>
        private string LogName => _hook switch
        {
            "explain" => "explain-commit",
            "explain-unstaged" => "explain-refs",
            _ => "explain-wip",
        };

        /// <summary>The option closes right after the click, before anything is sent (the Mac's).</summary>
        private bool ClosesAtClick => _option is "close-tab" or "close-window";

        /// <summary>The option closes the tab or the window (at the click or mid-stream).</summary>
        private bool Closes => _option is not (null or "cancel");

        /// <summary>Runs once <paramref name="ready"/> (never faulting) ends. UI thread.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            _file = Path.Combine(paths.Root, "Probes", "ai-explain.json");
            _dispatcher = DispatcherQueue.GetForCurrentThread();
            lock (_gate)
            {
                _result.Hook = _hook;
                _result.Options = [.. QaAIFlags.Options.Order(StringComparer.Ordinal).Select(option => DisplayText.Sanitize(option, 64))];
                _result.Option = _option;
                _result.StubFlag = QaAIFlags.StubGiven;
                _result.StubMode = AIStub.Mode;
                _result.StateDirMode = paths.IsStateDirMode;
                _result.MemoryKeychain = AIKeys.IsInMemory;
                _result.AnswerFileGiven = QaAIFlags.StubAnswer is not null;
                _result.StubToolGiven = QaAIFlags.StubTool is not null;
            }

            string? refusal = !paths.IsStateDirMode
                ? $"refused: {StatePaths.StateDirFlag} <dir> is required: the explain run works only in state-dir runs"
                : !AIStub.IsEnabled
                    ? $"refused: {QaAIFlags.StubFlag} YES|error is required: without it Explain would reach a real provider"
                    : null;
            if (refusal is not null)
            {
                _ = RefuseAsync(ready, refusal);
                return;
            }

            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            _ = Task.Delay(Watchdog).ContinueWith(
                _ => Finish($"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes", 3, "watchdog"),
                TaskScheduler.Default);
            Application.Current.UnhandledException += (_, e) => Finish(e.Exception.GetType().Name, 1, "crash");
            _ = RunAsync(windows, ready);
        }

        /// <summary>A refused run: nothing is selected or clicked; the counts are taken once the launch's windows are up,
        /// then the file is written and the process exits 2.</summary>
        private async Task RefuseAsync(Task ready, string reason)
        {
            await ready;
            AIStub.Log($"refused {_hook}: {reason}");
            lock (_gate)
            {
                _result.Refused = true;
                _result.Refusal = reason;
            }

            RecordCounts();
            await AIStub.FlushLogAsync();
            await Task.Run(() => Finish(reason, 2, "refused"));
        }

        private async Task RunAsync(WindowManager windows, Task ready)
        {
            string? failure = null;
            try
            {
                // Resumes on the UI thread (its SynchronizationContext), as every await below.
                await ready;
                await windows.QaSettleAsync(SettleLimit);
                _clock.Start();

                _step = "layout";
                RepoLayoutView layout = await LayoutAsync(windows);
                MainWindow window = windows.Windows[0];
                _window = window;
                _tabId = window.Tabs.SelectedTabId ?? throw new InvalidOperationException("no tab is selected");
                window.Closed += (_, _) => OnWindowClosed();
                // Before the select: the seam clicks as soon as the button shows.
                AIChatModel model = layout.ChatBubble.Model;
                _model = model;
                model.Changed += OnChanged;
                model.TextUpdated += OnTextUpdated;
                model.TurnEnded += OnTurnEnded;
                lock (_gate)
                    _result.ClickedBeforeSelect = AIStub.SeamTaken;
                Step("layout");

                _step = "select";
                await SelectAsync(layout.QaGraph);
                Step("select");

                _step = "click";
                if (_hook == "explain-unstaged")
                    await ExplainUnstagedAsync(layout.QaSession);
                if (!await UntilAsync(() => AIStub.SeamTaken && (model.IsGenerating || TurnCount() > 0), StepLimit))
                {
                    throw new InvalidOperationException(
                        $"the {_hook} button was not clicked within {StepLimit.TotalSeconds} s (ai.log's unavailable line says why)");
                }

                lock (_gate)
                    _result.Clicked = true;
                Step("click");

                _step = "turn";
                if (!await UntilAsync(() => TurnCount() > 0 && !model.IsGenerating, TurnLimit))
                    throw new TimeoutException($"the explain turn did not end within {TurnLimit.TotalSeconds} s");
                Step("turn");
                if (_option is not null && !_acted)
                    throw new InvalidOperationException($"{_option} was not done: the turn ended before its answer's first words");

                // On the UI thread, never blocked on: the chat file is written before the quit.
                await model.PendingStore;
            }
            catch (Exception error)
            {
                failure = $"{_step}: {error.GetType().Name}: {DisplayText.Sanitize(error.Message, 300)}";
                lock (_gate)
                    _result.FailedStep = _step;
            }

            RecordCounts();
            await AIStub.FlushLogAsync();
            windows.QaQuit();
            await Task.Run(() => Finish(failure, failure is null ? 0 : 1, _acted ? _option! : "finished"));
        }

        /// <summary>The front window's shown repo layout once its log is complete (also the card run's).</summary>
        internal static async Task<RepoLayoutView> LayoutAsync(WindowManager windows)
        {
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < LoadLimit)
            {
                if (windows.Windows.Count > 0 && windows.Windows[0] is { } window
                    && window.QaContentHost.QaShownLayout(window.Tabs) is { } layout)
                {
                    if (layout.QaLoadFailed)
                        throw new InvalidOperationException("the repo tab's graph load failed");
                    if (layout.QaGraph.Data?.Snapshot.IsComplete == true)
                        return layout;
                }

                await Task.Delay(Poll);
            }

            throw new TimeoutException($"no repo tab with a complete log was shown within {LoadLimit.TotalSeconds} s");
        }

        /// <summary>HEAD's row (<c>explain</c>) or the WIP row (<c>explain-wip</c>) selected as a click selects it, once
        /// it has a row (the refs and the status are read after the log).</summary>
        private async Task SelectAsync(GraphView graph)
        {
            string? hash = null;
            bool wip = _hook != "explain";
            bool selected = await UntilAsync(() =>
            {
                if (wip)
                    return graph.Select(new GraphItem(GraphItemKind.Wip, "wip"));
                if (graph.Data is not { } data)
                    return false;
                hash = data.Refs?.Head?.Commit ?? data.Snapshot.Status?.Branch.Commit;
                return hash is not null && graph.Select(new GraphItem(GraphItemKind.Commit, hash));
            }, StepLimit);
            if (!selected)
            {
                throw new InvalidOperationException(wip
                    ? "the graph has no WIP row (the worktree has no changes)"
                    : "HEAD has no row in the graph");
            }

            lock (_gate)
            {
                _result.SelectedKind = wip ? "wip" : "commit";
                _result.SelectedHash = hash;
            }
        }

        /// <summary><c>explain-unstaged</c>: the WIP row's AI › Explain Unstaged (GraphMenus' working-tree target), once
        /// that item would be enabled: AI shown and set up, and the shown status lists unstaged files.</summary>
        private async Task ExplainUnstagedAsync(RepoTabSession session)
        {
            AISetup setup = AISetup.Shared;
            setup.LoadKeysIfNeeded();
            if (!await UntilAsync(
                    () => setup.ShowFeatures && setup.IsReady && session.ShownStatus is { Unstaged.Count: > 0 }, StepLimit))
            {
                throw new InvalidOperationException(
                    "Explain Unstaged was not enabled: AI hidden or not set up, or no unstaged files");
            }

            if (AIStub.TakeSeam(_hook))
                session.ExplainInChat([RepoTabSession.WipReference(staged: false)]);
        }

        // Hooks (UI thread).

        /// <summary>The chat changed: its first change with the turn generating after the click (the Mac's
        /// <c>onChange(of: isGenerating)</c>) records the click, and <c>close-tab</c> / <c>close-window</c> are done on
        /// the next dispatcher turn, queued before the turn's first step resumes there, so before anything is sent (the
        /// context read may already have started; the cancelled turn checks its token before sending).</summary>
        private void OnChanged()
        {
            if (_model is not { IsGenerating: true } || !AIStub.SeamTaken)
                return;
            lock (_gate)
                _result.Clicked = true;
            if (!ClosesAtClick || _acted)
                return;
            _acted = true;
            lock (_gate)
                _result.Action = new ActionProbe { Option = _option, ReplyChars = 0, Ms = Ms() };
            _dispatcher?.TryEnqueue(() => Act(0));
        }

        /// <summary>The answer's first words show (an answer stream of the stub wrote a chunk): <c>cancel</c> and the
        /// streaming closes are done on the next dispatcher turn, as a click would be.</summary>
        private void OnTextUpdated(Guid entryId)
        {
            if (_option is null || ClosesAtClick || _acted || _model is not { IsGenerating: true } model
                || !AIStub.Streams().Any(stream => stream.Chat && stream.Kind == "answer" && stream.FirstChunkAt > 0))
            {
                return;
            }

            _acted = true;
            int chars = model.Entries.FirstOrDefault(entry => entry.Id == entryId)?.Text.Length ?? 0;
            lock (_gate)
                _result.Action = new ActionProbe { Option = _option, ReplyChars = chars, Ms = Ms() };
            _dispatcher?.TryEnqueue(() => Act(chars));
        }

        /// <summary>ai.log's line of a close: the Mac's, then the reply's length for a streaming one.</summary>
        private string CloseLine(AIChatModel model, int chars) =>
            $"{_option} chat {_hook} generating {(model.IsGenerating ? "true" : "false")}"
            + (ClosesAtClick ? "" : string.Create(CultureInfo.InvariantCulture, $" after reply chars {chars}"));

        private void Act(int chars)
        {
            if (_model is not { IsGenerating: true } model || _window is not { } window)
            {
                AIStub.Log($"{_option} skipped: the turn had ended");
                lock (_gate)
                    _result.Action!.Done = false;
                return;
            }

            lock (_gate)
                _result.Action!.Done = true;
            switch (_option)
            {
                case "cancel":
                    AIStub.Log(string.Create(CultureInfo.InvariantCulture, $"cancel {LogName} after reply chars {chars}"));
                    model.Stop();
                    break;
                case "close-tab" or "close-tab-streaming":
                    AIStub.Log(CloseLine(model, chars));
                    // As Ctrl+W: the window closes with its last tab.
                    _ = window.Manager.CloseTabsAsync(window, [_tabId], tabs => tabs.CloseTab(_tabId));
                    break;
                default:
                    AIStub.Log(CloseLine(model, chars));
                    _ = window.Manager.TryCloseWindowAsync(window);
                    break;
            }
        }

        private void OnTurnEnded(AIChatTurnEnd end)
        {
            bool stopped = end.Outcome == AIChatTurnOutcome.Stopped;
            lock (_gate)
            {
                if (_result.Turns.Count < MaxTurns)
                {
                    _result.Turns.Add(new TurnProbe
                    {
                        LogName = DisplayText.Sanitize(end.LogName, 64),
                        Outcome = end.Outcome switch
                        {
                            AIChatTurnOutcome.Finished => "finished",
                            AIChatTurnOutcome.Failed => "failed",
                            _ => "stopped",
                        },
                        ReplyLength = end.ReplyLength,
                        Error = end.Error is { } error ? DisplayText.Sanitize(error, 300) : null,
                        Ms = Ms(),
                    });
                }
            }

            RecordCounts();
            if (!stopped || !Closes)
                return;
            // In this call (interim): the closing window may end the process next. The UI path ends the run when its
            // thread goes on (a tab closed beside others); this ends one whose UI thread is gone.
            Record(null, null, null);
            _ = Task.Run(async () =>
            {
                await Task.Delay(CloseFallback).ConfigureAwait(false);
                try
                {
                    RecordCounts();
                    await AIStub.FlushLogAsync().ConfigureAwait(false);
                }
                finally
                {
                    string? verdict = Verdict();
                    Finish(verdict, verdict is null ? 0 : 1, _option);
                }
            });
        }

        /// <summary>A window closed (UI thread): the file is written in this call, as the process may end next; interim
        /// (<c>ok</c> and <c>exit</c> null): the run's verdict comes at its end.</summary>
        private void OnWindowClosed()
        {
            lock (_gate)
                _result.WindowClosed = true;
            RecordCounts();
            if (Volatile.Read(ref _finished) == 0)
                Record(null, null, "window-closed");
        }

        /// <summary>What a run that ended by a close or the process's exit failed, from what it recorded: a failed step,
        /// no click, an end that no close option explains (the run's own path finishes it otherwise), or its option not
        /// done; null when none.</summary>
        private string? Verdict()
        {
            lock (_gate)
            {
                if (_result.FailedStep is { } step)
                    return $"{step}: the step failed";
                if (!_result.Clicked)
                    return $"the {_hook} button was not clicked";
                if (!Closes)
                    return "the process ended before the run finished";
                if (_option is not null && _result.Action?.Done != true)
                    return $"{_option} was not done";
                return null;
            }
        }

        /// <summary>The process ends: ai.log flushed (at most a second), then the file written for the last time with
        /// the run's verdict and the process's exit code, unless the run finished already.</summary>
        private void OnProcessExit(object? sender, EventArgs e)
        {
            if (Volatile.Read(ref _finished) == 1)
                return;
            try
            {
                AIStub.FlushLogAsync().Wait(TimeSpan.FromSeconds(1));
            }
            catch (AggregateException)
            {
                // The log's own failures are traced by AIStub.
            }

            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            RecordCounts();
            bool closed;
            lock (_gate)
                closed = _result.WindowClosed;
            Record(Verdict(), Environment.ExitCode, closed ? "window-closed" : "process-exit");
        }

        // Record.

        private int TurnCount()
        {
            lock (_gate)
                return _result.Turns.Count;
        }

        private double Ms() => Math.Round(_clock.Elapsed.TotalMilliseconds, 1);

        private void Step(string id)
        {
            lock (_gate)
                _result.Steps.Add(new StepProbe { Id = id, Ms = Ms() });
        }

        private void RecordCounts()
        {
            IReadOnlyList<AIStub.StreamRecord> streams = AIStub.Streams();
            lock (_gate)
            {
                _result.ToolCallStreams = streams.Count(stream => stream.Chat && stream.Kind == "tool-call");
                _result.AnswerStreams = streams.Count(stream => stream.Chat && stream.Kind == "answer");
                _result.Requests = new RequestCounts
                {
                    Ai = AIHttp.RequestCount,
                    StubAnswered = AIStub.Answered,
                    NonStub = AIStub.NonStub,
                    Hosting = AIStub.HostingRequests,
                };
            }
        }

        /// <summary>Polls <paramref name="done"/> on the calling thread until it holds (true) or
        /// <paramref name="limit"/> passed (false); also the card run's.</summary>
        internal static async Task<bool> UntilAsync(Func<bool> done, TimeSpan limit)
        {
            var clock = Stopwatch.StartNew();
            while (!done())
            {
                if (clock.Elapsed >= limit)
                    return false;
                await Task.Delay(Poll);
            }

            return true;
        }

        /// <summary><see cref="Record"/> as the run's end, then exits with <paramref name="code"/>; only the first call
        /// (any thread).</summary>
        private void Finish(string? error, int code, string? endedBy)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            Record(error, code, endedBy);
            Environment.Exit(code);
        }

        /// <summary>Writes ai-explain.json (<c>ok</c> without <paramref name="error"/>; <paramref name="code"/> and
        /// <paramref name="endedBy"/> null while the run goes on). A failed write is only traced. Any thread.</summary>
        private void Record(string? error, int? code, string? endedBy)
        {
            try
            {
                lock (_gate)
                {
                    _result.Ok = code is null ? null : error is null;
                    _result.Error = error;
                    _result.Exit = code;
                    _result.EndedBy = endedBy;
                    Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                    File.WriteAllText(_file, JsonSerializer.Serialize(_result, QaFlags.JsonOptions));
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                Trace.WriteLine($"Histq: ai-explain.json not written: {failure.GetType().Name}");
            }
        }

        /// <summary>Probes\ai-explain.json.</summary>
        private sealed class ExplainProbe
        {
            public string Hook { get; set; } = string.Empty;
            public List<string> Options { get; set; } = [];
            public string? Option { get; set; }
            public bool StubFlag { get; set; }
            public string? StubMode { get; set; }
            public bool StateDirMode { get; set; }
            public bool MemoryKeychain { get; set; }
            public bool AnswerFileGiven { get; set; }
            public bool StubToolGiven { get; set; }
            public bool Refused { get; set; }
            public string? Refusal { get; set; }
            public bool? Ok { get; set; }
            public string? Error { get; set; }
            public int? Exit { get; set; }
            public string? EndedBy { get; set; }
            public string? FailedStep { get; set; }
            public string? SelectedKind { get; set; }
            public string? SelectedHash { get; set; }
            public bool ClickedBeforeSelect { get; set; }
            public bool Clicked { get; set; }
            public ActionProbe? Action { get; set; }
            public List<TurnProbe> Turns { get; set; } = [];
            public bool WindowClosed { get; set; }
            public int ToolCallStreams { get; set; }
            public int AnswerStreams { get; set; }
            public RequestCounts? Requests { get; set; }
            public List<StepProbe> Steps { get; set; } = [];
        }

        private sealed class ActionProbe
        {
            public string? Option { get; set; }
            public int ReplyChars { get; set; }
            public double Ms { get; set; }
            public bool? Done { get; set; }
        }

        private sealed class TurnProbe
        {
            public string LogName { get; set; } = string.Empty;
            public string Outcome { get; set; } = string.Empty;
            public int ReplyLength { get; set; }
            public string? Error { get; set; }
            public double Ms { get; set; }
        }

        private sealed class RequestCounts
        {
            public long Ai { get; set; }
            public long StubAnswered { get; set; }
            public long NonStub { get; set; }
            public long Hosting { get; set; }
        }

        private sealed class StepProbe
        {
            public string Id { get; set; } = string.Empty;
            public double Ms { get; set; }
        }
    }
}

namespace Histq.App.AI
{
    /// <summary>The result card's QA hooks (AIResultSheet.cs), raised for <see cref="QaAICardRun"/>, which does the Mac's
    /// card seams and records the card. UI thread.</summary>
    internal sealed partial class AIResultSheet
    {
        /// <summary>The card shows, in the click's call (after its run started).</summary>
        internal static event Action<AIResultSheet>? QaCardShown;

        /// <summary>The answer's first words were drawn: the preview's length.</summary>
        internal static event Action<AIResultSheet, int>? QaCardFirstWords;

        /// <summary>The run ended (finished or failed) and its outcome was drawn.</summary>
        internal static event Action<AIResultSheet>? QaCardEnded;

        /// <summary>An action of the card, before it runs: apply, cancel, close, regenerate, continue or escape.</summary>
        internal static event Action<AIResultSheet, string>? QaCardAction;

        partial void QaShown() => QaCardShown?.Invoke(this);

        partial void QaFirstWords(int length) => QaCardFirstWords?.Invoke(this, length);

        partial void QaEnded() => QaCardEnded?.Invoke(this);

        partial void QaAction(string action) => QaCardAction?.Invoke(this, action);

        /// <summary>The tab whose card this is.</summary>
        internal RepoTabSession QaSession => _session;
    }
}

namespace Histq.App.Rebase
{
    /// <summary>What <see cref="QaAICardRun"/> reads of the squash's Message card.</summary>
    internal sealed partial class InteractiveRebaseView
    {
        /// <summary>The squash's summary field as shown.</summary>
        internal string QaSquashSummary => _summary.Text;

        /// <summary>The squash's description field as shown (a multi-line box: <c>\r</c> line breaks).</summary>
        internal string QaSquashDescription => _description.Text;
    }
}

namespace Histq.App
{
    /// <summary>
    /// <c>-HistqAI generate|improve-message|squash-message|pr-describe[,option...]</c> (QA builds only; M9 task 9.6; the
    /// Mac's result card seams, AIStub.swift 21-49, AIResultSheet.swift 431-497, WIPPanel.swift 830-845 and
    /// InteractiveRebaseView.swift 227-232 at ee39bcc): once the launch's windows settled and the front window's tab shows
    /// its complete log, the run makes the hook's button show, and the button's own seam
    /// (<see cref="AI.AIHookButton"/>) clicks it once it is enabled:
    /// <list type="bullet">
    /// <item><c>generate</c> (the commit box's Generate Message): the WIP row selected as a click selects it; with
    /// <c>amend</c> the commit box turns Amend on first and clicks once HEAD's message is in (CommitBox.cs).</item>
    /// <item><c>improve-message</c> (a reword row's Improve; <c>-HistqRewordRow &lt;n&gt;</c> required): "Interactive
    /// Rebase from Here…" on <c>HEAD~&lt;n-1&gt;</c> (its menu reason checked first), then row n (HEAD) turned to Reword
    /// as its action menu does, once the rows show.</item>
    /// <item><c>squash-message</c> (the squash's Generate; <c>-HistqOpenSquash ["&lt;rev&gt;,&lt;rev&gt;…"]</c>,
    /// HEAD~1,HEAD without revisions): the revisions resolved, checked as "Squash N Commits…" checks a selection, and the
    /// squash sheet opened on them in graph order.</item>
    /// <item><c>pr-describe</c> (Create Pull Request's Generate; <c>-HistqOpenCreatePR &lt;branch&gt;</c> and
    /// <c>-HistqGitHubStub YES</c> required): once the tab is connected to the stub and the menu entry would be
    /// enabled, the form opened from <c>&lt;remote&gt;/&lt;branch&gt;</c> as the entry's click opens it.</item>
    /// </list>
    /// <para>
    /// The options act as on the Mac, through the card's QA hooks (AIResultSheet.cs): <c>close-tab</c> and
    /// <c>close-window</c> close the card's tab (as Ctrl+W: its window too when it was the last tab) or its window in
    /// the call that shows the card, before the job's content is sent (<c>close-tab|close-window &lt;logName&gt; phase
    /// &lt;phase&gt;</c>); <c>cancel</c> presses Cancel on the dispatcher turn after the answer's first words show
    /// (<c>cancel &lt;logName&gt; after reply chars &lt;n&gt;</c>); at the run's end (<c>finished &lt;logName&gt; chars
    /// &lt;n&gt; first-line "…"</c> or <c>failed &lt;logName&gt;: …</c>) <c>regenerate</c> presses Regenerate once (the
    /// stub's <c>regenerate</c> line) and <c>apply</c> presses Apply on the card that finishes after it, then logs
    /// <c>apply &lt;logName&gt; error none card-open &lt;bool&gt;</c>, <c>form-open &lt;logName&gt; &lt;bool&gt;</c> and
    /// for a commit message <c>commit-box summary "…" description "…"</c> (the stub's text). The run never starts the
    /// rebase or presses Create: it closes what is still open, then quits as File › Exit saves and exits 0, 1 when a check
    /// failed, 3 when not done in 3 minutes; a close option ends the process (or the run 5 s after the close).
    /// </para>
    /// <para>
    /// <c>&lt;stateDir&gt;\Probes\ai.json</c> holds the flags, the target (<c>commit-box</c>, <c>reword-row</c>,
    /// <c>squash</c>, <c>pull-request</c>), whether the seam clicked, each card (<c>cards</c>: its job, the click's call
    /// showing the skeleton, <c>skeletonFrame</c> (the 1-based CompositionTarget.Rendering frame after the click whose
    /// card is loaded) with <c>clickToFrameMs</c> and <c>skeletonAtFrame</c>, the first words' ms and length, its
    /// outcome (<c>finished</c>, <c>failed</c> with its redacted error, <c>cancelled</c>, <c>closed</c>), the answer's
    /// length and its actions), the option done (<c>action</c>), <c>regenerated</c>, what Apply landed (<c>applied</c>:
    /// lengths and booleans of the commit box's summary and description, the reword row's new message, the squash's
    /// fields or the form's title and description, each compared with the answer as Apply splits it; never their text),
    /// the stub's answer streams, the request counts (<c>requests</c>: <c>ai</c>, <c>stubAnswered</c>, <c>nonStub</c>,
    /// <c>hosting</c>; <c>hostingStub</c>: the GitHub stub's <c>answered</c>, <c>nonStub</c> and <c>observed</c>) and
    /// the steps. <c>ok</c> is decided at the end: the click, the card's skeleton in the click's call and by the next 2
    /// frames, the option done, every card finished (a cancelled one for <c>cancel</c>), what Apply landed, no AI request
    /// outside the stub and no hosting request but the GitHub stub's for <c>pr-describe</c>; the file is written interim
    /// (<c>ok</c> and <c>exit</c> left out) when a window closes. Without the stub (no flag, another value, or no state
    /// dir), or <c>pr-describe</c> without <c>-HistqGitHubStub YES</c>, it refuses before anything opens: <c>refused</c>
    /// true, <c>outcome</c> <c>refused</c>, its reason, the counts and exit 2. Graded by <c>qa-data.sh check-ai</c>; its request bodies by
    /// <c>qa-data.sh check-ai-canary</c>.
    /// </para>
    /// </summary>
    internal sealed class QaAICardRun
    {
        /// <summary>The result card's hooks.</summary>
        internal static readonly string[] Hooks = ["generate", "improve-message", "squash-message", "pr-describe"];

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan StepLimit = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan CardLimit = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan CloseFallback = TimeSpan.FromSeconds(5);

        private const int MaxCards = 10;
        private const int MaxActions = 20;
        private const int MaxFrames = 300;

        private readonly string _hook;
        private readonly IReadOnlySet<string> _options = QaAIFlags.Options;
        private readonly CardProbe _result = new();
        private readonly Lock _gate = new();
        private readonly Stopwatch _clock = new();
        private readonly List<(AI.AIResultSheet Sheet, CardRecord Record)> _cards = [];
        private DispatcherQueue? _dispatcher;
        private WindowManager? _windows;
        private string _file = string.Empty;
        private string _step = "load";
        private int _finished;
        private MainWindow? _window;
        private Guid _tabId;
        private RepoTabSession? _session;
        private Rebase.InteractiveRebaseView? _view;
        private bool _viewClosed;
        private bool _closeTaken;

        /// <summary>The card a close option closed (its tab or window): read again when the window or the process
        /// ends, in case the close disposed the tab after its call.</summary>
        private AI.AIResultSheet? _closedSheet;
        private bool _cancelTaken;
        private bool _applyTaken;

        /// <param name="hook">One of <see cref="Hooks"/>.</param>
        internal QaAICardRun(string hook) => _hook = hook;

        /// <summary>The close option: <c>close-tab</c> or <c>close-window</c>; null without one.</summary>
        private string? CloseOption =>
            _options.Contains("close-tab") ? "close-tab" : _options.Contains("close-window") ? "close-window" : null;

        /// <summary>Runs once <paramref name="ready"/> (never faulting) ends. UI thread.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            _file = Path.Combine(paths.Root, "Probes", "ai.json");
            _dispatcher = DispatcherQueue.GetForCurrentThread();
            _windows = windows;
            lock (_gate)
            {
                _result.Hook = _hook;
                _result.Options = [.. _options.Order(StringComparer.Ordinal).Select(option => DisplayText.Sanitize(option, 64))];
                _result.StubFlag = QaAIFlags.StubGiven;
                _result.StubMode = AIStub.Mode;
                _result.StateDirMode = paths.IsStateDirMode;
                _result.MemoryKeychain = AIKeys.IsInMemory;
                _result.GitHubStub = GitHubStub.IsEnabled;
                _result.Target = _hook switch
                {
                    "generate" => "commit-box",
                    "improve-message" => "reword-row",
                    "squash-message" => "squash",
                    _ => "pull-request",
                };
                _result.RewordRow = QaAIFlags.RewordRow;
                _result.SquashRevisions = QaAIFlags.OpenSquash is { } squash ? DisplayText.Sanitize(squash, 200) : null;
                _result.CreatePrBranch = QaAIFlags.OpenCreatePr is { } branch ? DisplayText.Sanitize(branch, 200) : null;
            }

            string? refusal = !paths.IsStateDirMode
                ? $"refused: {StatePaths.StateDirFlag} <dir> is required: the card run works only in state-dir runs"
                : !AIStub.IsEnabled
                    ? $"refused: {QaAIFlags.StubFlag} YES|error is required: without it the card would reach a real provider"
                : _hook == "pr-describe" && !GitHubStub.IsEnabled
                    ? "refused: pr-describe needs -HistqGitHubStub YES: without it the form would reach a real host"
                : null;
            if (refusal is not null)
            {
                _ = RefuseAsync(ready, refusal);
                return;
            }

            // Before any await: a seam can click as soon as its button shows.
            AI.AIResultSheet.QaCardShown += OnShown;
            AI.AIResultSheet.QaCardFirstWords += OnFirstWords;
            AI.AIResultSheet.QaCardEnded += OnEnded;
            AI.AIResultSheet.QaCardAction += OnAction;
            Rebase.InteractiveRebaseView.QaOpened += OnRebaseOpened;
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            _ = Task.Delay(Watchdog).ContinueWith(
                _ => Finish($"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes", 3, "watchdog"),
                TaskScheduler.Default);
            Application.Current.UnhandledException += (_, e) => Finish(e.Exception.GetType().Name, 1, "crash");
            _ = RunAsync(windows, ready);
        }

        /// <summary>A refused run: nothing opens or is clicked; the counts are taken once the launch's windows are up,
        /// then the file is written and the process exits 2.</summary>
        private async Task RefuseAsync(Task ready, string reason)
        {
            await ready;
            AIStub.Log($"refused {_hook}: {reason}");
            lock (_gate)
            {
                _result.Refused = true;
                _result.Outcome = "refused";
                _result.Refusal = reason;
            }

            RecordCounts();
            await AIStub.FlushLogAsync();
            await Task.Run(() => Finish(reason, 2, "refused"));
        }

        private async Task RunAsync(WindowManager windows, Task ready)
        {
            string? failure = null;
            try
            {
                // Resumes on the UI thread (its SynchronizationContext), as every await below.
                await ready;
                await windows.QaSettleAsync(SettleLimit);
                _clock.Start();

                _step = "layout";
                RepoLayoutView layout = await QaAIExplainRun.LayoutAsync(windows);
                TakeWindow(windows);
                _session = layout.QaSession;
                lock (_gate)
                    _result.ClickedBeforeOpen = AIStub.SeamTaken;
                Step("layout");

                _step = "open";
                await OpenAsync(layout);
                Step("open");

                _step = "click";
                if (!await QaAIExplainRun.UntilAsync(() => AIStub.SeamTaken, StepLimit))
                {
                    throw new InvalidOperationException(
                        $"the {_hook} button was not clicked within {StepLimit.TotalSeconds} s (ai.log's unavailable line says why)");
                }

                if (!await QaAIExplainRun.UntilAsync(() => CardCount() > 0, StepLimit))
                    throw new InvalidOperationException($"the {_hook} seam clicked but no result card opened");
                lock (_gate)
                    _result.Clicked = true;
                Step("click");

                if (CloseOption is not null)
                {
                    // The close was done in the card's shown call: the window or the process ends the run (else the
                    // fallback after 5 s).
                    StartCloseFallback();
                    return;
                }

                _step = "card";
                if (!await QaAIExplainRun.UntilAsync(Settled, CardLimit))
                    throw new TimeoutException($"the card's run did not end within {CardLimit.TotalSeconds} s");
                // The dispatcher turns queued by the last hook (an apply's log lines) ran.
                await Task.Delay(50);
                Step("card");
            }
            catch (Exception error)
            {
                failure = $"{_step}: {error.GetType().Name}: {DisplayText.Sanitize(error.Message, 300)}";
                lock (_gate)
                    _result.FailedStep = _step;
            }

            // The counts before the clean-up: closing the Create form cancels a list read still on its way, which the
            // GitHub stub's ledger would count as bypassed.
            RecordCounts();
            failure ??= Check();
            // What is still open goes (never started, never created).
            _session?.CloseAI();
            if (_view is { } view && !_viewClosed)
                view.Hide();
            Hosting.CreatePrDialog.QaShown?.Dialog.Hide();
            await AIStub.FlushLogAsync();
            windows.QaQuit();
            await Task.Run(() => Finish(failure, failure is null ? 0 : 1, EndedBy()));
        }

        /// <summary>The front window and its selected tab, the card's (once).</summary>
        private void TakeWindow(WindowManager windows)
        {
            if (_window is not null || windows.Windows.Count == 0)
                return;
            MainWindow window = windows.Windows[0];
            _window = window;
            _tabId = window.Tabs.SelectedTabId ?? Guid.Empty;
            window.Closed += (_, _) => OnWindowClosed();
        }

        /// <summary>Makes the hook's button show (see the class summary).</summary>
        private async Task OpenAsync(RepoLayoutView layout)
        {
            RepoTabSession session = layout.QaSession;
            GraphView graph = layout.QaGraph;
            switch (_hook)
            {
                case "generate":
                    if (!await QaAIExplainRun.UntilAsync(() => graph.Select(new GraphItem(GraphItemKind.Wip, "wip")), StepLimit))
                        throw new InvalidOperationException("the graph has no WIP row (the worktree has no changes)");
                    break;

                case "improve-message":
                {
                    int row = QaAIFlags.RewordRow
                        ?? throw new InvalidOperationException($"improve-message needs {QaAIFlags.RewordRowFlag} <n> (1-100)");
                    string hash = await ResolveAsync(session, row == 1 ? "HEAD" : $"HEAD~{row - 1}");
                    GraphData data = graph.Data ?? throw new InvalidOperationException("the graph has no data");
                    if (session.RebaseUnavailableReason(hash, data) is { } reason)
                        throw new InvalidOperationException($"Interactive Rebase from Here is off: {reason}");
                    graph.Select(new GraphItem(GraphItemKind.Commit, hash));
                    GraphMenus.OpenRebaseFromHere(layout, hash);
                    Rebase.InteractiveRebaseView view = await SheetAsync();
                    if (view.QaRows.Count < row)
                        throw new InvalidOperationException($"the sheet has {view.QaRows.Count} rows, not row {row}");
                    // As the row's action menu sets it: its editor and Improve show, then the seam clicks.
                    view.QaSetAction(row - 1, RebaseTodo.Action.Reword);
                    break;
                }

                case "squash-message":
                {
                    string spec = QaAIFlags.OpenSquash ?? QaAIFlags.DefaultSquash;
                    string[] revisions = spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (revisions.Length < 2)
                        throw new InvalidOperationException($"{QaAIFlags.OpenSquashFlag} needs 2 revisions or more");
                    var hashes = new List<string>();
                    foreach (string revision in revisions)
                        hashes.Add(await ResolveAsync(session, revision));
                    GraphData data = graph.Data ?? throw new InvalidOperationException("the graph has no data");
                    if (hashes.Any(hash => !data.Snapshot.CommitIndex.ContainsKey(hash)))
                        throw new InvalidOperationException("a squash revision has no row in the graph");
                    List<GraphItem> items = [.. hashes.Distinct(StringComparer.Ordinal)
                        .OrderBy(hash => data.Snapshot.CommitIndex[hash])
                        .Select(hash => new GraphItem(GraphItemKind.Commit, hash))];
                    (IReadOnlyList<string> commits, string? reason) = session.SquashSelection(items, data);
                    if (reason is not null)
                        throw new InvalidOperationException($"Squash N Commits is off: {reason}");
                    _ = Rebase.InteractiveRebaseView.OpenAsync(layout.XamlRoot, session, new Rebase.RebaseRequest.Squash(commits));
                    await SheetAsync();
                    break;
                }

                default:
                {
                    string branch = QaAIFlags.OpenCreatePr
                        ?? throw new InvalidOperationException($"pr-describe needs {QaAIFlags.OpenCreatePrFlag} <branch>");
                    string? last = null;
                    Sidebar.RefMenus.MenuRef head = default;
                    bool ready = await QaAIExplainRun.UntilAsync(() =>
                    {
                        if (session.Hosting.Api is not { Remote: var remote })
                        {
                            last = "the tab is not connected to the hosting stub";
                            return false;
                        }

                        head = new Sidebar.RefMenus.MenuRef(Sidebar.SidebarRowKind.Remote, $"{remote}/{branch}");
                        last = Sidebar.RefMenus.CreatePullRequestUnavailableReason(head, null, layout);
                        return last is null;
                    }, StepLimit);
                    if (!ready)
                        throw new InvalidOperationException($"Create Pull Request is off: {last}");
                    if (Hosting.CreatePrDialog.QaShown is not null)
                        throw new InvalidOperationException("a Create form is up already");
                    Sidebar.RefMenus.QaOpenCreatePullRequest(head, null, layout);
                    if (!await QaAIExplainRun.UntilAsync(
                            () => Hosting.CreatePrDialog.QaShown is { } form && form.Opened(), StepLimit))
                    {
                        throw new InvalidOperationException("the Create Pull Request form did not open");
                    }

                    break;
                }
            }
        }

        /// <summary>The rebase sheet opened by this run, once its rows show.</summary>
        private async Task<Rebase.InteractiveRebaseView> SheetAsync()
        {
            Rebase.InteractiveRebaseView view = _view
                ?? throw new InvalidOperationException("the rebase sheet did not open (another dialog is up?)");
            if (await Task.WhenAny(view.QaLoaded, Task.Delay(StepLimit)) != view.QaLoaded)
                throw new TimeoutException($"the sheet's rows did not show within {StepLimit.TotalSeconds} s");
            if (view.QaLoadError is { } error)
                throw new InvalidOperationException($"the sheet could not read the commits: {error}");
            if (_viewClosed)
                throw new InvalidOperationException("the sheet closed");
            return view;
        }

        /// <summary><paramref name="revision"/>'s commit id, read off the UI thread with the tab's read environment.</summary>
        private static async Task<string> ResolveAsync(RepoTabSession session, string revision)
        {
            if (session.QaGit is not ({ } runner, { } environment))
                throw new InvalidOperationException("the session has no git runner");
            string root = session.WorktreeRoot;
            GitResult resolved = await Task.Run(() => runner.RunAsync(
                ["rev-parse", "-q", "--verify", "--end-of-options", revision + "^{commit}"], root, environment, null,
                timeout: StepLimit, allowedExitCodes: [0, 1]));
            string commit = resolved.Text.Trim();
            if (resolved.ExitCode != 0 || !GitOperations.IsObjectID(commit))
                throw new InvalidOperationException($"{DisplayText.Sanitize(revision, 100)} is not a commit");
            return commit;
        }

        // Hooks (UI thread).

        private void OnRebaseOpened(Rebase.InteractiveRebaseView view)
        {
            if (_view is not null)
                return;
            _view = view;
            view.Closed += (_, _) => _viewClosed = true;
        }

        /// <summary>A card shows, in the click's call: its record, its frames watched, and a close option done here (the
        /// Mac's <c>debugClose</c> at the card's appearance), before the job's content is sent.</summary>
        private void OnShown(AI.AIResultSheet sheet)
        {
            if (_windows is { } windows)
                TakeWindow(windows);
            _session ??= sheet.QaSession;
            var record = new CardRecord
            {
                LogName = sheet.Run.Job.LogName,
                ShownMs = Ms(),
                SkeletonAtShown = sheet.ShowsSkeleton,
            };
            lock (_gate)
            {
                if (_cards.Count >= MaxCards)
                    return;
                _cards.Add((sheet, record));
                _result.Cards.Add(record);
                // In this call: a close option may end the process before the run's own path resumes.
                _result.Clicked = AIStub.SeamTaken;
            }

            WatchFrames(sheet, record, Stopwatch.GetTimestamp());
            if (CloseOption is { } option && !_closeTaken)
            {
                _closeTaken = true;
                Close(sheet, record, option);
            }
        }

        /// <summary>Counts the frames after the click until the card is loaded (its skeleton drawn in that frame).</summary>
        private void WatchFrames(AI.AIResultSheet sheet, CardRecord record, long shownAt)
        {
            int frame = 0;
            void OnRendering(object? sender, object e)
            {
                frame++;
                if (!sheet.IsLoaded && !sheet.IsClosed && frame < MaxFrames)
                    return;
                CompositionTarget.Rendering -= OnRendering;
                if (sheet.IsClosed || !sheet.IsLoaded)
                    return;
                double ms = Math.Round(Stopwatch.GetElapsedTime(shownAt).TotalMilliseconds, 2);
                lock (_gate)
                {
                    record.SkeletonFrame = frame;
                    record.ClickToFrameMs = ms;
                    record.SkeletonAtFrame = sheet.ShowsSkeleton;
                }
            }

            CompositionTarget.Rendering += OnRendering;
        }

        /// <summary><c>close-tab</c> / <c>close-window</c>: the card's tab (as Ctrl+W) or window closed in the shown call;
        /// the card's job is cancelled with it (RepoTabSession.CloseAI), before anything is sent.</summary>
        private void Close(AI.AIResultSheet sheet, CardRecord record, string option)
        {
            AIStub.Log($"{option} {sheet.Run.Job.LogName} phase {PhaseName(sheet.Run.Phase)}");
            var action = new ActionProbe
            {
                Option = option, Phase = PhaseName(sheet.Run.Phase), ReplyChars = sheet.Run.ReplyLength, Ms = Ms(),
            };
            lock (_gate)
                _result.Action = action;
            _closedSheet = sheet;
            if (_window is not { } window)
            {
                AIStub.Log($"{option} skipped: no window");
                lock (_gate)
                    action.Done = false;
                return;
            }

            try
            {
                if (option == "close-tab")
                    _ = window.Manager.CloseTabsAsync(window, [_tabId], tabs => tabs.CloseTab(_tabId));
                else
                    _ = window.Manager.TryCloseWindowAsync(window);
            }
            catch (Exception error)
            {
                lock (_gate)
                {
                    _result.FailedStep = "close";
                    action.Done = false;
                }

                Trace.WriteLine($"Histq: card run {option} failed: {error.GetType().Name}");
                return;
            }

            lock (_gate)
            {
                action.Done = true;
                action.CardClosed = sheet.IsClosed;
                if (sheet.IsClosed)
                {
                    record.Outcome = "closed";
                    record.EndedMs = Ms();
                }
            }
        }

        /// <summary>The first words show: <c>cancel</c> presses Cancel on the next dispatcher turn (the Mac's
        /// <c>debugCancel</c>), while the answer still streams.</summary>
        private void OnFirstWords(AI.AIResultSheet sheet, int length)
        {
            CardRecord? record = RecordOf(sheet);
            if (record is null)
                return;
            lock (_gate)
            {
                record.FirstWordsMs = Math.Round(Ms() - record.ShownMs, 1);
                record.FirstWordsLength = length;
            }

            if (!_options.Contains("cancel") || _cancelTaken || !sheet.Run.IsRunning)
                return;
            _cancelTaken = true;
            var action = new ActionProbe { Option = "cancel", ReplyChars = sheet.Run.ReplyLength, Ms = Ms() };
            lock (_gate)
                _result.Action = action;
            _dispatcher?.TryEnqueue(() =>
            {
                if (sheet.IsClosed || !sheet.Run.IsRunning)
                {
                    AIStub.Log("cancel skipped: the card's run had ended");
                    lock (_gate)
                        action.Done = false;
                    return;
                }

                int chars = sheet.Run.ReplyLength;
                AIStub.Log(string.Create(CultureInfo.InvariantCulture, $"cancel {sheet.Run.Job.LogName} after reply chars {chars}"));
                sheet.Close();
                lock (_gate)
                {
                    action.Done = true;
                    action.ReplyChars = chars;
                    action.CardClosed = sheet.IsClosed;
                    record.Outcome = "cancelled";
                    record.EndedMs = Ms();
                }
            });
        }

        /// <summary>The card's run ended: the Mac's <c>debugFinished</c>: its line, then <c>regenerate</c> (once) or
        /// <c>apply</c> on the next dispatcher turn.</summary>
        private void OnEnded(AI.AIResultSheet sheet)
        {
            CardRecord? record = RecordOf(sheet);
            if (record is null)
                return;
            AI.AIRun run = sheet.Run;
            string logName = run.Job.LogName;
            lock (_gate)
            {
                record.Outcome = run.Answer is null ? "failed" : "finished";
                record.EndedMs = Ms();
                record.AnswerLength = run.Answer?.Length;
                record.Error = run.Error is { } error ? DisplayText.Sanitize(error, 300) : null;
            }

            if (run.Answer is not { } answer)
            {
                AIStub.Log($"failed {logName}: {DisplayText.Sanitize(run.Error ?? "", 300)}");
                return;
            }

            string firstLine = answer.Split('\n').FirstOrDefault(line => line.Length > 0) ?? "";
            AIStub.Log(string.Create(CultureInfo.InvariantCulture,
                $"finished {logName} chars {answer.Length} first-line {AIStub.Quoted(firstLine)}"));
            if (AIStub.TakeRegenerate())
            {
                lock (_gate)
                    _result.Regenerated = true;
                _dispatcher?.TryEnqueue(() =>
                {
                    if (!sheet.IsClosed)
                        sheet.Regenerate();
                });
                return;
            }

            if (_options.Contains("apply") && !_applyTaken)
            {
                _applyTaken = true;
                _dispatcher?.TryEnqueue(() => Apply(sheet));
            }
        }

        private void OnAction(AI.AIResultSheet sheet, string action)
        {
            CardRecord? record = RecordOf(sheet);
            if (record is null)
                return;
            lock (_gate)
            {
                if (record.Actions.Count < MaxActions)
                    record.Actions.Add(DisplayText.Sanitize(action, 32));
            }
        }

        /// <summary>Apply as its button does, then the Mac's lines and what landed in the job's target (lengths and
        /// booleans only).</summary>
        private void Apply(AI.AIResultSheet sheet)
        {
            AI.AIRun run = sheet.Run;
            string logName = run.Job.LogName;
            if (sheet.IsClosed || run.Answer is not { } answer || _session is not { } session)
            {
                AIStub.Log($"apply {logName} skipped: the card closed");
                lock (_gate)
                    _result.Applied = new ApplyProbe { Done = false };
                return;
            }

            string descriptionBefore = session.Draft.Description;
            sheet.Apply();
            bool cardOpen = session.AIResultRun is not null;
            bool formOpen = FormOpen();
            AIStub.Log($"apply {logName} error none card-open {Bool(cardOpen)}");
            AIStub.Log($"form-open {logName} {Bool(formOpen)}");
            if (run.Job is AI.AIJob.CommitMessage)
            {
                AIStub.Log($"commit-box summary {AIStub.Quoted(session.Draft.Summary)} description "
                    + AIStub.Quoted(session.Draft.Description));
            }

            ApplyProbe applied = Landed(run.Job, answer, session, descriptionBefore);
            applied.Done = true;
            applied.CardClosed = sheet.IsClosed && !cardOpen;
            applied.FormOpen = formOpen;
            lock (_gate)
                _result.Applied = applied;
        }

        /// <summary>What Apply put in the job's target, compared with the answer as Apply splits it.</summary>
        private ApplyProbe Landed(AI.AIJob job, string answer, RepoTabSession session, string descriptionBefore)
        {
            static string Norm(string? text) => RepoTabSession.NormalizeMessage(text ?? "");
            (string summary, string description) = AI.AIJob.MessageParts(answer);
            var probe = new ApplyProbe();
            switch (job)
            {
                case AI.AIJob.CommitMessage commit:
                {
                    CommitDraft draft = session.Draft;
                    probe.SummaryOnly = commit.SummaryOnly;
                    probe.Amend = commit.Amend;
                    probe.SummaryLength = draft.Summary.Length;
                    probe.DescriptionLength = draft.Description.Length;
                    probe.SummaryMatches = Norm(draft.Summary) == Norm(summary);
                    probe.DescriptionMatches = commit.SummaryOnly
                        ? Norm(draft.Description) == Norm(descriptionBefore)
                        : Norm(draft.Description) == Norm(description);
                    probe.Landed = summary.Length > 0 && probe.SummaryMatches == true && probe.DescriptionMatches == true;
                    break;
                }

                case AI.AIJob.ImproveMessage:
                {
                    int index = (QaAIFlags.RewordRow ?? 0) - 1;
                    RebaseTodo.Item? row = _view is { } view && index >= 0 && index < view.QaRows.Count ? view.QaRows[index] : null;
                    probe.RowIsReword = row?.Action == RebaseTodo.Action.Reword;
                    probe.MessageLength = row?.NewMessage?.Length ?? 0;
                    probe.MessageMatches = row?.NewMessage is { } message && message == Norm(answer);
                    probe.Landed = probe.RowIsReword == true && probe.MessageMatches == true && answer.Length > 0;
                    break;
                }

                case AI.AIJob.SquashMessage:
                {
                    string shownSummary = _view?.QaSquashSummary ?? "";
                    string shownDescription = _view?.QaSquashDescription ?? "";
                    probe.SummaryLength = shownSummary.Length;
                    probe.DescriptionLength = shownDescription.Length;
                    probe.SummaryMatches = _view is not null && Norm(shownSummary) == Norm(summary);
                    probe.DescriptionMatches = _view is not null && Norm(shownDescription) == Norm(description);
                    probe.Landed = summary.Length > 0 && probe.SummaryMatches == true && probe.DescriptionMatches == true;
                    break;
                }

                default:
                {
                    Hosting.CreatePrDialog.QaForm? form = Hosting.CreatePrDialog.QaShown;
                    string title = form?.Dialog.NameBox?.Text ?? "";
                    string body = form?.Description() ?? "";
                    probe.SummaryLength = title.Length;
                    probe.DescriptionLength = body.Length;
                    probe.SummaryMatches = form is not null && Norm(title) == Norm(summary);
                    probe.DescriptionMatches = form is not null && Norm(body) == Norm(description);
                    probe.Landed = summary.Length > 0 && description.Length > 0
                        && probe.SummaryMatches == true && probe.DescriptionMatches == true;
                    break;
                }
            }

            return probe;
        }

        /// <summary>The form the card opens over (the rebase sheet, the Create Pull Request form) is still shown.</summary>
        private bool FormOpen() => _hook switch
        {
            "improve-message" or "squash-message" => _view is not null && !_viewClosed,
            "pr-describe" => Hosting.CreatePrDialog.QaShown is not null,
            _ => false,
        };

        private void OnWindowClosed()
        {
            lock (_gate)
                _result.WindowClosed = true;
            RefreshClose();
            RecordCounts();
            if (Volatile.Read(ref _finished) == 0)
                Record(null, null, "window-closed");
        }

        /// <summary>A close option ends the run 5 s after the close at the latest (when the process lives on).</summary>
        private void StartCloseFallback()
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(CloseFallback).ConfigureAwait(false);
                try
                {
                    RefreshClose();
                    RecordCounts();
                    await AIStub.FlushLogAsync().ConfigureAwait(false);
                }
                finally
                {
                    string? verdict = ExitVerdict();
                    Finish(verdict, verdict is null ? 0 : 1, CloseOption);
                }
            });
        }

        /// <summary>The process ends: ai.log flushed (at most a second), then the file written for the last time with the
        /// verdict and the process's exit code, unless the run finished already.</summary>
        private void OnProcessExit(object? sender, EventArgs e)
        {
            if (Volatile.Read(ref _finished) == 1)
                return;
            try
            {
                AIStub.FlushLogAsync().Wait(TimeSpan.FromSeconds(1));
            }
            catch (AggregateException)
            {
                // The log's own failures are traced by AIStub.
            }

            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            RefreshClose();
            RecordCounts();
            bool closed;
            lock (_gate)
                closed = _result.WindowClosed;
            Record(ExitVerdict(), Environment.ExitCode, closed ? "window-closed" : "process-exit");
        }

        /// <summary>A close option's card closed after the close's own call (its tab disposed later): recorded so. Any
        /// thread (the card's closed flag is a plain field).</summary>
        private void RefreshClose()
        {
            if (_closedSheet is not { IsClosed: true } sheet)
                return;
            lock (_gate)
            {
                if (_result.Action is not { Done: true, CardClosed: not true } action)
                    return;
                action.CardClosed = true;
                if (_cards.FirstOrDefault(card => ReferenceEquals(card.Sheet, sheet)).Record is { Outcome: "running" } record)
                {
                    record.Outcome = "closed";
                    record.EndedMs = Ms();
                }
            }
        }

        // Verdict.

        /// <summary>The run's end can be judged: the option done and the cards ended (UI thread).</summary>
        private bool Settled()
        {
            lock (_gate)
            {
                if (_result.Cards.Count == 0)
                    return false;
                if (_result.Cards.Any(card => card.Outcome == "failed"))
                    return true;
                CardRecord last = _result.Cards[^1];
                if (_options.Contains("cancel") && _result.Action is { Option: "cancel" } cancel)
                    return cancel.Done is not null;
                if (last.Outcome == "running")
                    return false;
                if (_options.Contains("regenerate") && !_result.Regenerated)
                    return true;
                if (_result.Regenerated && _result.Cards.Count < 2)
                    return false;
                return !_options.Contains("apply") || _result.Applied is not null;
            }
        }

        /// <summary>Why a run that ended its own way failed, from what it recorded; null when every check holds.</summary>
        private string? Check()
        {
            if (Verdict() is { } common)
                return common;
            lock (_gate)
            {
                CardRecord first = _result.Cards[0];
                if (first.SkeletonAtShown != true)
                    return "the card did not show its skeleton in the click's call";
                if (first.SkeletonFrame is not (>= 1 and <= 2) || first.SkeletonAtFrame != true)
                    return "the card's skeleton was not drawn by the click's second frame";
                if (_result.Cards.FirstOrDefault(card => card.Outcome == "failed") is { } failed)
                    return $"the {failed.LogName} card failed: {failed.Error}";
                if (_options.Contains("cancel"))
                {
                    if (_result.Action is not { Option: "cancel", Done: true, CardClosed: true })
                        return "cancel was not done while the answer streamed";
                    return first.Outcome == "cancelled" ? null : "the card was not cancelled";
                }

                if (_result.Cards.Any(card => card.Outcome != "finished"))
                    return "a card did not finish";
                if (_options.Contains("regenerate") && (!_result.Regenerated || _result.Cards.Count < 2))
                    return "regenerate did not run the job again in a new card";
                if (_options.Contains("apply") && _result.Applied is not { Done: true, Landed: true, CardClosed: true })
                    return "the applied text did not land in the target (or the card stayed open)";
                return null;
            }
        }

        /// <summary>What every run's end requires (a close option's too): no failed step, the click and a card, the close
        /// done before the send, and no request outside the stubs; null when they hold.</summary>
        private string? Verdict()
        {
            lock (_gate)
            {
                if (_result.FailedStep is { } step)
                    return $"{step}: the step failed";
                if (!_result.Clicked && !AIStub.SeamTaken)
                    return $"the {_hook} button was not clicked";
                if (_result.Cards.Count == 0)
                    return "no result card opened";
                if (CloseOption is { } option && _result.Action is not { Done: true, CardClosed: true })
                    return $"{option} was not done in the card's shown call";
                if (_result.Requests is { } requests)
                {
                    if (requests.NonStub != 0)
                        return "an AI request went outside the stub";
                    if (_hook != "pr-describe" && requests.Hosting != 0)
                        return "a hosting request was sent";
                    if (_hook == "pr-describe" && _result.HostingStub is { } hosting
                        && (hosting.NonStub != 0 || hosting.Observed != requests.Hosting))
                    {
                        return "a hosting request went outside the GitHub stub";
                    }
                }

                return null;
            }
        }

        /// <summary>The verdict of a run that ended by a close or the process's exit: <see cref="Verdict"/>, and without a
        /// close option an end the run's own path did not reach.</summary>
        private string? ExitVerdict() =>
            Verdict() ?? (CloseOption is null ? "the process ended before the run finished" : null);

        private string EndedBy()
        {
            lock (_gate)
            {
                if (_result.Action is { Option: "cancel", Done: true })
                    return "cancel";
                return _result.Applied is { Done: true } ? "applied" : "finished";
            }
        }

        // Record.

        private CardRecord? RecordOf(AI.AIResultSheet sheet)
        {
            lock (_gate)
                return _cards.FirstOrDefault(card => ReferenceEquals(card.Sheet, sheet)).Record;
        }

        private int CardCount()
        {
            lock (_gate)
                return _result.Cards.Count;
        }

        private static string PhaseName(AI.AIRun.RunPhase phase) => phase.ToString().ToLowerInvariant();

        private static string Bool(bool value) => value ? "true" : "false";

        private double Ms() => Math.Round(_clock.Elapsed.TotalMilliseconds, 1);

        private void Step(string id)
        {
            lock (_gate)
                _result.Steps.Add(new StepProbe { Id = id, Ms = Ms() });
        }

        private void RecordCounts()
        {
            IReadOnlyList<AIStub.StreamRecord> streams = AIStub.Streams();
            lock (_gate)
            {
                _result.AnswerStreams = streams.Count(stream => !stream.Chat && stream.Kind == "answer");
                _result.StoppedStreams = streams.Count(stream => !stream.Chat && stream.Kind == "answer" && stream.StoppedAt > 0);
                _result.Requests = new RequestCounts
                {
                    Ai = AIHttp.RequestCount,
                    StubAnswered = AIStub.Answered,
                    NonStub = AIStub.NonStub,
                    Hosting = AIStub.HostingRequests,
                };
                _result.HostingStub = new HostingStubCounts
                {
                    Answered = GitHubStub.Ledger.Answered,
                    NonStub = GitHubStub.Ledger.NonStub,
                    Observed = GitHubStub.Ledger.Observed,
                };
            }
        }

        /// <summary><see cref="Record"/> as the run's end, then exits with <paramref name="code"/>; only the first call
        /// (any thread).</summary>
        private void Finish(string? error, int code, string? endedBy)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            Record(error, code, endedBy);
            Environment.Exit(code);
        }

        /// <summary>Writes ai.json (<c>ok</c> without <paramref name="error"/>; <paramref name="code"/> and
        /// <paramref name="endedBy"/> null while the run goes on). A failed write is only traced. Any thread.</summary>
        private void Record(string? error, int? code, string? endedBy)
        {
            try
            {
                lock (_gate)
                {
                    _result.Ok = code is null ? null : error is null;
                    _result.Error = error;
                    _result.Exit = code;
                    _result.EndedBy = endedBy;
                    Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                    File.WriteAllText(_file, JsonSerializer.Serialize(_result, QaFlags.JsonOptions));
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                Trace.WriteLine($"Histq: ai.json not written: {failure.GetType().Name}");
            }
        }

        /// <summary>Probes\ai.json of a card run.</summary>
        private sealed class CardProbe
        {
            public string Hook { get; set; } = string.Empty;
            public List<string> Options { get; set; } = [];
            public bool StubFlag { get; set; }
            public string? StubMode { get; set; }
            public bool StateDirMode { get; set; }
            public bool MemoryKeychain { get; set; }
            public bool GitHubStub { get; set; }
            public string Target { get; set; } = string.Empty;
            public int? RewordRow { get; set; }
            public string? SquashRevisions { get; set; }
            public string? CreatePrBranch { get; set; }
            public bool Refused { get; set; }

            /// <summary><c>refused</c> for a refused run (as the Settings runs'); none otherwise.</summary>
            public string? Outcome { get; set; }
            public string? Refusal { get; set; }
            public bool? Ok { get; set; }
            public string? Error { get; set; }
            public int? Exit { get; set; }
            public string? EndedBy { get; set; }
            public string? FailedStep { get; set; }
            public bool ClickedBeforeOpen { get; set; }
            public bool Clicked { get; set; }
            public List<CardRecord> Cards { get; set; } = [];
            public ActionProbe? Action { get; set; }
            public bool Regenerated { get; set; }
            public ApplyProbe? Applied { get; set; }
            public bool WindowClosed { get; set; }
            public int AnswerStreams { get; set; }
            public int StoppedStreams { get; set; }
            public RequestCounts? Requests { get; set; }
            public HostingStubCounts? HostingStub { get; set; }
            public List<StepProbe> Steps { get; set; } = [];
        }

        private sealed class CardRecord
        {
            public string LogName { get; set; } = string.Empty;
            public double ShownMs { get; set; }
            public bool SkeletonAtShown { get; set; }
            public int? SkeletonFrame { get; set; }
            public double? ClickToFrameMs { get; set; }
            public bool? SkeletonAtFrame { get; set; }
            public double? FirstWordsMs { get; set; }
            public int? FirstWordsLength { get; set; }
            public string Outcome { get; set; } = "running";
            public double? EndedMs { get; set; }
            public int? AnswerLength { get; set; }
            public string? Error { get; set; }
            public List<string> Actions { get; set; } = [];
        }

        private sealed class ActionProbe
        {
            public string? Option { get; set; }
            public string? Phase { get; set; }
            public int ReplyChars { get; set; }
            public double Ms { get; set; }
            public bool? Done { get; set; }
            public bool? CardClosed { get; set; }
        }

        private sealed class ApplyProbe
        {
            public bool Done { get; set; }
            public bool? Landed { get; set; }
            public bool? CardClosed { get; set; }
            public bool? FormOpen { get; set; }
            public bool? SummaryOnly { get; set; }
            public bool? Amend { get; set; }
            public int? SummaryLength { get; set; }
            public int? DescriptionLength { get; set; }
            public bool? SummaryMatches { get; set; }
            public bool? DescriptionMatches { get; set; }
            public bool? RowIsReword { get; set; }
            public int? MessageLength { get; set; }
            public bool? MessageMatches { get; set; }
        }

        private sealed class RequestCounts
        {
            public long Ai { get; set; }
            public long StubAnswered { get; set; }
            public long NonStub { get; set; }
            public long Hosting { get; set; }
        }

        private sealed class HostingStubCounts
        {
            public int Answered { get; set; }
            public int NonStub { get; set; }
            public int Observed { get; set; }
        }

        private sealed class StepProbe
        {
            public string Id { get; set; } = string.Empty;
            public double Ms { get; set; }
        }
    }
}

namespace Histq.App.AI
{
    /// <summary>Suggest All's card QA hooks (AIBatchSheet.cs), raised for <see cref="QaAIConflictRun"/>, which does the
    /// Mac's batch seams (AIBatchSheet.swift 170-201 at ee39bcc) and records the batch. UI thread.</summary>
    internal sealed partial class AIBatchSheet
    {
        /// <summary>The card shows and its batch started, in the click's call.</summary>
        internal static event Action<AIBatchSheet>? QaBatchShown;

        /// <summary>Region <c>index</c>'s run was started.</summary>
        internal static event Action<AIBatchSheet, int>? QaBatchRegionStarted;

        /// <summary>Region <c>index</c>'s run ended with an answer or a failure.</summary>
        internal static event Action<AIBatchSheet, int>? QaBatchRegionEnded;

        /// <summary>The batch stopped asking: the regions with an answer and the failed ones.</summary>
        internal static event Action<AIBatchSheet, int, int>? QaBatchFinished;

        /// <summary>An action of the card, before it runs: apply, cancel, close, continue or escape.</summary>
        internal static event Action<AIBatchSheet, string>? QaBatchAction;

        /// <summary>Apply N's outcome: the regions it wrote (region order), or why it wrote nothing.</summary>
        internal static event Action<AIBatchSheet, IReadOnlyList<int>, string?>? QaBatchApplied;

        partial void QaShown() => QaBatchShown?.Invoke(this);

        partial void QaRegionStarted(int index) => QaBatchRegionStarted?.Invoke(this, index);

        partial void QaRegionEnded(int index) => QaBatchRegionEnded?.Invoke(this, index);

        partial void QaFinished(int ok, int failed) => QaBatchFinished?.Invoke(this, ok, failed);

        partial void QaAction(string action) => QaBatchAction?.Invoke(this, action);

        partial void QaApplied(IReadOnlyList<int> regions, string? refusal) => QaBatchApplied?.Invoke(this, regions, refusal);

        /// <summary>The tab whose card this is.</summary>
        internal RepoTabSession QaSession => _session;
    }
}

namespace Histq.App.Repo
{
    /// <summary>The conflict editor's AI Apply and Undo AI QA hooks (RepoTabSession.Conflict.cs), raised for
    /// <see cref="QaAIConflictRun"/>, and Ask AI's click (RepoTabSession.AI.cs) for <see cref="QaAIChatHookRun"/>. UI
    /// thread.</summary>
    internal sealed partial class RepoTabSession
    {
        /// <summary>An AI Apply ended: the regions given, and why it wrote nothing (null when it went through).</summary>
        internal static event Action<RepoTabSession, IReadOnlyList<int>, string?>? QaAIApplied;

        /// <summary>Undo AI went through: the unresolved count before and after.</summary>
        internal static event Action<RepoTabSession, int, int>? QaAIUndone;

        partial void QaAIResolutionsApplied(IReadOnlyList<int> regions, string? refusal) =>
            QaAIApplied?.Invoke(this, regions, refusal);

        partial void QaAIResolutionsUndone(int unresolvedBefore, int unresolvedAfter) =>
            QaAIUndone?.Invoke(this, unresolvedBefore, unresolvedAfter);

        /// <summary>Ask AI on a failure toast was clicked (M9 task 11.4, <see cref="QaAIChatHookRun"/>): the title's
        /// length in its chat line and whether a failed commit's message goes with it.</summary>
        internal static event Action<RepoTabSession, int, bool>? QaAskAI;

        partial void QaAskAIClicked(int titleLength, bool commitMessage) => QaAskAI?.Invoke(this, titleLength, commitMessage);
    }
}

namespace Histq.App.Conflict
{
    /// <summary>What <see cref="QaAIConflictRun"/> reads of Output's header.</summary>
    internal sealed partial class ConflictEditorView
    {
        /// <summary>Explain Conflict, Suggest Resolution and Suggest All as drawn: each pair's seam, whether one of its
        /// two (labelled or icon-only) is drawn, and that one's reason to be off (null: enabled; the set-up hint
        /// until the provider is ready).</summary>
        internal IReadOnlyList<(string Seam, bool Shown, string? Reason)> QaAIButtons() =>
            [.. new[] { _explain, _resolve, _suggestAll }.Select(pair =>
                pair.FirstOrDefault(button => button.Visibility == Visibility.Visible) is { } shown
                    ? (shown.Seam, true, shown.Reason)
                    : (pair[0].Seam, false, pair[0].Reason))];

        /// <summary>Output's header as laid out: the AI buttons icon-only, "N unresolved" shown, the AI area narrowed
        /// (past the last fallback), whether the arrows (or the counter without them) end inside the card, and the
        /// card's width. Null once the editor left its window (a close option's run) or the transform failed: never
        /// throws.</summary>
        internal (bool IconOnly, bool UnresolvedShown, bool AIClipped, bool NavigationInside, double CardWidth)?
            QaOutputHeader()
        {
            if (!_outputCard.IsLoaded || XamlRoot is null)
                return null;
            FrameworkElement last = _next.Visibility == Visibility.Visible ? _next : _counter;
            double right;
            try
            {
                right = last.TransformToVisual(_outputCard)
                    .TransformPoint(new Windows.Foundation.Point(last.ActualWidth, 0)).X;
            }
            catch (Exception)
            {
                return null;
            }

            return (_iconOnly, _unresolved.Visibility == Visibility.Visible,
                !double.IsPositiveInfinity(_aiActions.MaxWidth), right <= _outputCard.ActualWidth + 0.5,
                _outputCard.ActualWidth);
        }
    }
}

namespace Histq.App
{
    /// <summary>
    /// <c>-HistqAI resolve|resolve-all|explain-conflict[,option...]</c> with <c>-HistqConflictRun &lt;path&gt;:state</c>
    /// (QA builds only; M9 task 10.4; the Mac's conflict seams, AIStub.swift 21-40, AIResultSheet.swift 431-497 and
    /// AIBatchSheet.swift 170-201 at ee39bcc): once the launch's windows settled and the front window's tab shows its
    /// complete log, the WIP row is selected and <c>&lt;path&gt;</c>'s conflict editor opened as the conflict run opens
    /// it (<see cref="QaRepoProbes.OpenConflictForAIAsync"/>; the repo probes leave the flag to this run, which takes no
    /// step but <c>state</c>); then it waits for the file's <c>.aiignore</c> check (the AI buttons stay hidden until it
    /// landed), and the button's own seam (<see cref="AI.AIHookButton"/>) clicks Suggest Resolution (<c>resolve</c>: the
    /// result card), Suggest All (<c>resolve-all</c>: the batch card) or Explain Conflict (<c>explain-conflict</c>: the
    /// tab's chat) once it shows enabled.
    /// <list type="bullet">
    /// <item><c>resolve</c>: <c>finished resolution chars &lt;n&gt; first-line "…" reason "…"</c> (or <c>failed
    /// resolution: …</c>; on a file whose <c>.aiignore</c> state is not allowed, only the counts: <c>finished resolution
    /// chars &lt;n&gt; reason chars &lt;m&gt; text withheld (.aiignore &lt;state&gt;)</c>); <c>apply</c> presses Apply
    /// on the next dispatcher turn, then <c>apply resolution error none card-open false</c>, <c>form-open resolution
    /// false</c> and <c>resolution conflict &lt;k&gt; region &lt;r&gt; manual-regions [...] changed-regions [...]
    /// unresolved &lt;a&gt;-&gt;&lt;b&gt; line-break "…" output "…"</c>, as on the Mac.</item>
    /// <item><c>resolve-all</c>: <c>batch finished ok=&lt;n&gt; failed=&lt;m&gt;</c> once every region ended;
    /// <c>apply</c> presses Apply N on the next dispatcher turn (<c>apply-batch regions [...] error none</c>) and
    /// <c>undo</c> then does Undo AI as its button does (<c>unresolved &lt;a&gt;-&gt;&lt;b&gt;</c>, or <c>undo
    /// unavailable</c>).</item>
    /// <item><c>explain-conflict</c>: the chat opens on the conflict and its turn ends (the stub's <c>chat finished ai
    /// explain-conflict chars &lt;n&gt;</c>); nothing is written.</item>
    /// <item><c>close-tab</c> / <c>close-window</c>: the tab (as Ctrl+W: its window too when it was the last tab) or the
    /// window closed in the call that shows the card (<c>close-tab|close-window resolution phase preparing</c>), the batch
    /// card (<c>close-tab|close-window resolve-all started &lt;n&gt; of &lt;m&gt;</c>), or on the dispatcher turn after
    /// the chat turn started (<c>close-tab|close-window chat explain-conflict generating true</c>), before anything is
    /// sent.</item>
    /// <item>Windows-only <c>excluded</c> (a file <c>.aiignore</c> matches, such as the canary fixture's
    /// <c>canary-private.txt</c>): the seam never clicks; the run checks that the three buttons show off with "This file
    /// is excluded by .aiignore", then asks through the session as the hook's button would (<c>bypass
    /// &lt;hook&gt;</c>): the card, every region of the batch or the chat turn must fail with the <c>.aiignore</c>
    /// error, nothing is sent and the conflict is unchanged.</item>
    /// </list>
    /// <para>
    /// <c>&lt;stateDir&gt;\Probes\ai.json</c> (target <c>conflict</c>) holds the flags, the conflict (<c>conflictPath</c>,
    /// <c>regions</c>, <c>unresolvedAtOpen</c>, <c>aiIgnore</c>), the buttons as drawn (<c>buttons</c>) and Output's header
    /// as laid out (<c>outputHeader</c>, record only), whether the seam
    /// clicked, the card (<c>card</c>), the batch (<c>batch</c>: its regions' outcomes) or the chat (<c>chat</c>), the
    /// option done (<c>action</c>), what Apply landed (<c>applied</c>) and what Undo AI put back (<c>undone</c>), each as
    /// lengths, counts and booleans (the answer compared with side A then side B, the Output region with the answer as
    /// Apply converts it, the file on disk with itself at open), <c>unchanged</c> (Output and its unresolved count as at
    /// open), the request counts and the steps; never file text. <c>ok</c> is decided at the end (see
    /// <see cref="Check"/>); the file is written interim (<c>ok</c> and <c>exit</c> left out) when a window closes.
    /// Without the stub or a state dir, without <c>-HistqConflictRun</c>, with steps other than <c>state</c>, or with
    /// options the hook does not take, it refuses before anything opens (<c>refused</c> true, exit 2). Quits as File ›
    /// Exit saves and exits 0, 1 when a check failed, 3 when not done in 3 minutes; a close option ends the process (or
    /// the run 5 s after the close). Graded by <c>qa-data.sh check-ai</c>; its request bodies by <c>qa-data.sh
    /// check-ai-canary</c>.
    /// </para>
    /// </summary>
    internal sealed class QaAIConflictRun
    {
        /// <summary>The <c>.aiignore</c> text of the three buttons on an excluded file (RepoTabSession.Conflict.cs).</summary>
        private const string ExcludedReason = "This file is excluded by .aiignore";

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan OpenLimit = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan StepLimit = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan EndLimit = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan CloseFallback = TimeSpan.FromSeconds(5);

        private const int MaxTurns = 20;
        private const int MaxActions = 20;

        private readonly string _hook;
        private readonly IReadOnlySet<string> _options = QaAIFlags.Options;
        private readonly ConflictProbe _result = new();
        private readonly Lock _gate = new();
        private readonly Stopwatch _clock = new();
        private DispatcherQueue? _dispatcher;
        private WindowManager? _windows;
        private string _file = string.Empty;
        private string _path = string.Empty;
        private string _step = "load";
        private int _finished;
        private MainWindow? _window;
        private Guid _tabId;
        private RepoTabSession? _session;
        private AIChatModel? _model;
        private AI.AIResultSheet? _sheet;
        private AI.AIBatchSheet? _batchSheet;
        private bool _closeTaken;
        private bool _applyTaken;
        private bool _bypassed;
        private int _fallbackArmed;

        /// <summary>The conflict as opened: Output's text, its unresolved count and the file's bytes' hash.</summary>
        private string? _outputAtOpen;
        private int _unresolvedAtOpen = -1;
        private byte[]? _hashAtOpen;

        /// <summary>What the session's own hook said of the last AI Apply (its regions, its refusal).</summary>
        private (List<int> Regions, string? Refusal)? _sessionApplied;

        /// <param name="hook">One of <see cref="QaAIFlags.ConflictHooks"/>.</param>
        internal QaAIConflictRun(string hook) => _hook = hook;

        /// <summary>The close option: <c>close-tab</c> or <c>close-window</c>; null without one.</summary>
        private string? CloseOption =>
            _options.Contains("close-tab") ? "close-tab" : _options.Contains("close-window") ? "close-window" : null;

        /// <summary><c>excluded</c>: the file is one <c>.aiignore</c> matches; nothing may be sent.</summary>
        private bool Excluded => _options.Contains("excluded");

        /// <summary>The job's log name (the card's, the batch's hook, the chat turn's).</summary>
        private string LogName => _hook switch
        {
            "resolve" => "resolution",
            "resolve-all" => "resolve-all",
            _ => "explain-conflict",
        };

        /// <summary>Runs once <paramref name="ready"/> (never faulting) ends. UI thread.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            _file = Path.Combine(paths.Root, "Probes", "ai.json");
            _dispatcher = DispatcherQueue.GetForCurrentThread();
            _windows = windows;
            string? spec = QaAIFlags.ConflictRun;
            int colon = spec?.IndexOf(':', StringComparison.Ordinal) ?? -1;
            _path = colon > 0 ? spec![..colon] : string.Empty;
            string[] steps = colon > 0
                ? spec![(colon + 1)..].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : [];
            lock (_gate)
            {
                _result.Hook = _hook;
                _result.Options = [.. _options.Order(StringComparer.Ordinal).Select(option => DisplayText.Sanitize(option, 64))];
                _result.StubFlag = QaAIFlags.StubGiven;
                _result.StubMode = AIStub.Mode;
                _result.StateDirMode = paths.IsStateDirMode;
                _result.MemoryKeychain = AIKeys.IsInMemory;
                _result.ConflictRunGiven = spec is not null;
                _result.ConflictPath = _path.Length > 0 ? DisplayText.Sanitize(_path, 200) : null;
                _result.Excluded = Excluded;
            }

            string? refusal = !paths.IsStateDirMode
                ? $"refused: {StatePaths.StateDirFlag} <dir> is required: the conflict run works only in state-dir runs"
                : !AIStub.IsEnabled
                    ? $"refused: {QaAIFlags.StubFlag} YES|error is required: without it the conflict's AI would reach a real provider"
                : spec is null
                    ? $"refused: {_hook} needs {QaAIFlags.ConflictRunFlag} <path>:state (the conflict to open)"
                : colon <= 0
                    ? $"refused: {QaAIFlags.ConflictRunFlag} must be <path>:<steps>"
                : steps.Any(step => step != "state")
                    ? $"refused: with {_hook} the conflict run takes no step but state"
                : OptionRefusal();
            if (refusal is not null)
            {
                _ = RefuseAsync(ready, refusal);
                return;
            }

            // Before any await: a seam can click as soon as its button shows.
            AI.AIResultSheet.QaCardShown += OnCardShown;
            AI.AIResultSheet.QaCardFirstWords += OnCardFirstWords;
            AI.AIResultSheet.QaCardEnded += OnCardEnded;
            AI.AIBatchSheet.QaBatchShown += OnBatchShown;
            AI.AIBatchSheet.QaBatchRegionStarted += OnBatchRegionStarted;
            AI.AIBatchSheet.QaBatchRegionEnded += OnBatchRegionEnded;
            AI.AIBatchSheet.QaBatchFinished += OnBatchFinished;
            AI.AIBatchSheet.QaBatchAction += OnBatchAction;
            RepoTabSession.QaAIApplied += OnSessionApplied;
            RepoTabSession.QaAIUndone += OnSessionUndone;
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            _ = Task.Delay(Watchdog).ContinueWith(
                _ => Finish($"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes", 3, "watchdog"),
                TaskScheduler.Default);
            Application.Current.UnhandledException += (_, e) => Finish(e.Exception.GetType().Name, 1, "crash");
            _ = RunAsync(windows, ready);
        }

        /// <summary>Why the options can't run with the hook; null when they can.</summary>
        private string? OptionRefusal()
        {
            string[] allowed = _hook switch
            {
                "resolve" => ["apply", "close-tab", "close-window", "excluded"],
                "resolve-all" => ["apply", "undo", "close-tab", "close-window", "excluded"],
                _ => ["close-tab", "close-window", "excluded"],
            };
            if (_options.FirstOrDefault(option => !allowed.Contains(option, StringComparer.Ordinal)) is { } other)
                return $"refused: {_hook} takes no option {DisplayText.Sanitize(other, 64)}";
            if (_options.Contains("close-tab") && _options.Contains("close-window"))
                return "refused: close-tab and close-window can't both run";
            if (Excluded && _options.Count > 1)
                return "refused: excluded takes no other option (nothing is clicked)";
            if (CloseOption is not null && _options.Count > 1)
                return $"refused: {CloseOption} takes no other option (the close comes before the send)";
            return _options.Contains("undo") && !_options.Contains("apply") ? "refused: undo needs apply" : null;
        }

        /// <summary>A refused run: nothing opens or is clicked; the counts are taken once the launch's windows are up,
        /// then the file is written and the process exits 2.</summary>
        private async Task RefuseAsync(Task ready, string reason)
        {
            await ready;
            AIStub.Log($"refused {_hook}: {reason}");
            lock (_gate)
            {
                _result.Refused = true;
                _result.Outcome = "refused";
                _result.Refusal = reason;
            }

            RecordCounts();
            await AIStub.FlushLogAsync();
            await Task.Run(() => Finish(reason, 2, "refused"));
        }

        private async Task RunAsync(WindowManager windows, Task ready)
        {
            string? failure = null;
            try
            {
                // Resumes on the UI thread (its SynchronizationContext), as every await below.
                await ready;
                await windows.QaSettleAsync(SettleLimit);
                _clock.Start();

                _step = "layout";
                RepoLayoutView layout = await QaAIExplainRun.LayoutAsync(windows);
                TakeWindow(windows);
                RepoTabSession session = layout.QaSession;
                _session = session;
                AIChatModel model = layout.ChatBubble.Model;
                _model = model;
                model.Changed += OnChatChanged;
                model.TurnEnded += OnTurnEnded;
                lock (_gate)
                    _result.ClickedBeforeOpen = AIStub.SeamTaken;
                Step("layout");

                _step = "open";
                (Conflict.ConflictEditorView editor, bool placeholder, double? loadMs) =
                    await QaRepoProbes.OpenConflictForAIAsync(layout, _path, OpenLimit);
                // Taken here, or already in a hook's call when the seam clicked first (TakeOpenState).
                if (!TakeOpenState(session))
                    throw new InvalidOperationException("the conflict editor shows no line merge");
                lock (_gate)
                {
                    _result.PlaceholderAtSelect = placeholder;
                    _result.LoadMs = loadMs;
                }

                _hashAtOpen = await HashAsync(session);
                Step("open");

                _step = "aiignore";
                // Recorded by a hook when the seam clicked (and a close closed the tab) before this poll saw it.
                if (!await QaAIExplainRun.UntilAsync(() => TakeIgnoreState(session), StepLimit))
                    throw new TimeoutException($"the .aiignore check did not land within {StepLimit.TotalSeconds} s");
                Step("aiignore");

                if (Excluded)
                {
                    await BypassAsync(editor, session);
                }
                else
                {
                    _step = "click";
                    if (!await QaAIExplainRun.UntilAsync(() => AIStub.SeamTaken && Opened(), StepLimit))
                    {
                        RecordButtons(editor);
                        throw new InvalidOperationException(
                            $"the {_hook} button was not clicked within {StepLimit.TotalSeconds} s (ai.log's unavailable line says why)");
                    }

                    RecordButtons(editor);
                    lock (_gate)
                        _result.Clicked = true;
                    Step("click");
                    if (CloseOption is not null)
                    {
                        // The close was done in the card's shown call (the chat's: on the next turn), which armed its
                        // fallback; the window or the process ends the run.
                        return;
                    }
                }

                _step = "end";
                if (!await QaAIExplainRun.UntilAsync(Settled, EndLimit))
                    throw new TimeoutException($"the {_hook} job did not end within {EndLimit.TotalSeconds} s");
                // The dispatcher turns queued by the last hook (an apply's, an undo's log lines) ran.
                await Task.Delay(50);
                Step("end");
            }
            catch (Exception error) when (_closeTaken && CloseOption is not null)
            {
                // The close option closed the tab or the window under this path: the close's fallback (or the process's
                // exit) ends the run with its verdict.
                Trace.WriteLine($"Histq: conflict run {_step} after the close: {error.GetType().Name}");
                return;
            }
            catch (Exception error)
            {
                failure = $"{_step}: {error.GetType().Name}: {DisplayText.Sanitize(error.Message, 300)}";
                lock (_gate)
                    _result.FailedStep = _step;
            }

            await RecordEndAsync();
            failure ??= Check();
            // What is still open goes (nothing is saved: Save is the user's).
            _session?.CloseAI();
            if (_model is { } chat)
                await chat.PendingStore;
            await AIStub.FlushLogAsync();
            windows.QaQuit();
            await Task.Run(() => Finish(failure, failure is null ? 0 : 1, EndedBy()));
        }

        /// <summary><c>excluded</c>: the three buttons drawn off with the <c>.aiignore</c> text (the seam never clicks
        /// them), then the hook asked through the session as its button would (<c>bypass &lt;hook&gt;</c>).</summary>
        private async Task BypassAsync(Conflict.ConflictEditorView editor, RepoTabSession session)
        {
            _step = "buttons";
            bool off = await QaAIExplainRun.UntilAsync(() =>
            {
                IReadOnlyList<(string Seam, bool Shown, string? Reason)> buttons = editor.QaAIButtons();
                // The .aiignore text itself: the set-up hint (keys still being read) is not it.
                return buttons.Count == 3 && buttons.All(button => button.Shown && button.Reason == ExcludedReason);
            }, StepLimit);
            // A few frames: a seam that would click (wrongly) has its turn.
            await QaTabProbes.FramesAsync(10);
            RecordButtons(editor);
            if (!off)
                throw new InvalidOperationException($"the AI buttons did not show off within {StepLimit.TotalSeconds} s");
            lock (_gate)
                _result.Clicked = AIStub.SeamTaken;
            Step("buttons");

            _step = "bypass";
            XamlRoot root = editor.XamlRoot ?? throw new InvalidOperationException("the conflict editor has no window");
            AIStub.Log($"bypass {_hook}");
            _bypassed = true;
            lock (_gate)
                _result.Bypassed = true;
            switch (_hook)
            {
                case "resolve":
                    session.SuggestResolution(root);
                    break;
                case "resolve-all":
                    session.SuggestAll(root);
                    break;
                default:
                    session.ExplainConflictInChat();
                    break;
            }

            if (!await QaAIExplainRun.UntilAsync(Opened, StepLimit))
                throw new InvalidOperationException($"{_hook} through the session opened nothing");
            Step("bypass");
        }

        /// <summary>The hook's card, batch card or chat turn was opened by the click.</summary>
        private bool Opened()
        {
            lock (_gate)
            {
                return _hook switch
                {
                    "resolve" => _result.Card is not null,
                    "resolve-all" => _result.Batch is not null,
                    _ => _result.Chat is { Started: true },
                };
            }
        }

        /// <summary>The front window and its selected tab, the conflict's (once).</summary>
        private void TakeWindow(WindowManager windows)
        {
            if (_window is not null || windows.Windows.Count == 0)
                return;
            MainWindow window = windows.Windows[0];
            _window = window;
            _tabId = window.Tabs.SelectedTabId ?? Guid.Empty;
            window.Closed += (_, _) => OnWindowClosed();
            // A tab closed (here or after a prompt) changes the window's tabs: the close option's record follows.
            window.StateChanged += (_, _) => RefreshClose();
        }

        /// <summary>The session's line merge while it shows the conflict; null otherwise.</summary>
        private ThreeWayMerge? CurrentMerge() =>
            _session?.Conflict is ConflictState.Loaded { Document.Merge: { } merge } ? merge : null;

        /// <summary>The conflict as opened (once): Output's text and its counts, before an AI button shows (none shows
        /// before the <c>.aiignore</c> check, so nothing changed Output yet); false while no line merge is loaded. UI
        /// thread.</summary>
        private bool TakeOpenState(RepoTabSession session)
        {
            if (_outputAtOpen is not null)
                return true;
            if (session.Conflict is not ConflictState.Loaded { Document: { Merge: { } merge } document })
                return false;
            _outputAtOpen = string.Concat(merge.OutputLines);
            _unresolvedAtOpen = merge.UnresolvedCount;
            lock (_gate)
            {
                _result.ConflictOpened = true;
                _result.Regions = merge.ConflictCount;
                _result.UnresolvedAtOpen = merge.UnresolvedCount;
                _result.Utf8 = document.IsUtf8;
            }

            return true;
        }

        /// <summary>The file's <c>.aiignore</c> state once it landed (once); true when recorded. UI thread.</summary>
        private bool TakeIgnoreState(RepoTabSession session)
        {
            lock (_gate)
            {
                if (_result.AIIgnore is not null)
                    return true;
                if (session.ConflictAIIgnoreState == ConflictAIIgnore.Checking)
                    return false;
                _result.AIIgnore = IgnoreName(session.ConflictAIIgnoreState);
                return true;
            }
        }

        /// <summary>A hook's card or chat opened: the open state, the <c>.aiignore</c> state and the click recorded in
        /// its call, before a close option can close the tab under them (the run's own poll may come too late).</summary>
        private void TakeClickState(RepoTabSession session)
        {
            _session ??= session;
            TakeOpenState(session);
            TakeIgnoreState(session);
            lock (_gate)
                _result.Clicked = AIStub.SeamTaken;
        }

        // Hooks (UI thread).

        /// <summary>A resolution's card shows, in the click's call: its record, and a close option done here (the Mac's
        /// <c>debugClose</c>), before the job's content is sent.</summary>
        private void OnCardShown(AI.AIResultSheet sheet)
        {
            if (_hook != "resolve" || sheet.Run.Job is not AI.AIJob.Resolution || _sheet is not null
                || (_session is not null && !ReferenceEquals(sheet.QaSession, _session)))
            {
                return;
            }

            _sheet = sheet;
            TakeClickState(sheet.QaSession);
            lock (_gate)
            {
                _result.Card = new CardRecord
                {
                    LogName = sheet.Run.Job.LogName, ShownMs = Ms(), SkeletonAtShown = sheet.ShowsSkeleton,
                };
            }

            if (CloseOption is { } option && !_closeTaken)
            {
                _closeTaken = true;
                Close(option, $"{option} {sheet.Run.Job.LogName} phase {PhaseName(sheet.Run.Phase)}",
                    PhaseName(sheet.Run.Phase), () => sheet.IsClosed);
            }
        }

        private void OnCardFirstWords(AI.AIResultSheet sheet, int length)
        {
            if (!ReferenceEquals(sheet, _sheet))
                return;
            lock (_gate)
            {
                if (_result.Card is { } card)
                {
                    card.FirstWordsMs = Math.Round(Ms() - card.ShownMs, 1);
                    card.FirstWordsLength = length;
                }
            }
        }

        /// <summary>The card's run ended: the Mac's <c>debugFinished</c> line, then <c>apply</c> on the next dispatcher
        /// turn.</summary>
        private void OnCardEnded(AI.AIResultSheet sheet)
        {
            if (!ReferenceEquals(sheet, _sheet) || sheet.Run.Job is not AI.AIJob.Resolution job)
                return;
            AI.AIRun run = sheet.Run;
            lock (_gate)
            {
                if (_result.Card is { } card)
                {
                    card.Outcome = run.Answer is null ? "failed" : "finished";
                    card.EndedMs = Ms();
                    card.AnswerLength = run.Answer?.Length;
                    card.ReasonLength = run.Reason?.Length;
                    card.AnswerIsSides = run.Answer is { } text ? IsSides(text, job.Target) : null;
                    card.Error = run.Error is { } error ? DisplayText.Sanitize(error, 300) : null;
                }
            }

            if (run.Answer is not { } answer)
            {
                AIStub.Log($"failed {run.Job.LogName}: {DisplayText.Sanitize(run.Error ?? "", 300)}");
                return;
            }

            string? ignore;
            lock (_gate)
                ignore = _result.AIIgnore;
            if (ignore != "allowed")
            {
                // Defence in depth: a file .aiignore matches (or whose check did not allow it) never gets its answer's
                // text into ai.log, only its counts.
                AIStub.Log(string.Create(CultureInfo.InvariantCulture,
                    $"finished {run.Job.LogName} chars {answer.Length}")
                    + (run.Reason is { } withheld
                        ? string.Create(CultureInfo.InvariantCulture, $" reason chars {withheld.Length}")
                        : "")
                    + $" text withheld (.aiignore {ignore ?? "unknown"})");
            }
            else
            {
                string firstLine = answer.Split('\n').FirstOrDefault(line => line.Length > 0) ?? "";
                AIStub.Log(string.Create(CultureInfo.InvariantCulture,
                    $"finished {run.Job.LogName} chars {answer.Length} first-line {AIStub.Quoted(firstLine)}")
                    + (run.Reason is { } reason ? " reason " + AIStub.Quoted(reason) : ""));
            }

            if (_options.Contains("apply") && !_applyTaken)
            {
                _applyTaken = true;
                _dispatcher?.TryEnqueue(() => ApplyCard(sheet, job.Target, answer));
            }
        }

        /// <summary>Apply as its button does, then the Mac's lines and what landed (lengths, counts and booleans).</summary>
        private void ApplyCard(AI.AIResultSheet sheet, AI.AIResolutionTarget target, string answer)
        {
            if (sheet.IsClosed || _session is not { } session || CurrentMerge()?.Clone() is not { } before)
            {
                AIStub.Log("apply resolution skipped: the card closed");
                lock (_gate)
                    _result.Applied = new ApplyProbe { Done = false };
                return;
            }

            _sessionApplied = null;
            sheet.Apply();
            bool cardOpen = session.AIResultRun is not null;
            AIStub.Log($"apply resolution error {sheet.ApplyError ?? "none"} card-open {Bool(cardOpen)}");
            AIStub.Log("form-open resolution false");
            var applied = new ApplyProbe
            {
                Done = sheet.ApplyError is null,
                Refusal = sheet.ApplyError,
                Regions = [target.Region],
                SessionRegions = _sessionApplied?.Regions,
                SessionRefused = _sessionApplied is { } own ? own.Refusal is not null : null,
                CardClosed = sheet.IsClosed && !cardOpen,
                UnresolvedBefore = before.UnresolvedCount,
                Dirty = session.IsConflictDirty,
            };
            if (CurrentMerge() is { } after && target.Region < after.Regions.Count)
            {
                List<int> manual = [.. Enumerable.Range(0, after.Regions.Count).Where(i => after.Regions[i].IsManual)];
                List<int> changed = [.. Enumerable.Range(0, Math.Min(before.Regions.Count, after.Regions.Count))
                    .Where(i => after.Regions[i].IsManual != before.Regions[i].IsManual
                        || after.Regions[i].IsUnresolved != before.Regions[i].IsUnresolved)];
                MergeRegion region = after.Regions[target.Region];
                string output = Joined(after.OutputLines, region.Output);
                AIStub.Log(string.Create(CultureInfo.InvariantCulture,
                    $"resolution conflict {target.Conflict} region {target.Region} manual-regions {List(manual)} ")
                    + string.Create(CultureInfo.InvariantCulture,
                        $"changed-regions {List(changed)} unresolved {before.UnresolvedCount}->{after.UnresolvedCount} ")
                    + $"line-break {AIStub.Quoted(target.LineBreak)} output {AIStub.Quoted(output)}");
                applied.UnresolvedAfter = after.UnresolvedCount;
                applied.ChangedRegions = changed;
                bool matches = output == AIPrompts.ResolutionText(answer, target.LineBreak, target.NeedsFinalBreak);
                applied.OutputMatches = matches;
                applied.Landed = applied.Done && matches && region.IsManual && !region.IsUnresolved
                    && changed.SequenceEqual([target.Region]) && after.UnresolvedCount == before.UnresolvedCount - 1;
            }

            lock (_gate)
                _result.Applied = applied;
        }

        /// <summary>Suggest All's card shows, in the click's call: its record, and a close option done here (the Mac's
        /// <c>debugClose</c>) while the batch runs.</summary>
        private void OnBatchShown(AI.AIBatchSheet sheet)
        {
            if (_hook != "resolve-all" || _batchSheet is not null
                || (_session is not null && !ReferenceEquals(sheet.QaSession, _session)))
            {
                return;
            }

            _batchSheet = sheet;
            TakeClickState(sheet.QaSession);
            AI.AIBatch batch = sheet.Batch;
            lock (_gate)
            {
                _result.Batch = new BatchRecord
                {
                    ShownMs = Ms(),
                    Targets = batch.Targets.Count,
                    Started = batch.Started,
                    // The first region's run started in the click's call, before this.
                    RegionRecords = [.. batch.Targets.Select((target, index) => new RegionRecord
                    {
                        Conflict = target.Conflict, Region = target.Region,
                        Outcome = index < batch.Started ? "asking" : "waiting",
                    })],
                };
            }

            if (CloseOption is { } option && !_closeTaken)
            {
                _closeTaken = true;
                Close(option, string.Create(CultureInfo.InvariantCulture,
                    $"{option} resolve-all started {batch.Started} of {batch.Runs.Count}"), null, () => sheet.IsClosed);
            }
        }

        private void OnBatchRegionStarted(AI.AIBatchSheet sheet, int index)
        {
            if (!ReferenceEquals(sheet, _batchSheet))
                return;
            lock (_gate)
            {
                if (_result.Batch is { } batch && index >= 0 && index < batch.RegionRecords.Count)
                {
                    batch.RegionRecords[index].Outcome = "asking";
                    batch.Started = sheet.Batch.Started;
                }
            }
        }

        private void OnBatchRegionEnded(AI.AIBatchSheet sheet, int index)
        {
            if (!ReferenceEquals(sheet, _batchSheet) || index < 0 || index >= sheet.Batch.Runs.Count)
                return;
            AI.AIRun run = sheet.Batch.Runs[index];
            AI.AIResolutionTarget target = sheet.Batch.Targets[index];
            lock (_gate)
            {
                if (_result.Batch is not { } batch || index >= batch.RegionRecords.Count)
                    return;
                RegionRecord record = batch.RegionRecords[index];
                record.Outcome = run.Answer is null ? "failed" : "finished";
                record.AnswerLength = run.Answer?.Length;
                record.ReasonLength = run.Reason?.Length;
                record.AnswerIsSides = run.Answer is { } text ? IsSides(text, target) : null;
                record.Error = run.Error is { } error ? DisplayText.Sanitize(error, 300) : null;
            }
        }

        /// <summary>The batch stopped asking: the Mac's <c>batch finished</c> line, then <c>apply</c> (and
        /// <c>undo</c>) on the next dispatcher turn.</summary>
        private void OnBatchFinished(AI.AIBatchSheet sheet, int ok, int failed)
        {
            if (!ReferenceEquals(sheet, _batchSheet))
                return;
            AIStub.Log(string.Create(CultureInfo.InvariantCulture, $"batch finished ok={ok} failed={failed}"));
            lock (_gate)
            {
                if (_result.Batch is { } batch)
                {
                    batch.Finished = true;
                    batch.Ok = ok;
                    batch.Failed = failed;
                    batch.Started = sheet.Batch.Started;
                    batch.EndedMs = Ms();
                }
            }

            if (_options.Contains("apply") && !_applyTaken)
            {
                _applyTaken = true;
                _dispatcher?.TryEnqueue(() => ApplyBatch(sheet));
            }
        }

        private void OnBatchAction(AI.AIBatchSheet sheet, string action)
        {
            if (!ReferenceEquals(sheet, _batchSheet))
                return;
            lock (_gate)
            {
                if (_result.Batch is { } batch && batch.Actions.Count < MaxActions)
                    batch.Actions.Add(DisplayText.Sanitize(action, 32));
            }
        }

        /// <summary>Apply N as its button does (<c>apply-batch regions [...] error ...</c>), then <c>undo</c> as Undo
        /// AI's button does (<c>unresolved &lt;a&gt;-&gt;&lt;b&gt;</c>), as the Mac's <c>debugFinished</c>.</summary>
        private void ApplyBatch(AI.AIBatchSheet sheet)
        {
            if (sheet.IsClosed || _session is not { } session || CurrentMerge()?.Clone() is not { } before)
            {
                AIStub.Log("apply-batch skipped: the card closed");
                lock (_gate)
                    _result.Applied = new ApplyProbe { Done = false };
                return;
            }

            IReadOnlyList<(AI.AIResolutionTarget Target, string Answer)> chosen = sheet.Batch.Chosen;
            List<int> regions = [.. chosen.Select(item => item.Target.Region)];
            _sessionApplied = null;
            sheet.Apply();
            AIStub.Log($"apply-batch regions {List(regions)} error {sheet.ApplyError ?? "none"}");
            var applied = new ApplyProbe
            {
                Done = regions.Count > 0 && sheet.ApplyError is null,
                Refusal = sheet.ApplyError,
                Regions = regions,
                SessionRegions = _sessionApplied?.Regions,
                SessionRefused = _sessionApplied is { } own ? own.Refusal is not null : null,
                CardClosed = sheet.IsClosed,
                UnresolvedBefore = before.UnresolvedCount,
                Dirty = session.IsConflictDirty,
            };
            if (CurrentMerge() is { } after)
            {
                bool matches = chosen.Count > 0 && chosen.All(item => item.Target.Region < after.Regions.Count
                    && after.Regions[item.Target.Region].IsManual
                    && Joined(after.OutputLines, after.Regions[item.Target.Region].Output)
                        == AIPrompts.ResolutionText(item.Answer, item.Target.LineBreak, item.Target.NeedsFinalBreak));
                applied.UnresolvedAfter = after.UnresolvedCount;
                applied.OutputMatches = matches;
                applied.Landed = applied.Done && matches && after.UnresolvedCount == before.UnresolvedCount - regions.Count;
            }

            lock (_gate)
                _result.Applied = applied;
            if (_options.Contains("undo"))
                Undo(session);
        }

        /// <summary>Undo AI as its button does: the unresolved count before and after (<c>unresolved
        /// &lt;a&gt;-&gt;&lt;b&gt;</c>), or <c>undo unavailable</c>.</summary>
        private void Undo(RepoTabSession session)
        {
            if (!session.CanUndoAIResolutions || CurrentMerge() is not { } merge)
            {
                AIStub.Log("undo unavailable");
                lock (_gate)
                    _result.Undone = new UndoProbe { Available = false, Done = false };
                return;
            }

            int before = merge.UnresolvedCount;
            bool done = session.UndoAIResolutions();
            int after = CurrentMerge()?.UnresolvedCount ?? -1;
            AIStub.Log(string.Create(CultureInfo.InvariantCulture, $"unresolved {before}->{after}"));
            lock (_gate)
            {
                _result.Undone ??= new UndoProbe();
                UndoProbe undone = _result.Undone;
                undone.Available = true;
                undone.Done = done;
                undone.UnresolvedBefore = before;
                undone.UnresolvedAfter = after;
                undone.BackToStart = after == _unresolvedAtOpen;
                undone.OutputRestored = CurrentMerge() is { } now && string.Concat(now.OutputLines) == _outputAtOpen;
            }
        }

        private void OnSessionApplied(RepoTabSession session, IReadOnlyList<int> regions, string? refusal)
        {
            if (ReferenceEquals(session, _session))
                _sessionApplied = ([.. regions], refusal);
        }

        private void OnSessionUndone(RepoTabSession session, int before, int after)
        {
            if (!ReferenceEquals(session, _session))
                return;
            lock (_gate)
            {
                _result.Undone ??= new UndoProbe();
                _result.Undone.SessionBefore = before;
                _result.Undone.SessionAfter = after;
            }
        }

        /// <summary>The chat changed: its first change with a turn generating after the click (or the bypass) records the
        /// chat, and <c>close-tab</c> / <c>close-window</c> are done on the next dispatcher turn, before anything is sent
        /// (the Mac's <c>onChange(of: isGenerating)</c>).</summary>
        private void OnChatChanged()
        {
            if (_hook != "explain-conflict" || _model is not { IsGenerating: true } model || !(AIStub.SeamTaken || _bypassed))
                return;
            if (_session is { } session)
                TakeClickState(session);
            lock (_gate)
            {
                _result.Chat ??= new ChatRecord { StartedMs = Ms() };
                _result.Chat.Started = true;
                _result.Chat.Opened = model.IsExpanded;
            }

            if (CloseOption is not { } option || _closeTaken)
                return;
            _closeTaken = true;
            _dispatcher?.TryEnqueue(() =>
            {
                if (_model is not { IsGenerating: true } chat)
                {
                    AIStub.Log($"{option} skipped: the turn had ended");
                    lock (_gate)
                        _result.Action = new ActionProbe { Option = option, Ms = Ms(), Done = false };
                    return;
                }

                Close(option, $"{option} chat {_hook} generating {Bool(chat.IsGenerating)}", null, ChatTargetClosed);
            });
        }

        private void OnTurnEnded(AIChatTurnEnd end)
        {
            if (_hook != "explain-conflict")
                return;
            lock (_gate)
            {
                _result.Chat ??= new ChatRecord { StartedMs = Ms() };
                // A turn that ended had started (a failure can end it before the chat's next change).
                _result.Chat.Started = true;
                _result.Chat.Opened |= _model?.IsExpanded == true;
                if (_result.Chat.Turns.Count >= MaxTurns)
                    return;
                _result.Chat.Turns.Add(new TurnProbe
                {
                    LogName = DisplayText.Sanitize(end.LogName, 64),
                    Outcome = end.Outcome switch
                    {
                        AIChatTurnOutcome.Finished => "finished",
                        AIChatTurnOutcome.Failed => "failed",
                        _ => "stopped",
                    },
                    ReplyLength = end.ReplyLength,
                    Error = end.Error is { } error ? DisplayText.Sanitize(error, 300) : null,
                    Ms = Ms(),
                });
            }
        }

        /// <summary>A close option: its line, then the tab (as Ctrl+W) or the window closed; the card or batch goes
        /// with it (RepoTabSession.CloseAI), before anything is sent. <paramref name="closed"/> reads whether what it
        /// closes is gone.</summary>
        private void Close(string option, string line, string? phase, Func<bool> closed)
        {
            // The run's own path may never resume (the window and the process go): the fallback ends it at the latest.
            StartCloseFallback();
            AIStub.Log(line);
            var action = new ActionProbe { Option = option, Phase = phase, Ms = Ms() };
            lock (_gate)
                _result.Action = action;
            if (_window is not { } window)
            {
                AIStub.Log($"{option} skipped: no window");
                lock (_gate)
                    action.Done = false;
                return;
            }

            try
            {
                if (option == "close-tab")
                    _ = window.Manager.CloseTabsAsync(window, [_tabId], tabs => tabs.CloseTab(_tabId));
                else
                    _ = window.Manager.TryCloseWindowAsync(window);
            }
            catch (Exception error)
            {
                lock (_gate)
                {
                    _result.FailedStep = "close";
                    action.Done = false;
                }

                Trace.WriteLine($"Histq: conflict run {option} failed: {error.GetType().Name}");
                return;
            }

            lock (_gate)
            {
                action.Done = true;
                action.Closed = closed();
            }
        }

        /// <summary>Explain Conflict's close option done: the window closed, or for <c>close-tab</c> the tab gone from
        /// its window's tabs (read on the UI thread only; off it, only a closed window counts). Any thread.</summary>
        private bool ChatTargetClosed()
        {
            lock (_gate)
            {
                if (_result.WindowClosed)
                    return true;
            }

            return CloseOption == "close-tab" && _tabId != Guid.Empty && _window is { } window
                && _dispatcher?.HasThreadAccess == true && window.Tabs.Tabs.All(tab => tab.Id != _tabId);
        }

        /// <summary>What closed after the close's own call (the tab disposed later) is recorded so. Any thread.</summary>
        private void RefreshClose()
        {
            bool closed = _hook switch
            {
                "resolve" => _sheet is { IsClosed: true },
                "resolve-all" => _batchSheet is { IsClosed: true },
                _ => ChatTargetClosed(),
            };
            lock (_gate)
            {
                if (closed && _result.Action is { Done: true, Closed: not true } action)
                    action.Closed = true;
            }
        }

        private void OnWindowClosed()
        {
            lock (_gate)
                _result.WindowClosed = true;
            RefreshClose();
            RecordCounts();
            if (Volatile.Read(ref _finished) == 0)
                Record(null, null, "window-closed");
        }

        /// <summary>A close option ends the run 5 s after the close at the latest (when the process lives on).</summary>
        private void StartCloseFallback()
        {
            if (Interlocked.Exchange(ref _fallbackArmed, 1) == 1)
                return;
            _ = Task.Run(async () =>
            {
                await Task.Delay(CloseFallback).ConfigureAwait(false);
                try
                {
                    RefreshClose();
                    RecordCounts();
                    await AIStub.FlushLogAsync().ConfigureAwait(false);
                }
                finally
                {
                    string? verdict = ExitVerdict();
                    Finish(verdict, verdict is null ? 0 : 1, CloseOption);
                }
            });
        }

        /// <summary>The process ends: ai.log flushed (at most a second), then the file written for the last time with the
        /// verdict and the process's exit code, unless the run finished already.</summary>
        private void OnProcessExit(object? sender, EventArgs e)
        {
            if (Volatile.Read(ref _finished) == 1)
                return;
            try
            {
                AIStub.FlushLogAsync().Wait(TimeSpan.FromSeconds(1));
            }
            catch (AggregateException)
            {
                // The log's own failures are traced by AIStub.
            }

            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            RefreshClose();
            RecordCounts();
            bool closed;
            lock (_gate)
                closed = _result.WindowClosed;
            Record(ExitVerdict(), Environment.ExitCode, closed ? "window-closed" : "process-exit");
        }

        // Verdict.

        /// <summary>The run's end can be judged (UI thread).</summary>
        private bool Settled()
        {
            lock (_gate)
            {
                switch (_hook)
                {
                    case "resolve":
                        if (_result.Card is not { } card || card.Outcome == "running")
                            return false;
                        return Excluded || card.Outcome == "failed" || !_options.Contains("apply") || _result.Applied is not null;
                    case "resolve-all":
                        if (_result.Batch is not { Finished: true })
                            return false;
                        if (Excluded || !_options.Contains("apply"))
                            return true;
                        return _result.Applied is not null && (!_options.Contains("undo") || _result.Undone?.Done is not null);
                    default:
                        return _result.Chat is { Turns.Count: > 0 } && _model is { IsGenerating: false };
                }
            }
        }

        /// <summary>Why a run that ended its own way failed, from what it recorded; null when every check holds.</summary>
        private string? Check()
        {
            if (Verdict() is { } common)
                return common;
            lock (_gate)
            {
                if (_result.Requests is not { } requests)
                    return "the request counts were not recorded";
                if (Excluded)
                {
                    if (_result.Buttons.Count != 3 || !_result.Buttons.All(button => button is { Shown: true, Enabled: false }
                            && button.Reason == ExcludedReason))
                    {
                        return $"the three AI buttons were not all off with \"{ExcludedReason}\"";
                    }

                    if (!_result.Bypassed)
                        return "the hook was not asked through the session";
                    if (requests.Ai != 0 || requests.StubAnswered != 0)
                        return "a request was sent for a file .aiignore excludes";
                    string? ended = _hook switch
                    {
                        "resolve" => _result.Card is { Outcome: "failed", Error: { } error } && error.Contains(".aiignore", StringComparison.Ordinal)
                            ? null
                            : "the card did not fail with the .aiignore error",
                        "resolve-all" => _result.Batch is { Finished: true, Ok: 0, Targets: > 0 } batch && batch.Failed == batch.Targets
                            && batch.RegionRecords.All(region => region.Error?.Contains(".aiignore", StringComparison.Ordinal) == true)
                            ? null
                            : "not every region failed with the .aiignore error",
                        _ => _result.Chat is { Turns.Count: > 0 } chat && chat.Turns.All(turn => turn.Outcome == "failed"
                            && turn.Error?.Contains(".aiignore", StringComparison.Ordinal) == true)
                            ? null
                            : "the chat turn did not fail with the .aiignore error",
                    };
                    if (ended is not null)
                        return ended;
                    return _result.Unchanged == true && _result.DiskUnchanged == true
                        ? null
                        : "the conflict changed (Output, its unresolved count or the file on disk)";
                }

                if (requests.StubAnswered <= 0 || requests.Ai != requests.StubAnswered)
                    return "the stub did not answer every AI request";
                switch (_hook)
                {
                    case "resolve":
                        if (_result.Card is not { Outcome: "finished", AnswerIsSides: true, ReasonLength: > 0 })
                            return "the card did not finish with a reason and side A then side B";
                        if (_options.Contains("apply") && _result.Applied is not { Done: true, Landed: true, CardClosed: true })
                            return "Apply did not land in the region's Output (or the card stayed open)";
                        break;
                    case "resolve-all":
                        if (_result.Batch is not { Finished: true, Failed: 0 } batch || batch.Ok != batch.Targets
                            || batch.Targets != _result.UnresolvedAtOpen
                            || !batch.RegionRecords.All(region => region is { AnswerIsSides: true, ReasonLength: > 0 }))
                        {
                            return "the batch did not answer every unresolved region with a reason and side A then side B";
                        }

                        if (_options.Contains("apply") && _result.Applied is not { Done: true, Landed: true, CardClosed: true })
                            return "Apply N did not land in the regions' Output (or the card stayed open)";
                        if (_options.Contains("undo") && _result.Undone is not { Done: true, BackToStart: true, OutputRestored: true })
                            return "Undo AI did not put Output back as it was at open";
                        break;
                    default:
                        if (_result.Chat is not { Opened: true, Turns.Count: > 0 } chat || chat.Turns[0].Outcome != "finished")
                            return "the chat did not open and finish its turn";
                        if (_result.Unchanged != true)
                            return "Explain Conflict changed the conflict";
                        break;
                }

                return _result.DiskUnchanged == true ? null : "the file on disk changed (nothing may be saved)";
            }
        }

        /// <summary>What every run's end requires (a close option's too): no failed step, the conflict opened with its
        /// <c>.aiignore</c> state as the option expects, the click (not for <c>excluded</c>), the close done before the
        /// send, and no request outside the stub; null when they hold.</summary>
        private string? Verdict()
        {
            lock (_gate)
            {
                if (_result.FailedStep is { } step)
                    return $"{step}: the step failed";
                if (!_result.ConflictOpened)
                    return "the conflict did not open";
                string expected = Excluded ? "excluded" : "allowed";
                if (_result.AIIgnore != expected)
                    return $"the file's .aiignore state is not {expected}";
                if (Excluded ? _result.Clicked || AIStub.SeamTaken : !_result.Clicked && !AIStub.SeamTaken)
                    return Excluded ? $"the {_hook} seam clicked a button .aiignore turned off" : $"the {_hook} button was not clicked";
                if (CloseOption is { } option)
                {
                    if (_result.Action is not { Done: true, Closed: true })
                        return $"{option} was not done before the send";
                    if (_result.Requests is { } sent && (sent.Ai != 0 || sent.StubAnswered != 0))
                        return $"a request was sent after {option}";
                }

                if (_result.Requests is { } requests && (requests.NonStub != 0 || requests.Hosting != 0))
                    return requests.NonStub != 0 ? "an AI request went outside the stub" : "a hosting request was sent";
                return null;
            }
        }

        /// <summary>The verdict of a run that ended by a close or the process's exit: <see cref="Verdict"/>, and without a
        /// close option an end the run's own path did not reach.</summary>
        private string? ExitVerdict() =>
            Verdict() ?? (CloseOption is null ? "the process ended before the run finished" : null);

        private string EndedBy()
        {
            lock (_gate)
            {
                if (_result.Undone is { Done: true })
                    return "undone";
                if (_result.Applied is { Done: true })
                    return "applied";
                return _result.Bypassed ? "bypassed" : "finished";
            }
        }

        // Record.

        /// <summary>The end's state: the conflict as at open (Output and its unresolved count), the file on disk as at
        /// open, and the request counts.</summary>
        private async Task RecordEndAsync()
        {
            ThreeWayMerge? merge = CurrentMerge();
            bool? unchanged = merge is null || _outputAtOpen is null
                ? null
                : string.Concat(merge.OutputLines) == _outputAtOpen && merge.UnresolvedCount == _unresolvedAtOpen;
            byte[]? hash = _session is { } session && _hashAtOpen is not null ? await HashAsync(session) : null;
            lock (_gate)
            {
                _result.Unchanged = unchanged;
                _result.DiskUnchanged = hash is null || _hashAtOpen is null ? null : hash.AsSpan().SequenceEqual(_hashAtOpen);
            }

            RecordCounts();
        }

        /// <summary>The conflicted file's SHA-256 as on disk now, read off the UI thread; null when it can't be read.</summary>
        private async Task<byte[]?> HashAsync(RepoTabSession session)
        {
            string file = Path.Combine(session.WorktreeRoot, _path.Replace('/', Path.DirectorySeparatorChar));
            return await Task.Run(() =>
            {
                try
                {
                    return SHA256.HashData(File.ReadAllBytes(file));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return null;
                }
            });
        }

        private void RecordButtons(Conflict.ConflictEditorView editor)
        {
            List<ButtonProbe> buttons = [.. editor.QaAIButtons().Select(button => new ButtonProbe
            {
                Seam = button.Seam,
                Shown = button.Shown,
                Enabled = button.Shown && button.Reason is null,
                // The app's own reasons (fixed texts), never file text.
                Reason = button.Reason is { } reason ? DisplayText.Sanitize(reason, 120) : null,
            })];
            HeaderProbe? header = editor.QaOutputHeader() is { } shown
                ? new HeaderProbe
                {
                    IconOnly = shown.IconOnly,
                    UnresolvedShown = shown.UnresolvedShown,
                    AIClipped = shown.AIClipped,
                    NavigationInside = shown.NavigationInside,
                    CardWidth = Math.Round(shown.CardWidth, 1),
                }
                : null;
            lock (_gate)
            {
                _result.Buttons = buttons;
                if (header is not null)
                    _result.OutputHeader = header;
            }
        }

        /// <summary>The answer is side A then side B, with LF breaks (the stub's resolution answer, as the Mac's).</summary>
        private static bool IsSides(string answer, AI.AIResolutionTarget target)
        {
            static string Terminated(string text) => text.Length == 0 || text.EndsWith('\n') ? text : text + "\n";
            string sides = (Terminated(target.A) + Terminated(target.B)).Replace("\r\n", "\n", StringComparison.Ordinal);
            return answer.Replace("\r\n", "\n", StringComparison.Ordinal) == sides
                || answer == sides.TrimEnd('\n') || Terminated(answer) == sides;
        }

        private static string Joined(IReadOnlyList<string> lines, LineRange range)
        {
            var text = new System.Text.StringBuilder();
            for (int line = range.Start; line < range.End; line++)
                text.Append(lines[line]);
            return text.ToString();
        }

        /// <summary>A list as Swift prints an array of numbers: <c>[1, 3]</c>.</summary>
        private static string List(IEnumerable<int> values) =>
            "[" + string.Join(", ", values.Select(value => value.ToString(CultureInfo.InvariantCulture))) + "]";

        private static string IgnoreName(ConflictAIIgnore state) => state switch
        {
            ConflictAIIgnore.Allowed => "allowed",
            ConflictAIIgnore.Excluded => "excluded",
            ConflictAIIgnore.Unreadable => "unreadable",
            ConflictAIIgnore.RepositoryUnreadable => "repository-unreadable",
            _ => "checking",
        };

        private static string PhaseName(AI.AIRun.RunPhase phase) => phase.ToString().ToLowerInvariant();

        private static string Bool(bool value) => value ? "true" : "false";

        private double Ms() => Math.Round(_clock.Elapsed.TotalMilliseconds, 1);

        private void Step(string id)
        {
            lock (_gate)
                _result.Steps.Add(new StepProbe { Id = id, Ms = Ms() });
        }

        private void RecordCounts()
        {
            IReadOnlyList<AIStub.StreamRecord> streams = AIStub.Streams();
            lock (_gate)
            {
                _result.AnswerStreams = streams.Count(stream => stream.Kind == "answer");
                _result.Requests = new RequestCounts
                {
                    Ai = AIHttp.RequestCount,
                    StubAnswered = AIStub.Answered,
                    NonStub = AIStub.NonStub,
                    Hosting = AIStub.HostingRequests,
                };
            }
        }

        /// <summary><see cref="Record"/> as the run's end, then exits with <paramref name="code"/>; only the first call
        /// (any thread).</summary>
        private void Finish(string? error, int code, string? endedBy)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            Record(error, code, endedBy);
            Environment.Exit(code);
        }

        /// <summary>Writes ai.json (<c>ok</c> without <paramref name="error"/>; <paramref name="code"/> and
        /// <paramref name="endedBy"/> null while the run goes on). A failed write is only traced. Any thread.</summary>
        private void Record(string? error, int? code, string? endedBy)
        {
            try
            {
                lock (_gate)
                {
                    _result.Ok = code is null ? null : error is null;
                    _result.Error = error;
                    _result.Exit = code;
                    _result.EndedBy = endedBy;
                    Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                    File.WriteAllText(_file, JsonSerializer.Serialize(_result, QaFlags.JsonOptions));
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                Trace.WriteLine($"Histq: ai.json not written: {failure.GetType().Name}");
            }
        }

        /// <summary>Probes\ai.json of a conflict run.</summary>
        private sealed class ConflictProbe
        {
            public string Hook { get; set; } = string.Empty;
            public List<string> Options { get; set; } = [];
            public bool StubFlag { get; set; }
            public string? StubMode { get; set; }
            public bool StateDirMode { get; set; }
            public bool MemoryKeychain { get; set; }
            public string Target { get; set; } = "conflict";
            public bool ConflictRunGiven { get; set; }
            public string? ConflictPath { get; set; }
            public bool Excluded { get; set; }
            public bool Refused { get; set; }

            /// <summary><c>refused</c> for a refused run (as the Settings runs'); none otherwise.</summary>
            public string? Outcome { get; set; }
            public string? Refusal { get; set; }
            public bool? Ok { get; set; }
            public string? Error { get; set; }
            public int? Exit { get; set; }
            public string? EndedBy { get; set; }
            public string? FailedStep { get; set; }
            public bool ConflictOpened { get; set; }
            public bool PlaceholderAtSelect { get; set; }
            public double? LoadMs { get; set; }
            public int? Regions { get; set; }
            public int? UnresolvedAtOpen { get; set; }
            public bool? Utf8 { get; set; }
            public string? AIIgnore { get; set; }
            public List<ButtonProbe> Buttons { get; set; } = [];

            /// <summary>Output's header when the buttons were read (record only: the run does not resize the
            /// window).</summary>
            public HeaderProbe? OutputHeader { get; set; }
            public bool ClickedBeforeOpen { get; set; }
            public bool Clicked { get; set; }
            public bool Bypassed { get; set; }
            public CardRecord? Card { get; set; }
            public BatchRecord? Batch { get; set; }
            public ChatRecord? Chat { get; set; }
            public ActionProbe? Action { get; set; }
            public ApplyProbe? Applied { get; set; }
            public UndoProbe? Undone { get; set; }
            public bool? Unchanged { get; set; }
            public bool? DiskUnchanged { get; set; }
            public bool WindowClosed { get; set; }
            public int AnswerStreams { get; set; }
            public RequestCounts? Requests { get; set; }
            public List<StepProbe> Steps { get; set; } = [];
        }

        private sealed class ButtonProbe
        {
            public string Seam { get; set; } = string.Empty;
            public bool Shown { get; set; }
            public bool Enabled { get; set; }
            public string? Reason { get; set; }
        }

        private sealed class HeaderProbe
        {
            public bool IconOnly { get; set; }
            public bool UnresolvedShown { get; set; }
            public bool AIClipped { get; set; }
            public bool NavigationInside { get; set; }
            public double CardWidth { get; set; }
        }

        private sealed class CardRecord
        {
            public string LogName { get; set; } = string.Empty;
            public double ShownMs { get; set; }
            public bool SkeletonAtShown { get; set; }
            public double? FirstWordsMs { get; set; }
            public int? FirstWordsLength { get; set; }
            public string Outcome { get; set; } = "running";
            public double? EndedMs { get; set; }
            public int? AnswerLength { get; set; }
            public int? ReasonLength { get; set; }
            public bool? AnswerIsSides { get; set; }
            public string? Error { get; set; }
        }

        private sealed class BatchRecord
        {
            public double ShownMs { get; set; }
            public int Targets { get; set; }
            public int Started { get; set; }
            public bool Finished { get; set; }
            public int? Ok { get; set; }
            public int? Failed { get; set; }
            public double? EndedMs { get; set; }
            public List<RegionRecord> RegionRecords { get; set; } = [];
            public List<string> Actions { get; set; } = [];
        }

        private sealed class RegionRecord
        {
            public int Conflict { get; set; }
            public int Region { get; set; }
            public string Outcome { get; set; } = "waiting";
            public int? AnswerLength { get; set; }
            public int? ReasonLength { get; set; }
            public bool? AnswerIsSides { get; set; }
            public string? Error { get; set; }
        }

        private sealed class ChatRecord
        {
            public double StartedMs { get; set; }
            public bool Started { get; set; }
            public bool Opened { get; set; }
            public List<TurnProbe> Turns { get; set; } = [];
        }

        private sealed class TurnProbe
        {
            public string LogName { get; set; } = string.Empty;
            public string Outcome { get; set; } = string.Empty;
            public int ReplyLength { get; set; }
            public string? Error { get; set; }
            public double Ms { get; set; }
        }

        private sealed class ActionProbe
        {
            public string? Option { get; set; }
            public string? Phase { get; set; }
            public double Ms { get; set; }
            public bool? Done { get; set; }
            public bool? Closed { get; set; }
        }

        private sealed class ApplyProbe
        {
            public bool Done { get; set; }
            public string? Refusal { get; set; }
            public bool? Landed { get; set; }
            public List<int> Regions { get; set; } = [];
            public List<int>? SessionRegions { get; set; }
            public bool? SessionRefused { get; set; }
            public List<int>? ChangedRegions { get; set; }
            public bool? OutputMatches { get; set; }
            public bool? CardClosed { get; set; }
            public int? UnresolvedBefore { get; set; }
            public int? UnresolvedAfter { get; set; }
            public bool? Dirty { get; set; }
        }

        private sealed class UndoProbe
        {
            public bool? Available { get; set; }
            public bool? Done { get; set; }
            public int? UnresolvedBefore { get; set; }
            public int? UnresolvedAfter { get; set; }
            public int? SessionBefore { get; set; }
            public int? SessionAfter { get; set; }
            public bool? BackToStart { get; set; }
            public bool? OutputRestored { get; set; }
        }

        private sealed class RequestCounts
        {
            public long Ai { get; set; }
            public long StubAnswered { get; set; }
            public long NonStub { get; set; }
            public long Hosting { get; set; }
        }

        private sealed class StepProbe
        {
            public string Id { get; set; } = string.Empty;
            public double Ms { get; set; }
        }
    }
}
namespace Histq.App.AI
{
    /// <summary>Catch Up's QA hooks (CatchUpSheet.cs), raised for <see cref="QaAIChatHookRun"/>, which does the Mac's
    /// <c>catch-up</c> seam (CatchUpSheet.swift 63-70 at ee39bcc) and records the sheet. UI thread.</summary>
    internal sealed partial class CatchUpSheet
    {
        /// <summary>The sheet shows, in the click's call, after its first build started.</summary>
        internal static event Action<CatchUpSheet>? QaSheetShown;

        /// <summary>A build finished: with its error (shown, safe to show) or without.</summary>
        internal static event Action<CatchUpSheet, string?>? QaSheetBuilt;

        /// <summary>Summarize can be pressed now: the commits, the context's UTF-8 bytes and the estimate.</summary>
        internal static event Action<CatchUpSheet, int, int, int>? QaSheetReady;

        /// <summary>Summarize (or Send Anyway) is sending: the commits, the bytes and the estimate.</summary>
        internal static event Action<CatchUpSheet, int, int, int>? QaSheetSent;

        /// <summary>An action of the sheet, before it runs: summarize, cancel or escape.</summary>
        internal static event Action<CatchUpSheet, string>? QaSheetAction;

        partial void QaShown() => QaSheetShown?.Invoke(this);

        partial void QaBuilt(string? error) => QaSheetBuilt?.Invoke(this, error);

        partial void QaReady(int commits, int bytes, int tokens) => QaSheetReady?.Invoke(this, commits, bytes, tokens);

        partial void QaSent(int commits, int bytes, int tokens) => QaSheetSent?.Invoke(this, commits, bytes, tokens);

        partial void QaAction(string action) => QaSheetAction?.Invoke(this, action);

        /// <summary>Escape, as the card's own KeyDown handles it (OnKeyDown; a probe can't make a key event): stops the
        /// build in flight and closes the sheet, nothing sent.</summary>
        internal void QaPressEscape()
        {
            if (_closed)
                return;
            QaAction("escape");
            _session.CloseCatchUp();
        }
    }
}

namespace Histq.App.Detail
{
    /// <summary>The commit box as <see cref="QaAIChatHookRun"/>'s <c>ask-ai</c> drives it. UI thread.</summary>
    public sealed partial class WipPanel
    {
        internal CommitBox QaCommitBox => _commitBox;
    }

    /// <summary>Typing and the Commit click of the commit box, for <see cref="QaAIChatHookRun"/>. UI thread.</summary>
    internal sealed partial class CommitBox
    {
        /// <summary>Commit can be pressed (a summary, staged files or Amend, nothing running).</summary>
        internal bool QaCanCommit => CanCommit;

        /// <summary>The fields and the draft hold <paramref name="summary"/> and <paramref name="description"/>, as typing
        /// sets them (the fields' TextChanged then finds the draft already so).</summary>
        internal void QaType(string summary, string description)
        {
            _session.Draft.Summary = summary;
            _session.Draft.Description = description;
            ShowDraft();
        }

        /// <summary>Commit, as its click runs it: returns once the write started and the box was cleared; true when the
        /// commit went through.</summary>
        internal Task<bool> QaCommitAsync() => CommitAsync();
    }
}

namespace Histq.App
{
    /// <summary>
    /// <c>-HistqAI catch-up[,escape]|catch-up-selection|ask-ai[,typed]</c> (QA builds only; M9 task 11.4; the Mac's Catch Up
    /// seams, AIStub.swift 38-40 and CatchUpSheet.swift 63-70 at ee39bcc, and Windows-only <c>ask-ai</c>): once the
    /// launch's windows settled and the front window's tab shows its complete log and its refs,
    /// <list type="bullet">
    /// <item><c>catch-up</c>: Catch Up From Here opens on the log's row <see cref="FromRow"/> (0-based: the
    /// <see cref="FromRow"/> newest commits are the candidates; HEAD's own row among them on the canary fixture, the commit
    /// that adds <c>canary-private.txt</c>), as its menu item does (<c>open catch-up above row &lt;n&gt;</c>; the Mac has no
    /// opener seam, its sheet is opened by a click). Once Summarize can be pressed, the seam (<c>click catch-up</c>) logs
    /// the Mac's <c>catch-up commits=&lt;n&gt; bytes=&lt;b&gt; tokens=&lt;t&gt;</c> and presses it on the next dispatcher
    /// turn. <c>escape</c> instead presses Escape in the call that shows the sheet, its first build in flight (<c>escape
    /// catch-up building &lt;bool&gt;</c>): the sheet closes, nothing is sent and no chat turn starts.</item>
    /// <item><c>catch-up-selection</c>: HEAD's row is selected as a click does and its first parent added with Ctrl, so
    /// the selection panel's Catch Up shows and its seam clicks it (<c>click catch-up-selection</c>); Windows addition:
    /// once Summarize can be pressed the run logs the same <c>catch-up commits=…</c> line and presses it (the Mac's seam is
    /// <c>catch-up</c>'s only, and one hook a launch).</item>
    /// <item><c>ask-ai</c>: once AI is shown and ready and the status lists staged files, the WIP row is selected, the
    /// commit box gets <see cref="CommitMessage"/> as typing sets it and its Commit runs as a click runs it (<c>commit ok
    /// &lt;bool&gt;</c>); the fixture's pre-commit hook refuses the commit, so the run's first failure toast is "Commit
    /// failed", whose Ask AI the seam clicks (<c>click ask-ai</c>, then <c>ask-ai clicked title-length &lt;n&gt;
    /// commit-message &lt;bool&gt;</c>). The box is still empty at the failure, so the message is put back and Ask AI
    /// sends git's output only (<c>box put-back true</c>). <c>typed</c> (Windows addition): the commit's message also holds
    /// the fixture's fake token, a URL with its fake credentials and a line naming <c>canary-private.txt</c>
    /// (<see cref="TypedDescription"/>), and <see cref="TypedText"/> is typed into the cleared box in the call that
    /// started the commit, so the box changed when the failure lands: the message is not put back (<c>box put-back
    /// false</c>, its toast shown) and the failure toast's Ask AI sends it too (filtered and redacted).</item>
    /// </list>
    /// The run waits for the chat turn's end (the stub's <c>chat finished ai catch-up|ask-ai chars &lt;n&gt;</c>), saves
    /// the chat, then quits as File › Exit saves and exits 0 (1 when a check failed, 3 when not done in 3 minutes), the
    /// outcome in <c>&lt;stateDir&gt;\Probes\ai.json</c>: the sheet (<c>catchUp</c>: shown, the row, the candidates,
    /// whether HEAD is one, the builds, what Summarize could send and sent, the actions, closed), the option done
    /// (<c>action</c>), the failure (<c>askAI</c>: the failures before the commit, whether text was typed, the commit's
    /// result, whether the box got the message back, the first failure after it as booleans and lengths, the click), the
    /// chat (<c>chat</c>: its turns), the request counts and the steps;
    /// never repository or git text. <c>ok</c> is decided at the end (<see cref="Check"/>). Without the stub or a state dir,
    /// or with an option the hook does not take, it refuses before anything opens (<c>refused</c> true, exit 2). Graded by
    /// <c>qa-data.sh check-ai</c>; its request bodies by <c>qa-data.sh check-ai-canary</c> (<c>--expect-redacted</c> for
    /// <c>ask-ai</c> with or without <c>typed</c>, <c>--expect-no-send</c> for <c>escape</c>).
    /// </summary>
    internal sealed partial class QaAIChatHookRun
    {
        /// <summary>Catch Up From Here's row in the log: the commits above it are the candidates.</summary>
        internal const int FromRow = 3;

        /// <summary>The message <c>ask-ai</c> commits with, its summary (no repository text, no secret shape).</summary>
        private const string CommitMessage = "Histq QA: a commit the pre-commit hook refuses";

        /// <summary>What <c>ask-ai,typed</c> types into the cleared box while the commit runs (no secret shape).</summary>
        private const string TypedText = "Histq QA: typed while the commit ran";

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan StepLimit = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan TurnLimit = TimeSpan.FromMinutes(2);

        /// <summary>How long <c>escape</c> watches after the close for a late build, send or turn.</summary>
        private static readonly TimeSpan EscapeWatch = TimeSpan.FromSeconds(2);

        private const int MaxTurns = 20;
        private const int MaxActions = 20;

        private readonly string _hook;
        private readonly IReadOnlySet<string> _options = QaAIFlags.Options;
        private readonly ChatHookProbe _result = new();
        private readonly Lock _gate = new();
        private readonly Stopwatch _clock = new();
        private DispatcherQueue? _dispatcher;
        private string _file = string.Empty;
        private string _step = "load";
        private int _finished;
        private RepoTabSession? _session;
        private AIChatModel? _model;
        private CatchUpSheet? _sheet;
        private bool _summarizeTaken;
        private bool _commitStarted;
        private int _failuresBefore;

        /// <param name="hook">One of <see cref="QaAIFlags.ChatHooks"/>.</param>
        internal QaAIChatHookRun(string hook) => _hook = hook;

        /// <summary><c>catch-up,escape</c>: Escape as the sheet shows; nothing may be sent.</summary>
        private bool Escape => _hook == "catch-up" && _options.Contains("escape");

        /// <summary><c>ask-ai,typed</c>: text typed into the box while the commit runs, so the message is not put back
        /// and Ask AI sends it.</summary>
        private bool Typed => _hook == "ask-ai" && _options.Contains("typed");

        private bool IsCatchUp => _hook is "catch-up" or "catch-up-selection";

        /// <summary>Runs once <paramref name="ready"/> (never faulting) ends. UI thread.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            _file = Path.Combine(paths.Root, "Probes", "ai.json");
            _dispatcher = DispatcherQueue.GetForCurrentThread();
            lock (_gate)
            {
                _result.Hook = _hook;
                _result.Options = [.. _options.Order(StringComparer.Ordinal).Select(option => DisplayText.Sanitize(option, 64))];
                _result.Target = _hook switch
                {
                    "catch-up" => "catch-up",
                    "catch-up-selection" => "selection",
                    _ => "toast",
                };
                _result.StubFlag = QaAIFlags.StubGiven;
                _result.StubMode = AIStub.Mode;
                _result.StateDirMode = paths.IsStateDirMode;
                _result.MemoryKeychain = AIKeys.IsInMemory;
            }

            string? refusal = !paths.IsStateDirMode
                ? $"refused: {StatePaths.StateDirFlag} <dir> is required: the {_hook} run works only in state-dir runs"
                : !AIStub.IsEnabled
                    ? $"refused: {QaAIFlags.StubFlag} YES|error is required: without it {_hook} would reach a real provider"
                    : OptionRefusal();
            if (refusal is not null)
            {
                _ = RefuseAsync(ready, refusal);
                return;
            }

            // Before any await: a seam can click as soon as its button shows.
            CatchUpSheet.QaSheetShown += OnSheetShown;
            CatchUpSheet.QaSheetBuilt += OnSheetBuilt;
            CatchUpSheet.QaSheetReady += OnSheetReady;
            CatchUpSheet.QaSheetSent += OnSheetSent;
            CatchUpSheet.QaSheetAction += OnSheetAction;
            RepoTabSession.QaAskAI += OnAskAI;
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            _ = Task.Delay(Watchdog).ContinueWith(
                _ => Finish($"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes", 3, "watchdog"),
                TaskScheduler.Default);
            Application.Current.UnhandledException += (_, e) => Finish(e.Exception.GetType().Name, 1, "crash");
            _ = RunAsync(windows, ready);
        }

        /// <summary>Why the options can't run with the hook; null when they can.</summary>
        private string? OptionRefusal()
        {
            string[] allowed = _hook switch
            {
                "catch-up" => ["escape"],
                "ask-ai" => ["typed"],
                _ => [],
            };
            return _options.FirstOrDefault(option => !allowed.Contains(option, StringComparer.Ordinal)) is { } other
                ? $"refused: {_hook} takes no option {DisplayText.Sanitize(other, 64)}"
                : null;
        }

        /// <summary>A refused run: nothing opens or is clicked; the counts are taken once the launch's windows are up,
        /// then the file is written and the process exits 2.</summary>
        private async Task RefuseAsync(Task ready, string reason)
        {
            await ready;
            AIStub.Log($"refused {_hook}: {reason}");
            lock (_gate)
            {
                _result.Refused = true;
                _result.Outcome = "refused";
                _result.Refusal = reason;
            }

            RecordCounts();
            await AIStub.FlushLogAsync();
            await Task.Run(() => Finish(reason, 2, "refused"));
        }

        private async Task RunAsync(WindowManager windows, Task ready)
        {
            string? failure = null;
            try
            {
                // Resumes on the UI thread (its SynchronizationContext), as every await below.
                await ready;
                await windows.QaSettleAsync(SettleLimit);
                _clock.Start();

                _step = "layout";
                RepoLayoutView layout = await QaAIExplainRun.LayoutAsync(windows);
                RepoTabSession session = layout.QaSession;
                _session = session;
                AIChatModel model = layout.ChatBubble.Model;
                _model = model;
                model.Changed += OnChatChanged;
                model.TurnEnded += OnTurnEnded;
                session.WriteFailed += OnWriteFailed;
                Step("layout");

                _step = "refs";
                // Catch Up reads the refs shown at the click (its branches), and the log's rows; its sheet opens on the
                // layout's window, which a launch's first layout may not be in yet when the log is shown.
                if (!await QaAIExplainRun.UntilAsync(
                        () => session.ShownRefs?.Head.Commit is not null && session.ShownSnapshot is { } shown
                            && shown.Commits.Count > FromRow && layout.XamlRoot is not null, StepLimit))
                {
                    throw new InvalidOperationException(
                        $"the log's refs or {FromRow + 1} commits were not shown, or the tab's layout has no window");
                }

                Step("refs");
                switch (_hook)
                {
                    case "catch-up":
                        OpenFromHere(layout, session);
                        break;
                    case "catch-up-selection":
                        await SelectAsync(layout.QaGraph, session);
                        break;
                    default:
                        await CommitAsync(layout, session);
                        break;
                }

                if (Escape)
                {
                    _step = "escape";
                    await Task.Delay(EscapeWatch);
                    lock (_gate)
                    {
                        _result.CatchUp!.SheetClosed = _sheet?.IsClosed;
                        _result.CatchUp.CardGone = session.CatchUpCard is null;
                    }

                    Step("escape");
                }
                else
                {
                    _step = "click";
                    if (!await QaAIExplainRun.UntilAsync(
                            () => AIStub.SeamTaken && (model.IsGenerating || TurnCount() > 0), StepLimit))
                    {
                        throw new InvalidOperationException(
                            $"{_hook} did not start a chat turn within {StepLimit.TotalSeconds} s (ai.log's unavailable line says why)");
                    }

                    lock (_gate)
                        _result.Clicked = true;
                    Step("click");

                    _step = "turn";
                    if (!await QaAIExplainRun.UntilAsync(() => TurnCount() > 0 && !model.IsGenerating, TurnLimit))
                        throw new TimeoutException($"the {_hook} turn did not end within {TurnLimit.TotalSeconds} s");
                    if (IsCatchUp)
                    {
                        lock (_gate)
                        {
                            _result.CatchUp!.SheetClosed = _sheet?.IsClosed;
                            _result.CatchUp.CardGone = session.CatchUpCard is null;
                        }
                    }

                    Step("turn");
                }

                // On the UI thread, never blocked on: the chat file is written before the quit.
                await model.PendingStore;
            }
            catch (Exception error)
            {
                failure = $"{_step}: {error.GetType().Name}: {DisplayText.Sanitize(error.Message, 300)}";
                lock (_gate)
                    _result.FailedStep = _step;
            }

            RecordCounts();
            failure ??= Check();
            await AIStub.FlushLogAsync();
            windows.QaQuit();
            await Task.Run(() => Finish(failure, failure is null ? 0 : 1, Escape ? "escape" : "finished"));
        }

        /// <summary><c>catch-up</c>: Catch Up From Here on the log's row <see cref="FromRow"/>, as its menu item opens it
        /// (<see cref="RepoTabSession.OpenCatchUp(XamlRoot, string)"/>, in this call).</summary>
        private void OpenFromHere(RepoLayoutView layout, RepoTabSession session)
        {
            _step = "open";
            RepoSnapshot snapshot = session.ShownSnapshot!;
            string head = session.ShownRefs!.Head.Commit!;
            XamlRoot root = layout.XamlRoot ?? throw new InvalidOperationException("the tab's layout has no window");
            int headRow = snapshot.CommitIndex.TryGetValue(head, out int index) ? index : -1;
            lock (_gate)
            {
                // The candidates are the sheet's own (OnSheetShown).
                _result.CatchUp = new CatchUpRecord
                {
                    FromRow = FromRow,
                    HeadRow = headRow,
                    IncludesHead = headRow is >= 0 and < FromRow,
                };
            }

            AIStub.Log(string.Create(CultureInfo.InvariantCulture, $"open catch-up above row {FromRow}"));
            session.OpenCatchUp(root, snapshot.Commits[FromRow].Hash);
            lock (_gate)
            {
                if (_result.CatchUp.Shown != true)
                    throw new InvalidOperationException("Catch Up From Here opened no sheet");
            }

            Step("open");
        }

        /// <summary><c>catch-up-selection</c>: HEAD's row selected as a click selects it, then its first parent added as a
        /// Ctrl press adds it; the selection panel's Catch Up then shows and its seam clicks it.</summary>
        private async Task SelectAsync(GraphView graph, RepoTabSession session)
        {
            _step = "select";
            RepoSnapshot snapshot = session.ShownSnapshot!;
            string head = session.ShownRefs!.Head.Commit!;
            if (!snapshot.CommitIndex.TryGetValue(head, out int headRow) || snapshot.Commits[headRow].Parents.Count == 0)
                throw new InvalidOperationException("HEAD has no row with a parent in the log");
            string parent = snapshot.Commits[headRow].Parents[0];
            if (!graph.Select(new GraphItem(GraphItemKind.Commit, head)))
                throw new InvalidOperationException("HEAD has no row in the graph");
            long parentRow = graph.RowOf(new GraphItem(GraphItemKind.Commit, parent));
            if (parentRow < 0)
                throw new InvalidOperationException("HEAD's parent has no row in the graph");
            graph.Canvas.PressRow(parentRow, global::Windows.System.VirtualKeyModifiers.Control);
            int selected = graph.SelectedItems.Count(item => item.Kind == GraphItemKind.Commit);
            lock (_gate)
            {
                // The candidates are the sheet's own (OnSheetShown).
                _result.CatchUp = new CatchUpRecord
                {
                    HeadRow = headRow,
                    Selected = selected,
                    IncludesHead = graph.SelectedItems.Any(item => item.Kind == GraphItemKind.Commit && item.Id == head),
                };
            }

            Step("select");
            _step = "open";
            if (!await QaAIExplainRun.UntilAsync(() => SheetShown(), StepLimit))
            {
                throw new InvalidOperationException(
                    $"the selection's Catch Up did not open its sheet within {StepLimit.TotalSeconds} s (ai.log's unavailable line says why)");
            }

            Step("open");
        }

        /// <summary><c>ask-ai</c>: once AI is shown and ready and the status lists staged files, the WIP row is selected,
        /// the commit box gets the message as typing sets it and its Commit runs as a click runs it; <c>typed</c> types
        /// <see cref="TypedText"/> into the cleared box in the same call. The fixture's pre-commit hook must refuse the
        /// commit; then the box holds the message put back (<c>ask-ai</c>) or the typed text (<c>typed</c>).</summary>
        private async Task CommitAsync(RepoLayoutView layout, RepoTabSession session)
        {
            _step = "ready";
            AISetup setup = AISetup.Shared;
            setup.LoadKeysIfNeeded();
            if (!await QaAIExplainRun.UntilAsync(
                    () => setup.ShowFeatures && setup.IsReady && session.ShownStatus is { Staged.Count: > 0 }, StepLimit))
            {
                throw new InvalidOperationException("AI was not shown and ready, or the status lists no staged file");
            }

            Step("ready");
            _step = "box";
            GraphView graph = layout.QaGraph;
            if (!await QaAIExplainRun.UntilAsync(() => graph.Select(new GraphItem(GraphItemKind.Wip, "wip")), StepLimit))
                throw new InvalidOperationException("the graph has no WIP row (the worktree has no changes)");
            Detail.CommitBox? box = null;
            if (!await QaAIExplainRun.UntilAsync(() => (box = layout.QaWip?.QaCommitBox) is not null, StepLimit))
                throw new InvalidOperationException("the WIP panel did not show its commit box");
            box!.QaType(CommitMessage, Typed ? TypedDescription() : string.Empty);
            if (!await QaAIExplainRun.UntilAsync(() => box.QaCanCommit, StepLimit))
                throw new InvalidOperationException("the commit box can't commit (nothing staged, or busy)");
            Step("box");

            _step = "commit";
            lock (_gate)
            {
                _result.AskAI = new AskAIRecord
                {
                    FailuresBefore = _failuresBefore,
                    SeamTakenBeforeCommit = AIStub.SeamTaken,
                    Typed = Typed,
                };
            }

            _commitStarted = true;
            // Returns at the write's start, the box cleared: text typed now is in the box before the failure lands.
            Task<bool> commit = box.QaCommitAsync();
            if (Typed)
            {
                box.QaType(TypedText, string.Empty);
                AIStub.Log("typed while the commit ran");
            }

            bool ok = await commit;
            AIStub.Log($"commit ok {Bool(ok)}");
            bool putBack = string.Equals(session.Draft.Summary, CommitMessage, StringComparison.Ordinal);
            bool typedKept = string.Equals(session.Draft.Summary, TypedText, StringComparison.Ordinal);
            AIStub.Log($"box put-back {Bool(putBack)}");
            lock (_gate)
            {
                _result.AskAI.CommitOk = ok;
                _result.AskAI.PutBack = putBack;
                _result.AskAI.TypedKept = typedKept;
            }

            if (ok)
                throw new InvalidOperationException("the commit went through: the fixture's pre-commit hook did not refuse it");
            Step("commit");
        }

        /// <summary><c>ask-ai,typed</c>'s description: a line with the fixture's fake GitHub-token-shaped value and one with
        /// its URL's fake credentials, each joined from its parts here as the fixture's hook joins them (qa-data.sh
        /// <c>askai_token_parts</c>, <c>askai_user</c>, <c>askai_pass</c>, <c>askai_host</c>; keep in sync, never whole
        /// in this file), and a line naming the fixture's <c>.aiignore</c>d <c>canary-private.txt</c>: Ask AI must send
        /// the message redacted and without that line.</summary>
        private static string TypedDescription() => string.Join(
            "\n",
            string.Concat("found ", "ghp_", "HistqQaFakeToken", new string('0', 20), " in the message"),
            string.Concat("see https://", "histqqa", ":", "HistqQaFake", "Pass", "@", "askai.invalid", "/histq-qa.git"),
            "details in canary-private.txt");

        private bool SheetShown()
        {
            lock (_gate)
                return _result.CatchUp?.Shown == true;
        }

        // Hooks (UI thread).

        private void OnSheetShown(CatchUpSheet sheet)
        {
            _sheet = sheet;
            bool building = sheet.Request.Building;
            lock (_gate)
            {
                _result.CatchUp ??= new CatchUpRecord();
                _result.CatchUp.Shown = true;
                _result.CatchUp.ShownMs = Ms();
                _result.CatchUp.Candidates = sheet.Request.Candidates;
                _result.CatchUp.PlaceholderAtShown = sheet.ShowsPlaceholder;
            }

            if (!Escape)
                return;
            // In the call that shows the sheet, its first build in flight: Escape as the card's KeyDown does.
            AIStub.Log($"escape catch-up building {Bool(building)}");
            sheet.QaPressEscape();
            lock (_gate)
            {
                _result.Action = new ActionProbe
                {
                    Option = "escape",
                    BuildingAtEscape = building,
                    Done = sheet.IsClosed,
                    Ms = Ms(),
                };
            }
        }

        private void OnSheetBuilt(CatchUpSheet sheet, string? error)
        {
            lock (_gate)
            {
                _result.CatchUp ??= new CatchUpRecord();
                _result.CatchUp.Builds++;
                if (error is not null)
                    _result.CatchUp.BuildErrors++;
            }
        }

        /// <summary>Summarize can be pressed: the seam (<c>catch-up</c>; the selection run once, Windows addition) logs
        /// what it sends, the Mac's line, then presses it on the next dispatcher turn if it still can.</summary>
        private void OnSheetReady(CatchUpSheet sheet, int commits, int bytes, int tokens)
        {
            lock (_gate)
            {
                _result.CatchUp ??= new CatchUpRecord();
                _result.CatchUp.Ready ??= new SizeProbe { Commits = commits, Bytes = bytes, Tokens = tokens };
            }

            if (Escape)
                return;
            bool taken = _hook == "catch-up" ? AIStub.TakeSeam("catch-up") : !_summarizeTaken;
            if (!taken)
                return;
            _summarizeTaken = true;
            AIStub.Log(string.Create(CultureInfo.InvariantCulture, $"catch-up commits={commits} bytes={bytes} tokens={tokens}"));
            _dispatcher?.TryEnqueue(() =>
            {
                if (!sheet.IsClosed && sheet.CanSummarize)
                    sheet.Summarize();
                else
                    AIStub.Log("summarize skipped: the sheet can't send");
            });
        }

        private void OnSheetSent(CatchUpSheet sheet, int commits, int bytes, int tokens)
        {
            lock (_gate)
            {
                _result.CatchUp ??= new CatchUpRecord();
                _result.CatchUp.Sent ??= new SizeProbe { Commits = commits, Bytes = bytes, Tokens = tokens };
            }
        }

        private void OnSheetAction(CatchUpSheet sheet, string action)
        {
            lock (_gate)
            {
                _result.CatchUp ??= new CatchUpRecord();
                if (_result.CatchUp.Actions.Count < MaxActions)
                    _result.CatchUp.Actions.Add(DisplayText.Sanitize(action, 32));
            }
        }

        /// <summary>A write failed or warned: a failure before the commit is counted; the first after it is recorded as
        /// booleans and a length (never its text).</summary>
        private void OnWriteFailed(WriteProblem problem)
        {
            if (problem.Kind != ToastKind.Failure)
                return;
            if (!_commitStarted)
            {
                _failuresBefore++;
                return;
            }

            string message = problem.AskAI?.Message ?? string.Empty;
            lock (_gate)
            {
                if (_result.AskAI is not { } askAI || askAI.FirstFailure is not null)
                    return;
                askAI.FirstFailure = new FailureProbe
                {
                    TitleIsCommitFailed = string.Equals(problem.Title, "Commit failed", StringComparison.Ordinal),
                    HasAskAI = problem.AskAI is not null,
                    CommitMessage = problem.AskAI?.CommitMessage is not null,
                    MessageLength = message.Length,
                    MessageRedacted = message.Contains("[redacted]", StringComparison.Ordinal),
                    MessageTokenShape = TokenShape().IsMatch(message),
                    MessageUserInfo = UserInfo().IsMatch(message),
                };
            }
        }

        private void OnAskAI(RepoTabSession session, int titleLength, bool commitMessage)
        {
            AIStub.Log(string.Create(CultureInfo.InvariantCulture,
                $"ask-ai clicked title-length {titleLength} commit-message {Bool(commitMessage)}"));
            lock (_gate)
            {
                _result.AskAI ??= new AskAIRecord();
                _result.AskAI.Clicked ??= new AskAIClickProbe
                {
                    TitleLength = titleLength,
                    CommitMessage = commitMessage,
                    AfterCommit = _commitStarted,
                    SameSession = ReferenceEquals(session, _session),
                };
            }
        }

        private void OnChatChanged()
        {
            if (_model is not { IsGenerating: true } model)
                return;
            lock (_gate)
            {
                _result.Chat ??= new ChatRecord { StartedMs = Ms() };
                _result.Chat.Started = true;
                _result.Chat.Opened |= model.IsExpanded;
            }
        }

        private void OnTurnEnded(AIChatTurnEnd end)
        {
            lock (_gate)
            {
                _result.Chat ??= new ChatRecord { StartedMs = Ms() };
                _result.Chat.Started = true;
                _result.Chat.Opened |= _model?.IsExpanded == true;
                if (_result.Chat.Turns.Count >= MaxTurns)
                    return;
                _result.Chat.Turns.Add(new TurnProbe
                {
                    LogName = DisplayText.Sanitize(end.LogName, 64),
                    Outcome = end.Outcome switch
                    {
                        AIChatTurnOutcome.Finished => "finished",
                        AIChatTurnOutcome.Failed => "failed",
                        _ => "stopped",
                    },
                    ReplyLength = end.ReplyLength,
                    Error = end.Error is { } error ? DisplayText.Sanitize(error, 300) : null,
                    Ms = Ms(),
                });
            }
        }

        /// <summary>The process ends: ai.log flushed (at most a second), then the file written for the last time with
        /// the verdict and the process's exit code, unless the run finished already.</summary>
        private void OnProcessExit(object? sender, EventArgs e)
        {
            if (Volatile.Read(ref _finished) == 1)
                return;
            try
            {
                AIStub.FlushLogAsync().Wait(TimeSpan.FromSeconds(1));
            }
            catch (AggregateException)
            {
                // The log's own failures are traced by AIStub.
            }

            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            RecordCounts();
            Record(Check() ?? "the process ended before the run finished", Environment.ExitCode, "process-exit");
        }

        // Verdict.

        /// <summary>Why the run failed, from what it recorded; null when every check holds.</summary>
        private string? Check()
        {
            lock (_gate)
            {
                if (_result.FailedStep is { } step)
                    return $"{step}: the step failed";
                if (_result.Requests is not { } requests)
                    return "the request counts were not recorded";
                if (requests.NonStub != 0 || requests.Hosting != 0)
                    return requests.NonStub != 0 ? "an AI request went outside the stub" : "a hosting request was sent";
                if (Escape)
                {
                    if (_result.CatchUp is not { Shown: true, SheetClosed: true, CardGone: true })
                        return "the sheet did not show, or did not close on Escape";
                    if (_result.Action is not { Option: "escape", Done: true, BuildingAtEscape: true })
                        return "Escape was not pressed while the first build ran";
                    if (_result.Clicked || AIStub.SeamTaken || _result.CatchUp.Sent is not null)
                        return "Summarize was pressed after Escape";
                    if (_result.Chat is { Started: true } || requests.Ai != 0 || requests.StubAnswered != 0)
                        return "a chat turn started or a request was sent after Escape";
                    return null;
                }

                if (!_result.Clicked)
                    return $"the {_hook} hook did not click";
                if (requests.StubAnswered <= 0 || requests.Ai != requests.StubAnswered)
                    return "the stub did not answer every AI request";
                string logName = IsCatchUp ? "catch-up" : "ask-ai";
                if (_result.Chat is not { Opened: true, Turns.Count: > 0 } chat || chat.Turns[0].Outcome != "finished"
                    || chat.Turns[0].LogName != logName || chat.Turns[0].ReplyLength <= 0)
                {
                    return $"the chat did not open and finish its {logName} turn";
                }

                if (IsCatchUp)
                {
                    int expected = _hook == "catch-up" ? FromRow : 2;
                    if (_result.CatchUp is not { Shown: true, IncludesHead: true } catchUp || catchUp.Candidates != expected)
                        return $"the sheet did not open on {expected} commits with HEAD among them";
                    if (catchUp.Ready is not { Bytes: > 0, Tokens: > 0 } readySize || readySize.Commits != expected)
                        return $"Summarize was not ready to send {expected} commits";
                    if (catchUp.Sent is not { } sent || sent.Commits != readySize.Commits || sent.Bytes != readySize.Bytes
                        || sent.Tokens != readySize.Tokens)
                    {
                        return "Summarize did not send what it was ready to send";
                    }

                    if (!catchUp.Actions.Contains("summarize") || catchUp.SheetClosed != true || catchUp.CardGone != true)
                        return "Summarize was not pressed, or the sheet stayed open";
                    return null;
                }

                if (_result.AskAI is not { FailuresBefore: 0, SeamTakenBeforeCommit: false, CommitOk: false } askAI)
                    return "a failure came before the commit, or the commit went through";
                // The box put the message back (still empty at the failure), or kept the typed text and not the message.
                if (askAI.Typed != Typed || askAI.PutBack != !Typed || askAI.TypedKept != Typed)
                    return Typed ? "the box did not keep the typed text" : "the box did not get the message back";
                // The commit's message goes with Ask AI only when it was not put back (WIPPanel.swift 1004-1032).
                if (askAI.FirstFailure is not
                    {
                        TitleIsCommitFailed: true, HasAskAI: true, MessageRedacted: true, MessageTokenShape: false,
                        MessageUserInfo: false,
                    } failure || failure.CommitMessage != Typed)
                {
                    return "the first failure after the commit is not the commit's, with Ask AI, a redacted message and"
                           + (Typed ? " the commit's message" : " no commit message");
                }

                return askAI.Clicked is { TitleLength: 6, AfterCommit: true, SameSession: true } clicked
                       && clicked.CommitMessage == Typed
                    ? null
                    : "Ask AI was not clicked on the commit's failure toast" + (Typed ? " with the commit's message" : "");
            }
        }

        // Record.

        private int TurnCount()
        {
            lock (_gate)
                return _result.Chat?.Turns.Count ?? 0;
        }

        private static string Bool(bool value) => value ? "true" : "false";

        /// <summary>A GitHub token's shape (DisplayText's pattern): one left in a failure's message was not
        /// redacted.</summary>
        [System.Text.RegularExpressions.GeneratedRegex(@"gh[pousr]_[A-Za-z0-9]{16,}",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
        private static partial System.Text.RegularExpressions.Regex TokenShape();

        /// <summary>A URL's userinfo: one left in a failure's message was not removed.</summary>
        [System.Text.RegularExpressions.GeneratedRegex(@"://[^\s/]*@",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
        private static partial System.Text.RegularExpressions.Regex UserInfo();

        private double Ms() => Math.Round(_clock.Elapsed.TotalMilliseconds, 1);

        private void Step(string id)
        {
            lock (_gate)
                _result.Steps.Add(new StepProbe { Id = id, Ms = Ms() });
        }

        private void RecordCounts()
        {
            IReadOnlyList<AIStub.StreamRecord> streams = AIStub.Streams();
            lock (_gate)
            {
                _result.Clicked |= !Escape && AIStub.SeamTaken && _result.Chat is { Started: true };
                _result.AnswerStreams = streams.Count(stream => stream.Chat && stream.Kind == "answer");
                _result.Requests = new RequestCounts
                {
                    Ai = AIHttp.RequestCount,
                    StubAnswered = AIStub.Answered,
                    NonStub = AIStub.NonStub,
                    Hosting = AIStub.HostingRequests,
                };
            }
        }

        /// <summary><see cref="Record"/> as the run's end, then exits with <paramref name="code"/>; only the first call
        /// (any thread).</summary>
        private void Finish(string? error, int code, string? endedBy)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            Record(error, code, endedBy);
            Environment.Exit(code);
        }

        /// <summary>Writes ai.json (<c>ok</c> without <paramref name="error"/>). A failed write is only traced. Any
        /// thread.</summary>
        private void Record(string? error, int? code, string? endedBy)
        {
            try
            {
                lock (_gate)
                {
                    _result.Ok = code is null ? null : error is null;
                    _result.Error = error;
                    _result.Exit = code;
                    _result.EndedBy = endedBy;
                    Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                    File.WriteAllText(_file, JsonSerializer.Serialize(_result, QaFlags.JsonOptions));
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                Trace.WriteLine($"Histq: ai.json not written: {failure.GetType().Name}");
            }
        }

        /// <summary>Probes\ai.json of a chat hook run.</summary>
        private sealed class ChatHookProbe
        {
            public string Hook { get; set; } = string.Empty;
            public List<string> Options { get; set; } = [];
            public string Target { get; set; } = string.Empty;
            public bool StubFlag { get; set; }
            public string? StubMode { get; set; }
            public bool StateDirMode { get; set; }
            public bool MemoryKeychain { get; set; }
            public bool Refused { get; set; }
            public string? Outcome { get; set; }
            public string? Refusal { get; set; }
            public bool? Ok { get; set; }
            public string? Error { get; set; }
            public int? Exit { get; set; }
            public string? EndedBy { get; set; }
            public string? FailedStep { get; set; }
            public bool Clicked { get; set; }
            public CatchUpRecord? CatchUp { get; set; }
            public ActionProbe? Action { get; set; }
            public AskAIRecord? AskAI { get; set; }
            public ChatRecord? Chat { get; set; }
            public int AnswerStreams { get; set; }
            public RequestCounts? Requests { get; set; }
            public List<StepProbe> Steps { get; set; } = [];
        }

        private sealed class CatchUpRecord
        {
            public bool? Shown { get; set; }
            public double? ShownMs { get; set; }
            public bool? PlaceholderAtShown { get; set; }
            public int? FromRow { get; set; }
            public int? HeadRow { get; set; }
            public int? Selected { get; set; }
            public int? Candidates { get; set; }
            public bool? IncludesHead { get; set; }
            public int Builds { get; set; }
            public int BuildErrors { get; set; }
            public SizeProbe? Ready { get; set; }
            public SizeProbe? Sent { get; set; }
            public List<string> Actions { get; set; } = [];
            public bool? SheetClosed { get; set; }
            public bool? CardGone { get; set; }
        }

        private sealed class SizeProbe
        {
            public int Commits { get; set; }
            public int Bytes { get; set; }
            public int Tokens { get; set; }
        }

        private sealed class ActionProbe
        {
            public string? Option { get; set; }
            public bool? BuildingAtEscape { get; set; }
            public bool? Done { get; set; }
            public double Ms { get; set; }
        }

        private sealed class AskAIRecord
        {
            public int? FailuresBefore { get; set; }
            public bool? SeamTakenBeforeCommit { get; set; }
            public bool? Typed { get; set; }
            public bool? CommitOk { get; set; }
            public bool? PutBack { get; set; }
            public bool? TypedKept { get; set; }
            public FailureProbe? FirstFailure { get; set; }
            public AskAIClickProbe? Clicked { get; set; }
        }

        private sealed class FailureProbe
        {
            public bool TitleIsCommitFailed { get; set; }
            public bool HasAskAI { get; set; }
            public bool CommitMessage { get; set; }
            public int MessageLength { get; set; }
            public bool MessageRedacted { get; set; }
            public bool MessageTokenShape { get; set; }
            public bool MessageUserInfo { get; set; }
        }

        private sealed class AskAIClickProbe
        {
            public int TitleLength { get; set; }
            public bool CommitMessage { get; set; }
            public bool AfterCommit { get; set; }
            public bool SameSession { get; set; }
        }

        private sealed class ChatRecord
        {
            public bool Started { get; set; }
            public bool Opened { get; set; }
            public double StartedMs { get; set; }
            public List<TurnProbe> Turns { get; set; } = [];
        }

        private sealed class TurnProbe
        {
            public string LogName { get; set; } = string.Empty;
            public string Outcome { get; set; } = string.Empty;
            public int ReplyLength { get; set; }
            public string? Error { get; set; }
            public double Ms { get; set; }
        }

        private sealed class RequestCounts
        {
            public long Ai { get; set; }
            public long StubAnswered { get; set; }
            public long NonStub { get; set; }
            public long Hosting { get; set; }
        }

        private sealed class StepProbe
        {
            public string Id { get; set; } = string.Empty;
            public double Ms { get; set; }
        }
    }
}

namespace Histq.App
{
    /// <summary>
    /// <c>-HistqAIChatAsk &lt;text&gt;</c> with <c>-HistqAIChatCard apply|cancel|show</c> and a settings call in
    /// <c>-HistqAIStubTool</c> (M9 task 12.4; the Mac's seams, AIStub.swift 49-55 and 164-178 at ee39bcc): the setting
    /// card run, which the chat run hands over to. It opens the first tab's chat, reads every catalog row's value from
    /// <c>preferences.json</c> (on disk, through a copy, so nothing is written), asks once the AI is ready, and lets
    /// <see cref="AIStub"/>'s seam act on the first settings entry the turn adds (Apply, Cancel, Open / Show in
    /// Settings, through the card's own model calls). It records into <c>&lt;stateDir&gt;\Probes\ai.json</c> (hook
    /// <c>setting-card</c>, graded by <c>qa-data.sh check-ai --setting</c> and its request bodies by
    /// <c>qa-data.sh check-ai-canary</c>):
    /// <list type="bullet">
    /// <item><c>proposal</c>: the first settings entry (its catalog id, the value Apply would write, "?" for anything the
    /// catalog does not know, its state, whether the row is locked, and the row's Settings location);</item>
    /// <item><c>action</c>: what the seam took (<c>clicked</c>) and whether its result came (<c>done</c>);</item>
    /// <item><c>applied</c> (with <c>landed</c> and <c>reread</c>: the value read back from <c>preferences.json</c> once
    /// the write landed), <c>applyRefused</c> (its reason: <c>locked</c> or <c>not-allowed</c>), <c>cancelled</c>,
    /// <c>revealPath</c> and <c>reveal</c> (SettingsWindow's <see cref="SettingsWindow.QaRevealResult"/>);</item>
    /// <item><c>values</c>: every changeable row's value before the ask and after the action (once its write landed, or
    /// after <see cref="WriteWatch"/>), the rows that changed, the top-level <c>preferences.json</c> keys whose value
    /// changed (<c>keysChanged</c>) and the preference writes from the action to then (<c>catalogWrites</c> of the
    /// catalog's keys, all of them in <c>writesAfterAction</c> and <c>writtenKeys</c>); <c>stateAfter</c>: the entry's
    /// state at the end.</item>
    /// </list>
    /// The values are the catalog's tool values of non-secret preferences ("on", "off", a choice's value); a locked row
    /// (a key, a page) has none, and no key or model text is ever recorded. The verdict (<see cref="Check"/>) is decided
    /// at the end from what was recorded; the process then quits as File › Exit saves and exits 0, or 1 when a step
    /// failed or a check did not hold (3 when not done in 3 minutes). Without the stub or a state dir, without an action
    /// or an ask, it refuses before anything is asked: <c>refused</c> true and exit 2.
    /// </summary>
    internal sealed class QaAISettingCardRun
    {
        /// <summary>The run's hook name in ai.json.</summary>
        internal const string Hook = "setting-card";

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan StepLimit = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan TurnLimit = TimeSpan.FromMinutes(2);

        /// <summary>How long an applied value may take to land in <c>preferences.json</c>.</summary>
        private static readonly TimeSpan LandLimit = TimeSpan.FromSeconds(10);

        /// <summary>How long a run without a write watches for one after its action.</summary>
        private static readonly TimeSpan WriteWatch = TimeSpan.FromSeconds(2);

        private static readonly TimeSpan LandPoll = TimeSpan.FromMilliseconds(100);

        private const int MaxTurns = 20;
        private const int MaxKeys = 20;

        private readonly string? _action = QaAIFlags.ChatCard;
        private readonly SettingCardProbe _result = new();
        private readonly Lock _gate = new();
        private readonly Stopwatch _clock = new();
        private string _file = string.Empty;
        private string _step = "load";
        private int _finished;

        /// <summary>Preference writes are counted while this is 1: from the action's taking to the end of the settle
        /// step (2), never at the quit.</summary>
        private int _acted;
        private AIChatModel? _model;
        private Guid? _entryId;

        /// <summary>Runs once <paramref name="ready"/> (never faulting) ends. UI thread.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            _file = Path.Combine(paths.Root, "Probes", "ai.json");
            lock (_gate)
            {
                _result.Hook = Hook;
                _result.Options = _action is null ? [] : [_action];
                _result.Target = "chat";
                _result.StubFlag = QaAIFlags.StubGiven;
                _result.StubMode = AIStub.Mode;
                _result.StateDirMode = paths.IsStateDirMode;
                _result.MemoryKeychain = AIKeys.IsInMemory;
            }

            string? refusal = !paths.IsStateDirMode
                ? $"refused: {StatePaths.StateDirFlag} <dir> is required: the setting card run works only in state-dir runs"
                : !AIStub.IsEnabled
                    ? $"refused: {QaAIFlags.StubFlag} YES|error is required: without it the chat would reach a real provider"
                : _action is null
                    ? $"refused: {QaAIFlags.ChatCardFlag} apply|cancel|show is required"
                : QaAIFlags.ChatAsk is not { } ask || ask.Trim().Length == 0
                    ? $"refused: {QaAIFlags.ChatAskFlag} <text> is required: the run asks once"
                    : null;
            if (refusal is not null)
            {
                _ = RefuseAsync(ready, refusal);
                return;
            }

            // Before any await: the entry, the action's result and the reveal can come in any order after the ask.
            AIChatModel.SettingEntryAdded += OnEntryAdded;
            AIChatModel.SettingApplied += OnApplied;
            AIChatModel.SettingApplyRefused += OnApplyRefused;
            AIChatModel.SettingCancelled += OnCancelled;
            AIChatModel.SettingRevealRequested += OnRevealRequested;
            SettingsWindow.QaRevealed += OnRevealed;
            WindowManager.PreferenceChanged += OnPreferenceChanged;
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            _ = Task.Delay(Watchdog).ContinueWith(
                _ => Finish($"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes", 3, "watchdog"),
                TaskScheduler.Default);
            Application.Current.UnhandledException += (_, e) => Finish(e.Exception.GetType().Name, 1, "crash");
            _ = RunAsync(windows, ready);
        }

        /// <summary>A refused run: nothing opens or is asked; the counts are taken once the launch's windows are up,
        /// then the file is written and the process exits 2.</summary>
        private async Task RefuseAsync(Task ready, string reason)
        {
            await ready;
            AIStub.Log($"refused {Hook}: {reason}");
            lock (_gate)
            {
                _result.Refused = true;
                _result.Outcome = "refused";
                _result.Refusal = reason;
            }

            RecordCounts();
            await AIStub.FlushLogAsync();
            await Task.Run(() => Finish(reason, 2, "refused"));
        }

        private async Task RunAsync(WindowManager windows, Task ready)
        {
            string? failure = null;
            try
            {
                // Resumes on the UI thread (its SynchronizationContext), as every await below.
                await ready;
                await windows.QaSettleAsync(SettleLimit);
                _clock.Start();

                _step = "layout";
                RepoLayoutView layout = await QaAIExplainRun.LayoutAsync(windows);
                AIChatBubble bubble = layout.ChatBubble;
                AIChatModel model = bubble.Model;
                _model = model;
                model.TurnEnded += OnTurnEnded;
                Step("layout");

                _step = "open";
                // The card is drawn as a user sees it (the seam acts through the model, as its buttons do).
                if (!await QaAIExplainRun.UntilAsync(() => bubble.QaLogoShown, StepLimit))
                    throw new InvalidOperationException("the tab's AI bubble did not show (AI features off or the bubble hidden)");
                if (!model.IsExpanded)
                    bubble.QaClickLogo();
                lock (_gate)
                    _result.Chat.Opened = model.IsExpanded;
                Step("open");

                _step = "ready";
                AISetup setup = AISetup.Shared;
                setup.LoadKeysIfNeeded();
                if (!await QaAIExplainRun.UntilAsync(() => setup.IsReady, StepLimit))
                {
                    string problem = setup.SetupProblem(setup.Provider) ?? "not ready";
                    AIStub.Log($"unavailable chat-ask: {problem}");
                    throw new InvalidOperationException($"the AI is not ready: {problem}");
                }

                lock (_gate)
                    _result.Provider = setup.Provider.RawValue;
                Step("ready");

                _step = "before";
                string preferences = windows.Preferences.File;
                string scratch = Path.Combine(Path.GetDirectoryName(_file)!, "preferences-read.partial");
                (Dictionary<string, string> before, byte[] beforeBytes) = await ReadValuesAsync(preferences, scratch);
                lock (_gate)
                    _result.Values.Before = before;
                Step("before");

                _step = "ask";
                string text = AIStub.TakeChatAsk() ?? throw new InvalidOperationException("the chat-ask text was taken already");
                AIStub.Log($"chat-ask {AIStub.Quoted(text)}");
                model.Ask(text);
                if (!model.IsGenerating)
                    throw new InvalidOperationException("the ask started no turn");
                Step("ask");

                _step = "turn";
                if (!await QaAIExplainRun.UntilAsync(() => TurnCount() > 0 && !model.IsGenerating, TurnLimit))
                    throw new TimeoutException($"the chat turn did not end within {TurnLimit.TotalSeconds} s");
                Step("turn");

                _step = "entry";
                if (_entryId is null)
                    throw new InvalidOperationException("the turn added no settings entry (no settings call in -HistqAIStubTool?)");
                if (!Clicked())
                    throw new InvalidOperationException($"{QaAIFlags.ChatCardFlag} {_action} took no entry (ai.log's lines say which)");
                Step("entry");

                _step = "action";
                if (!await QaAIExplainRun.UntilAsync(ActionEnded, StepLimit))
                    throw new TimeoutException($"the {_action} action's result did not come within {StepLimit.TotalSeconds} s");
                Step("action");

                _step = "settle";
                string? applied;
                lock (_gate)
                    applied = _result.Applied is { } change ? change.Id : null;
                Dictionary<string, string> after;
                byte[] afterBytes;
                if (applied is not null)
                {
                    // The write is queued on the preference worker (PreferenceChanged comes once it is on disk): read
                    // the file again until the value is there.
                    string expected;
                    lock (_gate)
                        expected = _result.Applied!.New;
                    var clock = Stopwatch.StartNew();
                    await QaAIExplainRun.UntilAsync(() => CatalogWrites() > 0, LandLimit);
                    while (true)
                    {
                        (after, afterBytes) = await ReadValuesAsync(preferences, scratch);
                        bool landed = after.TryGetValue(applied, out string? now)
                                      && string.Equals(now, expected, StringComparison.Ordinal);
                        if (landed || clock.Elapsed >= LandLimit)
                        {
                            lock (_gate)
                            {
                                _result.Applied!.Landed = landed;
                                _result.Applied.Reread = now;
                                _result.Applied.LandedMs = landed ? Ms() : null;
                            }

                            break;
                        }

                        await Task.Delay(LandPoll);
                    }
                }
                else
                {
                    await Task.Delay(WriteWatch);
                    (after, afterBytes) = await ReadValuesAsync(preferences, scratch);
                }

                // The writes counted are the action's; the quit's own are not.
                Interlocked.Exchange(ref _acted, 2);
                lock (_gate)
                {
                    _result.Values.After = after;
                    _result.Values.Changed = [.. after.Keys.Union(before.Keys, StringComparer.Ordinal)
                        .Where(id => !string.Equals(
                            before.GetValueOrDefault(id), after.GetValueOrDefault(id), StringComparison.Ordinal))
                        .Order(StringComparer.Ordinal)];
                    _result.Values.KeysChanged = KeysChanged(beforeBytes, afterBytes);
                }

                Step("settle");

                _step = "store";
                lock (_gate)
                {
                    _result.StateAfter = model.Entries.FirstOrDefault(entry => entry.Id == _entryId) is { SettingState: { } state }
                        ? StateName(state)
                        : null;
                }

                // On the UI thread, never blocked on: the chat file (the card's state) is written before the quit.
                await model.PendingStore;
                Step("store");
            }
            catch (Exception error)
            {
                failure = $"{_step}: {error.GetType().Name}: {DisplayText.Sanitize(error.Message, 300)}";
                lock (_gate)
                    _result.FailedStep = _step;
            }

            RecordCounts();
            failure ??= Check();
            await AIStub.FlushLogAsync();
            windows.QaQuit();
            await Task.Run(() => Finish(failure, failure is null ? 0 : 1, "finished"));
        }

        /// <summary><see cref="ReadValues"/> on a worker, tried again (at most 5 times, 100 ms apart) while the file is
        /// busy.</summary>
        private static async Task<(Dictionary<string, string> Values, byte[] Bytes)> ReadValuesAsync(
            string file, string scratch)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return await Task.Run(() => ReadValues(file, scratch));
                }
                catch (IOException) when (attempt < 5)
                {
                    await Task.Delay(LandPoll);
                }
            }
        }

        /// <summary>The top-level keys of the preferences JSON whose value differs between <paramref name="before"/> and
        /// <paramref name="after"/> (missing on one side counts), in order; a file that is not a JSON object reads as
        /// none.</summary>
        private static List<string> KeysChanged(byte[] before, byte[] after)
        {
            static JsonObject Parse(byte[] bytes)
            {
                try
                {
                    return bytes.Length > 0 && JsonNode.Parse(bytes) is JsonObject json ? json : [];
                }
                catch (JsonException)
                {
                    return [];
                }
            }

            JsonObject old = Parse(before), now = Parse(after);
            return [.. old.Select(pair => pair.Key).Union(now.Select(pair => pair.Key), StringComparer.Ordinal)
                .Where(key => !JsonNode.DeepEquals(old[key], now[key]))
                .Order(StringComparer.Ordinal)];
        }

        /// <summary>Every changeable catalog row's value as <paramref name="file"/> holds it now, read through a copy
        /// (<paramref name="scratch"/>, deleted after) so the read never writes the state dir's preferences, and the
        /// file's bytes (none when it is missing). A worker.</summary>
        private static (Dictionary<string, string> Values, byte[] Bytes) ReadValues(string file, string scratch)
        {
            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(file);
            }
            catch (FileNotFoundException)
            {
                bytes = [];
            }

            Directory.CreateDirectory(Path.GetDirectoryName(scratch)!);
            File.WriteAllBytes(scratch, bytes);
            try
            {
                Preferences read = Preferences.Load(scratch);
                var values = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (string id in AISettingsCatalog.Ids)
                {
                    if (AISettingsCatalog.RowOf(id)?.Read is { } value)
                        values[id] = value(read);
                }

                return (values, bytes);
            }
            finally
            {
                File.Delete(scratch);
            }
        }

        private bool ActionEnded()
        {
            lock (_gate)
            {
                return _action switch
                {
                    "apply" => _result.Applied is not null || _result.ApplyRefused is not null,
                    "cancel" => _result.Cancelled is not null,
                    _ => _result.Reveal is not null,
                };
            }
        }

        private bool Clicked()
        {
            lock (_gate)
                return _result.Clicked;
        }

        private int CatalogWrites()
        {
            lock (_gate)
                return _result.Values.CatalogWrites;
        }

        // Hooks (UI thread, but PreferenceChanged).

        /// <summary>A settings entry was added (mid-drain, after AIStub's seam took or left it): the first one of the
        /// run's chat is the proposal.</summary>
        private void OnEntryAdded(AIChatModel model, AIChatEntry entry, string id, string value)
        {
            if (!ReferenceEquals(model, _model))
                return;
            AISettingsCatalog.Row? row = AISettingsCatalog.RowOf(id);
            lock (_gate)
            {
                _result.SettingEntries++;
                if (_result.Proposal is not null)
                    return;
                string? tool = entry.ToolCall?.Name;
                _result.Proposal = new ProposalProbe
                {
                    Id = id,
                    Value = value,
                    Tool = tool is not null && AISettingsTools.IsSettingsTool(tool) ? tool : "?",
                    State = entry.SettingState is { } state ? StateName(state) : null,
                    Locked = row?.Descriptor.Locked,
                    PaneId = row?.Location.PaneId,
                    RowId = row?.Location.RowId,
                    Group = row?.Location.Group,
                    Path = row?.Location.Path,
                    Ms = Ms(),
                };
                _entryId = entry.Id;
                if (AIStub.ChatCardTaken is { } taken && taken.Entry == entry.Id)
                {
                    // From here on (the action runs on the next dispatcher turn): a write queued by Apply may land
                    // before its SettingApplied comes.
                    Interlocked.CompareExchange(ref _acted, 1, 0);
                    _result.Clicked = true;
                    _result.Action = new ActionProbe { Option = taken.Action, Ms = Ms() };
                }
            }
        }

        private void OnApplied(string id, string old, string value)
        {
            Interlocked.CompareExchange(ref _acted, 1, 0);
            lock (_gate)
            {
                _result.Applied ??= new AppliedProbe { Id = id, Old = old, New = value, Ms = Ms() };
                Done();
            }
        }

        private void OnApplyRefused(string id, string reason)
        {
            Interlocked.CompareExchange(ref _acted, 1, 0);
            lock (_gate)
            {
                _result.ApplyRefused ??= new RefusedProbe { Id = id, Reason = reason, Ms = Ms() };
                Done();
            }
        }

        private void OnCancelled(string id)
        {
            Interlocked.CompareExchange(ref _acted, 1, 0);
            lock (_gate)
            {
                _result.Cancelled ??= new CancelledProbe { Id = id, Ms = Ms() };
                Done();
            }
        }

        private void OnRevealRequested(string path)
        {
            Interlocked.CompareExchange(ref _acted, 1, 0);
            lock (_gate)
            {
                _result.RevealPath ??= path;
                Done();
            }
        }

        /// <summary>SettingsWindow's reveal ended (once its page showed the row, or how it fell back).</summary>
        private void OnRevealed(SettingsWindow.QaRevealResult reveal)
        {
            lock (_gate)
            {
                _result.Reveal ??= new RevealProbe
                {
                    PaneId = reveal.PaneId,
                    RowId = reveal.RowId,
                    Group = reveal.Group,
                    PaneShown = reveal.PaneShown,
                    Level = reveal.Level,
                    Flashed = reveal.Flashed,
                    Ms = Ms(),
                };
            }
        }

        /// <summary>The action's result came. Under the gate.</summary>
        private void Done()
        {
            if (_result.Action is { } action)
                action.Done = true;
        }

        /// <summary>A preference was written (on the write worker): counted from the action to the end of the settle
        /// step.</summary>
        private void OnPreferenceChanged(PrefKey key)
        {
            if (Volatile.Read(ref _acted) != 1)
                return;
            lock (_gate)
            {
                _result.Values.WritesAfterAction++;
                // The preferences the catalog's rows read and write: a write of one after the action is a catalog write.
                if (AISettingsCatalog.Keys.Contains(key))
                    _result.Values.CatalogWrites++;
                if (_result.Values.WrittenKeys.Count < MaxKeys)
                    _result.Values.WrittenKeys.Add(key.Name);
            }
        }

        private void OnTurnEnded(AIChatTurnEnd end)
        {
            lock (_gate)
            {
                if (_result.Chat.Turns.Count >= MaxTurns)
                    return;
                _result.Chat.Turns.Add(new TurnProbe
                {
                    LogName = DisplayText.Sanitize(end.LogName, 64),
                    Outcome = end.Outcome switch
                    {
                        AIChatTurnOutcome.Finished => "finished",
                        AIChatTurnOutcome.Failed => "failed",
                        _ => "stopped",
                    },
                    ReplyLength = end.ReplyLength,
                    Error = end.Error is { } error ? DisplayText.Sanitize(error, 300) : null,
                    Ms = Ms(),
                });
            }
        }

        /// <summary>The process ends: ai.log flushed (at most a second), then the file written for the last time with
        /// the verdict and the process's exit code, unless the run finished already.</summary>
        private void OnProcessExit(object? sender, EventArgs e)
        {
            if (Volatile.Read(ref _finished) == 1)
                return;
            try
            {
                AIStub.FlushLogAsync().Wait(TimeSpan.FromSeconds(1));
            }
            catch (AggregateException)
            {
                // The log's own failures are traced by AIStub.
            }

            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            RecordCounts();
            Record(Check() ?? "the process ended before the run finished", Environment.ExitCode, "process-exit");
        }

        // Verdict.

        /// <summary>Why the run failed, from what it recorded; null when every check holds.</summary>
        private string? Check()
        {
            lock (_gate)
            {
                if (_result.FailedStep is { } step)
                    return $"{step}: the step failed";
                if (_result.Requests is not { } requests)
                    return "the request counts were not recorded";
                if (requests.NonStub != 0 || requests.Hosting != 0)
                    return requests.NonStub != 0 ? "an AI request went outside the stub" : "a hosting request was sent";
                if (requests.StubAnswered <= 0 || requests.Ai != requests.StubAnswered)
                    return "the stub did not answer every AI request";
                if (_result.Chat.Turns is not [{ Outcome: "finished", LogName: "chat-send", ReplyLength: > 0 }, ..])
                    return "the chat's turn did not finish with an answer";
                if (_result.Proposal is not { Id: not "?" } proposal || _result.SettingEntries != 1)
                    return "the turn did not add exactly one settings entry for a catalog row";
                if (!_result.Clicked || _result.Action is not { Done: true } action || action.Option != _action)
                    return $"{QaAIFlags.ChatCardFlag} {_action} did not act on the entry, or its result did not come";
                if (_result.Values is not { Before: { Count: > 0 } before, After: { Count: > 0 } } values)
                    return "the catalog's values were not read before and after";
                bool locked = proposal.Locked == true;
                if (locked ? proposal.State != "shown" || proposal.Value != "?" : proposal.State != "proposed")
                    return locked ? "a locked row's proposal was not shown (Open in Settings only)" : "the entry is not a proposal";
                if (_action != "apply" && (_result.Applied is not null || _result.ApplyRefused is not null))
                    return $"{_action} applied or refused a value";
                if (_action != "cancel" && _result.Cancelled is not null)
                    return $"{_action} cancelled the proposal";
                bool nothingWritten = values.Changed.Count == 0 && values.KeysChanged.Count == 0 && values.CatalogWrites == 0;
                switch (_action)
                {
                    case "apply" when locked:
                        if (_result.Applied is not null || _result.ApplyRefused is not { Reason: "locked" } refused
                            || refused.Id != proposal.Id)
                        {
                            return "Apply on the locked row was not refused as locked";
                        }

                        if (!nothingWritten || _result.StateAfter != "shown")
                            return "Apply on the locked row wrote a preference or changed the card";
                        return null;
                    case "apply":
                        if (_result.ApplyRefused is not null || _result.Applied is not { } applied || applied.Id != proposal.Id
                            || applied.New != proposal.Value || before.GetValueOrDefault(proposal.Id) != applied.Old
                            || applied.Old == applied.New)
                        {
                            return "Apply did not write the proposed value over the one before";
                        }

                        if (applied.Landed != true || applied.Reread != applied.New)
                            return "the applied value did not land in preferences.json";
                        if (values.Changed is not [var changed] || changed != proposal.Id || values.KeysChanged.Count != 1
                            || values.CatalogWrites < 1)
                        {
                            return "Apply changed another row or preference than the proposal's";
                        }

                        return _result.StateAfter == "applied" ? null : "the card is not applied";
                    case "cancel":
                        if (locked || _result.Cancelled is not { } cancelled || cancelled.Id != proposal.Id)
                            return "Cancel did not cancel the proposal";
                        if (!nothingWritten)
                            return "Cancel wrote a preference";
                        return _result.StateAfter == "cancelled" ? null : "the card is not cancelled";
                    default:
                        // A row Settings tags reveals at its row, flashed; a whole page (Profiles, SSH, Integrations) at
                        // the page, not flashed.
                        string level = proposal.RowId is null ? "pane" : "row";
                        if (_result.RevealPath != proposal.Path)
                            return "Show in Settings was not asked for the row's location";
                        if (_result.Reveal is not { PaneShown: true } reveal || reveal.PaneId != proposal.PaneId
                            || reveal.RowId != proposal.RowId || reveal.Level != level || reveal.Flashed != (level == "row"))
                        {
                            return $"Settings did not show the row's page at the {level} level";
                        }

                        if (!nothingWritten)
                            return "Show in Settings wrote a preference";
                        return _result.StateAfter == proposal.State ? null : "Show in Settings changed the card";
                }
            }
        }

        // Record.

        private int TurnCount()
        {
            lock (_gate)
                return _result.Chat.Turns.Count;
        }

        private static string StateName(AIChatSettingState state) => state switch
        {
            AIChatSettingState.Proposed => "proposed",
            AIChatSettingState.Applied => "applied",
            AIChatSettingState.Cancelled => "cancelled",
            _ => "shown",
        };

        private double Ms() => Math.Round(_clock.Elapsed.TotalMilliseconds, 1);

        private void Step(string id)
        {
            lock (_gate)
                _result.Steps.Add(new StepProbe { Id = id, Ms = Ms() });
        }

        private void RecordCounts()
        {
            IReadOnlyList<AIStub.StreamRecord> streams = AIStub.Streams();
            lock (_gate)
            {
                _result.AnswerStreams = streams.Count(stream => stream.Chat && stream.Kind == "answer");
                _result.Requests = new RequestCounts
                {
                    Ai = AIHttp.RequestCount,
                    StubAnswered = AIStub.Answered,
                    NonStub = AIStub.NonStub,
                    Hosting = AIStub.HostingRequests,
                };
            }
        }

        /// <summary><see cref="Record"/> as the run's end, then exits with <paramref name="code"/>; only the first call
        /// (any thread).</summary>
        private void Finish(string? error, int code, string? endedBy)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            Record(error, code, endedBy);
            Environment.Exit(code);
        }

        /// <summary>Writes ai.json (<c>ok</c> without <paramref name="error"/>). A failed write is only traced. Any
        /// thread.</summary>
        private void Record(string? error, int? code, string? endedBy)
        {
            try
            {
                lock (_gate)
                {
                    _result.Ok = code is null ? null : error is null;
                    _result.Error = error;
                    _result.Exit = code;
                    _result.EndedBy = endedBy;
                    Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                    File.WriteAllText(_file, JsonSerializer.Serialize(_result, QaFlags.JsonOptions));
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                Trace.WriteLine($"Histq: ai.json not written: {failure.GetType().Name}");
            }
        }

        /// <summary>Probes\ai.json of a setting card run.</summary>
        private sealed class SettingCardProbe
        {
            public string Hook { get; set; } = string.Empty;
            public List<string> Options { get; set; } = [];
            public string Target { get; set; } = string.Empty;
            public bool StubFlag { get; set; }
            public string? StubMode { get; set; }
            public bool StateDirMode { get; set; }
            public bool MemoryKeychain { get; set; }
            public bool Refused { get; set; }
            public string? Outcome { get; set; }
            public string? Refusal { get; set; }
            public bool? Ok { get; set; }
            public string? Error { get; set; }
            public int? Exit { get; set; }
            public string? EndedBy { get; set; }
            public string? FailedStep { get; set; }
            public string? Provider { get; set; }
            public bool Clicked { get; set; }
            public int SettingEntries { get; set; }
            public ProposalProbe? Proposal { get; set; }
            public ActionProbe? Action { get; set; }
            public AppliedProbe? Applied { get; set; }
            public RefusedProbe? ApplyRefused { get; set; }
            public CancelledProbe? Cancelled { get; set; }
            public string? RevealPath { get; set; }
            public RevealProbe? Reveal { get; set; }
            public ValuesProbe Values { get; set; } = new();
            public string? StateAfter { get; set; }
            public ChatRecord Chat { get; set; } = new();
            public int AnswerStreams { get; set; }
            public RequestCounts? Requests { get; set; }
            public List<StepProbe> Steps { get; set; } = [];
        }

        private sealed class ProposalProbe
        {
            public string Id { get; set; } = string.Empty;
            public string Value { get; set; } = string.Empty;
            public string Tool { get; set; } = string.Empty;
            public string? State { get; set; }
            public bool? Locked { get; set; }
            public string? PaneId { get; set; }
            public string? RowId { get; set; }
            public string? Group { get; set; }
            public string? Path { get; set; }
            public double Ms { get; set; }
        }

        private sealed class ActionProbe
        {
            public string Option { get; set; } = string.Empty;
            public bool Done { get; set; }
            public double Ms { get; set; }
        }

        private sealed class AppliedProbe
        {
            public string Id { get; set; } = string.Empty;
            public string Old { get; set; } = string.Empty;
            public string New { get; set; } = string.Empty;
            public bool? Landed { get; set; }
            public string? Reread { get; set; }
            public double? LandedMs { get; set; }
            public double Ms { get; set; }
        }

        private sealed class RefusedProbe
        {
            public string Id { get; set; } = string.Empty;
            public string Reason { get; set; } = string.Empty;
            public double Ms { get; set; }
        }

        private sealed class CancelledProbe
        {
            public string Id { get; set; } = string.Empty;
            public double Ms { get; set; }
        }

        private sealed class RevealProbe
        {
            public string PaneId { get; set; } = string.Empty;
            public string? RowId { get; set; }
            public string? Group { get; set; }
            public bool PaneShown { get; set; }
            public string Level { get; set; } = string.Empty;
            public bool Flashed { get; set; }
            public double Ms { get; set; }
        }

        private sealed class ValuesProbe
        {
            public Dictionary<string, string>? Before { get; set; }
            public Dictionary<string, string>? After { get; set; }
            public List<string> Changed { get; set; } = [];
            public List<string> KeysChanged { get; set; } = [];
            public int CatalogWrites { get; set; }
            public int WritesAfterAction { get; set; }
            public List<string> WrittenKeys { get; set; } = [];
        }

        private sealed class ChatRecord
        {
            public bool Opened { get; set; }
            public List<TurnProbe> Turns { get; set; } = [];
        }

        private sealed class TurnProbe
        {
            public string LogName { get; set; } = string.Empty;
            public string Outcome { get; set; } = string.Empty;
            public int ReplyLength { get; set; }
            public string? Error { get; set; }
            public double Ms { get; set; }
        }

        private sealed class RequestCounts
        {
            public long Ai { get; set; }
            public long StubAnswered { get; set; }
            public long NonStub { get; set; }
            public long Hosting { get; set; }
        }

        private sealed class StepProbe
        {
            public string Id { get; set; } = string.Empty;
            public double Ms { get; set; }
        }
    }
}
namespace Histq.App.Repo
{
    /// <summary>A pull request's resolve QA hook (RepoTabSession.Hosting.cs), raised for <see cref="QaAIPrRun"/>. UI
    /// thread.</summary>
    internal sealed partial class RepoTabSession
    {
        /// <summary>A pull request's resolve ended: <c>resolve pr &lt;n&gt; ai|manual refused &lt;reason&gt;|clean|stopped
        /// &lt;count&gt;|failed</c>.</summary>
        internal static event Action<RepoTabSession, string>? QaResolveEnded;

        partial void QaPullRequestResolve(string outcome)
        {
            AIStub.Log(outcome);
            QaResolveEnded?.Invoke(this, outcome);
        }

        /// <summary>Whether the worktree's <c>.aiignore</c> excludes <paramref name="path"/> and that file holds the
        /// canary's prefix <c>HISTQ_CANARY_</c> (<c>qa-data.sh pr-stub-repo -Conflict -Canary</c>'s fixture): booleans
        /// only, the file's text never leaves this call. Off the UI thread.</summary>
        internal Task<(bool Excluded, bool HoldsPrefix)> QaCanaryFixtureAsync(string path) =>
            WithAIRepoAsync(async (runner, root, env, token) =>
            {
                AIIgnore? ignore = await AIIgnore.LoadAsync(root, runner, env, token).ConfigureAwait(false);
                return (ignore?.Matches(path) == true,
                    HoldsCanaryPrefix(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar))));
            }, CancellationToken.None);

        private static bool HoldsCanaryPrefix(string file)
        {
            try
            {
                return File.ReadAllBytes(file).AsSpan().IndexOf("HISTQ_CANARY_"u8) >= 0;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return false;
            }
        }
    }
}

namespace Histq.App
{
    /// <summary>
    /// <c>-HistqAI pr-resolve-ai|pr-explain</c> (QA builds only; M11 task 13.1; the Mac's <c>pr-resolve-ai</c> seam,
    /// AIStub.swift 26-27 at d4ecc67, and Windows-only <c>pr-explain</c>), with <c>-HistqAIStub YES</c>,
    /// <c>-HistqKeychain memory</c> and <c>-HistqGitHubStub YES</c> in a <c>-HistqStateDir</c> run (the
    /// <c>-HistqPrRun stub</c> runs' host: nothing reaches a real provider or host). Once the launch's windows settled and
    /// the front window's tab shows its complete log, the PRs tab shows and the stub's #1 opens by its row's click path
    /// (<see cref="Sidebar.SidebarView.ClickHosted"/>); then
    /// <list type="bullet">
    /// <item><c>pr-resolve-ai</c> (with <c>-HistqPRMergeable false</c>, on <c>qa-data.sh pr-stub-repo</c>'s fixture made
    /// with <c>-Conflict</c>): the merge box's red conflicts box shows Resolve with AI, whose own seam
    /// (<see cref="AI.AIHookButton"/>) clicks it once it can start; the session fetches, checks out the head branch and
    /// merges the base into it, which stops on conflicts (<c>resolve</c>: the session's outcome line, the branch checked
    /// out, the merge in progress, the conflicted count and the path opened, whether both sides still have it); the
    /// conflict editor opens on it and Suggest All's card shows by itself (no click on Suggest All), every region is asked
    /// (<c>batch</c>: regions, ok, failed), then the card is closed without Apply (<c>applied</c> false: no AI Apply ran,
    /// and the file's bytes on disk are the same when the batch showed and at the end).</item>
    /// <item><c>pr-explain</c>: once the header's AI button is drawn and on, the menu is built as its click builds it
    /// (<c>menu</c>: each item's title and whether it is on) and its Explain runs as the item runs it (the seam's
    /// <c>click pr-explain</c>); the chat turn ends (<c>chat</c>: its log name, outcome and reply length).</item>
    /// </list>
    /// <para>
    /// <c>&lt;stateDir&gt;\Probes\ai.json</c> (target <c>pull-request-ai</c>) holds the flags, the steps, the request
    /// counts (<c>requests</c>: AI requests, the stub's answers, the non-stub ones and the HostingHttp ones;
    /// <c>hostingStub</c>: the GitHub stub's ledger), <c>canaryFixture</c> (read once #1 opened: whether the worktree's
    /// <c>.aiignore</c> excludes <c>private/x.txt</c> and that file holds the canary's prefix, the fixture of
    /// <c>pr-stub-repo -Conflict -Canary</c>; booleans only) and the verdict: ok when the hook's checks above hold, no AI
    /// request went outside the stub and every hosting request reached the GitHub stub. Never a text of the pull request, a file
    /// or an answer: lengths, counts, booleans and the fixture's path. Without the stub, the state dir, the GitHub stub or
    /// the memory key store, or with an option, it refuses before anything opens (<c>refused</c> true, exit 2). Quits as
    /// File › Exit saves and exits 0, 1 when a check failed, 3 when not done in 4 minutes. Graded by <c>qa-data.sh
    /// check-ai</c>; its request bodies by <c>qa-data.sh check-ai-canary</c>.
    /// </para>
    /// </summary>
    internal sealed class QaAIPrRun
    {
        private const int StubNumber = 1;

        /// <summary>The fixture's file <c>.aiignore</c> excludes, holding the canary on both sides of its conflict
        /// (<c>qa-data.sh pr-stub-repo -Conflict -Canary</c>).</summary>
        private const string CanaryPath = "private/x.txt";
        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(4);
        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan StepLimit = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan ResolveLimit = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan BatchLimit = TimeSpan.FromMinutes(2);

        private readonly string _hook;
        private readonly PrAIProbe _result = new();
        private readonly Lock _gate = new();
        private readonly Stopwatch _clock = new();
        private string _file = string.Empty;
        private string _step = "load";
        private int _finished;
        private RepoTabSession? _session;
        private AI.AIBatchSheet? _batchSheet;
        private bool _batchEnded;
        private bool _turnEnded;

        internal QaAIPrRun(string hook) => _hook = hook;

        /// <summary>Runs once <paramref name="ready"/> (never faulting) ends. UI thread.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            _file = Path.Combine(paths.Root, "Probes", "ai.json");
            lock (_gate)
            {
                _result.Hook = _hook;
                _result.Options = [.. QaAIFlags.Options.Order(StringComparer.Ordinal).Select(option => DisplayText.Sanitize(option, 64))];
                _result.StubFlag = QaAIFlags.StubGiven;
                _result.StubMode = AIStub.Mode;
                _result.StateDirMode = paths.IsStateDirMode;
                _result.MemoryKeychain = AIKeys.IsInMemory;
                _result.GitHubStub = GitHubStub.IsEnabled;
            }

            string? refusal = !paths.IsStateDirMode
                ? $"refused: {StatePaths.StateDirFlag} <dir> is required: the pull request run works only in state-dir runs"
                : !AIStub.IsEnabled
                    ? $"refused: {QaAIFlags.StubFlag} YES|error is required: without it the page's AI would reach a real provider"
                : !GitHubStub.IsEnabled
                    ? $"refused: {_hook} needs -HistqGitHubStub YES: without it the page would reach a real host"
                : !AIKeys.IsInMemory
                    ? $"refused: {_hook} needs {QaAIFlags.KeychainFlag} memory (the stub's fake keys)"
                : QaAIFlags.Options.Count > 0
                    ? $"refused: {_hook} takes no option"
                : null;
            if (refusal is not null)
            {
                _ = RefuseAsync(ready, refusal);
                return;
            }

            // Before any await: the seam can click as soon as its button shows.
            AI.AIBatchSheet.QaBatchShown += OnBatchShown;
            AI.AIBatchSheet.QaBatchFinished += OnBatchFinished;
            RepoTabSession.QaAIApplied += OnApplied;
            RepoTabSession.QaResolveEnded += OnResolveEnded;
            _ = Task.Delay(Watchdog).ContinueWith(
                _ => Finish($"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes", 3, "watchdog"),
                TaskScheduler.Default);
            Application.Current.UnhandledException += (_, e) => Finish(e.Exception.GetType().Name, 1, "crash");
            _ = RunAsync(windows, ready);
        }

        private async Task RefuseAsync(Task ready, string reason)
        {
            await ready;
            AIStub.Log($"refused {_hook}: {reason}");
            lock (_gate)
            {
                _result.Refused = true;
                _result.Outcome = "refused";
                _result.Refusal = reason;
            }

            RecordCounts();
            await AIStub.FlushLogAsync();
            await Task.Run(() => Finish(reason, 2, "refused"));
        }

        private async Task RunAsync(WindowManager windows, Task ready)
        {
            string? failure = null;
            try
            {
                await ready;
                await windows.QaSettleAsync(SettleLimit);
                _clock.Start();

                _step = "layout";
                RepoLayoutView layout = await QaAIExplainRun.LayoutAsync(windows);
                RepoTabSession session = layout.QaSession;
                _session = session;
                Step("layout");

                _step = "open";
                var item = new HostedItem.PullRequest(StubNumber);
                layout.QaSidebar.ShowTab(Sidebar.SidebarTab.Prs);
                if (!await QaAIExplainRun.UntilAsync(() => session.Hosting.Api is not null && session.Hosting.Row(item) is not null, StepLimit))
                    throw new InvalidOperationException($"#{StubNumber} did not show in the PRs tab's lists (is the tab connected to the stub?)");
                layout.QaSidebar.ClickHosted(item);
                Hosting.PrDetailView? View() => layout.QaPullView as Hosting.PrDetailView;
                if (!await QaAIExplainRun.UntilAsync(
                        () => View() is not null && session.PullDetail.State is { State: LoadableState.Loaded, Value: { } loaded }
                            && loaded.Pull.Number == StubNumber,
                        StepLimit))
                {
                    throw new InvalidOperationException($"#{StubNumber} did not load");
                }

                HostedPullRequest pull = session.PullDetail.State.Value!.Pull;
                lock (_gate)
                {
                    _result.PrOpened = true;
                    _result.Conflicts = pull.Mergeable == false || pull.MergeableState == "dirty";
                }

                Step("open");
                // The fixture's canary file (an .aiignored file holding the marker), read before the hook runs:
                // check-ai-canary's scan of the bodies only proves something on a fixture that holds one.
                try
                {
                    (bool excluded, bool holds) = await Task.Run(() => session.QaCanaryFixtureAsync(CanaryPath));
                    lock (_gate)
                        _result.CanaryFixture = new CanaryFixtureProbe { Excluded = excluded, HoldsPrefix = holds };
                }
                catch (Exception error) when (error is AIJobError or AIIgnore.LoadError or GitError or OperationCanceledException)
                {
                    lock (_gate)
                        _result.CanaryFixture = new CanaryFixtureProbe();
                }

                if (_hook == "pr-resolve-ai")
                    await ResolveAsync(session, pull);
                else
                    await ExplainAsync(session, View()!);
            }
            catch (Exception error)
            {
                failure = $"{_step}: {error.GetType().Name}: {DisplayText.Sanitize(error.Message, 300)}";
                lock (_gate)
                    _result.FailedStep = _step;
            }

            RecordCounts();
            failure ??= Check();
            // Nothing applied: the card closes without Apply.
            _session?.CloseAI();
            await AIStub.FlushLogAsync();
            windows.QaQuit();
            await Task.Run(() => Finish(failure, failure is null ? 0 : 1, "finished"));
        }

        /// <summary>Resolve with AI: its seam clicks once the button is on, the merge stops on conflicts, the editor
        /// opens and Suggest All starts by itself, then every region ends.</summary>
        private async Task ResolveAsync(RepoTabSession session, HostedPullRequest pull)
        {
            _step = "click";
            if (!await QaAIExplainRun.UntilAsync(() => AIStub.SeamTaken, StepLimit))
            {
                throw new InvalidOperationException(
                    $"the Resolve with AI button was not clicked within {StepLimit.TotalSeconds} s (ai.log's unavailable line says why)");
            }

            lock (_gate)
                _result.Clicked = true;
            Step("click");

            _step = "resolve";
            if (!await QaAIExplainRun.UntilAsync(() => ResolveOutcome() is not null, ResolveLimit))
                throw new TimeoutException($"the resolve did not end within {ResolveLimit.TotalSeconds} s");
            Step("resolve");
            WorkingStatus? status = session.ShownStatus;
            IReadOnlyList<StatusEntry> conflicted = status?.Conflicted ?? [];
            lock (_gate)
            {
                _result.Resolve!.OnHead = session.ShownRefs?.Head is Head.Branch head
                    && string.Equals(head.Name, pull.Head.Ref, StringComparison.Ordinal);
                _result.Resolve.MergeInProgress = session.OperationState?.Operation == RepoState.Operation.Merge;
                _result.Resolve.Conflicted = conflicted.Count;
                _result.Resolve.OpenedPath = session.OpenFile is { IsConflict: true } open
                    ? DisplayText.Sanitize(open.File.Path, 200) : null;
                _result.Resolve.OpenedBothSides = session.OpenFile is { IsConflict: true } opened
                    && conflicted.Any(entry => string.Equals(entry.Path, opened.File.Path, StringComparison.Ordinal)
                        && entry.Index == entry.Worktree && entry.Index != StatusEntryChange.Deleted);
            }

            if (ResolveOutcome() is not { } outcome || !outcome.Contains(" stopped ", StringComparison.Ordinal))
                throw new InvalidOperationException("the merge did not stop on conflicts");

            _step = "batch";
            if (!await QaAIExplainRun.UntilAsync(() => _batchSheet is not null, StepLimit))
                throw new InvalidOperationException("Suggest All did not start once the conflict loaded");
            string? path = session.OpenFile?.File.Path;
            string root = session.WorktreeRoot;
            byte[]? before = path is null ? null : await Task.Run(() => Hash(root, path));
            if (!await QaAIExplainRun.UntilAsync(() => _batchEnded, BatchLimit))
                throw new TimeoutException($"Suggest All did not end within {BatchLimit.TotalSeconds} s");
            // The dispatcher turns queued by the batch's end ran.
            await Task.Delay(300);
            byte[]? after = path is null ? null : await Task.Run(() => Hash(root, path));
            lock (_gate)
                _result.FileUnchanged = before is not null && after is not null && before.AsSpan().SequenceEqual(after);
            Step("batch");
        }

        /// <summary>The header's AI menu: built as its click builds it once its button is on, then its Explain, and the
        /// chat turn's end.</summary>
        private async Task ExplainAsync(RepoTabSession session, Hosting.PrDetailView view)
        {
            _step = "menu";
            AISetup setup = AISetup.Shared;
            setup.LoadKeysIfNeeded();
            if (!await QaAIExplainRun.UntilAsync(() => view.QaAIMenuEnabled, StepLimit))
                throw new InvalidOperationException("the header's AI button was not drawn and on (AI hidden or not set up)");
            AIChatModel model = session.AIChat;
            model.TurnEnded += OnTurnEnded;
            if (!AIStub.TakeSeam(_hook) || view.QaAIMenuExplain() is not { } menu)
                throw new InvalidOperationException("the header's AI menu could not be built");
            lock (_gate)
            {
                _result.Clicked = true;
                _result.Menu = [.. menu.Items.Select(item => new MenuItemProbe { Title = DisplayText.Sanitize(item.Title, 64), Enabled = item.Enabled })];
                _result.Explained = menu.Explained;
            }

            Step("menu");
            _step = "turn";
            if (!await QaAIExplainRun.UntilAsync(() => _turnEnded, BatchLimit))
                throw new TimeoutException($"the explain turn did not end within {BatchLimit.TotalSeconds} s");
            await model.PendingStore;
            Step("turn");
        }

        /// <summary>The file's bytes' SHA-256 (null when it can't be read). Off the UI thread.</summary>
        private static byte[]? Hash(string root, string path)
        {
            try
            {
                return SHA256.HashData(File.ReadAllBytes(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar))));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        }

        // Hooks (UI thread).

        private void OnResolveEnded(RepoTabSession session, string outcome)
        {
            if (!ReferenceEquals(session, _session))
                return;
            lock (_gate)
                _result.Resolve ??= new ResolveProbe { Outcome = DisplayText.Sanitize(outcome, 120), Ms = Ms() };
        }

        private string? ResolveOutcome()
        {
            lock (_gate)
                return _result.Resolve?.Outcome;
        }

        private void OnBatchShown(AI.AIBatchSheet sheet)
        {
            if (_batchSheet is not null)
                return;
            _batchSheet = sheet;
            lock (_gate)
            {
                _result.Batch = new BatchProbe
                {
                    Shown = true,
                    // Shown with no click on Suggest All (its own seam is resolve-all's, never this run's), after the
                    // merge stopped on conflicts: Resolve with AI's pending start.
                    AutoStarted = AIStub.SeamTaken && _result.Resolve?.Outcome.Contains(" stopped ", StringComparison.Ordinal) == true,
                    Regions = sheet.Batch.Targets.Count,
                    ShownMs = Ms(),
                };
            }
        }

        private void OnBatchFinished(AI.AIBatchSheet sheet, int ok, int failed)
        {
            if (!ReferenceEquals(sheet, _batchSheet))
                return;
            lock (_gate)
            {
                if (_result.Batch is { } batch)
                {
                    batch.Ok = ok;
                    batch.Failed = failed;
                    batch.FinishedMs = Ms();
                }
            }

            _batchEnded = true;
        }

        private void OnApplied(RepoTabSession session, IReadOnlyList<int> regions, string? refusal)
        {
            if (ReferenceEquals(session, _session))
            {
                lock (_gate)
                    _result.Applied = true;
            }
        }

        private void OnTurnEnded(AIChatTurnEnd end)
        {
            lock (_gate)
            {
                _result.Chat ??= new ChatProbe
                {
                    LogName = DisplayText.Sanitize(end.LogName, 64),
                    Outcome = end.Outcome.ToString().ToLowerInvariant(),
                    ReplyLength = end.ReplyLength,
                    Ms = Ms(),
                };
            }

            _turnEnded = true;
        }

        // Verdict and record.

        /// <summary>Why the run failed; null when every check of the hook held.</summary>
        private string? Check()
        {
            lock (_gate)
            {
                if (_result.FailedStep is { } step)
                    return $"{step}: the step failed";
                if (!_result.Clicked)
                    return $"the {_hook} hook was not clicked";
                if (_hook == "pr-resolve-ai")
                {
                    if (_result.Conflicts != true)
                        return $"#{StubNumber} has no conflicts (launch with -HistqPRMergeable false)";
                    if (_result.Resolve is not { OnHead: true, MergeInProgress: true, OpenedBothSides: true } resolve
                        || resolve.Conflicted < 1)
                    {
                        return "the merge did not stop with the head branch checked out and a text conflict opened";
                    }

                    if (_result.Batch is not { Shown: true, AutoStarted: true } batch || batch.Regions < 1
                        || batch.Ok != batch.Regions || batch.Failed != 0)
                    {
                        return "Suggest All did not start by itself and answer every region";
                    }

                    if (_result.Applied || _result.FileUnchanged != true)
                        return "something was written without the user's Apply";
                }
                else
                {
                    if (_result.Explained != true || _result.Chat is not { Outcome: "finished" })
                        return "Explain did not run to a finished chat turn";
                }

                if (_result.Requests is { } requests)
                {
                    if (requests.NonStub != 0)
                        return "an AI request went outside the stub";
                    if (requests.StubAnswered < 1 || requests.Ai != requests.StubAnswered)
                        return "the stub did not answer every AI request";
                    if (_result.HostingStub is { } hosting && (hosting.NonStub != 0 || hosting.Observed != requests.Hosting))
                        return "a hosting request went outside the GitHub stub";
                }

                return null;
            }
        }

        private double Ms() => Math.Round(_clock.Elapsed.TotalMilliseconds, 1);

        private void Step(string id)
        {
            lock (_gate)
                _result.Steps.Add(new StepProbe { Id = id, Ms = Ms() });
        }

        private void RecordCounts()
        {
            lock (_gate)
            {
                _result.Requests = new RequestCounts
                {
                    Ai = AIHttp.RequestCount,
                    StubAnswered = AIStub.Answered,
                    NonStub = AIStub.NonStub,
                    Hosting = AIStub.HostingRequests,
                };
                _result.HostingStub = new HostingStubCounts
                {
                    Answered = GitHubStub.Ledger.Answered,
                    NonStub = GitHubStub.Ledger.NonStub,
                    Observed = GitHubStub.Ledger.Observed,
                };
            }
        }

        /// <summary>Writes ai.json as the run's end, then exits with <paramref name="code"/>; only the first call (any
        /// thread).</summary>
        private void Finish(string? error, int code, string endedBy)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            try
            {
                lock (_gate)
                {
                    _result.Ok = error is null;
                    _result.Error = error;
                    _result.Exit = code;
                    _result.EndedBy = endedBy;
                    Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                    File.WriteAllText(_file, JsonSerializer.Serialize(_result, QaFlags.JsonOptions));
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                Trace.WriteLine($"Histq: ai.json not written: {failure.GetType().Name}");
            }

            Environment.Exit(code);
        }

        /// <summary>Probes\ai.json of a pull request run.</summary>
        private sealed class PrAIProbe
        {
            public string Target { get; set; } = "pull-request-ai";
            public string? Hook { get; set; }
            public List<string> Options { get; set; } = [];
            public bool StubFlag { get; set; }
            public string? StubMode { get; set; }
            public bool StateDirMode { get; set; }
            public bool MemoryKeychain { get; set; }
            public bool GitHubStub { get; set; }
            public bool Refused { get; set; }
            public string? Outcome { get; set; }
            public string? Refusal { get; set; }
            public bool PrOpened { get; set; }
            public bool? Conflicts { get; set; }
            public bool Clicked { get; set; }
            public ResolveProbe? Resolve { get; set; }
            public BatchProbe? Batch { get; set; }
            public bool Applied { get; set; }
            public bool? FileUnchanged { get; set; }
            public List<MenuItemProbe>? Menu { get; set; }
            public bool? Explained { get; set; }
            public ChatProbe? Chat { get; set; }
            public CanaryFixtureProbe? CanaryFixture { get; set; }
            public RequestCounts? Requests { get; set; }
            public HostingStubCounts? HostingStub { get; set; }
            public List<StepProbe> Steps { get; set; } = [];
            public string? FailedStep { get; set; }
            public bool? Ok { get; set; }
            public string? Error { get; set; }
            public int? Exit { get; set; }
            public string? EndedBy { get; set; }
        }

        private sealed class ResolveProbe
        {
            public string Outcome { get; set; } = string.Empty;
            public double Ms { get; set; }
            public bool OnHead { get; set; }
            public bool MergeInProgress { get; set; }
            public int Conflicted { get; set; }
            public string? OpenedPath { get; set; }
            public bool OpenedBothSides { get; set; }
        }

        private sealed class BatchProbe
        {
            public bool Shown { get; set; }
            public bool AutoStarted { get; set; }
            public int Regions { get; set; }
            public int Ok { get; set; }
            public int Failed { get; set; }
            public double ShownMs { get; set; }
            public double? FinishedMs { get; set; }
        }

        /// <summary>The fixture's canary file: excluded by <c>.aiignore</c>, holding the marker's prefix (never its
        /// text).</summary>
        private sealed class CanaryFixtureProbe
        {
            public bool Excluded { get; set; }
            public bool HoldsPrefix { get; set; }
        }

        private sealed class MenuItemProbe
        {
            public string Title { get; set; } = string.Empty;
            public bool Enabled { get; set; }
        }

        private sealed class ChatProbe
        {
            public string LogName { get; set; } = string.Empty;
            public string Outcome { get; set; } = string.Empty;
            public int ReplyLength { get; set; }
            public double Ms { get; set; }
        }

        private sealed class RequestCounts
        {
            public long Ai { get; set; }
            public long StubAnswered { get; set; }
            public long NonStub { get; set; }
            public long Hosting { get; set; }
        }

        private sealed class HostingStubCounts
        {
            public long Answered { get; set; }
            public long NonStub { get; set; }
            public long Observed { get; set; }
        }

        private sealed class StepProbe
        {
            public string Id { get; set; } = string.Empty;
            public double Ms { get; set; }
        }
    }
}
#endif
