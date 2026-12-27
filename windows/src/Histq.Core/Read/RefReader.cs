// Reads the refs the graph labels: local branches with their upstream and ahead/behind counts, remote branches, tags
// (annotated ones peeled to their commit) and HEAD. The Rust core (core/histq-core/src/read/refs.rs) runs git and parses
// its output; this makes the records of the result.
using PackedRange = Histq.Core.LogReader.PackedRange;

namespace Histq.Core;

/// <param name="Name">The short name, e.g. <c>main</c> or <c>fix/login</c>.</param>
/// <param name="RefName">The full ref, e.g. <c>refs/heads/main</c>.</param>
/// <param name="Upstream">The short upstream name, e.g. <c>origin/main</c>; null without an upstream.</param>
/// <param name="UpstreamGone">The upstream is configured but its ref no longer exists (deleted on the remote, then
/// pruned).</param>
/// <param name="IsHead">HEAD of the worktree the read ran in points at this branch.</param>
/// <param name="TipDate">The tip commit's committer date; null when git gave none.</param>
public sealed record LocalBranch(
    string Name,
    string RefName,
    string Commit,
    string? Upstream,
    int Ahead,
    int Behind,
    bool UpstreamGone,
    bool IsHead,
    DateTimeOffset? TipDate = null);

/// <param name="Name">The short name, e.g. <c>origin/main</c>.</param>
/// <param name="RefName">The full ref, e.g. <c>refs/remotes/origin/main</c>.</param>
/// <param name="Remote">The first path component of <paramref name="Name"/> (a remote whose own name contains
/// <c>/</c> is cut at the first one).</param>
/// <param name="TipDate">The tip commit's committer date; null when git gave none.</param>
public sealed record RemoteBranch(
    string Name, string RefName, string Remote, string Commit, DateTimeOffset? TipDate = null);

/// <summary>A tag.</summary>
/// <param name="Target">The object the ref points at: the tag object for an annotated tag, else the tagged object
/// itself.</param>
/// <param name="Commit">The commit the tag finally points at (peeled); null for a tag of a tree or blob.</param>
public sealed record TagRef(string Name, string RefName, string Target, bool IsAnnotated, string? Commit);

/// <summary>Where HEAD is: <see cref="Branch"/>, <see cref="Detached"/> or <see cref="Unborn"/>.</summary>
public abstract record Head
{
    private Head()
    {
    }

    /// <summary>The commit HEAD is at; null on an unborn branch.</summary>
    public abstract string? Commit { get; }

    /// <summary>On a branch (short name) at <paramref name="commit"/>.</summary>
    public sealed record Branch : Head
    {
        public Branch(string name, string commit)
        {
            Name = name;
            Commit = commit;
        }

        public string Name { get; }

        public override string? Commit { get; }
    }

    public sealed record Detached : Head
    {
        public Detached(string commit)
        {
            Commit = commit;
        }

        public override string? Commit { get; }
    }

    /// <summary>On a branch that has no commit yet (a new repository or an orphan branch).</summary>
    public sealed record Unborn : Head
    {
        public Unborn(string name)
        {
            Name = name;
        }

        public string Name { get; }

        public override string? Commit => null;
    }
}

/// <param name="LocalBranches">Sorted by ref name, like every list here.</param>
/// <param name="RemoteBranches">Symbolic remote refs (<c>origin/HEAD</c>) are left out.</param>
public sealed record Refs(
    Head Head,
    IReadOnlyList<LocalBranch> LocalBranches,
    IReadOnlyList<RemoteBranch> RemoteBranches,
    IReadOnlyList<TagRef> Tags)
{
    public bool Equals(Refs? other) =>
        other is not null
        && Head == other.Head
        && LocalBranches.SequenceEqual(other.LocalBranches)
        && RemoteBranches.SequenceEqual(other.RemoteBranches)
        && Tags.SequenceEqual(other.Tags);

    public override int GetHashCode() =>
        HashCode.Combine(Head, LocalBranches.Count, RemoteBranches.Count, Tags.Count);
}

public static class RefReader
{
    /// <summary>
    /// The arguments of the core's read, but for those of HEAD. Fields separated by <c>\x1f</c> (<c>%1f</c>); ref names
    /// cannot contain control characters or newlines.
    /// <c>%(*objectname)</c>/<c>%(*objecttype)</c> are the peeled object of an annotated tag (empty otherwise).
    /// <c>%(committerdate:unix)</c> comes last and is empty for an annotated tag.
    /// </summary>
    public static IReadOnlyList<string> Arguments { get; } =
    [
        "for-each-ref",
        "--format=%(refname)%1f%(objectname)%1f%(objecttype)%1f%(*objectname)%1f%(*objecttype)%1f"
        + "%(upstream:short)%1f%(upstream:track,nobracket)%1f%(symref)%1f%(committerdate:unix)",
        "refs/heads", "refs/remotes", "refs/tags",
    ];

    /// <summary>
    /// Reads the refs and HEAD of the repository (worktree) at <paramref name="cwd"/>. <paramref name="env"/> must be
    /// the read environment built by <see cref="GitInvocation.ReadEnvironmentAsync"/> for this <paramref name="cwd"/>.
    /// Three gits run at once; when several fail, the error is always that of the same one. Throws
    /// <see cref="GitError"/>.
    /// </summary>
    public static Task<Refs> ReadAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default) =>
        CoreReads.RunAsync("refs.read", git => new { git }, Unpack, runner, cwd, env, ct);

    private static Refs Unpack(CoreView reply)
    {
        const int headerSize = 32;
        const int localSize = 64;
        const int remoteSize = 48;
        const int tagSize = 36;
        var header = reply.Read<PackedRefs>(0);
        var locals = new LocalBranch[header.LocalCount];
        var remotes = new RemoteBranch[header.RemoteCount];
        var tags = new TagRef[header.TagCount];
        var at = headerSize;
        for (var i = 0; i < locals.Length; i++, at += localSize)
        {
            var branch = reply.Read<PackedLocal>(at);
            locals[i] = new LocalBranch(
                reply.Text(branch.Name), reply.Text(branch.RefName), reply.Text(branch.Commit),
                reply.TextOrNull(branch.Upstream), CoreReads.Int32(branch.Ahead) ?? 0,
                CoreReads.Int32(branch.Behind) ?? 0,
                UpstreamGone: (branch.Flags & 2) != 0, IsHead: (branch.Flags & 4) != 0,
                TipDate(branch.TipTime, branch.Flags));
        }

        for (var i = 0; i < remotes.Length; i++, at += remoteSize)
        {
            var branch = reply.Read<PackedRemote>(at);
            remotes[i] = new RemoteBranch(
                reply.Text(branch.Name), reply.Text(branch.RefName), reply.Text(branch.Remote),
                reply.Text(branch.Commit), TipDate(branch.TipTime, branch.Flags));
        }

        for (var i = 0; i < tags.Length; i++, at += tagSize)
        {
            var tag = reply.Read<PackedTag>(at);
            tags[i] = new TagRef(
                reply.Text(tag.Name), reply.Text(tag.RefName), reply.Text(tag.Target), IsAnnotated: tag.IsAnnotated != 0,
                reply.TextOrNull(tag.Commit));
        }

        Head head = header.Head switch
        {
            0 => new Head.Branch(reply.Text(header.HeadName), reply.Text(header.HeadCommit)),
            1 => new Head.Detached(reply.Text(header.HeadCommit)),
            _ => new Head.Unborn(reply.Text(header.HeadName)),
        };
        return new Refs(head, locals, remotes, tags);
    }

    private static DateTimeOffset? TipDate(long time, uint flags) =>
        (flags & 1) != 0 ? ReadParsing.UnixDate(time) : null;

    /// <summary>The start of <c>REFS</c> of histq_core.h.</summary>
    private readonly record struct PackedRefs(
        int LocalCount, int RemoteCount, int TagCount, uint Head, PackedRange HeadName, PackedRange HeadCommit);

    private readonly record struct PackedLocal(
        long Ahead, long Behind, long TipTime, PackedRange RefName, PackedRange Name, PackedRange Commit,
        PackedRange Upstream, uint Flags, uint Zero);

    private readonly record struct PackedRemote(
        long TipTime, PackedRange RefName, PackedRange Name, PackedRange Remote, PackedRange Commit, uint Flags,
        uint Zero);

    private readonly record struct PackedTag(
        PackedRange RefName, PackedRange Name, PackedRange Target, PackedRange Commit, uint IsAnnotated);
}
