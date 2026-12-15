// Reads a repository's submodules: their `.gitmodules` entries, the commit the index records for each (its gitlink) and
// the state of each checkout, read in the submodule's own folder with its own read environment; and the commits between
// two pointers of one submodule. Names and paths come from `.gitmodules`, which the repo controls: they only ever reach
// git after `--`, as literal pathspecs. Ported from SubmoduleReader.swift at 888c259.
//
// Windows forms: a `.gitmodules` path must pass RepoPath.IsSafe (the Mac rule plus `\`, drive, UNC, device and `.git`
// names), so it never names a place outside the worktree before a file call; a submodule folder is read only when every
// folder from the parent down to it and its `.git` are real ones, read without following any link (Git for Windows
// walks a junction as a plain folder; a true symlink is refused too); paths are decoded strictly on both sides of the
// `.gitmodules`/index match; and git's ceiling is given in `C:/` form.
using System.Text;

namespace Histq.Core;

/// <summary>Where a submodule's checkout is: <see cref="NotInitialized"/>, <see cref="NotCheckedOut"/> or
/// <see cref="CheckedOut"/>.</summary>
public abstract record SubmoduleState
{
    private SubmoduleState()
    {
    }

    /// <summary>No <c>submodule.&lt;name&gt;.url</c> in the parent's config (<c>git submodule init</c> was not run).</summary>
    public sealed record NotInitialized : SubmoduleState;

    /// <summary>Initialized, but its folder holds no checkout.</summary>
    public sealed record NotCheckedOut : SubmoduleState;

    /// <summary><paramref name="Head"/> is the checked-out commit; <paramref name="Branch"/> the short branch name, null
    /// when detached.</summary>
    public sealed record CheckedOut(string Head, string? Branch) : SubmoduleState;
}

/// <param name="Path">From the repository root, with <c>/</c>; a nested submodule's path starts with its parents'
/// paths.</param>
/// <param name="Branch">The branch <c>.gitmodules</c> configures (<c>submodule.&lt;name&gt;.branch</c>).</param>
/// <param name="RecordedCommit">The commit the parent's index records (the gitlink).</param>
/// <param name="ChangeCount">The submodule's status entries, untracked files included; 0 unless checked out.</param>
public sealed record Submodule(
    string Name, string Path, string? Url, string? Branch, string RecordedCommit, SubmoduleState State, int ChangeCount)
{
    public string Id => Path;

    /// <summary>The checkout is on another commit than the recorded one.</summary>
    public bool IsMoved => State is SubmoduleState.CheckedOut checkedOut
        && !string.Equals(checkedOut.Head, RecordedCommit, StringComparison.Ordinal);
}

/// <summary>The commits between two pointers of one submodule.</summary>
/// <param name="From">Null for a newly added submodule.</param>
/// <param name="Available">False when <paramref name="From"/> or <paramref name="To"/> is not in the submodule's
/// checkout (not fetched, or no checkout); nothing else is read then.</param>
/// <param name="Ahead">Commits in <paramref name="To"/> but not in <paramref name="From"/> (every commit of
/// <paramref name="To"/> for a new submodule).</param>
/// <param name="Behind">Commits in <paramref name="From"/> but not in <paramref name="To"/>.</param>
/// <param name="Commits">Up to <see cref="SubmoduleReader.CommitLimit"/> of the commits on either side, newest
/// first.</param>
public sealed record SubmoduleChange(
    string? From, string To, bool Available, int Ahead, int Behind, IReadOnlyList<SubmoduleChange.Commit> Commits)
{
    public bool Equals(SubmoduleChange? other) =>
        other is not null
        && string.Equals(From, other.From, StringComparison.Ordinal)
        && string.Equals(To, other.To, StringComparison.Ordinal)
        && Available == other.Available
        && Ahead == other.Ahead
        && Behind == other.Behind
        && Commits.SequenceEqual(other.Commits);

    public override int GetHashCode() => HashCode.Combine(StringComparer.Ordinal.GetHashCode(To), Ahead, Behind, Commits.Count);

    /// <param name="Refs">The refs pointing at it, as git decorates them (<c>HEAD -&gt; main</c>, <c>tag: v1</c>,
    /// <c>origin/main</c>).</param>
    /// <param name="IsNew">In <c>To</c> but not in <c>From</c>; false for a commit the pointer moved back past.</param>
    public sealed record Commit(
        string Sha, string Subject, string Author, DateTimeOffset Date, IReadOnlyList<string> Refs, bool IsNew)
    {
        public string Id => Sha;

        public bool Equals(Commit? other) =>
            other is not null
            && string.Equals(Sha, other.Sha, StringComparison.Ordinal)
            && string.Equals(Subject, other.Subject, StringComparison.Ordinal)
            && string.Equals(Author, other.Author, StringComparison.Ordinal)
            && Date == other.Date
            && Refs.SequenceEqual(other.Refs, StringComparer.Ordinal)
            && IsNew == other.IsNew;

        public override int GetHashCode() => HashCode.Combine(StringComparer.Ordinal.GetHashCode(Sha), Date, IsNew);
    }
}

public static class SubmoduleReader
{
    public const int CommitLimit = 50;

    /// <summary>
    /// The submodules of the worktree at <paramref name="cwd"/>, nested ones included, in index order (each before its
    /// own nested ones). Only <c>.gitmodules</c> entries with a gitlink in the index are listed (a conflicted gitlink is
    /// left out). Without a <c>.gitmodules</c> file it returns an empty list and runs no git. A checked-out submodule is
    /// read in its folder with the read environment built there (<see cref="OwnRepository"/>), so its own filters stay
    /// off; a submodule git cannot read (a broken <c>.git</c> file) is listed as not checked out (a timeout still
    /// throws), and one with its own <c>.git</c> as checked out even when not initialized. A submodule whose folder is
    /// below a link or is one is never read (<see cref="IsCheckout"/>). Throws <see cref="GitError"/> and
    /// <see cref="GitInvocation.ReadSafetyError"/>.
    /// </summary>
    public static async Task<IReadOnlyList<Submodule>> ListAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> @base, CancellationToken ct = default)
    {
        if (!HasGitmodules(cwd))
        {
            return [];
        }

        var env = ParentEnvironment(@base);
        var entries = await GitmodulesAsync(runner, cwd, env, ct).ConfigureAwait(false);
        if (entries.Count == 0)
        {
            return [];
        }

        var links = await GitlinksAsync(
            ["ls-files", "-s", "-z"], entries.Select(entry => entry.Path).ToList(), runner, cwd, env, ct)
            .ConfigureAwait(false);
        var initialized = await InitializedNamesAsync(runner, cwd, env, ct).ConfigureAwait(false);
        // One submodule at a time, so a repo with many submodules does not start dozens of git processes.
        var submodules = new List<Submodule>();
        foreach (var (path, sha) in links)
        {
            var entry = entries.FirstOrDefault(candidate => string.Equals(candidate.Path, path, StringComparison.Ordinal));
            if (entry is null)
            {
                continue;
            }

            submodules.AddRange(
                await ReadAsync(entry, sha, initialized.Contains(entry.Name), runner, cwd, @base, ct).ConfigureAwait(false));
        }

        return submodules;
    }

    /// <summary>
    /// The commit each submodule of <c>.gitmodules</c> (as the worktree has it) points to in <paramref name="revision"/>,
    /// by path; a path with no gitlink there is left out. Without a <c>.gitmodules</c> file it returns an empty
    /// dictionary and runs no git. Throws <see cref="GitError"/>.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, string>> RecordedAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> @base, string revision,
        CancellationToken ct = default)
    {
        var recorded = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!HasGitmodules(cwd))
        {
            return recorded;
        }

        var env = ParentEnvironment(@base);
        var entries = await GitmodulesAsync(runner, cwd, env, ct).ConfigureAwait(false);
        if (entries.Count == 0)
        {
            return recorded;
        }

        var links = await GitlinksAsync(
            ["ls-tree", "-z", "--end-of-options", revision], entries.Select(entry => entry.Path).ToList(), runner, cwd,
            env, ct).ConfigureAwait(false);
        foreach (var (path, sha) in links)
        {
            recorded.TryAdd(path, sha);
        }

        return recorded;
    }

    /// <summary>
    /// The commits between <paramref name="from"/> and <paramref name="to"/> in the submodule checked out at
    /// <paramref name="folder"/>, read with the read environment built there (<see cref="OwnRepository"/>).
    /// <paramref name="from"/> null: a newly added submodule, every commit of <paramref name="to"/> is new. Nothing is
    /// read (not available) when a revision is not a full hash, or <paramref name="folder"/> is not a real folder with
    /// its own <c>.git</c> (<see cref="HasOwnGit"/>). Throws <see cref="GitError"/> and
    /// <see cref="GitInvocation.ReadSafetyError"/>.
    /// </summary>
    public static async Task<SubmoduleChange> ChangeAsync(
        GitRunner runner, string folder, IReadOnlyDictionary<string, string> @base, string? from, string to,
        CancellationToken ct = default)
    {
        var unavailable = new SubmoduleChange(from, to, Available: false, Ahead: 0, Behind: 0, Commits: []);
        var revisions = from is null ? new[] { to } : [from, to];
        if (!revisions.All(revision => LogParser.IsHash(revision)) || !HasOwnGit(folder))
        {
            return unavailable;
        }

        var env = await GitInvocation.ReadEnvironmentAsync(null, OwnRepository(@base, folder), runner, folder, ct: ct)
            .ConfigureAwait(false);
        var check = await runner.RunAsync(
            ["cat-file", "--batch-check"], folder, env,
            stdin: Encoding.UTF8.GetBytes(string.Concat(revisions.Select(revision => revision + "^{commit}\n"))), ct: ct)
            .ConfigureAwait(false);
        var found = ReadParsing.SplitText(check.Text, '\n').Count(line => line.Contains(" commit ", StringComparison.Ordinal));
        if (found != revisions.Length)
        {
            return unavailable;
        }

        string[] range = from is null ? [to] : ["--left-right", $"{from}...{to}"];
        var counts = (await runner.RunAsync(["rev-list", "--count", .. range, "--"], folder, env, ct: ct)
                .ConfigureAwait(false)).Text
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(field => ReadParsing.Integer(field))
            .OfType<int>()
            .ToList();
        const string format = "--format=%m%x1f%H%x1f%at%x1f%D%x1f%an%x1f%s";
        var log = await runner.RunAsync(
            ["log", "-z", $"--max-count={CommitLimit}", format, .. range, "--"], folder, env, ct: ct)
            .ConfigureAwait(false);
        var commits = ParseCommits(log.Text);
        return new SubmoduleChange(
            from, to, Available: true, Ahead: counts.Count > 0 ? counts[^1] : 0, Behind: counts.Count == 2 ? counts[0] : 0,
            commits);
    }

    /// <summary>
    /// The commits <paramref name="shas"/> in the submodule checked out at <paramref name="folder"/> (its subject, author
    /// and date; no refs), read with the read environment built there (<see cref="OwnRepository"/>), in
    /// <paramref name="shas"/>' order; a sha the checkout does not have is left out (and nothing is read when it is not
    /// checked out (<see cref="HasOwnGit"/>) or a sha is not a full hash). Throws <see cref="GitError"/> and
    /// <see cref="GitInvocation.ReadSafetyError"/>.
    /// </summary>
    public static async Task<IReadOnlyList<SubmoduleChange.Commit>> CommitsAsync(
        GitRunner runner, string folder, IReadOnlyDictionary<string, string> @base, IReadOnlyList<string> shas,
        CancellationToken ct = default)
    {
        if (shas.Count == 0 || !shas.All(sha => LogParser.IsHash(sha)) || !HasOwnGit(folder))
        {
            return [];
        }

        var env = await GitInvocation.ReadEnvironmentAsync(null, OwnRepository(@base, folder), runner, folder, ct: ct)
            .ConfigureAwait(false);
        var log = await runner.RunAsync(
            ["log", "-z", "--no-walk=unsorted", "--ignore-missing", "--format=%m%x1f%H%x1f%at%x1f%x1f%an%x1f%s",
             "--end-of-options", .. shas, "--"],
            folder, env, ct: ct).ConfigureAwait(false);
        return ParseCommits(log.Text);
    }

    /// <summary>
    /// Whether <paramref name="folder"/> is a submodule checkout git may read: it lies inside <paramref name="parent"/>
    /// (<see cref="RepoPath.IsSafe"/> relative path), every folder from <paramref name="parent"/> down to it and
    /// <paramref name="folder"/> itself is a real folder, read without following any link (a symlink, a junction, a mount
    /// point: Git for Windows walks a junction as a plain folder, and a true symlink is refused too), and it has its own
    /// <c>.git</c> (file or folder, not a link; without one, git would read the parent). The Mac resolves symlinks and
    /// accepts a link that stays inside the parent; here any link is refused.
    /// </summary>
    internal static bool IsCheckout(string folder, string parent)
    {
        string relative;
        try
        {
            relative = System.IO.Path.GetRelativePath(
                System.IO.Path.GetFullPath(parent), System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(folder)));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException)
        {
            return false;
        }

        if (System.IO.Path.IsPathRooted(relative) || !RepoPath.IsSafe(relative))
        {
            return false;
        }

        string checkedFolder;
        try
        {
            checkedFolder = RepoPath.CheckedFolders(parent, relative, create: false);
        }
        catch (UndoError)
        {
            return false;
        }

        return HasOwnGit(checkedFolder);
    }

    /// <summary>
    /// <paramref name="base"/> with the folder's parent as git's ceiling (<c>GIT_CEILING_DIRECTORIES</c>): a
    /// <c>.git</c> that is no repository (an empty folder) makes git fail instead of walking up and reading the parent
    /// repository as the submodule. The ceiling is the full path of <paramref name="folder"/>'s parent (a trailing
    /// separator on <paramref name="folder"/> ignored), in <c>C:/</c> form on Windows.
    /// </summary>
    internal static Dictionary<string, string> OwnRepository(IReadOnlyDictionary<string, string> @base, string folder)
    {
        var env = new Dictionary<string, string>(@base, GitRunner.EnvironmentKeyComparer);
        var full = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(folder));
        var ceiling = System.IO.Path.GetDirectoryName(full) ?? full;
        env["GIT_CEILING_DIRECTORIES"] = OperatingSystem.IsWindows() ? ceiling.Replace('\\', '/') : ceiling;
        return env;
    }

    // Private

    private sealed record Entry(string Name, string Path, string? Url, string? Branch);

    /// <summary><c>.gitmodules</c> at the worktree root, a regular file (not followed through a link).</summary>
    private static bool HasGitmodules(string cwd) =>
        RepoPath.Lstat(System.IO.Path.Combine(cwd, ".gitmodules")) == RepoPath.EntryKind.File;

    /// <summary><paramref name="folder"/> is a real folder (not a link) with its own <c>.git</c> file or folder (not a
    /// link), read without following links.</summary>
    private static bool HasOwnGit(string folder)
    {
        var trimmed = System.IO.Path.TrimEndingDirectorySeparator(folder);
        return RepoPath.Lstat(trimmed) == RepoPath.EntryKind.Directory
            && RepoPath.Lstat(System.IO.Path.Combine(trimmed, ".git")) is RepoPath.EntryKind.File or RepoPath.EntryKind.Directory;
    }

    /// <summary>
    /// The parent's reads (<c>config</c>, <c>ls-files -s</c>, <c>ls-tree</c>) run no filter or diff driver, so the read
    /// environment needs no driver list.
    /// </summary>
    private static Dictionary<string, string> ParentEnvironment(IReadOnlyDictionary<string, string> @base) =>
        GitInvocation.Environment(null, @base, GitInvocation.Access.Read([]));

    /// <summary>
    /// The <c>.gitmodules</c> entries with a path, in file order. Includes are not followed (<c>--no-includes</c>); a path
    /// that is not valid UTF-8 or not <see cref="IsSafePath"/> is skipped, as is a second entry for a path. The first
    /// value of each variable wins.
    /// </summary>
    private static async Task<List<Entry>> GitmodulesAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        var output = await runner.RunAsync(
            ["config", "-z", "--no-includes", "--file", ".gitmodules", "--get-regexp", @"^submodule\..*\.(path|url|branch)$"],
            cwd, env, allowedExitCodes: [0, 1], ct: ct).ConfigureAwait(false);
        var order = new List<string>();
        var values = new Dictionary<string, Dictionary<string, string?>>(StringComparer.Ordinal);
        foreach (var (name, variable, value) in ConfigEntries(output.Stdout, strictVariable: "path"))
        {
            if (!values.TryGetValue(name, out var variables))
            {
                variables = new Dictionary<string, string?>(StringComparer.Ordinal);
                values[name] = variables;
                order.Add(name);
            }

            variables.TryAdd(variable, value);
        }

        var entries = new List<Entry>();
        foreach (var name in order)
        {
            var variables = values[name];
            if (variables.GetValueOrDefault("path") is not { } path || !IsSafePath(path)
                || entries.Any(entry => string.Equals(entry.Path, path, StringComparison.Ordinal)))
            {
                continue;
            }

            entries.Add(new Entry(name, path, variables.GetValueOrDefault("url"), variables.GetValueOrDefault("branch")));
        }

        return entries;
    }

    /// <summary>The names with a <c>submodule.&lt;name&gt;.url</c> in the parent's config.</summary>
    private static async Task<HashSet<string>> InitializedNamesAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        var output = await runner.RunAsync(
            ["config", "-z", "--get-regexp", @"^submodule\..*\.url$"], cwd, env, allowedExitCodes: [0, 1], ct: ct)
            .ConfigureAwait(false);
        return ConfigEntries(output.Stdout).Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// <c>submodule.&lt;name&gt;.&lt;variable&gt;</c> entries of <c>git config -z --get-regexp</c>
    /// (<c>key\nvalue\0</c>); the name may hold dots, the variable has none; a key without a value is skipped. Decoded
    /// as the Mac does (invalid UTF-8 replaced), except the value of <paramref name="strictVariable"/>, which is decoded
    /// strictly: such an entry whose value is not valid UTF-8 is skipped (a path must name what git names).
    /// </summary>
    private static List<(string Name, string Variable, string Value)> ConfigEntries(
        byte[] output, string? strictVariable = null)
    {
        var entries = new List<(string Name, string Variable, string Value)>();
        foreach (var memory in GitInvocation.SplitOnNul(output))
        {
            var record = memory.Span;
            var newline = record.IndexOf((byte)'\n');
            if (newline < 0)
            {
                continue;
            }

            var key = Encoding.UTF8.GetString(record[..newline]);
            const string prefix = "submodule.";
            var dot = key.LastIndexOf('.');
            if (!key.StartsWith(prefix, StringComparison.Ordinal) || dot < prefix.Length)
            {
                continue;
            }

            var name = key[prefix.Length..dot];
            var variable = key[(dot + 1)..];
            if (name.Length == 0)
            {
                continue;
            }

            var raw = record[(newline + 1)..];
            var value = string.Equals(variable, strictVariable, StringComparison.Ordinal)
                ? GitInvocation.DecodeUTF8(raw)
                : Encoding.UTF8.GetString(raw);
            if (value is not null)
            {
                entries.Add((name, variable, value));
            }
        }

        return entries;
    }

    /// <summary>
    /// A <c>.gitmodules</c> path git may be given and Histq may look at: <see cref="RepoPath.IsSafe"/> (not empty nor
    /// absolute, no empty, <c>.</c>, <c>..</c> or <c>.git</c> component; on Windows also no <c>\</c>-separated escape,
    /// drive, UNC or device path, colon or reserved name), so a file call under it never leaves the worktree.
    /// </summary>
    private static bool IsSafePath(string path) => RepoPath.IsSafe(path);

    /// <summary>
    /// The gitlinks (mode 160000) among <paramref name="paths"/> that <paramref name="command"/> (<c>ls-files -s -z</c>
    /// or <c>ls-tree -z &lt;rev&gt;</c>) lists, in its order, the first entry of a path only; a conflicted gitlink in the
    /// index (stages 1 to 3) is left out. <c>--literal-pathspecs</c>: a path is never a pattern or magic. Only a
    /// 160000 record's path is decoded, strictly: one that is not valid UTF-8 matches no <c>.gitmodules</c> path and is
    /// skipped.
    /// </summary>
    private static async Task<List<(string Path, string Sha)>> GitlinksAsync(
        IReadOnlyList<string> command, IReadOnlyList<string> paths, GitRunner runner, string cwd,
        IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        var output = await runner.RunAsync(["--literal-pathspecs", .. command, "--", .. paths], cwd, env, ct: ct)
            .ConfigureAwait(false);
        var asked = new HashSet<string>(paths, StringComparer.Ordinal);
        var links = new List<(string Path, string Sha)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var memory in GitInvocation.SplitOnNul(output.Stdout))
        {
            // `<mode> <sha> <stage>\t<path>` (ls-files) or `<mode> commit <sha>\t<path>` (ls-tree).
            var record = memory.Span;
            var tab = record.IndexOf((byte)'\t');
            if (tab < 0 || !record.StartsWith("160000 "u8))
            {
                continue;
            }

            var fields = Encoding.ASCII.GetString(record[..tab]).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 3 || (fields[1] != "commit" && fields[2] != "0")
                || fields.FirstOrDefault(field => LogParser.IsHash(field)) is not { } sha
                || GitInvocation.DecodeUTF8(record[(tab + 1)..]) is not { } path
                || !asked.Contains(path) || !seen.Add(path))
            {
                continue;
            }

            links.Add((path, sha));
        }

        return links;
    }

    /// <summary>One submodule and its nested ones.</summary>
    private static async Task<List<Submodule>> ReadAsync(
        Entry entry, string recorded, bool initialized, GitRunner runner, string cwd,
        IReadOnlyDictionary<string, string> @base, CancellationToken ct)
    {
        var folder = System.IO.Path.Combine(cwd, entry.Path.Replace('/', System.IO.Path.DirectorySeparatorChar));
        SubmoduleState state = initialized ? new SubmoduleState.NotCheckedOut() : new SubmoduleState.NotInitialized();
        var changeCount = 0;
        IReadOnlyList<Submodule> nested = [];
        if (IsCheckout(folder, cwd))
        {
            try
            {
                var env = await GitInvocation.ReadEnvironmentAsync(null, OwnRepository(@base, folder), runner, folder, ct: ct)
                    .ConfigureAwait(false);
                var head = runner.RunAsync(
                    ["rev-parse", "--verify", "-q", "HEAD"], folder, env, allowedExitCodes: [0, 1], ct: ct);
                var branch = runner.RunAsync(
                    ["symbolic-ref", "-q", "--short", "HEAD"], folder, env, allowedExitCodes: [0, 1], ct: ct);
                var status = StatusReader.ReadAsync(runner, folder, env, ct);
                await AllAsync(head, branch, status).ConfigureAwait(false);
                var sha = (await head.ConfigureAwait(false)).Text.Trim();
                var name = (await branch.ConfigureAwait(false)).Text.Trim();
                var entries = (await status.ConfigureAwait(false)).Entries;
                if (LogParser.IsHash(sha))
                {
                    state = new SubmoduleState.CheckedOut(sha, name.Length == 0 ? null : name);
                    changeCount = entries.Count;
                }
            }
            catch (GitError error) when (error.Kind != GitErrorKind.Timeout)
            {
            }

            if (state is SubmoduleState.CheckedOut)
            {
                try
                {
                    nested = await ListAsync(runner, folder, @base, ct).ConfigureAwait(false);
                }
                catch (GitError error) when (error.Kind != GitErrorKind.Timeout)
                {
                }
            }
        }

        var submodules = new List<Submodule>
        {
            new(entry.Name, entry.Path, entry.Url, entry.Branch, recorded, state, changeCount),
        };
        submodules.AddRange(nested.Select(inner => inner with { Path = entry.Path + "/" + inner.Path }));
        return submodules;
    }

    /// <summary>
    /// Waits for every one of <paramref name="tasks"/> (none is left running or unobserved), then throws: a timeout of
    /// any of them first (a timeout is never read as a submodule git cannot read), else the first failure in their order.
    /// </summary>
    private static async Task AllAsync(params Task[] tasks)
    {
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (Exception)
        {
            var errors = tasks.Where(task => task.IsFaulted).SelectMany(task => task.Exception!.InnerExceptions).ToList();
            if (errors.OfType<GitError>().FirstOrDefault(error => error.Kind == GitErrorKind.Timeout) is { } timeout)
            {
                throw timeout;
            }

            throw;
        }
    }

    /// <summary>The <c>%m\x1f%H\x1f%at\x1f%D\x1f%an\x1f%s</c> records of a <c>log -z</c>.</summary>
    private static List<SubmoduleChange.Commit> ParseCommits(string text)
    {
        var commits = new List<SubmoduleChange.Commit>();
        foreach (var record in ReadParsing.SplitText(text, '\0'))
        {
            if (ParseCommit(record) is { } commit)
            {
                commits.Add(commit);
            }
        }

        return commits;
    }

    /// <summary>One <c>%m\x1f%H\x1f%at\x1f%D\x1f%an\x1f%s</c> record; the subject comes last, so it may hold
    /// anything.</summary>
    private static SubmoduleChange.Commit? ParseCommit(string record)
    {
        var fields = ReadParsing.SplitText(record, '\u001F', maxSplits: 5, omitEmpty: false);
        if (fields.Count != 6 || !LogParser.IsHash(fields[1]) || ReadParsing.Seconds(fields[2]) is not { } time)
        {
            return null;
        }

        var refs = fields[3].Length == 0 ? [] : fields[3].Split(", ");
        return new SubmoduleChange.Commit(
            fields[1], fields[5], fields[4], ReadParsing.UnixDate(time), refs, IsNew: fields[0] != "<");
    }
}
