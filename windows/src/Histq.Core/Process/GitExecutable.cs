// The git binary Histq runs: the path set in Settings, else the first usable git in an ordered list of folders, so no
// read waits for a shell. On Windows the folders are the PATH entries, then Git for Windows' usual cmd folders; on
// other systems (the Mac, where the tests also run) the fixed Swift list (Homebrew on Apple silicon, then Intel, then
// /usr/bin). The Rust core (core/histq-core/src/toolchain.rs) knows the folders, searches them and checks that a git
// runs and is at least 2.36: GIT_CONFIG_COUNT needs 2.31, `worktree list --porcelain -z` and a boolean core.fsmonitor
// need 2.36. Only fully qualified folders are searched, so a git(.exe) in a repository or the current directory is
// never run. Unlike the Mac app, a searched git that cannot be used (too old, no version, does not start) moves the
// search on to the next folder. The rules for the path set in Settings stay here: a UNC or device path is refused
// before anything touches it (Windows would connect to its server). SshTools finds ssh, ssh-keygen and ssh-keyscan the
// same way (Windows' own OpenSSH first, then the one Git for Windows ships next to git).
using System.Globalization;
using System.Text;
using IOPath = System.IO.Path;

namespace Histq.Core;

/// <summary>A git version such as <c>2.39.5</c>.</summary>
public readonly record struct GitVersion(int Major, int Minor, int Patch = 0) : IComparable<GitVersion>
{
    /// <summary>
    /// Parses <c>git --version</c> output: <c>git version 2.39.5 (Apple Git-154)</c>, <c>git version 2.47.0.rc1</c>,
    /// <c>git version 2.45.0.windows.1</c>. Null when it is not one.
    /// </summary>
    public static GitVersion? Parse(string output)
    {
        var version = NativeCore.Call(
            CoreMessage.Request("git.version", new { output }), reply => reply.Decode<ParseReply>()).Version;
        return version is null ? null : FromCore(version);
    }

    private sealed record ParseReply(int[]? Version);

    /// <summary>Major, minor and patch, as the core sends a version.</summary>
    internal static GitVersion FromCore(int[] numbers) => new(numbers[0], numbers[1], numbers[2]);

    public int CompareTo(GitVersion other)
    {
        var major = Major.CompareTo(other.Major);
        if (major != 0)
        {
            return major;
        }

        var minor = Minor.CompareTo(other.Minor);
        return minor != 0 ? minor : Patch.CompareTo(other.Patch);
    }

    public static bool operator <(GitVersion left, GitVersion right) => left.CompareTo(right) < 0;

    public static bool operator >(GitVersion left, GitVersion right) => left.CompareTo(right) > 0;

    public static bool operator <=(GitVersion left, GitVersion right) => left.CompareTo(right) <= 0;

    public static bool operator >=(GitVersion left, GitVersion right) => left.CompareTo(right) >= 0;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");
}

/// <summary>Why no usable git was found (the cases of <see cref="GitExecutableError"/>).</summary>
public enum GitExecutableErrorKind
{
    /// <summary>Only /usr/bin/git is available (Mac) and the Command Line Tools are not installed.</summary>
    CommandLineToolsMissing,

    /// <summary>No git in any of the searched folders.</summary>
    NotFound,

    /// <summary>The path set in Settings is not an absolute path to an executable file (or could not be started).</summary>
    NotExecutable,

    /// <summary>The git found is older than <see cref="GitExecutable.MinimumVersion"/>.</summary>
    TooOld,

    /// <summary><c>git --version</c> failed or printed something unexpected.</summary>
    UnrecognizedVersion,
}

/// <summary>Why no usable git was found. Equal when the kind and its value are equal.</summary>
public sealed class GitExecutableError : Exception, IEquatable<GitExecutableError>
{
    private GitExecutableError(
        GitExecutableErrorKind kind, string message, string? executablePath = null, GitVersion? version = null,
        string? output = null)
        : base(message)
    {
        Kind = kind;
        ExecutablePath = executablePath;
        Version = version;
        Output = output;
    }

    public GitExecutableErrorKind Kind { get; }

    /// <summary>The path that is not executable (<see cref="GitExecutableErrorKind.NotExecutable"/>).</summary>
    public string? ExecutablePath { get; }

    /// <summary>The version that is too old (<see cref="GitExecutableErrorKind.TooOld"/>).</summary>
    public GitVersion? Version { get; }

    /// <summary>
    /// The trimmed <c>git --version</c> output, sanitized and cut for display
    /// (<see cref="GitExecutableErrorKind.UnrecognizedVersion"/>).
    /// </summary>
    public string? Output { get; }

    public static GitExecutableError CommandLineToolsMissing() =>
        new(GitExecutableErrorKind.CommandLineToolsMissing, "The Command Line Tools are not installed.");

    public static GitExecutableError NotFound() => new(GitExecutableErrorKind.NotFound, "Git was not found.");

    public static GitExecutableError NotExecutable(string path) =>
        new(GitExecutableErrorKind.NotExecutable, $"{path} is not an executable git.", executablePath: path);

    public static GitExecutableError TooOld(GitVersion version) =>
        new(GitExecutableErrorKind.TooOld,
            $"Git {version} is too old: Histq needs {GitExecutable.MinimumVersion} or later.", version: version);

    /// <summary>
    /// <paramref name="output"/> comes from whatever binary ran, so it is kept sanitized and cut to
    /// <see cref="MaxOutputLength"/> text elements (<see cref="DisplayText.Sanitize"/>): the message and
    /// <see cref="Output"/> reach the UI, logs and prompts as they are.
    /// </summary>
    public static GitExecutableError UnrecognizedVersion(string output)
    {
        var shown = DisplayText.Sanitize(output.Trim(), MaxOutputLength);
        return new(GitExecutableErrorKind.UnrecognizedVersion, $"Unrecognized git version: {shown}", output: shown);
    }

    /// <summary>The most text elements of <c>git --version</c> output an <see cref="GitExecutableErrorKind.UnrecognizedVersion"/> keeps.</summary>
    public const int MaxOutputLength = 200;

    public bool Equals(GitExecutableError? other) =>
        other is not null && Kind == other.Kind && Version == other.Version
        && string.Equals(ExecutablePath, other.ExecutablePath, StringComparison.Ordinal)
        && string.Equals(Output, other.Output, StringComparison.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as GitExecutableError);

    public override int GetHashCode() => HashCode.Combine(
        Kind, Version, ExecutablePath is null ? 0 : StringComparer.Ordinal.GetHashCode(ExecutablePath),
        Output is null ? 0 : StringComparer.Ordinal.GetHashCode(Output));
}

/// <summary>A git binary that was checked to run and to be recent enough.</summary>
/// <param name="ExecutablePath">The absolute path of the git binary.</param>
public sealed record GitExecutable(string ExecutablePath, GitVersion Version)
{
    /// <summary>For the texts that name it: the core checks against its own <c>GitVersion::MINIMUM</c>, which must be
    /// the same.</summary>
    public static readonly GitVersion MinimumVersion = new(2, 36);

    /// <summary>Where <see cref="ResolveAsync"/> looks for git off Windows, in order, when no override is set.</summary>
    public static IReadOnlyList<string> SearchDirectories { get; } = ["/opt/homebrew/bin", "/usr/local/bin", "/usr/bin"];

    /// <summary>The fixed PATH of automatic reads off Windows.</summary>
    public const string FixedPath = "/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin";

    /// <summary>The file name searched for in each folder: <c>git.exe</c> on Windows, else <c>git</c>.</summary>
    public static string FileName => OperatingSystem.IsWindows() ? "git.exe" : "git";

    /// <summary>
    /// The folders searched when none are given: <see cref="WindowsSearchDirectories"/> of this process's PATH and
    /// environment on Windows, else <see cref="SearchDirectories"/>.
    /// </summary>
    public static IReadOnlyList<string> DefaultDirectories() =>
        OperatingSystem.IsWindows()
            ? WindowsSearchDirectories(Environment.GetEnvironmentVariable("PATH"), Environment.GetEnvironmentVariable)
            : SearchDirectories;

    /// <summary>
    /// The Windows search order: each entry of <paramref name="path"/> (<c>;</c>-separated, quotes and spaces around
    /// it removed, empty ones dropped), then <c>%ProgramFiles%\Git\cmd</c>, <c>%ProgramFiles(x86)%\Git\cmd</c>,
    /// <c>%LOCALAPPDATA%\Programs\Git\cmd</c> and <c>%USERPROFILE%\scoop\apps\git\current\cmd</c> (skipped when the
    /// variable is unset). It works on any OS and touches no disk; <see cref="ResolveAsync"/> then skips every folder
    /// that is not fully qualified (relative, <c>.</c>, drive-relative <c>\x</c>).
    /// </summary>
    public static IReadOnlyList<string> WindowsSearchDirectories(string? path, Func<string, string?> environment) =>
        FoldersFromCore("git.windows_folders", new
        {
            path,
            programFiles = environment("ProgramFiles"),
            programFilesX86 = environment("ProgramFiles(x86)"),
            localAppData = environment("LOCALAPPDATA"),
            userProfile = environment("USERPROFILE"),
        });

    /// <summary>The reply to <c>git.windows_folders</c> or <c>ssh.windows_folders</c> of histq_core.h.</summary>
    internal static IReadOnlyList<string> FoldersFromCore<T>(string name, T places) =>
        NativeCore.Call(CoreMessage.Request(name, places), reply => reply.Decode<FoldersReply>()).Folders;

    private sealed record FoldersReply(string[] Folders);

    /// <summary>
    /// <paramref name="overridePath"/> (a path from Settings, <c>~</c> allowed) when set, else the first usable git in
    /// <paramref name="directories"/> (<see cref="DefaultDirectories"/> by default; folders that are not fully
    /// qualified are skipped). An override that is not an absolute path to an executable, or is a UNC or device path
    /// (refused before anything touches it, as the App's gitPath check does), throws instead of falling back, so
    /// Settings can show the problem. A searched git that cannot be used (it does not start, is too old or prints no
    /// version) is skipped for the next one; when none is usable the first such error is thrown. On the Mac a
    /// /usr/bin/git found while the Command Line Tools are missing is skipped too; if nothing else is found the error
    /// is <see cref="GitExecutableErrorKind.CommandLineToolsMissing"/>. <paramref name="isExecutable"/> replaces the
    /// file check of this class (tests); the core still makes its own. It takes one <c>git --version</c> per candidate
    /// tried (and <c>xcode-select -p</c> for the Mac's /usr/bin/git).
    /// </summary>
    public static async Task<GitExecutable> ResolveAsync(
        string? overridePath = null, IReadOnlyList<string>? directories = null, Func<string, bool>? isExecutable = null,
        CancellationToken ct = default)
    {
        var trimmed = overridePath?.Trim();
        if (!string.IsNullOrEmpty(trimmed))
        {
            // Before the file check: even that reaches the server a UNC path names.
            RefuseUncOrDevice(trimmed);
            var path = ExpandTilde(trimmed);
            // Again after `~`: a home folder can be on a share.
            RefuseUncOrDevice(path);
            if (!IOPath.IsPathFullyQualified(path) || !(isExecutable ?? IsExecutable)(path))
            {
                throw GitExecutableError.NotExecutable(path);
            }

            return await ValidateAsync(path, ct).ConfigureAwait(false);
        }

        directories ??= DefaultDirectories();
        return isExecutable is null
            ? await FindAsync("folders", directories, ct).ConfigureAwait(false)
            : await FindAsync("paths", [.. Candidates(directories, isExecutable)], ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The absolute paths a search tries, in order, for <see cref="SshTools"/> and for a <see cref="ResolveAsync"/>
    /// with its own file check (else the core lists them, by the same rules): <see cref="FileName"/> in each fully
    /// qualified folder of <paramref name="directories"/> (each folder once) for which <paramref name="isExecutable"/>
    /// holds. A UNC or device folder is skipped unchecked: even the file check would reach its server.
    /// </summary>
    internal static IEnumerable<string> Candidates(IReadOnlyList<string> directories, Func<string, bool> isExecutable)
    {
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var directory in directories)
        {
            if (!IOPath.IsPathFullyQualified(directory) || PathFlavor.Host.IsUncOrDevice(directory)
                || !seen.Add(directory))
            {
                continue;
            }

            var candidate = IOPath.Combine(directory, FileName);
            if (isExecutable(candidate))
            {
                yield return candidate;
            }
        }
    }

    /// <summary>
    /// Checks the git at <paramref name="path"/>: a UNC or device path is refused first (<see
    /// cref="GitExecutableErrorKind.NotExecutable"/>, nothing probed or started); on the Mac the Command Line Tools
    /// when it is /usr/bin/git (links resolved), which is then replaced by the git of the developer folder
    /// <c>xcode-select -p</c> names when there is one; then <c>git --version</c> against <see cref="MinimumVersion"/>.
    /// </summary>
    public static async Task<GitExecutable> ValidateAsync(string path, CancellationToken ct = default)
    {
        RefuseUncOrDevice(path.Trim());
        return await FindAsync("paths", [path], ct).ConfigureAwait(false);
    }

    /// <summary>The first usable git of <paramref name="places"/>: <paramref name="kind"/> says whether they are
    /// <c>folders</c> to look in or <c>paths</c> of gits (<c>FIND</c> of histq_core.h). None at all is
    /// <see cref="GitExecutableErrorKind.NotFound"/>.</summary>
    private static async Task<GitExecutable> FindAsync(string kind, IReadOnlyList<string> places, CancellationToken ct)
    {
        CoreMessage reply;
        try
        {
            reply = await NativeCore.RunAsync(CoreMessage.Request("git.find", new
            {
                search = new Dictionary<string, IReadOnlyList<string>> { [kind] = places },
                // An unusable git early in PATH (a stub, an old copy) must not hide a good one after it.
                onUnusable = "next",
                stopMode = "kill_tree",
            }), ct).ConfigureAwait(false);
        }
        catch (CoreException error)
        {
            throw From(error);
        }

        var found = reply.Decode<FindReply>();
        return new GitExecutable(found.Path, GitVersion.FromCore(found.Version));
    }

    private sealed record FindReply(string Path, int[] Version);

    /// <summary>The core's error as a <see cref="GitExecutableError"/>; one that says nothing about a git is a
    /// <see cref="GitError"/>.</summary>
    private static Exception From(CoreException error)
    {
        ErrorFields Fields() => CoreMessage.Decode<ErrorMessage>(Encoding.UTF8.GetBytes(error.Json)).Fields;
        return error.Kind switch
        {
            "git_tools_missing" => GitExecutableError.CommandLineToolsMissing(),
            "git_not_found" => GitExecutableError.NotFound(),
            "git_not_executable" => GitExecutableError.NotExecutable(Fields().Path!),
            "git_too_old" => GitExecutableError.TooOld(GitVersion.FromCore(Fields().Version!)),
            "git_unrecognized" => GitExecutableError.UnrecognizedVersion(Fields().Output!),
            _ => GitError.From(error),
        };
    }

    private sealed record ErrorMessage(ErrorFields Fields);

    private sealed record ErrorFields(string? Path, int[]? Version, string? Output);

    /// <summary>
    /// Throws <see cref="GitExecutableErrorKind.NotExecutable"/> for a UNC or device path
    /// (<c>\\server\share\git.exe</c>, <c>\\?\...</c>): running it, or even checking it on disk, would reach that
    /// server. The same rule and error as the App's gitPath check (GitWarmup.IsRefusedOverride).
    /// </summary>
    private static void RefuseUncOrDevice(string trimmed)
    {
        if (PathFlavor.Host.IsUncOrDevice(trimmed))
        {
            throw GitExecutableError.NotExecutable(trimmed);
        }
    }

    /// <summary><paramref name="path"/> with a leading <c>~</c> (alone or before a separator) as the home folder.</summary>
    private static string ExpandTilde(string path)
    {
        if (path == "~")
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        var separated = path.StartsWith("~/", StringComparison.Ordinal)
                        || (OperatingSystem.IsWindows() && path.StartsWith(@"~\", StringComparison.Ordinal));
        return separated
            ? IOPath.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..])
            : path;
    }

    /// <summary>
    /// A file (not a folder) that can run: on Windows an <c>.exe</c> (a <c>.bat</c> or <c>.cmd</c> would run through
    /// cmd.exe, which re-parses the arguments), elsewhere one with an execute bit.
    /// </summary>
    internal static bool IsExecutable(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            return string.Equals(IOPath.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase);
        }

        try
        {
            const UnixFileMode execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            return (File.GetUnixFileMode(path) & execute) != 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>An OpenSSH tool Histq runs.</summary>
public enum SshTool
{
    Ssh,
    Keygen,
    Keyscan,
}

/// <summary>
/// The OpenSSH tools, each an absolute path, or null when it is not available (the UI says so). On Windows each is taken
/// from <c>%SystemRoot%\System32\OpenSSH</c> first, then from Git for Windows' <c>usr\bin</c> next to the git found;
/// elsewhere (the Mac, where the tests run) from the fully qualified folders of PATH. Like git, a tool is never looked up
/// in the current directory or a UNC folder, so the path handed to the runner is always absolute.
/// </summary>
public sealed record SshTools(string? Ssh, string? Keygen, string? Keyscan)
{
    private static readonly Lazy<SshTools> LazyDefault = new(() => Resolve(DefaultDirectories()));

    /// <summary>The tools of this machine, resolved once (thread-safe) on first use.</summary>
    public static SshTools Default => LazyDefault.Value;

    /// <summary>The file name of <paramref name="tool"/>: <c>ssh-keygen.exe</c> on Windows, else <c>ssh-keygen</c>.</summary>
    public static string FileName(SshTool tool)
    {
        var name = tool switch
        {
            SshTool.Ssh => "ssh",
            SshTool.Keygen => "ssh-keygen",
            _ => "ssh-keyscan",
        };
        return OperatingSystem.IsWindows() ? name + ".exe" : name;
    }

    /// <summary>
    /// The Windows search order: <c>&lt;systemRoot&gt;\System32\OpenSSH</c>, then the <c>usr\bin</c> of the Git for
    /// Windows install that holds <paramref name="gitPath"/>: <c>Git\cmd\git.exe</c>, <c>Git\bin\git.exe</c>,
    /// <c>Git\mingw64\bin\git.exe</c>, <c>Git\mingw32\bin\git.exe</c> or <c>Git\clangarm64\bin\git.exe</c> lead to
    /// <c>Git\usr\bin</c>. Any other layout, or an install folder that is a drive root (<c>C:\bin\git.exe</c> would
    /// name <c>C:\usr\bin</c>, a folder any user can make), adds no Git folder. Either part is skipped when its value is
    /// unset. It works on any OS and touches no disk.
    /// </summary>
    public static IReadOnlyList<string> WindowsSearchDirectories(string? systemRoot, string? gitPath) =>
        GitExecutable.FoldersFromCore("ssh.windows_folders", new { systemRoot, git = gitPath });

    /// <summary>
    /// The folders searched when none are given: on Windows <see cref="WindowsSearchDirectories"/> of
    /// <c>%SystemRoot%</c> and the first git of <see cref="GitExecutable.DefaultDirectories"/> (found by a file check
    /// only: no process runs); elsewhere the entries of PATH.
    /// </summary>
    public static IReadOnlyList<string> DefaultDirectories()
    {
        if (!OperatingSystem.IsWindows())
        {
            return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':');
        }

        var git = GitExecutable.Candidates(GitExecutable.DefaultDirectories(), GitExecutable.IsExecutable).FirstOrDefault();
        return WindowsSearchDirectories(Environment.GetEnvironmentVariable("SystemRoot"), git);
    }

    /// <summary>
    /// Each tool from the first of <paramref name="directories"/> that holds it (<paramref name="isExecutable"/>
    /// replaces the file check in tests). Folders that are not fully qualified, or are UNC or device paths, are skipped
    /// unchecked.
    /// </summary>
    public static SshTools Resolve(IReadOnlyList<string> directories, Func<string, bool>? isExecutable = null)
    {
        isExecutable ??= GitExecutable.IsExecutable;
        var usable = directories
            .Where(folder => IOPath.IsPathFullyQualified(folder) && !PathFlavor.Host.IsUncOrDevice(folder))
            .ToList();
        string? Find(SshTool tool) =>
            usable.Select(folder => IOPath.Combine(folder, FileName(tool))).FirstOrDefault(isExecutable);
        return new SshTools(Find(SshTool.Ssh), Find(SshTool.Keygen), Find(SshTool.Keyscan));
    }
}
