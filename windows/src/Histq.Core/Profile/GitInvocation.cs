// The complete environment of a git child process (GitRunner inherits nothing) and that of a terminal's shell. All
// rules are in the Rust core (core/histq-core/src/git_env, described there and at THE GIT ENVIRONMENT of histq_core.h).
// This file sends it what this system's rules are (Platform) and puts the tokens in: a request holds them, but no reply
// does, only the names of the variables that need one (Environment). So no request goes into a log or an exception.
//
// In short: a profile is command-scope config and GIT_SSH_COMMAND, .git/config is never edited, and git never prompts.
// A read runs nothing that a downloaded repo's config, attributes or hooks name, and has no transport. A write is a
// user action and behaves as the git CLI.
//
// The network accesses (token-carrying commands, background fetch), the token gate and the folder of the pre-push hook
// are in GitInvocation.Network.cs.
using System.Text;

namespace Histq.Core;

public static partial class GitInvocation
{
    /// <summary>
    /// What a git command may do: a user action (<see cref="Write"/>), a user action that passed the token gate
    /// (<see cref="Network"/>), an automatic read, or a fetch nobody clicked (<see cref="BackgroundFetch"/>).
    /// </summary>
    public abstract record Access
    {
        private Access()
        {
        }

        /// <summary>A user action: the repo's hooks, filters and helpers run as with the git CLI.</summary>
        public static Access Write { get; } = new WriteAccess();

        /// <summary>
        /// An automatic read in a folder whose config names <paramref name="filterDrivers"/> and
        /// <paramref name="diffDrivers"/> (see <see cref="DriversAsync"/>).
        /// </summary>
        public static Access Read(IReadOnlyList<string> filterDrivers, IReadOnlyList<string>? diffDrivers = null) =>
            new ReadAccess(filterDrivers, diffDrivers ?? []);

        /// <summary>
        /// A user action that talks to a remote and passed the token gate (<see cref="NetworkTokenAsync"/>):
        /// <see cref="Write"/> plus the hardened block of <paramref name="kind"/> and the profile's token helper.
        /// </summary>
        public static Access Network(NetworkKind kind) => new NetworkAccess(kind);

        /// <summary>
        /// A fetch nobody clicked, with what <see cref="CredentialHelpersAsync"/> gave: the user's own
        /// <paramref name="credentialHelpers"/>, and what turns the hooks in the config off.
        /// </summary>
        public static Access BackgroundFetch(IReadOnlyList<ConfigEntry> credentialHelpers) =>
            new BackgroundFetchAccess(credentialHelpers);

        public sealed record WriteAccess : Access;

        public sealed record NetworkAccess(NetworkKind Kind) : Access;

        public sealed record BackgroundFetchAccess(IReadOnlyList<ConfigEntry> CredentialHelpers) : Access
        {
            public bool Equals(BackgroundFetchAccess? other) =>
                other is not null && CredentialHelpers.SequenceEqual(other.CredentialHelpers);

            public override int GetHashCode() => CredentialHelpers.Count;
        }

        public sealed record ReadAccess(IReadOnlyList<string> FilterDrivers, IReadOnlyList<string> DiffDrivers) : Access
        {
            public bool Equals(ReadAccess? other) =>
                other is not null
                && FilterDrivers.SequenceEqual(other.FilterDrivers, StringComparer.Ordinal)
                && DiffDrivers.SequenceEqual(other.DiffDrivers, StringComparer.Ordinal);

            public override int GetHashCode() => HashCode.Combine(FilterDrivers.Count, DiffDrivers.Count);
        }
    }

    /// <summary>Why a read environment cannot be built.</summary>
    public enum ReadSafetyErrorKind
    {
        /// <summary>The config names a filter driver whose name is not valid UTF-8, so it cannot be disabled.</summary>
        FilterDriverNotUTF8,

        /// <summary>The config names a diff driver whose name is not valid UTF-8, so it cannot be disabled.</summary>
        DiffDriverNotUTF8,

        /// <summary>The user's config has a credential helper entry that is not valid UTF-8, so it cannot be passed on.</summary>
        CredentialHelperNotUTF8,

        /// <summary>
        /// <c>git config</c> printed something that is not whole records, or the name of a hook that is not valid
        /// UTF-8, so its listing cannot be trusted.
        /// </summary>
        ConfigListingMalformed,
    }

    /// <summary>A read that must not run: its overrides could not be built.</summary>
    public sealed class ReadSafetyError(ReadSafetyErrorKind kind) : Exception(MessageFor(kind)), IEquatable<ReadSafetyError>
    {
        public ReadSafetyErrorKind Kind { get; } = kind;

        public bool Equals(ReadSafetyError? other) => other is not null && Kind == other.Kind;

        public override bool Equals(object? obj) => Equals(obj as ReadSafetyError);

        public override int GetHashCode() => Kind.GetHashCode();

        private static string MessageFor(ReadSafetyErrorKind kind) => kind switch
        {
            ReadSafetyErrorKind.FilterDriverNotUTF8 => "The repository names a filter driver that is not valid UTF-8.",
            ReadSafetyErrorKind.DiffDriverNotUTF8 => "The repository names a diff driver that is not valid UTF-8.",
            ReadSafetyErrorKind.CredentialHelperNotUTF8 => "A credential helper in the git config is not valid UTF-8.",
            _ => "The git config listing is malformed.",
        };
    }

    /// <summary>
    /// The <c>core.hooksPath</c> of reads, a path where no hook can be: the null device (<c>NUL</c> on Windows,
    /// <c>/dev/null</c> elsewhere). The one place to change it if the Windows probe shows NUL does not keep hooks off
    /// (fallback: an empty app-owned folder, <c>%LOCALAPPDATA%\HistqData\no-hooks</c>).
    /// </summary>
    public static string NoHooksPath { get; } = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";

    /// <summary>
    /// The program of <c>GIT_SSH_COMMAND</c>: the ssh of <see cref="SshTools.Default"/> (resolved once, thread-safe, on
    /// first use: Windows' own OpenSSH, else the one Git for Windows ships), or the plain <c>ssh</c> found on git's PATH
    /// when none was found.
    /// </summary>
    internal static string SshProgram => (SshToolsOverride.Value ?? SshTools.Default).Ssh ?? PlainSsh;

    /// <summary>
    /// Tests only: the tools <see cref="SshProgram"/> takes instead of <see cref="SshTools.Default"/>, for the current
    /// async flow only, so tests running in parallel never see each other's.
    /// </summary>
    internal static readonly AsyncLocal<SshTools?> SshToolsOverride = new();

    private const string PlainSsh = "ssh";

    /// <summary>
    /// The variables only a <c>git mergetool</c> run adds to the write environment (<see cref="MergeToolVariables"/>):
    /// git's <c>mergetool--lib</c> looks for a Windows merge tool below them. No other environment has them.
    /// </summary>
    internal static readonly string[] MergeToolInheritedKeys = ["ProgramFiles", "ProgramFiles(x86)", "ProgramW6432"];

    /// <summary>
    /// The <see cref="MergeToolInheritedKeys"/> set in <paramref name="inherited"/> (this process's environment by
    /// default; names matched case-insensitively, as Windows does): what a merge-tool run adds to the write
    /// environment, nothing else.
    /// </summary>
    internal static Dictionary<string, string> MergeToolVariables(IReadOnlyDictionary<string, string>? inherited = null)
    {
        inherited ??= ProcessEnvironment();
        var env = new Dictionary<string, string>(GitRunner.EnvironmentKeyComparer);
        foreach (var key in MergeToolInheritedKeys)
        {
            if (LookupIgnoringCase(inherited, key) is { } value)
            {
                env[key] = value;
            }
        }

        return env;
    }

    /// <summary>
    /// The base every invocation starts from: PATH, HOME and the few inherited variables processes need. Off Windows
    /// (as on the Mac) PATH is <paramref name="path"/>, by default the fixed <see cref="GitExecutable.FixedPath"/>, and
    /// HOME is <paramref name="home"/>, by default the user's home folder. On Windows see
    /// <see cref="WindowsBaseEnvironment"/>. <paramref name="inherited"/> is this process's environment by default.
    /// </summary>
    /// <param name="gitExecutable">The absolute path of the git that runs (Windows only: its folder joins PATH).</param>
    public static Dictionary<string, string> BaseEnvironment(
        string? path = null, string? home = null, IReadOnlyDictionary<string, string>? inherited = null,
        string? gitExecutable = null)
    {
        inherited ??= ProcessEnvironment();
        return OperatingSystem.IsWindows()
            ? WindowsBaseEnvironment(path, home, inherited, gitExecutable)
            : PosixBaseEnvironment(
                path ?? GitExecutable.FixedPath,
                home ?? System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), inherited);
    }

    /// <summary>The Mac base environment: PATH, HOME, the user and the ssh and gpg agents when inherited.</summary>
    internal static Dictionary<string, string> PosixBaseEnvironment(
        string path, string home, IReadOnlyDictionary<string, string> inherited) =>
        BaseFromCore("mac", path, home, inherited, gitExecutable: null);

    /// <summary>
    /// The Windows base environment (it works on any OS): the variables a process needs to start and find its folders
    /// and the ssh and gpg agents, when inherited (names matched case-insensitively, as Windows does); HOME as
    /// <paramref name="home"/>, else the inherited USERPROFILE, else the user's profile folder; PATH as
    /// <paramref name="path"/>, else the inherited PATH, with the folder of <paramref name="gitExecutable"/> added at
    /// the end unless it is already in it.
    /// </summary>
    internal static Dictionary<string, string> WindowsBaseEnvironment(
        string? path, string? home, IReadOnlyDictionary<string, string> inherited, string? gitExecutable) =>
        BaseFromCore("windows", path, home, inherited, gitExecutable);

    private static Dictionary<string, string> BaseFromCore(
        string rules, string? path, string? home, IReadOnlyDictionary<string, string> inherited, string? gitExecutable)
    {
        var reply = Call<EnvironmentReply>("git_env.base", new()
        {
            ["inherited"] = inherited,
            ["base_rules"] = rules,
            ["path"] = path,
            ["home"] = home,
            ["user_folder"] = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile),
            ["platform"] = Platform(IgnoresEnvironmentCase, WindowsFolder(gitExecutable)),
        });
        return new(reply.Env, GitRunner.EnvironmentKeyComparer);
    }

    /// <summary>
    /// <paramref name="base"/> plus the profile and, for reads, background fetches and token-carrying commands, their
    /// safety block. Config entries are appended after any <c>GIT_CONFIG_*</c> entries already in
    /// <paramref name="base"/>; within command scope the last one wins. A credential variable in
    /// <paramref name="base"/> is dropped: only the token helpers may set one.
    /// </summary>
    /// <param name="credentials">The tokens git may use. Only <see cref="Access.Network"/> and
    /// <see cref="Access.BackgroundFetch"/> use them, and of those only the ones that are nothing more than a host, a
    /// name and a token; every other access drops them. They do not check the URLs: pass only the set the gate matched
    /// (<see cref="NetworkTokenAsync"/>, <see cref="TokenDecision.Attach"/>).</param>
    /// <exception cref="AskPassMissingError">A network access on Windows without histq-askpass.exe next to the app.</exception>
    public static Dictionary<string, string> Environment(
        Profile? profile, IReadOnlyDictionary<string, string> @base, Access? access = null,
        IReadOnlyList<GitCredential>? credentials = null) =>
        Build(profile, @base, Sent(access ?? Access.Write), credentials ?? []);

    /// <summary><see cref="Environment"/> for an <c>ACCESS</c> of histq_core.h.</summary>
    private static Dictionary<string, string> Build(
        Profile? profile, IReadOnlyDictionary<string, string> @base, object access,
        IReadOnlyList<GitCredential> credentials)
    {
        BuildReply reply;
        try
        {
            reply = Call<BuildReply>("git_env.build", new()
            {
                ["profile"] = Sent(profile),
                ["base"] = @base,
                ["access"] = access,
                // Its four members are those of a CREDENTIAL.
                ["credentials"] = credentials,
                ["platform"] = Platform(IgnoresEnvironmentCase),
            });
        }
        catch (CoreException error) when (error.Kind == "ask_pass_missing")
        {
            throw new AskPassMissingError(AskPassPath);
        }

        var env = new Dictionary<string, string>(reply.Env, GitRunner.EnvironmentKeyComparer);
        foreach (var secret in reply.Secrets)
        {
            // Throws when there is no such credential.
            var credential = credentials[secret.Credential];
            env[secret.Name] = secret.Form switch
            {
                "token" => credential.Token,
                "username" => credential.GitUsername,
                "bearer" => "Authorization: Bearer " + credential.Token,
                _ => throw new InvalidOperationException($"The core wants a secret as \"{secret.Form}\"."),
            };
        }

        return env;
    }

    private sealed record EnvironmentReply(Dictionary<string, string> Env);

    private sealed record BuildReply(Dictionary<string, string> Env, IReadOnlyList<Secret> Secrets);

    /// <summary>The variable <paramref name="Name"/> is still to be set, to what <paramref name="Form"/> says of the
    /// credential at <paramref name="Credential"/> in the request.</summary>
    private sealed record Secret(string Name, int Credential, string Form);

    /// <summary>
    /// The read environment for a read run in <paramref name="cwd"/>: lists the filter and diff drivers configured
    /// there first (one listing), or takes them from <paramref name="cache"/> while none of the files that listing read
    /// has changed (see <see cref="ReadEnvironmentCache"/>).
    /// </summary>
    public static async Task<Dictionary<string, string>> ReadEnvironmentAsync(
        Profile? profile, IReadOnlyDictionary<string, string> @base, GitRunner runner, string cwd,
        ReadEnvironmentCache? cache = null, CancellationToken ct = default)
    {
        var listingEnv = Environment(profile, @base, Access.Read([]));
        var listed = cache is null
            ? await DriversAsync(runner, cwd, listingEnv, ct).ConfigureAwait(false)
            : await cache.DriversAsync(runner, cwd, listingEnv, ct).ConfigureAwait(false);
        return Environment(profile, @base, Access.Read(listed.Filters, listed.Diffs));
    }

    /// <summary>
    /// The filter driver names (<c>filter.&lt;name&gt;.*</c>) and diff driver names (<c>diff.&lt;name&gt;.*</c>) of
    /// every config scope git reads in <paramref name="cwd"/>, including includes and the worktree's
    /// <c>config.worktree</c>, from one listing. <c>git config</c> itself runs nothing. Any git failure but "no match"
    /// (exit 1) throws, so a read never runs without its overrides.
    /// </summary>
    public static async Task<(IReadOnlyList<string> Filters, IReadOnlyList<string> Diffs)> DriversAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        var reply = await RunAsync<DriversReply>("git_env.read", [], runner, cwd, env, ct).ConfigureAwait(false);
        return (reply.FilterDrivers, reply.DiffDrivers);
    }

    /// <summary><see cref="DriversAsync"/>, but no git runs while nothing changed since the <paramref name="cache"/> of
    /// the core got them.</summary>
    internal static async Task<(IReadOnlyList<string> Filters, IReadOnlyList<string> Diffs)> CachedDriversAsync(
        ulong cache, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        var reply = await RunAsync<DriversReply>(
            "read_env.drivers", new() { ["cache"] = cache }, runner, cwd, env, ct).ConfigureAwait(false);
        return (reply.FilterDrivers, reply.DiffDrivers);
    }

    private sealed record DriversReply(IReadOnlyList<string> FilterDrivers, IReadOnlyList<string> DiffDrivers);

    /// <summary>
    /// The whole environment of a terminal's shell: <paramref name="baseEnvironment"/> (Histq's own) without what
    /// belongs to Histq or to a git command it runs, then the terminal's type, then the profile's identity and signing
    /// as command-scope config (from 0: they replace an inherited list) and, for a key file, the ssh command. Unlike
    /// <see cref="Environment"/> git and ssh stay interactive, since the user can answer a prompt there; with the SSH
    /// agent it sets no ssh command, so the user's own <c>GIT_SSH_COMMAND</c>, <c>core.sshCommand</c> and ssh config
    /// apply. No token, credential helper or askpass program ever reaches it. Keys are case-insensitive (Windows).
    /// </summary>
    public static Dictionary<string, string> TerminalEnvironment(
        Profile? profile, IReadOnlyDictionary<string, string> baseEnvironment)
    {
        var reply = Call<EnvironmentReply>("git_env.terminal", new()
        {
            ["profile"] = Sent(profile),
            ["base"] = baseEnvironment,
            ["base_rules"] = "windows",
            ["language"] = null,
            ["platform"] = Platform(ignoreCase: true),
        });
        return new(reply.Env, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary><paramref name="path"/> as git's sh takes it: <c>C:/...</c> on Windows, unchanged elsewhere.</summary>
    internal static string ShellPath(string path) => OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path;

    /// <summary>POSIX single quoting: <c>'</c> becomes <c>'\''</c>. For the tests alone: the core quotes what git's sh
    /// gets here, and <see cref="RebaseTodo.ShellQuoted"/> a todo's lines.</summary>
    internal static string ShellQuoted(string text) =>
        "'" + text.Replace("'", @"'\''", StringComparison.Ordinal) + "'";

    // The core.

    /// <summary>Whether <c>PATH</c> and <c>Path</c> are one variable, as <see cref="GitRunner.EnvironmentKeyComparer"/>
    /// has it.</summary>
    internal static bool IgnoresEnvironmentCase => OperatingSystem.IsWindows();

    /// <summary>The <c>PLATFORM</c> of histq_core.h. A dictionary, like every request here: unlike a member, a null in
    /// one is sent, and the core wants every key.</summary>
    internal static Dictionary<string, object?> Platform(bool ignoreCase, string? gitFolder = null) => new()
    {
        ["hooks_off"] = NoHooksPath,
        ["ssh_program"] = SshProgram,
        ["ask_pass"] = AskPassOrNull,
        // On every OS: a key path of a crafted profiles.json is refused in the tests on a Mac too.
        ["unc_rules"] = "windows",
        ["path_rules"] = OperatingSystem.IsWindows() ? "windows" : "posix",
        ["ignore_env_case"] = ignoreCase,
        // A clone without a token: the user's own transports (a typed local path included), but no `ext::` or remote
        // helper.
        ["clone_protocols"] = "ssh:https:http:git:file",
        ["root_folder"] = RootFolder,
        ["git_folder"] = gitFolder,
    };

    /// <summary>What an environment needs of <paramref name="profile"/>: not its accounts, which say nothing
    /// here.</summary>
    private static Profile? Sent(Profile? profile) =>
        profile is null
            ? null
            : new Profile(
                profile.Name, profile.Color, profile.Identity, profile.Signing, profile.SignByDefault, profile.Ssh,
                profile.Id);

    /// <summary>The <c>ACCESS</c> of histq_core.h.</summary>
    private static object Sent(Access access) => access switch
    {
        Access.WriteAccess => "write",
        Access.ReadAccess read => new { Read = new { read.FilterDrivers, read.DiffDrivers } },
        Access.NetworkAccess { Kind: NetworkKind.Push push } => new { Network = new { Push = new { push.HooksPath } } },
        Access.NetworkAccess => new { Network = "fetch" },
        Access.BackgroundFetchAccess fetch => new
        {
            BackgroundFetch = new
            {
                CredentialHelpers = fetch.CredentialHelpers.Select(entry => new[] { entry.Key, entry.Value }),
            },
        },
        _ => throw new ArgumentOutOfRangeException(nameof(access)),
    };

    /// <summary>A call that no input can make fail but for <c>ask_pass_missing</c>. The exception of any other failure
    /// has the kind of the error in its text, never the request.</summary>
    private static T Call<T>(string name, Dictionary<string, object?> request) =>
        NativeCore.Call(CoreMessage.Request(name, request), reply => reply.Decode<T>());

    /// <summary>An op whose gits run in <paramref name="cwd"/> with <paramref name="env"/>; <paramref name="request"/>
    /// is what it needs besides its <c>GIT</c>. Throws <see cref="GitError"/>, <see cref="ReadSafetyError"/>,
    /// <see cref="BackgroundFetchError"/> and, when <paramref name="ct"/> is cancelled,
    /// <see cref="OperationCanceledException"/>.</summary>
    internal static async Task<T> RunAsync<T>(
        string name, Dictionary<string, object?> request, GitRunner runner, string cwd,
        IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var observer = GitRunner.ProcessObserver;
        request["git"] = runner.LogRequest(cwd, env, isObserved: observer is not null);
        try
        {
            // Its items are the reports of the gits that ended.
            var reply = await NativeCore.RunAsync(
                CoreMessage.Request(name, request), ct,
                observer is null ? null : item => GitRunner.Report(item, observer), runner.Started)
                .ConfigureAwait(false);
            return reply.Decode<T>();
        }
        catch (CoreException error)
        {
            throw error.Kind switch
            {
                "filter_driver_not_utf8" => new ReadSafetyError(ReadSafetyErrorKind.FilterDriverNotUTF8),
                "diff_driver_not_utf8" => new ReadSafetyError(ReadSafetyErrorKind.DiffDriverNotUTF8),
                "credential_helper_not_utf8" => new ReadSafetyError(ReadSafetyErrorKind.CredentialHelperNotUTF8),
                "listing_malformed" => new ReadSafetyError(ReadSafetyErrorKind.ConfigListingMalformed),
                "repo_sets_network_config" => new BackgroundFetchError(
                    CoreMessage.Decode<ErrorReply>(Encoding.UTF8.GetBytes(error.Json)).Fields.Keys),
                _ => GitError.From(error),
            };
        }
    }

    private sealed record ErrorReply(KeyList Fields);

    private sealed record ValidReply(bool Valid);

    // Helpers, also for others.

    private static readonly UTF8Encoding StrictUTF8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary><paramref name="bytes"/> as text when they are valid UTF-8, else null (never a replacement character).</summary>
    internal static string? DecodeUTF8(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return StrictUTF8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>The NUL-separated fields of <paramref name="data"/>, empty ones dropped.</summary>
    internal static List<ReadOnlyMemory<byte>> SplitOnNul(byte[] data)
    {
        var fields = new List<ReadOnlyMemory<byte>>();
        var start = 0;
        for (var i = 0; i <= data.Length; i++)
        {
            if (i == data.Length || data[i] == 0)
            {
                if (i > start)
                {
                    fields.Add(data.AsMemory(start, i - start));
                }

                start = i + 1;
            }
        }

        return fields;
    }

    /// <summary>This process's environment, keyed as GitRunner keys it.</summary>
    private static Dictionary<string, string> ProcessEnvironment()
    {
        var env = new Dictionary<string, string>(GitRunner.EnvironmentKeyComparer);
        foreach (System.Collections.DictionaryEntry entry in System.Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string value)
            {
                env[key] = value;
            }
        }

        return env;
    }

    /// <summary>The value of <paramref name="key"/> in <paramref name="variables"/>, its name matched case-insensitively.</summary>
    private static string? LookupIgnoringCase(IReadOnlyDictionary<string, string> variables, string key)
    {
        if (variables.TryGetValue(key, out var exact))
        {
            return exact;
        }

        foreach (var (name, value) in variables)
        {
            if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>
    /// The folder of the Windows path <paramref name="file"/> (either separator, so it also works off Windows); null
    /// when it has none.
    /// </summary>
    private static string? WindowsFolder(string? file)
    {
        var cut = file?.LastIndexOfAny(['\\', '/']) ?? -1;
        if (file is null || cut <= 0)
        {
            return null;
        }

        // `C:\git.exe` is in `C:\`, not in the drive-relative `C:`.
        return file[cut - 1] == ':' ? file[..(cut + 1)] : file[..cut];
    }
}
