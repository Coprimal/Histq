#if HISTQ_QA
// QA builds `-HistqAI test|load-models|save-key|custom-key-origin` (M9 task 6.4; the Mac's Settings › AI seams, AISettings.swift and
// AIStub.swift at ee39bcc): Settings › AI's Test Connection, Load models and Save on the AI stub, through the pane's own
// handlers, written to `<stateDir>\Probes\ai.json` and graded by `windows/scripts/qa-data.sh check-ai`. Windows-only:
// the probe file, the `refused` probe and the request counts (the Mac's evidence is ai.log alone, which the stub and the
// pane write here too).
using System.Diagnostics;
using System.Text.Json;
using Histq.App.AI;
using Histq.App.Settings;
using Histq.App.Shell;
using Histq.App.Support;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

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
    /// (all 0) and exit 2. A hook of a later phase (<c>generate</c>, <c>explain</c>, ...) with the stub on is left to its
    /// button's seam: no probe here. Never a key: texts are the pane's own (the provider's error text is redacted and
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
            _file = Path.Combine(paths.Root, "Probes", "ai.json");
            string? hook = QaAIFlags.Hook;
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
#endif
