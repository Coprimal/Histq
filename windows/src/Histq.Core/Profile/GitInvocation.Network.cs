// The network accesses of GitInvocation: token-carrying commands (Network) and fetches nobody clicked
// (BackgroundFetch), the token gate that decides which command may carry a token, and the folder of the pre-push hook
// that keeps the token from the repo's own hook. The rules are in the Rust core (see GitInvocation.cs).
//
// A fetch nobody clicked (auto-fetch) runs no hook, no proxy command and only the user's own credential helpers, and
// has no prompt; a repo that sets its own `http.*` or `remote.<name>.proxy` config is not fetched in the background at
// all (BackgroundFetchError), since those keys could send the user's credentials to a third party. A token reaches git
// only for a command whose every URL, after the user's rewrites, is https on the host of an account, in a repo that
// cannot send it elsewhere, and no program the repo configures runs with it.
//
// On Windows the askpass program is histq-askpass.exe next to the app: it prints nothing and fails, so every prompt
// fails at once. Without it no network environment is built.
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
    /// <summary>What a token-carrying command runs as.</summary>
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

    /// <summary>The repo is not fetched in the background.</summary>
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

    /// <summary>What a network command contacts, for <see cref="NetworkTokenAsync"/>.</summary>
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

    /// <summary>Whether a network command gets credentials, which, and why not.</summary>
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

        /// <summary>No credential is usable.</summary>
        public sealed record NoToken : TokenDecision;

        /// <summary>
        /// The repo's own config sets these keys (<c>credential.*</c>, <c>http.*</c>, <c>hook.*</c>,
        /// <c>remote.&lt;name&gt;.proxy</c>, <c>url.&lt;base&gt;.insteadof</c>, <c>url.&lt;base&gt;.pushinsteadof</c>),
        /// any of which could send the token elsewhere or run a command that sees it.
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
    /// The <c>GIT_ASKPASS</c> and <c>SSH_ASKPASS</c> of the network accesses: <see cref="AskPassOverride"/> when set;
    /// on Windows histq-askpass.exe next to the app; elsewhere <c>/usr/bin/false</c>, as on the Mac. Throws
    /// <see cref="AskPassMissingError"/> when that file is missing, as <see cref="Environment"/> does for a network
    /// access, so no network command runs with a prompt fallback.
    /// </summary>
    internal static string AskPassProgram => AskPassOrNull ?? throw new AskPassMissingError(AskPassPath);

    /// <summary>The same, null when it is missing.</summary>
    private static string? AskPassOrNull =>
        AskPassOverride is { } overridden
            ? File.Exists(overridden) ? overridden : null
            : OperatingSystem.IsWindows() ? InstalledAskPass.Value : "/usr/bin/false";

    /// <summary>Where a missing one was looked for.</summary>
    internal static string AskPassPath =>
        AskPassOverride ?? System.IO.Path.Combine(AppContext.BaseDirectory, AskPassFileName);

    /// <summary>
    /// What a background fetch adds to the config. First the <c>credential.helper</c> and
    /// <c>credential.&lt;url&gt;.helper</c> entries (empty resets included, in git's order) of every scope git reads in
    /// <paramref name="cwd"/> but the repo's own (<c>local</c>, <c>worktree</c>): system, global, command and
    /// <c>unknown</c>. Then <c>hook.&lt;name&gt;.enabled</c> as false for each hook in the config of any scope: git
    /// 2.54 and later run those whatever <c>core.hooksPath</c> says. A value that is not valid UTF-8 and any git
    /// failure but "no match" throw, so a fetch never runs with a partial list. Throws
    /// <see cref="BackgroundFetchError"/> when the repo's own scopes set any <c>http.*</c> key or a
    /// <c>remote.&lt;name&gt;.proxy</c>. Pass a read environment as <paramref name="env"/>.
    /// </summary>
    public static async Task<IReadOnlyList<ConfigEntry>> CredentialHelpersAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        var reply = await RunAsync<HelpersReply>("git_env.credential_helpers", [], runner, cwd, env, ct)
            .ConfigureAwait(false);
        return reply.CredentialHelpers.Select(entry => new ConfigEntry(entry[0], entry[1])).ToList();
    }

    private sealed record HelpersReply(IReadOnlyList<string[]> CredentialHelpers);

    // MARK: - Token gate

    /// <summary>
    /// The gate of the credentials: any doubt is no token. <see cref="TokenDecision.Attach"/> only when a credential is
    /// usable, the repo in <paramref name="cwd"/> sets no network key of its own nor, with submodules, a recursion key
    /// that is on (not for a clone, nor for a submodule fetch, whose caller never recurses), no remote a fetch names is
    /// also the name of a remote group in any config scope, and every URL <paramref name="target"/> contacts, as typed
    /// and after the rewrites git applies, passes <see cref="IsTokenUrl"/> (a bare username for a Bitbucket or Azure
    /// DevOps account) for the host of one of them, or is an Azure account's legacy
    /// <c>https://&lt;org&gt;.visualstudio.com/...</c>. All or nothing. The attached credentials are those of the hosts
    /// the URLs reach alone. The git runs read config only, under a read environment (no transport at all), so the gate
    /// never touches the network. Only a cancel throws.
    /// </summary>
    public static async Task<TokenDecision> NetworkTokenAsync(
        NetworkTarget target, IReadOnlyList<GitCredential> credentials, IReadOnlyDictionary<string, string> @base,
        GitRunner runner, string cwd, CancellationToken ct = default)
    {
        if (credentials.Count == 0)
        {
            return new TokenDecision.NoToken();
        }

        DecisionReply reply;
        try
        {
            reply = await RunAsync<DecisionReply>(
                "git_env.network_token",
                new()
                {
                    ["target"] = Sent(target),
                    ["credentials"] = credentials,
                    ["platform"] = Platform(IgnoresEnvironmentCase),
                },
                runner, cwd, @base, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return new TokenDecision.LookupFailed();
        }

        return reply switch
        {
            { Attach: { } attached } => new TokenDecision.Attach(
                attached.Select(one => credentials[one.Credential] with { Host = one.Host }).ToList()),
            { RepoNetworkConfig: { } config } => new TokenDecision.RepoNetworkConfig(config.Keys),
            { RemoteGroup: { } group } => new TokenDecision.RemoteGroup(group.Name),
            { SubmoduleRecursion: { } recursion } => new TokenDecision.SubmoduleRecursion(recursion.Keys),
            { NoToken: not null } => new TokenDecision.NoToken(),
            { OtherUrl: not null } => new TokenDecision.OtherUrl(),
            _ => new TokenDecision.LookupFailed(),
        };
    }

    /// <summary>One of its members, or none for a lookup that failed.</summary>
    private sealed record DecisionReply(
        IReadOnlyList<Attached>? Attach, KeyList? RepoNetworkConfig, Group? RemoteGroup, KeyList? SubmoduleRecursion,
        object? NoToken, object? OtherUrl);

    private sealed record Attached(int Credential, string Host);

    private sealed record Group(string Name);

    private sealed record KeyList(IReadOnlyList<string> Keys);

    /// <summary>The <c>TARGET</c> of histq_core.h.</summary>
    private static object Sent(NetworkTarget target) => target switch
    {
        NetworkTarget.Fetch fetch => new { Fetch = new { fetch.Remotes } },
        NetworkTarget.Push push => new { Push = new { push.Remote } },
        NetworkTarget.CloneUrl clone => new { Clone = new { clone.Url } },
        NetworkTarget.Submodule submodule => new { Submodule = new { submodule.Path } },
        _ => throw new ArgumentOutOfRangeException(nameof(target)),
    };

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
    /// rewrites), else the plain write environment, so the user's own helpers answer.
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

        return Build(profile, @base, "clone", []);
    }

    /// <summary>
    /// Whether git may send the token for <paramref name="host"/> (as <see cref="HostingHttp.ValidatedHost"/> gives
    /// it) to <paramref name="url"/>: exactly <c>https://&lt;host&gt;/...</c>, with the scheme in lowercase, the same
    /// port as <paramref name="host"/> (none when it has none) and only printable ASCII. The authority is everything up
    /// to the first <c>/</c> and must equal <paramref name="host"/> once validated, so <c>?</c>, <c>#</c>, <c>%</c>,
    /// <c>\</c> and a trailing dot all fail. No userinfo, except with <paramref name="allowsUsername"/> a bare username
    /// (letters, digits, <c>.</c>, <c>_</c> and <c>-</c> only).
    /// </summary>
    public static bool IsTokenUrl(string url, string host, bool allowsUsername = false) =>
        Call<ValidReply>("git_env.is_token_url", new()
        {
            ["url"] = url,
            ["host"] = host,
            ["allows_username"] = allowsUsername,
        }).Valid;

    /// <summary>
    /// The names of the remote groups git reads in <paramref name="cwd"/>, from every config scope: <c>&lt;name&gt;</c>
    /// of each <c>remotes.&lt;name&gt;</c> key, valueless ones too, as git canonicalizes it.
    /// </summary>
    internal static async Task<HashSet<string>> RemoteGroupsAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default) =>
        (await RunAsync<GroupsReply>("git_env.remote_groups", [], runner, cwd, env, ct).ConfigureAwait(false))
            .Groups.ToHashSet(StringComparer.Ordinal);

    private sealed record GroupsReply(IReadOnlyList<string> Groups);

    /// <summary>
    /// The remotes of the repo in <paramref name="cwd"/> (<c>git remote</c>), as <c>git fetch --all</c> goes through
    /// them.
    /// </summary>
    public static async Task<IReadOnlyList<string>> RemoteNamesAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default) =>
        (await RunAsync<RemotesReply>("git_env.remotes", [], runner, cwd, env, ct).ConfigureAwait(false)).Remotes;

    private sealed record RemotesReply(IReadOnlyList<string> Remotes);

    // MARK: - Pre-push hook

    /// <summary>
    /// A new folder for <c>core.hooksPath</c> during a token-carrying push (<see cref="NetworkKind.Push"/>), under
    /// <c>%TEMP%\Histq\hooks-&lt;random&gt;</c> (owner-only; a link there is refused). Its only hook, <c>pre-push</c>,
    /// stands for the repo's own pre-push hook (found where git finds it with <paramref name="env"/>, the write
    /// environment), so no other hook runs. The caller deletes the folder after the push.
    /// <para>
    /// The repo's hook never sees a token: it runs with the same arguments and input, and with <paramref name="env"/>
    /// again, as in a push without the tokens. Only <c>GIT_CONFIG_PARAMETERS</c> stays as the push has it, with what the
    /// guard adds for every git (never a token). Only git-lfs's generated stub (<see cref="IsLfsPrePushStub"/>, in a repo
    /// whose own config names no program git-lfs would run) gets them, for git-lfs's upload: the hook then runs the
    /// stub's two commands itself. <paramref name="credentials"/> is the set the push runs with.
    /// </para>
    /// </summary>
    /// <returns>The folder's path, to pass as <see cref="NetworkKind.Push"/>'s hooks path.</returns>
    public static async Task<string> PrePushHooksFolderAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, IReadOnlyList<GitCredential> credentials,
        CancellationToken ct = default)
    {
        var reply = await RunAsync<ScriptReply>(
            "git_env.pre_push",
            new()
            {
                ["credentials"] = credentials.Count,
                ["platform"] = Platform(IgnoresEnvironmentCase),
                // The folder is made here, since the core sets no access list.
                ["folder"] = null,
            },
            runner, cwd, env, ct).ConfigureAwait(false);
        var folder = CreateHooksFolder();
        try
        {
            WriteHookScript(System.IO.Path.Combine(folder, "pre-push"), Encoding.UTF8.GetBytes(reply.Script));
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

    private sealed record ScriptReply(string Script);

    /// <summary>
    /// Whether <paramref name="contents"/> is the pre-push hook <c>git lfs install</c> writes, once lines are trimmed of
    /// spaces and tabs and blank and <c>#</c> lines (the shebang too) dropped. What is left must be exactly
    /// <c>git lfs pre-push "$@"</c>, after (git-lfs 1.x and later) at most one line that only looks for git-lfs and
    /// prints a text in which the shell expands nothing.
    /// </summary>
    public static bool IsLfsPrePushStub(string contents) =>
        NativeCore.Call(
            CoreMessage.Request(
                "git_env.is_lfs_stub", new Dictionary<string, object?>(), Encoding.UTF8.GetBytes(contents)),
            reply => reply.Decode<ValidReply>()).Valid;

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
}
