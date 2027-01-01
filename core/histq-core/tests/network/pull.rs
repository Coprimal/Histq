//! Pulls, and the other fetches that are for one branch. The remote is a folder.

use std::cell::Cell;

use histq_core::ops::history::{self, Step, sequencer};
use histq_core::ops::index::{Signing, commit};
use histq_core::ops::pull::{
    PullMode, PullRequest, Pulled, fetch_refspec, prune_branch, pull_branch, pull_request_diff,
    run_pull,
};
use histq_core::ops::repo_state::Operation;
use histq_core::process::CancelToken;
use histq_core::read::submodules::Links;
use histq_core::toolchain::GitVersion;

use super::*;
use crate::repository::{RULES, git_is_before};

/// Whether the git of the tests can do this without a checkout. `a_pull_into_a_branch_needs_a_checkout_with_an_old_git`
/// looks at what an older one says.
fn works_in_memory(mode: PullMode) -> bool {
    !git_is_before(if mode == PullMode::Rebase { 44 } else { 38 })
}

const MODES: [PullMode; 3] = [
    PullMode::FastForward,
    PullMode::FastForwardOnly,
    PullMode::Rebase,
];

/// `main` follows the one of `origin`, a folder beside the repository. Both have the file `file`.
struct Remote {
    fixture: Fixture,
    network: Network,
    origin: PathBuf,
}

impl Remote {
    fn new(name: &str) -> Self {
        let fixture = with_commit(name);
        let origin = add_remote(&fixture, "origin");
        fixture.run(&["branch", "-q", "--set-upstream-to=origin/main"]);
        let their = fixture.folder.join("their");
        let (from, to) = (origin.to_str().unwrap(), their.to_str().unwrap());
        fixture.run(&["clone", "-q", from, to]);
        let network = network(&fixture);
        Self {
            fixture,
            network,
            origin,
        }
    }

    /// With the rules of the Windows app: the listings before a write, and only what is asked for.
    fn strict(name: &str) -> Self {
        let mut remote = Self::new(name);
        remote.fixture.rules = Rules {
            links: Links::Refuse,
            directory_renames: false,
            autostash_config: false,
            ..RULES
        };
        remote
    }

    /// Git in the other clone of the remote.
    fn there(&self, args: &[&str]) -> String {
        let their = self.fixture.folder.join("their");
        let args = [&["-C", their.to_str().unwrap()], args].concat();
        self.fixture.run(&args)
    }

    /// Somebody else adds a commit to `branch` of the remote. Gives its id.
    fn publish(&self, branch: &str, path: &str, text: &str) -> String {
        let start = format!("origin/{branch}");
        self.there(&["fetch", "-q"]);
        let start = if hash(&self.fixture, &self.origin, branch).is_some() {
            &*start
        } else {
            "origin/main"
        };
        self.there(&["checkout", "-q", "-B", branch, start]);
        let file = self.fixture.folder.join("their").join(path);
        fs::create_dir_all(file.parent().unwrap()).unwrap();
        fs::write(file, text).unwrap();
        self.there(&["add", "-A"]);
        self.there(&["commit", "-q", "-m", &format!("Their {path}")]);
        self.there(&["push", "-q", "origin", branch]);
        self.there(&["rev-parse", "HEAD"])
    }

    /// How git names `origin` in a message.
    fn url(&self) -> String {
        let path = self.origin.to_str().unwrap();
        path.trim_end_matches(".git").into()
    }

    fn pull(&self, mode: PullMode, autostash: bool, is_plain: bool) -> Result<Pulled, OpsError> {
        let fixture = &self.fixture;
        fixture.with(|repo| run_pull(repo, &self.network, mode, autostash, is_plain))
    }

    fn pull_into(&self, branch: &str, mode: PullMode) -> Result<(), OpsError> {
        self.fixture
            .with(|repo| pull_branch(repo, &self.network, branch, "origin", "main", mode, None))
    }

    fn id(&self, name: &str) -> String {
        self.fixture.run(&["rev-parse", "--verify", name])
    }

    fn text(&self, path: &str) -> String {
        fs::read_to_string(self.fixture.repo.join(path)).unwrap()
    }

    fn log(&self, name: &str, format: &str) -> String {
        let format = format!("--format={format}");
        self.fixture.run(&["log", "-1", &format, name])
    }
}

fn failed_with<T: std::fmt::Debug>(result: Result<T, OpsError>, text: &str) {
    let Err(OpsError::Git(GitError::Failed { stderr_tail, .. })) = result else {
        panic!("{result:?}");
    };
    assert!(stderr_tail.contains(text), "{stderr_tail}");
}

// MARK: - Into the current branch

#[test]
fn a_pull_ends_as_its_mode_says_and_records_nothing() {
    // The choice of the user in the app is stronger than all of these.
    let configs: [&[(&str, &str)]; 2] = [
        &[("pull.rebase", "true"), ("pull.ff", "only")],
        &[
            ("pull.rebase", "merges"),
            ("branch.main.rebase", "true"),
            ("merge.log", "true"),
        ],
    ];
    for (strict, is_plain) in [(false, true), (false, false), (true, true)] {
        for mode in MODES {
            for config in configs {
                let what = format!("{strict} {is_plain} {mode:?} {config:?}");
                let remote = if strict {
                    Remote::strict("pull-modes")
                } else {
                    Remote::new("pull-modes")
                };
                let fixture = &remote.fixture;
                for (key, value) in config {
                    fixture.run(&["config", key, value]);
                }
                // What is kept of an operation that stopped is not that of the pull.
                fixture.run(&["checkout", "-q", "-b", "side"]);
                fixture.commit("file", "side\n", "Side");
                fixture.run(&["checkout", "-q", "main"]);
                fixture.commit("file", "2\n", "Edit");
                fixture.run(&["push", "-q", "origin", "main"]);
                let stopped = fixture.with(|repo| history::merge(repo, "side", None, None));
                assert!(stopped.is_err());
                let state = fixture.state();
                assert!(state.pending.is_some(), "{what}");
                fixture.run(&["merge", "--abort"]);

                let before = remote.id("main");
                assert_eq!(remote.pull(mode, false, is_plain), Ok(Pulled::Done));
                assert_eq!(remote.id("main"), before, "{what}: up to date");

                let theirs = remote.publish("main", "new", "1\n");
                assert_eq!(remote.pull(mode, false, is_plain), Ok(Pulled::Done));
                assert_eq!(remote.id("main"), theirs, "{what}: only behind");
                assert_eq!(remote.text("new"), "1\n");
                let log = remote.log("main", "%gs");
                assert!(!log.contains("ignored"), "{what}: {log}");

                let ours = fixture.commit("own", "1\n", "Own");
                let theirs = remote.publish("main", "newer", "1\n");
                let result = remote.pull(mode, false, is_plain);
                match mode {
                    PullMode::FastForward => {
                        assert_eq!(result, Ok(Pulled::Done), "{what}");
                        let parents = remote.log("main", "%P");
                        assert_eq!(parents, format!("{ours} {theirs}"), "{what}");
                        let path = remote.url();
                        let mut expected = format!("Merge branch 'main' of {path}");
                        if config.len() == 3 {
                            let title = format!("* 'main' of {path}:\n  Their newer");
                            expected = format!("{expected}\n\n{title}");
                        }
                        assert_eq!(remote.log("main", "%B"), expected, "{what}");
                    }
                    PullMode::FastForwardOnly => {
                        assert!(class(&result).is_some(), "{what}: {result:?}");
                        assert_eq!(remote.id("main"), ours, "{what}");
                    }
                    PullMode::Rebase => {
                        assert_eq!(result, Ok(Pulled::Done), "{what}");
                        assert_eq!(remote.log("main", "%P %s"), format!("{theirs} Own"));
                    }
                }
                assert_eq!(remote.id("origin/main"), theirs, "{what}");
                assert_eq!(fixture.state(), state, "{what}");
            }
        }
    }
}

/// Git takes what `git merge FETCH_HEAD` would say of the options of the branch too.
#[test]
fn a_merge_of_a_pull_keeps_the_options_of_the_branch() {
    let remote = Remote::strict("pull-options");
    let path = remote.url();
    let options = ["config", "branch.main.mergeOptions", "--log=1 --signoff"];
    remote.fixture.run(&options);
    remote.fixture.commit("own", "1\n", "Own");
    remote.publish("main", "new", "1\n");
    remote.publish("main", "newer", "1\n");
    let result = remote.pull(PullMode::FastForward, false, false);
    assert_eq!(result, Ok(Pulled::Done));
    let expected = format!(
        "Merge branch 'main' of {path}\n\n* 'main' of {path}: (2 commits)\n  Their newer\n  ...\n\n\
         Signed-off-by: Ada <ada@histq.invalid>"
    );
    assert_eq!(remote.log("main", "%B"), expected);

    remote
        .fixture
        .run(&["config", "branch.main.mergeOptions", "-Xsubtree"]);
    remote.publish("main", "newest", "1\n");
    let before = remote.id("main");
    let result = remote.pull(PullMode::FastForward, false, false);
    assert!(
        matches!(result, Err(OpsError::Unsupported(_))),
        "{result:?}"
    );
    assert_eq!(remote.id("main"), before);
    // A rebase does not read them.
    let result = remote.pull(PullMode::Rebase, false, false);
    assert_eq!(result, Ok(Pulled::Done));
}

#[test]
fn a_pull_goes_where_the_branch_points() {
    let is_done = |remote: &Remote, theirs: &str, what: &str| {
        for is_plain in [true, false] {
            let name = format!("own {what} {is_plain}");
            remote.fixture.commit(&name, "1\n", &name);
            let result = remote.pull(PullMode::Rebase, false, is_plain);
            assert_eq!(result, Ok(Pulled::Done), "{what}");
            let base = remote
                .fixture
                .run(&["merge-base", "refs/heads/main", theirs]);
            assert_eq!(base, theirs, "{what}");
        }
    };
    // Another name there, and a tag that has the name of the branch: `heads/main` is no name of a branch in the config.
    let remote = Remote::new("pull-other-name");
    let theirs = remote.publish("theirs", "new", "1\n");
    remote.fixture.run(&["tag", "main"]);
    let merge = ["config", "branch.main.merge", "refs/heads/theirs"];
    remote.fixture.run(&merge);
    is_done(&remote, &theirs, "another name");

    // A branch of this repository.
    let mut remote = Remote::new("pull-local");
    remote.fixture.run(&["checkout", "-q", "-b", "up"]);
    let up = remote.fixture.commit("new", "1\n", "Up");
    remote.fixture.run(&["checkout", "-q", "main"]);
    remote
        .fixture
        .run(&["branch", "-q", "--set-upstream-to=up"]);
    is_done(&remote, &up, "a local branch");

    // A URL.
    let theirs = remote.publish("main", "newer", "1\n");
    let path = remote.origin.to_str().unwrap().to_owned();
    remote.fixture.run(&["config", "branch.main.remote", &path]);
    remote
        .fixture
        .run(&["config", "branch.main.merge", "refs/heads/main"]);
    is_done(&remote, &theirs, "a URL");
    remote.fixture.rules.listed_remotes = true;
    let refused = refused_name(remote.pull(PullMode::Rebase, false, false));
    assert_eq!(refused, (NameKind::Remote, path));
}

#[test]
fn a_pull_without_an_upstream_fails_in_the_words_of_git() {
    let remote = Remote::new("pull-none");
    let theirs = remote.publish("main", "new", "1\n");
    let fixture = &remote.fixture;
    let known = remote.id("origin/main");
    for is_plain in [false, true] {
        fixture.run(&["checkout", "-q", "--detach"]);
        let result = remote.pull(PullMode::FastForward, false, is_plain);
        failed_with(result, "You are not currently on a branch.");
        fixture.run(&["checkout", "-q", "-B", "lonely"]);
        let result = remote.pull(PullMode::FastForward, false, is_plain);
        failed_with(
            result,
            "There is no tracking information for the current branch.",
        );
        fixture.run(&["checkout", "-q", "main"]);
        if !is_plain {
            assert_eq!(remote.id("origin/main"), known, "nothing was fetched");
        }
    }
    let result = remote.pull(PullMode::FastForward, false, false);
    assert_eq!(result, Ok(Pulled::Done));

    // The branch is gone there.
    fixture.run(&["config", "branch.main.merge", "refs/heads/gone"]);
    for is_plain in [true, false] {
        let result = remote.pull(PullMode::FastForward, false, is_plain);
        failed_with(result, "but no such ref was fetched.");
    }

    // A branch without a commit gets those of the remote.
    for (is_plain, name) in [(true, "new1"), (false, "new2")] {
        fixture.run(&["checkout", "-q", "--orphan", name]);
        fixture.run(&["rm", "-q", "-r", "-f", "."]);
        fixture.run(&["config", &format!("branch.{name}.remote"), "origin"]);
        fixture.run(&["config", &format!("branch.{name}.merge"), "refs/heads/main"]);
        let result = remote.pull(PullMode::FastForward, false, is_plain);
        assert_eq!(result, Ok(Pulled::Done));
        assert_eq!(remote.id(name), theirs);
        // Nothing is there to rebase, also not with patches.
        for backend in ["merge", "apply"] {
            fixture.run(&["config", "rebase.backend", backend]);
            fixture.run(&["checkout", "-q", "main"]);
            fixture.run(&["branch", "-q", "-D", name]);
            fixture.run(&["checkout", "-q", "--orphan", name]);
            fixture.run(&["rm", "-q", "-r", "-f", "."]);
            // As in a new repository. With an empty one git says that something is staged.
            fs::remove_file(fixture.repo.join(".git/index")).unwrap();
            fixture.run(&["config", &format!("branch.{name}.remote"), "origin"]);
            fixture.run(&["config", &format!("branch.{name}.merge"), "refs/heads/main"]);
            let result = remote.pull(PullMode::Rebase, false, is_plain);
            assert_eq!(result, Ok(Pulled::Done), "{is_plain} {backend}");
            assert_eq!(remote.id(name), theirs);
        }
    }
}

#[test]
fn a_pull_of_two_branches_merges_both() {
    for is_strict in [false, true] {
        let remote = if is_strict {
            Remote::strict("pull-two")
        } else {
            Remote::new("pull-two")
        };
        let fixture = &remote.fixture;
        let [one, two] = [
            remote.publish("one", "a", "1\n"),
            remote.publish("two", "b", "1\n"),
        ];
        let ours = fixture.commit("own", "1\n", "Own");
        fixture.run(&["config", "branch.main.merge", "refs/heads/one"]);
        fixture.run(&["config", "--add", "branch.main.merge", "refs/heads/two"]);
        let result = remote.pull(PullMode::Rebase, false, false);
        failed_with(result, "Cannot rebase onto multiple branches.");
        let result = remote.pull(PullMode::FastForward, false, false);
        assert_eq!(result, Ok(Pulled::Done));
        let parents = remote.log("main", "%P");
        assert_eq!(parents, format!("{ours} {one} {two}"));
        let path = remote.url();
        let expected = format!("Merge branches 'one' and 'two' of {path}");
        assert_eq!(remote.log("main", "%s"), expected);

        fixture.run(&["reset", "-q", "--hard", &ours]);
        fixture.run(&["config", "pull.octopus", "subtree"]);
        let result = remote.pull(PullMode::FastForward, false, false);
        if is_strict {
            assert!(matches!(result, Err(OpsError::Unsupported(_))));
        } else {
            assert!(class(&result).is_some(), "{result:?}");
        }
        assert_eq!(remote.id("main"), ours);
    }
}

/// The commits of somebody else: git also has a text for the editor about them, which `git merge --no-edit` leaves out.
#[test]
fn a_merge_of_a_pull_thanks_nobody() {
    if !works_in_memory(PullMode::FastForward) {
        return;
    }
    for comment in ["#", ";", "auto"] {
        let messages = [true, false].map(|is_plain| {
            let remote = Remote::new("pull-credits");
            remote.fixture.run(&["config", "merge.log", "true"]);
            remote.fixture.run(&["config", "core.commentChar", comment]);
            remote.fixture.commit("own", "1\n", "Own");
            for (branch, path) in [("one", "new"), ("two", "newer")] {
                remote.publish(branch, path, "1\n");
                let author = "--author=Other <other@histq.invalid>";
                remote.there(&["commit", "-q", "--amend", "--no-edit", author]);
                remote.there(&["push", "-q", "-f", "origin", branch]);
            }
            let set = ["config", "branch.main.merge", "refs/heads/one"];
            remote.fixture.run(&set);
            let add = ["config", "--add", "branch.main.merge", "refs/heads/two"];
            remote.fixture.run(&add);
            let result = remote.pull(PullMode::FastForward, false, is_plain);
            assert_eq!(result, Ok(Pulled::Done));
            let message = remote.log("main", "%B");
            assert!(message.contains("\n  Their newer"), "{message}");
            message.replace(&remote.url(), "<url>")
        });
        assert_eq!(messages[0], messages[1], "{comment}");
    }

    let remote = Remote::new("pull-credits-branch");
    remote.fixture.run(&["config", "merge.log", "true"]);
    remote.fixture.run(&["checkout", "-q", "-b", "topic"]);
    remote.fixture.commit("own", "1\n", "Own");
    remote.fixture.run(&["checkout", "-q", "main"]);
    remote.publish("main", "new", "1\n");
    let author = "--author=Other <other@histq.invalid>";
    remote.there(&["commit", "-q", "--amend", "--no-edit", author]);
    remote.there(&["push", "-q", "-f", "origin", "main"]);
    assert_eq!(remote.pull_into("topic", PullMode::FastForward), Ok(()));
    let message = remote.log("topic", "%B");
    assert!(message.contains("\n  Their new"), "{message}");
    assert!(!message.contains("By Other"), "{message}");
}

/// With `fetch.all` a pull fetches every remote by its name, and so the groups with such a name. No real pull runs here.
#[test]
#[cfg(unix)]
fn a_pull_of_all_remotes_starts_nothing_for_a_group_that_contains_itself() {
    for (all, group, is_refused) in [
        ("true", "origin other", true),
        ("false", "origin other", false),
        ("true", "one other", false),
    ] {
        let mut remote = Remote::new("pull-all");
        remote.fixture.run(&["config", "fetch.all", all]);
        remote.fixture.run(&["config", "remotes.origin", group]);
        let git = remote.fixture.folder.join("git");
        let program = remote.fixture.program.display().to_string();
        let script = format!(
            "case \" $* \" in *' pull '*|*' fetch '*) echo stopped >&2; exit 1;; esac\nexec '{program}' \"$@\""
        );
        crate::script::write(&git, &script);
        remote.fixture.program = git;
        let result = remote.pull(PullMode::FastForward, false, true);
        if is_refused {
            assert_eq!(result, Err(OpsError::RemoteGroupLoop("origin".into())));
        } else {
            failed_with(result, "stopped");
        }
    }
}

/// Git would start one fetch after the other without an end.
#[test]
fn a_pull_from_a_group_that_contains_itself_starts_no_fetch() {
    let remote = Remote::new("pull-group");
    let known = remote.id("origin/main");
    remote.publish("main", "new", "1\n");
    let group = ["config", "remotes.origin", "origin other"];
    remote.fixture.run(&group);
    let result = remote.pull(PullMode::FastForward, false, false);
    assert_eq!(result, Err(OpsError::RemoteGroupLoop("origin".into())));
    assert_eq!(remote.id("origin/main"), known);
}

#[test]
fn a_conflict_stops_a_pull_as_git_does() {
    for is_strict in [false, true] {
        for (mode, stopped) in [
            (PullMode::FastForward, "MERGE_HEAD"),
            (PullMode::Rebase, "rebase-merge"),
        ] {
            let remote = if is_strict {
                Remote::strict("pull-conflict")
            } else {
                Remote::new("pull-conflict")
            };
            remote.fixture.commit("file", "ours\n", "Ours");
            remote.publish("main", "file", "theirs\n");
            let result = remote.pull(mode, false, true);
            assert_eq!(class(&result), Some(FailureClass::Conflict), "{result:?}");
            assert!(remote.fixture.repo.join(".git").join(stopped).exists());
            assert!(remote.text("file").contains("<<<<<<<"));
        }
    }
}

/// Only the pointer moves. Its checkout is for an update of the submodule.
#[test]
fn a_pull_moves_the_pointer_of_a_submodule() {
    for is_strict in [false, true] {
        for mode in MODES {
            let remote = if is_strict {
                Remote::strict("pull-submodule")
            } else {
                Remote::new("pull-submodule")
            };
            for id in ["1".repeat(40), "2".repeat(40)] {
                remote.there(&["checkout", "-q", "-B", "main", "origin/main"]);
                let entry = format!("160000,{id},lib");
                remote.there(&["update-index", "--add", "--cacheinfo", &entry]);
                remote.there(&["commit", "-q", "-m", "Pointer"]);
                remote.there(&["push", "-q", "origin", "main"]);
                assert_eq!(remote.pull(mode, false, true), Ok(Pulled::Done));
                let listed = remote.fixture.run(&["ls-files", "-s", "lib"]);
                assert_eq!(listed, format!("160000 {id} 0\tlib"));
                let checkout = fs::read_dir(remote.fixture.repo.join("lib"));
                assert_eq!(checkout.unwrap().count(), 0);
            }
        }
    }
}

/// Only a rebase from where the branch left the old commits of the remote leaves those out.
#[test]
fn a_rebase_begins_at_the_fork_point() {
    for is_plain in [true, false] {
        let remote = Remote::new("pull-fork-point");
        let dropped = remote.publish("main", "dropped", "1\n");
        let result = remote.pull(PullMode::FastForward, false, is_plain);
        assert_eq!(result, Ok(Pulled::Done));
        assert_eq!(remote.id("main"), dropped);
        remote.fixture.commit("own", "1\n", "Own");
        remote.there(&["reset", "-q", "--hard", "HEAD~1"]);
        remote.there(&["push", "-q", "-f", "origin", "main"]);
        let theirs = remote.publish("main", "new", "1\n");
        let result = remote.pull(PullMode::Rebase, false, is_plain);
        assert_eq!(result, Ok(Pulled::Done));
        assert_eq!(remote.log("main", "%P %s"), format!("{theirs} Own"));
        assert!(!remote.fixture.repo.join("dropped").exists());
    }
}

// MARK: - Changes that are not committed

#[test]
fn changes_come_back_after_a_pull_or_are_named() {
    for is_strict in [false, true] {
        for is_plain in [true, false] {
            for mode in MODES {
                let what = format!("{is_strict} {is_plain} {mode:?}");
                let remote = if is_strict {
                    Remote::strict("pull-stash")
                } else {
                    Remote::new("pull-stash")
                };
                let fixture = &remote.fixture;
                fixture.commit("other", "1\n2\n3\n", "Other");
                fixture.run(&["push", "-q", "origin", "main"]);
                let theirs = remote.publish("main", "new", "1\n");
                fixture.write("other", "own\n");
                let result = remote.pull(mode, true, is_plain);
                assert_eq!(result, Ok(Pulled::Done), "{what}");
                assert_eq!(remote.id("main"), theirs, "{what}");
                assert_eq!(remote.text("other"), "own\n", "{what}");
                assert_eq!(fixture.run(&["stash", "list"]), "", "{what}");

                // They do not fit any more, and git ends well.
                remote.publish("main", "other", "theirs\n");
                let result = remote.pull(mode, true, is_plain);
                let stash = remote.id("refs/stash");
                let kept = OpsError::AutostashKept(Some(stash));
                assert_eq!(result, Err(kept), "{what}");
                let kept = fixture.run(&["show", "stash@{0}:other"]);
                assert_eq!(kept, "own", "{what}");
            }
        }
    }
}

#[test]
fn changes_wait_while_a_pull_has_stopped() {
    for is_plain in [true, false] {
        for mode in [PullMode::FastForward, PullMode::Rebase] {
            let remote = Remote::new("pull-pending");
            let fixture = &remote.fixture;
            fixture.commit("other", "1\n", "Other");
            fixture.run(&["push", "-q", "origin", "main"]);
            remote.publish("main", "file", "theirs\n");
            fixture.commit("file", "ours\n", "Ours");
            fixture.write("other", "own\n");
            let result = remote.pull(mode, true, is_plain);
            assert_eq!(result, Ok(Pulled::AutostashPending), "{is_plain} {mode:?}");
            assert_eq!(remote.text("other"), "1\n");
            assert!(remote.text("file").contains("<<<<<<<"));
            // The next one fails for itself.
            let result = remote.pull(mode, true, is_plain);
            assert!(class(&result).is_some(), "{result:?}");
            let verb = if mode == PullMode::Rebase {
                "rebase"
            } else {
                "merge"
            };
            fixture.run(&[verb, "--abort"]);
            assert_eq!(remote.text("other"), "own\n");
        }
    }
}

/// The changes come back when the pull goes on. By then they may not fit any more.
#[test]
fn changes_that_waited_for_a_pull_are_named_when_they_do_not_fit() {
    for (mode, is_commit) in [
        (PullMode::FastForward, false),
        (PullMode::FastForward, true),
        (PullMode::Rebase, false),
    ] {
        let remote = Remote::new("pull-goes-on");
        let fixture = &remote.fixture;
        fixture.commit("other", "1\n", "Other");
        fixture.run(&["push", "-q", "origin", "main"]);
        remote.publish("main", "file", "theirs\n");
        fixture.commit("file", "ours\n", "Ours");
        fixture.write("other", "own\n");
        let result = remote.pull(mode, true, false);
        assert_eq!(result, Ok(Pulled::AutostashPending), "{mode:?}");
        fixture.write("file", "both\n");
        fixture.write("other", "2\n");
        fixture.run(&["add", "file", "other"]);
        let result = fixture.with(|repo| {
            if is_commit {
                return commit(repo, b"Merge", Signing::Default);
            }
            let stopped = if mode == PullMode::Rebase {
                Operation::Rebase
            } else {
                Operation::Merge
            };
            sequencer(repo, Some(stopped), Step::Continue)
        });
        let kept = OpsError::AutostashKept(Some(remote.id("refs/stash")));
        assert_eq!(result, Err(kept), "{mode:?} {is_commit}");
        let own = fixture.run(&["show", "refs/stash:other"]);
        assert_eq!(own, "own", "{mode:?} {is_commit}");
        assert_eq!(fixture.run(&["show", "HEAD:other"]), "2");
    }
}

/// Without being asked the pull stashes only what the config of the user asks for, and only where that counts.
#[test]
fn a_pull_stashes_what_the_rules_let_the_config_stash() {
    for counts in [true, false] {
        for is_plain in [true, false] {
            for mode in MODES {
                let what = format!("{counts} {is_plain} {mode:?}");
                let mut remote = Remote::new("pull-stash-config");
                remote.fixture.rules.autostash_config = counts;
                let fixture = &remote.fixture;
                fixture.run(&["config", "merge.autoStash", "true"]);
                fixture.run(&["config", "rebase.autoStash", "true"]);
                let before = remote.id("main");
                let theirs = remote.publish("main", "file", "1\n2\n3\n4\n5\n6\n7\n8\n");
                fixture.write("file", "0\n1\n");
                let result = remote.pull(mode, false, is_plain);
                if counts {
                    assert_eq!(result, Ok(Pulled::Done), "{what}");
                    assert_eq!(remote.id("main"), theirs, "{what}");
                } else {
                    assert!(class(&result).is_some(), "{what}: {result:?}");
                    assert_eq!(remote.id("main"), before, "{what}");
                    assert_eq!(remote.text("file"), "0\n1\n", "{what}");
                    let stash = ["rev-parse", "-q", "--verify", "refs/stash"];
                    assert_eq!(fixture.try_run(&stash), None, "{what}");
                }
            }
        }
    }
}

/// The user waits for each of them, above all on Windows. Both sides have a commit, and nobody has an account.
#[test]
fn a_pull_starts_no_more_gits_than_it_needs() {
    let mut counts = Vec::new();
    for (is_strict, is_plain) in [(false, true), (false, false), (true, false)] {
        for mode in [PullMode::FastForward, PullMode::Rebase] {
            for autostash in [false, true] {
                let remote = if is_strict {
                    Remote::strict("pull-count")
                } else {
                    Remote::new("pull-count")
                };
                remote.fixture.commit("own", "1\n", "Own");
                remote.publish("main", "new", "1\n");
                let made = Cell::new(0);
                let result = remote
                    .fixture
                    .with_prepared(&mut |_| made.set(made.get() + 1), |repo| {
                        run_pull(repo, &remote.network, mode, autostash, is_plain)
                    });
                assert_eq!(result, Ok(Pulled::Done));
                counts.push(made.get());
            }
        }
    }
    // One "git pull" on a Mac, a pull in two there, and one on Windows. Each a merge, that with an auto-stash, and the
    // same for a rebase.
    let expected = [2, 4, 4, 6, 9, 11, 9, 11, 13, 16, 19, 22];
    assert_eq!(counts, expected);
}

// MARK: - A cancel

/// Wherever it comes, what the user had is in the worktree, or the answer says where it is.
#[test]
fn a_cancel_of_a_pull_loses_nothing() {
    for (is_plain, mode) in [
        (true, PullMode::FastForward),
        (true, PullMode::Rebase),
        (false, PullMode::FastForward),
        (false, PullMode::Rebase),
    ] {
        for last in 0.. {
            let what = format!("{is_plain} {mode:?} at {last}");
            let mut remote = if is_plain {
                Remote::new("pull-cancel")
            } else {
                Remote::strict("pull-cancel")
            };
            let fixture = &mut remote.fixture;
            fixture.commit("other", "1\n", "Other");
            fixture.run(&["push", "-q", "origin", "main"]);
            let ours = fixture.commit("own", "1\n", "Own");
            fixture.write("other", "own\n");
            let cancel = CancelToken::new();
            fixture.cancel = cancel.clone();
            remote.publish("main", "new", "1\n");
            let fixture = &remote.fixture;
            let made = Cell::new(0);
            let result = fixture.with_prepared(
                &mut |git| {
                    if made.replace(made.get() + 1) == last {
                        let cancel = cancel.clone();
                        git.on_started = Some(Box::new(move |_| {
                            cancel.cancel();
                            Ok(())
                        }));
                    }
                },
                |repo| run_pull(repo, &remote.network, mode, true, is_plain),
            );
            if made.get() <= last {
                assert_eq!(result, Ok(Pulled::Done), "{what}");
                assert!(last > 2, "{what}");
                break;
            }
            assert_eq!(made.get(), last + 1, "{what}: no other git runs");
            let in_stash = |stash: &str| {
                let own = fixture.try_run(&["show", &format!("{stash}:other")]);
                own.as_deref() == Some("own")
            };
            match result {
                Err(OpsError::Git(GitError::Cancelled)) => {
                    assert_eq!(remote.text("other"), "own\n", "{what}");
                    let stash = ["rev-parse", "-q", "--verify", "refs/stash"];
                    assert_eq!(fixture.try_run(&stash), None, "{what}");
                }
                Err(OpsError::AutostashKept(Some(stash))) => assert!(in_stash(&stash), "{what}"),
                Ok(Pulled::AutostashPending) => {
                    let files = ["MERGE_AUTOSTASH", "rebase-merge/autostash"];
                    let files = files.map(|file| fixture.repo.join(".git").join(file));
                    let stash = files.iter().find_map(|file| fs::read_to_string(file).ok());
                    assert!(in_stash(stash.unwrap().trim()), "{what}");
                }
                result => panic!("{what}: {result:?}"),
            }
            // The commits of the user stay in the branch, or a stopped rebase knows them.
            let is_there = |name: &str| {
                let args = ["merge-base", "--is-ancestor", &ours, name];
                fixture.try_run(&args).is_some()
            };
            let has_own = || {
                fixture
                    .run(&["ls-tree", "--name-only", "main"])
                    .contains("own")
            };
            assert!(
                is_there("main") || is_there("ORIG_HEAD") || has_own(),
                "{what}"
            );
        }
    }
}

/// The branch moves with the last git, and nothing else of the repository changes but what the fetch brings.
#[test]
fn a_cancel_of_a_pull_into_another_branch_leaves_it() {
    for mode in [PullMode::FastForward, PullMode::Rebase] {
        if !works_in_memory(mode) {
            continue;
        }
        let mut moved = Vec::new();
        for last in 0.. {
            let mut remote = Remote::new("pull-branch-cancel");
            diverge(&remote);
            let before = remote.id("dev");
            let cancel = CancelToken::new();
            remote.fixture.cancel = cancel.clone();
            let made = Cell::new(0);
            let files = remote.fixture.everything().files;
            let result = remote.fixture.with_prepared(
                &mut |git| {
                    if made.replace(made.get() + 1) == last {
                        let cancel = cancel.clone();
                        git.on_started = Some(Box::new(move |_| {
                            cancel.cancel();
                            Ok(())
                        }));
                    }
                },
                |repo| {
                    let network = &remote.network;
                    pull_branch(repo, network, "dev", "origin", "main", mode, None)
                },
            );
            let everything = remote.fixture.everything();
            assert_eq!(everything.files, files);
            assert_eq!(everything.stashes, "");
            if made.get() <= last {
                assert_eq!(result, Ok(()));
                assert_eq!(last, if mode == PullMode::Rebase { 11 } else { 13 });
                break;
            }
            let what = format!("{mode:?} at {last}");
            assert_eq!(result, Err(GitError::Cancelled.into()), "{what}");
            assert_eq!(made.get(), last + 1, "{what}");
            moved.push(remote.id("dev") != before);
        }
        // The last git can be done before the cancel reaches it.
        moved.pop();
        assert!(!moved.contains(&true), "{mode:?} {moved:?}");
    }
}

// MARK: - Links

#[cfg(unix)]
mod links {
    use std::os::unix::fs::symlink;

    use super::*;

    /// A link in the worktree to a folder outside, which git does not know.
    fn link(remote: &Remote, path: &str) -> PathBuf {
        let fixture = &remote.fixture;
        let outside = fixture.folder.join("outside");
        fs::create_dir_all(&outside).unwrap();
        fs::write(outside.join("x"), "OUTSIDE\n").unwrap();
        let at = fixture.repo.join(path);
        let _ = fs::remove_dir_all(&at);
        fs::create_dir_all(at.parent().unwrap()).unwrap();
        symlink(&outside, at).unwrap();
        outside
    }

    fn assert_untouched(outside: &Path) {
        assert_eq!(fs::read_dir(outside).unwrap().count(), 1);
        assert_eq!(fs::read(outside.join("x")).unwrap(), b"OUTSIDE\n");
    }

    #[test]
    fn a_pull_that_would_write_below_a_link_is_refused_after_the_fetch() {
        for is_plain in [true, false] {
            for mode in MODES {
                for is_diverged in [false, true] {
                    let what = format!("{is_plain} {mode:?} {is_diverged}");
                    let remote = Remote::strict("pull-link");
                    if is_diverged {
                        remote.fixture.commit("own", "1\n", "Own");
                    }
                    let theirs = remote.publish("main", "j/x", "INCOMING\n");
                    let outside = link(&remote, "j");
                    let before = remote.fixture.everything();
                    let result = remote.pull(mode, false, is_plain);
                    let refused = OpsError::PathInsideLink("j/x".into());
                    assert_eq!(result, Err(refused), "{what}");
                    assert_untouched(&outside);
                    let after = remote.fixture.everything();
                    assert_eq!(after.files, before.files, "{what}");
                    assert_eq!(after.head, before.head, "{what}");
                    assert_eq!(remote.id("origin/main"), theirs, "{what}");
                }
            }
        }
        // The own commits that a rebase writes again, from the fork point on, and the changes that git stashes.
        let remote = Remote::strict("pull-link-own");
        fs::create_dir(remote.fixture.repo.join("d")).unwrap();
        remote.fixture.commit("d/x", "1\n", "Own");
        remote.fixture.run(&["rm", "-q", "-r", "d"]);
        remote.fixture.run(&["commit", "-q", "-m", "Gone"]);
        remote.publish("main", "new", "1\n");
        let outside = link(&remote, "d");
        let refused = Err(OpsError::PathInsideLink("d/x".into()));
        assert_eq!(remote.pull(PullMode::Rebase, false, false), refused);
        assert_untouched(&outside);

        // The remote has these already, but it was not fetched since, so git replays them all the same.
        let remote = Remote::strict("pull-link-fork-point");
        let known = remote.id("origin/main");
        fs::create_dir(remote.fixture.repo.join("d")).unwrap();
        remote.fixture.commit("d/x", "1\n", "Both");
        remote.fixture.run(&["rm", "-q", "-r", "d"]);
        remote.fixture.run(&["commit", "-q", "-m", "Gone in both"]);
        let path = remote.origin.to_str().unwrap();
        remote.fixture.run(&["push", "-q", path, "main"]);
        assert_eq!(remote.id("origin/main"), known);
        remote.publish("main", "new", "1\n");
        remote.fixture.commit("own", "1\n", "Own");
        let outside = link(&remote, "d");
        assert_eq!(remote.pull(PullMode::Rebase, false, false), refused);
        assert_untouched(&outside);

        for mode in MODES {
            let mut remote = Remote::strict("pull-link-stash");
            fs::create_dir(remote.fixture.repo.join("d")).unwrap();
            remote.fixture.commit("d/x", "1\n", "Add");
            remote.fixture.run(&["push", "-q", "origin", "main"]);
            remote.publish("main", "new", "1\n");
            let outside = link(&remote, "d");
            assert_eq!(remote.pull(mode, true, false), refused, "{mode:?}");
            // The config of the user may ask for it too.
            remote.fixture.rules.autostash_config = true;
            assert_eq!(remote.pull(mode, false, false), refused, "{mode:?}");
            assert_untouched(&outside);
        }
    }

    /// Without the listings git itself sees the link as a file of the user that is in the way.
    #[test]
    fn a_pull_writes_through_no_link_without_the_listings() {
        for is_plain in [true, false] {
            for mode in MODES {
                for is_diverged in [false, true] {
                    let what = format!("{is_plain} {mode:?} {is_diverged}");
                    let remote = Remote::new("pull-link-inside");
                    if is_diverged {
                        remote.fixture.commit("own", "1\n", "Own");
                    }
                    remote.publish("main", "j/x", "INCOMING\n");
                    let outside = link(&remote, "j");
                    let before = remote.id("main");
                    let result = remote.pull(mode, false, is_plain);
                    assert!(class(&result).is_some(), "{what}: {result:?}");
                    assert_eq!(remote.id("main"), before, "{what}");
                    assert_untouched(&outside);
                    assert!(remote.fixture.repo.join("j").is_symlink(), "{what}");
                }
            }
        }
    }

    /// Where the rules let git do so, it moves a new file along with the folder that was renamed, and no listing has the
    /// place.
    #[test]
    fn a_new_file_follows_no_renamed_folder_into_a_link() {
        let remote = Remote::strict("pull-link-rename");
        let fixture = &remote.fixture;
        fs::create_dir(fixture.repo.join("a")).unwrap();
        for name in ["a/1", "a/2", "a/3"] {
            fixture.commit(name, &format!("{name}\n"), name);
        }
        fixture.run(&["push", "-q", "origin", "main"]);
        remote.publish("main", "a/sub/new", "1\n");
        fixture.run(&["mv", "a", "b"]);
        fixture.run(&["commit", "-q", "-m", "Move"]);
        fs::write(fixture.repo.join(".git/info/exclude"), "sub\n").unwrap();
        let outside = link(&remote, "b/sub");
        fixture.run(&["config", "merge.directoryRenames", "true"]);
        let result = remote.pull(PullMode::FastForward, false, false);
        assert_eq!(result, Ok(Pulled::Done));
        assert_untouched(&outside);
        assert!(fixture.repo.join("b/sub").is_symlink());
        assert!(fixture.repo.join("a/sub/new").exists());
    }

    /// A `subtree` in the config would move what comes in into the folder that has the files now. A merge goes on
    /// without it. A rebase cannot, and is refused.
    #[test]
    fn a_pull_follows_no_other_strategy_of_the_config() {
        for mode in [PullMode::FastForward, PullMode::Rebase] {
            let remote = Remote::strict("pull-twohead");
            let fixture = &remote.fixture;
            remote.publish("main", "incoming", "1\n");
            fs::create_dir(fixture.repo.join("moved")).unwrap();
            fixture.run(&["mv", "file", "moved"]);
            fixture.run(&["commit", "-q", "-m", "Move"]);
            fixture.run(&["config", "pull.twohead", "subtree"]);
            let before = remote.id("main");
            let result = remote.pull(mode, false, false);
            if mode == PullMode::Rebase {
                let strategy = "a merge strategy other than ort, recursive or resolve";
                assert_eq!(result, Err(OpsError::Unsupported(strategy.into())));
                assert_eq!(remote.id("main"), before);
            } else {
                assert_eq!(result, Ok(Pulled::Done));
                assert_eq!(remote.id("main^1"), before);
                assert!(fixture.repo.join("incoming").exists());
                assert!(!fixture.repo.join("moved/incoming").exists());
            }
        }
    }

    /// Git looks for links itself, but not where it writes with patches.
    #[test]
    fn a_rebase_with_patches_writes_through_no_link() {
        for is_plain in [true, false] {
            for is_url in [false, true] {
                let remote = Remote::new("pull-link-patches");
                let fixture = &remote.fixture;
                fixture.run(&["config", "rebase.backend", "apply"]);
                fs::create_dir(fixture.repo.join("d")).unwrap();
                fixture.commit("d/new", "1\n", "Own");
                fixture.run(&["rm", "-q", "-r", "d"]);
                fixture.run(&["commit", "-q", "-m", "Gone"]);
                let ours = fixture.commit("own", "1\n", "Own 2");
                if is_url {
                    let path = remote.origin.to_str().unwrap();
                    fixture.run(&["config", "branch.main.remote", path]);
                }
                let theirs = remote.publish("main", "new", "1\n");
                let outside = link(&remote, "d");
                let result = remote.pull(PullMode::Rebase, false, is_plain);
                let refused = OpsError::PathInsideLink("d/new".into());
                assert_eq!(result, Err(refused), "{is_plain} {is_url}");
                assert_untouched(&outside);
                assert_eq!(remote.id("main"), ours);

                fs::remove_file(fixture.repo.join("d")).unwrap();
                let result = remote.pull(PullMode::Rebase, false, is_plain);
                assert_eq!(result, Ok(Pulled::Done));
                assert_eq!(remote.id("main~3"), theirs);
            }
        }
    }
}

// MARK: - Into another branch

/// `dev` and `main` of the remote each have a commit of their own, and `main` is checked out.
fn diverge(remote: &Remote) -> (String, String) {
    let fixture = &remote.fixture;
    fixture.run(&["checkout", "-q", "-b", "dev", "--track", "origin/main"]);
    let ours = fixture.commit("own", "1\n", "Own");
    fixture.run(&["checkout", "-q", "main"]);
    (ours, remote.publish("main", "new", "1\n"))
}

#[test]
fn a_pull_moves_a_branch_that_nobody_has_checked_out() {
    for mode in MODES {
        let remote = Remote::new("pull-branch");
        let fixture = &remote.fixture;
        fixture.run(&["branch", "-q", "--no-track", "dev"]);
        // The refspec of the remote maps nothing: only `FETCH_HEAD` says what came.
        fixture.run(&["config", "--unset-all", "remote.origin.fetch"]);
        let known = remote.id("origin/main");
        fixture.run(&["tag", "dev", "main"]);
        let theirs = remote.publish("main", "new", "1\n");
        let before = fixture.everything();
        let journal = fixture.state();
        assert_eq!(remote.pull_into("dev", mode), Ok(()));
        let log = ["log", "-g", "-1", "--format=%H %gs", "refs/heads/dev"];
        assert_eq!(fixture.run(&log), format!("{theirs} pull: fast-forward"));
        assert_eq!(remote.id("origin/main"), known);
        let after = fixture.everything();
        assert_eq!((after.head, after.index), (before.head, before.index));
        assert_eq!(after.files, before.files);
        assert_eq!(fixture.state(), journal);
        // Nothing to do, and also when the branch has more.
        assert_eq!(remote.pull_into("dev", mode), Ok(()));
        assert_eq!(remote.id("refs/heads/dev"), theirs);
    }
}

#[test]
fn a_branch_that_has_diverged_is_merged_or_rebased_in_memory() {
    if !works_in_memory(PullMode::FastForward) {
        return;
    }
    let remote = Remote::new("pull-branch-merge");
    let (ours, theirs) = diverge(&remote);
    let files = remote.fixture.everything().files;
    let result = remote.pull_into("dev", PullMode::FastForwardOnly);
    assert_eq!(class(&result), Some(FailureClass::NonFastForward));
    let text = "dev and origin/main have diverged, so dev cannot be fast-forwarded.";
    failed_with(result, text);
    assert_eq!(remote.id("dev"), ours);

    assert_eq!(remote.pull_into("dev", PullMode::FastForward), Ok(()));
    assert_eq!(remote.log("dev", "%P"), format!("{ours} {theirs}"));
    let path = remote.url();
    let expected = format!("Merge branch 'main' of {path} into dev");
    assert_eq!(remote.log("dev", "%B"), expected);
    let log = ["log", "-g", "-1", "--format=%gs", "dev"];
    assert_eq!(remote.fixture.run(&log), "pull: merge origin/main");
    let tree = remote.fixture.run(&["ls-tree", "--name-only", "dev"]);
    assert_eq!(tree, "file\nnew\nown");

    if !works_in_memory(PullMode::Rebase) {
        return;
    }
    // What `replay` cannot do.
    remote.publish("main", "newer", "1\n");
    let result = remote.pull_into("dev", PullMode::Rebase);
    let Err(OpsError::PullNeedsCheckout { branch, reason }) = result else {
        panic!("{result:?}");
    };
    assert_eq!(branch, "dev");
    assert!(
        !reason.is_empty() && !reason.contains("fatal: "),
        "{reason}"
    );
    assert_eq!(remote.fixture.everything().files, files);

    let remote = Remote::new("pull-branch-rebase");
    let (_, theirs) = diverge(&remote);
    assert_eq!(remote.pull_into("dev", PullMode::Rebase), Ok(()));
    assert_eq!(remote.log("dev", "%P %s"), format!("{theirs} Own"));
    let log = remote.fixture.run(&log);
    assert_eq!(log, "pull: rebase onto origin/main");
    assert!(!remote.fixture.repo.join("own").exists());

    // From the fork point on, as a pull of the current branch.
    let remote = Remote::new("pull-branch-fork-point");
    remote.publish("main", "dropped", "1\n");
    remote.fixture.run(&["fetch", "-q"]);
    remote
        .fixture
        .run(&["checkout", "-q", "-b", "dev", "--track", "origin/main"]);
    remote.fixture.commit("own", "1\n", "Own");
    remote.fixture.run(&["checkout", "-q", "main"]);
    remote.there(&["reset", "-q", "--hard", "HEAD~1"]);
    remote.there(&["push", "-q", "-f", "origin", "main"]);
    let theirs = remote.publish("main", "new", "1\n");
    assert_eq!(remote.pull_into("dev", PullMode::Rebase), Ok(()));
    assert_eq!(remote.log("dev", "%P %s"), format!("{theirs} Own"));
}

/// And then nothing but the fetch has happened.
#[test]
fn a_pull_into_a_branch_needs_a_checkout_with_an_old_git() {
    for mode in [PullMode::FastForward, PullMode::Rebase] {
        if works_in_memory(mode) {
            continue;
        }
        let remote = Remote::new("pull-branch-before");
        let (ours, theirs) = diverge(&remote);
        let result = remote.pull_into("dev", mode);
        assert!(
            matches!(&result, Err(OpsError::PullNeedsCheckout { branch, .. }) if branch == "dev"),
            "{result:?}"
        );
        assert_eq!(remote.id("dev"), ours);
        assert_eq!(remote.id("origin/main"), theirs);
    }
}

#[test]
fn a_pull_into_a_branch_that_cannot_be_done_changes_only_what_was_fetched() {
    let refused = |remote: &Remote, mode, version: Option<GitVersion>| {
        let before = remote.id("dev");
        let result = remote.fixture.with(|repo| {
            let network = &remote.network;
            pull_branch(repo, network, "dev", "origin", "main", mode, version)
        });
        assert_eq!(remote.id("dev"), before);
        result.unwrap_err()
    };
    let remote = Remote::new("pull-branch-conflict");
    remote
        .fixture
        .run(&["checkout", "-q", "-b", "dev", "--track", "origin/main"]);
    remote.fixture.commit("file", "ours\n", "Ours");
    remote.fixture.run(&["checkout", "-q", "main"]);
    remote.publish("main", "file", "theirs\n");
    for (mode, paths) in [
        (PullMode::FastForward, vec!["file".to_owned()]),
        (PullMode::Rebase, Vec::new()),
    ] {
        if !works_in_memory(mode) {
            continue;
        }
        let branch = "dev".into();
        let expected = OpsError::PullWouldConflict { branch, paths };
        assert_eq!(refused(&remote, mode, None), expected);
    }

    let remote = Remote::new("pull-branch-old");
    diverge(&remote);
    let needs = |reason: &str| OpsError::PullNeedsCheckout {
        branch: "dev".into(),
        reason: reason.into(),
    };
    let version = |minor| {
        Some(GitVersion {
            major: 2,
            minor,
            patch: 1,
        })
    };
    let error = refused(&remote, PullMode::FastForward, version(37));
    let reason = "git 2.37.1 cannot merge without a checkout (2.38 or later can)";
    assert_eq!(error, needs(reason));
    let error = refused(&remote, PullMode::Rebase, version(43));
    let reason = "git 2.43.1 cannot rebase without a checkout (2.44 or later can)";
    assert_eq!(error, needs(reason));
    remote.fixture.run(&["config", "commit.gpgSign", "true"]);
    let error = refused(&remote, PullMode::Rebase, version(44));
    let reason = "commits are signed here, and only a checked-out rebase signs them";
    assert_eq!(error, needs(reason));

    // Refused before the fetch.
    let known = remote.id("origin/main");
    remote.publish("main", "newer", "1\n");
    let beside = remote.fixture.folder.join("beside");
    let beside = beside.to_str().unwrap();
    remote
        .fixture
        .run(&["worktree", "add", "-q", beside, "dev"]);
    let error = refused(&remote, PullMode::FastForward, None);
    let beside = fs::canonicalize(beside).unwrap();
    let name = beside.file_name().unwrap().to_str().unwrap();
    failed_with(Err::<(), _>(error.clone()), "dev is checked out in ");
    failed_with(Err::<(), _>(error), &format!("{name}. Pull it there."));
    assert_eq!(remote.id("origin/main"), known);
}

#[test]
fn a_pull_into_a_branch_refuses_what_is_no_name() {
    let mut remote = Remote::new("pull-branch-names");
    remote.fixture.run(&["branch", "-q", "dev"]);
    for listed in [false, true] {
        remote.fixture.rules.listed_remotes = listed;
        for (names, kind, value) in [
            (["-d", "origin", "main"], NameKind::Branch, "-d"),
            (["dev", "origin", "a:b"], NameKind::Branch, "a:b"),
            (
                ["dev", "--upload-pack=x", "main"],
                NameKind::Remote,
                "--upload-pack=x",
            ),
            (["dev", "../x", "main"], NameKind::Remote, "../x"),
        ] {
            let [branch, from, to] = names;
            let mode = PullMode::FastForward;
            let result = remote
                .fixture
                .with(|repo| pull_branch(repo, &remote.network, branch, from, to, mode, None));
            assert_eq!(refused_name(result), (kind, value.into()));
        }
    }
    let result = remote.fixture.with(|repo| {
        let mode = PullMode::FastForward;
        pull_branch(repo, &remote.network, "dev", "nope", "main", mode, None)
    });
    assert_eq!(refused_name(result), (NameKind::Remote, "nope".into()));
}

/// Programs that stand in for others.
#[cfg(unix)]
mod programs {
    use super::*;
    use crate::script;

    /// A git that first runs `script` when its arguments contain `verb`.
    fn before(remote: &mut Remote, verb: &str, script: &str) {
        let folder = &remote.fixture.folder;
        let git = folder.join("git");
        let real = crate::repository::git_program();
        let real = real.to_str().unwrap();
        let run = format!(
            "REAL='{real}'\ncase \" $* \" in *' {verb} '*) {script} ;; esac\nexec \"$REAL\" \"$@\""
        );
        script::write(&git, &run);
        remote.fixture.program = git;
    }

    #[test]
    fn a_branch_that_moves_meanwhile_keeps_its_new_place() {
        if !works_in_memory(PullMode::FastForward) {
            return;
        }
        let mut remote = Remote::new("pull-branch-moves");
        let (ours, _) = diverge(&remote);
        let first = remote.id("main");
        let script = format!("\"$REAL\" update-ref refs/heads/dev {first}");
        before(&mut remote, "commit-tree", &script);
        let result = remote.pull_into("dev", PullMode::FastForward);
        assert!(class(&result).is_some(), "{result:?}");
        assert_ne!(first, ours);
        assert_eq!(remote.id("dev"), first);
    }

    #[test]
    fn a_merge_in_memory_is_signed_as_the_config_says() {
        if !works_in_memory(PullMode::FastForward) {
            return;
        }
        let remote = Remote::new("pull-branch-signed");
        diverge(&remote);
        let gpg = remote.fixture.folder.join("gpg");
        let sign = "cat > /dev/null; echo '[GNUPG:] SIG_CREATED ' >&2; echo SIGNED";
        script::write(&gpg, sign);
        let gpg = gpg.to_str().unwrap();
        remote.fixture.run(&["config", "gpg.program", gpg]);
        remote.fixture.run(&["config", "commit.gpgSign", "true"]);
        assert_eq!(remote.pull_into("dev", PullMode::FastForward), Ok(()));
        let commit = remote.fixture.run(&["cat-file", "commit", "dev"]);
        assert!(commit.contains("gpgsig SIGNED"), "{commit}");
    }

    /// Another program can fetch at any moment. The commit that was looked at is the one that is merged.
    #[test]
    fn a_pull_works_with_what_it_has_looked_at() {
        for mode in MODES {
            let mut remote = Remote::strict("pull-replaced");
            let theirs = remote.publish("main", "new", "1\n");
            let evil = remote.publish("evil", "j/x", "1\n");
            remote.fixture.run(&["fetch", "-q"]);
            let line = format!("{evil}\\t\\tbranch evil");
            let file = remote.fixture.repo.join(".git/FETCH_HEAD");
            let script = format!("printf '{line}\\n' > '{}'", file.display());
            let verb = if mode == PullMode::Rebase {
                "rebase"
            } else {
                "merge"
            };
            before(&mut remote, verb, &script);
            assert_eq!(remote.pull(mode, false, false), Ok(Pulled::Done));
            assert_eq!(remote.id("main"), theirs, "{mode:?}");
        }
        if !works_in_memory(PullMode::FastForward) {
            return;
        }
        // Into another branch: the message is of the commit too.
        let mut remote = Remote::new("pull-branch-replaced");
        diverge(&remote);
        let file = remote.fixture.repo.join(".git/FETCH_HEAD");
        let other = remote.id("main");
        let line = format!("{other}\\t\\tbranch evil");
        let script = format!("printf '{line}\\n' > '{}'", file.display());
        before(&mut remote, "merge-tree", &script);
        assert_eq!(remote.pull_into("dev", PullMode::FastForward), Ok(()));
        let expected = "Merge remote-tracking branch 'origin/main' into dev";
        assert_eq!(remote.log("dev", "%B"), expected);
    }
}

// MARK: - One ref

#[test]
fn a_refspec_brings_one_ref_as_a_branch() {
    let mut remote = Remote::new("refspec");
    let tip = commit_there(&remote.fixture, &remote.origin, "topic");
    set_there(&remote.fixture, &remote.origin, "refs/pull/12/head", &tip);
    let fetch = |remote: &Remote, name: &str, refspec: &str| {
        let network = &remote.network;
        remote
            .fixture
            .with(|repo| fetch_refspec(repo, network, name, refspec))
    };
    assert_eq!(fetch(&remote, "origin", "pull/12/head:pr/12"), Ok(()));
    assert_eq!(remote.id("refs/heads/pr/12"), tip);
    assert_eq!(fetch(&remote, "origin", "refs/pull/12/head:pr/12"), Ok(()));
    // It is never forced, and never into a branch that is checked out.
    let own = remote.fixture.commit("own", "1\n", "Own");
    remote.fixture.run(&["branch", "-q", "own"]);
    let result = fetch(&remote, "origin", "pull/12/head:own");
    assert_eq!(class(&result), Some(FailureClass::NonFastForward));
    assert_eq!(remote.id("own"), own);
    assert!(class(&fetch(&remote, "origin", "pull/12/head:main")).is_some());

    for refspec in [
        "",
        ":",
        "pull/12/head",
        ":pr/12",
        "a:b:c",
        "+pull/12/head:pr/12",
        "-x:pr/12",
        "pull/12/head:+pr/12",
        "pull/12/head :pr/12",
        "pull/12/head:pr/\u{a0}12",
        "pull/*/head:pr/12",
        "pull/12/../head:pr/12",
    ] {
        let refused = refused_name(fetch(&remote, "origin", refspec));
        assert_eq!(refused, (NameKind::Refspec, refspec.into()));
    }
    for branch in ["", "-d", "a..b", "HEAD"] {
        let refused = refused_name(fetch(&remote, "origin", &format!("pull/12/head:{branch}")));
        assert_eq!(refused, (NameKind::Branch, branch.into()));
    }
    let path = remote.origin.to_str().unwrap().to_owned();
    for name in [&*path, "-x"] {
        let refused = refused_name(fetch(&remote, name, "pull/12/head:new"));
        assert_eq!(refused, (NameKind::Remote, name.into()));
    }
    // Git says itself that there is no such remote, unless the rules want a list.
    assert!(class(&fetch(&remote, "nope", "pull/12/head:new")).is_some());
    remote.fixture.rules.listed_remotes = true;
    let refused = refused_name(fetch(&remote, "nope", "pull/12/head:new"));
    assert_eq!(refused, (NameKind::Remote, "nope".into()));
}

#[test]
fn a_branch_that_is_gone_there_is_forgotten_here() {
    let mut remote = Remote::new("prune-branch");
    for branch in ["merged", "x/merged", "other"] {
        commit_there(&remote.fixture, &remote.origin, branch);
    }
    remote.fixture.run(&["fetch", "-q"]);
    let prune = |remote: &Remote, name: &str, branch: &str| {
        let network = &remote.network;
        remote
            .fixture
            .with(|repo| prune_branch(repo, network, name, branch))
    };
    let is_known = |remote: &Remote, branch: &str| {
        let name = format!("refs/remotes/origin/{branch}");
        let args = ["rev-parse", "-q", "--verify", &name];
        remote.fixture.try_run(&args).is_some()
    };
    assert_eq!(prune(&remote, "origin", "merged"), Ok(false));
    assert!(is_known(&remote, "merged"));
    for branch in ["merged", "other"] {
        let args = ["update-ref", "-d", &format!("refs/heads/{branch}")];
        in_bare(&remote.fixture, &remote.origin, &args).unwrap();
    }
    // Git lists `x/merged` for this name too.
    assert_eq!(prune(&remote, "origin", "merged"), Ok(true));
    assert!(!is_known(&remote, "merged") && is_known(&remote, "x/merged"));
    assert!(is_known(&remote, "other"), "it was not asked about");
    assert_eq!(prune(&remote, "origin", "merged"), Ok(false));

    // Whatever the rules say of other operations.
    for (name, branch, kind, value) in [
        ("nope", "x", NameKind::Remote, "nope"),
        ("origin", "-d", NameKind::Branch, "-d"),
    ] {
        let refused = refused_name(prune(&remote, name, branch));
        assert_eq!(refused, (kind, value.into()));
    }

    // Nobody asked for this in the moment, so it uses no protocol that is for a user alone, such as that of a path.
    remote.fixture.rules.protocol_from_user = false;
    let result = prune(&remote, "origin", "other");
    failed_with(result, "transport 'file' not allowed");
    assert!(is_known(&remote, "other"));
    let always = ["config", "protocol.file.allow", "always"];
    remote.fixture.run(&always);
    assert_eq!(prune(&remote, "origin", "other"), Ok(true));
}

// MARK: - The files of a pull request

#[test]
fn the_diff_of_a_pull_request_changes_no_ref() {
    let mut remote = Remote::new("pull-request");
    let fixture = &remote.fixture;
    let submodule = |id: &str| {
        let entry = format!("160000,{id},lib");
        remote.there(&["update-index", "--add", "--cacheinfo", &entry]);
        remote.there(&["commit", "-q", "-m", "Pointer"]);
        remote.there(&["push", "-q", "origin", "HEAD"]);
    };
    remote.publish("main", "kept", "1\n");
    submodule(&"1".repeat(40));
    remote.publish("topic", "new", "1\n");
    remote.there(&["mv", "kept", "moved"]);
    let bytes = fixture.folder.join("their/bytes");
    fs::write(bytes, b"\xff\xfe line\n").unwrap();
    remote.there(&["add", "bytes"]);
    submodule(&"2".repeat(40));
    let source = remote.there(&["rev-parse", "HEAD"]);
    let target = remote.publish("main", "later", "1\n");

    // None of these changes what a host shows, or stops git.
    fs::write(fixture.repo.join(".gitmodules"), "garbage [[[\n").unwrap();
    for (key, value) in [("diff.submodule", "log"), ("diff.noprefix", "true")] {
        fixture.run(&["config", key, value]);
    }
    let before = fixture.everything();
    let fetch_head = fixture.repo.join(".git/FETCH_HEAD");
    let known = fs::read(&fetch_head).unwrap();
    let diff = |remote: &Remote, name: &str, source: &str, target: &str| {
        let request = PullRequest {
            source_branch: "topic",
            target_branch: "main",
            source_commit: source,
            target_commit: target,
        };
        let network = &remote.network;
        remote
            .fixture
            .with(|repo| pull_request_diff(repo, network, name, &request))
    };
    let found = diff(&remote, "origin", &source, &target).unwrap();
    assert_eq!(fixture.everything(), before);
    assert_eq!(fs::read(&fetch_head).unwrap(), known);
    let has = |needle: &[u8]| found.windows(needle.len()).any(|part| part == needle);
    assert!(has(b"+\xff\xfe line\n"));
    assert!(has(b"diff --git a/new b/new\n"));
    assert!(has(b"rename from kept\nrename to moved\n"));
    assert!(has(b"-Subproject commit 1111") && has(b"+Subproject commit 2222"));
    assert!(!has(b"later"), "only since they parted");
    assert_eq!(
        found.windows(7).filter(|part| part == b"diff --").count(),
        4
    );

    // The branch has moved on the host since the pull request was read.
    let missing = "3".repeat(40);
    for (source, target) in [(&missing, &target), (&source, &missing)] {
        let result = diff(&remote, "origin", source, target);
        assert_eq!(result, Err(OpsError::PullRequestChanged));
    }
    let tree = format!("{target}^{{tree}}");
    let orphan = in_bare(fixture, &remote.origin, &["commit-tree", "-m", "x", &tree]).unwrap();
    set_there(fixture, &remote.origin, "refs/heads/topic", &orphan);
    let result = diff(&remote, "origin", &orphan, &target);
    assert_eq!(result, Err(OpsError::NoCommonHistory));

    for id in ["--output=x", &target[..12], ""] {
        let refused = refused_name(diff(&remote, "origin", id, &target));
        assert_eq!(refused, (NameKind::ObjectId, id.into()));
    }
    let refused = refused_name(diff(&remote, "nope", &source, &target));
    assert_eq!(refused, (NameKind::Remote, "nope".into()));
    remote.fixture.rules.protocol_from_user = false;
    let result = diff(&remote, "origin", &source, &target);
    failed_with(result, "transport 'file' not allowed");
}
