// The app's error for each one of an op on a repository, whose kinds and fields histq_core.h has at OPERATIONS and
// UNDO. The Swift side is GitOperations.swift (CoreFailure.operationError).
using System.Text;
using System.Text.Json;

namespace Histq.Core;

internal static class OperationErrors
{
    /// <summary>The error of an op on a repository, or else the <see cref="GitError"/>.</summary>
    public static Exception From(CoreException error) => Of(error) ?? GitError.From(error);

    /// <summary>Null for a kind that is a <see cref="GitError"/>.</summary>
    public static Exception? Of(CoreException error)
    {
        Fields fields;
        try
        {
            fields = CoreMessage.Decode<Message>(Encoding.UTF8.GetBytes(error.Json)).Fields ?? new Fields();
        }
        catch (JsonException)
        {
            return null;
        }

        var (path, value, reason) = (fields.Path ?? "", fields.Value ?? "", fields.Reason ?? "");
        return error.Kind switch
        {
            "invalid_name" => InvalidName(fields.What, value),
            "no_paths" => Refused(GitOperationErrorKind.NoPaths),
            "unsupported" => Refused(GitOperationErrorKind.Unsupported, value),
            "stash_not_found" => Refused(GitOperationErrorKind.StashNotFound, fields.Hash),
            "no_operation" => Refused(GitOperationErrorKind.NoOperationInProgress),
            "not_a_worktree" => Refused(GitOperationErrorKind.NotAWorktree, path),
            "main_worktree" => Refused(GitOperationErrorKind.MainWorktree, path),
            "current_worktree" => Refused(GitOperationErrorKind.CurrentWorktree, path),
            "worktree_inside" => Refused(GitOperationErrorKind.WorktreeInside, path),
            "remote_group_loop" => Refused(GitOperationErrorKind.RemoteGroupLoop, fields.Name),
            "repo_sets_network_config" => new GitInvocation.BackgroundFetchError(fields.Keys ?? []),
            "credential_helper_not_utf8" => new GitInvocation.ReadSafetyError(
                GitInvocation.ReadSafetyErrorKind.CredentialHelperNotUTF8),
            "rebase_would_conflict" => GitOperationError.RebaseWouldConflict(
                fields.Paths ?? [], fields.LocalChanges == true),
            "pull_would_conflict" => GitOperationError.PullWouldConflict(fields.Branch ?? "", fields.Paths ?? []),
            "pull_needs_checkout" => GitOperationError.PullNeedsCheckout(fields.Branch ?? "", reason),
            "head_moved" => Refused(GitOperationErrorKind.HeadMoved, fields.Expected),
            // Without its path: its text names none.
            "git_dir_on_share" => Refused(GitOperationErrorKind.GitDirOnShare),
            "unreadable_path" => Refused(GitOperationErrorKind.UnreadablePath, path),
            "path_inside_link" => Refused(GitOperationErrorKind.PathInsideLink, path),
            // The one of EDITABLE FILES has no path.
            "unsafe_path" => fields.Path is null ? null : UndoError.UnsafePath(path),
            "undo_failed" => UndoFailed(reason, fields.Path),
            "disk" => new IOException($"{path} could not be written or deleted: {Text(fields.Error)}."),
            "folder_exists" => new IOException($"{path} already exists, so nothing was cloned into it."),
            "clone_left" => new CloneLeftError(path, WhyLeft(reason, fields), Ended(fields.Error)),
            "ask_pass_missing" => new AskPassMissingError(GitInvocation.AskPassPath),
            "token_withheld" => TokenWithheld(fields),
            "remotes_failed" => new RemoteFetchFailure(
                [.. (fields.Failures ?? []).Select(failure =>
                    new RemoteFetchFailure.Failure(failure.Remote ?? "", Nested(failure.Error)))],
                fields.Tags?.ToDictionary(
                    remote => remote.Key, remote => (IReadOnlyDictionary<string, string>)remote.Value,
                    StringComparer.Ordinal)),
            "submodules_failed" => new SubmoduleUpdateFailure(
                [.. (fields.Failures ?? []).Select(failure =>
                    new SubmoduleUpdateFailure.Failure(failure.Path ?? "", failure.Message ?? ""))],
                fields.Skipped ?? []),
            "invalid_submodule" => InvalidSubmodule(fields.What, value),
            "pull_request_changed" => new PullRequestDiffError(PullRequestDiffErrorKind.Changed),
            "no_common_history" => new PullRequestDiffError(PullRequestDiffErrorKind.NoCommonHistory),
            "invalid_todo" => InvalidTodo(reason, value),
            "init_refused" => InitRefused(reason, path),
            "demo_refused" => DemoRefused(reason, path),
            _ => PatchFile.InputErrorOf(error),
        };
    }

    private static GitOperationError Refused(GitOperationErrorKind kind, string? value = null) =>
        new(kind, value ?? "");

    private static GitOperationError? InvalidName(string? what, string value) => what switch
    {
        "branch" => Refused(GitOperationErrorKind.InvalidBranchName, value),
        "tag" => Refused(GitOperationErrorKind.InvalidTagName, value),
        "remote" => Refused(GitOperationErrorKind.InvalidRemoteName, value),
        "refspec" => Refused(GitOperationErrorKind.InvalidRefspec, value),
        "remote_url" => Refused(GitOperationErrorKind.InvalidRemoteURL, value),
        "worktree_path" => Refused(GitOperationErrorKind.InvalidWorktreePath, value),
        "object_id" => Refused(GitOperationErrorKind.InvalidObjectID, value),
        "mainline" => Refused(GitOperationErrorKind.InvalidMainline, value),
        _ => null,
    };

    private static UndoError? UndoFailed(string reason, string? path) => reason switch
    {
        "nothing_to_undo" => new(UndoErrorKind.NothingToUndo),
        "nothing_to_redo" => new(UndoErrorKind.NothingToRedo),
        "repository_changed" => new(UndoErrorKind.RepositoryChanged),
        "operation_in_progress" => new(UndoErrorKind.OperationInProgress),
        "objects_missing" => new(UndoErrorKind.ObjectsMissing),
        "unsafe_path" => new(UndoErrorKind.UnsafePath, path),
        "unreadable_journal" => new(UndoErrorKind.UnreadableJournal),
        "symlink_not_allowed" => new(UndoErrorKind.SymlinkNotAllowed, path),
        "conflict_gone" => new(UndoErrorKind.ConflictGone),
        _ => null,
    };

    private static Exception TokenWithheld(Fields fields)
    {
        var error = Nested(fields.Error);
        NetworkTokenWithheld.WithheldReason? reason = fields.Reason switch
        {
            "repo_network_config" => new NetworkTokenWithheld.WithheldReason.RepoNetworkConfig(fields.Keys ?? []),
            "submodule_recursion" => new NetworkTokenWithheld.WithheldReason.SubmoduleRecursion(fields.Keys ?? []),
            "remote_group" => new NetworkTokenWithheld.WithheldReason.RemoteGroup(fields.Name ?? ""),
            "no_account" => new NetworkTokenWithheld.WithheldReason.NoAccount(fields.Host ?? ""),
            _ => null,
        };
        return reason is not null && error is GitError git ? new NetworkTokenWithheld(reason, git) : error;
    }

    private static SubmoduleOperationError? InvalidSubmodule(string? what, string value) => what switch
    {
        "url" => new(SubmoduleOperationErrorKind.InvalidURL, value),
        "path" => new(SubmoduleOperationErrorKind.InvalidPath, value),
        "name" => new(SubmoduleOperationErrorKind.InvalidName, value),
        "not_a_submodule" => new(SubmoduleOperationErrorKind.NotASubmodule, value),
        "not_own_repository" => new(SubmoduleOperationErrorKind.NotItsOwnRepository, value),
        _ => null,
    };

    private static string WhyLeft(string reason, Fields fields) => reason switch
    {
        "not_a_folder" => "it is a link or not a folder",
        "holds_link" => "it holds a link: " + fields.Link,
        "replaced" => "another folder may have taken its place",
        "not_a_clone" => "it does not look like the clone's",
        "disk" => fields.Text ?? "",
        _ => "git left it there",
    };

    /// <summary>What ended a clone, also a cancel.</summary>
    private static Exception Ended(JsonElement? error) =>
        KindOf(error) == "cancelled" ? new OperationCanceledException() : Nested(error);

    private static RebaseTodoError? InvalidTodo(string reason, string value) => reason switch
    {
        "invalid_object_id" => new(RebaseTodoErrorKind.InvalidObjectID, value),
        "not_a_commit" => new(RebaseTodoErrorKind.NotACommit, value),
        "not_ancestor_of_head" => new(RebaseTodoErrorKind.NotAncestorOfHead, value),
        "merge_commit" => new(RebaseTodoErrorKind.MergeCommit, value),
        "non_contiguous_selection" => new(RebaseTodoErrorKind.NonContiguousSelection),
        "selection_too_small" => new(RebaseTodoErrorKind.SelectionTooSmall),
        "nothing_to_fold_into" => new(RebaseTodoErrorKind.NothingToFoldInto, value),
        "empty_message" => new(RebaseTodoErrorKind.EmptyMessage, value),
        "commits_changed" => new(RebaseTodoErrorKind.CommitsChanged),
        "unsafe_path" => new(RebaseTodoErrorKind.UnsafePath, value),
        "nothing_to_replay" => new(RebaseTodoErrorKind.NothingToReplay, value),
        _ => null,
    };

    /// <summary>The Welcome page shows what comes after the path and <c> cannot become a repository: </c>.</summary>
    private static IOException? InitRefused(string reason, string path)
    {
        var why = reason switch
        {
            "network_or_device_path" => "network and device paths are not supported",
            "not_a_full_path" => "it is not a full path",
            "root" => "it is the root of a drive",
            "home" => "it is your user folder",
            "protected_folder" => "it is a protected system folder",
            "no_parent" => "its parent folder must exist",
            _ => null,
        };
        return why is null ? null : new IOException($"{path} cannot become a repository: {why}.");
    }

    private static DemoRepository.RemoveError? DemoRefused(string reason, string path) => reason switch
    {
        "not_a_demo" => new(DemoRepository.RemoveErrorKind.NotADemo, path),
        "wrong_parent" => new(DemoRepository.RemoveErrorKind.WrongParent, path),
        "protected_folder" => new(DemoRepository.RemoveErrorKind.ProtectedFolder, path),
        "link_on_path" => new(DemoRepository.RemoveErrorKind.LinkOnPath, path),
        _ => null,
    };

    /// <summary>The whole error that a field of another one holds.</summary>
    internal static Exception Nested(JsonElement? error) =>
        From(new CoreException(KindOf(error), error?.GetRawText() ?? ""));

    private static string KindOf(JsonElement? error) =>
        error is { ValueKind: JsonValueKind.Object } whole && whole.TryGetProperty("kind", out var name)
            ? Text(name) : "unreadable";

    private static string Text(JsonElement? text) => text is { ValueKind: JsonValueKind.String } value
        ? value.GetString()! : "";

    private sealed record Message(Fields? Fields);

    /// <summary>Those of all kinds: each has only a few of them.</summary>
    private sealed record Fields(
        string? What = null, string? Value = null, string? Hash = null, string? Path = null, string? Name = null,
        string? Host = null, string? Branch = null, string? Expected = null, string? Reason = null,
        string? Link = null, string? Text = null,
        IReadOnlyList<string>? Paths = null, IReadOnlyList<string>? Keys = null, bool? LocalChanges = null,
        JsonElement? Error = null, IReadOnlyList<Failure>? Failures = null,
        Dictionary<string, Dictionary<string, string>>? Tags = null, IReadOnlyList<SkippedSubmodule>? Skipped = null);

    private sealed record Failure(string? Remote, string? Path, string? Message, JsonElement? Error);
}
