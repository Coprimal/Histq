#if HISTQ_QA
// QA builds `-HistqWelcomeProbe all` (M12 task 5.4, gate W1): the Welcome tab's option cards with their frame times, a
// clone from the `-HistqWelcomeCloneURL` URL into a fresh folder of the state folder (opened in the Welcome tab), a
// clone that a tab switch interrupts, a clone of the GitHub stub's first listed repository and Init's created, kept and
// refused folders. Written to `<stateDir>\Probes\welcome.json` and graded by `windows/scripts/qa-data.sh check-welcome`.
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Welcome;
using Histq.Core;
using Histq.Platform.SystemServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Media;

namespace Histq.App
{
    /// <summary>
    /// <c>-HistqWelcomeProbe all</c> (M12 task 5.4, gate W1; QA builds, alone): refused (exit 2) without
    /// <c>-HistqStateDir</c>, without <c>-HistqWelcomeCloneURL &lt;url&gt;</c>, with a <c>-HistqWelcomeFolderName</c>
    /// that is not 1-40 letters, digits, <c>-</c> or <c>_</c> (default <c>w1-clone</c>), or with another mode. Runs on
    /// the front window, in this order, each step on a Welcome tab of its own (made with
    /// <see cref="WindowTabs.OpenTab"/> when the launch's selected tab is not one):
    /// <list type="number">
    /// <item>options: Open, Clone and Init picked in turn through the options list's selection (the click's
    /// handler): whether the card showed in the call (the others collapsed), the call's ms, whether it still showed at
    /// the next frame and that frame's ms, and its height once laid out.</item>
    /// <item>url: the form as the Welcome flags filled it (URL from <c>-HistqWelcomeCloneURL</c>), filled again with a
    /// fresh location <c>&lt;stateDir&gt;\welcome</c> and the <c>-HistqWelcomeFolderName</c> name, Clone pressed
    /// through the page's button: the outcome kind, the ms to it, that this Welcome tab now holds the clone (its name
    /// relative to the state folder), its HEAD branch and commit count (the app's git, no global or system
    /// config).</item>
    /// <item>switch: a second clone (the same URL, the name with <c>-switch</c>) on a new Welcome tab, the url step's
    /// tab selected right after Clone and this one again after two frames: whether the clone ran on (two frames
    /// after the switch still running, or already cloned), the outcome, that it opened in its own tab and the other tab kept
    /// its repo.</item>
    /// <item>stub (with <c>-HistqGitHubStub YES</c>; else recorded as not enabled): a Welcome tab made with
    /// <see cref="WelcomeState.QaSource"/> <c>github</c>, its list loaded, filled with
    /// <c>-HistqWelcomeRepoQuery</c> when given, the first listed repository picked (the stub's local bare repositories
    /// under <see cref="GitHubStub.HostedClones"/>), the location set (the name with <c>-stub</c>), Clone pressed: the
    /// outcome and the tab. A listed link that is not https on the account's host: picked when the list has one (the
    /// pick refused); the stub lists none, so this is recorded as a count (INFO).</item>
    /// <item>init: on a new Welcome tab, <see cref="WelcomeState.InitAsync"/> on a UNC path <c>\\server\share\x</c>
    /// (never touched on disk here) and on <c>C:\</c>: refused, the reason as an id, refused before git ran (Core's
    /// fixed refusal words, not git's), and whether the message shown holds a path; then on a new empty folder and (on
    /// another new Welcome tab) on a folder holding <c>keep.txt</c>: the repo created, opened in that tab, and
    /// <c>keep.txt</c>'s bytes unchanged with no other entry but <c>.git</c>.</item>
    /// </list>
    /// Records ids, booleans, counts, timings and names relative to the state folder only (no path, no URL, no message
    /// text). Exit 0 when every step ran, 1 when a step could not run (its id in <c>failedSteps</c>), 3 on the
    /// watchdog.
    /// </summary>
    internal sealed class QaWelcomeRun
    {
        private const string Flag = "-HistqWelcomeProbe";
        private const string All = "all";
        private const string DefaultFolderName = "w1-clone";
        private const string ParentFolder = "welcome";
        private const string InitFolder = "welcome-init";
        private const string UncPath = @"\\server\share\x";
        private const string DriveRoot = @"C:\";
        private const string KeepName = "keep.txt";

        /// <summary><c>keep.txt</c>'s bytes (CRLF, a fixed probe text).</summary>
        private static readonly byte[] KeepBytes = "Histq W1 keep file\r\nline 2\r\n"u8.ToArray();

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(8);
        private static readonly TimeSpan PageLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan CloneLimit = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan OpenLimit = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan ListLimit = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan FilterLimit = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan FrameLimit = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan GitLimit = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);

        private readonly WelcomeProbe _result = new();
        private readonly Lock _gate = new();
        private readonly string _mode;
        private string _file = string.Empty;
        private string _root = string.Empty;
        private string _step = "load";
        private int _finished;

        private QaWelcomeRun(string mode) => _mode = mode;

        /// <summary>The run of <paramref name="arguments"/>; null without <c>-HistqWelcomeProbe</c>.</summary>
        public static QaWelcomeRun? Read(IReadOnlyList<string> arguments) =>
            new LaunchFlags(arguments).String(Flag) is { } mode ? new QaWelcomeRun(mode) : null;

        /// <summary>Runs once <paramref name="ready"/> (never faulting) ends. UI thread.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            _file = Path.Combine(paths.Root, "Probes", "welcome.json");
            _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.Root));
            _result.Mode = _mode == All ? _mode : null;
            _result.Launch = new LaunchProbe
            {
                UrlScheme = Scheme(WelcomeState.QaCloneUrl),
                FolderName = ValidName(WelcomeState.QaFolderName) ? WelcomeState.QaFolderName : null,
                SourceFlag = WelcomeState.QaSource is null ? null : SourceKind(WelcomeState.QaSource),
                RepoQueryGiven = WelcomeState.QaRepoQuery is not null,
                GitHubStub = GitHubStub.IsEnabled,
            };
            string? refusal = !paths.IsStateDirMode
                ? $"{StatePaths.StateDirFlag} <dir> is required: the clones and Inits go into the state folder"
                : _mode != All
                    ? $"{Flag} takes {All}"
                    : WelcomeState.QaCloneUrl is null
                        ? "-HistqWelcomeCloneURL <url> is required"
                        : WelcomeState.QaFolderName is { } name && !ValidName(name)
                            ? "-HistqWelcomeFolderName must be 1-40 letters, digits, - or _"
                            : null;
            if (refusal is not null)
            {
                _ = RefuseAsync(ready, refusal);
                return;
            }

            _ = Task.Delay(Watchdog).ContinueWith(
                _ => Finish($"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes", 3, "watchdog"),
                TaskScheduler.Default);
            Application.Current.UnhandledException += (_, e) => Finish(e.Exception.GetType().Name, 1, "crash");
            _ = RunAsync(windows, ready);
        }

        private async Task RefuseAsync(Task ready, string reason)
        {
            await ready;
            lock (_gate)
            {
                _result.Refused = true;
                _result.Refusal = reason;
            }

            await Task.Run(() => Finish(reason, 2, "refused"));
        }

        private async Task RunAsync(WindowManager windows, Task ready)
        {
            // Resumes on the UI thread, as every await below.
            await ready;
            await windows.QaSettleAsync(PageLimit);
            string name = WelcomeState.QaFolderName ?? DefaultFolderName;
            string parent = Path.Combine(_root, ParentFolder);
            MainWindow? window = windows.Windows.Count > 0 ? windows.Windows[0] : null;
            if (window is null)
            {
                Failed("window", "no window is open");
            }
            else
            {
                Guid? urlTab = null;
                await StepAsync("folders", () =>
                {
                    Directory.CreateDirectory(parent);
                    Directory.CreateDirectory(Path.Combine(_root, InitFolder));
                    return Task.CompletedTask;
                });
                await StepAsync("options", async () => _result.Options = await OptionsAsync(window));
                await StepAsync("url", async () =>
                {
                    (_result.Url, urlTab) = await UrlCloneAsync(windows, window, parent, name);
                });
                await StepAsync("switch", async () =>
                    _result.Switch = await SwitchCloneAsync(windows, window, parent, name + "-switch", urlTab));
                await StepAsync("stub", async () => _result.Stub = await StubCloneAsync(windows, window, parent, name));
                await StepAsync("init", async () => _result.Init = await InitAsync(windows, window));
            }

            string? failure;
            lock (_gate)
                failure = _result.FailedSteps.Count == 0 ? null : "steps failed: " + string.Join(", ", _result.FailedSteps);
            windows.QaQuit();
            await Task.Run(() => Finish(failure, failure is null ? 0 : 1, "finished"));
        }

        /// <summary>Runs one step; a throw is recorded (its id and a fixed text or the exception's type) and the run
        /// goes on with the next step.</summary>
        private async Task StepAsync(string step, Func<Task> run)
        {
            _step = step;
            try
            {
                await run();
                lock (_gate)
                    _result.Stages.Add(step);
            }
            catch (Exception error)
            {
                Failed(step, error is StepFailed ? error.Message : error.GetType().Name);
            }
        }

        private void Failed(string step, string reason)
        {
            lock (_gate)
            {
                _result.FailedSteps.Add(step);
                _result.Errors.Add($"{step}: {reason}");
            }
        }

        // 1. Options.

        private static async Task<List<OptionProbe>> OptionsAsync(MainWindow window)
        {
            (_, WelcomePage page) = await WelcomeTabAsync(window, reuseSelected: true);
            await QaTabProbes.FramesAsync(2);
            var options = new List<OptionProbe>();
            foreach (WelcomeOption option in new[] { WelcomeOption.Open, WelcomeOption.Clone, WelcomeOption.Init })
            {
                bool changed = page.QaShownOption != option;
                long start = Stopwatch.GetTimestamp();
                Task<(double? Ms, bool Shown)> frame = FrameCheckAsync(start, () => page.QaCardShown(option));
                page.QaPick(option);
                double callMs = Ms(start);
                bool shownInCall = page.QaCardShown(option);
                bool othersHidden = page.QaOthersHidden(option);
                (double? frameMs, bool shownAtFrame) = await frame;
                await QaTabProbes.FramesAsync(2);
                options.Add(new OptionProbe
                {
                    Option = Id(option),
                    Changed = changed,
                    ShownInCall = shownInCall,
                    OthersHidden = othersHidden,
                    CallMs = callMs,
                    FrameMs = frameMs,
                    ShownAtFrame = shownAtFrame,
                    LaidOut = page.QaCardHeight(option) > 0,
                });
            }

            // The clone steps press the Clone card's button.
            page.QaPick(WelcomeOption.Clone);
            return options;
        }

        // 2. A clone from the URL into this Welcome tab.

        private async Task<(UrlProbe, Guid)> UrlCloneAsync(
            WindowManager windows, MainWindow window, string parent, string name)
        {
            (Guid tab, WelcomePage page) = await WelcomeTabAsync(window, reuseSelected: true);
            WelcomeState state = window.WelcomeFor(tab);
            CloneFormView form = state.Form;
            var probe = new UrlProbe
            {
                UrlFromFlag = string.Equals(form.QaUrlText, WelcomeState.QaCloneUrl, StringComparison.Ordinal),
                UrlScheme = Scheme(WelcomeState.QaCloneUrl),
            };
            page.QaPick(WelcomeOption.Clone);
            form.QaFill(WelcomeState.QaCloneUrl!, parent, name, true);
            string folder = Path.Combine(parent, name);
            CloneRun run = await CloneAsync(window, tab, page, form, folder);
            probe.CanStart = run.CanStart;
            probe.CanStartMs = run.CanStartMs;
            probe.Started = run.Started;
            probe.Outcome = run.Outcome;
            probe.ElapsedMs = run.ElapsedMs;
            probe.TabHoldsRepo = run.TabHoldsRepo;
            probe.Repo = run.Repo;
            probe.WelcomeTabs = window.Tabs.Tabs.Count(each => each.Path is null);
            if (run.TabHoldsRepo)
                (probe.HeadBranch, probe.CommitCount, probe.FactsError) = await RepoFactsAsync(windows, folder);
            return (probe, tab);
        }

        // 3. A clone that a tab switch interrupts.

        private async Task<SwitchProbe> SwitchCloneAsync(
            WindowManager windows, MainWindow window, string parent, string name, Guid? other)
        {
            var probe = new SwitchProbe();
            if (other is not { } otherId || window.Tabs.Tabs.FirstOrDefault(each => each.Id == otherId) is not
                { Path: { } otherPath })
            {
                throw new StepFailed("the url step's tab has no repo to switch to");
            }

            (Guid tab, WelcomePage page) = await WelcomeTabAsync(window, reuseSelected: false);
            WelcomeState state = window.WelcomeFor(tab);
            CloneFormView form = state.Form;
            page.QaPick(WelcomeOption.Clone);
            form.QaFill(WelcomeState.QaCloneUrl!, parent, name, true);
            string folder = Path.Combine(parent, name);
            long ready = Stopwatch.GetTimestamp();
            if (!await WaitAsync(() => page.QaCloneEnabled, StartLimit))
                throw new StepFailed("Clone never turned on");
            probe.CanStartMs = Ms(ready);

            long start = Stopwatch.GetTimestamp();
            probe.Started = page.QaPressClone();
            // The press's Click may come on a later turn: the switch waits for the clone to start (no wait when it
            // did in the press).
            if (!probe.Started || !await WaitAsync(() => form.IsBusy || form.QaOutcome is not null, StartLimit))
                throw new StepFailed("the clone did not start");
            probe.CloningAtPress = form.IsBusy;

            // Away at once, then back after two frames.
            window.Apply(model => model.SelectTab(otherId));
            probe.SwitchedAway = window.Tabs.SelectedTabId == otherId;
            probe.PageUnmounted = window.QaContentHost.QaWelcomePage(tab) is null;
            probe.CloningAfterSwitch = form.IsBusy;
            await QaTabProbes.FramesAsync(2);
            // Read after the frames: a clone the unmount stopped in its folder check is no longer busy by then.
            probe.OutcomeBeforeBack = form.QaOutcome is not null;
            probe.KeptRunning = form.IsBusy || form.QaOutcome is "Cloned";
            probe.CloningAway = form.IsBusy;
            window.Apply(model => model.SelectTab(tab));
            probe.SwitchedBack = window.Tabs.SelectedTabId == tab;
            probe.CloningAfterBack = form.IsBusy;
            WelcomePage? back = window.QaContentHost.QaWelcomePage(tab);
            probe.PageRemounted = back is not null;
            probe.SameFormShown = back is not null && ReferenceEquals(back.QaForm, form);

            probe.Outcome = await OutcomeAsync(form);
            probe.ElapsedMs = Ms(start);
            probe.TabHoldsRepo = await HoldsAsync(window, tab, folder);
            probe.Repo = Relative(TabPath(window, tab));
            probe.OtherTabKept = TabPath(window, otherId) is { } kept
                && PathFlavor.Host.KeysEqual(PathFlavor.Host.Standardized(kept), PathFlavor.Host.Standardized(otherPath));
            if (probe.TabHoldsRepo)
                (probe.HeadBranch, probe.CommitCount, _) = await RepoFactsAsync(windows, folder);
            return probe;
        }

        // 4. A clone of the GitHub stub's first listed repository.

        private async Task<StubProbe> StubCloneAsync(WindowManager windows, MainWindow window, string parent, string name)
        {
            var probe = new StubProbe { Enabled = GitHubStub.IsEnabled };
            if (!GitHubStub.IsEnabled)
                return probe;

            // The new tab's form is made with the GitHub source (WelcomeState.NewForm reads it).
            string? source = WelcomeState.QaSource;
            WelcomeState.QaSource = "github";
            Guid tab;
            WelcomePage page;
            try
            {
                (tab, page) = await WelcomeTabAsync(window, reuseSelected: false);
            }
            finally
            {
                WelcomeState.QaSource = source;
            }

            CloneFormView form = window.WelcomeFor(tab).Form;
            page.QaPick(WelcomeOption.Clone);
            probe.SourceGitHub = form.QaIsGitHubSource;
            long listStart = Stopwatch.GetTimestamp();
            probe.ListLoaded = await WaitAsync(() => form.QaListLoaded, ListLimit);
            probe.ListMs = Ms(listStart);
            probe.ListState = form.QaListState;
            if (!probe.ListLoaded)
                return probe;
            IReadOnlyList<HostedCloneRepository> listed = form.QaListed;
            HostingAccount? account = form.QaListAccount;
            probe.Listed = listed.Count;
            probe.ListedNonHttps = account is null
                ? 0
                : listed.Count(repo => CloneRepos.CloneRefusal(repo.CloneURL, account) is not null);
            probe.RuleRefusesNonHttps = account is not null
                && CloneRepos.CloneRefusal("http://github.com/stub/stub.git", account) is not null;

            // The list's first rows (owner headers between), then the search when given.
            await WaitAsync(() => form.QaShownRepos.Count > 0, FilterLimit);
            if (WelcomeState.QaRepoQuery is { } query)
            {
                object? before = form.QaItems;
                form.QaSearch(query);
                await WaitAsync(() => !ReferenceEquals(form.QaItems, before), FilterLimit);
            }

            IReadOnlyList<HostedCloneRepository> shown = form.QaShownRepos;
            probe.Shown = shown.Count;

            // A listed link that is not https on the account's host: its pick is refused (the stub lists none).
            if (account is not null
                && shown.FirstOrDefault(repo => CloneRepos.CloneRefusal(repo.CloneURL, account) is not null) is { } bad)
            {
                form.QaPickRepo(bad);
                probe.NonHttpsPickRefused = form.QaPickedId != bad.Id && form.QaListedRefusal(bad) is not null;
            }

            HostedCloneRepository? first = shown.FirstOrDefault(repo =>
                account is null || CloneRepos.CloneRefusal(repo.CloneURL, account) is null);
            if (first is null)
                return probe;
            probe.Picked = DisplayText.Sanitize(first.FullName, 100);
            probe.PickedIsHosted = first.CloneURL.StartsWith(GitHubStub.HostedClones + @"\", StringComparison.Ordinal);
            form.QaPickRepo(first);
            probe.PickTaken = form.QaPickedId == first.Id;
            string folderName = name + "-stub";
            form.QaSetLocation(parent, folderName);
            string folder = Path.Combine(parent, folderName);
            CloneRun run = await CloneAsync(window, tab, page, form, folder);
            probe.CanStart = run.CanStart;
            probe.Started = run.Started;
            probe.Outcome = run.Outcome;
            probe.ElapsedMs = run.ElapsedMs;
            probe.TabHoldsRepo = run.TabHoldsRepo;
            probe.Repo = run.Repo;
            if (run.TabHoldsRepo)
                (probe.HeadBranch, probe.CommitCount, _) = await RepoFactsAsync(windows, folder);
            return probe;
        }

        // 5. Init.

        private async Task<List<InitProbe>> InitAsync(WindowManager windows, MainWindow window)
        {
            var cases = new List<InitProbe>();
            (Guid tab, WelcomePage page) = await WelcomeTabAsync(window, reuseSelected: false);
            page.QaPick(WelcomeOption.Init);

            // The refusals first: a refused Init leaves the tab a Welcome tab.
            cases.Add(await RefusedAsync(window, tab, "unc", UncPath));
            cases.Add(await RefusedAsync(window, tab, "driveRoot", DriveRoot));

            string empty = Path.Combine(_root, InitFolder, "empty-repo");
            Directory.CreateDirectory(empty);
            cases.Add(await CreatedAsync(windows, window, tab, "empty", empty, keep: false));

            (Guid second, WelcomePage secondPage) = await WelcomeTabAsync(window, reuseSelected: false);
            secondPage.QaPick(WelcomeOption.Init);
            string withFile = Path.Combine(_root, InitFolder, "with-file");
            Directory.CreateDirectory(withFile);
            await File.WriteAllBytesAsync(Path.Combine(withFile, KeepName), KeepBytes);
            cases.Add(await CreatedAsync(windows, window, second, "withFile", withFile, keep: true));
            return cases;
        }

        /// <summary>An Init the Welcome state refuses: nothing on disk is read here (a UNC path is never
        /// probed).</summary>
        private static async Task<InitProbe> RefusedAsync(MainWindow window, Guid tab, string id, string folder)
        {
            WelcomeState state = window.WelcomeFor(tab);
            long start = Stopwatch.GetTimestamp();
            await state.InitAsync(folder);
            var probe = new InitProbe { Case = id, Ms = Ms(start), Ran = true };
            string? error = state.InitError;
            probe.Refused = error is not null;
            probe.Reason = Reason(error);
            probe.RefusedBeforeGit = error is not null
                && error.StartsWith("This folder cannot become a repository", StringComparison.Ordinal);
            probe.MessageHasPath = error is not null && HasPath(error, folder);
            probe.TabKeptWelcome = TabPath(window, tab) is null
                && window.Tabs.Tabs.Any(each => each.Id == tab);
            probe.Opened = TabPath(window, tab) is not null;
            return probe;
        }

        /// <summary>An Init in <paramref name="folder"/> (made here, under the state folder): the repo created, opened
        /// in the tab, and with <paramref name="keep"/> keep.txt's bytes unchanged.</summary>
        private async Task<InitProbe> CreatedAsync(
            WindowManager windows, MainWindow window, Guid tab, string id, string folder, bool keep)
        {
            WelcomeState state = window.WelcomeFor(tab);
            long start = Stopwatch.GetTimestamp();
            await state.InitAsync(folder);
            var probe = new InitProbe { Case = id, Ms = Ms(start), Ran = true };
            string? error = state.InitError;
            probe.Refused = error is not null;
            probe.Reason = Reason(error);
            probe.MessageHasPath = error is not null && HasPath(error, folder);
            probe.Opened = await HoldsAsync(window, tab, folder);
            probe.TabKeptWelcome = TabPath(window, tab) is null;
            probe.Repo = Relative(TabPath(window, tab));
            (probe.Created, probe.Entries, probe.FileKept) = await Task.Run(() =>
            {
                bool created = Directory.Exists(Path.Combine(folder, ".git"));
                int entries = Directory.EnumerateFileSystemEntries(folder).Count();
                bool? kept = keep
                    ? File.Exists(Path.Combine(folder, KeepName))
                      && File.ReadAllBytes(Path.Combine(folder, KeepName)).AsSpan().SequenceEqual(KeepBytes)
                    : null;
                return (created, entries, kept);
            });
            if (probe.Created == true)
                (probe.HeadBranch, _, probe.FactsError) = await RepoFactsAsync(windows, folder, count: false);
            return probe;
        }

        /// <summary>The Init's failure as an id (never its text).</summary>
        private static string? Reason(string? error) => error switch
        {
            null => null,
            _ when error.Contains("network and device paths", StringComparison.Ordinal) => "network",
            _ when error.Contains("root of a drive", StringComparison.Ordinal) => "driveRoot",
            _ when error.Contains("not a full path", StringComparison.Ordinal) => "notFullPath",
            _ when error.Contains("your user folder", StringComparison.Ordinal) => "userFolder",
            _ when error.Contains("parent folder must exist", StringComparison.Ordinal) => "parentMissing",
            _ when error.StartsWith("git init failed", StringComparison.Ordinal) => "gitFailed",
            _ when error.StartsWith("No usable git", StringComparison.Ordinal) => "noGit",
            _ => "other",
        };

        /// <summary>The shown message names a path: a separator, a drive or the folder's own text.</summary>
        private static bool HasPath(string message, string folder) =>
            message.Contains('\\', StringComparison.Ordinal) || message.Contains(":/", StringComparison.Ordinal)
            || message.Contains(Path.TrimEndingDirectorySeparator(folder), StringComparison.OrdinalIgnoreCase)
            || message.Contains("server", StringComparison.OrdinalIgnoreCase);

        // Shared.

        /// <summary>A Welcome tab of <paramref name="window"/> with its page mounted: the selected tab when it is one
        /// and <paramref name="reuseSelected"/>, else a new one (selected).</summary>
        private static async Task<(Guid, WelcomePage)> WelcomeTabAsync(MainWindow window, bool reuseSelected)
        {
            bool welcome = window.Tabs.SelectedTabId is { } selected
                && window.Tabs.Tabs.FirstOrDefault(each => each.Id == selected) is { Path: null, IsDemo: false };
            if (!reuseSelected || !welcome)
                window.Apply(model => model.OpenTab(null));
            Guid tab = window.Tabs.SelectedTabId ?? throw new StepFailed("no tab is selected");
            long start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(start) < PageLimit)
            {
                if (window.QaContentHost.QaWelcomePage(tab) is { IsLoaded: true } page)
                    return (tab, page);
                await Task.Delay(Poll);
            }

            throw new StepFailed("the Welcome page did not load");
        }

        /// <summary>Clone pressed on the page once it can start, then the outcome and the tab.</summary>
        private async Task<CloneRun> CloneAsync(
            MainWindow window, Guid tab, WelcomePage page, CloneFormView form, string folder)
        {
            var run = new CloneRun();
            long ready = Stopwatch.GetTimestamp();
            run.CanStart = await WaitAsync(() => page.QaCloneEnabled, StartLimit);
            run.CanStartMs = Ms(ready);
            if (!run.CanStart)
                throw new StepFailed("Clone never turned on");
            long start = Stopwatch.GetTimestamp();
            run.Started = page.QaPressClone();
            if (!run.Started)
                throw new StepFailed("Clone was not pressed");
            run.Outcome = await OutcomeAsync(form);
            run.ElapsedMs = Ms(start);
            run.TabHoldsRepo = await HoldsAsync(window, tab, folder);
            run.Repo = Relative(TabPath(window, tab));
            return run;
        }

        /// <summary>The form's outcome kind once its clone ended (at most <see cref="CloneLimit"/>); "timeout"
        /// otherwise.</summary>
        private static async Task<string> OutcomeAsync(CloneFormView form)
        {
            await WaitAsync(() => form.QaOutcome is not null, CloneLimit);
            return form.QaOutcome ?? "timeout";
        }

        /// <summary>Tab <paramref name="tab"/> holds <paramref name="folder"/> (polled: the open runs on its own
        /// turn).</summary>
        private static Task<bool> HoldsAsync(MainWindow window, Guid tab, string folder) => WaitAsync(
            () => TabPath(window, tab) is { } path
                  && PathFlavor.Host.KeysEqual(PathFlavor.Host.Standardized(path), PathFlavor.Host.Standardized(folder)),
            OpenLimit);

        private static string? TabPath(MainWindow window, Guid tab) =>
            window.Tabs.Tabs.FirstOrDefault(each => each.Id == tab)?.Path;

        /// <summary><paramref name="path"/> relative to the state folder with <c>/</c>; "outside" for a path elsewhere,
        /// null for none.</summary>
        private string? Relative(string? path)
        {
            if (path is null)
                return null;
            string full = Path.TrimEndingDirectorySeparator(path);
            string root = _root + Path.DirectorySeparatorChar;
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                ? full[root.Length..].Replace(Path.DirectorySeparatorChar, '/')
                : "outside";
        }

        /// <summary>HEAD's branch and (with <paramref name="count"/>) its commit count in <paramref name="repo"/>, with
        /// the app's git, no global or system config and no optional locks; a failure as its kind.</summary>
        private static async Task<(string? Head, int? Count, string? Error)> RepoFactsAsync(
            WindowManager windows, string repo, bool count = true)
        {
            Preferences preferences = windows.Preferences;
            try
            {
                return await Task.Run(async () =>
                {
                    GitExecutable git = await GitWarmup.GitAsync(preferences.Get<string>(PrefKey.GitPath))
                        .ConfigureAwait(false);
                    Action<Process>? join = null;
                    try
                    {
                        join = ChildProcessJob.Shared.Assign;
                    }
                    catch (Win32Exception)
                    {
                        // Runs outside the app's job.
                    }

                    var runner = new GitRunner(git.ExecutablePath, join);
                    Dictionary<string, string> env = FactEnvironment(git.ExecutablePath);
                    GitResult head = await runner.RunAsync(
                        ["symbolic-ref", "--short", "-q", "HEAD"], repo, env, timeout: GitLimit, allowedExitCodes: [0, 1])
                        .ConfigureAwait(false);
                    string? branch = head.ExitCode == 0 ? DisplayText.Sanitize(head.Text.Trim(), 100) : null;
                    int? commits = null;
                    if (count)
                    {
                        GitResult revs = await runner.RunAsync(["rev-list", "--count", "HEAD"], repo, env,
                            timeout: GitLimit).ConfigureAwait(false);
                        commits = int.TryParse(revs.Text.Trim(), out int n) ? n : null;
                    }

                    return (branch, commits, (string?)null);
                });
            }
            catch (GitError error)
            {
                return (null, null, $"GitError:{error.Kind}");
            }
            catch (GitExecutableError error)
            {
                return (null, null, $"GitExecutableError:{error.Kind}");
            }
            catch (Exception error)
            {
                return (null, null, error.GetType().Name);
            }
        }

        /// <summary>The app's base environment for <paramref name="git"/> without any inherited git variable, with no
        /// global or system config, no optional locks and no prompt.</summary>
        private static Dictionary<string, string> FactEnvironment(string git)
        {
            var env = new Dictionary<string, string>(GitRunner.EnvironmentKeyComparer);
            foreach ((string key, string value) in GitInvocation.BaseEnvironment(gitExecutable: git))
            {
                if (!key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(key, "XDG_CONFIG_HOME", StringComparison.OrdinalIgnoreCase))
                    env[key] = value;
            }

            env["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
            env["GIT_CONFIG_NOSYSTEM"] = "1";
            env["GIT_OPTIONAL_LOCKS"] = "0";
            env["GIT_TERMINAL_PROMPT"] = "0";
            env["LC_ALL"] = "C";
            return env;
        }

        /// <summary>Polls <paramref name="condition"/> (UI thread) until it holds or <paramref name="limit"/>
        /// passed.</summary>
        private static async Task<bool> WaitAsync(Func<bool> condition, TimeSpan limit)
        {
            long start = Stopwatch.GetTimestamp();
            while (!condition())
            {
                if (Stopwatch.GetElapsedTime(start) >= limit)
                    return false;
                await Task.Delay(Poll);
            }

            return true;
        }

        /// <summary>The next frame's ms since <paramref name="start"/> and <paramref name="check"/> read then; null ms
        /// (and false) when no frame came within <see cref="FrameLimit"/>.</summary>
        private static async Task<(double? Ms, bool Shown)> FrameCheckAsync(long start, Func<bool> check)
        {
            var drawn = new TaskCompletionSource<(double, bool)>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<object>? handler = null;
            handler = (_, _) =>
            {
                CompositionTarget.Rendering -= handler;
                drawn.TrySetResult((Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 1), check()));
            };
            CompositionTarget.Rendering += handler;
            Task first = await Task.WhenAny(drawn.Task, Task.Delay(FrameLimit));
            if (first == drawn.Task)
                return await drawn.Task;
            CompositionTarget.Rendering -= handler;
            return (null, false);
        }

        private static bool ValidName(string? name) =>
            name is { Length: > 0 and <= 40 } && name[0] != '-'
            && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

        /// <summary>The URL's scheme as an id (never the URL).</summary>
        private static string? Scheme(string? url) => url switch
        {
            null => null,
            _ when url.StartsWith("file://", StringComparison.OrdinalIgnoreCase) => "file",
            _ when url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) => "https",
            _ when url.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase) => "ssh",
            _ => "other",
        };

        private static string SourceKind(string source) =>
            string.Equals(source, "github", StringComparison.Ordinal) ? "github" : "other";

        private static string Id(WelcomeOption option) => option switch
        {
            WelcomeOption.Open => "open",
            WelcomeOption.Clone => "clone",
            _ => "init",
        };

        private static double Ms(long from) => Math.Round(Stopwatch.GetElapsedTime(from).TotalMilliseconds, 1);

        /// <summary>Writes welcome.json, then exits with <paramref name="code"/>; only the first call (any thread). A
        /// failed write is only traced: the exit code still tells.</summary>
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
                    _result.FailedStep = code == 3 ? _step : _result.FailedSteps.FirstOrDefault();
                    Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                    File.WriteAllText(_file, JsonSerializer.Serialize(_result, QaFlags.JsonOptions));
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException
                                                or InvalidOperationException)
            {
                Trace.WriteLine($"Histq: {Path.GetFileName(_file)} not written: {failure.GetType().Name}");
            }

            Environment.Exit(code);
        }

        /// <summary>A step that could not run (its message is a fixed text, written to the probe).</summary>
        private sealed class StepFailed(string message) : Exception(message);

        private sealed class CloneRun
        {
            public bool CanStart { get; set; }
            public double CanStartMs { get; set; }
            public bool Started { get; set; }
            public string Outcome { get; set; } = "none";
            public double ElapsedMs { get; set; }
            public bool TabHoldsRepo { get; set; }
            public string? Repo { get; set; }
        }

        private sealed class LaunchProbe
        {
            public string? UrlScheme { get; set; }
            public string? FolderName { get; set; }
            public string? SourceFlag { get; set; }
            public bool RepoQueryGiven { get; set; }
            public bool GitHubStub { get; set; }
        }

        private sealed class OptionProbe
        {
            public string Option { get; set; } = string.Empty;
            public bool Changed { get; set; }
            public bool ShownInCall { get; set; }
            public bool OthersHidden { get; set; }
            public double CallMs { get; set; }
            public double? FrameMs { get; set; }
            public bool ShownAtFrame { get; set; }
            public bool LaidOut { get; set; }
        }

        private sealed class UrlProbe
        {
            public bool UrlFromFlag { get; set; }
            public string? UrlScheme { get; set; }
            public bool CanStart { get; set; }
            public double CanStartMs { get; set; }
            public bool Started { get; set; }
            public string Outcome { get; set; } = "none";
            public double ElapsedMs { get; set; }
            public bool TabHoldsRepo { get; set; }
            public string? Repo { get; set; }
            public int WelcomeTabs { get; set; }
            public string? HeadBranch { get; set; }
            public int? CommitCount { get; set; }
            public string? FactsError { get; set; }
        }

        private sealed class SwitchProbe
        {
            public double CanStartMs { get; set; }
            public bool Started { get; set; }
            public bool CloningAtPress { get; set; }
            public bool SwitchedAway { get; set; }
            public bool PageUnmounted { get; set; }
            public bool CloningAfterSwitch { get; set; }
            public bool OutcomeBeforeBack { get; set; }
            public bool KeptRunning { get; set; }
            public bool CloningAway { get; set; }
            public bool SwitchedBack { get; set; }
            public bool CloningAfterBack { get; set; }
            public bool PageRemounted { get; set; }
            public bool SameFormShown { get; set; }
            public string Outcome { get; set; } = "none";
            public double ElapsedMs { get; set; }
            public bool TabHoldsRepo { get; set; }
            public string? Repo { get; set; }
            public bool OtherTabKept { get; set; }
            public string? HeadBranch { get; set; }
            public int? CommitCount { get; set; }
        }

        private sealed class StubProbe
        {
            public bool Enabled { get; set; }
            public bool SourceGitHub { get; set; }
            public bool ListLoaded { get; set; }
            public double ListMs { get; set; }
            public string? ListState { get; set; }
            public int Listed { get; set; }
            public int Shown { get; set; }
            public int ListedNonHttps { get; set; }
            public bool? NonHttpsPickRefused { get; set; }
            public bool RuleRefusesNonHttps { get; set; }
            public string? Picked { get; set; }
            public bool PickedIsHosted { get; set; }
            public bool PickTaken { get; set; }
            public bool CanStart { get; set; }
            public bool Started { get; set; }
            public string Outcome { get; set; } = "none";
            public double ElapsedMs { get; set; }
            public bool TabHoldsRepo { get; set; }
            public string? Repo { get; set; }
            public string? HeadBranch { get; set; }
            public int? CommitCount { get; set; }
        }

        private sealed class InitProbe
        {
            public string Case { get; set; } = string.Empty;
            public bool Ran { get; set; }
            public double Ms { get; set; }
            public bool Refused { get; set; }
            public string? Reason { get; set; }
            public bool? RefusedBeforeGit { get; set; }
            public bool MessageHasPath { get; set; }
            public bool TabKeptWelcome { get; set; }
            public bool Opened { get; set; }
            public string? Repo { get; set; }
            public bool? Created { get; set; }
            public int? Entries { get; set; }
            public bool? FileKept { get; set; }
            public string? HeadBranch { get; set; }
            public string? FactsError { get; set; }
        }

        private sealed class WelcomeProbe
        {
            public string? Mode { get; set; }
            public bool Refused { get; set; }
            public string? Refusal { get; set; }
            public bool? Ok { get; set; }
            public string? Error { get; set; }
            public int? Exit { get; set; }
            public string? EndedBy { get; set; }
            public string? FailedStep { get; set; }
            public List<string> FailedSteps { get; set; } = [];
            public List<string> Errors { get; set; } = [];
            public List<string> Stages { get; set; } = [];
            public LaunchProbe? Launch { get; set; }
            public List<OptionProbe>? Options { get; set; }
            public UrlProbe? Url { get; set; }
            public SwitchProbe? Switch { get; set; }
            public StubProbe? Stub { get; set; }
            public List<InitProbe>? Init { get; set; }
        }
    }
}

namespace Histq.App.Welcome
{
    /// <summary>What <see cref="QaWelcomeRun"/> picks, presses and reads on the Welcome page.</summary>
    public sealed partial class WelcomePage
    {
        /// <summary>The option shown now.</summary>
        internal WelcomeOption QaShownOption => _state.Option;

        /// <summary>The clone form the Clone card shows; null once the page closed.</summary>
        internal CloneFormView? QaForm => _form;

        /// <summary>Picks <paramref name="option"/> in the options list as a click does (its selection change runs the
        /// click's handler in this call).</summary>
        internal void QaPick(WelcomeOption option) => OptionsList.SelectedItem = Row(option);

        /// <summary><paramref name="option"/>'s card is visible and its row selected.</summary>
        internal bool QaCardShown(WelcomeOption option) =>
            Card(option).Visibility == Visibility.Visible && ReferenceEquals(OptionsList.SelectedItem, Row(option));

        /// <summary>Every card but <paramref name="option"/>'s is collapsed.</summary>
        internal bool QaOthersHidden(WelcomeOption option) =>
            new[] { WelcomeOption.Open, WelcomeOption.Clone, WelcomeOption.Init }
                .Where(each => each != option)
                .All(each => Card(each).Visibility == Visibility.Collapsed);

        /// <summary><paramref name="option"/>'s card's laid-out height.</summary>
        internal double QaCardHeight(WelcomeOption option) => Card(option).ActualHeight;

        /// <summary>The Clone button shows and can be pressed.</summary>
        internal bool QaCloneEnabled => CloneButton.IsEnabled && CloneButton.Visibility == Visibility.Visible;

        /// <summary>Clone, through its button's automation invoke (the same Click); false when it is off.</summary>
        internal bool QaPressClone()
        {
            if (!QaCloneEnabled)
                return false;
            new ButtonAutomationPeer(CloneButton).Invoke();
            return true;
        }

        private Microsoft.UI.Xaml.Controls.ListViewItem Row(WelcomeOption option) => option switch
        {
            WelcomeOption.Open => OpenOption,
            WelcomeOption.Init => InitOption,
            _ => CloneOption,
        };

        private FrameworkElement Card(WelcomeOption option) => option switch
        {
            WelcomeOption.Open => OpenCard,
            WelcomeOption.Init => InitCard,
            _ => CloneCard,
        };
    }
}

namespace Histq.App.Shell
{
    /// <summary>The Welcome page <see cref="QaWelcomeRun"/> drives.</summary>
    public sealed partial class TabContentHost
    {
        /// <summary>Tab <paramref name="id"/>'s mounted Welcome page; null when none is mounted.</summary>
        internal Welcome.WelcomePage? QaWelcomePage(Guid id) =>
            _mounted.TryGetValue(id, out Mounted? mounted) ? mounted.Element as Welcome.WelcomePage : null;
    }
}

namespace Histq.App.Shell.Dialogs
{
    /// <summary>What <see cref="QaWelcomeRun"/> reads and sets in a Welcome tab's clone form (the GitHub source's
    /// list).</summary>
    internal sealed partial class CloneFormView
    {
        /// <summary>The URL box's text.</summary>
        internal string QaUrlText => _url.Text;

        /// <summary>The form clones from the GitHub source's list.</summary>
        internal bool QaIsGitHubSource => _cloneSource is not null;

        /// <summary>The repository list is loaded.</summary>
        internal bool QaListLoaded => _repoList is RepoList.Loaded;

        /// <summary>The repository list's state as an id (Idle, Loading, Loaded, NotConnected, Failed).</summary>
        internal string QaListState => _repoList.GetType().Name;

        /// <summary>The loaded list's repositories (none before it loaded).</summary>
        internal IReadOnlyList<HostedCloneRepository> QaListed =>
            _repoList is RepoList.Loaded loaded ? loaded.Repos : [];

        /// <summary>The account the loaded list is of; null before it loaded.</summary>
        internal HostingAccount? QaListAccount => (_repoList as RepoList.Loaded)?.Account;

        /// <summary>The list's items as shown now (a new list per filter answer).</summary>
        internal object? QaItems => _repos.ItemsSource;

        /// <summary>The repositories the list shows now, in order (owner headers left out).</summary>
        internal IReadOnlyList<HostedCloneRepository> QaShownRepos =>
            _repos.ItemsSource is IEnumerable<object> items ? [.. items.OfType<HostedCloneRepository>()] : [];

        /// <summary>The search box typed into (its change filters the list).</summary>
        internal void QaSearch(string query) => _search.Text = query;

        /// <summary>Picks <paramref name="repo"/> in the list as a click does (its selection change runs the pick).</summary>
        internal void QaPickRepo(HostedCloneRepository repo) => _repos.SelectedItem = repo;

        /// <summary>The picked repository's id; null for none.</summary>
        internal long? QaPickedId => _selectedRepoId;

        /// <summary>Why the list refuses <paramref name="repo"/> (raw); null when it can be cloned.</summary>
        internal string? QaListedRefusal(HostedCloneRepository repo) => ListedRefusal(repo);

        /// <summary>The location and the folder name, as Choose and typing set them (after a pick, whose URL sets the
        /// name).</summary>
        internal void QaSetLocation(string parent, string name)
        {
            SetParent(parent);
            _name.Text = name;
        }
    }
}
#endif
