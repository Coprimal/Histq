// The rows of an interactive rebase. A RebaseTodo lists the commits of the current branch from a commit X up to HEAD,
// each with an action (pick, reword, edit, squash, fixup, drop) in any order the user drags them to. The Rust core reads
// them (OPERATIONS in histq_core.h; core/histq-core/src/ops/rebase_todo.rs) and runs them
// (GitOperations.InteractiveRebaseAsync). Merges are refused anywhere in the range: `rebase -i` would flatten them.
namespace Histq.Core;

/// <summary>The cases of <see cref="RebaseTodoError"/>.</summary>
public enum RebaseTodoErrorKind
{
    /// <summary>Not 4 to 64 hex digits.</summary>
    InvalidObjectID,

    /// <summary>The id names no commit here.</summary>
    NotACommit,

    /// <summary>The commit is not on the current branch's first-parent line (or HEAD has no commit).</summary>
    NotAncestorOfHead,

    /// <summary>A merge commit is selected or lies between the commit and HEAD.</summary>
    MergeCommit,

    /// <summary>The selected commits have other commits between them.</summary>
    NonContiguousSelection,

    /// <summary>A squash needs at least two commits.</summary>
    SelectionTooSmall,

    /// <summary>A squash or fixup with no kept commit before it.</summary>
    NothingToFoldInto,

    /// <summary>A new message with no text.</summary>
    EmptyMessage,

    /// <summary>The rows are not exactly the commits between the base and HEAD: one is missing (git would drop it
    /// silently), or HEAD has moved since the todo was built.</summary>
    CommitsChanged,

    /// <summary>A path with a line break or NUL, which cannot go into a todo line or a shell word.</summary>
    UnsafePath,

    /// <summary>The current branch has no commit the named branch lacks.</summary>
    NothingToReplay,
}

/// <summary>Why a <see cref="RebaseTodo"/> cannot be built or run. <see cref="Value"/> is the id, path or name (raw);
/// equal when the kinds and values are equal. Ported from RebaseTodo.swift at d4011a0 (RebaseTodoError 15-37).</summary>
public sealed class RebaseTodoError(RebaseTodoErrorKind kind, string value = "")
    : Exception(MessageFor(kind, value)), IEquatable<RebaseTodoError>
{
    public RebaseTodoErrorKind Kind { get; } = kind;

    /// <summary>The refused id, path or branch name, raw (sanitize it for display).</summary>
    public string Value { get; } = value;

    public bool Equals(RebaseTodoError? other) =>
        other is not null && Kind == other.Kind && string.Equals(Value, other.Value, StringComparison.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as RebaseTodoError);

    public override int GetHashCode() => HashCode.Combine(Kind, StringComparer.Ordinal.GetHashCode(Value));

    private static string MessageFor(RebaseTodoErrorKind kind, string value) => kind switch
    {
        RebaseTodoErrorKind.InvalidObjectID => $"{value} is not a commit id.",
        RebaseTodoErrorKind.NotACommit => $"{value} is not a commit in this repository.",
        RebaseTodoErrorKind.NotAncestorOfHead => $"{GitOperations.ShortRevision(value)} is not on the current branch.",
        RebaseTodoErrorKind.MergeCommit =>
            $"{GitOperations.ShortRevision(value)} is a merge commit; an interactive rebase would flatten it.",
        RebaseTodoErrorKind.NonContiguousSelection => "Only commits that follow each other can be squashed.",
        RebaseTodoErrorKind.SelectionTooSmall => "Select at least two commits to squash.",
        RebaseTodoErrorKind.NothingToFoldInto =>
            $"{GitOperations.ShortRevision(value)} has no earlier commit to be squashed into.",
        RebaseTodoErrorKind.EmptyMessage => $"The new message of {GitOperations.ShortRevision(value)} is empty.",
        RebaseTodoErrorKind.CommitsChanged => "The list of commits changed; start the interactive rebase again.",
        RebaseTodoErrorKind.UnsafePath => $"\"{value}\" cannot be used for the rebase files.",
        _ => $"The current branch has no commits that {value} lacks.",
    };
}

/// <summary>
/// The todo of an interactive rebase of the current branch: built by <see cref="FromCommitAsync"/>,
/// <see cref="OntoAsync"/> or <see cref="SquashAsync"/>, edited through <see cref="Items"/>, run by
/// <see cref="GitOperations.InteractiveRebaseAsync"/>. Ported from RebaseTodo.swift at d4011a0 (39-276).
/// </summary>
public sealed class RebaseTodo
{
    /// <summary>What a row does with its commit.</summary>
    public enum Action
    {
        Pick,
        Reword,
        Edit,
        Squash,
        Fixup,
        Drop,
    }

    /// <summary>One row of the todo.</summary>
    /// <param name="Commit">The full object id.</param>
    /// <param name="Subject">The first line of <paramref name="Message"/>.</param>
    /// <param name="Message">The full original message.</param>
    /// <param name="NewMessage">The message of the commit this row ends up in: for pick, reword and edit the row's own
    /// commit, for squash and fixup the commit they fold into (the last one given in a group wins). Null keeps git's
    /// message.</param>
    public sealed record Item(string Commit, string Subject, string Message, Action Action = Action.Pick, string? NewMessage = null)
    {
        public string Id => Commit;
    }

    /// <summary>What the commits are rebased onto.</summary>
    public abstract record Base
    {
        private Base()
        {
        }

        /// <summary>Rebase onto this commit (full object id): the first commit's parent, or the tip of the branch rebased
        /// onto.</summary>
        public sealed record Parent(string Commit) : Base;

        /// <summary>The first commit has no parent: <c>git rebase -i --root</c>.</summary>
        public sealed record Root : Base;
    }

    private RebaseTodo(Base upstream, IReadOnlyList<Item> items, string title)
    {
        Upstream = upstream;
        Items = items;
        Title = title;
    }

    public Base Upstream { get; }

    /// <summary>Oldest first, as git lists them; reorder and change actions freely, but keep every commit.</summary>
    public IReadOnlyList<Item> Items { get; set; }

    /// <summary>What Undo calls the rebase.</summary>
    public string Title { get; }

    // Building.

    /// <summary>"Interactive rebase from here" on <paramref name="commit"/>: the current branch rebased onto its parent,
    /// so the todo lists <paramref name="commit"/> and every commit after it up to HEAD, all <c>pick</c>. It must be an
    /// ancestor of HEAD with no merge from it to HEAD. A read: <paramref name="env"/> may be the read environment.</summary>
    public static Task<RebaseTodo> FromCommitAsync(
        string commit, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default) =>
        ReadAsync(new { from = commit }, runner, cwd, env, ct);

    /// <summary>"Interactive rebase onto &lt;name&gt;": the current branch rebased onto <paramref name="upstream"/> (the
    /// tip of branch <paramref name="name"/>), so the todo lists the commits of HEAD that it lacks, all <c>pick</c>.
    /// Like git's own todo it leaves out the commits whose change the upstream already has (<c>--cherry-pick</c>):
    /// picked again, they would stop the rebase as empty.</summary>
    public static Task<RebaseTodo> OntoAsync(
        string upstream, string name, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct = default) =>
        ReadAsync(new { onto = new { commit = upstream, name } }, runner, cwd, env, ct);

    /// <summary>"Squash N commits": the selected commits (any order, at least two) must follow each other on the current
    /// branch's first-parent line with no merge among them or after them. The oldest is picked with every message,
    /// oldest first, separated by a blank line (editable in the first item's <see cref="Item.NewMessage"/>), the others
    /// squashed into it, and every later commit picked.</summary>
    public static Task<RebaseTodo> SquashAsync(
        IReadOnlyList<string> commits, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct = default) =>
        ReadAsync(new { squash = commits }, runner, cwd, env, ct);

    private static Task<RebaseTodo> ReadAsync(
        object commits, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct) =>
        new GitOperations(runner, cwd, env).RunOpAsync(
            "rebase.todo", new() { ["commits"] = commits }, reply => reply.Decode<Reply>().Todo, ct: ct);

    private sealed record Reply(string? Base, string Title, IReadOnlyList<Row> Rows)
    {
        public RebaseTodo Todo => new(
            Base is null ? new Base.Root() : new Base.Parent(Base), [.. Rows.Select(row => row.Item)], Title);
    }

    private sealed record Row(string Commit, string Subject, string Message, string Action, string? NewMessage)
    {
        public Item Item => new(Commit, Subject, Message, Enum.Parse<Action>(Action, ignoreCase: true), NewMessage);
    }
}
