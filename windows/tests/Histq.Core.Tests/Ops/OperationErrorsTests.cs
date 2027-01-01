// Every error of an op on a repository becomes one of the app's own: the kinds of histq_core.h and of the ops that are
// still to come, with the texts of their fields. The counterpart of the errors in HistqCore's CoreBridgeTests.swift.
namespace Histq.Core.Tests;

public sealed class OperationErrorsTests
{
    private const string Auth =
        """{"kind":"git_failed","fields":{"class":"auth","exit_code":128,"signal":null,"stderr_tail":"no"}}""";

    private static readonly GitError GitAuth = GitError.Auth(128, "no");

    private static readonly (string Kind, string Fields, Exception Expected)[] Errors =
    [
        ("timeout", "{}", GitError.Timeout()),
        ("git_failed", """{"class":"auth","exit_code":128,"signal":null,"stderr_tail":"no"}""", GitAuth),
        ("launch_failed", """{"message":"gone"}""", NotRun("gone")),
        ("refused_place", """{"file":"config","place":"//s/r"}""", GitError.RefusedPlace("config", "//s/r")),
        ("autostash_kept", """{"hash":"abcd1234"}""", GitError.AutostashKept("abcd1234")),
        ("autostash_kept", """{"hash":null}""", GitError.AutostashKept("")),
        ("invalid_name", """{"what":"branch","value":"-x"}""", Refused(GitOperationErrorKind.InvalidBranchName, "-x")),
        ("invalid_name", """{"what":"tag","value":"-x"}""", Refused(GitOperationErrorKind.InvalidTagName, "-x")),
        ("invalid_name", """{"what":"remote","value":"-x"}""", Refused(GitOperationErrorKind.InvalidRemoteName, "-x")),
        ("invalid_name", """{"what":"refspec","value":"+a:b"}""",
            Refused(GitOperationErrorKind.InvalidRefspec, "+a:b")),
        ("invalid_name", """{"what":"remote_url","value":"-x"}""",
            Refused(GitOperationErrorKind.InvalidRemoteURL, "-x")),
        ("invalid_name", """{"what":"worktree_path","value":"a"}""",
            Refused(GitOperationErrorKind.InvalidWorktreePath, "a")),
        ("invalid_name", """{"what":"object_id","value":"xy"}""", Refused(GitOperationErrorKind.InvalidObjectID, "xy")),
        ("invalid_name", """{"what":"mainline","value":"3"}""", Refused(GitOperationErrorKind.InvalidMainline, "3")),
        ("no_paths", "{}", Refused(GitOperationErrorKind.NoPaths)),
        ("unsupported", """{"value":"that"}""", Refused(GitOperationErrorKind.Unsupported, "that")),
        ("stash_not_found", """{"hash":"abcd"}""", Refused(GitOperationErrorKind.StashNotFound, "abcd")),
        ("no_operation", "{}", Refused(GitOperationErrorKind.NoOperationInProgress)),
        ("not_a_worktree", """{"path":"/w"}""", Refused(GitOperationErrorKind.NotAWorktree, "/w")),
        ("main_worktree", """{"path":"/w"}""", Refused(GitOperationErrorKind.MainWorktree, "/w")),
        ("current_worktree", """{"path":"/w"}""", Refused(GitOperationErrorKind.CurrentWorktree, "/w")),
        ("worktree_inside", """{"path":"/w/a"}""", Refused(GitOperationErrorKind.WorktreeInside, "/w/a")),
        ("remote_group_loop", """{"name":"all"}""",
            Refused(GitOperationErrorKind.RemoteGroupLoop, "all")),
        ("repo_sets_network_config", """{"keys":["http.proxy"]}""",
            new GitInvocation.BackgroundFetchError(["http.proxy"])),
        ("credential_helper_not_utf8", "{}",
            new GitInvocation.ReadSafetyError(GitInvocation.ReadSafetyErrorKind.CredentialHelperNotUTF8)),
        ("rebase_would_conflict", """{"paths":["a"],"local_changes":true}""",
            GitOperationError.RebaseWouldConflict(["a"], localChanges: true)),
        ("pull_would_conflict", """{"branch":"b","paths":["a"]}""", GitOperationError.PullWouldConflict("b", ["a"])),
        ("pull_needs_checkout", """{"branch":"b","reason":"why"}""", GitOperationError.PullNeedsCheckout("b", "why")),
        ("head_moved", """{"expected":"abcd"}""", Refused(GitOperationErrorKind.HeadMoved, "abcd")),
        ("git_dir_on_share", """{"path":"//s/g"}""", Refused(GitOperationErrorKind.GitDirOnShare)),
        ("unreadable_path", """{"path":"a"}""", Refused(GitOperationErrorKind.UnreadablePath, "a")),
        ("path_inside_link", """{"path":"d/a"}""", Refused(GitOperationErrorKind.PathInsideLink, "d/a")),
        ("disk", """{"path":"/f","error":"full"}""", new IOException("/f could not be written or deleted: full.")),
        ("folder_exists", """{"path":"/f"}""",
            new IOException("/f already exists, so nothing was cloned into it.")),
        ("ask_pass_missing", "{}", new AskPassMissingError("")),
        ("unsafe_path", """{"path":"../a"}""", UndoError.UnsafePath("../a")),
        ("undo_failed", """{"reason":"nothing_to_undo","path":null}""", new UndoError(UndoErrorKind.NothingToUndo)),
        ("undo_failed", """{"reason":"nothing_to_redo","path":null}""", new UndoError(UndoErrorKind.NothingToRedo)),
        ("undo_failed", """{"reason":"repository_changed","path":null}""",
            new UndoError(UndoErrorKind.RepositoryChanged)),
        ("undo_failed", """{"reason":"operation_in_progress","path":null}""",
            new UndoError(UndoErrorKind.OperationInProgress)),
        ("undo_failed", """{"reason":"objects_missing","path":null}""", new UndoError(UndoErrorKind.ObjectsMissing)),
        ("undo_failed", """{"reason":"unsafe_path","path":"../a"}""", UndoError.UnsafePath("../a")),
        ("undo_failed", """{"reason":"unreadable_journal","path":null}""",
            new UndoError(UndoErrorKind.UnreadableJournal)),
        ("undo_failed", """{"reason":"symlink_not_allowed","path":"l"}""",
            new UndoError(UndoErrorKind.SymlinkNotAllowed, "l")),
        ("undo_failed", """{"reason":"conflict_gone","path":null}""", new UndoError(UndoErrorKind.ConflictGone)),
        ("token_withheld", $$"""{"reason":"repo_network_config","keys":["k"],"error":{{Auth}}}""",
            new NetworkTokenWithheld(new NetworkTokenWithheld.WithheldReason.RepoNetworkConfig(["k"]), GitAuth)),
        ("token_withheld", $$"""{"reason":"submodule_recursion","keys":["k"],"error":{{Auth}}}""",
            new NetworkTokenWithheld(new NetworkTokenWithheld.WithheldReason.SubmoduleRecursion(["k"]), GitAuth)),
        ("token_withheld", $$"""{"reason":"remote_group","name":"all","error":{{Auth}}}""",
            new NetworkTokenWithheld(new NetworkTokenWithheld.WithheldReason.RemoteGroup("all"), GitAuth)),
        ("token_withheld", $$"""{"reason":"no_account","host":"h","error":{{Auth}}}""",
            new NetworkTokenWithheld(new NetworkTokenWithheld.WithheldReason.NoAccount("h"), GitAuth)),
        ("submodules_failed",
            """{"failures":[{"path":"s","message":"m"}],"skipped":[{"path":"t","mode":"none"}]}""",
            new SubmoduleUpdateFailure([new("s", "m")], [new SkippedSubmodule("t", "none")])),
        ("invalid_submodule", """{"what":"url","value":"v"}""",
            new SubmoduleOperationError(SubmoduleOperationErrorKind.InvalidURL, "v")),
        ("invalid_submodule", """{"what":"path","value":"v"}""",
            new SubmoduleOperationError(SubmoduleOperationErrorKind.InvalidPath, "v")),
        ("invalid_submodule", """{"what":"name","value":"v"}""",
            new SubmoduleOperationError(SubmoduleOperationErrorKind.InvalidName, "v")),
        ("invalid_submodule", """{"what":"not_a_submodule","value":"v"}""",
            new SubmoduleOperationError(SubmoduleOperationErrorKind.NotASubmodule, "v")),
        ("invalid_submodule", """{"what":"not_own_repository","value":"v"}""",
            new SubmoduleOperationError(SubmoduleOperationErrorKind.NotItsOwnRepository, "v")),
        ("pull_request_changed", "{}", new PullRequestDiffError(PullRequestDiffErrorKind.Changed)),
        ("no_common_history", "{}", new PullRequestDiffError(PullRequestDiffErrorKind.NoCommonHistory)),
        ("invalid_todo", """{"reason":"invalid_object_id","value":"v"}""", Todo(RebaseTodoErrorKind.InvalidObjectID)),
        ("invalid_todo", """{"reason":"not_a_commit","value":"v"}""", Todo(RebaseTodoErrorKind.NotACommit)),
        ("invalid_todo", """{"reason":"not_ancestor_of_head","value":"v"}""",
            Todo(RebaseTodoErrorKind.NotAncestorOfHead)),
        ("invalid_todo", """{"reason":"merge_commit","value":"v"}""", Todo(RebaseTodoErrorKind.MergeCommit)),
        ("invalid_todo", """{"reason":"non_contiguous_selection","value":null}""",
            new RebaseTodoError(RebaseTodoErrorKind.NonContiguousSelection)),
        ("invalid_todo", """{"reason":"selection_too_small"}""",
            new RebaseTodoError(RebaseTodoErrorKind.SelectionTooSmall)),
        ("invalid_todo", """{"reason":"nothing_to_fold_into","value":"v"}""",
            Todo(RebaseTodoErrorKind.NothingToFoldInto)),
        ("invalid_todo", """{"reason":"empty_message","value":"v"}""", Todo(RebaseTodoErrorKind.EmptyMessage)),
        ("invalid_todo", """{"reason":"commits_changed"}""", new RebaseTodoError(RebaseTodoErrorKind.CommitsChanged)),
        ("invalid_todo", """{"reason":"unsafe_path","value":"v"}""", Todo(RebaseTodoErrorKind.UnsafePath)),
        ("invalid_todo", """{"reason":"nothing_to_replay","value":"v"}""", Todo(RebaseTodoErrorKind.NothingToReplay)),
        ("init_refused", """{"reason":"network_or_device_path","path":"/d"}""",
            new IOException("/d cannot become a repository: network and device paths are not supported.")),
        ("init_refused", """{"reason":"not_a_full_path","path":"/d"}""",
            new IOException("/d cannot become a repository: it is not a full path.")),
        ("init_refused", """{"reason":"root","path":"/d"}""",
            new IOException("/d cannot become a repository: it is the root of a drive.")),
        ("init_refused", """{"reason":"home","path":"/d"}""",
            new IOException("/d cannot become a repository: it is your user folder.")),
        ("init_refused", """{"reason":"protected_folder","path":"/d"}""",
            new IOException("/d cannot become a repository: it is a protected system folder.")),
        ("init_refused", """{"reason":"no_parent","path":"/d"}""",
            new IOException("/d cannot become a repository: its parent folder must exist.")),
        ("demo_refused", """{"reason":"not_a_demo","path":"/d"}""", Demo(DemoRepository.RemoveErrorKind.NotADemo)),
        ("demo_refused", """{"reason":"wrong_parent","path":"/d"}""", Demo(DemoRepository.RemoveErrorKind.WrongParent)),
        ("demo_refused", """{"reason":"protected_folder","path":"/d"}""",
            Demo(DemoRepository.RemoveErrorKind.ProtectedFolder)),
        ("demo_refused", """{"reason":"link_on_path","path":"/d"}""", Demo(DemoRepository.RemoveErrorKind.LinkOnPath)),
        ("patch_too_large", """{"limit":20971520}""", new PatchFile.InputError(PatchFile.InputErrorKind.TooLarge)),
        ("not_text", "{}", new PatchFile.InputError(PatchFile.InputErrorKind.NotText)),
        ("no_diff", "{}", new PatchFile.InputError(PatchFile.InputErrorKind.NoDiff)),
        // Those that have no error of their own, one without its path among them.
        ("listing_malformed", "{}", GitError.Other(0, "git wrote something unexpected.")),
        ("unsafe_path", "{}", NotRun("unsafe_path")),
        ("new_kind", "{}", NotRun("new_kind")),
    ];

    [Fact]
    public void EveryErrorOfAnOpBecomesOneOfTheApps()
    {
        foreach (var (kind, fields, expected) in Errors)
        {
            var error = OperationErrors.From(new CoreException(kind, Json(kind, fields)));
            Assert.Equal(
                (kind, fields, expected.GetType(), expected.Message), (kind, fields, error.GetType(), error.Message));
            // The message of these says all.
            if (expected is not (IOException or AskPassMissingError or DemoRepository.RemoveError))
            {
                Assert.True(expected.Equals(error), $"{kind} {fields}");
            }
        }
    }

    // The error of each remote of a fetch is one of the app's too, also one inside another.
    [Fact]
    public void AnErrorInsideAnotherIsMappedToo()
    {
        var withheld = Json("token_withheld", $$"""{"reason":"no_account","host":"h","error":{{Auth}}}""");
        var fields = """{"failures":[{"remote":"a","error":{"kind":"timeout","fields":{}}},{"remote":"b","error":"""
            + withheld + """}],"tags":{"c":{"v1":"abcd"}}}""";
        var error = OperationErrors.From(new CoreException("remotes_failed", Json("remotes_failed", fields)));

        var failure = Assert.IsType<RemoteFetchFailure>(error);
        Assert.Equal(["a", "b"], failure.Failures.Select(each => each.Remote));
        Assert.Equal(GitError.Timeout(), failure.Failures[0].Error);
        Assert.Equal(
            new NetworkTokenWithheld(new NetworkTokenWithheld.WithheldReason.NoAccount("h"), GitAuth),
            failure.Failures[1].Error);
        Assert.Equal("abcd", Assert.Single(Assert.Single(failure.Tags).Value).Value);
    }

    // What a clone left is named with the reason, and the error that ended the clone is there too, also a cancel.
    [Theory]
    [InlineData("\"not_a_folder\"", "it is a link or not a folder")]
    [InlineData("\"holds_link\",\"link\":\"/f/l\"", "it holds a link: /f/l")]
    [InlineData("\"replaced\"", "another folder may have taken its place")]
    [InlineData("\"not_a_clone\"", "it does not look like the clone's")]
    [InlineData("\"disk\",\"text\":\"denied\"", "denied")]
    public void WhatACloneLeftIsNamed(string reason, string why)
    {
        foreach (var (error, expected) in new (string, Exception)[]
                 {
                     (Auth, GitAuth), ("""{"kind":"cancelled","fields":{}}""", new OperationCanceledException()),
                 })
        {
            var fields = $$"""{"path":"/f","reason":{{reason}},"error":{{error}}}""";
            var left = Assert.IsType<CloneLeftError>(
                OperationErrors.From(new CoreException("clone_left", Json("clone_left", fields))));
            Assert.Equal(
                $"The unfinished folder /f was not removed ({why}). Delete it before cloning there again.", left.Message);
            Assert.Equal((expected.GetType(), expected.Message), (left.Error.GetType(), left.Error.Message));
        }
    }

    private static string Json(string kind, string fields) => "{\"kind\":\"" + kind + "\",\"fields\":" + fields + "}";

    private static GitOperationError Refused(GitOperationErrorKind kind, string value = "") => new(kind, value);

    private static RebaseTodoError Todo(RebaseTodoErrorKind kind) => new(kind, "v");

    private static DemoRepository.RemoveError Demo(DemoRepository.RemoveErrorKind kind) => new(kind, "/d");

    private static GitError NotRun(string reason) => GitError.LaunchFailed($"The program could not be run: {reason}.");
}
