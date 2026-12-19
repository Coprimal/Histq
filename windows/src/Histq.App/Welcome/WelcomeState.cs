// One Welcome tab's state, ported from WelcomeModel (App/Welcome/WelcomeView.swift at dc864cb: option 28-48 and 87,
// chooseFolderToInit 297, initRepository 318, cancel 412; QA flags 128-135 and 1103) as WindowModel.welcomes[tab.id]
// holds it (App/Window/WindowModel.swift at dc864cb 155-161, 472-502, 1259, 2235-2251). Windows deviations: the clone
// form is CloneFormView (M12 task 5.1), single-use, so a form that ended (Cancel stopped its clone, or a stop before
// Clone) is replaced by a fresh one with empty fields (the Mac keeps the URL); the git check stays with the page; a
// Welcome tab moved to another window stops its clone (the Mac carries the state along); Init refuses a UNC or device
// path, a drive root and the user folder (GitOperations.InitRepositoryAsync) and shows the reason without the path.
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.Core;

namespace Histq.App.Welcome;

/// <summary>The Welcome page's three ways to get a repository (the Mac's WelcomeModel.Option); the options card selects
/// one.</summary>
internal enum WelcomeOption
{
    Open,
    Clone,
    Init,
}

/// <summary>
/// One Welcome tab's state, owned by its window (<see cref="MainWindow.WelcomeFor"/>) so it outlives the page across
/// tab switches: the selected option, the clone form (<see cref="CloneFormView"/>) with the clone it runs, and the
/// Init that runs. A tab switch unmounts the page and the clone goes on; closing the tab or the window stops it
/// (<see cref="Stop"/>). A clone that went through and an Init open the repo in this tab
/// (<see cref="Shell.WindowManager.OpenFromWelcome"/>), with the Clone dialog's toasts
/// (<see cref="Shell.WindowManager.FinishWelcomeClone"/>). UI thread.
/// </summary>
internal sealed class WelcomeState
{
    private readonly MainWindow _window;

    /// <summary>The forms' host close (<see cref="CloneDialogRequest.WindowClosed"/>): cancelled by <see cref="Stop"/>.</summary>
    private readonly CancellationTokenSource _closed = new();

    /// <summary>The tab closed, took a repo or left the window, or the window closed: nothing opens or changes from
    /// then on.</summary>
    private bool _stopped;

    /// <summary>The state of Welcome tab <paramref name="tabId"/> of <paramref name="window"/>, with a new clone form, or
    /// <paramref name="form"/> (a running clone handed over: <see cref="MainWindow.AdoptWelcomeClone"/>).</summary>
    internal WelcomeState(MainWindow window, Guid tabId, CloneFormView? form = null)
    {
        _window = window;
        TabId = tabId;
        if (form is null)
        {
            Form = NewForm();
        }
        else
        {
            Form = form;
            Follow(form);
        }
    }

    /// <summary>The Welcome tab this state is for.</summary>
    internal Guid TabId { get; }

    /// <summary>The option the page shows; Clone at first, as on the Mac.</summary>
    internal WelcomeOption Option { get; set; } = WelcomeOption.Clone;

    /// <summary>The clone form the Clone card shows; replaced once it ended (<see cref="Changed"/>).</summary>
    internal CloneFormView Form { get; private set; }

    /// <summary>Clone was pressed and the form has not ended or taken its fields back.</summary>
    internal bool IsCloning => Form.IsBusy;

    /// <summary>An Init runs (<see cref="InitAsync"/>).</summary>
    internal bool IsInitializing { get; private set; }

    /// <summary>Why the last Init failed, shown under the Init button (sanitized, no path); null for none.</summary>
    internal string? InitError { get; private set; }

    /// <summary>The form was replaced, or an Init started or ended: the mounted page shows the state again.</summary>
    internal event Action? Changed;

    /// <summary>
    /// The tab closed, took a repo or left the window, or the window closed (the Mac's cancel()): the clone stops
    /// (<see cref="CloneFormView.Stop"/>, then <see cref="CloneFormView.Detach"/>); a clone that ends after this opens
    /// nothing, only its failure or a folder left behind shows. Once.
    /// </summary>
    internal void Stop()
    {
        if (_stopped)
            return;
        _stopped = true;
        Changed = null;
        _closed.Cancel();
        Form.Stop();
        Form.Detach();
    }

    /// <summary>Init: the folder picker (its New folder makes one, the Mac's canCreateDirectories), then
    /// <see cref="InitAsync"/> in the folder picked.</summary>
    internal async Task ChooseFolderToInitAsync()
    {
        if (IsInitializing || _stopped)
            return;
        string? folder = await _window.Manager.PickFolderAsync(_window);
        if (folder is not null)
            await InitAsync(folder);
    }

    /// <summary>
    /// <c>git init</c> in <paramref name="folder"/> off the UI thread (its files kept), then the repo opens in this tab;
    /// a refusal or a failure shows under the Init button (<see cref="InitError"/>). Nothing opens once the tab or the
    /// window is gone. The probe's entry too (no picker).
    /// </summary>
    internal async Task InitAsync(string folder)
    {
        if (IsInitializing || _stopped)
            return;
        IsInitializing = true;
        InitError = null;
        Changed?.Invoke();
        string? error = null;
        try
        {
            await _window.Manager.InitRepositoryAsync(folder);
        }
        catch (Exception failure)
        {
            error = InitFailure(failure);
        }

        // The await resumes on the UI thread; the tab or the window may be gone.
        IsInitializing = false;
        if (_stopped)
            return;
        if (error is null)
        {
            try
            {
                _window.Manager.OpenFromWelcome(_window, TabId, folder);
            }
            catch (Exception failure)
            {
                // The repo was made; the card stays usable.
                CrashLog.Recovered("Welcome Init (not opened)", failure);
            }
        }
        else
        {
            InitError = error;
        }

        Changed?.Invoke();
    }

    /// <summary>A fresh clone form for this tab (QA builds: the Welcome QA flags applied).</summary>
    private CloneFormView NewForm()
    {
        CloneDialogRequest request = _window.Manager.CloneRequest(_window, _closed.Token);
        GitHubSource? source = null;
#if HISTQ_QA
        if (string.Equals(QaSource, "github", StringComparison.Ordinal))
            source = new GitHubSource(null, null);
#endif
        var form = new CloneFormView(request, source);
#if HISTQ_QA
        if (source is null && QaCloneUrl is { } url)
            form.QaFill(url, request.Parent, QaFolderName ?? string.Empty, true);
#endif
        Follow(form);
        return form;
    }

    private void Follow(CloneFormView form) => form.Finished += outcome => OnFinished(form, outcome);

    /// <summary>
    /// <paramref name="form"/> ended: its outcome shows as the Clone dialog's (the repo opening in this tab, which
    /// stops this state); a form still this tab's is replaced by a fresh one. A form that ended after
    /// <see cref="Stop"/> only reports a failure or a folder left behind.
    /// </summary>
    private void OnFinished(CloneFormView form, CloneOutcome? outcome)
    {
        // Cancel (or a stop before Clone) keeps the URL in the next form, as the Mac's cloneURL stays.
        string keptUrl = outcome is null or CloneOutcome.Stopped ? form.UrlText : string.Empty;
        form.Detach();
        try
        {
            if (outcome is not null)
                _window.Manager.FinishWelcomeClone(_window, _stopped ? null : TabId, outcome);
        }
        catch (Exception error)
        {
            // The card still gets a fresh form below.
            CrashLog.Recovered("Welcome clone (not opened)", error);
        }

        if (_stopped || !ReferenceEquals(form, Form))
            return;
        Form = NewForm();
        if (keptUrl.Length > 0)
            Form.RestoreUrl(keptUrl);
        Changed?.Invoke();
    }

    /// <summary>Why an Init failed, sanitized and without the folder's path: a refusal's reason (Core's fixed words
    /// after the path), git's last fatal or error line, or a fixed line.</summary>
    private static string InitFailure(Exception error)
    {
        const string marker = " cannot become a repository: ";
        switch (error)
        {
            case IOException refused:
            {
                int at = refused.Message.LastIndexOf(marker, StringComparison.Ordinal);
                return at < 0
                    ? "This folder cannot become a repository."
                    : "This folder cannot become a repository: "
                        + DisplayText.Sanitize(refused.Message[(at + marker.Length)..], 200);
            }
            case GitError git:
            {
                string[] lines = git.StderrTail.Split(
                    '\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                string line = lines.LastOrDefault(each => each.StartsWith("fatal:", StringComparison.Ordinal)
                                                          || each.StartsWith("error:", StringComparison.Ordinal))
                              ?? lines.LastOrDefault() ?? "git failed.";
                return "git init failed: " + DisplayText.Sanitize(line, 300);
            }
            case GitExecutableError:
                return "No usable git was found.";
            default:
                return "The repository could not be created.";
        }
    }

#if HISTQ_QA
    // QA builds: the Mac's DEBUG Welcome flags (WelcomeView.swift 128-135, 1103 at dc864cb), read once from the launch
    // arguments; settable, so a probe (task 5.4) can set them before a Welcome tab is made.

    /// <summary><c>-HistqWelcomeSource github</c>: a new form starts on the GitHub source (with
    /// <c>-HistqGitHubStub YES</c>).</summary>
    internal static string? QaSource { get; set; } = QaLaunchFlag("-HistqWelcomeSource");

    /// <summary><c>-HistqWelcomeCloneURL &lt;url&gt;</c>: a new form's URL (the URL source only).</summary>
    internal static string? QaCloneUrl { get; set; } = QaLaunchFlag("-HistqWelcomeCloneURL");

    /// <summary><c>-HistqWelcomeFolderName &lt;name&gt;</c>: a new form's folder name, with
    /// <c>-HistqWelcomeCloneURL</c>.</summary>
    internal static string? QaFolderName { get; set; } = QaLaunchFlag("-HistqWelcomeFolderName");

    /// <summary><c>-HistqWelcomeRepoQuery &lt;text&gt;</c>: kept only; the GitHub list's search box is filled by the
    /// probe (task 5.4), which owns the form's QA accessors.</summary>
    internal static string? QaRepoQuery { get; set; } = QaLaunchFlag("-HistqWelcomeRepoQuery");

    private static string? QaLaunchFlag(string name) =>
        new LaunchFlags([.. Environment.GetCommandLineArgs().Skip(1)]).String(name) is { Length: > 0 } value
            ? value
            : null;
#endif
}
