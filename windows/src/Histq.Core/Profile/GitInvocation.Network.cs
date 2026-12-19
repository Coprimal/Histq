// The network accesses of GitInvocation: token-carrying commands (Network) and fetches nobody clicked
// (BackgroundFetch), the token gate that decides which command may carry a token, and the pre-push wrapper that keeps
// the token from the repo's own hook. Ported from GitInvocation.swift at 24127bc.
//
// A fetch nobody clicked (auto-fetch) gets its own block, because it is network and runs on a timer in a repo that may
// be downloaded: only the ssh, https and git transports (no `file`, `ext` or remote helper, so a repo's `uploadpack`,
// `insteadOf` or `vcs` cannot run a local command), no git proxy command, no alternate refs command, no hooks, no
// fsmonitor, no submodule fetch, no prompt or askpass (an askpass that fails also beats a repo's `core.askPass`), no
// cookie file written, no gc or maintenance, an ssh that gives up on a dead host, and only the credential helpers of the
// user's own config (system, global): the list is reset and refilled after the repo's `credential.*helper` entries, and
// they run non-interactively (`GCM_INTERACTIVE=never`, `credential.interactive=never`; user decision 2026-12-01). A repo
// that sets its own `http.*` or `remote.<name>.proxy` config is not fetched in the background at all
// (BackgroundFetchError), since those keys could send the user's credentials to a third party.
//
// The profile's account tokens (GitCredential, one per host) reach git only for network commands: for the credential at
// index <n>, env vars `HISTQ_GIT_TOKEN_<n>` and `HISTQ_GIT_USER_<n>` and a credential helper for its host alone,
// `credential.https://<host>.helper` reset and then set to a shell function that prints the two variables. An Azure
// DevOps credential instead gets its host's helper reset with none after it, `http.https://<host>/.extraHeader` reset and
// then set to `Authorization: Bearer <token>`, and `http.https://<host>/.followRedirects` false. A token or a username is
// never in an argument or a config file (the header is command-scope config, an environment variable), and reads, local
// writes and the terminal never get them. A command gets a token only when the gate (NetworkTokenAsync) lets it: every
// URL it contacts, after `insteadOf` and `pushInsteadOf`, is `https://<host>/...` for the host of one of the credentials,
// the repo's own config sets no network key, and no remote group shadows a fetched remote.
//
// Windows forms: GIT_ASKPASS and SSH_ASKPASS are histq-askpass.exe next to the app (exit 1, the form of the Mac's
// /usr/bin/false; a missing exe fails closed with AskPassMissingError, never a prompt), with SSH_ASKPASS_REQUIRE=never
// and GIT_PROXY_COMMAND empty in both accesses; `core.hooksPath` is NoHooksPath (NUL) where the Mac has /dev/null; the
// pre-push wrapper lives in an owner-only `%TEMP%\Histq\hooks-<random>` folder, a link there is refused, its script is
// run by Git for Windows' sh from its shebang (no chmod) and its paths are sh-quoted in C:/ form.
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Histq.Core;

/// <summary>
/// histq-askpass.exe is not next to the app, so no network environment is built: git would otherwise fall back to a
/// prompt. Windows only (the Mac's askpass is /usr/bin/false, always there).
/// </summary>
public sealed class AskPassMissingError(string path)
    : Exception("histq-askpass.exe is missing next to Histq, so git network commands do not run.")
{
    /// <summary>Where the exe was looked for.</summary>
    public string Path { get; } = path;
}

public static partial class GitInvocation
{
    /// <summary>What a token-carrying command runs as. Ported from GitInvocation.swift at 24127bc (NetworkKind).</summary>
    public abstract record NetworkKind
    {
        private NetworkKind()
        {
        }

        /// <summary>A fetch or a clone: no hook runs.</summary>
        public sealed record Fetch : NetworkKind;

        /// <summary>
        /// A push: <c>core.hooksPath</c> is <paramref name="HooksPath"/>, a folder whose only hook runs the repo's own
        /// pre-push hook without the token (<see cref="PrePushHooksFolderAsync"/>), so the reference-transaction hook git
        /// runs as it updates <c>refs/remotes/...</c> stays off.
        /// </summary>
        public sealed record Push(string HooksPath) : NetworkKind;
    }

    /// <summary>One config entry as git lists it: <c>credential.https://github.com.helper</c> and its value.</summary>
    public readonly record struct ConfigEntry(string Key, string Value);

    /// <summary>The repo is not fetched in the background. Ported from GitInvocation.swift at 24127bc (BackgroundFetchError).</summary>
    public sealed class BackgroundFetchError(IReadOnlyList<string> keys)
        : Exception("The repository sets its own network config, so it is not fetched in the background."),
            IEquatable<BackgroundFetchError>
    {
        /// <summary>The <c>http.*</c> or <c>remote.&lt;name&gt;.proxy</c> keys the repo's own config sets (raw: sanitize to show them).</summary>
        public IReadOnlyList<string> Keys { get; } = keys;

        public bool Equals(BackgroundFetchError? other) =>
            other is not null && Keys.SequenceEqual(other.Keys, StringComparer.Ordinal);

        public override bool Equals(object? obj) => Equals(obj as BackgroundFetchError);

        public override int GetHashCode() => Keys.Count;
    }

    /// <summary>What a network command contacts, for <see cref="NetworkTokenAsync"/>. Ported from GitInvocation.swift at 24127bc.</summary>
    public abstract record NetworkTarget
    {
        private NetworkTarget()
        {
        }

        /// <summary>A fetch from these remotes (by name): every fetch URL of each.</summary>
        public sealed record Fetch(IReadOnlyList<string> Remotes) : NetworkTarget
        {
            public bool Equals(Fetch? other) =>
                other is not null && Remotes.SequenceEqual(other.Remotes, StringComparer.Ordinal);

            public override int GetHashCode() => Remotes.Count;
        }

        /// <summary>A push to this remote (by name): every push URL (<c>pushurl</c>, else <c>url</c>).</summary>
        public sealed record Push(string Remote) : NetworkTarget;

        /// <summary>
        /// A clone of this URL: there is no repository yet. The Mac's <c>clone(url:)</c> (C# records cannot have a member
        /// named <c>Clone</c>).
        /// </summary>
        public sealed record CloneUrl(string Url) : NetworkTarget;

        /// <summary>
        /// A fetch (or clone) of the submodule at this path (relative to the top of the repo's worktree, as in
        /// <c>.gitmodules</c>), one level only: the URL the repo's config gives it and, once it has a git folder, every
        /// fetch URL of that repo.
        /// </summary>
        public sealed record Submodule(string Path) : NetworkTarget;
    }

    /// <summary>Whether a network command gets credentials, which, and why not. Ported from GitInvocation.swift at 24127bc.</summary>
    public abstract record TokenDecision
    {
        private TokenDecision()
        {
        }

        /// <summary>
        /// Every URL is <c>https://&lt;host&gt;/...</c> for the host of one of these credentials (the usable ones whose
        /// host a URL reaches, no other; hosts as <see cref="HostingHttp.ValidatedHost"/> gives them; an
        /// <c>&lt;org&gt;.visualstudio.com</c> URL gets the Azure DevOps credential with that host) and the repo sets no
        /// network key of its own.
        /// </summary>
        public sealed record Attach(IReadOnlyList<GitCredential> Credentials) : TokenDecision
        {
            public bool Equals(Attach? other) => other is not null && Credentials.SequenceEqual(other.Credentials);

            public override int GetHashCode() => Credentials.Count;
        }

        /// <summary>No credential <see cref="UsableCredentials"/> keeps.</summary>
        public sealed record NoToken : TokenDecision;

        /// <summary>
        /// The repo's own config sets these keys (<c>credential.*</c>, <c>http.*</c>, <c>remote.&lt;name&gt;.proxy</c>,
        /// <c>url.&lt;base&gt;.insteadof</c>, <c>url.&lt;base&gt;.pushinsteadof</c>), any of which could send the token
        /// elsewhere.
        /// </summary>
        public sealed record RepoNetworkConfig(IReadOnlyList<string> Keys) : TokenDecision
        {
            public bool Equals(RepoNetworkConfig? other) =>
                other is not null && Keys.SequenceEqual(other.Keys, StringComparer.Ordinal);

            public override int GetHashCode() => Keys.Count;
        }

        /// <summary>
        /// A fetch of the remote <paramref name="Name"/>, which a remote group of the same name
        /// (<c>remotes.&lt;name&gt;</c>, in any config scope) shadows: <c>git fetch &lt;name&gt;</c> would fetch the
        /// group's members, URLs the gate did not check.
        /// </summary>
        public sealed record RemoteGroup(string Name) : TokenDecision;

        /// <summary>A URL the command contacts is not <c>https://&lt;host&gt;/...</c> for any credential's host (or there is none).</summary>
        public sealed record OtherUrl : TokenDecision;

        /// <summary>Git could not list the config or the URLs: no token, as for any doubt.</summary>
        public sealed record LookupFailed : TokenDecision;

        /// <summary>
        /// The repo has submodules and these recursion keys are on (<c>submodule.recurse</c>,
        /// <c>fetch.recursesubmodules</c>, <c>push.recursesubmodules</c>): a token-carrying command never recurses, so
        /// it runs without the token, recursing as the user set.
        /// </summary>
        public sealed record SubmoduleRecursion(IReadOnlyList<string> Keys) : TokenDecision
        {
            public bool Equals(SubmoduleRecursion? other) =>
                other is not null && Keys.SequenceEqual(other.Keys, StringComparer.Ordinal);

            public override int GetHashCode() => Keys.Count;
        }
    }

    /// <summary>The file name of the askpass program shipped next to the app on Windows.</summary>
    internal const string AskPassFileName = "histq-askpass.exe";

    private static volatile string? _askPassOverride;

    /// <summary>
    /// Tests only: the askpass program <see cref="AskPassProgram"/> takes instead of the installed one, for the whole
    /// process (the Core test assembly's module initializer sets it from <c>HISTQ_ASKPASS_EXE</c>); a missing file
    /// fails closed as the installed one does.
    /// </summary>
    internal static string? AskPassOverride
    {
        get => _askPassOverride;
        set => _askPassOverride = value;
    }

    /// <summary>histq-askpass.exe next to the running app, looked up once; null when it is not there.</summary>
    private static readonly Lazy<string?> InstalledAskPass = new(() =>
    {
        var path = System.IO.Path.Combine(AppContext.BaseDirectory, AskPassFileName);
        return File.Exists(path) ? path : null;
    });

    /// <summary>
    /// The <c>GIT_ASKPASS</c> and <c>SSH_ASKPASS</c> of the network accesses: <see cref="AskPassOverride"/> when set
    /// (throws <see cref="AskPassMissingError"/> when that file is missing); on Windows histq-askpass.exe next to the
    /// app (throws <see cref="AskPassMissingError"/> when it is missing, so no network command runs with a prompt
    /// fallback); elsewhere <c>/usr/bin/false</c>, as on the Mac.
    /// </summary>
    internal static string AskPassProgram =>
        AskPassOverride is { } overridden
            ? File.Exists(overridden) ? overridden : throw new AskPassMissingError(overridden)
            : OperatingSystem.IsWindows()
                ? InstalledAskPass.Value
                  ?? throw new AskPassMissingError(System.IO.Path.Combine(AppContext.BaseDirectory, AskPassFileName))
                : "/usr/bin/false";

    private const string BackgroundSshOptions = " -o ConnectTimeout=15 -o ServerAliveInterval=15 -o ServerAliveCountMax=2";

    /// <summary>
    /// The block of a network access (<see cref="Access.Network"/>, <see cref="Access.BackgroundFetch"/>) and its
    /// credentials, added to <paramref name="env"/> and <paramref name="config"/> after the profile (and before the
    /// config is appended). Ported from GitInvocation.swift at 24127bc (environment: backgroundFetch, network and the
    /// credentials, last so no helper entry of any scope comes after the reset for a credential's host).
    /// </summary>
    private static void AddNetworkBlock(
        Access access, IReadOnlyList<GitCredential> credentials, Dictionary<string, string> env,
        List<(string Key, string Value)> config)
    {
        // First, so a missing askpass fails before anything else is decided.
        var askPass = AskPassProgram;
        // Set but empty: git then ignores every `core.gitProxy` and connects to a git:// host itself.
        env["GIT_PROXY_COMMAND"] = "";
        env["GIT_ASKPASS"] = askPass;
        env["SSH_ASKPASS"] = askPass;
        env["SSH_ASKPASS_REQUIRE"] = "never";
        if (access is Access.BackgroundFetchAccess background)
        {
            env["GIT_ALLOW_PROTOCOL"] = "ssh:https:git";
            env["GIT_SSH_COMMAND"] += BackgroundSshOptions;
            env["GCM_INTERACTIVE"] = "never";
            config.AddRange(BackgroundFetchConfig);
            // An empty helper clears the list git built so far (every scope and URL, the repo's included); the user's
            // own helpers then come back in their order, never interactive.
            config.Add(("credential.helper", ""));
            config.AddRange(background.CredentialHelpers.Select(entry => (entry.Key, entry.Value)));
            config.Add(("credential.interactive", "never"));
        }
        else if (access is Access.NetworkAccess network)
        {
            // https alone: the gate checked the URLs, and a repo's `remote.<name>.vcs` names a helper of its own.
            env["GIT_ALLOW_PROTOCOL"] = "https";
            config.AddRange(TokenNetworkConfig);
            if (network.Kind is NetworkKind.Push push)
            {
                // A signed push would run `gpg.program`, which the repo may set.
                config.Add(("core.hooksPath", push.HooksPath));
                config.Add(("push.gpgSign", "false"));
            }
            else
            {
                config.Add(("core.hooksPath", NoHooksPath));
            }
        }

        var usable = UsableCredentials(credentials);
        if (usable.Count == 0)
        {
            return;
        }

        if (access is Access.NetworkAccess)
        {
            // No helper but the token's, so none of the user's (or another host's after a redirect) runs in an
            // environment that holds the variable.
            config.Add(("credential.helper", ""));
        }
        else
        {
            // The gate let every remote through as https: no other transport.
            env["GIT_ALLOW_PROTOCOL"] = "https";
        }

        for (var index = 0; index < usable.Count; index++)
        {
            var credential = usable[index];
            var key = "credential.https://" + credential.Host + ".helper";
            if (credential.Kind == HostingKind.AzureDevOps)
            {
                var http = "http.https://" + credential.Host + "/";
                config.Add((key, ""));
                config.Add((http + ".followRedirects", "false"));
                config.Add((http + ".extraHeader", ""));
                config.Add((http + ".extraHeader", "Authorization: Bearer " + credential.Token));
                continue;
            }

            env[Indexed("HISTQ_GIT_TOKEN_", index)] = credential.Token;
            env[Indexed("HISTQ_GIT_USER_", index)] = credential.GitUsername;
            config.Add((key, ""));
            config.Add((key, TokenHelper(index)));
        }
    }

    /// <summary>
    /// The shell-function helper git runs for the host of the credential at <paramref name="index"/>: it answers
    /// <c>get</c> with the username and token read from <c>HISTQ_GIT_USER_&lt;index&gt;</c> and
    /// <c>HISTQ_GIT_TOKEN_&lt;index&gt;</c> (expanded by the shell, so neither is in an argument nor in the helper's
    /// text; <c>printf '%s'</c> prints them as they are) and ignores <c>store</c> and <c>erase</c>. Only the index, a
    /// number, is in the text. Ported from GitInvocation.swift at 24127bc (tokenHelper).
    /// </summary>
    public static string TokenHelper(int index)
    {
        var n = index.ToString(CultureInfo.InvariantCulture);
        return "!f() { test \"$1\" = get && printf 'username=%s\\npassword=%s\\n' \"$HISTQ_GIT_USER_" + n + "\" "
               + "\"$HISTQ_GIT_TOKEN_" + n + "\"; }; f";
    }

    /// <summary>
    /// The credentials git may get, in order, each with its host as <see cref="HostingHttp.ValidatedHost"/> gives it
    /// (lowercase, with its port if it has one); the position in this list is the <c>&lt;n&gt;</c> of its variables. A
    /// credential is dropped when its host could widen or bend the config key, its token could break the helper's
    /// output lines (<see cref="HostingHttp.IsUsableToken"/>) or, but for Azure DevOps, its username or the one the
    /// helper answers is not <see cref="GitCredential.IsSafeUsername"/>; a second credential for a host already listed
    /// is dropped too. Ported from GitInvocation.swift at 24127bc (usableCredentials).
    /// </summary>
    internal static List<GitCredential> UsableCredentials(IReadOnlyList<GitCredential> credentials)
    {
        var usable = new List<GitCredential>();
        foreach (var credential in credentials)
        {
            if (HostingHttp.ValidatedHost(credential.Host) is not { } host
                || !HostingHttp.IsUsableToken(credential.Token)
                || (credential.Kind != HostingKind.AzureDevOps
                    && !(GitCredential.IsSafeUsername(credential.Username)
                         && GitCredential.IsSafeUsername(credential.GitUsername)))
                || usable.Any(kept => kept.Host == host))
            {
                continue;
            }

            usable.Add(credential with { Host = host });
        }

        return usable;
    }

    /// <summary>
    /// The <c>credential.helper</c> and <c>credential.&lt;url&gt;.helper</c> entries (empty resets included, in git's
    /// order) of every scope git reads in <paramref name="cwd"/> but the repo's own (<c>local</c>, <c>worktree</c>):
    /// system, global, command and <c>unknown</c>. A valueless entry is skipped; a value that is not valid UTF-8 and any
    /// git failure but "no match" throw, so a fetch never runs with a partial list. Throws
    /// <see cref="BackgroundFetchError"/> when the repo's own scopes set any <c>http.*</c> key or a
    /// <c>remote.&lt;name&gt;.proxy</c>. Pass a read environment as <paramref name="env"/>. Ported from
    /// GitInvocation.swift at 24127bc (credentialHelpers).
    /// </summary>
    public static async Task<IReadOnlyList<ConfigEntry>> CredentialHelpersAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        var listing = await NetworkConfigAsync(runner, cwd, env, ct).ConfigureAwait(false);
        // The repo's own helpers are dropped by the reset and its `url.*` rewrites are checked by the transport list;
        // its http and proxy keys stop the fetch.
        var blocking = listing.RepoKeys
            .Where(key => !key.StartsWith("credential.", StringComparison.Ordinal)
                          && !key.StartsWith("url.", StringComparison.Ordinal))
            .ToList();
        if (blocking.Count > 0)
        {
            throw new BackgroundFetchError(blocking);
        }

        return listing.Helpers;
    }

    private static readonly HashSet<string> UserScopes = new(StringComparer.Ordinal) { "system", "global", "command", "unknown" };

    /// <summary>
    /// One listing of the network config git reads in <paramref name="cwd"/> (under a read environment, so it runs
    /// nothing): the user's own credential helper entries, and every <c>credential.*</c>, <c>http.*</c>,
    /// <c>remote.&lt;name&gt;.proxy</c>, <c>url.&lt;base&gt;.insteadOf</c> and <c>url.&lt;base&gt;.pushInsteadOf</c> key
    /// the repo's own scopes set (valueless keys too), as git canonicalizes them. Ported from GitInvocation.swift at
    /// 24127bc (networkConfig).
    /// </summary>
    private static async Task<(List<ConfigEntry> Helpers, List<string> RepoKeys)> NetworkConfigAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        const string pattern = @"^(credential\..*|http\..*|remote\..*\.proxy|url\..*\.(insteadof|pushinsteadof))$";
        var result = await runner.RunAsync(
            ["config", "-z", "--show-scope", "--get-regexp", pattern], cwd, env,
            timeout: TimeSpan.FromSeconds(10), allowedExitCodes: [0, 1], ct: ct).ConfigureAwait(false);
        var credentialPrefix = "credential."u8.ToArray();
        var helperSuffix = ".helper"u8.ToArray();
        var helpers = new List<ConfigEntry>();
        var repoKeys = new List<string>();
        // `<scope>\0<key>\n<value>\0` per entry; a valueless entry has no `\n<value>`.
        var fields = SplitOnNulKeepingEmpty(result.Stdout);
        var index = 0;
        while (index + 1 < fields.Count)
        {
            var scope = Encoding.UTF8.GetString(fields[index].Span);
            var entry = fields[index + 1].Span;
            index += 2;
            var newline = entry.IndexOf((byte)'\n');
            var keyBytes = newline < 0 ? entry : entry[..newline];
            if (!UserScopes.Contains(scope))
            {
                repoKeys.Add(Encoding.UTF8.GetString(keyBytes));
                continue;
            }

            // `credential.helper` or `credential.<url>.helper`; the user's other keys are theirs to keep.
            var isHelper = keyBytes.StartsWith(credentialPrefix)
                           && (keyBytes.SequenceEqual("credential.helper"u8) || keyBytes.EndsWith(helperSuffix));
            if (!isHelper || newline < 0)
            {
                continue;
            }

            var key = DecodeUTF8(keyBytes);
            var value = DecodeUTF8(entry[(newline + 1)..]);
            if (key is null || value is null)
            {
                throw new ReadSafetyError(ReadSafetyErrorKind.CredentialHelperNotUTF8);
            }

            helpers.Add(new ConfigEntry(key, value));
        }

        return (helpers, repoKeys);
    }

    // MARK: - Token gate

    /// <summary>
    /// The gate of the credentials: <see cref="TokenDecision.Attach"/> only when <see cref="UsableCredentials"/> keeps
    /// one, the repo in <paramref name="cwd"/> sets no network key of its own nor, with submodules, a recursion key that
    /// is on (not for a clone, nor for a submodule fetch, whose caller never recurses), no remote a fetch names is also
    /// the name of a remote group in any config scope, and every URL <paramref name="target"/> contacts passes
    /// <see cref="IsTokenUrl"/> (a bare username for a Bitbucket or Azure DevOps account) for the host of one of them, or
    /// is an Azure account's legacy <c>https://&lt;org&gt;.visualstudio.com/...</c>, after the rewrites git applies
    /// (<c>remote get-url</c>: <c>insteadOf</c>, and <c>pushInsteadOf</c> for a push; <c>ls-remote --get-url</c> for a
    /// clone). All or nothing. The attached credentials are those of the hosts the URLs reach alone. The git runs read
    /// config only, under a read environment (no transport at all), so the gate never touches the network; a clone's URL
    /// is resolved in the system drive's root (<c>/</c> off Windows), where no repository's config applies, and the URL
    /// as typed must pass too. Ported from GitInvocation.swift at 24127bc (networkToken).
    /// </summary>
    public static async Task<TokenDecision> NetworkTokenAsync(
        NetworkTarget target, IReadOnlyList<GitCredential> credentials, IReadOnlyDictionary<string, string> @base,
        GitRunner runner, string cwd, CancellationToken ct = default)
    {
        var usable = UsableCredentials(credentials);
        if (usable.Count == 0)
        {
            return new TokenDecision.NoToken();
        }

        var listingEnv = Environment(null, @base, Access.Read([]));
        var urls = new List<string>();
        try
        {
            switch (target)
            {
                case NetworkTarget.CloneUrl clone:
                {
                    var resolved = await runner.RunAsync(
                        ["ls-remote", "--get-url", "--end-of-options", clone.Url], RootFolder, listingEnv,
                        timeout: TimeSpan.FromSeconds(10), ct: ct).ConfigureAwait(false);
                    urls.Add(clone.Url);
                    urls.AddRange(Lines(resolved.Stdout));
                    break;
                }

                case NetworkTarget.Fetch fetch:
                {
                    var keys = (await NetworkConfigAsync(runner, cwd, listingEnv, ct).ConfigureAwait(false)).RepoKeys;
                    if (keys.Count > 0)
                    {
                        return new TokenDecision.RepoNetworkConfig(keys);
                    }

                    var groups = await RemoteGroupsAsync(runner, cwd, listingEnv, ct).ConfigureAwait(false);
                    if (fetch.Remotes.FirstOrDefault(groups.Contains) is { } shadowed)
                    {
                        return new TokenDecision.RemoteGroup(shadowed);
                    }

                    foreach (var remote in fetch.Remotes)
                    {
                        urls.AddRange(await RemoteUrlsAsync(remote, push: false, runner, cwd, listingEnv, ct)
                            .ConfigureAwait(false));
                    }

                    break;
                }

                case NetworkTarget.Push push:
                {
                    var keys = (await NetworkConfigAsync(runner, cwd, listingEnv, ct).ConfigureAwait(false)).RepoKeys;
                    if (keys.Count > 0)
                    {
                        return new TokenDecision.RepoNetworkConfig(keys);
                    }

                    urls = await RemoteUrlsAsync(push.Remote, push: true, runner, cwd, listingEnv, ct).ConfigureAwait(false);
                    break;
                }

                case NetworkTarget.Submodule submodule:
                {
                    var keys = (await NetworkConfigAsync(runner, cwd, listingEnv, ct).ConfigureAwait(false)).RepoKeys;
                    if (keys.Count > 0)
                    {
                        return new TokenDecision.RepoNetworkConfig(keys);
                    }

                    if (await SubmoduleUrlsAsync(submodule.Path, runner, cwd, listingEnv, ct).ConfigureAwait(false)
                        is not { } found)
                    {
                        return new TokenDecision.OtherUrl();
                    }

                    if (found.RepoKeys.Count > 0)
                    {
                        return new TokenDecision.RepoNetworkConfig(found.RepoKeys);
                    }

                    urls = found.Urls;
                    break;
                }
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return new TokenDecision.LookupFailed();
        }

        if (urls.Count == 0)
        {
            return new TokenDecision.OtherUrl();
        }

        var reached = new HashSet<string>(StringComparer.Ordinal);
        var legacyAzure = new List<GitCredential>();
        foreach (var url in urls)
        {
            // A bare username only on Bitbucket (Cloud and Data Center) and Azure DevOps (`org@dev.azure.com`), whose own
            // clone links carry one. Elsewhere a username in the URL picks one of the user's own logins for that host
            // (their helpers'), which the account's token must not replace.
            var credential = usable.FirstOrDefault(candidate => IsTokenUrl(
                url, candidate.Host,
                allowsUsername: candidate.Kind is HostingKind.BitbucketCloud or HostingKind.BitbucketDataCenter
                    or HostingKind.AzureDevOps));
            if (credential is not null)
            {
                reached.Add(credential.Host);
            }
            else if (VisualStudioCredential(url, usable) is { } azure)
            {
                if (!legacyAzure.Any(kept => kept.Host == azure.Host))
                {
                    legacyAzure.Add(azure);
                }
            }
            else
            {
                return new TokenDecision.OtherUrl();
            }
        }

        var matched = usable.Where(candidate => reached.Contains(candidate.Host)).Concat(legacyAzure).ToList();
        // A clone has no repo yet; a submodule's caller never recurses (the parent has `.gitmodules` anyway).
        if (target is NetworkTarget.CloneUrl or NetworkTarget.Submodule)
        {
            return new TokenDecision.Attach(matched);
        }

        try
        {
            var keys = await SubmoduleRecursionAsync(runner, cwd, listingEnv, ct).ConfigureAwait(false);
            if (keys.Count > 0)
            {
                return new TokenDecision.SubmoduleRecursion(keys);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return new TokenDecision.LookupFailed();
        }

        return new TokenDecision.Attach(matched);
    }

    /// <summary>
    /// Where a URL is resolved with no repository's config: the system drive's root on Windows (the Mac's <c>/</c>).
    /// </summary>
    private static string RootFolder =>
        OperatingSystem.IsWindows()
            ? System.IO.Path.GetPathRoot(System.Environment.SystemDirectory) ?? "/"
            : "/";

    /// <summary>
    /// The environment of a clone of <paramref name="url"/> (<see cref="GitOperations.CloneAsync"/>):
    /// <see cref="Access.Network"/> (<see cref="NetworkKind.Fetch"/>) with the credentials of the URL's host alone when
    /// the gate attaches them (<see cref="NetworkTarget.CloneUrl"/>: an https URL on an account's host, after the user's
    /// rewrites), else the plain write environment, so the user's own helpers answer. Ported from GitInvocation.swift at
    /// 888c259 (cloneEnvironment 295-307).
    /// </summary>
    /// <exception cref="AskPassMissingError">The gate attached a token on Windows without histq-askpass.exe.</exception>
    public static async Task<Dictionary<string, string>> CloneEnvironmentAsync(
        string url, Profile? profile, IReadOnlyDictionary<string, string> @base, IReadOnlyList<GitCredential> credentials,
        GitRunner runner, CancellationToken ct = default)
    {
        var decision = await NetworkTokenAsync(new NetworkTarget.CloneUrl(url), credentials, @base, runner, RootFolder, ct)
            .ConfigureAwait(false);
        if (decision is TokenDecision.Attach attach)
        {
            return Environment(profile, @base, Access.Network(new NetworkKind.Fetch()), attach.Credentials);
        }

        // No token: the user's own transports (a typed local path included) but no `ext::` or remote helper.
        var plain = Environment(profile, @base, Access.Write);
        plain["GIT_ALLOW_PROTOCOL"] = "ssh:https:http:git:file";
        return plain;
    }

    /// <summary>
    /// The Azure DevOps account's credential (kind <see cref="HostingKind.AzureDevOps"/>, host <c>dev.azure.com</c>)
    /// bound to the legacy host of <paramref name="url"/>, <c>https://&lt;org&gt;.visualstudio.com/...</c>: exactly one
    /// label before <c>visualstudio.com</c>, of ASCII letters, digits and <c>-</c> (not first nor last), not
    /// <c>vs-ssh</c>, no port, and the URL passes <see cref="IsTokenUrl"/> for that host with a bare username. Null
    /// otherwise. Ported from GitInvocation.swift at 24127bc (visualStudioCredential).
    /// </summary>
    internal static GitCredential? VisualStudioCredential(string url, IReadOnlyList<GitCredential> usable)
    {
        const string scheme = "https://";
        var azure = usable.FirstOrDefault(
            candidate => candidate.Kind == HostingKind.AzureDevOps && candidate.Host == AzureDevOpsClient.Host);
        if (azure is null || !url.StartsWith(scheme, StringComparison.Ordinal))
        {
            return null;
        }

        var rest = url[scheme.Length..];
        var slash = rest.IndexOf('/', StringComparison.Ordinal);
        var authority = slash < 0 ? rest : rest[..slash];
        var host = authority.Split('@')[^1].ToLowerInvariant();
        var labels = host.Split('.');
        if (labels.Length != 3 || labels[1] != "visualstudio" || labels[2] != "com" || labels[0] == "vs-ssh")
        {
            return null;
        }

        var org = labels[0];
        var orgOK = org.Length is >= 1 and <= 63 && !org.StartsWith('-') && !org.EndsWith('-')
                    && org.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
        return orgOK && IsTokenUrl(url, host, allowsUsername: true) ? azure with { Host = host } : null;
    }

    /// <summary>
    /// The submodule recursion keys that are on in <paramref name="cwd"/> (<c>submodule.recurse</c> true,
    /// <c>fetch.recurseSubmodules</c> or <c>push.recurseSubmodules</c> anything but off; any scope, the last value wins,
    /// a valueless key is true) when the repo has submodules (<c>.gitmodules</c> at the top of its worktree, or a
    /// <c>submodule.&lt;name&gt;.&lt;key&gt;</c> or <c>submodule.active</c> entry); empty otherwise. Ported from
    /// GitInvocation.swift at 24127bc (submoduleRecursion).
    /// </summary>
    internal static async Task<List<string>> SubmoduleRecursionAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        string[] recursion = ["submodule.recurse", "fetch.recursesubmodules", "push.recursesubmodules"];
        var result = await runner.RunAsync(
            ["config", "-z", "--get-regexp", @"^(submodule\..*|fetch\.recursesubmodules|push\.recursesubmodules)$"],
            cwd, env, timeout: TimeSpan.FromSeconds(10), allowedExitCodes: [0, 1], ct: ct).ConfigureAwait(false);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var hasSubmodules = false;
        // `<key>\n<value>\0` per entry; a valueless entry has no `\n<value>`.
        foreach (var entry in SplitOnNul(result.Stdout))
        {
            var parts = Encoding.UTF8.GetString(entry.Span).Split('\n', 2);
            var key = parts[0];
            if (recursion.Contains(key, StringComparer.Ordinal))
            {
                values[key] = parts.Length > 1 ? parts[1].ToLowerInvariant() : "true";
            }
            else if (key == "submodule.active" || key.Split('.', StringSplitOptions.RemoveEmptyEntries).Length >= 3)
            {
                hasSubmodules = true;
            }
        }

        if (!hasSubmodules)
        {
            try
            {
                var top = (await runner.RunAsync(
                    ["rev-parse", "--show-toplevel"], cwd, env, timeout: TimeSpan.FromSeconds(10), ct: ct)
                    .ConfigureAwait(false)).Text;
                hasSubmodules = SshKeyGenerator.EntryExists(top.Trim('\r', '\n') + "/.gitmodules");
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // Not in a worktree (a bare repo): no `.gitmodules` to find.
            }
        }

        if (!hasSubmodules)
        {
            return [];
        }

        string[] off = ["false", "no", "off", "0", ""];
        return values.Where(pair => !off.Contains(pair.Value, StringComparer.Ordinal))
            .Select(pair => pair.Key).Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Whether git may send the token for <paramref name="host"/> (as <see cref="HostingHttp.ValidatedHost"/> gives
    /// it) to <paramref name="url"/>: exactly <c>https://&lt;host&gt;/...</c>, with the scheme in lowercase, the same
    /// port as <paramref name="host"/> (none when it has none) and only printable ASCII. The authority is everything up
    /// to the first <c>/</c> and must equal <paramref name="host"/> once validated, so <c>?</c>, <c>#</c>, <c>%</c>,
    /// <c>\</c> and a trailing dot all fail. No userinfo, except with <paramref name="allowsUsername"/> a bare username
    /// (letters, digits, <c>.</c>, <c>_</c> and <c>-</c> only). Ported from GitInvocation.swift at 24127bc (isTokenURL).
    /// </summary>
    public static bool IsTokenUrl(string url, string host, bool allowsUsername = false)
    {
        const string scheme = "https://";
        if (!url.StartsWith(scheme, StringComparison.Ordinal) || !url.All(c => c is >= '!' and <= '~'))
        {
            return false;
        }

        var rest = url[scheme.Length..];
        var slash = rest.IndexOf('/', StringComparison.Ordinal);
        if (slash < 0)
        {
            return false;
        }

        var authority = rest[..slash];
        var at = authority.IndexOf('@', StringComparison.Ordinal);
        if (allowsUsername && at >= 0)
        {
            var user = authority[..at];
            if (user.Length == 0 || !user.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
            {
                return false;
            }

            authority = authority[(at + 1)..];
        }

        return HostingHttp.ValidatedHost(authority) is { } validated && validated == host;
    }

    /// <summary>
    /// The names of the remote groups git reads in <paramref name="cwd"/>, from every config scope: <c>&lt;name&gt;</c>
    /// of each <c>remotes.&lt;name&gt;</c> key, valueless ones too, as git canonicalizes it. Ported from
    /// GitInvocation.swift at 24127bc (remoteGroups).
    /// </summary>
    internal static async Task<HashSet<string>> RemoteGroupsAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        const string prefix = "remotes.";
        var result = await runner.RunAsync(
            ["config", "-z", "--name-only", "--get-regexp", @"^remotes\."], cwd, env,
            timeout: TimeSpan.FromSeconds(10), allowedExitCodes: [0, 1], ct: ct).ConfigureAwait(false);
        // `<key>\0` per entry.
        return SplitOnNul(result.Stdout)
            .Select(key => Encoding.UTF8.GetString(key.Span))
            .Where(key => key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(key => key[prefix.Length..])
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// The remotes of the repo in <paramref name="cwd"/> (<c>git remote</c>), as <c>git fetch --all</c> goes through
    /// them. Ported from GitInvocation.swift at 24127bc (remoteNames).
    /// </summary>
    public static async Task<IReadOnlyList<string>> RemoteNamesAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default) =>
        Lines((await runner.RunAsync(["remote"], cwd, env, timeout: TimeSpan.FromSeconds(10), ct: ct)
            .ConfigureAwait(false)).Stdout);

    /// <summary>
    /// Every fetch URL of <paramref name="remote"/> (or push URL with <paramref name="push"/>), rewritten as git
    /// rewrites it; throws for a name that is no remote.
    /// </summary>
    private static async Task<List<string>> RemoteUrlsAsync(
        string remote, bool push, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct)
    {
        List<string> args = ["remote", "get-url"];
        if (push)
        {
            args.Add("--push");
        }

        args.AddRange(["--all", "--end-of-options", remote]);
        return Lines((await runner.RunAsync(args, cwd, env, timeout: TimeSpan.FromSeconds(10), ct: ct)
            .ConfigureAwait(false)).Stdout);
    }

    /// <summary>
    /// What a fetch of the submodule at <paramref name="path"/> of the repo in <paramref name="cwd"/> contacts: every
    /// <c>submodule.&lt;name&gt;.url</c> of the repo's config, as typed and after the user's rewrites; then, when the
    /// submodule has a git folder (checked out at <paramref name="path"/>, or left in <c>modules/&lt;name&gt;</c>),
    /// every fetch URL of that repo and the network keys its own config sets. Null (no token) for no such path, a name
    /// or path git would refuse (on Windows also one with <c>\</c> or <c>:</c>), or no URL. Every value is an argument,
    /// never shell text. Ported from GitInvocation.swift at 24127bc (submoduleURLs).
    /// </summary>
    private static async Task<(List<string> Urls, List<string> RepoKeys)?> SubmoduleUrlsAsync(
        string path, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        if (path.Length == 0 || path.StartsWith('/') || HasDotComponent(path) || HasWindowsSeparator(path))
        {
            return null;
        }

        var top = await GitLineAsync(["rev-parse", "--show-toplevel"], runner, cwd, env, ct).ConfigureAwait(false);
        // `.gitmodules` alone, without its includes (`--file` reads none).
        var listing = await runner.RunAsync(
            ["config", "-z", "--file", top + "/.gitmodules", "--get-regexp", @"^submodule\..*\.path$"], cwd, env,
            timeout: TimeSpan.FromSeconds(10), allowedExitCodes: [0, 1], ct: ct).ConfigureAwait(false);
        var names = new List<string>();
        const string section = "submodule.";
        const string variable = ".path";
        // `<key>\n<value>\0` per entry.
        foreach (var entry in SplitOnNul(listing.Stdout))
        {
            var parts = Encoding.UTF8.GetString(entry.Span).Split('\n', 2);
            if (parts.Length != 2 || parts[1] != path || parts[0].Length < section.Length + variable.Length)
            {
                continue;
            }

            names.Add(parts[0][section.Length..^variable.Length]);
        }

        if (names.Count != 1 || names[0] is not { Length: > 0 } name
            || name.Split('/').Contains("..", StringComparer.Ordinal) || HasWindowsSeparator(name))
        {
            return null;
        }

        var configured = Lines((await runner.RunAsync(
            ["config", "--get-all", "submodule." + name + ".url"], cwd, env,
            timeout: TimeSpan.FromSeconds(10), allowedExitCodes: [0, 1], ct: ct).ConfigureAwait(false)).Stdout);
        if (configured.Count == 0)
        {
            return null;
        }

        var urls = new List<string>();
        foreach (var url in configured)
        {
            var resolved = await runner.RunAsync(
                ["ls-remote", "--get-url", "--end-of-options", url], RootFolder, env,
                timeout: TimeSpan.FromSeconds(10), ct: ct).ConfigureAwait(false);
            urls.Add(url);
            urls.AddRange(Lines(resolved.Stdout));
        }

        // The submodule's own repo, checked that git finds it there and not the parent around it.
        string repo;
        if (SshKeyGenerator.EntryExists(top + "/" + path + "/.git"))
        {
            repo = top + "/" + path;
            var found = await GitLineAsync(["rev-parse", "--show-toplevel"], runner, repo, env, ct).ConfigureAwait(false);
            if (found != repo)
            {
                throw new SubmoduleRepoMismatch();
            }
        }
        else
        {
            var modules = await GitLineAsync(
                ["rev-parse", "--path-format=absolute", "--git-path", "modules/" + name], runner, cwd, env, ct)
                .ConfigureAwait(false);
            if (!Directory.Exists(modules))
            {
                return (urls, []);
            }

            repo = modules;
            var found = await GitLineAsync(["rev-parse", "--absolute-git-dir"], runner, repo, env, ct).ConfigureAwait(false);
            if (found != modules)
            {
                throw new SubmoduleRepoMismatch();
            }
        }

        var repoKeys = (await NetworkConfigAsync(runner, repo, env, ct).ConfigureAwait(false)).RepoKeys;
        foreach (var remote in await RemoteNamesAsync(runner, repo, env, ct).ConfigureAwait(false))
        {
            urls.AddRange(await RemoteUrlsAsync(remote, push: false, runner, repo, env, ct).ConfigureAwait(false));
        }

        return (urls, repoKeys);
    }

    /// <summary>Whether a <c>/</c>-separated path has a <c>..</c> or <c>.</c> component.</summary>
    private static bool HasDotComponent(string path) =>
        path.Split('/').Any(component => component is ".." or ".");

    /// <summary>On Windows, whether <paramref name="text"/> has a <c>\</c> (another separator there) or a <c>:</c> (a drive or stream).</summary>
    private static bool HasWindowsSeparator(string text) =>
        OperatingSystem.IsWindows() && text.AsSpan().IndexOfAny('\\', ':') >= 0;

    /// <summary>Git found another repo than the submodule's (an empty or broken folder inside the parent's worktree).</summary>
    private sealed class SubmoduleRepoMismatch : Exception;

    /// <summary>Git's one line of output, without its newline.</summary>
    private static async Task<string> GitLineAsync(
        IReadOnlyList<string> args, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct)
    {
        var text = (await runner.RunAsync(args, cwd, env, timeout: TimeSpan.FromSeconds(10), ct: ct)
            .ConfigureAwait(false)).Text;
        return text.EndsWith('\n') ? text[..^1] : text;
    }

    /// <summary>The lines of git's output without the last newline; an empty line stays (an empty URL fails the gate).</summary>
    private static List<string> Lines(byte[] output)
    {
        var lines = Encoding.UTF8.GetString(output).Split('\n').ToList();
        if (lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return lines;
    }

    /// <summary>The NUL-separated fields of <paramref name="data"/>, empty ones kept (one after the last NUL too).</summary>
    private static List<ReadOnlyMemory<byte>> SplitOnNulKeepingEmpty(byte[] data)
    {
        var fields = new List<ReadOnlyMemory<byte>>();
        var start = 0;
        for (var i = 0; i <= data.Length; i++)
        {
            if (i == data.Length || data[i] == 0)
            {
                fields.Add(data.AsMemory(start, i - start));
                start = i + 1;
            }
        }

        return fields;
    }

    // MARK: - Pre-push wrapper

    /// <summary>
    /// A new folder for <c>core.hooksPath</c> during a token-carrying push (<see cref="NetworkKind.Push"/>), under
    /// <c>%TEMP%\Histq\hooks-&lt;random&gt;</c> (owner-only; a link there is refused). Its only hook, <c>pre-push</c>,
    /// stands for the repo's own pre-push hook (found where git finds it with <paramref name="env"/>, the write
    /// environment), so no other hook runs. The caller deletes the folder after the push.
    /// <para>
    /// The repo's hook never sees a token. Only git-lfs's generated stub (<see cref="IsLfsPrePushStub"/>, in a repo whose
    /// own config names no git-lfs transfer agent or extension) gets them, for git-lfs's upload: the wrapper then runs
    /// the stub's two commands itself. Any other hook runs with the same arguments and input after the wrapper puts back
    /// what it would see without the tokens, from <paramref name="env"/>: <c>HISTQ_GIT_TOKEN</c> and
    /// <c>HISTQ_GIT_TOKEN_&lt;n&gt;</c>/<c>HISTQ_GIT_USER_&lt;n&gt;</c> of every one of <paramref name="credentials"/>
    /// unset, every <c>GIT_CONFIG_KEY_&lt;n&gt;</c> and <c>GIT_CONFIG_VALUE_&lt;n&gt;</c> at or above
    /// <paramref name="env"/>'s count unset (an Azure DevOps header holds its token), and <c>GIT_CONFIG_COUNT</c>,
    /// <c>GIT_CONFIG_PARAMETERS</c>, <c>GIT_ALLOW_PROTOCOL</c>, <c>GIT_ASKPASS</c> and <c>SSH_ASKPASS</c> as
    /// <paramref name="env"/> has them (unset when it has none). Ported from GitInvocation.swift at 24127bc
    /// (prePushHooksFolder).
    /// </para>
    /// </summary>
    /// <returns>The folder's path, to pass as <see cref="NetworkKind.Push"/>'s hooks path.</returns>
    public static async Task<string> PrePushHooksFolderAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, IReadOnlyList<GitCredential> credentials,
        CancellationToken ct = default)
    {
        var hook = await GitLineAsync(
            ["rev-parse", "--path-format=absolute", "--git-path", "hooks/pre-push"], runner, cwd, env, ct)
            .ConfigureAwait(false);
        var isLfs = await IsLfsHookAsync(hook, runner, cwd, env, ct).ConfigureAwait(false);
        var body = isLfs ? LfsWrapper() : HookWrapper(hook, env, credentials.Count);
        var folder = CreateHooksFolder();
        try
        {
            WriteHookScript(System.IO.Path.Combine(folder, "pre-push"), new UTF8Encoding(false).GetBytes(body));
        }
        catch
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Left in %TEMP%: it holds no secret.
            }

            throw;
        }

        return folder;
    }

    private const string LfsStubCheck = "command -v git-lfs >/dev/null 2>&1 || ";
    private const string LfsStubCommand = "git lfs pre-push \"$@\"";

    /// <summary>The wrapper that runs git-lfs's stub itself, with the tokens (git-lfs uploads with them).</summary>
    private static string LfsWrapper() =>
        "#!/bin/sh\n" + LfsStubCheck
        + "{ printf >&2 '\\n%s\\n\\n' \"This repository is configured for Git LFS but 'git-lfs' was not found "
        + "on your path.\"; exit 2; }" + "\nexec " + LfsStubCommand + "\n";

    /// <summary>The wrapper that runs the repo's <paramref name="hook"/> without the tokens (lines end in LF only).</summary>
    private static string HookWrapper(string hook, IReadOnlyDictionary<string, string> env, int credentialCount)
    {
        var script = new StringBuilder("#!/bin/sh\nunset HISTQ_GIT_TOKEN\n");
        // Every index the credentials could use: never fewer than the usable ones it numbers from 0.
        for (var index = 0; index < credentialCount; index++)
        {
            script.Append(Indexed("unset HISTQ_GIT_TOKEN_", index)).Append(Indexed(" HISTQ_GIT_USER_", index)).Append('\n');
        }

        // The push's entries above the write environment's: the count put back below would only hide them.
        var count = env.TryGetValue("GIT_CONFIG_COUNT", out var text)
                    && int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;
        script.Append(Indexed("i=", count)).Append('\n')
            .Append("while [ \"$i\" -lt \"${GIT_CONFIG_COUNT:-0}\" ]; do unset \"GIT_CONFIG_KEY_$i\" \"GIT_CONFIG_VALUE_$i\"; ")
            .Append("i=$((i + 1)); done\n");
        foreach (var key in new[] { "GIT_CONFIG_COUNT", "GIT_CONFIG_PARAMETERS", "GIT_ALLOW_PROTOCOL", "GIT_ASKPASS", "SSH_ASKPASS" })
        {
            script.Append(env.TryGetValue(key, out var value)
                ? key + "=" + ShellQuoted(value) + "\nexport " + key + "\n"
                : "unset " + key + "\n");
        }

        // `exec`, so the hook's `$0` is its own path (hook managers find their files next to it).
        var quoted = ShellQuoted(ShellPath(hook));
        script.Append("test -x ").Append(quoted).Append(" || exit 0\nexec ").Append(quoted).Append(" \"$@\"\n");
        return script.ToString();
    }

    /// <summary>
    /// Whether <paramref name="contents"/> is the pre-push hook <c>git lfs install</c> writes, once lines are trimmed of
    /// spaces and tabs and blank and <c>#</c> lines (the shebang too) dropped. What is left must be exactly
    /// <c>git lfs pre-push "$@"</c>, after (git-lfs 1.x and later) exactly one line
    /// <c>command -v git-lfs &gt;/dev/null 2&gt;&amp;1 || { &lt;M&gt;; exit 2; }</c>, where <c>&lt;M&gt;</c> is
    /// <c>printf &gt;&amp;2 "\n%s\n\n" "&lt;text&gt;"</c> (3.x) or <c>echo &gt;&amp;2 "\n&lt;text&gt;\n"</c> (1.x, 2.x) and
    /// <c>&lt;text&gt;</c> has no <c>"</c>, <c>$</c>, backquote or backslash. Ported from GitInvocation.swift at 24127bc
    /// (isLFSPrePushStub).
    /// </summary>
    public static bool IsLfsPrePushStub(string contents)
    {
        var lines = contents.Split('\n')
            .Select(line => line.Trim(' ', '\t'))
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .ToList();
        if (lines.Count == 0 || lines[^1] != LfsStubCommand)
        {
            return false;
        }

        switch (lines.Count)
        {
            case 1:
                return true;
            case 2:
                break;
            default:
                return false;
        }

        const string open = LfsStubCheck + "{ ";
        const string suffix = "; exit 2; }";
        var first = lines[0];
        if (!first.StartsWith(open, StringComparison.Ordinal) || !first.EndsWith(suffix, StringComparison.Ordinal)
            || first.Length < open.Length + suffix.Length)
        {
            return false;
        }

        var message = first[open.Length..^suffix.Length];
        static bool Inert(string text) => text.Length > 0 && text.AsSpan().IndexOfAny("\"$`\\") < 0;
        (string Prefix, string End)[] forms = [(@"printf >&2 ""\n%s\n\n"" """, "\""), (@"echo >&2 ""\n", @"\n""")];
        foreach (var (prefix, end) in forms)
        {
            if (message.StartsWith(prefix, StringComparison.Ordinal) && message.EndsWith(end, StringComparison.Ordinal)
                && message.Length > prefix.Length + end.Length && Inert(message[prefix.Length..^end.Length]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether the repo's pre-push hook at <paramref name="path"/> may get the token: a regular file (links resolved),
    /// executable off Windows (Git for Windows runs any hook file by its shebang), of at most 4 KB holding git-lfs's
    /// stub, in a repo whose own config (any scope but system, global, command and unknown) sets no
    /// <c>lfs.customtransfer.*</c>, <c>*standalonetransferagent</c> or <c>lfs.extension.*</c> key. Ported from
    /// GitInvocation.swift at 24127bc (isLFSHook).
    /// </summary>
    private static async Task<bool> IsLfsHookAsync(
        string path, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        if (!IsLfsStubFile(path))
        {
            return false;
        }

        const string pattern = @"^lfs\.(customtransfer\..*|(.*\.)?standalonetransferagent|extension\..*)$";
        var result = await runner.RunAsync(
            ["config", "-z", "--show-scope", "--name-only", "--get-regexp", pattern], cwd, env,
            timeout: TimeSpan.FromSeconds(10), allowedExitCodes: [0, 1], ct: ct).ConfigureAwait(false);
        // `<scope>\0<key>\0` per entry.
        var fields = SplitOnNul(result.Stdout).Select(field => Encoding.UTF8.GetString(field.Span)).ToList();
        for (var index = 0; index < fields.Count - 1; index += 2)
        {
            if (!UserScopes.Contains(fields[index]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The file part of <see cref="IsLfsHookAsync"/>: any error reading it is a no.</summary>
    private static bool IsLfsStubFile(string path)
    {
        try
        {
            var resolved = new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path;
            var attributes = File.GetAttributes(resolved);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            {
                return false;
            }

            if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(resolved) & UnixFileMode.UserExecute) == 0)
            {
                return false;
            }

            if (new FileInfo(resolved).Length > 4096)
            {
                return false;
            }

            return DecodeUTF8(File.ReadAllBytes(resolved)) is { } contents && IsLfsPrePushStub(contents);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// A new, empty, owner-only <c>%TEMP%\Histq\hooks-&lt;random&gt;</c> folder (<c>$TMPDIR/Histq/...</c> off Windows,
    /// mode 700). Throws <see cref="IOException"/> when <c>Histq</c> or the new folder is a link, or the folder exists.
    /// </summary>
    private static string CreateHooksFolder()
    {
        var parent = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Histq");
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(parent);
        }
        else
        {
            Directory.CreateDirectory(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        RefuseLink(parent);
        var folder = System.IO.Path.Combine(parent, "hooks-" + Guid.NewGuid().ToString("N"));
        if (SshKeyGenerator.EntryExists(folder))
        {
            throw new IOException("The pre-push hooks folder already exists.");
        }

        if (OperatingSystem.IsWindows())
        {
            new DirectoryInfo(folder).Create(OwnerOnlyFolderSecurity());
        }
        else
        {
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        RefuseLink(folder);
        return folder;
    }

    /// <summary>Throws <see cref="IOException"/> when <paramref name="folder"/> is a link (a symlink or junction).</summary>
    private static void RefuseLink(string folder)
    {
        if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException("The pre-push hooks folder is a link; no hook is written there.");
        }
    }

    /// <summary>Writes the new <paramref name="path"/> owner-only (mode 700 off Windows, so git runs it).</summary>
    private static void WriteHookScript(string path, byte[] bytes)
    {
        using var stream = OperatingSystem.IsWindows()
            ? CreateOwnerOnlyWindows(path)
            : new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            });
        stream.Write(bytes);
    }

    [SupportedOSPlatform("windows")]
    private static FileStream CreateOwnerOnlyWindows(string path) =>
        new FileInfo(path).Create(
            FileMode.CreateNew, FileSystemRights.Read | FileSystemRights.Write, FileShare.None, 4096, FileOptions.None,
            OwnerOnlyFile.Security());

    /// <summary>The owner-only access list of a folder: no inherited rules, the current user with full control, inherited by its files.</summary>
    [SupportedOSPlatform("windows")]
    private static DirectorySecurity OwnerOnlyFolderSecurity()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        using var identity = WindowsIdentity.GetCurrent();
        security.AddAccessRule(new FileSystemAccessRule(
            identity.User!, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    /// <summary><paramref name="prefix"/> followed by <paramref name="index"/> in invariant digits.</summary>
    private static string Indexed(string prefix, int index) =>
        prefix + index.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// <c>core.alternateRefsCommand</c> runs while a fetch looks at a repo's alternates: <c>true</c> lists no alternate
    /// ref. A submodule fetch would run in a nested repo with config of its own, and a background fetch has no use for
    /// it. Ported from GitInvocation.swift at 24127bc (backgroundFetchConfig), with NoHooksPath for /dev/null. A getter,
    /// not an initializer: static initializers of the two partial files run in no set order, and this one reads
    /// <see cref="NoHooksPath"/>.
    /// </summary>
    private static IReadOnlyList<(string, string)> BackgroundFetchConfig =>
    [
        ("core.hooksPath", NoHooksPath),
        ("core.fsmonitor", "false"),
        ("core.alternateRefsCommand", "true"),
        ("fetch.recurseSubmodules", "false"),
        ("http.saveCookies", "false"),
        ("gc.auto", "0"),
        ("maintenance.auto", "false"),
    ];

    /// <summary>
    /// The block of every token-carrying command (its hooks are set by kind): the background fetch's, plus no submodule
    /// recursion on a push, and redirects followed only on a command's first request. Ported from GitInvocation.swift
    /// at 24127bc (tokenNetworkConfig).
    /// </summary>
    private static IReadOnlyList<(string, string)> TokenNetworkConfig { get; } =
    [
        ("core.fsmonitor", "false"),
        ("core.alternateRefsCommand", "true"),
        ("fetch.recurseSubmodules", "false"),
        ("push.recurseSubmodules", "no"),
        ("submodule.recurse", "false"),
        ("http.saveCookies", "false"),
        ("http.followRedirects", "initial"),
        ("gc.auto", "0"),
        ("maintenance.auto", "false"),
    ];
}
