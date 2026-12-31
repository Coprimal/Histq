//! The operations that go to a remote, with a real git. The remotes are folders. Where a host is needed, a program that
//! stands in for git's own https transport serves the folder that the URL names, so no name of a host is ever looked
//! up. The tokens are planted words.

#[path = "network/pull.rs"]
mod pull;
mod repository;
#[cfg(unix)]
mod script;
#[cfg(unix)]
#[path = "network/tokens.rs"]
mod tokens;

use std::collections::BTreeMap;
use std::fs;
use std::path::{Path, PathBuf};

use histq_core::base::paths::PathRules;
use histq_core::git_env::hooks::fill_hooks_folder;
use histq_core::git_env::{Access, Platform, Variables, build};
use histq_core::ops::network::{self, BranchPush, Network, RefKind, RemoteFailure};
use histq_core::ops::{NameKind, OpsError, Repo, Rules};
use histq_core::process::{FailureClass, GitError};

use repository::Fixture;

type Change<'a> = &'a dyn Fn(&mut Repo, &Network) -> Result<(), OpsError>;

/// What a host sends for `fixture`, without an account.
fn network(fixture: &Fixture) -> Network {
    let variables = fixture.git().env.into_iter();
    let text = |text: std::ffi::OsString| text.into_string().unwrap();
    let mut base: Variables = variables
        .map(|(name, value)| (text(name), text(value)))
        .collect();
    // Clears also the helper that Apple's git has in a config of its own: no test may ask the keychain.
    for (name, value) in [
        ("GIT_CONFIG_COUNT", "1"),
        ("GIT_CONFIG_KEY_0", "credential.helper"),
        ("GIT_CONFIG_VALUE_0", ""),
    ] {
        base.insert(name.into(), value.into());
    }
    let platform = Platform {
        hooks_off: if cfg!(windows) { "NUL" } else { "/dev/null" }.into(),
        ssh_program: "ssh".into(),
        ask_pass: Some("/usr/bin/false".into()),
        unc_rules: PathRules::HOST,
        path_rules: PathRules::HOST,
        ignore_env_case: cfg!(windows),
        clone_protocols: None,
        root_folder: if cfg!(windows) { r"C:\" } else { "/" }.into(),
        git_folder: None,
    };
    let mut network = Network {
        env: Variables::new(),
        base,
        profile: None,
        credentials: Vec::new(),
        platform,
        timeout_ms: 600_000,
        hooks_folder: Some(text(fixture.folder.join("hooks").into())),
    };
    use_base(&mut network);
    network
}

/// Makes the environment without a token new, after a change of the base.
fn use_base(network: &mut Network) {
    let base = network.base.clone();
    let built = build(None, base, &Access::Write, &[], &network.platform);
    network.env = built.ok().unwrap().env;
}

/// A bare repository beside that of `fixture`, with its `main`, and a remote that names it.
fn add_remote(fixture: &Fixture, name: &str) -> PathBuf {
    let folder = add_bare(fixture, name);
    fixture.run(&["remote", "add", name, folder.to_str().unwrap()]);
    fixture.run(&["fetch", "-q", name]);
    folder
}

fn add_bare(fixture: &Fixture, name: &str) -> PathBuf {
    let folder = fixture.folder.join(format!("{name}.git"));
    let path = folder.to_str().unwrap();
    fixture.run(&["init", "-q", "--bare", "-b", "main", path]);
    fixture.run(&["push", "-q", path, "main"]);
    folder
}

/// What git says in the bare repository `folder`; `None` when it fails.
fn in_bare(fixture: &Fixture, folder: &Path, args: &[&str]) -> Option<String> {
    let folder = format!("--git-dir={}", folder.to_str().unwrap());
    fixture.try_run(&[&[&*folder], args].concat())
}

fn hash(fixture: &Fixture, folder: &Path, name: &str) -> Option<String> {
    let args = ["rev-parse", "--verify", "-q", "--end-of-options", name];
    in_bare(fixture, folder, &args)
}

/// A new commit on top of `main` for `branch` of the bare repository, that nobody else has.
fn commit_there(fixture: &Fixture, folder: &Path, branch: &str) -> String {
    let parent = hash(fixture, folder, "main").unwrap();
    let tree = format!("{parent}^{{tree}}");
    let message = format!("For {branch}");
    let args = ["commit-tree", "-p", &parent, "-m", &message, &tree];
    let commit = in_bare(fixture, folder, &args).unwrap();
    set_there(fixture, folder, &format!("refs/heads/{branch}"), &commit);
    commit
}

fn set_there(fixture: &Fixture, folder: &Path, name: &str, commit: &str) {
    in_bare(fixture, folder, &["update-ref", name, commit]).unwrap();
}

fn with_commit(name: &str) -> Fixture {
    let fixture = Fixture::new(name);
    fixture.commit("file", "1\n", "Add");
    fixture
}

fn main_to(remote: &str) -> BranchPush<'_> {
    BranchPush {
        remote,
        branch: "main",
        remote_branch: None,
        set_upstream: false,
        lease: None,
    }
}

/// The class of the failure of git itself.
fn class<T>(result: &Result<T, OpsError>) -> Option<FailureClass> {
    match result {
        Err(OpsError::Git(GitError::Failed { class, .. })) => Some(*class),
        _ => None,
    }
}

fn refused_name<T>(result: Result<T, OpsError>) -> (NameKind, String) {
    match result {
        Err(OpsError::InvalidName { what, value }) => (what, value),
        Err(error) => panic!("{error:?}"),
        Ok(_) => panic!("done"),
    }
}

// MARK: - Fetches

#[test]
fn a_fetch_moves_what_its_remote_moved() {
    let fixture = with_commit("network-fetch");
    let network = network(&fixture);
    let origin = add_remote(&fixture, "origin");
    let other = add_remote(&fixture, "other");
    commit_there(&fixture, &origin, "old");
    fixture.run(&["fetch", "-q", "origin"]);
    in_bare(&fixture, &origin, &["update-ref", "-d", "refs/heads/old"]).unwrap();
    let tip = commit_there(&fixture, &origin, "main");
    let other_tip = commit_there(&fixture, &other, "main");
    let here = |name: &str| fixture.try_run(&["rev-parse", "--verify", "-q", name]);

    fixture.with(|repo| network::fetch(repo, &network, "origin", false).unwrap());
    assert_eq!(here("origin/main"), Some(tip));
    assert!(here("origin/old").is_some(), "only a prune deletes it");
    assert_ne!(here("other/main"), Some(other_tip.clone()));
    fixture.with(|repo| network::fetch(repo, &network, "origin", true).unwrap());
    assert_eq!(here("origin/old"), None);

    // The last one of its two settings counts, as for git.
    fixture.run(&["config", "remote.other.skipFetchAll", "true"]);
    fixture.with(|repo| {
        assert_eq!(network::fetch_remotes(repo).unwrap(), ["origin"]);
        network::fetch_all(repo, &network, true).unwrap();
    });
    assert_ne!(here("other/main"), Some(other_tip.clone()));
    fixture.run(&["config", "remote.other.skipDefaultUpdate", "false"]);
    fixture.with(|repo| {
        assert_eq!(network::fetch_remotes(repo).unwrap(), ["origin", "other"]);
        network::fetch_all(repo, &network, true).unwrap();
    });
    assert_eq!(here("other/main"), Some(other_tip));
}

#[test]
fn a_remote_that_fails_does_not_stop_the_others() {
    let fixture = with_commit("network-fetch-all");
    let network = network(&fixture);
    let fetch_all = || fixture.with(|repo| network::fetch_all(repo, &network, true));
    assert_eq!(fetch_all(), Ok(()), "there is no remote");

    fixture.run(&["remote", "add", "gone", "./gone.git"]);
    assert_eq!(
        class(&fetch_all()),
        Some(FailureClass::Other),
        "the only one"
    );

    let origin = add_remote(&fixture, "origin");
    let tip = commit_there(&fixture, &origin, "main");
    let Err(OpsError::RemotesFailed { failures, tags }) = fetch_all() else {
        panic!("done");
    };
    let [RemoteFailure { remote, error }] = &failures[..] else {
        panic!("{failures:?}");
    };
    assert_eq!(remote, "gone");
    let error = Err::<(), _>(error.clone());
    assert_eq!(class(&error), Some(FailureClass::Other));
    assert!(tags.is_empty());
    assert_eq!(fixture.run(&["rev-parse", "origin/main"]), tip);
}

#[test]
fn a_tag_comes_alone_and_never_replaces_another() {
    let fixture = with_commit("network-tag");
    let network = network(&fixture);
    let origin = add_remote(&fixture, "origin");
    let _ = fs::remove_file(fixture.repo.join(".git/FETCH_HEAD"));
    let tip = commit_there(&fixture, &origin, "main");
    for tag in ["refs/tags/v1", "refs/tags/v2"] {
        set_there(&fixture, &origin, tag, &tip);
    }
    let fetch = || fixture.with(|repo| network::fetch_tag(repo, &network, "origin", "v1"));
    assert_eq!(fetch(), Ok(()));
    assert_eq!(fixture.run(&["tag"]), "v1");
    assert_eq!(fixture.run(&["rev-parse", "v1"]), tip);
    assert!(!fixture.repo.join(".git/FETCH_HEAD").exists());

    let moved = commit_there(&fixture, &origin, "side");
    set_there(&fixture, &origin, "refs/tags/v1", &moved);
    assert_eq!(class(&fetch()), Some(FailureClass::NonFastForward));
    assert_eq!(fixture.run(&["rev-parse", "v1"]), tip);
}

#[test]
fn the_tags_of_a_remote_are_those_that_it_has() {
    let fixture = with_commit("network-tags");
    let network = network(&fixture);
    add_remote(&fixture, "origin");
    let main = fixture.run(&["rev-parse", "main"]);
    fixture.run(&["tag", "plain"]);
    fixture.run(&["tag", "-a", "-m", "x", "team/annotated"]);
    fixture.run(&["push", "-q", "origin", "--tags"]);
    fixture.run(&["tag", "here"]);

    let tags = || fixture.with(|repo| network::remote_tags(repo, &network, "origin"));
    let expected = ["plain", "team/annotated"].map(|tag| (tag.to_owned(), main.clone()));
    assert_eq!(tags(), Ok(Some(BTreeMap::from(expected))));

    // The list says nothing about where a push goes, so nobody asks for it: the remote is gone.
    fixture.run(&["config", "remote.origin.pushurl", "./elsewhere.git"]);
    fixture.run(&["remote", "set-url", "origin", "./gone.git"]);
    assert_eq!(tags(), Ok(None));
    fixture.run(&["config", "--unset", "remote.origin.pushurl"]);
    assert_eq!(class(&tags()), Some(FailureClass::Other));
}

/// Never an option or a URL, whatever the rule for the pushes says.
#[test]
fn a_fetch_takes_only_the_name_of_a_remote() {
    let mut fixture = with_commit("network-names");
    let network = network(&fixture);
    let path = add_remote(&fixture, "origin");
    let path = path.to_str().unwrap();
    fixture.run(&["config", "remote.--all.url", path]);
    for is_listed in [false, true] {
        fixture.rules.listed_remotes = is_listed;
        for name in ["--all", "missing", path, "", "origin\n", "."] {
            let remote = (NameKind::Remote, name.to_owned());
            fixture.with(|repo| {
                let result = network::fetch(repo, &network, name, true);
                assert_eq!(refused_name(result), remote);
                let result = network::fetch_tag(repo, &network, name, "v1");
                assert_eq!(refused_name(result), remote);
                let result = network::remote_tags(repo, &network, name);
                assert_eq!(refused_name(result), remote);
            });
        }
    }
    let result = fixture.with(|repo| network::fetch_tag(repo, &network, "origin", "-d"));
    assert_eq!(refused_name(result), (NameKind::Tag, "-d".into()));
}

// MARK: - Pushes

#[test]
fn a_push_changes_only_what_it_names() {
    let fixture = with_commit("network-push");
    let network = network(&fixture);
    let origin = add_remote(&fixture, "origin");
    let there = |name: &str| hash(&fixture, &origin, name);
    let push = |push: BranchPush| fixture.with(|repo| network::push_branch(repo, &network, &push));
    let first = fixture.run(&["rev-parse", "main"]);
    let second = fixture.commit("file", "2\n", "Edit");
    assert_eq!(push(main_to("origin")), Ok(()));
    assert_eq!(there("main"), Some(second.clone()));
    assert_eq!(fixture.try_run(&["config", "branch.main.merge"]), None);
    let elsewhere = BranchPush {
        remote_branch: Some("team/main"),
        set_upstream: true,
        ..main_to("origin")
    };
    assert_eq!(push(elsewhere), Ok(()));
    assert_eq!(there("team/main"), Some(second.clone()));
    let merge = fixture.run(&["config", "branch.main.merge"]);
    assert_eq!(merge, "refs/heads/team/main");

    // The remote has a commit that nobody here knows.
    let theirs = commit_there(&fixture, &origin, "main");
    fixture.run(&["reset", "-q", "--hard", &first]);
    let own = fixture.commit("file", "3\n", "Own");
    let stale = BranchPush {
        lease: Some(&second),
        ..main_to("origin")
    };
    for refused in [main_to("origin"), stale] {
        assert_eq!(class(&push(refused)), Some(FailureClass::NonFastForward));
        assert_eq!(there("main"), Some(theirs.clone()));
    }
    let lease = BranchPush {
        lease: Some(&theirs),
        ..main_to("origin")
    };
    assert_eq!(push(lease), Ok(()));
    assert_eq!(there("main"), Some(own));

    fixture.run(&["tag", "v1"]);
    in_bare(&fixture, &origin, &["branch", "theirs"]).unwrap();
    fixture.with(|repo| {
        network::push_tag(repo, &network, "origin", "v1").unwrap();
        assert!(there("refs/tags/v1").is_some());
        network::delete(repo, &network, "origin", RefKind::Branch, "team/main").unwrap();
        assert_eq!(there("team/main"), None);
        network::delete(repo, &network, "origin", RefKind::Tag, "v1").unwrap();
        assert_eq!(there("refs/tags/v1"), None);
        // Git only warns when it is gone already.
        network::delete(repo, &network, "origin", RefKind::Tag, "v1").unwrap();
        network::push_mirror(repo, &network, "origin").unwrap();
    });
    assert_eq!(there("theirs"), None);
    assert!(there("refs/tags/v1").is_some());
}

#[test]
fn a_branch_that_cannot_go_stays_beside_its_new_name() {
    let fixture = with_commit("network-rename");
    let network = network(&fixture);
    let origin = add_remote(&fixture, "origin");
    let there = |name: &str| hash(&fixture, &origin, name);
    let tip = there("main");
    fixture.run(&["push", "-q", "origin", "main:old"]);
    let rename = |name, new_name| {
        fixture.with(|repo| network::rename_branch(repo, &network, "origin", name, new_name))
    };
    assert_eq!(rename("old", "new"), Ok(()));
    assert_eq!((there("old"), there("new")), (None, tip.clone()));

    // Git deletes no branch that is checked out there.
    assert_eq!(class(&rename("main", "other")), Some(FailureClass::Other));
    assert_eq!((there("main"), there("other")), (tip.clone(), tip.clone()));

    // The first push fails, so nothing is deleted.
    commit_there(&fixture, &origin, "taken");
    let result = rename("new", "taken");
    assert_eq!(class(&result), Some(FailureClass::NonFastForward));
    assert_eq!(there("new"), tip);

    // It would push the branch to where it is, and then delete it.
    let same = refused_name(rename("new", "new"));
    assert_eq!(same, (NameKind::Branch, "new".into()));
    assert_eq!(there("new"), tip);
}

#[test]
fn a_push_refuses_what_is_no_name() {
    let mut fixture = with_commit("network-push-names");
    let network = network(&fixture);
    let origin = add_remote(&fixture, "origin");
    let path = origin.to_str().unwrap();
    let id = fixture.run(&["rev-parse", "main"]);
    let refused =
        |push| refused_name(fixture.with(|repo| network::push_branch(repo, &network, &push)));
    let named = |kind, name: &str| (kind, name.to_owned());
    for name in ["-d", "a..b", "HEAD", "", "a:b"] {
        let expected = named(NameKind::Branch, name);
        let branch = BranchPush {
            branch: name,
            ..main_to("origin")
        };
        assert_eq!(refused(branch), expected);
        let remote_branch = BranchPush {
            remote_branch: Some(name),
            ..main_to("origin")
        };
        assert_eq!(refused(remote_branch), expected);
    }
    // A shorter one could be of something else by now.
    for lease in [&id[..7], "", "main"] {
        let push = BranchPush {
            lease: Some(lease),
            ..main_to("origin")
        };
        assert_eq!(refused(push), named(NameKind::ObjectId, lease));
    }
    fixture.with(|repo| {
        for (kind, what) in [
            (RefKind::Branch, NameKind::Branch),
            (RefKind::Tag, NameKind::Tag),
        ] {
            let result = network::delete(repo, &network, "origin", kind, "-d");
            assert_eq!(refused_name(result), named(what, "-d"));
        }
        let result = network::push_tag(repo, &network, "origin", "a b");
        assert_eq!(refused_name(result), named(NameKind::Tag, "a b"));
        for (name, new_name) in [("-d", "new"), ("old", "-d")] {
            let result = network::rename_branch(repo, &network, "origin", name, new_name);
            assert_eq!(refused_name(result), named(NameKind::Branch, "-d"));
        }
    });

    // The Mac also takes what a branch follows, which can be a path.
    fixture.with(|repo| network::push_branch(repo, &network, &main_to(path)).unwrap());
    fixture.rules.listed_remotes = true;
    let pushes: [Change; 5] = [
        &|repo, network| network::push_branch(repo, network, &main_to(path)),
        &|repo, network| network::push_mirror(repo, network, path),
        &|repo, network| network::push_tag(repo, network, path, "v1"),
        &|repo, network| network::delete(repo, network, path, RefKind::Tag, "v1"),
        &|repo, network| network::rename_branch(repo, network, path, "a", "b"),
    ];
    for push in pushes {
        let result = fixture.with(|repo| push(repo, &network));
        assert_eq!(refused_name(result), named(NameKind::Remote, path));
    }
}

/// The folder that a host on Windows makes.
#[test]
fn a_hook_script_goes_only_into_an_empty_folder() {
    let fixture = Fixture::new("network-hooks-folder");
    let folder = fixture.folder.join("own");
    assert!(fill_hooks_folder(&folder, "1").is_err(), "there is none");
    fs::create_dir(&folder).unwrap();
    fill_hooks_folder(&folder, "1").unwrap();
    // The second push of an operation.
    fill_hooks_folder(&folder, "1").unwrap();
    assert!(fill_hooks_folder(&folder, "2").is_err());
    assert_eq!(fs::read(folder.join("pre-push")).unwrap(), b"1");
    fs::write(folder.join("other"), "").unwrap();
    assert!(fill_hooks_folder(&folder, "1").is_err());
    #[cfg(unix)]
    {
        let empty = fixture.folder.join("empty");
        fs::create_dir(&empty).unwrap();
        let link = fixture.folder.join("link");
        std::os::unix::fs::symlink(&empty, &link).unwrap();
        assert!(fill_hooks_folder(&link, "1").is_err());
        assert!(!empty.join("pre-push").exists());
    }
}
