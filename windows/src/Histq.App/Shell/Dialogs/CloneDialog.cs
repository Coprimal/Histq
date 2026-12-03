// Ported from WelcomeView.swift at 888c259: the clone form's state (cloneURL, folderName, repoName, effectiveFolderName,
// folderNameProblem, cloneDestination, cloneSubmodules = true: 74-87, 152-200), startClone (the clone, then the submodule
// step when "Clone submodules" is on; a failed submodule step still opens the repo with a warning toast: 344-386),
// cancelClone (Cancel during the submodule step stops only that step and the clone still opens: 399-412), progress (the
// percentage of git's line: 426-432), clone and cloneSubmodules (the default profile's git, environment and tokens:
// 441-480), message(for:) (632-645) and the CloneCard's rows (840-1000), and File › Clone… (App/HistqApp.swift 1766).
// Windows deviations: a dialog of the window (Repository › Clone…) in place of the Welcome page's card, with the URL
// source only (the GitHub list comes with M8); a clone that git failed, or Cancel stopped, after CloneAsync was entered
// removes the unfinished folder at its destination when nothing was there right before that call and the folder was
// made since (Core never deletes: a killed git leaves it, and CloneAsync refuses a retry into it); a stop or a refusal
// before git ran removes nothing (CloneFlow.RunAsync), and the failure shows as a toast
// once the dialog closed; every progress line is redacted (URL userinfo removed) and sanitized before it shows, since
// git's live stderr never becomes a GitError.
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Histq.App.Repo;
using Histq.App.Settings;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using VirtualKey = Windows.System.VirtualKey;

namespace Histq.App.Shell.Dialogs;

/// <summary>What a clone runs as (the Mac's CloneContext): git, the profile, the base environment and the profile's
/// account tokens; the submodule step runs as the clone did.</summary>
internal sealed record CloneContext(
    GitRunner Runner, Profile? Profile, IReadOnlyDictionary<string, string> Base, IReadOnlyList<GitCredential> Credentials);

/// <summary>What the Clone dialog is opened with: the folder the clone goes into at first (<paramref name="Parent"/>,
/// raw), the folder picker, what the clone runs as (resolved off the UI thread once Clone is pressed) and the window's
/// close (it stops the clone).</summary>
internal sealed record CloneDialogRequest(
    string Parent,
    Func<Task<string?>> PickFolder,
    Func<CancellationToken, Task<CloneContext>> Context,
    CancellationToken WindowClosed);

/// <summary>How a clone the dialog started ended. Texts are raw (redacted): sanitize to show them.</summary>
internal abstract record CloneOutcome
{
    /// <summary>The clone is at <paramref name="Folder"/>; <paramref name="SubmoduleWarning"/> says why its submodules
    /// were not all cloned (null: they were, there were none, or Cancel stopped that step).</summary>
    internal sealed record Cloned(string Folder, string? SubmoduleWarning) : CloneOutcome;

    /// <summary>The clone failed: git's or Histq's words (<paramref name="Message"/>), and what became of its unfinished
    /// folder when it could not be removed (<paramref name="Leftover"/>).</summary>
    internal sealed record Failed(string Message, string? Leftover) : CloneOutcome;

    /// <summary>Cancel (or the window's close) stopped the clone; <paramref name="Leftover"/> as for
    /// <see cref="Failed"/>.</summary>
    internal sealed record Stopped(string? Leftover) : CloneOutcome;
}

/// <summary>The clone itself, off the UI thread, and the texts the dialog and its toasts show.</summary>
internal static partial class CloneFlow
{
    /// <summary>The most text elements of a progress line shown.</summary>
    private const int ProgressLength = 200;

    /// <summary>The tries to remove an unfinished folder: a killed git's children may hold a file for a moment.</summary>
    private const int RemoveTries = 5;

    /// <summary>How much older than the clone's start an unfinished folder's creation time may read and still be the
    /// clone's (the clock and the file system's timestamps may disagree a little).</summary>
    private static readonly TimeSpan CreationSlack = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Clones <paramref name="url"/> into <paramref name="destination"/> as <paramref name="context"/> says (resolved
    /// here), handing git's progress lines (raw) to <paramref name="progress"/>, then, with
    /// <paramref name="withSubmodules"/>, its submodules at every level. <paramref name="ct"/> (Cancel, the window's
    /// close) stops git: during the clone it ends in <see cref="CloneOutcome.Stopped"/>; during the submodule step only
    /// that step stops and the clone is <see cref="CloneOutcome.Cloned"/> without a warning (the Mac's cancelClone). A
    /// stopped or failed clone removes its unfinished folder (<see cref="RemoveUnfinished"/>) only when git may have
    /// made it: nothing was at the destination right before <see cref="GitOperations.CloneAsync"/> was entered, and the
    /// clone then ended in a <see cref="GitError"/> or in a cancellation by <paramref name="ct"/>. A stop or a failure
    /// before that call (the context, the environment) or Core's refusal of the destination (an
    /// <see cref="IOException"/>) never removes anything. Never throws. Any thread.
    /// </summary>
    public static async Task<CloneOutcome> RunAsync(
        string url, string destination, bool withSubmodules, Func<CancellationToken, Task<CloneContext>> context,
        Action<string> progress, CancellationToken ct)
    {
        string folder = Path.TrimEndingDirectorySeparator(destination);
        CloneContext resolved;
        // Set right before CloneAsync is entered: until then git has not run, so no folder is this clone's.
        bool entered = false;
        bool existed = true;
        DateTime enteredAt = default;
        try
        {
            resolved = await context(ct).ConfigureAwait(false);
            Dictionary<string, string> env = await GitInvocation.CloneEnvironmentAsync(
                url, resolved.Profile, resolved.Base, resolved.Credentials, resolved.Runner, ct).ConfigureAwait(false);
            // Read as late as possible: something at the destination now is never this clone's to remove (Core then
            // refuses it with an IOException before git runs).
            existed = Exists(folder);
            enteredAt = DateTime.UtcNow;
            entered = true;
            await GitOperations.CloneAsync(url, folder, resolved.Runner, env, progress, ct: ct).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // As the Mac's (a cancelled task): whatever a stopped git ends with, Cancel stopped it.
            bool stopped = ct.IsCancellationRequested;
            // Only once git may have run (the destination was free when CloneAsync was entered, and git failed, timed
            // out or was stopped): a stop before that call, a refusal (IOException, GitOperationError) or a failure to
            // start made nothing. RemoveUnfinished also leaves a folder made before the clone started.
            bool gitMayHaveRun = entered && !existed
                && (error is GitError || (stopped && error is OperationCanceledException));
            string? leftover = gitMayHaveRun ? RemoveUnfinished(folder, enteredAt - CreationSlack) : null;
            return stopped ? new CloneOutcome.Stopped(leftover) : new CloneOutcome.Failed(FailureText(error), leftover);
        }

        if (!withSubmodules)
            return new CloneOutcome.Cloned(folder, null);
        try
        {
            await GitOperations.CloneSubmodulesAsync(
                folder, resolved.Runner, resolved.Profile, resolved.Base, resolved.Credentials, progress, ct)
                .ConfigureAwait(false);
            return new CloneOutcome.Cloned(folder, null);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            return new CloneOutcome.Cloned(folder, null);
        }
        catch (Exception error)
        {
            return new CloneOutcome.Cloned(folder, SubmoduleWarning(error));
        }
    }

    /// <summary>A progress line as the dialog shows it: trimmed, its URLs' userinfo removed, then sanitized and cut to
    /// <see cref="ProgressLength"/> text elements. The only way a git line reaches the dialog.</summary>
    public static string ShownProgress(string line) =>
        DisplayText.Sanitize(DisplayText.RedactUrlCredentials(line.Trim()), ProgressLength);

    /// <summary>The share of the work a progress line names (its last <c>NN%</c>, at most 1); null without one.</summary>
    public static double? Fraction(string line)
    {
        MatchCollection matches = Percent().Matches(line);
        return matches.Count > 0 && int.TryParse(matches[^1].Groups[1].Value, NumberStyles.None,
            CultureInfo.InvariantCulture, out int percent)
            ? Math.Min(percent, 100) / 100.0
            : null;
    }

    /// <summary>
    /// The folder name a clone of <paramref name="url"/> gets by default (the Mac's repoName): the last path segment
    /// without <c>.git</c>. A local path (a drive path <c>C:\a\r.git</c> or <c>C:/a/r.git</c>, which RemoteUrl would
    /// read as the scp-like host <c>c</c>, or a path with no colon) is split on <c>/</c> and <c>\</c>; a URL RemoteUrl
    /// reads gives its last segment (percent-decoded); any other text is split on <c>/</c>, <c>:</c> and <c>\</c> as the
    /// Mac does. Empty for <c>.</c>, <c>..</c> or no segment. Text only: the URL is never looked up on disk (a UNC path
    /// would reach its host).
    /// </summary>
    public static string RepoName(string url)
    {
        string text = url.Trim().TrimEnd('/', '\\');
        string last;
        if (IsLocalPath(text))
            last = text.Split('/', '\\')[^1];
        else if (RemoteUrl.Parse(text) is { Segments.Count: > 0 } remote)
            last = remote.Segments[^1];
        else
            last = text.Split('/', ':', '\\')[^1];
        string name = last.EndsWith(".git", StringComparison.Ordinal) ? last[..^4] : last;
        return name is "." or ".." ? string.Empty : name;
    }

    /// <summary>A drive path (<c>X:</c> then a separator or the end), or a text with no colon (a relative, rooted or UNC
    /// path): git reads both as a local repository.</summary>
    private static bool IsLocalPath(string text) =>
        (text.Length >= 2 && char.IsAsciiLetter(text[0]) && text[1] == ':'
            && (text.Length == 2 || text[2] is '\\' or '/'))
        || !text.Contains(':', StringComparison.Ordinal);

    /// <summary>Why <paramref name="name"/> cannot be the clone's folder name (the Mac's folderNameProblem, with the
    /// Windows rules of <see cref="RepoPath.IsSafe"/>: no reserved name, no character NTFS forbids, no trailing dot or
    /// space); null when it can.</summary>
    public static string? FolderNameProblem(string name)
    {
        if (name is "." or "..")
            return "Choose another folder name.";
        if (name.IndexOfAny(['/', '\\', ':']) >= 0)
            return "A folder name cannot contain a slash, a backslash or a colon.";
        return RepoPath.IsSafe(name) ? null : "Windows does not allow this folder name. Choose another.";
    }

    /// <summary>Why the clone cannot go into <paramref name="parent"/>\<paramref name="name"/>, read from the disk;
    /// null when it can. A UNC or device location is not read (it would reach its host before the user presses Clone):
    /// Core checks it when the clone starts. Any thread; never throws.</summary>
    public static string? DestinationProblem(string parent, string name)
    {
        try
        {
            if (PathFlavor.Host.IsUncOrDevice(parent))
                return null;
            if (!Directory.Exists(parent))
                return "The location no longer exists. Choose another.";
            return Exists(Path.Combine(parent, name)) ? $"{name} already exists there. Choose another folder name." : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException)
        {
            return "The location cannot be read. Choose another.";
        }
    }

    /// <summary>Something is at <paramref name="path"/>: an entry, or a link (a dangling one too).</summary>
    private static bool Exists(string path)
    {
        try
        {
            return Path.Exists(path) || new FileInfo(path).LinkTarget is not null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException)
        {
            return true;
        }
    }

    /// <summary>A failed clone's message (the Mac's message(for:), whole: the toast shows its first lines and copies
    /// it all), every URL's userinfo removed, capped and sanitized line by line.</summary>
    public static string FailureText(Exception error) =>
        RepoTabSession.CappedLines(DisplayText.RedactUrlCredentials(error switch
        {
            GitError { Kind: GitErrorKind.Timeout } => "The clone took too long, so git was stopped.",
            GitError git => string.IsNullOrWhiteSpace(git.StderrTail) ? "git failed." : git.StderrTail,
            GitOperationError { Kind: GitOperationErrorKind.InvalidRemoteURL } => "Enter a repository URL or path.",
            GitExecutableError => "No usable git was found.",
            IOException or GitOperationError or NetworkTokenWithheld or AskPassMissingError => error.Message,
            _ => Unexpected(error),
        }));

    private static string Unexpected(Exception error)
    {
        CrashLog.Recovered("Clone (failed)", error);
        return error.Message;
    }

    /// <summary>Why a clone's submodules were not all cloned (the Mac's submoduleMessage): the failed submodules with
    /// git's words, redacted (<see cref="RepoTabSession.SubmoduleText"/>), and the sign-in hint when git refused a
    /// sign-in; capped to a warning's lines.</summary>
    public static string SubmoduleWarning(Exception error)
    {
        string text = RepoTabSession.SubmoduleText(error);
        if (RepoTabSession.SubmoduleHint(error) is { } hint)
            text = text.TrimEnd() + "\n" + hint;
        return RepoTabSession.CappedLines(text, 6, 200);
    }

    /// <summary>
    /// Removes the folder a stopped or failed clone left at <paramref name="folder"/> (git may have made it: the caller
    /// saw nothing there right before git was started): null when it is gone or was never made; else what was left and
    /// why (raw), for the toast. It is removed only when it is a real folder holding no folder link anywhere
    /// (<see cref="RepoPath.FirstLinkIn"/>), it was created at or after <paramref name="notBefore"/> (UTC: the clone's
    /// start, less a slack; an older one came from elsewhere), and it is either empty or has git's <c>.git</c> folder at
    /// its top (what a clone makes first); nothing is followed out of it (<see cref="DeleteTree"/>). Off the UI thread.
    /// </summary>
    internal static string? RemoveUnfinished(string folder, DateTime notBefore)
    {
        try
        {
            if (RepoPath.FirstLinkIn(folder) is { } link)
            {
                return string.Equals(link, folder, StringComparison.Ordinal)
                    ? Left(folder, "it is a link or not a folder")
                    : Left(folder, "it holds a link: " + link);
            }

            // One snapshot of the entry itself (a link is refused, never followed to read a target's time).
            var entry = new DirectoryInfo(folder);
            if (!entry.Exists)
                return null;
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return Left(folder, "it is a link or not a folder");
            if (entry.CreationTimeUtc < notBefore)
                return Left(folder, "it was there before the clone started");
            bool empty = !Directory.EnumerateFileSystemEntries(folder).Any();
            if (!empty && !Directory.Exists(Path.Combine(folder, ".git")))
                return Left(folder, "it does not look like the clone's");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException)
        {
            return Left(folder, error.Message);
        }

        for (int attempt = 1; ; attempt++)
        {
            try
            {
                DeleteTree(folder);
                return null;
            }
            catch (Exception error) when (attempt < RemoveTries && error is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(TimeSpan.FromMilliseconds(200 * attempt));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException)
            {
                return Left(folder, error.Message);
            }
        }
    }

    private static string Left(string folder, string why) =>
        $"The unfinished folder {folder} was not removed ({why}). Delete it before cloning there again.";

    /// <summary>
    /// Deletes <paramref name="folder"/> and everything in it without following a link: a folder below it that is a
    /// reparse point stops the delete (<see cref="IOException"/>; the caller checked there was none, so one now is
    /// odd), a file's read-only flag (git's objects and packs) is cleared first, then the tree goes.
    /// </summary>
    private static void DeleteTree(string folder)
    {
        if (!Directory.Exists(folder))
            return;
        var options = new EnumerationOptions
        {
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
        };
        var pending = new Stack<string>([folder]);
        while (pending.TryPop(out string? current))
        {
            foreach (FileSystemInfo entry in new DirectoryInfo(current).EnumerateFileSystemInfos("*", options))
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    if (entry.Attributes.HasFlag(FileAttributes.Directory))
                        throw new IOException("a folder link appeared in it: " + entry.FullName);
                    continue;
                }

                if (entry.Attributes.HasFlag(FileAttributes.Directory))
                    pending.Push(entry.FullName);
                else if (entry.Attributes.HasFlag(FileAttributes.ReadOnly))
                    entry.Attributes &= ~FileAttributes.ReadOnly;
            }
        }

        Directory.Delete(folder, recursive: true);
    }

    [GeneratedRegex(@"(\d{1,3})%")]
    private static partial Regex Percent();
}

/// <summary>
/// Repository › Clone…: the URL, the location (the folder picker) and the folder name (the URL's repository name
/// until the user types one), "Clone submodules" (on); Clone starts the clone off the UI thread and streams git's
/// progress into the dialog, every line redacted and sanitized (<see cref="CloneFlow.ShownProgress"/>); Cancel (or Esc)
/// stops git and the dialog closes once git stopped and its unfinished folder is removed (when it is the clone's:
/// <see cref="CloneFlow.RunAsync"/>). The URL is checked as typed
/// (<see cref="GitOperations.ValidateRemoteUrl"/>), the folder once typing paused, off the UI thread.
/// </summary>
internal static class CloneDialog
{
    /// <summary>
    /// Shows the dialog through <see cref="DialogGate"/> at once and runs the clone the user starts in it: how it ended,
    /// once the dialog closed; null when it closed without a clone, or while another dialog is up in the window. UI
    /// thread; never throws for the clone (<see cref="CloneFlow.RunAsync"/>).
    /// </summary>
    public static async Task<CloneOutcome?> AskAsync(XamlRoot root, CloneDialogRequest request)
    {
        if (!DialogGate.TryEnter(root))
            return null;
        try
        {
            var form = new CloneForm(request, root);
#if HISTQ_QA
            CloneForm.QaOpened?.Invoke(form);
#endif
            Task shown = form.Dialog.ShowAsync().AsTask();
            // The window's close may take the dialog with it before it closes itself: the clone's end is enough then.
            if (await Task.WhenAny(shown, form.WindowGone) == shown)
            {
                try
                {
                    await shown;
                }
                catch
                {
                    // No dialog left to show the clone or stop it: git stops.
                    form.Abandon();
                    throw;
                }
            }

            return form.Run is { } run ? await run : null;
        }
        finally
        {
            DialogGate.Exit(root);
        }
    }
}

/// <summary>The Clone dialog's fields and state (<see cref="CloneDialog"/>). UI thread.</summary>
internal sealed partial class CloneForm
{
    /// <summary>The pause after the last key before the folder is checked as typed.</summary>
    private static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(250);

    private readonly CloneDialogRequest _request;
    private readonly DispatcherQueue _dispatcher;
    private readonly TextBox _url = Box("URL", "https://github.com/owner/repo.git");
    private readonly TextBox _name = Box("Folder name", "");
    private readonly TextBlock _location = new()
    {
        TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly Button _choose = new() { Content = "Choose" };
    private readonly CheckBox _submodules = new() { Content = "Clone submodules", IsChecked = true };
    private readonly TextBlock _error = SettingsRows.ErrorText();
    private readonly ProgressBar _bar = new() { IsIndeterminate = true, Minimum = 0, Maximum = 1 };
    private readonly TextBlock _line = new()
    {
        FontSize = 12,
        Opacity = 0.7,
        TextTrimming = TextTrimming.CharacterEllipsis,
        MaxWidth = 380,
    };
    private readonly StackPanel _status = new() { Spacing = 4, Visibility = Visibility.Collapsed };
    private readonly TaskCompletionSource _windowGone = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private string _parent = "";
    private string _repoName = "";
    private string? _folderProblem;
    private int _folderTurn;
    private bool _picking;
    private CancellationTokenSource? _cancel;
    private bool _stopping;
    private bool _closing;

    /// <summary>The run's number: a line from an ended run is dropped.</summary>
    private int _runTurn;

    /// <summary>The newest progress line not shown yet (raw) and whether a post to show it is queued; any thread, under
    /// the lock.</summary>
    private readonly Lock _lineGate = new();
    private string? _pendingLine;
    private bool _linePosted;

    public CloneForm(CloneDialogRequest request, XamlRoot root)
    {
        _request = request;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _error.Visibility = Visibility.Collapsed;
        _error.MaxWidth = 380;
        AutomationProperties.SetName(_choose, "Choose the location");
        AutomationProperties.SetName(_submodules, "Clone submodules");
        AutomationProperties.SetName(_line, "Clone progress");
        AutomationProperties.SetLiveSetting(_line, AutomationLiveSetting.Polite);
        _status.Children.Add(_bar);
        _status.Children.Add(_line);
        Dialog = Build(root);
        SetParent(request.Parent);
        _url.TextChanged += (_, _) => OnUrlChanged();
        _name.TextChanged += (_, _) => _ = CheckFolderAsTypedAsync();
        _choose.Click += (_, _) => _ = ChooseParentAsync();
        Refresh();
    }

    public ContentDialog Dialog { get; }

    /// <summary>The clone once Clone started it; null before.</summary>
    public Task<CloneOutcome>? Run { get; private set; }

    /// <summary>Ends once the window closed and the dialog was asked to close after it (the clone ended or never
    /// started); a dialog that closes itself ends its ShowAsync instead.</summary>
    public Task WindowGone => _windowGone.Task;

    /// <summary>Stops a clone that runs, without its dialog (its ShowAsync failed). UI thread.</summary>
    public void Abandon() => _cancel?.Cancel();

    private bool IsRunning => Run is { IsCompleted: false };

    /// <summary>The folder name field, or the URL's repository name when it is empty (the Mac's
    /// effectiveFolderName).</summary>
    private string FolderName => _name.Text.Trim() is { Length: > 0 } typed ? typed : _repoName;

    private ContentDialog Build(XamlRoot root)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            PrimaryButtonText = "Clone",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out object? style) && style is Style dialogStyle)
            dialog.Style = dialogStyle;
        var title = new DialogText("Clone a repository");
        dialog.Title = title.TitleBlock();
        AutomationProperties.SetName(dialog, title.ToString());

        var location = new Grid { ColumnSpacing = 8 };
        location.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        location.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        location.Children.Add(_location);
        Grid.SetColumn(_choose, 1);
        location.Children.Add(_choose);
        var locationField = new StackPanel { Spacing = 4 };
        locationField.Children.Add(new TextBlock { Text = "Location", FontSize = 12, Opacity = 0.7 });
        locationField.Children.Add(location);
        var submodulesField = new StackPanel { Spacing = 2 };
        submodulesField.Children.Add(_submodules);
        submodulesField.Children.Add(new TextBlock
        {
            Text = "Also clones the submodules it has, at every level.",
            FontSize = 12,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
        });

        var panel = new StackPanel { Spacing = 12, MinWidth = 380 };
        foreach (UIElement field in new UIElement[] { _url, locationField, _name, submodulesField, _error, _status })
            panel.Children.Add(field);
        dialog.Content = panel;
        dialog.PrimaryButtonClick += (sender, args) =>
        {
            // The dialog stays up while git runs; it closes itself once the clone ended.
            args.Cancel = true;
            _ = StartAsync();
        };
        dialog.Closing += (_, args) =>
        {
            if (_closing)
                return;
            if (IsRunning || _starting)
            {
                // Cancel, Esc: git stops; the dialog closes once it has and its folder is removed.
                args.Cancel = true;
                Stop();
            }
        };
        dialog.Opened += (_, _) => _url.Focus(FocusState.Programmatic);
        foreach (TextBox box in new[] { _url, _name })
            box.KeyDown += (_, e) =>
            {
                if (e.Key != VirtualKey.Enter)
                    return;
                e.Handled = true;
                _ = StartAsync();
            };
        _registration = _request.WindowClosed.Register(() => _dispatcher.TryEnqueue(Stop));
        dialog.Closed += (_, _) => _registration.Dispose();
        return dialog;
    }

    private CancellationTokenRegistration _registration;

    /// <summary>Clone's final folder check runs (before git): Cancel then only closes.</summary>
    private bool _starting;

    /// <summary>A URL, a location, a folder name and no problem known, while nothing runs (the Mac's canClone: never
    /// into a typed folder name without a repository name).</summary>
    private bool CanSubmit() =>
        !IsRunning && !_starting && _parent.Length > 0 && _repoName.Length > 0 && UrlProblem() is null
        && FolderName.Length > 0 && CloneFlow.FolderNameProblem(FolderName) is null && _folderProblem is null;

    private void Refresh() => Dialog.IsPrimaryButtonEnabled = CanSubmit();

    private string? UrlProblem()
    {
        string url = _url.Text.Trim();
        if (url.Length == 0)
            return null;
        try
        {
            GitOperations.ValidateRemoteUrl(url);
            return null;
        }
        catch (GitOperationError)
        {
            return "Enter a repository URL or path.";
        }
    }

    /// <summary>The URL changed: another repository name replaces the folder name (an edit included; the same name
    /// keeps an edit, as the Mac's cloneURL didSet), the name box's placeholder shows it, and the URL is checked.</summary>
    private void OnUrlChanged()
    {
        string name = CloneFlow.RepoName(_url.Text);
        if (!string.Equals(name, _repoName, StringComparison.Ordinal))
        {
            _repoName = name;
            _name.PlaceholderText = name;
            // Its change checks the folder again.
            _name.Text = name;
        }

        ShowProblem();
    }

    /// <summary>The first problem known (the URL's, the folder name's, the folder's), sanitized under the fields;
    /// collapsed for none.</summary>
    private void ShowProblem()
    {
        string? problem = UrlProblem()
            ?? (FolderName.Length > 0 ? CloneFlow.FolderNameProblem(FolderName) : null)
            ?? _folderProblem;
        _error.Text = problem is null ? string.Empty : DisplayText.Sanitize(problem, 400);
        _error.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
        Refresh();
    }

    /// <summary>The folder (location and name) checked once typing paused, off the UI thread; a newer change drops an
    /// older answer.</summary>
    private async Task CheckFolderAsTypedAsync()
    {
        int turn = ++_folderTurn;
        _folderProblem = null;
        ShowProblem();
        string name = FolderName;
        string parent = _parent;
        if (parent.Length == 0 || name.Length == 0 || CloneFlow.FolderNameProblem(name) is not null)
            return;
        await Task.Delay(TypingPause);
        // Clone pressed meanwhile: it checks the folder itself (and git makes it once it runs).
        if (turn != _folderTurn || IsRunning || _starting)
            return;
        string? problem = await Task.Run(() => CloneFlow.DestinationProblem(parent, name));
        if (turn != _folderTurn || IsRunning || _starting)
            return;
        _folderProblem = problem;
        ShowProblem();
    }

    /// <summary>Choose: the folder picker; the folder picked becomes the location (raw), checked again.</summary>
    private async Task ChooseParentAsync()
    {
        if (_picking || IsRunning)
            return;
        _picking = true;
        try
        {
            if (await _request.PickFolder() is { } folder && !IsRunning)
                SetParent(folder);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Clone folder picker", error);
        }
        finally
        {
            _picking = false;
        }
    }

    private void SetParent(string parent)
    {
        // A drive root keeps its separator.
        _parent = Path.TrimEndingDirectorySeparator(parent);
        _location.Text = _parent.Length == 0 ? "No folder chosen" : DisplayText.Sanitize(KeyPaths.Abbreviated(_parent));
        _location.Opacity = _parent.Length == 0 ? 0.6 : 1;
        ToolTipService.SetToolTip(_location, _parent.Length == 0 ? null : DisplayText.Sanitize(_parent));
        _ = CheckFolderAsTypedAsync();
    }

    /// <summary>Clone (the button, Enter): in this turn the fields and Clone turn off and "Starting…" shows; the folder
    /// is checked once more off the UI thread (a problem keeps the form), then the clone starts off the UI
    /// thread.</summary>
    private async Task StartAsync()
    {
        if (!CanSubmit())
            return;
        string url = _url.Text.Trim();
        string parent = _parent;
        string name = FolderName;
        bool withSubmodules = _submodules.IsChecked == true;
        // A pending typed check must not clear the answer below.
        ++_folderTurn;
        _starting = true;
        SetInputsEnabled(false);
        _bar.IsIndeterminate = true;
        _status.Visibility = Visibility.Visible;
        ShowLine("Starting…");
        Refresh();
        string? problem = await Task.Run(() => CloneFlow.DestinationProblem(parent, name));
        _starting = false;
        if (_closing || _stopping)
        {
            Close();
            return;
        }

        if (problem is not null)
        {
            _folderProblem = problem;
            _status.Visibility = Visibility.Collapsed;
            SetInputsEnabled(true);
            ShowProblem();
            return;
        }

        int turn = ++_runTurn;
        _cancel = new CancellationTokenSource();
        CancellationToken token = _cancel.Token;
        Func<CancellationToken, Task<CloneContext>> context = _request.Context;
        Run = Task.Run(() => CloneFlow.RunAsync(
            url, Path.Combine(parent, name), withSubmodules, context, line => Report(line, turn), token));
        Refresh();
        try
        {
            await Run;
        }
        catch (Exception error)
        {
            // RunAsync never throws; AskAsync's await reports it to its caller.
            Debug.WriteLine($"CloneForm: the clone faulted: {error.GetType().Name}");
        }
        finally
        {
            Close();
        }
    }

    /// <summary>Cancel, Esc or the window's close while the clone runs: git stops (once); the dialog closes when the
    /// clone ended. Before Clone started, the dialog just closes. UI thread.</summary>
    private void Stop()
    {
        if (!IsRunning && !_starting)
        {
            if (Run is null && !_starting)
                Close();
            return;
        }

        if (_stopping)
            return;
        _stopping = true;
        ShowLine("Stopping…");
        _cancel?.Cancel();
    }

    /// <summary>Closes the dialog (once); after the window's close, ends <see cref="WindowGone"/>.</summary>
    private void Close()
    {
        if (_closing)
            return;
        _closing = true;
        _registration.Dispose();
        try
        {
            Dialog.Hide();
        }
        catch (Exception error)
        {
            // The window and its dialog went first.
            Debug.WriteLine($"CloneForm: the dialog was not closed: {error.GetType().Name}");
        }

        if (_request.WindowClosed.IsCancellationRequested)
            _windowGone.TrySetResult();
    }

    private void SetInputsEnabled(bool enabled)
    {
        _url.IsEnabled = enabled;
        _name.IsEnabled = enabled;
        _choose.IsEnabled = enabled;
        _submodules.IsEnabled = enabled;
    }

    /// <summary>A progress line from git (raw, any thread): kept as the newest, and one post at a time shows it, so
    /// git's many <c>\r</c> lines never flood the UI thread.</summary>
    private void Report(string raw, int turn)
    {
        if (raw.Trim().Length == 0)
            return;
        lock (_lineGate)
        {
            _pendingLine = raw;
            if (_linePosted)
                return;
            _linePosted = true;
        }

        if (!_dispatcher.TryEnqueue(() => ShowPending(turn)))
        {
            lock (_lineGate)
                _linePosted = false;
        }
    }

    private void ShowPending(int turn)
    {
        string? raw;
        lock (_lineGate)
        {
            raw = _pendingLine;
            _pendingLine = null;
            _linePosted = false;
        }

        if (raw is null || turn != _runTurn || _closing || _stopping)
            return;
        ShowLine(raw);
        if (CloneFlow.Fraction(raw) is { } fraction)
        {
            _bar.IsIndeterminate = false;
            _bar.Value = fraction;
        }
    }

    /// <summary>The only writer of the progress text: <paramref name="raw"/> redacted and sanitized
    /// (<see cref="CloneFlow.ShownProgress"/>).</summary>
    private void ShowLine(string raw)
    {
        string shown = CloneFlow.ShownProgress(raw);
        _line.Text = shown;
        QaShownLine(raw, shown);
    }

    /// <summary>QA builds: each line shown, with the raw line it came from (QaFlags).</summary>
    partial void QaShownLine(string raw, string shown);

    private static TextBox Box(string header, string placeholder)
    {
        var box = new TextBox
        {
            Header = header,
            PlaceholderText = placeholder,
            IsSpellCheckEnabled = false,
            IsTextPredictionEnabled = false,
        };
        AutomationProperties.SetName(box, header == "URL" ? "Repository URL" : header);
        return box;
    }
}
