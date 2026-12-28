// Reads a repository's submodules: their `.gitmodules` entries, the commit the index records for each (its gitlink) and
// the state of each checkout, read in the submodule's own folder with its own read environment; and the commits between
// two pointers of one submodule. Names and paths come from `.gitmodules`, which the repo controls: they only ever reach
// git after `--`, as literal pathspecs. The Rust core (core/histq-core/src/read/submodules.rs) runs the gits and has
// the rules; this makes the values.
//
// Windows forms: a submodule folder is read only when every folder from the parent down to it and its `.git` are real
// ones, read without following any link (Git for Windows walks a junction as a plain folder; a true symlink is refused
// too). The Mac follows a link that stays inside the parent.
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
    /// read in its folder with the read environment built there, so its own filters stay off; a submodule git cannot
    /// read (a broken <c>.git</c> file) is listed as not checked out (a timeout still throws), and one with its own
    /// <c>.git</c> as checked out even when not initialized. A submodule whose folder is below a link or is one is
    /// never read (<see cref="IsCheckout"/>). Throws <see cref="GitError"/> and
    /// <see cref="GitInvocation.ReadSafetyError"/>.
    /// </summary>
    public static async Task<IReadOnlyList<Submodule>> ListAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> @base, CancellationToken ct = default)
    {
        var reply = await GitInvocation.RunAsync<ListReply>("submodules.list", Request(), runner, cwd, @base, ct)
            .ConfigureAwait(false);
        return [.. reply.Submodules.Select(submodule => new Submodule(
            submodule.Name, submodule.Path, submodule.Url, submodule.Branch, submodule.Recorded,
            submodule.State switch
            {
                "not_initialized" => new SubmoduleState.NotInitialized(),
                "not_checked_out" => new SubmoduleState.NotCheckedOut(),
                _ => new SubmoduleState.CheckedOut(submodule.Head!, submodule.HeadBranch),
            },
            submodule.Changes))];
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
        // It looks into no checkout, so it has no `links`.
        var request = new Dictionary<string, object?> { ["platform"] = Platform, ["revision"] = revision };
        var reply = await GitInvocation.RunAsync<RecordedReply>("submodules.recorded", request, runner, cwd, @base, ct)
            .ConfigureAwait(false);
        return reply.Recorded;
    }

    /// <summary>
    /// The commits between <paramref name="from"/> and <paramref name="to"/> in the submodule checked out at
    /// <paramref name="folder"/>, read with the read environment built there. <paramref name="from"/> null: a newly
    /// added submodule, every commit of <paramref name="to"/> is new. Nothing is read (not available) when a revision
    /// is not a full hash, or <paramref name="folder"/> is not a real folder with its own <c>.git</c>. Throws
    /// <see cref="GitError"/> and <see cref="GitInvocation.ReadSafetyError"/>.
    /// </summary>
    public static async Task<SubmoduleChange> ChangeAsync(
        GitRunner runner, string folder, IReadOnlyDictionary<string, string> @base, string? from, string to,
        CancellationToken ct = default)
    {
        var request = Request();
        request["from"] = from;
        request["to"] = to;
        request["limit"] = CommitLimit;
        var change = (await GitInvocation.RunAsync<ChangeReply>("submodules.change", request, runner, folder, @base, ct)
            .ConfigureAwait(false)).Change;
        return new SubmoduleChange(
            from, to, Available: change is not null, change?.Ahead ?? 0, change?.Behind ?? 0,
            change is null ? [] : Commits(change.Commits));
    }

    /// <summary>
    /// The commits <paramref name="shas"/> in the submodule checked out at <paramref name="folder"/> (its subject, author
    /// and date; no refs), read with the read environment built there, in <paramref name="shas"/>' order; a sha the
    /// checkout does not have is left out (and nothing is read when it is not checked out or a sha is not a full hash).
    /// Throws <see cref="GitError"/> and <see cref="GitInvocation.ReadSafetyError"/>.
    /// </summary>
    public static async Task<IReadOnlyList<SubmoduleChange.Commit>> CommitsAsync(
        GitRunner runner, string folder, IReadOnlyDictionary<string, string> @base, IReadOnlyList<string> shas,
        CancellationToken ct = default)
    {
        var request = Request();
        request["hashes"] = shas;
        var reply = await GitInvocation.RunAsync<CommitsReply>("submodules.commits", request, runner, folder, @base, ct)
            .ConfigureAwait(false);
        return Commits(reply.Commits);
    }

    /// <summary>
    /// Whether <paramref name="folder"/> is a submodule checkout git may read: it lies inside <paramref name="parent"/>
    /// at a path that names no <c>.git</c>, share or device, every folder from <paramref name="parent"/> down to it and
    /// <paramref name="folder"/> itself is a real folder, read without following any link (a symlink, a junction, a mount
    /// point: Git for Windows walks a junction as a plain folder, and a true symlink is refused too), and it has its own
    /// <c>.git</c> (file or folder, not a link; without one, git would read the parent). The Mac resolves symlinks and
    /// accepts a link that stays inside the parent; here any link is refused.
    /// </summary>
    public static bool IsCheckout(string folder, string parent)
    {
        try
        {
            folder = System.IO.Path.GetFullPath(folder);
            parent = System.IO.Path.GetFullPath(parent);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException)
        {
            return false;
        }

        var request = CoreMessage.Request(
            "submodules.is_checkout", new { folder, parent, links = Links, path_rules = Platform["path_rules"] });
        return NativeCore.Call(request, reply => reply.Decode<CheckoutReply>()).IsCheckout;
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

    /// <summary>No link between the worktree and a checkout is followed.</summary>
    private const string Links = "refuse";

    private static Dictionary<string, object?> Platform =>
        GitInvocation.Platform(GitInvocation.IgnoresEnvironmentCase);

    private static Dictionary<string, object?> Request() => new() { ["platform"] = Platform, ["links"] = Links };

    private static List<SubmoduleChange.Commit> Commits(CommitReply[] commits) =>
        [.. commits.Select(commit => new SubmoduleChange.Commit(
            commit.Hash, commit.Subject, commit.Author, ReadParsing.UnixDate(commit.Time), commit.Refs, commit.IsNew))];

    // The replies: SUBMODULES in histq_core.h.

    private sealed record ListReply(SubmoduleReply[] Submodules);

    private sealed record SubmoduleReply(
        string Name, string Path, string? Url, string? Branch, string Recorded, string State, string? Head,
        string? HeadBranch, int Changes);

    private sealed record RecordedReply(Dictionary<string, string> Recorded);

    private sealed record ChangeReply(RangeReply? Change);

    private sealed record RangeReply(int Ahead, int Behind, CommitReply[] Commits);

    private sealed record CommitsReply(CommitReply[] Commits);

    private sealed record CommitReply(
        string Hash, string Subject, string Author, long Time, string[] Refs, bool IsNew);

    private sealed record CheckoutReply(bool IsCheckout);
}
