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
// before git ran removes nothing (CloneFlow.RunAsync); a failed clone keeps the form open with its error under the
// fields and the fields back on, as the Mac's (clone = .failed, WelcomeView.swift 362-365 at d4ecc67; M6 follow-up),
// once its unfinished folder was removed; a failure while the dialog closes still shows as a toast; every progress
// line is redacted (URL userinfo removed) and sanitized before it shows, since git's live stderr never becomes a
// GitError.
//
// The GitHub source (M8) is ported from App/Welcome/WelcomeView.swift at 76522de: CloneSource, CloneAccount and
// RepoList (48-68), the cloneSource switch that loads the list (90-99), the connected account made the default source
// (137-141), startClone's profile and remember (345-385), the repository list (cloneAccounts, cloneAccount,
// loadRepositoriesIfNeeded, refreshRepositories, selectRepository, loadRepositories, fetchRepositories,
// isGitHubConnected, repoList, repoListError: 478-628), the CloneCard's Source picker and titles (851-958),
// RepositoryRow (1003-1060) and RepositoryPicker (1062-1297), with Core FuzzyRank's ranking for the search (M11 task 6.4).
// Windows deviations: every kind's accounts are listed, as on the Mac, but a listed repository is cloned only from an
// https link git would give the account's token to (CloneRefusal; the Mac clones any link); the list sits in the dialog under a search
// box (no popover: a pick is the list's selection, so Up/Down in the search box pick, where the Mac's only
// highlight); a refused or missing list reloads when the profiles change (the Mac's "back from Settings" reload), and
// a missing token's row has Try Again too (a reconnect of the same account changes no profile); no UITiming lines, no
// `-HistqWelcome*` QA flags (10.6).
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Histq.App.Repo;
using Histq.App.Settings;
using Histq.App.Support;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Histq.App.Shell.Dialogs;

/// <summary>What a clone runs as (the Mac's CloneContext): git, the profile, the base environment and the profile's
/// account tokens; the submodule step runs as the clone did.</summary>
internal sealed record CloneContext(
    GitRunner Runner, Profile? Profile, IReadOnlyDictionary<string, string> Base, IReadOnlyList<GitCredential> Credentials);

/// <summary>What the Clone dialog is opened with: the folder the clone goes into at first (<paramref name="Parent"/>,
/// raw), the folder picker, what the clone runs as (resolved off the UI thread once Clone is pressed), the window's
/// close (it stops the clone), the profiles whose GitHub accounts the GitHub source lists (null: the URL source only)
/// and Settings › Integrations (its "Open Settings" buttons).</summary>
internal sealed record CloneDialogRequest(
    string Parent,
    Func<Task<string?>> PickFolder,
    Func<CancellationToken, Task<CloneContext>> Context,
    CancellationToken WindowClosed,
    ProfileLibrary? Profiles = null,
    Action? OpenIntegrations = null);

/// <summary>How a clone the dialog started ended. Texts are raw (redacted): sanitize to show them.</summary>
internal abstract record CloneOutcome
{
    /// <summary>The clone is at <paramref name="Folder"/>; <paramref name="SubmoduleWarning"/> says why its submodules
    /// were not all cloned (null: they were, there were none, or Cancel stopped that step).</summary>
    internal sealed record Cloned(string Folder, string? SubmoduleWarning) : CloneOutcome;

    /// <summary>The clone failed: git's or Histq's words (<paramref name="Message"/>), and what became of its unfinished
    /// folder when it could not be removed (<paramref name="Leftover"/>). <paramref name="Raw"/> is the message before
    /// its cap (redacted): the inline line is picked from all of it, not from the lines the cap kept.</summary>
    internal sealed record Failed(string Message, string? Leftover, string? Raw = null) : CloneOutcome;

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
            if (stopped)
                return new CloneOutcome.Stopped(leftover);
            string raw = RawFailureText(error);
            return new CloneOutcome.Failed(RepoTabSession.CappedLines(raw), leftover, raw);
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

    /// <summary>The line the form shows under its fields for a failed clone (the Mac's message(for:), WelcomeView.swift
    /// 632-640 at d4ecc67): git's last "fatal:" or "error:" line, else its last line, then what became of the
    /// unfinished folder when it could not be removed; every URL's userinfo removed (the form sanitizes and cuts
    /// it).</summary>
    public static string InlineFailure(CloneOutcome.Failed failed)
    {
        List<string> lines =
        [
            .. (failed.Raw ?? failed.Message).Split('\n').Select(line => line.Trim())
                .Where(line => line.Length > 0 && !line.StartsWith("…and ", StringComparison.Ordinal)),
        ];
        string line = lines.LastOrDefault(each => each.StartsWith("fatal:", StringComparison.Ordinal)
                || each.StartsWith("error:", StringComparison.Ordinal))
            ?? lines.LastOrDefault() ?? "git failed.";
        return DisplayText.RedactUrlCredentials(failed.Leftover is { } leftover ? line + " " + leftover : line);
    }

    /// <summary>A failed clone's message (the Mac's message(for:), whole: the toast shows its first lines and copies
    /// it all), every URL's userinfo removed, capped and sanitized line by line.</summary>
    public static string FailureText(Exception error) => RepoTabSession.CappedLines(RawFailureText(error));

    /// <summary><see cref="FailureText"/> before its cap: git's whole stderr tail, URL userinfo removed.</summary>
    private static string RawFailureText(Exception error) =>
        DisplayText.RedactUrlCredentials(error switch
        {
            GitError { Kind: GitErrorKind.Timeout } => "The clone took too long, so git was stopped.",
            GitError git => string.IsNullOrWhiteSpace(git.StderrTail) ? "git failed." : git.StderrTail,
            GitOperationError { Kind: GitOperationErrorKind.InvalidRemoteURL } => "Enter a repository URL or path.",
            GitExecutableError => "No usable git was found.",
            IOException or GitOperationError or NetworkTokenWithheld or AskPassMissingError => error.Message,
            _ => Unexpected(error),
        });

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

/// <summary>Where the clone URL comes from (the Mac's CloneSource): <c>null</c> is the typed URL; a GitHub source
/// picks from the repositories of a profile's account on <paramref name="Host"/> (null, or an account no longer listed:
/// the first one <see cref="CloneRepos.Accounts"/> lists; any of the profile's without <paramref name="Host"/>).</summary>
internal sealed record GitHubSource(Guid? ProfileId, string? Host);

/// <summary>A profile's account whose repositories a GitHub source lists (the Mac's CloneAccount).</summary>
internal sealed record CloneAccount(Profile Profile, HostingAccount Account);

/// <summary>A GitHub source's repositories (the Mac's RepoList). Texts are raw (redacted): sanitize to show
/// them.</summary>
internal abstract record RepoList
{
    internal sealed record Idle : RepoList;

    internal sealed record Loading : RepoList;

    internal sealed record Loaded(HostingAccount Account, IReadOnlyList<HostedCloneRepository> Repos) : RepoList;

    /// <summary>No profile with an account, or (<paramref name="Account"/> set) its token is not in Credential
    /// Manager.</summary>
    internal sealed record NotConnected(HostingAccount? Account) : RepoList;

    /// <summary><paramref name="Reconnect"/> when the host refused the token.</summary>
    internal sealed record Failed(string Message, bool Reconnect) : RepoList;
}

/// <summary>An owner's repositories in the GitHub list (a namespace, workspace or project key).</summary>
internal sealed record RepoGroup(string Owner, IReadOnlyList<HostedCloneRepository> Repos);

/// <summary>The GitHub source's accounts, titles and repository list, off the UI thread where they read
/// anything.</summary>
internal static class CloneRepos
{
    /// <summary>The accounts the Source picker lists: GitHub's, GitHub Enterprise Server's, GitLab's, GitLab
    /// Self-Managed's, Bitbucket's, Bitbucket Data Center's and Azure DevOps' (its organizations' repositories). A
    /// GitLab project's <c>http_url_to_repo</c> (under the base path on Self-Managed) and a Bitbucket Data Center
    /// repository's <c>http</c> clone link (under the context path) pass <see cref="CloneRefusal"/>, which checks the
    /// host and port only.</summary>
    private static bool Listed(HostingAccount account) => account.Kind is HostingKind.GitHub or HostingKind.GitLab
        or HostingKind.BitbucketCloud or HostingKind.BitbucketDataCenter or HostingKind.AzureDevOps;

    /// <summary>Every listed account of every profile, the default profile's first, each profile's in its order: the
    /// Source picker's GitHub entries.</summary>
    public static IReadOnlyList<CloneAccount> Accounts(ProfileStore store)
    {
        Guid? defaultId = store.DefaultProfileId;
        return store.Profiles.Where(profile => profile.Id == defaultId)
            .Concat(store.Profiles.Where(profile => profile.Id != defaultId))
            .SelectMany(profile => profile.Accounts.Where(Listed).Select(account => new CloneAccount(profile, account)))
            .ToList();
    }

    /// <summary>The account of the profile <paramref name="id"/> on <paramref name="host"/> (its first one without
    /// <paramref name="host"/>) while it is listed, else the first listed one; null with none.</summary>
    public static CloneAccount? Resolve(Guid? id, string? host, ProfileStore store)
    {
        IReadOnlyList<CloneAccount> accounts = Accounts(store);
        return accounts.FirstOrDefault(each => each.Profile.Id == id
                && (host is null || string.Equals(each.Account.Host, host, StringComparison.OrdinalIgnoreCase)))
            ?? accounts.FirstOrDefault();
    }

    /// <summary>"URL", or "GitHub · login (profile)" for the account a GitHub source resolves to ("GitHub" without
    /// one); an account on another host shows its product and host ("GitHub Enterprise Server · login @ host
    /// (profile)"). Sanitized.</summary>
    public static string SourceTitle(GitHubSource? source, ProfileStore? store)
    {
        if (source is null)
            return "URL";
        if (store is null || Resolve(source.ProfileId, source.Host, store) is not { } chosen)
            return "GitHub";
        return DisplayText.Sanitize($"{AccountTitle(chosen.Account)} ({ProfileTitle(chosen.Profile)})");
    }

    /// <summary>"GitHub · login" on the kind's public site, "&lt;provider&gt; · login @ host[/base path]" elsewhere
    /// (the Mac's accountTitle), sanitized.</summary>
    private static string AccountTitle(HostingAccount account)
    {
        string host = account.Host.ToLowerInvariant();
        bool publicSite = account.Kind switch
        {
            HostingKind.GitHub => host == "github.com",
            HostingKind.GitLab => host == "gitlab.com",
            HostingKind.BitbucketCloud => host == "bitbucket.org",
            HostingKind.AzureDevOps => host == AzureDevOpsClient.Host,
            _ => false,
        };
        string provider = HostingStore.ProviderName(account);
        string address = account.BasePath is { Length: > 0 } path ? $"{account.Host}/{path}" : account.Host;
        return DisplayText.Sanitize(publicSite ? $"{provider} · {account.Login}" : $"{provider} · {account.Login} @ {address}");
    }

    /// <summary>A profile's name, sanitized, or "Unnamed Profile" for one blank once sanitized (ProfilePicker's
    /// title).</summary>
    private static string ProfileTitle(Profile profile)
    {
        string name = DisplayText.Sanitize(profile.Name.Trim()).Trim();
        return name.Length == 0 ? "Unnamed Profile" : name;
    }

    /// <summary>Why <paramref name="url"/>, a listed repository's <c>clone_url</c>, is not cloned as
    /// <paramref name="account"/> (raw: sanitize to show it); null when it is https on the account's host with no
    /// userinfo (<see cref="HostingHttp.IsHttpsUrlOnHost"/>), or on Bitbucket, Bitbucket Data Center and Azure DevOps
    /// with a bare username only (<c>https://jdoe@bitbucket.org/ws/repo.git</c>,
    /// <c>https://org@dev.azure.com/org/project/_git/repo</c>, as their own clone links carry one; never a password),
    /// or for Azure DevOps on an organization's legacy <c>https://&lt;org&gt;.visualstudio.com/...</c> (the links git's
    /// token gate takes, GitInvocation.NetworkTokenAsync): the URL is cloned as given, as on the Mac, and git gets the
    /// account's token from Histq's credential helper only for a URL <see cref="GitInvocation.IsTokenUrl"/> takes, the
    /// same bare-username rule. QA builds under the GitHub stub also take the stub's local bare repositories under
    /// <c>GitHubStub.HostedClones</c>, and no other path.</summary>
    public static string? CloneRefusal(string url, HostingAccount account)
    {
#if HISTQ_QA
        if (GitHubStub.IsEnabled && IsStubClone(url))
            return null;
#endif
        return HostingHttp.IsHttpsUrlOnHost(url, account.Host) || IsUserUrl(url, account)
            || IsVisualStudioUrl(url, account)
            ? null
            : $"{HostingStore.ProviderName(account)} gave a clone URL that is not https on {account.Host}.";
    }

    /// <summary>A Bitbucket (Cloud or Data Center) or Azure DevOps clone link with a bare username (letters, digits,
    /// <c>.</c>, <c>_</c> and <c>-</c>; no password) on the account's host and port: without the username it is
    /// <see cref="HostingHttp.IsHttpsUrlOnHost"/>, and <see cref="GitInvocation.IsTokenUrl"/> takes it with a
    /// username.</summary>
    private static bool IsUserUrl(string url, HostingAccount account)
    {
        if (account.Kind is not (HostingKind.BitbucketCloud or HostingKind.BitbucketDataCenter
                or HostingKind.AzureDevOps)
            || HostingHttp.ValidatedHost(account.Host) is not { } host
            || !GitInvocation.IsTokenUrl(url, host, allowsUsername: true))
        {
            return false;
        }

        const string scheme = "https://";
        int at = url.IndexOf('@', StringComparison.Ordinal);
        int slash = url.IndexOf('/', scheme.Length);
        string bare = at >= 0 && at < slash ? scheme + url[(at + 1)..] : url;
        return HostingHttp.IsHttpsUrlOnHost(bare, host);
    }

    /// <summary>An Azure DevOps (dev.azure.com) account's clone link on an organization's legacy host,
    /// <c>https://&lt;org&gt;.visualstudio.com/...</c>: exactly one label of ASCII letters, digits and <c>-</c> (not
    /// first nor last, at most 63) before <c>visualstudio.com</c>, not <c>vs-ssh</c>, no port, and
    /// <see cref="GitInvocation.IsTokenUrl"/> takes it for that host with a bare username: the rule git's token gate
    /// gives the account's token by (GitInvocation.VisualStudioCredential, internal to Core).</summary>
    private static bool IsVisualStudioUrl(string url, HostingAccount account)
    {
        const string scheme = "https://";
        if (account.Kind != HostingKind.AzureDevOps
            || !string.Equals(account.Host, AzureDevOpsClient.Host, StringComparison.OrdinalIgnoreCase)
            || !url.StartsWith(scheme, StringComparison.Ordinal))
        {
            return false;
        }

        string rest = url[scheme.Length..];
        int slash = rest.IndexOf('/', StringComparison.Ordinal);
        string authority = slash < 0 ? rest : rest[..slash];
        string host = authority.Split('@')[^1].ToLowerInvariant();
        string[] labels = host.Split('.');
        if (labels.Length != 3 || labels[1] != "visualstudio" || labels[2] != "com" || labels[0] == "vs-ssh")
            return false;
        string organization = labels[0];
        return organization.Length is >= 1 and <= 63 && !organization.StartsWith('-') && !organization.EndsWith('-')
            && organization.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            && GitInvocation.IsTokenUrl(url, host, allowsUsername: true);
    }

#if HISTQ_QA
    /// <summary>A stub repository: exactly under <see cref="GitHubStub.HostedClones"/><c>\</c>, with no <c>..</c>,
    /// <c>/</c>, <c>:</c> or control character after it.</summary>
    private static bool IsStubClone(string url)
    {
        string prefix = GitHubStub.HostedClones + @"\";
        if (!url.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        string rest = url[prefix.Length..];
        return rest.Length > 0 && !rest.Contains("..", StringComparison.Ordinal)
            && !rest.Any(c => c is '/' or ':' || char.IsControl(c));
    }
#endif

    /// <summary>Which repositories the list holds, in the host's words.</summary>
    public static string AccessHint(HostingKind kind) => kind switch
    {
        HostingKind.GitHub => "Organization repositories appear when the organization allows Histq's GitHub access.",
        HostingKind.GitLab => "Projects of your groups appear here.",
        HostingKind.BitbucketCloud => "Repositories of your workspaces appear here.",
        HostingKind.BitbucketDataCenter => "Repositories of your projects appear here.",
        _ => "Repositories of your organizations appear here.",
    };

    /// <summary>
    /// The repositories of the account <paramref name="source"/> resolves to (<see cref="Resolve"/>), with that account
    /// and its profile, read off the UI thread; the token is read here and stays inside the client. QA builds with
    /// <c>-HistqGitHubStub YES</c>: the stub's client answers, for any profile (no Credential Manager, no network).
    /// Never faults but for <paramref name="ct"/>.
    /// </summary>
    public static async Task<(CloneAccount? Chosen, RepoList List)> FetchAsync(
        ProfileLibrary? library, GitHubSource source, CancellationToken ct)
    {
        ProfileStore? store = library is null ? null : await library.LoadedAsync().ConfigureAwait(false);
        CloneAccount? chosen = store is null ? null : Resolve(source.ProfileId, source.Host, store);
#if HISTQ_QA
        if (GitHubStub.StubHost is { } stub)
        {
            HostingAccount stubAccount = chosen?.Account ?? new HostingAccount(HostingKind.GitHub, "github.com", "stub");
            return (chosen, await ListAsync(stubAccount, () => Task.FromResult<IHostingProvider?>(stub.Client), ct)
                .ConfigureAwait(false));
        }
#endif
        if (chosen is null || library is null)
            return (null, new RepoList.NotConnected(null));
        HostingAccount account = chosen.Account;
        Guid profileId = chosen.Profile.Id;
        string? token;
        try
        {
            token = await HostingTokens.AccessTokenAsync(account, profileId, library.Credentials).WaitAsync(ct)
                .ConfigureAwait(false);
        }
        catch (RefresherError error) when (error.Kind == RefresherErrorKind.ReconnectNeeded)
        {
            return (chosen, Refused(account));
        }
        catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The Mac's token read gives nil for any failure: the token reads as missing.
            Trace.WriteLine($"Histq: the clone list has no token of {account.Host}: {error.GetType().Name}");
            token = null;
        }

        if (token is null)
            return (chosen, new RepoList.NotConnected(account));
        HostingTokenProvider tokens = (rejected, cancellation) => rejected is null
            ? Task.FromResult(token)
            : HostingStore.TokenProvider(
                (each, id, refused, inner) => HostingTokens.AccessTokenAsync(each, id, library.Credentials, refused)
                    .WaitAsync(inner),
                account, profileId)(rejected, cancellation);
        return (chosen, await ListAsync(
            account, () => HostingProviders.ForAsync(account, profileId, tokens, ct: ct), ct).ConfigureAwait(false));
    }

    /// <summary>The first listed account (the default profile's first one when it has any) has its token in
    /// Credential Manager (always under the QA stub). Off the UI thread; never faults.</summary>
    public static async Task<bool> IsConnectedAsync(ProfileLibrary? library)
    {
#if HISTQ_QA
        if (GitHubStub.IsEnabled)
            return true;
#endif
        if (library is null || await library.LoadedAsync().ConfigureAwait(false) is not { } store
            || Resolve(null, null, store) is not { } chosen)
            return false;
        try
        {
            return await HostingTokens.AccessTokenAsync(chosen.Account, chosen.Profile.Id, library.Credentials)
                .ConfigureAwait(false) is not null;
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Histq: the clone source check read no token: {error.GetType().Name}");
            return false;
        }
    }

    private static async Task<RepoList> ListAsync(
        HostingAccount account, Func<Task<IHostingProvider?>> makeClient, CancellationToken ct)
    {
        try
        {
            if (await makeClient().ConfigureAwait(false) is not { } client)
                return new RepoList.Failed($"No {HostingStore.ProviderName(account)} client.", Reconnect: false);
            return new RepoList.Loaded(account, await client.UserRepositoriesAsync(ct).ConfigureAwait(false));
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (HostingError error) when (error.Kind == HostingErrorKind.Unauthorized)
        {
            return Refused(account);
        }
        catch (Exception error)
        {
            if (error is not (HostingError or HttpRequestException or Win32Exception or RefresherError))
                CrashLog.Recovered("Clone repository list", error);
            return new RepoList.Failed(DisplayText.RedactSecrets(error.Message), Reconnect: false);
        }
    }

    private static RepoList.Failed Refused(HostingAccount account) => new(
        $"{HostingStore.ProviderName(account)} refused the token (revoked or expired). Reconnect the account in "
            + "Settings › Integrations.", Reconnect: true);

    /// <summary>The loaded repositories grouped by owner: the account's own login (on Bitbucket Data Center its
    /// personal project, <c>~login</c>) first, then the others alphabetically.</summary>
    public static IReadOnlyList<RepoGroup> Groups(HostingAccount account, IReadOnlyList<HostedCloneRepository> repos)
    {
        string own = account.Kind == HostingKind.BitbucketDataCenter ? "~" + account.Login : account.Login;
        return repos.GroupBy(repo => repo.Owner.Login, StringComparer.Ordinal)
            .OrderBy(group => string.Equals(group.Key, own, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(group => new RepoGroup(group.Key, group.ToList()))
            .ToList();
    }

    /// <summary><paramref name="groups"/> with the repositories that every keyword of <paramref name="query"/> hits
    /// (on the name and <c>owner/name</c>; Core <see cref="FuzzyRank"/>, every hit, as WelcomeView.swift 1284-1290 at
    /// d4ecc67 ranks them), best first, grouped by owner in the order of each owner's best hit; all of
    /// <paramref name="groups"/> for an empty query. Any thread.</summary>
    public static IReadOnlyList<RepoGroup> Filter(IReadOnlyList<RepoGroup> groups, string query)
    {
        if (FuzzyRank.Keywords(query).Count == 0)
            return groups;
        List<HostedCloneRepository> repos = [.. groups.SelectMany(group => group.Repos)];
        List<IReadOnlyList<string>> texts =
            [.. repos.Select(repo => (IReadOnlyList<string>)[repo.Name.ToLowerInvariant(), repo.FullName.ToLowerInvariant()])];
        var result = new List<(string Owner, List<HostedCloneRepository> Repos)>();
        foreach (int index in FuzzyRank.Rank(texts, query, repos.Count))
        {
            HostedCloneRepository repo = repos[index];
            int group = result.FindIndex(each => string.Equals(each.Owner, repo.Owner.Login, StringComparison.Ordinal));
            if (group >= 0)
                result[group].Repos.Add(repo);
            else
                result.Add((repo.Owner.Login, [repo]));
        }

        return [.. result.Select(each => new RepoGroup(each.Owner, each.Repos))];
    }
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

/// <summary>The Clone dialog (<see cref="CloneDialog"/>): a ContentDialog hosting the clone form
/// (<see cref="CloneFormView"/>). Clone is on as the form says and starts it; Cancel, Esc and the window's close stop a
/// clone that runs, and the dialog closes once the form ended. UI thread.</summary>
internal sealed partial class CloneForm
{
    private readonly CloneDialogRequest _request;
    private readonly CloneFormView _view;
    private readonly TaskCompletionSource _windowGone = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenRegistration _registration;
    private bool _closing;

    public CloneForm(CloneDialogRequest request, XamlRoot root)
    {
        _request = request;
        _view = new CloneFormView(request);
        Dialog = Build(root);
        Dialog.IsPrimaryButtonEnabled = _view.CanStart;
        _view.CanStartChanged += canStart => Dialog.IsPrimaryButtonEnabled = canStart;
        _view.Finished += _ => Close();
        DispatcherQueue dispatcher = DispatcherQueue.GetForCurrentThread();
        _registration = request.WindowClosed.Register(() => dispatcher.TryEnqueue(_view.Stop));
    }

    public ContentDialog Dialog { get; }

    /// <summary>The clone once Clone started it; null before.</summary>
    public Task<CloneOutcome>? Run => _view.Run;

    /// <summary>Ends once the window closed and the dialog was asked to close after it (the clone ended or never
    /// started); a dialog that closes itself ends its ShowAsync instead.</summary>
    public Task WindowGone => _windowGone.Task;

    /// <summary>Stops a clone that runs, without its dialog (its ShowAsync failed). UI thread.</summary>
    public void Abandon() => _view.Abandon();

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
        dialog.Content = _view.Root;
        dialog.PrimaryButtonClick += (sender, args) =>
        {
            // The dialog stays up while git runs; it closes itself once the clone ended.
            args.Cancel = true;
            _ = _view.StartAsync();
        };
        dialog.Closing += (_, args) =>
        {
            if (_closing)
                return;
            if (_view.IsBusy)
            {
                // Cancel, Esc: git stops; the dialog closes once it has and its folder is removed.
                args.Cancel = true;
                _view.Stop();
            }
        };
        dialog.Opened += (_, _) => _view.FocusFirstField();
        dialog.Closed += (_, _) =>
        {
            _registration.Dispose();
            _view.Detach();
        };
        return dialog;
    }

    /// <summary>Closes the dialog (once), as the form ended; after the window's close, ends
    /// <see cref="WindowGone"/>.</summary>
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
}
