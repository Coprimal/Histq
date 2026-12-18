#if HISTQ_QA
// QA builds `-HistqUpdateProbe all` (M13 task 3.3, gate U0): the updater's UI. With `-HistqFakeUpdate` (a fake Ready
// "9.9.9", no request): the Update button shows, Help reads "Install Update and Relaunch", About shows the Updates
// line, and the button's click is timed. Without it: Help's item is greyed with the off tooltip, the button is hidden
// and no update source exists. Written to `<stateDir>\Probes\update.json` and graded by
// `windows/scripts/qa-data.sh check-update`.
using System.Diagnostics;
using System.Text.Json;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Updates;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Histq.App
{
    /// <summary>
    /// <c>-HistqUpdateProbe all</c> (M13 task 3.3, gate U0; QA builds, alone): refused (exit 2) without
    /// <c>-HistqStateDir</c> or with another mode. Runs on the front window and records <c>fake</c> (whether
    /// <c>-HistqFakeUpdate</c> was given; the fake Ready is set before any window exists, so the button's frame after
    /// Ready is the first frame the probe sees, <c>shownAfterFrame</c>), then in this order:
    /// <list type="number">
    /// <item>launch: the updater's flags (enabled, state, available, the pending version, the Help title, can act, can
    /// check, the status text). A QA build never builds an update source, so <c>enabled</c> is false in both cases.</item>
    /// <item>button: the Update button's wrapper shown at once and after a drawn frame, its tooltip and width.</item>
    /// <item>help: the Help item's title, whether it is enabled and its tooltip, as the app menu sets them as it opens.</item>
    /// <item>about: the About dialog opened, its Updates line's text, closed.</item>
    /// <item>click (only when the button shows): the button invoked through its automation peer, the call's ms and
    /// the ms to the next drawn frame. A QA build has nothing to install, so the app stays up; the real restart is U1.</item>
    /// </list>
    /// Records ids, booleans, texts of this app and timings only. Exit 0 when every step ran, 1 when a step could not
    /// run, 3 on the watchdog.
    /// </summary>
    internal sealed class QaUpdateRun
    {
        private const string Flag = "-HistqUpdateProbe";
        private const string All = "all";
        private const string FakeFlag = "-HistqFakeUpdate";

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan PageLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan DialogLimit = TimeSpan.FromSeconds(5);

        private readonly UpdateProbe _result = new();
        private readonly Lock _gate = new();
        private readonly string _mode;
        private string _file = string.Empty;
        private string _step = "load";
        private int _finished;

        private QaUpdateRun(string mode) => _mode = mode;

        /// <summary>The run of <paramref name="arguments"/>; null without <c>-HistqUpdateProbe</c>.</summary>
        public static QaUpdateRun? Read(IReadOnlyList<string> arguments) =>
            new LaunchFlags(arguments).String(Flag) is { } mode ? new QaUpdateRun(mode) : null;

        /// <summary>Runs once <paramref name="ready"/> (never faulting) ends. UI thread.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            _file = Path.Combine(paths.Root, "Probes", "update.json");
            _result.Mode = _mode == All ? _mode : null;
            _result.Fake = Environment.GetCommandLineArgs().Contains(FakeFlag, StringComparer.Ordinal);
            string? refusal = !paths.IsStateDirMode
                ? $"{StatePaths.StateDirFlag} <dir> is required"
                : _mode != All ? $"{Flag} takes {All}" : null;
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
            MainWindow? window = windows.Windows.Count > 0 ? windows.Windows[0] : null;
            if (window is null || (Application.Current as App)?.Updates is not { } updates)
            {
                Failed("window", "no window or no updater");
            }
            else
            {
                await StepAsync("launch", () => _result.Launch = Launch(updates));
                await StepAsync("button", () => ButtonAsync(window));
                await StepAsync("help", () => _result.Help = Help(window));
                await StepAsync("about", () => AboutAsync(window));
                await StepAsync("click", () => ClickAsync(window));
            }

            string? failure;
            lock (_gate)
                failure = _result.FailedSteps.Count == 0 ? null : "steps failed: " + string.Join(", ", _result.FailedSteps);
            windows.QaQuit();
            await Task.Run(() => Finish(failure, failure is null ? 0 : 1, "finished"));
        }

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

        private Task StepAsync(string step, Action run) => StepAsync(step, () =>
        {
            run();
            return Task.CompletedTask;
        });

        private void Failed(string step, string reason)
        {
            lock (_gate)
            {
                _result.FailedSteps.Add(step);
                _result.Errors.Add($"{step}: {reason}");
            }
        }

        private static LaunchRead Launch(UpdateService updates) => new()
        {
            Enabled = updates.IsEnabled,
            State = updates.State.ToString(),
            Available = updates.UpdateAvailable,
            PendingVersion = updates.PendingVersion,
            MenuTitle = updates.MenuTitle,
            CanAct = updates.CanAct,
            CanCheck = updates.CanCheck,
            StatusText = updates.StatusText,
        };

        private async Task ButtonAsync(MainWindow window)
        {
            Shell.CommandBar bar = window.CommandBar;
            bool atSettle = bar.QaUpdateButton.Shown;
            await QaTabProbes.FramesAsync(1);
            (bool shown, string? tooltip, double width) = bar.QaUpdateButton;
            lock (_gate)
            {
                _result.Button = new ButtonRead
                {
                    ShownAtSettle = atSettle,
                    ShownAfterFrame = shown,
                    Tooltip = tooltip,
                    Width = Math.Round(width, 1),
                };
            }
        }

        private static HelpRead Help(MainWindow window)
        {
            (string text, bool enabled, string? tooltip) = window.QaTitleBar.QaUpdatesItem();
            return new HelpRead { Text = text, Enabled = enabled, Tooltip = tooltip };
        }

        private async Task AboutAsync(MainWindow window)
        {
            XamlRoot root = window.Content.XamlRoot;
            Task open = AboutDialog.OpenAsync(root);
            ContentDialog? dialog = null;
            long start = Stopwatch.GetTimestamp();
            while (dialog is null && Stopwatch.GetElapsedTime(start) < DialogLimit)
            {
                dialog = VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Select(popup => popup.Child)
                    .OfType<ContentDialog>().FirstOrDefault();
                if (dialog is null)
                    await Task.Delay(50);
            }

            if (dialog is null)
                throw new StepFailed("the About dialog did not open");
            string? line = UpdatesLine(dialog.Content);
            dialog.Hide();
            await open;
            lock (_gate)
                _result.About = new AboutRead { Shown = line is not null, Line = line };
        }

        /// <summary>The About dialog's Updates line: the first text that starts with "Updates" or is the off text.</summary>
        private static string? UpdatesLine(object? content) => content switch
        {
            TextBlock { Text: var text } when text.StartsWith("Updates", StringComparison.Ordinal) => text,
            Panel panel => panel.Children.Select(child => UpdatesLine(child)).FirstOrDefault(found => found is not null),
            _ => null,
        };

        private async Task ClickAsync(MainWindow window)
        {
            Button button = window.CommandBar.QaUpdateClickTarget;
            if (!window.CommandBar.QaUpdateButton.Shown)
            {
                lock (_gate)
                    _result.Click = new ClickRead { Invoked = false };
                return;
            }

            IInvokeProvider invoke = (IInvokeProvider?)FrameworkElementAutomationPeer.FromElement(button)
                ?.GetPattern(PatternInterface.Invoke) ?? throw new StepFailed("the button has no invoke pattern");
            long start = Stopwatch.GetTimestamp();
            invoke.Invoke();
            double callMs = Ms(start);
            await QaTabProbes.FramesAsync(1);
            double frameMs = Ms(start);
            lock (_gate)
                _result.Click = new ClickRead { Invoked = true, CallMs = callMs, FrameMs = frameMs };
        }

        private static double Ms(long from) => Math.Round(Stopwatch.GetElapsedTime(from).TotalMilliseconds, 1);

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

        private sealed class LaunchRead
        {
            public bool Enabled { get; set; }
            public string State { get; set; } = string.Empty;
            public bool Available { get; set; }
            public string? PendingVersion { get; set; }
            public string MenuTitle { get; set; } = string.Empty;
            public bool CanAct { get; set; }
            public bool CanCheck { get; set; }
            public string? StatusText { get; set; }
        }

        private sealed class ButtonRead
        {
            public bool ShownAtSettle { get; set; }
            public bool ShownAfterFrame { get; set; }
            public string? Tooltip { get; set; }
            public double Width { get; set; }
        }

        private sealed class HelpRead
        {
            public string Text { get; set; } = string.Empty;
            public bool Enabled { get; set; }
            public string? Tooltip { get; set; }
        }

        private sealed class AboutRead
        {
            public bool Shown { get; set; }
            public string? Line { get; set; }
        }

        private sealed class ClickRead
        {
            public bool Invoked { get; set; }
            public double? CallMs { get; set; }
            public double? FrameMs { get; set; }
        }

        private sealed class UpdateProbe
        {
            public string? Mode { get; set; }
            public bool Fake { get; set; }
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
            public LaunchRead? Launch { get; set; }
            public ButtonRead? Button { get; set; }
            public HelpRead? Help { get; set; }
            public AboutRead? About { get; set; }
            public ClickRead? Click { get; set; }
        }
    }
}

namespace Histq.App.Shell
{
    /// <summary>What the update probe reads of the command bar (<see cref="QaUpdateRun"/>).</summary>
    public sealed partial class CommandBar
    {
        /// <summary>The Update button: its wrapper shows, its tooltip and its width.</summary>
        internal (bool Shown, string? Tooltip, double Width) QaUpdateButton => (
            UpdateTip.Visibility == Microsoft.UI.Xaml.Visibility.Visible,
            Microsoft.UI.Xaml.Controls.ToolTipService.GetToolTip(UpdateTip) as string, UpdateButton.ActualWidth);

        internal Microsoft.UI.Xaml.Controls.Button QaUpdateClickTarget => UpdateButton;
    }

    /// <summary>What the update probe reads of the app menu (<see cref="QaUpdateRun"/>).</summary>
    public sealed partial class TitleBar
    {
        /// <summary>Help's updater item as the app menu sets it as it opens: title, enabled, tooltip.</summary>
        internal (string Text, bool Enabled, string? Tooltip) QaUpdatesItem()
        {
            UpdateUpdatesItem();
            return (_updatesItem.Text, _updatesItem.IsEnabled,
                Microsoft.UI.Xaml.Controls.ToolTipService.GetToolTip(_updatesItem) as string);
        }
    }
}
#endif
