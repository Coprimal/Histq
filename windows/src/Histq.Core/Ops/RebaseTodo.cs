// Interactive rebase without an editor. A RebaseTodo lists the commits of the current branch from a commit X up to HEAD,
// each with an action (pick, reword, edit, squash, fixup, drop) in any order the user drags them to. Running it
// (GitOperations.InteractiveRebaseAsync) writes git's todo file into a folder the caller owns and starts `git rebase -i`
// with `GIT_SEQUENCE_EDITOR="cp '<todo>'"` (git's own todo is replaced by ours) and `-c core.editor=true` (squash
// messages are accepted as they are). A new message (reword, or the message of a squash group) is applied by an
// `exec '<git>' commit --amend --only -F '<message file>'` line after the commit's group, so no message ever passes
// through argv, the todo text or an editor.
//
// Safety: every commit is a full object id resolved by git (`rev-parse --verify <id>^{commit}`) and the rebase upstream
// is X's parent's object id after `--end-of-options`, never the text `X^`; a root X uses `--root`. Paths in the todo and
// the sequence editor are in their `C:/` form on Windows (GitInvocation.ShellPath), single-quoted for `sh` (`'` becomes
// `'\''`) and refused when they hold CR, LF or NUL, which would end a todo line. Merges are refused anywhere in the
// range: `rebase -i` would flatten them. Like every merge-machinery write the rebase runs with
// `merge.directoryRenames=false` (see GitOperations.History.cs).
//
// Ported from RebaseTodo.swift at d4011a0 (RebaseTodoError 15-37, RebaseTodo 39-276; interactiveRebase 278-317 is in
// GitOperations.Rebase.cs). Deviations: the arguments add `-c merge.directoryRenames=false`; the todo is written in the
// write lane, after the refusals (GitOperations.InteractiveRebaseAsync).
using System.Globalization;
using System.Text;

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

    /// <summary>The rows are not exactly the commits the todo was built from (one would be dropped silently), or one is
    /// no longer among the commits between the base and HEAD (HEAD was reset or rewritten since the todo was
    /// built).</summary>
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

    private RebaseTodo(Base upstream, IReadOnlyList<Item> items, string title, IReadOnlyList<string> range)
    {
        Upstream = upstream;
        Items = items;
        Title = title;
        Range = range;
    }

    public Base Upstream { get; }

    /// <summary>Oldest first, as git lists them; reorder and change actions freely, but keep every commit.</summary>
    public IReadOnlyList<Item> Items { get; set; }

    /// <summary>What Undo calls the rebase.</summary>
    public string Title { get; }

    /// <summary>The commits the todo was built from, so a run never drops one by omission.</summary>
    internal IReadOnlyList<string> Range { get; }

    /// <summary>The rebase command (run with <c>GIT_SEQUENCE_EDITOR</c> set): the upstream is an object id after
    /// <c>--end-of-options</c>, or <c>--root</c>. <c>--autostash</c>: local changes are stashed first and put back at
    /// the end.</summary>
    public IReadOnlyList<string> Arguments => Upstream switch
    {
        Base.Parent parent =>
            ["-c", "merge.directoryRenames=false", "-c", "core.editor=true", "rebase", "-i", "--autostash",
             "--end-of-options", parent.Commit],
        _ => ["-c", "merge.directoryRenames=false", "-c", "core.editor=true", "rebase", "-i", "--autostash", "--root"],
    };

    // Building.

    /// <summary>"Interactive rebase from here" on <paramref name="commit"/>: the current branch rebased onto its parent,
    /// so the todo lists <paramref name="commit"/> and every commit after it up to HEAD, all <c>pick</c>. It must be an
    /// ancestor of HEAD with no merge from it to HEAD. A read: <paramref name="env"/> may be the read environment.</summary>
    public static async Task<RebaseTodo> FromCommitAsync(
        string commit, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        var git = new Reader(runner, cwd, env, ct);
        var oid = await git.ResolveAsync(commit).ConfigureAwait(false);
        if ((await git.RunAsync(["rev-parse", "-q", "--verify", "HEAD"], [0, 1]).ConfigureAwait(false)).ExitCode != 0
            || (await git.RunAsync(["merge-base", "--is-ancestor", oid, "HEAD"], [0, 1]).ConfigureAwait(false)).ExitCode != 0)
        {
            throw new RebaseTodoError(RebaseTodoErrorKind.NotAncestorOfHead, oid);
        }

        var parents = (await git.RunAsync(["rev-list", "--parents", "-n", "1", oid]).ConfigureAwait(false)).Text
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Skip(1).ToList();
        if (parents.Count > 1)
        {
            throw new RebaseTodoError(RebaseTodoErrorKind.MergeCommit, oid);
        }

        var parent = parents.FirstOrDefault();
        var items = await git.PicksAsync([parent is null ? "HEAD" : $"{parent}..HEAD"]).ConfigureAwait(false);
        if (items.FirstOrDefault()?.Commit != oid)
        {
            throw new RebaseTodoError(RebaseTodoErrorKind.NotAncestorOfHead, oid);
        }

        return new RebaseTodo(
            parent is null ? new Base.Root() : new Base.Parent(parent), items, "Interactive rebase",
            items.Select(item => item.Commit).ToList());
    }

    /// <summary>"Interactive rebase onto &lt;name&gt;": the current branch rebased onto <paramref name="upstream"/> (the
    /// tip of branch <paramref name="name"/>), so the todo lists the commits of HEAD that it lacks, all <c>pick</c>.
    /// Like git's own todo it leaves out the commits whose change the upstream already has (<c>--cherry-pick</c>):
    /// picked again, they would stop the rebase as empty.</summary>
    public static async Task<RebaseTodo> OntoAsync(
        string upstream, string name, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct = default)
    {
        var git = new Reader(runner, cwd, env, ct);
        var oid = await git.ResolveAsync(upstream).ConfigureAwait(false);
        var items = await git.PicksAsync(["--cherry-pick", "--right-only", $"{oid}...HEAD"]).ConfigureAwait(false);
        if (items.Count == 0)
        {
            throw new RebaseTodoError(RebaseTodoErrorKind.NothingToReplay, name);
        }

        return new RebaseTodo(
            new Base.Parent(oid), items, $"Interactive rebase onto {name}", items.Select(item => item.Commit).ToList());
    }

    /// <summary>"Squash N commits": the selected commits (any order, at least two) must follow each other on the current
    /// branch's first-parent line with no merge among them or after them. The oldest is picked with the default message
    /// (<see cref="DefaultSquashMessage"/>, editable in the first item's <see cref="Item.NewMessage"/>), the others
    /// squashed into it, and every later commit picked.</summary>
    public static async Task<RebaseTodo> SquashAsync(
        IReadOnlyList<string> commits, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct = default)
    {
        var git = new Reader(runner, cwd, env, ct);
        var selected = new List<string>();
        foreach (var commit in commits)
        {
            var oid = await git.ResolveAsync(commit).ConfigureAwait(false);
            if (!selected.Contains(oid, StringComparer.Ordinal))
            {
                selected.Add(oid);
            }
        }

        if (selected.Count < 2)
        {
            throw new RebaseTodoError(RebaseTodoErrorKind.SelectionTooSmall);
        }

        var line = (await git.RunAsync(["rev-list", "--first-parent", "HEAD"]).ConfigureAwait(false)).Text
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        var positions = new List<int>();
        foreach (var oid in selected)
        {
            var position = line.IndexOf(oid);
            positions.Add(position >= 0 ? position : throw new RebaseTodoError(RebaseTodoErrorKind.NotAncestorOfHead, oid));
        }

        var (newest, oldest) = (positions.Min(), positions.Max());
        if (oldest - newest + 1 != selected.Count)
        {
            throw new RebaseTodoError(RebaseTodoErrorKind.NonContiguousSelection);
        }

        var todo = await FromCommitAsync(line[oldest], runner, cwd, env, ct).ConfigureAwait(false);
        var items = todo.Items.ToList();
        items[0] = items[0] with { NewMessage = DefaultSquashMessage(items.Take(selected.Count).Select(item => item.Message)) };
        for (var index = 1; index < selected.Count; index++)
        {
            items[index] = items[index] with { Action = Action.Squash };
        }

        return new RebaseTodo(
            todo.Upstream, items, string.Create(CultureInfo.InvariantCulture, $"Squash {selected.Count} commits"),
            todo.Range);
    }

    /// <summary>Every message in order, oldest first, separated by a blank line: the oldest subject becomes the subject
    /// and the rest is kept in the description (as <c>reset --soft</c> and one commit would).</summary>
    public static string DefaultSquashMessage(IEnumerable<string> messages) =>
        string.Join("\n\n", messages.Select(message => message.Trim()).Where(message => message.Length > 0));

    // Writing.

    /// <summary><paramref name="text"/> as one single-quoted <c>sh</c> word (<c>'</c> becomes <c>'\''</c>). Throws
    /// <see cref="RebaseTodoErrorKind.UnsafePath"/> for CR, LF or NUL (a todo line would end there).</summary>
    public static string ShellQuoted(string text)
    {
        if (text.AsSpan().IndexOfAny('\n', '\r', '\0') >= 0)
        {
            throw new RebaseTodoError(RebaseTodoErrorKind.UnsafePath, text);
        }

        return "'" + text.Replace("'", @"'\''", StringComparison.Ordinal) + "'";
    }

    /// <summary>Writes the message files and the todo into <paramref name="folder"/> (UTF-8 without a BOM, LF line
    /// ends) and returns the todo file's path. <paramref name="git"/> is the executable the <c>exec</c> lines run (the
    /// runner's, not whichever <c>git</c> comes first on PATH); it and every file are given to sh in their <c>C:/</c>
    /// form on Windows. Every refusal comes before the first file is written.</summary>
    internal string Write(string folder, string git)
    {
        if (!Items.Select(item => item.Commit).Order(StringComparer.Ordinal)
                .SequenceEqual(Range.Order(StringComparer.Ordinal), StringComparer.Ordinal)
            || !Items.All(item => GitOperations.IsObjectID(item.Commit)))
        {
            throw new RebaseTodoError(RebaseTodoErrorKind.CommitsChanged);
        }

        var quotedGit = ShellQuoted(GitInvocation.ShellPath(git));
        var todo = Path.Combine(folder, "git-rebase-todo");
        // The message files are in the same folder: a todo path sh can take means theirs are too.
        ShellQuoted(GitInvocation.ShellPath(todo));
        var lines = new List<string>();
        var messages = new List<(string File, string Text)>();
        (string Text, string Commit)? message = null;
        var hasKeptCommit = false;
        var files = 0;

        // The exec line goes after the whole group (a commit and the squashes and fixups that follow it), so it amends
        // the commit the group ends as.
        void Flush()
        {
            if (message is not { } pending)
            {
                return;
            }

            message = null;
            if (string.IsNullOrWhiteSpace(pending.Text))
            {
                throw new RebaseTodoError(RebaseTodoErrorKind.EmptyMessage, pending.Commit);
            }

            files += 1;
            var file = Path.Combine(folder, string.Create(CultureInfo.InvariantCulture, $"message-{files}.txt"));
            messages.Add((file, pending.Text));
            lines.Add($"exec {quotedGit} commit --amend --only -F {ShellQuoted(GitInvocation.ShellPath(file))}");
        }

        foreach (var item in Items)
        {
            switch (item.Action)
            {
                case Action.Drop:
                    lines.Add($"drop {item.Commit}");
                    break;
                case Action.Squash or Action.Fixup:
                    if (!hasKeptCommit)
                    {
                        throw new RebaseTodoError(RebaseTodoErrorKind.NothingToFoldInto, item.Commit);
                    }

                    lines.Add($"{(item.Action == Action.Squash ? "squash" : "fixup")} {item.Commit}");
                    if (item.NewMessage is { } text)
                    {
                        message = (text, item.Commit);
                    }

                    break;
                default:
                    Flush();
                    hasKeptCommit = true;
                    lines.Add($"{(item.Action == Action.Edit ? "edit" : "pick")} {item.Commit}");
                    message = item.NewMessage is { } own ? (own, item.Commit) : null;
                    break;
            }
        }

        Flush();
        foreach (var (file, text) in messages)
        {
            File.WriteAllBytes(file, Encoding.UTF8.GetBytes(text));
        }

        File.WriteAllBytes(todo, Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n"));
        return todo;
    }

    /// <summary>Runs the read commands of the builders.</summary>
    private sealed class Reader(GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        public Task<GitResult> RunAsync(IReadOnlyList<string> args, IReadOnlyCollection<int>? allowed = null) =>
            runner.RunAsync(args, cwd, env, allowedExitCodes: allowed ?? [0], ct: ct);

        /// <summary>The commits <paramref name="revisions"/> select, oldest first, each a <c>pick</c>; throws on a merge,
        /// which <c>rebase -i</c> would flatten.</summary>
        public async Task<List<Item>> PicksAsync(IReadOnlyList<string> revisions)
        {
            var log = await RunAsync(
                ["log", "-z", "--reverse", "--topo-order", "--no-show-signature", "--format=%H%x1f%P%x1f%B",
                 .. revisions.Take(revisions.Count - 1), "--end-of-options", revisions[^1]]).ConfigureAwait(false);
            var items = new List<Item>();
            foreach (var record in log.Text.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var fields = record.Split('\u001f', 3);
                if (fields.Length != 3)
                {
                    continue;
                }

                var hash = fields[0].Trim();
                if (fields[1].Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 1)
                {
                    throw new RebaseTodoError(RebaseTodoErrorKind.MergeCommit, hash);
                }

                var message = fields[2];
                var subject = message.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                items.Add(new Item(hash, subject, message));
            }

            return items;
        }

        /// <summary>The full object id of the commit <paramref name="id"/> names.</summary>
        public async Task<string> ResolveAsync(string id)
        {
            if (!GitOperations.IsObjectID(id))
            {
                throw new RebaseTodoError(RebaseTodoErrorKind.InvalidObjectID, id);
            }

            var result = await RunAsync(["rev-parse", "-q", "--verify", "--end-of-options", id + "^{commit}"], [0, 1])
                .ConfigureAwait(false);
            var oid = result.Text.Trim();
            return result.ExitCode == 0 && GitOperations.IsObjectID(oid)
                ? oid
                : throw new RebaseTodoError(RebaseTodoErrorKind.NotACommit, id);
        }
    }
}
