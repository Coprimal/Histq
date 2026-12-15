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
//
// The GitHub source (M8) is ported from App/Welcome/WelcomeView.swift at 76522de: CloneSource, CloneAccount and
// RepoList (48-68), the cloneSource switch that loads the list (90-99), the connected account made the default source
// (137-141), startClone's profile and remember (345-385), the repository list (cloneAccounts, cloneAccount,
// loadRepositoriesIfNeeded, refreshRepositories, selectRepository, loadRepositories, fetchRepositories,
// isGitHubConnected, repoList, repoListError: 478-628), the CloneCard's Source picker and titles (851-958),
// RepositoryRow (1003-1060) and RepositoryPicker (1062-1297), with FuzzyRank.swift's ranking for the search.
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
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using VirtualKey = Windows.System.VirtualKey;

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
    /// (on the name and <c>owner/name</c>), best first, grouped by owner in the order of each owner's best hit; all of
    /// <paramref name="groups"/> for an empty query. Any thread.</summary>
    public static IReadOnlyList<RepoGroup> Filter(IReadOnlyList<RepoGroup> groups, string query)
    {
        string[] keywords = Keywords(query);
        if (keywords.Length == 0)
            return groups;
        var scored = new List<(HostedCloneRepository Repo, int Score, int Length, int Index)>();
        int index = 0;
        foreach (HostedCloneRepository repo in groups.SelectMany(group => group.Repos))
        {
            string[] texts = [repo.Name.ToLowerInvariant(), repo.FullName.ToLowerInvariant()];
            if (Score(texts, keywords) is { } score)
                scored.Add((repo, score, texts[0].Length, index));
            index++;
        }

        var result = new List<(string Owner, List<HostedCloneRepository> Repos)>();
        foreach (var hit in scored.OrderByDescending(hit => hit.Score).ThenBy(hit => hit.Length).ThenBy(hit => hit.Index))
        {
            int group = result.FindIndex(each => string.Equals(each.Owner, hit.Repo.Owner.Login, StringComparison.Ordinal));
            if (group >= 0)
                result[group].Repos.Add(hit.Repo);
            else
                result.Add((hit.Repo.Owner.Login, [hit.Repo]));
        }

        return [.. result.Select(each => new RepoGroup(each.Owner, each.Repos))];
    }

    // FuzzyRank.swift at 76522de: each keyword must hit one of the texts as the whole text (6), a prefix (5), a word
    // start (4), anywhere (3) or an in-order abbreviation within a short span (2); a row scores the sum of its
    // keywords' best hits.

    private static string[] Keywords(string query) =>
        query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(each => each.ToLowerInvariant()).ToArray();

    private static int? Score(string[] texts, string[] keywords)
    {
        int total = 0;
        foreach (string keyword in keywords)
        {
            int? best = null;
            foreach (string text in texts)
            {
                if (Score(keyword, text) is { } score && (best is null || score > best))
                    best = score;
            }

            if (best is null)
                return null;
            total += best.Value;
        }

        return total;
    }

    private static int? Score(string needle, string haystack)
    {
        if (needle.Length == 0 || haystack == needle)
            return 6;
        int? best = null;
        int start = 0;
        while (start < haystack.Length)
        {
            int found = haystack.IndexOf(needle, start, StringComparison.Ordinal);
            if (found < 0)
                break;
            int rank = found == 0 ? 5 : char.IsLetter(haystack[found - 1]) ? 3 : 4;
            best = Math.Max(best ?? rank, rank);
            if (rank >= 4)
                break;
            start = found + 1;
        }

        if (best is not null)
            return best;
        // Two-letter terms stay contiguous; longer ones may skip letters within a short span.
        int maxSpan = needle.Length <= 2 ? needle.Length : needle.Length * 3;
        return HasSubsequence(haystack, needle, maxSpan) ? 2 : null;
    }

    private static bool HasSubsequence(string haystack, string needle, int maxSpan)
    {
        if (needle.Length < 2 || haystack.Length < needle.Length)
            return false;
        int start = 0;
        while (start <= haystack.Length - needle.Length)
        {
            int first = haystack.IndexOf(needle[0], start);
            if (first < 0)
                return false;
            int end = first;
            bool matched = true;
            for (int each = 1; each < needle.Length; each++)
            {
                int next = end + 1 < haystack.Length ? haystack.IndexOf(needle[each], end + 1) : -1;
                if (next < 0)
                {
                    matched = false;
                    break;
                }

                end = next;
            }

            if (matched && end - first + 1 <= maxSpan)
                return true;
            start = first + 1;
        }

        return false;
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

    // The GitHub source (WelcomeModel's repository list and the CloneCard's Source picker).

    /// <summary>The most repository rows the list shows at once before it scrolls.</summary>
    private const double RepoListMaxHeight = 240;

    private readonly ProfileLibrary? _library;
    private readonly ComboBox _source = new() { Header = "Source", HorizontalAlignment = HorizontalAlignment.Stretch };
    /// <summary>The Source picker's entries, in its order: null is "URL".</summary>
    private readonly List<GitHubSource?> _sourceEntries = [];
    private readonly StackPanel _repoRow = new() { Spacing = 6, Visibility = Visibility.Collapsed };
    private readonly TextBlock _repoCaption = SettingsRows.Caption(string.Empty);
    private readonly Border _repoSkeleton;
    private readonly Button _reload;
    private readonly ProgressRing _spinner;
    private readonly DispatcherQueueTimer _spinnerTimer;
    private readonly TextBox _search = new()
    {
        PlaceholderText = "Search repositories",
        IsSpellCheckEnabled = false,
        IsTextPredictionEnabled = false,
    };
    private readonly ListView _repos = new()
    {
        SelectionMode = ListViewSelectionMode.Single,
        MaxHeight = RepoListMaxHeight,
    };
    private readonly TextBlock _reposEmpty = SettingsRows.Caption(string.Empty);
    private readonly StackPanel _repoActions = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly Button _tryAgain = SettingsRows.Button("Try Again");
    private readonly Button _openSettings = SettingsRows.Button("Open Settings");

    /// <summary>The source: null is the typed URL.</summary>
    private GitHubSource? _cloneSource;
    /// <summary>The source was set (by the user, or once to GitHub for a connected account): the default no longer
    /// applies.</summary>
    private bool _sourceChosen;
    /// <summary>The Source picker's items or selection are being set in code: its selection change is not a
    /// pick.</summary>
    private bool _updatingSources;
    private RepoList _repoList = new RepoList.Idle();
    /// <summary>A reload runs while the last loaded repositories stay listed.</summary>
    private bool _isRefreshing;
    /// <summary>The repository picked in the list; its URL is in the URL box.</summary>
    private long? _selectedRepoId;
    /// <summary>The profile whose repositories the list holds (or is loading): the one a GitHub clone runs as.</summary>
    private Guid? _repoProfileId;
    /// <summary>That profile's account when the list was asked for: another account on the same profile reloads.</summary>
    private HostingAccount? _repoAccount;
    private int _reposTurn;
    private CancellationTokenSource? _reposCancel;
    private int _filterTurn;
    /// <summary>The list's items are being set in code: its selection change is not a pick.</summary>
    private bool _showingRepos;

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
        _library = request.Profiles;
        _repoSkeleton = new Border
        {
            Width = 200,
            Height = 12,
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = new SolidColorBrush(PaletteResources.Color("SkeletonFillColor")),
        };
        AutomationProperties.SetName(_repoSkeleton, "Loading");
        _reload = new Button
        {
            Content = new FontIcon { Glyph = ReloadGlyph, FontSize = 11 },
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
        };
        AutomationProperties.SetName(_reload, "Reload the repositories");
        ToolTipService.SetToolTip(_reload, "Reload the repositories");
        _spinner = new ProgressRing
        {
            Width = PaletteResources.Double("SpinnerSize"),
            Height = PaletteResources.Double("SpinnerSize"),
            IsActive = false,
            Opacity = 0,
            OpacityTransition = new ScalarTransition { Duration = PaletteResources.TimeSpan("MotionStandardDuration") },
        };
        AutomationProperties.SetName(_spinner, "Loading");
        _spinnerTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _spinnerTimer.Interval = PaletteResources.TimeSpan("SpinnerDelay");
        _spinnerTimer.IsRepeating = false;
        _spinnerTimer.Tick += (_, _) =>
        {
            if (_spinner.IsActive)
                _spinner.Opacity = 1;
        };
        AutomationProperties.SetName(_source, "Source");
        AutomationProperties.SetName(_search, "Search repositories");
        AutomationProperties.SetName(_repos, "Repository");
        _repos.ChoosingItemContainer += OnChoosingRepoContainer;
        _repos.ContainerContentChanging += OnRepoContainerChanging;
        Dialog = Build(root);
        SetParent(request.Parent);
        _url.TextChanged += (_, _) => OnUrlChanged();
        _name.TextChanged += (_, _) => _ = CheckFolderAsTypedAsync();
        _choose.Click += (_, _) => _ = ChooseParentAsync();
        _source.SelectionChanged += (_, _) => OnSourcePicked();
        _search.TextChanged += (_, _) => _ = FilterAsync();
        // Preview: a TextBox takes Up/Down for its caret and the dialog takes Enter for Clone before KeyDown.
        _search.PreviewKeyDown += OnSearchKeyDown;
        _repos.SelectionChanged += (_, _) => OnRepoPicked();
        _reload.Click += (_, _) => LoadRepositories();
        _tryAgain.Click += (_, _) => LoadRepositories();
        _openSettings.Click += (_, _) => request.OpenIntegrations?.Invoke();
        UpdateSources();
        ShowSource();
        Refresh();
        _ = DefaultToGitHubAsync();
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

        var repoHeader = new Grid { ColumnSpacing = 8 };
        repoHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        repoHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        repoHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        repoHeader.Children.Add(new TextBlock
        {
            Text = "Repository",
            FontSize = 12,
            Opacity = 0.7,
            VerticalAlignment = VerticalAlignment.Center,
        });
        _spinner.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_spinner, 1);
        repoHeader.Children.Add(_spinner);
        Grid.SetColumn(_reload, 2);
        repoHeader.Children.Add(_reload);
        _repoActions.Children.Add(_tryAgain);
        _repoActions.Children.Add(_openSettings);
        _repoCaption.MaxWidth = 380;
        _reposEmpty.Margin = new Thickness(0, 4, 0, 4);
        foreach (UIElement part in new UIElement[]
                 { repoHeader, _repoCaption, _repoSkeleton, _search, _repos, _reposEmpty, _repoActions })
            _repoRow.Children.Add(part);

        var panel = new StackPanel { Spacing = 12, MinWidth = 380 };
        foreach (UIElement field in new UIElement[]
                 { _source, _url, _repoRow, locationField, _name, submodulesField, _error, _status })
            panel.Children.Add(field);
        if (_library is null)
            _source.Visibility = Visibility.Collapsed;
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
        dialog.Opened += (_, _) =>
        {
            if (_cloneSource is null)
                _url.Focus(FocusState.Programmatic);
            else
                _search.Focus(FocusState.Programmatic);
        };
        foreach (TextBox box in new[] { _url, _name })
            box.KeyDown += (_, e) =>
            {
                if (e.Key != VirtualKey.Enter)
                    return;
                e.Handled = true;
                _ = StartAsync();
            };
        _registration = _request.WindowClosed.Register(() => _dispatcher.TryEnqueue(Stop));
        if (_library is not null)
            _library.Changed += OnProfilesChanged;
        dialog.Closed += (_, _) =>
        {
            _registration.Dispose();
            if (_library is not null)
                _library.Changed -= OnProfilesChanged;
            _spinnerTimer.Stop();
            _reposCancel?.Cancel();
            _reposTurn++;
        };
        return dialog;
    }

    private CancellationTokenRegistration _registration;

    /// <summary>Clone's final folder check runs (before git): Cancel then only closes.</summary>
    private bool _starting;

    /// <summary>A URL, a location, a folder name and no problem known, while nothing runs (the Mac's canClone: never
    /// into a typed folder name without a repository name), and with the GitHub source a listed repository picked
    /// (never a hidden typed URL).</summary>
    private bool CanSubmit() =>
        !IsRunning && !_starting && _parent.Length > 0 && _repoName.Length > 0 && UrlProblem() is null
        && FolderName.Length > 0 && CloneFlow.FolderNameProblem(FolderName) is null && _folderProblem is null
        && (_cloneSource is null || SelectedRepository() is not null);

    private void Refresh() => Dialog.IsPrimaryButtonEnabled = CanSubmit();

    /// <summary>Why the URL cannot be cloned; null when it can, is empty, or is a hidden typed URL the GitHub source
    /// does not clone.</summary>
    private string? UrlProblem()
    {
        string url = _url.Text.Trim();
        if (url.Length == 0 || (_cloneSource is not null && SelectedRepository() is null))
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
        // Again at the start (the list's rows refuse it already): a URL from a GitHub list clones only when it is https
        // on the loaded list's account host.
        if (_cloneSource is not null
            && (_repoList is not RepoList.Loaded listed || CloneRepos.CloneRefusal(url, listed.Account) is not null))
        {
            ShowProblem();
            return;
        }

        string parent = _parent;
        string name = FolderName;
        bool withSubmodules = _submodules.IsChecked == true;
        // A repository from a profile's GitHub list clones as that profile (read now: a list answer may come in
        // during the folder check below); a typed URL as the request says (the default profile).
        Guid? profileId = _cloneSource is null ? null : _repoProfileId;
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
        ProfileLibrary? library = _library;
        Func<CancellationToken, Task<CloneContext>> context = profileId is { } id && library is not null
            ? ct => ProfileContextAsync(_request.Context, library, id, ct)
            : _request.Context;
        Run = Task.Run(async () =>
        {
            CloneOutcome outcome = await CloneFlow.RunAsync(
                url, Path.Combine(parent, name), withSubmodules, context, line => Report(line, turn), token)
                .ConfigureAwait(false);
            // Before the tab opens, so its session resolves the repo to the profile it was cloned as (Remember reads
            // the disk: off the UI thread; the save itself is not waited for).
            if (outcome is CloneOutcome.Cloned cloned && profileId is { } remembered && library is not null)
            {
                try
                {
                    _ = library.UpdateAsync(store => store.Remember(remembered, cloned.Folder));
                }
                catch (Exception error)
                {
                    // The clone still opens, with the repo's default profile.
                    CrashLog.Recovered("Clone (profile not remembered)", error);
                }
            }

            return outcome;
        });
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
        _source.IsEnabled = enabled;
        foreach (Control control in new Control[] { _search, _repos, _reload, _tryAgain, _openSettings })
            control.IsEnabled = enabled;
    }

    /// <summary>What a repository from a profile's GitHub list clones as (the Mac's clone with its profileID): the
    /// request's git and environment, with profile <paramref name="profileId"/> (the default one when it was deleted)
    /// and its account tokens from Credential Manager, so <see cref="GitInvocation.CloneEnvironmentAsync"/> attaches
    /// the account's token only when the URL is https on that account's host. Off the UI thread.</summary>
    private static async Task<CloneContext> ProfileContextAsync(
        Func<CancellationToken, Task<CloneContext>> request, ProfileLibrary library, Guid profileId, CancellationToken ct)
    {
        CloneContext context = await request(ct).ConfigureAwait(false);
        ProfileStore? store = await library.LoadedAsync().ConfigureAwait(false);
        Profile? profile = store?.ProfileById(profileId) ?? store?.DefaultProfile;
        ct.ThrowIfCancellationRequested();
        IReadOnlyList<GitCredential> credentials =
            await HostingTokens.CredentialsAsync(profile, library.Credentials).ConfigureAwait(false);
        return context with { Profile = profile, Credentials = credentials };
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

    // The GitHub source.

    /// <summary>Segoe Fluent Icons: Refresh, Lock (a private repository), Library (a public one).</summary>
    private const string ReloadGlyph = "";
    private const string PrivateGlyph = "";
    private const string PublicGlyph = "";

    /// <summary>The account the GitHub source lists (the Mac's cloneAccount); null for the URL source, with no
    /// account, or before the profiles are read.</summary>
    private CloneAccount? ChosenAccount() =>
        _cloneSource is { } source && _library?.Store is { } store
            ? CloneRepos.Resolve(source.ProfileId, source.Host, store)
            : null;

    /// <summary>The source as the Source picker shows it: a GitHub source as the entry it resolves to.</summary>
    private GitHubSource? ShownSource()
    {
        if (_cloneSource is null)
            return null;
        CloneAccount? chosen = ChosenAccount();
        return new GitHubSource(chosen?.Profile.Id, chosen?.Account.Host);
    }

    /// <summary>The picked repository while it is still listed, can be cloned (<see cref="ListedRefusal"/>) and the URL
    /// box still holds its URL.</summary>
    private HostedCloneRepository? SelectedRepository() =>
        _repoList is RepoList.Loaded loaded && _selectedRepoId is { } id
            ? loaded.Repos.FirstOrDefault(repo =>
                repo.Id == id && string.Equals(repo.CloneURL, _url.Text, StringComparison.Ordinal)
                && CloneRepos.CloneRefusal(repo.CloneURL, loaded.Account) is null)
            : null;

    /// <summary>Why the listed <paramref name="repo"/> cannot be cloned (raw), null when it can: its clone URL must be
    /// https on the loaded list's account host (<see cref="CloneRepos.CloneRefusal"/>); refused without a loaded
    /// list.</summary>
    private string? ListedRefusal(HostedCloneRepository repo) =>
        _repoList is RepoList.Loaded loaded
            ? CloneRepos.CloneRefusal(repo.CloneURL, loaded.Account)
            : "The repository list is not loaded.";

    /// <summary>Fills the Source picker: "URL", then one entry per listed account of every profile (the default
    /// profile's first), or a lone "GitHub" (which says to connect an account) with none; the entry the source
    /// resolves to is selected. Items are only replaced when they changed (an open drop-down stays open); never a
    /// pick.</summary>
    private void UpdateSources()
    {
        if (_library is null)
            return;
        ProfileStore? store = _library.Store;
        IReadOnlyList<CloneAccount> accounts = store is null ? [] : CloneRepos.Accounts(store);
        var entries = new List<GitHubSource?> { null };
        if (accounts.Count == 0)
            entries.Add(new GitHubSource(null, null));
        else
            entries.AddRange(accounts.Select(each => new GitHubSource(each.Profile.Id, each.Account.Host)));
        List<string> titles = [.. entries.Select(entry => CloneRepos.SourceTitle(entry, store))];
        int selected = Math.Max(0, entries.IndexOf(ShownSource()));
        _updatingSources = true;
        try
        {
            if (!entries.SequenceEqual(_sourceEntries) || !titles.SequenceEqual(_source.Items.OfType<string>()))
            {
                _sourceEntries.Clear();
                _sourceEntries.AddRange(entries);
                _source.Items.Clear();
                foreach (string title in titles)
                    _source.Items.Add(title);
            }

            if (_source.SelectedIndex != selected)
                _source.SelectedIndex = selected;
        }
        finally
        {
            _updatingSources = false;
        }
    }

    /// <summary>The Source picker picked an entry (the user): the source switches unless it is the entry the source
    /// resolves to already.</summary>
    private void OnSourcePicked()
    {
        int index = _source.SelectedIndex;
        if (_updatingSources || index < 0 || index >= _sourceEntries.Count)
            return;
        GitHubSource? picked = _sourceEntries[index];
        if (!Equals(picked, ShownSource()))
            SetSource(picked);
    }

    /// <summary>The source switches in this turn: the URL box or the repository row shows, and a GitHub source loads
    /// its list in the background (its placeholder in the same frame).</summary>
    private void SetSource(GitHubSource? source)
    {
        _cloneSource = source;
        _sourceChosen = true;
        ShowSource();
        if (source is not null)
            LoadRepositoriesIfNeeded();
        ShowProblem();
    }

    private void ShowSource()
    {
        bool github = _cloneSource is not null;
        _url.Visibility = github ? Visibility.Collapsed : Visibility.Visible;
        _repoRow.Visibility = github ? Visibility.Visible : Visibility.Collapsed;
        ShowRepoList();
    }

    /// <summary>A connected GitHub account makes GitHub the source (the token read off the UI thread); not when the
    /// user picked a source or typed a URL meanwhile.</summary>
    private async Task DefaultToGitHubAsync()
    {
        if (_library is null)
            return;
        ProfileLibrary library = _library;
        bool connected = await Task.Run(() => CloneRepos.IsConnectedAsync(library));
        if (!connected || _closing || _sourceChosen || _url.Text.Length > 0 || IsRunning || _starting)
            return;
        SetSource(new GitHubSource(null, null));
        UpdateSources();
    }

    /// <summary>The profiles changed (read, a Settings edit, a sign-in): the picker follows them, and a GitHub source
    /// whose account changed or went loads its list again, as a missing or refused one does (the Mac's reload when
    /// Settings closes). UI thread.</summary>
    private void OnProfilesChanged(object? sender, EventArgs e)
    {
        if (_closing)
            return;
        UpdateSources();
        if (_cloneSource is not null && !IsRunning && !_starting)
            LoadRepositoriesIfNeeded();
    }

    /// <summary>Loads the repositories unless they are loading or loaded already. Another profile picked, or the
    /// profile's account changed or went (once the profiles are read): its list replaces the shown one (the
    /// placeholder in the same turn), and the pick from the shown one goes.</summary>
    private void LoadRepositoriesIfNeeded()
    {
        CloneAccount? chosen = ChosenAccount();
        if (_library?.Store is not null && (chosen?.Profile.Id != _repoProfileId || chosen?.Account != _repoAccount))
        {
            if (SelectedRepository() is not null)
            {
                _url.Text = string.Empty;
                OnUrlChanged();
            }

            _selectedRepoId = null;
            _isRefreshing = false;
            _repoList = new RepoList.Idle();
            LoadRepositories();
            return;
        }

        if (_repoList is RepoList.Idle or RepoList.NotConnected or RepoList.Failed { Reconnect: true })
            LoadRepositories();
    }

    /// <summary>Loads the list (again: the reload and Try Again buttons) off the UI thread; a newer load or the
    /// dialog's close drops this one's answer. Loaded repositories stay listed while a reload runs.</summary>
    private void LoadRepositories()
    {
        if (_cloneSource is not { } source)
            return;
        _reposCancel?.Cancel();
        _reposCancel = new CancellationTokenSource();
        int turn = ++_reposTurn;
        // Before the profiles are read: the answer says which profile and account it listed.
        CloneAccount? chosen = ChosenAccount();
        _repoProfileId = chosen?.Profile.Id;
        _repoAccount = chosen?.Account;
        if (_repoList is RepoList.Loaded)
            _isRefreshing = true;
        else
            _repoList = new RepoList.Loading();
        ShowRepoList();
        Refresh();
        _ = FinishLoadAsync(source, turn, _reposCancel.Token);
    }

    private async Task FinishLoadAsync(GitHubSource source, int turn, CancellationToken ct)
    {
        (CloneAccount? Chosen, RepoList List) result;
        ProfileLibrary? library = _library;
        try
        {
            result = await Task.Run(() => CloneRepos.FetchAsync(library, source, ct), ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (turn != _reposTurn || _closing)
            return;
        _isRefreshing = false;
        _repoProfileId = result.Chosen?.Profile.Id;
        _repoAccount = result.Chosen?.Account;
        _repoList = result.List;
        UpdateSources();
        ShowRepoList();
        ShowProblem();
    }

    /// <summary>The repository row as the list stands: a skeleton (and the spinner after SpinnerDelay) while it loads;
    /// the count, the host's hint, the search box and the list once loaded (with the reload button, or the spinner
    /// while a reload runs); why it cannot be listed with Try Again and Open Settings otherwise. Every host text is
    /// sanitized.</summary>
    private void ShowRepoList()
    {
        RepoList list = _repoList;
        bool loading = list is RepoList.Idle or RepoList.Loading;
        bool loaded = list is RepoList.Loaded;
        _repoSkeleton.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        _search.Visibility = loaded ? Visibility.Visible : Visibility.Collapsed;
        _reload.Visibility = loaded && !_isRefreshing ? Visibility.Visible : Visibility.Collapsed;
        SetSpinner(_cloneSource is not null && (loading || _isRefreshing));
        // Also on a missing token (a Windows addition): a reconnect of the same account leaves the profiles as they
        // were, so no change reloads the list.
        _tryAgain.Visibility = list is RepoList.Failed or RepoList.NotConnected { Account: not null }
            ? Visibility.Visible
            : Visibility.Collapsed;
        _openSettings.Visibility = _request.OpenIntegrations is not null
            && list is RepoList.NotConnected or RepoList.Failed { Reconnect: true }
                ? Visibility.Visible
                : Visibility.Collapsed;
        _repoActions.Visibility = _tryAgain.Visibility == Visibility.Visible || _openSettings.Visibility == Visibility.Visible
            ? Visibility.Visible
            : Visibility.Collapsed;
        switch (list)
        {
            case RepoList.Loaded shown:
                string count = shown.Repos.Count == 1 ? "1 repository" : $"{shown.Repos.Count} repositories";
                SettingsRows.SetCaption(_repoCaption, count + "\n" + CloneRepos.AccessHint(shown.Account.Kind), null);
                break;
            case RepoList.NotConnected { Account: { } account }:
                SettingsRows.SetCaption(_repoCaption, DisplayText.Sanitize(
                    $"The token for {account.Login} is missing. Reconnect in Settings › Integrations.", 400), null);
                break;
            case RepoList.NotConnected:
                SettingsRows.SetCaption(_repoCaption, "Connect a GitHub account in Settings › Integrations.", null);
                break;
            case RepoList.Failed failed:
                SettingsRows.SetCaption(_repoCaption, null, DisplayText.Sanitize(DisplayText.RedactSecrets(failed.Message), 400));
                break;
            default:
                SettingsRows.SetCaption(_repoCaption, null, null);
                break;
        }

        if (!loaded)
        {
            _repos.Visibility = Visibility.Collapsed;
            _reposEmpty.Visibility = Visibility.Collapsed;
            _showingRepos = true;
            try
            {
                _repos.ItemsSource = null;
            }
            finally
            {
                _showingRepos = false;
            }
        }
        else if (!ReferenceEquals(_repos.Tag, list))
        {
            // A new list: shown through the search's filter.
            _repos.Tag = list;
            _ = FilterAsync();
        }
    }

    private void SetSpinner(bool on)
    {
        _spinner.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (_spinner.IsActive == on)
            return;
        _spinner.IsActive = on;
        _spinner.Opacity = 0;
        _spinnerTimer.Stop();
        if (on)
            _spinnerTimer.Start();
    }

    /// <summary>Shows the loaded repositories the search hits, grouped by owner (an empty search at once, a query
    /// filtered off the UI thread; a newer query or list drops an older answer), the picked one selected.</summary>
    private async Task FilterAsync()
    {
        int turn = ++_filterTurn;
        if (_repoList is not RepoList.Loaded loaded)
            return;
        string query = _search.Text;
        IReadOnlyList<RepoGroup> shown = query.Trim().Length == 0
            ? CloneRepos.Groups(loaded.Account, loaded.Repos)
            : await Task.Run(() => CloneRepos.Filter(CloneRepos.Groups(loaded.Account, loaded.Repos), query));
        if (turn != _filterTurn || _closing || !ReferenceEquals(_repoList, loaded))
            return;
        var items = new List<object>();
        foreach (RepoGroup group in shown)
        {
            items.Add(new OwnerHeader(group.Owner));
            items.AddRange(group.Repos);
        }

        HostedCloneRepository? selected = SelectedRepository();
        _showingRepos = true;
        try
        {
            _repos.ItemsSource = items;
            _repos.SelectedItem = selected is not null && items.Contains(selected) ? selected : null;
        }
        finally
        {
            _showingRepos = false;
        }

        if (_repos.SelectedItem is { } item)
            _repos.ScrollIntoView(item);
        bool none = items.Count == 0;
        _repos.Visibility = none ? Visibility.Collapsed : Visibility.Visible;
        _reposEmpty.Text = loaded.Repos.Count == 0
            ? "No repository."
            : DisplayText.Sanitize($"No repository matches \"{query.Trim()}\".", 300);
        _reposEmpty.Visibility = none ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>A repository picked in the list (a click, or Up/Down in the search box): its URL goes into the URL box,
    /// so the folder name and the clone work as for a typed URL (the Mac's selectRepository).</summary>
    private void OnRepoPicked()
    {
        if (_showingRepos)
            return;
        if (_repos.SelectedItem is not HostedCloneRepository repo || ListedRefusal(repo) is not null)
        {
            // An owner's header, or a repository whose clone URL is not https on the account's host, is never a pick:
            // the pick stays.
            if (_repos.SelectedItem is OwnerHeader or HostedCloneRepository)
            {
                _showingRepos = true;
                try
                {
                    _repos.SelectedItem = SelectedRepository();
                }
                finally
                {
                    _showingRepos = false;
                }
            }

            return;
        }

        if (repo.Id == _selectedRepoId && SelectedRepository() is not null)
            return;
        _selectedRepoId = repo.Id;
        _url.Text = repo.CloneURL;
        OnUrlChanged();
    }

    /// <summary>The search box: Up/Down move the pick through the shown repositories, stopping at the ends; Enter
    /// picks the first one when none is picked, and never starts the clone.</summary>
    private void OnSearchKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Down:
                e.Handled = true;
                Move(1);
                break;
            case VirtualKey.Up:
                e.Handled = true;
                Move(-1);
                break;
            case VirtualKey.Enter:
                e.Handled = true;
                if (_repos.SelectedItem is not HostedCloneRepository)
                    Move(1);
                break;
        }
    }

    private void Move(int step)
    {
        if (_repos.ItemsSource is not List<object> items)
            return;
        List<int> rows =
        [
            .. Enumerable.Range(0, items.Count)
                .Where(index => items[index] is HostedCloneRepository repo && ListedRefusal(repo) is null),
        ];
        if (rows.Count == 0)
            return;
        int current = rows.IndexOf(_repos.SelectedIndex);
        int next = current < 0 ? (step > 0 ? 0 : rows.Count - 1) : Math.Clamp(current + step, 0, rows.Count - 1);
        _repos.SelectedIndex = rows[next];
        _repos.ScrollIntoView(items[rows[next]]);
    }

    /// <summary>Each container is made here with its own row element (kept in its Tag; no XAML template).</summary>
    private static void OnChoosingRepoContainer(ListViewBase sender, ChoosingItemContainerEventArgs args)
    {
        if (args.ItemContainer is not ListViewItem { Tag: RepoRow })
        {
            var row = new RepoRow();
            args.ItemContainer = new ListViewItem
            {
                Content = row,
                Tag = row,
                MinHeight = 28,
                Padding = new Thickness(8, 0, 8, 0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
        }

        args.IsContainerPrepared = true;
    }

    private void OnRepoContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.ItemContainer is not ListViewItem { Tag: RepoRow row } container)
            return;
        if (!ReferenceEquals(container.Content, row))
            container.Content = row;
        switch (args.Item)
        {
            case OwnerHeader header:
                row.ShowOwner(header.Owner);
                container.IsEnabled = false;
                AutomationProperties.SetName(container, DisplayText.ForAutomation(header.Owner));
                ToolTipService.SetToolTip(container, null);
                break;
            case HostedCloneRepository repo:
                row.ShowRepo(repo);
                // A clone URL that is not https on the account's host: shown, never picked, with the reason.
                string? refusal = ListedRefusal(repo);
                container.IsEnabled = refusal is null;
                string named = repo.IsPrivate ? repo.FullName + ", private" : repo.FullName;
                AutomationProperties.SetName(
                    container, DisplayText.ForAutomation(refusal is null ? named : $"{named}, {refusal}"));
                ToolTipService.SetToolTip(container, DisplayText.Sanitize(refusal ?? repo.FullName));
                break;
        }

        args.Handled = true;
    }

    /// <summary>An owner's header in the list (not a pick).</summary>
    private sealed record OwnerHeader(string Owner);

    /// <summary>One row of the list: an owner's name in capitals, or a repository's name with its lock or book
    /// icon.</summary>
    private sealed partial class RepoRow : StackPanel
    {
        private readonly FontIcon _icon = new() { FontSize = 11, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _text = new()
        {
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
        };

        public RepoRow()
        {
            Orientation = Orientation.Horizontal;
            Spacing = 6;
            Children.Add(_icon);
            Children.Add(_text);
        }

        public void ShowOwner(string owner)
        {
            _icon.Visibility = Visibility.Collapsed;
            _text.Text = DisplayText.Sanitize(owner).ToUpperInvariant();
            _text.FontSize = SettingsRows.CaptionSize;
            _text.Opacity = 0.7;
        }

        public void ShowRepo(HostedCloneRepository repo)
        {
            _icon.Visibility = Visibility.Visible;
            _icon.Glyph = repo.IsPrivate ? PrivateGlyph : PublicGlyph;
            _text.Text = DisplayText.Sanitize(repo.Name);
            _text.FontSize = 13;
            _text.Opacity = 1;
        }
    }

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
