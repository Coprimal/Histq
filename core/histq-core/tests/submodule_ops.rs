//! The changes of submodules, with a real git. All remotes are folders beside the repository. Who gets a token is in
//! `network/tokens.rs`.

mod repository;

use std::cell::Cell;
use std::collections::BTreeMap;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};

use histq_core::base::paths::PathRules;
use histq_core::ops::discard;
use histq_core::ops::journal::Kind;
use histq_core::ops::journal::step::{Direction, step};
use histq_core::ops::network::Network;
use histq_core::ops::submodules::{
    self, AutoUpdate, Failure, Invalid, LeftAlone, Reason, Skipped, Update,
};
use histq_core::ops::{OpsError, Repo};
use histq_core::process::{CancelToken, GitCommand, GitError};
use histq_core::read::submodules::Links;

#[cfg(windows)]
use repository::short_path;
use repository::{Everything, Fixture, has_failed, link_folder, network, use_base};

type Done = Result<(), OpsError>;
type Updated = Result<Vec<Skipped>, OpsError>;
type Operation<'a> = &'a dyn Fn(&mut Repo, &Network) -> Done;

const BOTH: [Links; 2] = [Links::Inside, Links::Refuse];

/// Where there are links. On Windows git writes through a junction, so there they are always refused.
const WITH_LINKS: &[Links] = if cfg!(windows) {
    &[Links::Refuse]
} else {
    &BOTH
};

fn link_file(target: &Path, link: &Path) {
    #[cfg(unix)]
    let made = std::os::unix::fs::symlink(target, link);
    #[cfg(windows)]
    let made = std::os::windows::fs::symlink_file(target, link);
    made.expect("on Windows an administrator, or developer mode");
}

/// A repository with submodules. Its environment lets git clone from a folder, which it does not by itself.
struct Super {
    fixture: Fixture,
    network: Network,
}

/// What must stay as it is when something is refused.
#[derive(Debug, PartialEq)]
struct Everywhere {
    repository: Everything,
    config: String,
    modules: Vec<String>,
}

impl Super {
    fn new(name: &str) -> Self {
        let fixture = Fixture::new(name);
        fixture.commit("file", "1\n", "Add");
        let network = network(&fixture);
        let mut own = Self { fixture, network };
        own.set_config("protocol.file.allow", "always");
        own
    }

    fn with_links(name: &str, links: Links) -> Self {
        let mut own = Self::new(name);
        own.fixture.rules.links = links;
        own
    }

    /// Config of the user, for what goes to a remote.
    fn set_config(&mut self, key: &str, value: &str) {
        for (name, value) in [
            ("GIT_CONFIG_COUNT", "2"),
            ("GIT_CONFIG_KEY_1", key),
            ("GIT_CONFIG_VALUE_1", value),
        ] {
            self.network.base.insert(name.into(), value.into());
        }
        use_base(&mut self.network);
    }

    /// A repository beside this one with a commit.
    fn source(&self, name: &str) -> PathBuf {
        let folder = self.fixture.folder.join(name);
        let path = folder.to_str().unwrap();
        self.fixture.run(&["init", "-q", "-b", "main", path]);
        self.git(&folder, &["config", "core.autocrlf", "false"]);
        // As the usual servers.
        self.git(
            &folder,
            &["config", "uploadpack.allowAnySHA1InWant", "true"],
        );
        self.commit(&folder, "1\n");
        folder
    }

    /// Puts `text` into `file` of another repository, with a new commit. Gives its id.
    fn commit(&self, folder: &Path, text: &str) -> String {
        fs::write(folder.join("file"), text).unwrap();
        self.git(folder, &["add", "file"]);
        self.git(folder, &["commit", "-q", "-m", text.trim()]);
        self.head(folder)
    }

    fn git(&self, folder: &Path, args: &[&str]) -> String {
        let at = ["-C", folder.to_str().unwrap()];
        self.fixture.run(&[&at[..], args].concat())
    }

    fn try_git(&self, folder: &Path, args: &[&str]) -> Option<String> {
        let at = ["-C", folder.to_str().unwrap()];
        self.fixture.try_run(&[&at[..], args].concat())
    }

    fn head(&self, folder: &Path) -> String {
        self.git(folder, &["rev-parse", "HEAD"])
    }

    fn folder(&self, path: &str) -> PathBuf {
        self.fixture.repo.join(path)
    }

    fn modules(&self, name: &str) -> PathBuf {
        self.fixture.repo.join(".git/modules").join(name)
    }

    /// Adds `source` as `name` at `path` with git itself, detached, and commits that.
    fn add_as(&self, source: &Path, name: &str, path: &str) -> PathBuf {
        self.add_in(&self.fixture.repo, source, name, path)
    }

    fn add_in(&self, repo: &Path, source: &Path, name: &str, path: &str) -> PathBuf {
        // All of them lie side by side. On Windows an entry with a drive is refused.
        let source = &format!("../{}", source.file_name().unwrap().to_str().unwrap());
        let allowed = ["-c", "protocol.file.allow=always", "submodule", "add", "-q"];
        self.git(
            repo,
            &[&allowed[..], &["--name", name, "--", source, path]].concat(),
        );
        self.git(&repo.join(path), &["checkout", "-q", "--detach"]);
        self.git(repo, &["commit", "-q", "-m", &format!("Add {path}")]);
        repo.join(path)
    }

    fn add(&self, source: &Path, path: &str) -> PathBuf {
        self.add_as(source, path, path)
    }

    /// `submodule` with `args`, as a user runs it.
    fn submodule(&self, args: &[&str]) {
        let allowed = ["-c", "protocol.file.allow=always", "submodule"];
        self.fixture.run(&[&allowed[..], args].concat());
    }

    /// Commits `.gitmodules`, and nothing else that is not staged.
    fn commit_entries(&self) {
        self.fixture.run(&["add", ".gitmodules"]);
        self.fixture.run(&["commit", "-q", "-m", "Entries"]);
    }

    /// A commit that only this repository has, on a branch of its own.
    fn commit_here(&self, folder: &Path) -> String {
        let before = self.head(folder);
        let here = self.commit(folder, "here\n");
        self.git(folder, &["branch", "-f", "here", &here]);
        self.git(folder, &["checkout", "-q", "--detach", &before]);
        here
    }

    /// The submodules `A` at `a` and `B` at `b`. Gives a commit that only the second one has.
    fn add_two(&self, lib: &Path) -> String {
        self.add_as(lib, "A", "a");
        let second = self.add_as(lib, "B", "b");
        self.commit_here(&second)
    }

    /// Another commit can have the names the other way round, or only one of them.
    fn swap_names(&self, keeps_both: bool) {
        let file = ["config", "-f", ".gitmodules"];
        if keeps_both {
            self.fixture
                .run(&[&file[..], &["submodule.A.path", "b"]].concat());
        } else {
            self.fixture
                .run(&[&file[..], &["--remove-section", "submodule.A"]].concat());
        }
        self.fixture
            .run(&[&file[..], &["submodule.B.path", "a"]].concat());
        self.commit_entries();
    }

    /// `lib` is at `old` on `main` and at `new` on `other`. Both were checked out, so git left both folders, and the git
    /// folder names the wrong one now.
    fn move_and_back(&self, lib: &Path) {
        self.add_as(lib, "lib", "old");
        self.fixture.run(&["checkout", "-q", "-b", "other"]);
        self.fixture.run(&["mv", "old", "new"]);
        self.fixture.run(&["commit", "-q", "-m", "Move"]);
        for branch in ["main", "other"] {
            self.fixture.run(&["checkout", "-q", branch]);
            self.submodule(&["update", "-q"]);
        }
        self.fixture.run(&["checkout", "-q", "main"]);
        assert_eq!(self.work_tree(&self.modules("lib")), "../../../new");
    }

    /// As a pull does it with the submodule at `lib`: git leaves the old folder. The new one is checked out.
    fn move_to(&self, path: &str, lib: &Path) {
        self.fixture.run(&["rm", "-q", "--cached", "lib"]);
        self.fixture
            .run(&["config", "-f", ".gitmodules", "submodule.lib.path", path]);
        self.point(path, &self.head(lib));
        self.commit_entries();
        self.submodule(&["update", "-q"]);
        assert!(self.folder("lib/.git").exists() && self.folder(path).join(".git").exists());
    }

    /// Where `git_folder` says that its worktree is.
    fn work_tree(&self, git_folder: &Path) -> String {
        let mut value = String::new();
        // The last one counts.
        for file in ["config", "config.worktree"] {
            let file = git_folder.join(file);
            let args = ["config", "-f", file.to_str().unwrap(), "core.worktree"];
            value = self.fixture.try_run(&args).unwrap_or(value);
        }
        value
    }

    fn set_work_tree(&self, git_folder: &Path, value: &str) {
        let file = git_folder.join("config");
        let args = ["config", "-f", file.to_str().unwrap()];
        self.fixture
            .run(&[&args[..], &["core.worktree", value]].concat());
    }

    /// Whether the repository in `git_folder` can still read `commit`.
    fn has(&self, git_folder: &Path, commit: &str) -> bool {
        let here = ["--git-dir=.", "--work-tree=."];
        git_folder.is_dir()
            && self
                .try_git(
                    git_folder,
                    &[&here[..], &["cat-file", "-e", commit]].concat(),
                )
                .is_some()
    }

    /// Goes on in a new linked worktree of the repository, with its submodules.
    fn enter_worktree(&mut self) {
        let folder = self.fixture.folder.join("linked");
        let path = folder.to_str().unwrap();
        self.fixture
            .run(&["worktree", "add", "-q", "-b", "linked", path]);
        self.fixture.repo = folder;
        self.submodule(&["update", "-q", "--init"]);
    }

    /// Makes the index name `commit` for the submodule at `path`.
    fn point(&self, path: &str, commit: &str) {
        let entry = format!("160000,{commit},{path}");
        let args = ["update-index", "--add", "--cacheinfo", &entry];
        self.fixture.run(&args);
    }

    /// An entry that `git submodule add` would not write.
    fn write_entry(&self, name: &str, path: &str, url: &str) {
        for (variable, value) in [("path", path), ("url", url)] {
            let key = format!("submodule.{name}.{variable}");
            self.fixture
                .run(&["config", "-f", ".gitmodules", "--add", &key, value]);
        }
    }

    fn config(&self, key: &str) -> Option<String> {
        self.fixture.try_run(&["config", "--get", key])
    }

    fn run<T>(&self, work: impl FnOnce(&mut Repo, &Network) -> T) -> T {
        self.fixture.with(|repo| work(repo, &self.network))
    }

    fn update(&self, paths: &[&str]) -> Updated {
        self.run(|repo, network| submodules::update(repo, network, &request(paths)))
    }

    /// The verbs of the gits that `work` starts, with what `after` does once one has ended.
    fn verbs(
        &self,
        after: impl Fn(&str) + Send + Sync + 'static,
        work: impl FnOnce(&mut Repo, &Network) -> Done,
    ) -> (Done, Vec<String>) {
        let verbs = Arc::new(Mutex::new(Vec::new()));
        let after = Arc::new(after);
        let mut prepare = |git: &mut GitCommand| {
            let (verbs, after) = (Arc::clone(&verbs), Arc::clone(&after));
            git.on_finished = Some(Box::new(move |finished| {
                after(&finished.verb);
                verbs.lock().unwrap().push(finished.verb);
            }));
        };
        let result = self
            .fixture
            .with_prepared(&mut prepare, |repo| work(repo, &self.network));
        let verbs = verbs.lock().unwrap().clone();
        (result, verbs)
    }

    fn everywhere(&self) -> Everywhere {
        let mut modules = Vec::new();
        names_in(&self.fixture.repo.join(".git/modules"), "", &mut modules);
        // Git makes this one when somebody looks.
        modules.retain(|name| !name.ends_with("/index"));
        modules.sort_unstable();
        Everywhere {
            repository: self.fixture.everything(),
            config: self.fixture.run(&["config", "--local", "--list"]),
            modules,
        }
    }
}

fn names_in(folder: &Path, prefix: &str, names: &mut Vec<String>) {
    for entry in fs::read_dir(folder).into_iter().flatten() {
        let entry = entry.unwrap();
        let name = format!("{prefix}{}", entry.file_name().to_str().unwrap());
        if entry.file_type().unwrap().is_dir() {
            names_in(&entry.path(), &format!("{name}/"), names);
        }
        names.push(name);
    }
}

fn request(paths: &[&str]) -> Update {
    Update {
        paths: paths.iter().map(|&path| path.into()).collect(),
        initialize: true,
        recursive: true,
        restoring: false,
    }
}

/// As a discard asks for it.
fn restore(path: &str) -> Update {
    Update {
        initialize: false,
        recursive: false,
        restoring: true,
        ..request(&[path])
    }
}

fn failures(result: Updated) -> Vec<(String, String)> {
    let Err(OpsError::SubmodulesFailed { failures, .. }) = result else {
        panic!("{result:?}");
    };
    let failures = failures.into_iter();
    failures
        .map(|failure| (failure.path, failure.message))
        .collect()
}

fn failed(path: &str, message: &str) -> Updated {
    let (path, message) = (path.into(), message.into());
    Err(OpsError::SubmodulesFailed {
        failures: vec![Failure { path, message }],
        skipped: Vec::new(),
    })
}

fn not_own(path: &str) -> Updated {
    failed(
        path,
        &format!("{path} has no usable repository of its own."),
    )
}

fn invalid<T>(what: Invalid, value: &str) -> Result<T, OpsError> {
    let value = value.into();
    Err(OpsError::InvalidSubmodule { what, value })
}

// MARK: - Update

/// The commits of the index are checked out, level by level, from what is here and from what must come from the remote.
#[test]
fn an_update_clones_and_fetches_what_is_missing_on_every_level() {
    for links in BOTH {
        let own = Super::with_links("sub-levels", links);
        let (inner, lib) = (own.source("inner"), own.source("lib"));
        own.add_in(&lib, &inner, "inner", "deep/inner");
        let sub = own.add_as(&lib, "own name", "libs/lib");
        assert!(!sub.join("deep/inner/.git").exists());
        // A clone, one level down.
        assert_eq!(own.update(&[]), Ok(Vec::new()), "{links:?}");
        assert_eq!(own.head(&sub.join("deep/inner")), own.head(&inner));

        // Then fetches on both.
        let new_inner = own.commit(&inner, "2\n");
        let entry = format!("160000,{new_inner},deep/inner");
        own.git(&lib, &["update-index", "--cacheinfo", &entry]);
        let new = own.commit(&lib, "2\n");
        own.point("libs/lib", &new);
        let before = own.fixture.everything();
        assert_eq!(own.update(&["libs/lib"]), Ok(Vec::new()), "{links:?}");
        assert_eq!(own.head(&sub), new);
        assert_eq!(own.head(&sub.join("deep/inner")), new_inner);
        let after = own.fixture.everything();
        assert_eq!((after.head, after.index), (before.head, before.index));
        assert!(own.fixture.kinds().is_empty(), "recorded");
    }
}

/// Neither its side nor its merge base is what the user wants there.
#[test]
fn a_submodule_in_conflict_is_not_updated() {
    let own = Super::new("sub-conflict");
    let lib = own.source("lib");
    let old = own.head(&lib);
    let sub = own.add(&lib, "lib");
    let trees = ["2\n", "3\n", "4\n"].map(|text| {
        own.point("lib", &own.commit(&lib, text));
        own.fixture.run(&["write-tree"])
    });
    let [base, theirs, ours] = trees.each_ref().map(|tree| &**tree);
    own.fixture.run(&["read-tree", "-m", base, ours, theirs]);
    assert!(own.fixture.run(&["ls-files", "-u"]).contains("lib"));
    let before = own.everywhere();
    assert_eq!(own.update(&[]), Ok(Vec::new()));
    assert_eq!(own.update(&["lib"]), failed("lib", "No submodule at lib."));
    let recorded = BTreeMap::from([("lib".to_owned(), old.clone())]);
    let report = own.run(|repo, network| submodules::auto_update(repo, network, &recorded));
    assert_eq!(report, Ok(AutoUpdate::default()));
    assert_eq!(own.head(&sub), old);
    assert_eq!(own.everywhere(), before);
}

/// A server can still have a commit that no branch there has any more.
#[test]
fn a_commit_on_no_branch_is_fetched_by_its_id() {
    // By the name of the only remote, or else from `origin`.
    for others in [false, true] {
        let own = Super::new("sub-by-id");
        let lib = own.source("lib");
        let sub = own.add(&lib, "lib");
        let commit = own.commit(&lib, "2\n");
        own.git(&lib, &["reset", "-q", "--hard", "HEAD~1"]);
        own.point("lib", &commit);
        if others {
            own.git(&sub, &["remote", "add", "a", "https://a.histq.invalid/x"]);
        } else {
            own.git(&sub, &["remote", "rename", "origin", "only"]);
        }
        // Neither this nor the group may lead the fetch to the other remote.
        own.git(&sub, &["config", "fetch.all", "true"]);
        assert_eq!(own.update(&[]), Ok(Vec::new()), "{others}");
        assert_eq!(own.head(&sub), commit);
    }
}

/// One that wants something else than a checkout is named and stays, one that fails does not stop the others, and one
/// that nobody has initialized is left alone.
#[test]
fn an_update_goes_on_after_one_that_it_leaves_alone_or_that_fails() {
    for links in BOTH {
        let own = Super::with_links("sub-others", links);
        let lib = own.source("lib");
        let marker = own.fixture.folder.join("marker");
        let command = format!("!touch {}", marker.to_str().unwrap().replace('\\', "/"));
        let modes = ["merge", "none", "rebase", &command];
        let old = own.head(&lib);
        for (number, mode) in modes.into_iter().enumerate() {
            let path = format!("mode{number}");
            own.add(&lib, &path);
            // The config and the file both count. In the file git takes no command.
            let file: &[&str] = if number % 2 == 1 {
                &[]
            } else {
                &["-f", ".gitmodules"]
            };
            let key = format!("submodule.{path}.update");
            own.fixture
                .run(&[&["config"], file, &[&key, mode]].concat());
        }
        for path in ["lost", "plain", "unknown"] {
            own.add(&lib, path);
        }
        own.fixture.run(&["submodule", "deinit", "-q", "unknown"]);
        let new = own.commit(&lib, "2\n");
        for path in ["mode0", "mode1", "mode2", "mode3", "plain", "unknown"] {
            own.point(path, &new);
        }
        own.point("lost", &"1".repeat(40));

        let request = Update {
            initialize: false,
            ..request(&[])
        };
        let result = own.run(|repo, network| submodules::update(repo, network, &request));
        let Err(OpsError::SubmodulesFailed { failures, skipped }) = result else {
            panic!("{result:?}");
        };
        let failed: Vec<_> = failures.iter().map(|failure| &*failure.path).collect();
        assert_eq!(failed, ["lost"]);
        assert!(failures[0].message.contains(&"1".repeat(40)));
        let expected = modes.iter().enumerate().map(|(number, mode)| Skipped {
            path: format!("mode{number}"),
            mode: (*mode).into(),
        });
        assert_eq!(skipped, expected.collect::<Vec<_>>());
        assert_eq!(own.head(&own.folder("plain")), new);
        for path in ["lost", "mode0", "mode1", "mode2", "mode3"] {
            assert_eq!(own.head(&own.folder(path)), old, "{path}");
        }
        assert!(!own.folder("unknown/.git").exists());
        assert_eq!(own.config("submodule.unknown.url"), None);
        assert!(!marker.exists());
    }
}

/// A discard puts back what is there, whatever the update mode says, and names what it cannot put back.
#[test]
fn restoring_ignores_the_mode_and_names_one_that_is_not_initialized() {
    let own = Super::new("sub-restoring");
    let lib = own.source("lib");
    let sub = own.add(&lib, "lib");
    let old = own.head(&sub);
    own.fixture.run(&["config", "submodule.lib.update", "none"]);
    own.commit(&sub, "own\n");
    let run = || own.run(|repo, network| submodules::update(repo, network, &restore("lib")));
    assert_eq!(run(), Ok(Vec::new()));
    assert_eq!(own.head(&sub), old);

    own.fixture
        .run(&["config", "--remove-section", "submodule.lib"]);
    assert_eq!(run(), Ok(Vec::new()), "on the commit of the index");
    let moved = own.commit(&sub, "own\n");
    let message = "The submodule at lib is not initialized.";
    assert_eq!(run(), failed("lib", message));
    assert_eq!(own.head(&sub), moved);
}

/// The branch of the submodule keeps its commit, and a file with changes keeps them.
#[test]
fn an_update_loses_no_commit_and_no_change() {
    let own = Super::new("sub-changes");
    let lib = own.source("lib");
    let sub = own.add(&lib, "lib");
    own.git(&sub, &["checkout", "-q", "main"]);
    let mine = own.commit(&sub, "mine\n");
    let new = own.commit(&lib, "2\n");
    own.point("lib", &new);
    fs::write(sub.join("file"), "not committed\n").unwrap();
    let failures = failures(own.update(&[]));
    assert_eq!(failures.len(), 1);
    assert_eq!(own.head(&sub), mine);
    let text = fs::read_to_string(sub.join("file")).unwrap();
    assert_eq!(text, "not committed\n");

    own.git(&sub, &["checkout", "-q", "--", "file"]);
    assert_eq!(own.update(&[]), Ok(Vec::new()));
    assert_eq!(own.head(&sub), new);
    assert_eq!(own.git(&sub, &["rev-parse", "main"]), mine);
}

/// A deinit leaves the git folder behind, and somebody can delete the folder of the checkout altogether. No git runs in
/// the git folder then, because its `core.worktree` is not there.
#[test]
fn a_submodule_comes_back_from_its_git_folder() {
    for links in BOTH {
        for (is_gone, is_new) in [(false, false), (false, true), (true, false), (true, true)] {
            let own = Super::with_links("sub-back", links);
            let lib = own.source("lib");
            let sub = own.add(&lib, "libs/lib");
            if is_gone {
                fs::remove_dir_all(own.folder("libs")).unwrap();
            } else {
                own.fixture
                    .run(&["submodule", "deinit", "-q", "-f", "libs/lib"]);
            }
            // Then a fetch goes into that folder too.
            let commit = if is_new {
                own.commit(&lib, "2\n")
            } else {
                own.head(&lib)
            };
            own.point("libs/lib", &commit);
            assert_eq!(own.update(&[]), Ok(Vec::new()), "{is_gone} {is_new}");
            assert_eq!(own.head(&sub), commit);
            assert_eq!(own.git(&sub, &["status", "--porcelain"]), "");
        }
    }
}

/// Git forces the checkout when the folder has no repository yet.
#[test]
fn an_update_writes_over_no_file_where_nothing_is_checked_out() {
    for links in BOTH {
        let own = Super::with_links("sub-own-files", links);
        let sub = own.add(&own.source("lib"), "lib");
        own.fixture.run(&["submodule", "deinit", "-q", "-f", "lib"]);
        own.fixture.run(&["submodule", "init", "-q", "lib"]);
        fs::write(sub.join("file"), "mine\n").unwrap();
        let everywhere = own.everywhere();
        let not_empty = || failed("lib", "The folder lib is not empty.");
        assert_eq!(own.update(&[]), not_empty());
        let restored = own.run(|repo, network| submodules::update(repo, network, &restore("lib")));
        assert_eq!(restored, not_empty());
        assert_eq!(own.everywhere(), everywhere);

        // Nor over one that comes while git fetches. The Finder writes the other one wherever it looks.
        fs::remove_file(sub.join("file")).unwrap();
        fs::write(sub.join(".DS_Store"), "").unwrap();
        own.point("lib", &own.commit(&own.fixture.folder.join("lib"), "2\n"));
        let file = sub.join("file");
        let write = move |verb: &str| {
            if verb == "fetch" {
                fs::write(&file, "mine\n").unwrap();
            }
        };
        let (result, _) = own.verbs(write, |repo, network| {
            assert_eq!(
                submodules::update(repo, network, &request(&[])),
                not_empty()
            );
            Ok(())
        });
        assert_eq!(result, Ok(()));
        assert_eq!(fs::read_to_string(sub.join("file")).unwrap(), "mine\n");
        fs::remove_file(sub.join("file")).unwrap();
        assert_eq!(own.update(&[]), Ok(Vec::new()));
        assert_eq!(fs::read_to_string(sub.join("file")).unwrap(), "2\n");
    }
}

/// Git reads the place of a git folder from the config then, and nobody has looked at what is there.
#[test]
fn a_git_folder_that_the_config_places_is_not_supported() {
    let what = "submodules whose git folder the config places (submodule.<name>.gitdir or \
                extensions.submodulePathConfig)";
    let refused = || Err(OpsError::Unsupported(what.into()));
    for key in ["submodule.lib.gitdir", "extensions.submodulePathConfig"] {
        let own = Super::new("sub-gitdir");
        let lib = own.source("lib");
        own.add(&lib, "lib");
        own.point("lib", &own.commit(&lib, "2\n"));
        if key.starts_with("ext") {
            own.fixture
                .run(&["config", "core.repositoryformatversion", "1"]);
        }
        own.fixture.run(&["config", key, "true"]);
        if own.fixture.try_run(&["rev-parse", "HEAD"]).is_none() {
            // A git that does not know it opens no such repository.
            continue;
        }
        let everywhere = own.everywhere();
        let message = format!("Histq does not support {what}.");
        let (result, mut verbs) = own.verbs(
            |_| (),
            |repo, network| {
                let result = submodules::update(repo, network, &request(&[]));
                assert_eq!(result, failed("lib", &message), "{key}");
                submodules::remove(repo, "lib", true)
            },
        );
        assert_eq!(result, refused(), "{key}");
        verbs.retain(|verb| ["submodule", "fetch", "rm"].contains(&&**verb));
        assert_eq!(verbs, [""; 0], "{key}");
        let path = if key.starts_with("ext") { "new" } else { "lib" };
        let added =
            own.run(|repo, network| submodules::add(repo, network, "../lib", path, None, false));
        assert_eq!(added, refused(), "{key}");
        assert_eq!(own.everywhere(), everywhere, "{key}");
    }
}

/// The git folder is that of both branches, and names the folder of the checkout on the other one.
#[test]
fn a_submodule_that_moved_between_branches_is_updated() {
    for links in BOTH {
        for (is_left, is_new) in [(false, false), (false, true), (true, true)] {
            let own = Super::with_links("sub-moved", links);
            let lib = own.source("lib");
            own.add_as(&lib, "lib", "old/sub");
            own.fixture.run(&["checkout", "-q", "-b", "other"]);
            fs::create_dir(own.folder("new")).unwrap();
            own.fixture.run(&["mv", "old/sub", "new/sub"]);
            own.fixture.run(&["commit", "-q", "-m", "Move"]);
            // Git leaves the checkout there.
            own.fixture.run(&["checkout", "-q", "main"]);
            if !is_left {
                fs::remove_dir_all(own.folder("new")).unwrap();
            }
            let commit = if is_new {
                own.commit(&lib, "2\n")
            } else {
                own.head(&lib)
            };
            own.point("old/sub", &commit);
            assert_eq!(own.update(&[]), Ok(Vec::new()), "{is_left} {is_new}");
            let sub = own.folder("old/sub");
            assert_eq!(own.head(&sub), commit);
            assert_eq!(own.git(&sub, &["status", "--porcelain"]), "");
        }
    }
}

/// The `core.worktree` of a git folder names one place, and a submodule can have been at several. Git itself corrects it
/// in an update, and no command works in the submodule before that.
#[test]
fn a_submodule_that_moved_back_is_the_same_one() {
    struct Moved {
        path: &'static str,
        git_folder: PathBuf,
        /// As git writes it.
        work_tree: &'static str,
    }
    type Setup<'a> = &'a dyn Fn(&mut Super, &Path) -> Moved;
    let back = |own: &Super| Moved {
        path: "old",
        git_folder: own.modules("lib"),
        work_tree: "../../../old",
    };
    let states: [(&str, Setup); 5] = [
        ("both folders", &|own, lib| {
            own.move_and_back(lib);
            back(own)
        }),
        ("the other folder is gone", &|own, lib| {
            own.move_and_back(lib);
            fs::remove_dir_all(own.folder("new")).unwrap();
            back(own)
        }),
        ("a config of the worktree", &|own, lib| {
            own.move_and_back(lib);
            let sub = own.folder("new");
            own.git(&sub, &["config", "extensions.worktreeConfig", "true"]);
            own.git(&sub, &["config", "--unset", "core.worktree"]);
            own.git(
                &sub,
                &["config", "--worktree", "core.worktree", "../../../new"],
            );
            back(own)
        }),
        ("in a linked worktree", &|own, lib| {
            own.add(lib, "lib");
            own.enter_worktree();
            let git_folder = own.fixture.folder.join("repo/.git/worktrees/linked");
            let git_folder = git_folder.join("modules/lib");
            let work_tree = "../../../../../../linked/lib";
            assert_eq!(own.work_tree(&git_folder), work_tree);
            own.set_work_tree(&git_folder, "../../../../../../linked/gone");
            Moved {
                path: "lib",
                git_folder,
                work_tree,
            }
        }),
        ("nested", &|own, lib| {
            let outer = own.source("outer");
            own.add_in(&outer, lib, "in", "in");
            own.add_as(&outer, "outer", "d/outer");
            assert_eq!(own.update(&[]), Ok(Vec::new()));
            let git_folder = own.modules("outer/modules/in");
            let work_tree = "../../../../../d/outer/in";
            assert_eq!(own.work_tree(&git_folder), work_tree);
            own.set_work_tree(&git_folder, "../../../../../gone/in");
            Moved {
                path: "d/outer/in",
                git_folder,
                work_tree,
            }
        }),
    ];
    let url = "https://git.histq.invalid/lib";
    type Run<'a> = &'a dyn Fn(&Super, &str, &BTreeMap<String, String>) -> Done;
    // Which take the path of a nested one, and which move the commit.
    let operations: [(&str, bool, bool, Run); 6] = [
        ("update", true, true, &|own, _, _| {
            own.update(&[]).map(|skipped| assert_eq!(skipped, []))
        }),
        ("restore", false, true, &|own, path, _| {
            let restored =
                own.run(|repo, network| submodules::update(repo, network, &restore(path)));
            restored.map(|skipped| assert_eq!(skipped, []))
        }),
        ("auto update", false, true, &|own, path, before| {
            let done = own.run(|repo, network| submodules::auto_update(repo, network, before))?;
            let updated = vec![path.to_owned()];
            let expected = AutoUpdate {
                updated,
                ..AutoUpdate::default()
            };
            // For the list of what is wrong.
            (done == expected)
                .then_some(())
                .ok_or(OpsError::NoOperation)
        }),
        ("sync", true, false, &|own, _, _| {
            own.run(|repo, _| submodules::sync(repo, &[]))
        }),
        ("set url", false, false, &|own, path, _| {
            own.run(|repo, _| submodules::set_url(repo, path, url))
        }),
        ("remove", false, false, &|own, path, _| {
            own.run(|repo, _| submodules::remove(repo, path, false))
        }),
    ];
    let mut wrong = Vec::new();
    for links in BOTH {
        for (state, setup) in states {
            for (name, goes_in, moves, operation) in operations {
                let mut own = Super::with_links("sub-back-again", links);
                let lib = own.source("lib");
                let moved = setup(&mut own, &lib);
                let is_nested = state == "nested";
                if is_nested && !goes_in {
                    continue;
                }
                let old = own.head(&lib);
                let moves = moves && !is_nested;
                let commit = if moves {
                    own.commit(&lib, "2\n")
                } else {
                    old.clone()
                };
                if moves {
                    own.point(moved.path, &commit);
                }
                let before = BTreeMap::from([(moved.path.to_owned(), old)]);
                let result = operation(&own, moved.path, &before);
                let sub = own.folder(moved.path);
                let is_right = result.is_ok()
                    && if name == "remove" {
                        !sub.exists()
                    } else {
                        own.work_tree(&moved.git_folder) == moved.work_tree
                            && own.try_git(&sub, &["rev-parse", "HEAD"]) == Some(commit)
                    };
                if !is_right {
                    let now = own.work_tree(&moved.git_folder);
                    wrong.push(format!("{name}, {state}, {links:?}: {result:?} {now:?}"));
                }
            }
        }
    }
    assert!(wrong.is_empty(), "{}", wrong.join("\n"));

    // Two that the index has: nobody can say whose it is.
    let own = Super::new("sub-back-both");
    let lib = own.source("lib");
    own.move_and_back(&lib);
    own.point("new", &own.head(&lib));
    let everywhere = own.everywhere();
    assert_eq!(own.update(&["old"]), not_own("old"));
    let result = own.run(|repo, _| submodules::set_url(repo, "old", url));
    assert_eq!(result, invalid(Invalid::NotOwnRepository, "old"));
    assert_eq!(own.everywhere(), everywhere);
    assert_eq!(own.work_tree(&own.modules("lib")), "../../../new");
}

/// Git writes the names that the disk has, whatever the caller opened the repository by.
#[test]
fn a_repository_opened_by_another_name_keeps_its_submodules_apart() {
    fn in_capitals(folder: &Path) -> Option<PathBuf> {
        let name = folder.file_name()?.to_str()?.to_uppercase();
        let folder = folder.with_file_name(name);
        if !folder.exists() {
            eprintln!("SKIPPED: the disk of {folder:?} tells case apart");
            return None;
        }
        Some(folder)
    }
    type Name = fn(&Path) -> Option<PathBuf>;
    let names: &[Name] = &[
        in_capitals,
        #[cfg(windows)]
        short_path,
    ];
    for (name, links) in names
        .iter()
        .flat_map(|name| BOTH.map(|links| (name, links)))
    {
        let new = || {
            let mut own = Super::with_links("sub-named", links);
            own.fixture.folder = name(&own.fixture.folder)?;
            own.fixture.repo = own.fixture.folder.join("repo");
            Some(own)
        };
        let Some(own) = new() else {
            continue;
        };
        // Its own checkout is nobody else's.
        own.add(&own.source("lib"), "lib");
        assert_eq!(
            own.run(|repo, _| submodules::remove(repo, "lib", false)),
            Ok(())
        );
        assert!(!own.modules("lib").exists() && !own.folder("lib").exists());

        // That of another one is, also when it is gone.
        for is_there in [true, false] {
            let own = new().unwrap();
            let commit = own.add_two(&own.source("lib"));
            own.submodule(&["deinit", "-q", "a"]);
            own.swap_names(false);
            if !is_there {
                fs::remove_dir_all(own.folder("b")).unwrap();
            }
            assert_eq!(
                own.run(|repo, _| submodules::remove(repo, "a", false)),
                Ok(())
            );
            assert!(own.has(&own.modules("B"), &commit), "{is_there}");
        }

        let own = new().unwrap();
        own.move_and_back(&own.source("lib"));
        assert_eq!(own.run(|repo, _| submodules::sync(repo, &[])), Ok(()));
        assert_eq!(own.work_tree(&own.modules("lib")), "../../../old");
    }
}

/// Else the commit of `a` would be the `HEAD` of `b` too, and its files would lie in the folder of `a`.
#[test]
fn an_update_takes_no_git_folder_of_another_checkout() {
    type Setup<'a> = &'a dyn Fn(&Super, &Path);
    let mass = "ma\u{17F}s";
    let odd = "b\u{2028}c";
    let states: [(&str, [&str; 3], Setup); 4] = [
        ("swapped", ["a", "B", "b"], &|own, lib| {
            own.add_two(lib);
            own.submodule(&["deinit", "-q", "a"]);
            own.swap_names(true);
        }),
        ("dropped", ["a", "B", "b"], &|own, lib| {
            own.add_two(lib);
            own.submodule(&["deinit", "-q", "a"]);
            own.swap_names(false);
        }),
        ("a path with two lines", ["a", "B", odd], &|own, lib| {
            own.add_as(lib, "A", "a");
            own.add_as(lib, "B", odd);
            own.submodule(&["deinit", "-q", "a"]);
            own.swap_names(false);
        }),
        ("another spelling", ["two", mass, "one"], &|own, lib| {
            own.add_as(lib, "mass", "one");
            own.write_entry(mass, "two", "../lib");
            own.point("two", &own.head(lib));
            own.commit_entries();
            own.submodule(&["init", "-q", "two"]);
        }),
    ];
    let mut wrong = Vec::new();
    for links in BOTH {
        for (state, [path, name, other], setup) in states {
            let own = Super::with_links("sub-taken", links);
            let lib = own.source("lib");
            setup(&own, &lib);
            // Not every disk takes both names for one.
            let is_there = own.modules(name).exists();
            assert!(is_there || !cfg!(target_os = "macos"), "{state}");
            if !is_there {
                continue;
            }
            // It is at another commit than the one that `path` is to have.
            let checkout = own.folder(other);
            let head = own.commit(&checkout, "there\n");
            let everywhere = own.everywhere();
            let shown = other.replace('\u{2028}', "\u{FFFD}");
            let message = format!(
                "The git folder \"modules/{name}\" is in use by {shown}, so {path} was not checked out."
            );
            let restored =
                own.run(|repo, network| submodules::update(repo, network, &restore(path)));
            for result in [own.update(&[path]), restored] {
                if result != failed(path, &message) {
                    wrong.push(format!("{state}, {links:?}: {result:?}"));
                }
            }
            if own.try_git(&checkout, &["rev-parse", "HEAD"]).as_ref() != Some(&head) {
                wrong.push(format!("{state}, {links:?}: {other} is at another commit"));
            }
            if own.everywhere() != everywhere {
                wrong.push(format!("{state}, {links:?}: something changed"));
            }
        }
    }
    assert!(wrong.is_empty(), "{}", wrong.join("\n"));
}

/// Git says nothing about one that is not active, and ends with 0.
#[test]
fn an_update_that_git_skips_is_a_failure() {
    let own = Super::new("sub-inactive");
    let lib = own.source("lib");
    let sub = own.add(&lib, "lib");
    let old = own.head(&sub);
    let new = own.commit(&lib, "2\n");
    own.point("lib", &new);
    // A line separator ends the line for some.
    let path = "ne\u{2028}w";
    own.write_entry("new", path, "../lib");
    own.point(path, &old);
    own.fixture.run(&["submodule", "init", "-q", path]);
    for name in ["lib", "new"] {
        own.fixture
            .run(&["config", &format!("submodule.{name}.active"), "false"]);
    }
    // An init makes it active again.
    let request = Update {
        initialize: false,
        ..request(&[])
    };
    let result = own.run(|repo, network| submodules::update(repo, network, &request));
    let failures = failures(result);
    let paths: Vec<_> = failures.iter().map(|(path, _)| &**path).collect();
    assert_eq!(paths, ["lib", path]);
    for (path, message) in failures {
        let shown = path.replace('\u{2028}', "\u{FFFD}");
        let start = |id: &str| format!("git did not check out {id} in {shown}. ");
        let is_named = message.starts_with(&start(&old)) || message.starts_with(&start(&new));
        assert!(is_named, "{message:?}");
    }
    assert_eq!(own.head(&sub), old);
}

/// Else a fetch or a checkout for the submodule would change the repository around it, with the token for that one.
#[test]
fn a_submodule_without_a_repository_of_its_own_is_refused() {
    // Git splits the ceiling at the colon, and then looks above it.
    let folder = if cfg!(unix) { "sub-own:x" } else { "sub-own" };
    let empty = |folder: &Path| {
        fs::remove_dir_all(folder).unwrap();
        fs::create_dir(folder).unwrap();
    };
    let git_file = |own: &Super, text: &str| fs::write(own.folder("lib/.git"), text).unwrap();
    type Breaks<'a> = &'a dyn Fn(&Super);
    let rows: [(&str, Breaks); 5] = [
        // Its own check lets this pass: the submodule is the top of the work tree there.
        ("around", &|own| git_file(own, "gitdir: ../.git\n")),
        ("around, in another way", &|own| {
            git_file(own, "gitdir: ../lib/../.git/../.git\n");
        }),
        ("another submodule", &|own| {
            git_file(own, "gitdir: ../.git/modules/other\n");
        }),
        ("an empty folder", &|own| {
            fs::remove_file(own.folder("lib/.git")).unwrap();
            fs::create_dir(own.folder("lib/.git")).unwrap();
        }),
        ("an empty git folder", &|own| {
            empty(&own.folder("lib"));
            empty(&own.modules("lib"));
        }),
    ];
    for links in BOTH {
        for (name, breaks) in rows {
            let own = Super::with_links(folder, links);
            let lib = own.source("lib");
            own.fixture
                .run(&["remote", "add", "origin", lib.to_str().unwrap()]);
            own.add(&lib, "other");
            own.add(&lib, "lib");
            let before = [("lib".to_owned(), own.head(&lib))];
            let new = own.commit(&lib, "2\n");
            own.point("lib", &new);
            breaks(&own);
            let everywhere = own.everywhere();
            if cfg!(unix) || !name.contains("empty") {
                assert_eq!(own.update(&["lib"]), not_own("lib"), "{name}");
            } else {
                assert_eq!(failures(own.update(&["lib"])).len(), 1, "{name}");
            }
            let restored =
                own.run(|repo, network| submodules::update(repo, network, &restore("lib")));
            assert_eq!(failures(restored).len(), 1, "{name}");
            let auto = own.run(|repo, network| {
                submodules::auto_update(repo, network, &before.clone().into())
            });
            let auto = auto.unwrap();
            assert_eq!((auto.updated, auto.skipped), (vec![], vec![]), "{name}");
            let failed: Vec<_> = auto.failed.iter().map(|failure| &*failure.path).collect();
            // Without a repository in its `.git` it is not checked out.
            let is_there = !name.contains("empty");
            assert_eq!(failed == ["lib"], is_there, "{name}: {failed:?}");
            assert_eq!(own.everywhere(), everywhere, "{name}");
            assert!(!own.fixture.repo.join(".git/FETCH_HEAD").exists());
        }
    }
}

/// The URL of a submodule is no choice of the user, also when the host says that others are.
#[test]
fn git_uses_no_protocol_for_a_submodule_that_only_a_user_may_use() {
    let mut own = Super::new("sub-protocol");
    own.set_config("core.pager", "cat");
    assert!(own.fixture.rules.protocol_from_user);
    let lib = own.source("lib");
    let sub = own.add(&lib, "lib");
    let old = own.head(&sub);
    let new = own.commit(&lib, "2\n");
    own.point("lib", &new);
    own.write_entry("new", "new", "../lib");
    own.point("new", &new);
    let url = format!("file://{}", lib.to_str().unwrap().replace('\\', "/"));
    own.git(&sub, &["remote", "set-url", "origin", &url]);

    let refused = failures(own.update(&[]));
    for (path, message) in &refused {
        assert!(message.contains("transport 'file' not allowed"), "{path}");
    }
    assert_eq!(refused.len(), 2);
    assert_eq!(own.head(&sub), old);
    assert!(!own.modules("new/HEAD").exists());
}

/// Whatever git is running then: each submodule is on its old or on its new commit, nothing else has moved, and the
/// next update does the rest.
#[test]
fn an_update_can_be_cancelled_at_every_git() {
    let mut cancelled = 0;
    for last in 1.. {
        let mut own = Super::new("sub-cancel");
        let lib = own.source("lib");
        let sub = own.add(&lib, "lib");
        let old = own.head(&sub);
        let new = own.commit(&lib, "2\n");
        own.point("lib", &new);
        own.write_entry("second", "second", "../lib");
        own.point("second", &new);
        let before = own.fixture.everything();

        let gits = Cell::new(0);
        let mut prepare = |git: &mut GitCommand| {
            gits.set(gits.get() + 1);
            if gits.get() == last {
                let cancel = own.fixture.cancel.clone();
                // Not before it: then a write has begun, or is done.
                git.on_started = Some(Box::new(move |_| {
                    cancel.cancel();
                    Ok(())
                }));
            }
        };
        let result = own.fixture.with_prepared(&mut prepare, |repo| {
            submodules::update(repo, &own.network, &request(&[]))
        });
        if gits.get() < last {
            assert_eq!(result, Ok(Vec::new()));
            break;
        }
        assert_eq!(result, Err(GitError::Cancelled.into()), "{last}");
        assert_eq!(gits.get(), last, "another git was started");
        cancelled += 1;
        let after = own.fixture.everything();
        assert_eq!((after.head, after.refs), (before.head, before.refs));
        assert_eq!((after.index, after.stashes), (before.index, before.stashes));
        assert!([&old, &new].contains(&&own.head(&sub)), "{last}");
        assert!(own.fixture.kinds().is_empty());

        own.fixture.cancel = CancelToken::new();
        let again = own.update(&[]);
        if again.is_ok() {
            assert_eq!(own.head(&sub), new, "{last}");
            assert_eq!(own.head(&own.folder("second")), new, "{last}");
            continue;
        }
        // A git that is killed can leave its lock, or the folder of a clone that has no repository yet. No more.
        for (path, message) in failures(again) {
            let is_half = path == "second" && message.contains("no usable repository of its own");
            assert!(
                is_half || message.contains("index.lock"),
                "{last} {path}: {message}"
            );
        }
    }
    assert!(cancelled > 20, "{cancelled}");
}

// MARK: - What a repository can bring along

/// A second value of a name counts for some gits, so each one is looked at.
#[test]
fn a_hostile_url_never_reaches_git() {
    for links in BOTH {
        let own = Super::with_links("sub-urls", links);
        let lib = own.source("lib");
        let head = own.head(&lib);
        let marker = own.fixture.folder.join("marker");
        let ran = marker.to_str().unwrap().replace('\\', "/");
        let hostile = [
            format!("ext::sh -c touch% {ran}"),
            format!("ssh://-oProxyCommand=touch$IFS{ran}/x"),
            format!("-u{ran}"),
            "--upload-pack=x".into(),
        ];
        let message = |url: &str| {
            format!(
                "\"{url}\" is not a submodule URL Histq accepts (https, ssh or a relative path)."
            )
        };
        own.write_entry("good", "good", "../lib");
        own.point("good", &head);
        for (number, url) in hostile.iter().enumerate() {
            let path = format!("x{number}");
            own.write_entry(&path, &path, url);
            own.point(&path, &head);
        }
        own.write_entry("twice", "twice", "../lib");
        let twice = ["config", "-f", ".gitmodules", "--add"];
        own.fixture
            .run(&[&twice[..], &["submodule.twice.url", &hostile[0]]].concat());
        own.point("twice", &head);

        // Before an init.
        let result = failures(own.update(&[]));
        let urls = [
            &hostile[0],
            &hostile[0],
            &hostile[1],
            &hostile[2],
            &hostile[3],
        ];
        let paths = ["twice", "x0", "x1", "x2", "x3"];
        let expected = paths.into_iter().zip(urls);
        let mut result: Vec<_> = result;
        result.sort();
        let expected: Vec<_> = expected
            .map(|(path, url)| (path.to_owned(), message(url)))
            .collect();
        assert_eq!(result, expected);
        for path in paths {
            let key = format!("submodule.{path}.url");
            assert_eq!(own.config(&key), None, "{path}");
            assert!(!own.modules(path).exists() && !own.folder(path).join(".git").exists());
        }
        let good = own.folder("good");
        assert_eq!(own.head(&good), head);

        // Before a sync: of all, and of this one.
        let known = own.config("submodule.good.url");
        own.fixture.run(&[
            "config",
            "-f",
            ".gitmodules",
            "submodule.good.url",
            &hostile[1],
        ]);
        for paths in [vec![], vec!["good".to_owned()]] {
            let result = own.run(|repo, _| submodules::sync(repo, &paths));
            assert_eq!(result, invalid(Invalid::Url, &hostile[1]));
        }
        assert_eq!(own.config("submodule.good.url"), known);

        // Before a fetch, and before a clone of one that is in the config already.
        let new = own.commit(&lib, "2\n");
        own.point("good", &new);
        own.git(&good, &["config", "remote.origin.url", &hostile[0]]);
        own.fixture
            .run(&["config", "submodule.x0.url", &hostile[0]]);
        let (_, verbs) = own.verbs(
            |_| (),
            |repo, network| {
                let result = submodules::update(repo, network, &request(&["good", "x0"]));
                let expected = ["good", "x0"].map(|path| (path.into(), message(&hostile[0])));
                assert_eq!(failures(result), expected);
                Ok(())
            },
        );
        assert!(!verbs.contains(&"fetch".into()), "{verbs:?}");
        assert_eq!(own.head(&good), head);
        assert!(!marker.exists());
    }
}

/// Windows would sign in to that server, or read that drive.
#[test]
fn a_url_on_a_server_or_a_drive_never_reaches_git_on_windows() {
    for url in [
        "//host.invalid/share/lib",
        r"\\host.invalid\share\lib",
        "file://host.invalid/share/lib",
        "C:/lib",
    ] {
        let mut own = Super::with_links("sub-windows", Links::Refuse);
        own.fixture.rules.path = PathRules::Windows;
        let head = own.head(&own.source("lib"));
        own.write_entry("lib", "lib", url);
        own.point("lib", &head);
        let refused = own.run(|repo, _| submodules::sync(repo, &[]));
        assert_eq!(refused, invalid(Invalid::Url, url));
        let (_, verbs) = own.verbs(
            |_| (),
            |repo, network| {
                let result = submodules::update(repo, network, &request(&[]));
                assert_eq!(failures(result).len(), 1, "{url}");
                Ok(())
            },
        );
        assert!(!verbs.contains(&"submodule".into()), "{verbs:?}");
        assert_eq!(own.config("submodule.lib.url"), None);
    }

    // Git itself writes such a one for a relative URL when the remote is there.
    let mut own = Super::with_links("sub-windows", Links::Refuse);
    own.fixture.rules.path = PathRules::Windows;
    let head = own.head(&own.source("lib"));
    let origin = "//host.invalid/share/repo";
    own.fixture.run(&["remote", "add", "origin", origin]);
    own.write_entry("lib", "lib", "../lib");
    own.point("lib", &head);
    let refused = failures(own.update(&[]));
    assert!(
        refused[0]
            .1
            .starts_with("\"//host.invalid/share/lib\" is not"),
        "{refused:?}"
    );
    assert!(!own.modules("lib").exists());
}

/// What the user gives is refused before any git, and a path that `.gitmodules` should not have is no submodule.
#[test]
fn a_hostile_path_or_name_never_reaches_a_folder() {
    for links in BOTH {
        let own = Super::with_links("sub-names", links);
        let lib = own.source("lib");
        let head = own.head(&lib);
        for (number, path) in ["../out", ".git/x", "/out", "a/../../out"]
            .iter()
            .enumerate()
        {
            own.write_entry(&format!("p{number}"), path, "../lib");
        }
        // Nobody could say which of the two git takes.
        own.write_entry("one", "same", "../lib");
        own.write_entry("two", "same", "../lib");
        own.point("same", &head);
        own.point("no-entry", &head);
        let everywhere = own.everywhere();
        assert_eq!(own.update(&[]), Ok(Vec::new()));
        for path in ["same", "no-entry"] {
            assert_eq!(
                own.update(&[path]),
                failed(path, &format!("No submodule at {path}."))
            );
            let result = own.run(|repo, _| submodules::remove(repo, path, true));
            assert_eq!(result, invalid(Invalid::NotASubmodule, path));
        }
        for path in ["../out", ".git/x", "/out", "-x", ""] {
            let path_of = |path: &str| vec![path.to_owned()];
            let refused = |operation: Operation| {
                let result = own.verbs(|_| (), operation);
                assert_eq!(result, (invalid(Invalid::Path, path), vec![]), "{path}");
            };
            refused(&|repo, network| {
                submodules::update(repo, network, &request(&[path])).map(drop)
            });
            refused(&|repo, _| submodules::sync(repo, &path_of(path)));
            refused(&|repo, _| submodules::remove(repo, path, true));
            refused(&|repo, _| submodules::set_url(repo, path, "../lib"));
            refused(&|repo, _| submodules::set_branch(repo, path, None));
            refused(&|repo, network| submodules::add(repo, network, "../lib", path, None, false));
        }

        // The name says where the git folder goes.
        for (number, name) in ["../../out", "a/../../../out", "x/.."].iter().enumerate() {
            let path = format!("n{number}");
            own.write_entry(name, &path, "../lib");
            own.point(&path, &head);
            own.fixture
                .run(&["config", &format!("submodule.{name}.url"), "../lib"]);
            let message = format!("The submodule name \"{name}\" is not safe to use.");
            // An init would fail before, since git ignores such a name.
            let request = Update {
                initialize: false,
                ..request(&[&path])
            };
            let result = own.run(|repo, network| submodules::update(repo, network, &request));
            assert_eq!(result, failed(&path, &message));
            let result = own.run(|repo, _| submodules::remove(repo, &path, true));
            assert_eq!(result, invalid(Invalid::Name, name));
        }
        assert_eq!(own.everywhere().modules, everywhere.modules);
        assert!(!own.fixture.folder.join("out").exists());
        assert!(!own.fixture.repo.join("out").exists());
    }
}

/// Git would run in the folder that the link leads to, or write there.
#[test]
fn a_link_on_the_way_or_in_a_submodule_is_refused() {
    // What becomes a link, how the error names it, and whether that is fine where links may stay inside.
    for (link, named, leaves) in [
        ("libs", "libs/sub", true),
        ("libs/sub", "libs/sub", true),
        ("libs/sub/deep", "libs/sub/deep", false),
        ("libs/sub/.git", "libs/sub/.git", false),
    ] {
        for &links in WITH_LINKS {
            let own = Super::with_links("sub-links", links);
            let lib = own.source("lib");
            fs::create_dir(lib.join("deep")).unwrap();
            fs::write(lib.join("deep/file"), "1\n").unwrap();
            own.git(&lib, &["add", "-A"]);
            own.commit(&lib, "1b\n");
            let sub = own.add(&lib, "libs/sub");
            let new = own.commit(&lib, "2\n");
            own.point("libs/sub", &new);
            // It is here already, so that the update only has to write.
            own.git(&sub, &["fetch", "-q"]);
            let outside = own.fixture.folder.join("outside");
            fs::rename(own.folder(link), &outside).unwrap();
            link_folder(&outside, &own.folder(link));
            let everywhere = own.everywhere();
            let refused = OpsError::PathInsideLink(named.into());

            if links == Links::Refuse {
                let operations: [Operation; 5] = [
                    &|repo, network| submodules::update(repo, network, &request(&[])).map(drop),
                    &|repo, _| submodules::remove(repo, "libs/sub", false),
                    &|repo, _| submodules::remove(repo, "libs/sub", true),
                    &|repo, _| submodules::sync(repo, &[]),
                    &|repo, _| submodules::set_url(repo, "libs/sub", "../other"),
                ];
                for (number, operation) in operations.into_iter().enumerate() {
                    let (result, mut verbs) = own.verbs(|_| (), operation);
                    assert_eq!(result, Err(refused.clone()), "{link}");
                    if number == 0 {
                        // The init, which only writes the config.
                        verbs.retain(|verb| verb != "submodule");
                    }
                    let writes = ["submodule", "rm", "fetch"].map(String::from);
                    assert!(!verbs.iter().any(|verb| writes.contains(verb)), "{link}");
                }
            } else if leaves {
                let failures = failures(own.update(&[]));
                assert_eq!(failures.len(), 1, "{link}");
                assert!(failures[0].1.contains("could lead outside the repository"));
            } else {
                // Git looks for links itself where it writes a file, and this one is not in the way.
                continue;
            }
            assert_eq!(own.everywhere(), everywhere, "{link}");
            assert!(sub.join("file").exists(), "{link}");
        }
    }
}

/// `add` writes the folder of the submodule and `.gitmodules`, and other operations write the latter too.
#[test]
fn nothing_is_written_through_a_link_outside_of_a_submodule() {
    for &links in WITH_LINKS {
        let own = Super::with_links("sub-write-links", links);
        let lib = own.source("lib");
        own.fixture
            .run(&["remote", "add", "origin", lib.to_str().unwrap()]);
        own.add(&lib, "sub");
        let outside = own.fixture.folder.join("outside");
        fs::create_dir(&outside).unwrap();
        link_folder(&outside, &own.folder("linked"));
        let (result, verbs) = own.verbs(
            |_| (),
            |repo, network| submodules::add(repo, network, "../lib", "linked/sub", None, true),
        );
        let refused = OpsError::PathInsideLink("linked/sub".into());
        assert_eq!((result, verbs), (Err(refused), vec![]));
        assert_eq!(fs::read_dir(&outside).unwrap().count(), 0);

        let file = outside.join("gitmodules");
        fs::rename(own.folder(".gitmodules"), &file).unwrap();
        link_file(&file, &own.folder(".gitmodules"));
        let text = fs::read(&file).unwrap();
        let operations: [Operation; 4] = [
            &|repo, network| submodules::add(repo, network, "../lib", "new", None, true),
            &|repo, _| submodules::set_url(repo, "sub", "../other"),
            &|repo, _| submodules::set_branch(repo, "sub", Some("main")),
            &|repo, _| submodules::remove(repo, "sub", true),
        ];
        for operation in operations {
            let refused = OpsError::PathInsideLink(".gitmodules".into());
            assert_eq!(own.run(operation), Err(refused));
        }
        assert_eq!(fs::read(&file).unwrap(), text);
        assert!(own.folder("sub/file").exists());
    }
}

/// Git writes the new repository there.
#[test]
fn a_modules_folder_that_leads_out_of_the_git_folder_is_refused() {
    for &links in WITH_LINKS {
        let own = Super::with_links("sub-modules-link", links);
        let lib = own.source("lib");
        own.write_entry("lib", "lib", "../lib");
        own.point("lib", &own.head(&lib));
        let outside = own.fixture.folder.join("outside");
        fs::create_dir(&outside).unwrap();
        link_folder(&outside, &own.fixture.repo.join(".git/modules"));
        let message = "The submodule name \"lib\" is not safe to use.";
        assert_eq!(own.update(&[]), failed("lib", message), "{links:?}");
        let add = |repo: &mut Repo, network: &Network| {
            submodules::add(repo, network, "../lib", "new", None, false)
        };
        assert_eq!(own.run(add), invalid(Invalid::Name, "new"), "{links:?}");
        assert_eq!(fs::read_dir(&outside).unwrap().count(), 0);
    }
}

/// A line feed or a mark for the direction would change what the user reads around it.
#[test]
fn what_a_repository_brings_along_stays_in_one_line() {
    let own = Super::new("sub-one-line");
    let lib = own.source("lib");
    own.add(&lib, "lib");
    let mode = "!x\n\u{200F}y";
    own.fixture.run(&["config", "submodule.lib.update", mode]);
    let skipped = Skipped {
        path: "lib".into(),
        mode: "!x\u{FFFD}\u{FFFD}y".into(),
    };
    assert_eq!(own.update(&[]), Ok(vec![skipped]));
    let before = [("lib".to_owned(), own.head(&lib))];
    own.point("lib", &own.commit(&lib, "2\n"));
    let report =
        own.run(|repo, network| submodules::auto_update(repo, network, &before.clone().into()));
    let mode = "!x\u{FFFD}\u{FFFD}y".into();
    assert_eq!(
        report.unwrap().skipped[0].reason,
        Reason::UpdateMode { mode }
    );

    own.fixture
        .run(&["config", "--unset", "submodule.lib.update"]);
    let sub = own.folder("lib");
    own.git(&sub, &["checkout", "-q", "-b", "a\u{202E}b"]);
    let report =
        own.run(|repo, network| submodules::auto_update(repo, network, &before.clone().into()));
    let branch = "a\u{FFFD}b".into();
    assert_eq!(
        report.unwrap().skipped[0].reason,
        Reason::OnBranch { branch }
    );

    own.write_entry("../\u{202E}a", "named", "../lib");
    own.point("named", &own.head(&lib));
    let result = own.run(|repo, _| submodules::remove(repo, "named", true));
    assert_eq!(result, invalid(Invalid::Name, "../\u{FFFD}a"));
}

/// The report has only this text, so it says what kept git from it.
#[test]
fn a_git_that_cannot_start_is_named_in_the_report() {
    let mut own = Super::new("sub-no-git");
    own.add(&own.source("lib"), "lib");
    own.fixture.program = own.fixture.folder.join("no-git");
    let before = BTreeMap::from([("lib".to_owned(), "1".repeat(40))]);
    let report = own.run(|repo, network| submodules::auto_update(repo, network, &before));
    let failed = report.unwrap().failed;
    assert_eq!((failed.len(), &*failed[0].path), (1, ""));
    let message = &failed[0].message;
    assert!(
        message.starts_with("The program could not be run: "),
        "{message}"
    );
}

// MARK: - Remove

#[test]
fn remove_leaves_nothing_of_a_submodule() {
    for links in BOTH {
        let own = Super::with_links("sub-remove", links);
        let lib = own.source("lib");
        own.add(&lib, "mod-2");
        // Named apart from its path. Its folder `modules/mod` starts like that of the other one.
        own.add_as(&lib, "mod", "libs/lib");
        fs::write(own.folder("libs/lib/file"), "mine\n").unwrap();
        let everywhere = own.everywhere();
        let remove = |force| own.run(|repo, _| submodules::remove(repo, "libs/lib", force));
        // The Mac app offers to force it after these words.
        let refused = format!("{:?}", remove(false).unwrap_err());
        assert!(
            refused.contains("contains local modifications"),
            "{refused}"
        );
        assert_eq!(own.everywhere(), everywhere);

        assert_eq!(remove(true), Ok(()));
        let staged = own.fixture.run(&["diff", "--cached", "--name-status"]);
        assert_eq!(staged, "M\t.gitmodules\nD\tlibs/lib");
        assert_eq!(own.config("submodule.mod.url"), None);
        assert!(!own.modules("mod").exists() && !own.folder("libs/lib").exists());
        assert_eq!(
            own.git(&own.folder("mod-2"), &["status", "--porcelain"]),
            ""
        );
        assert_eq!(remove(true), invalid(Invalid::NotASubmodule, "libs/lib"));
        assert!(own.fixture.kinds().is_empty(), "recorded");
    }
}

/// A new URL or branch leaves such a change. Git looks at it only in the `rm`, when the checkout would be gone.
#[test]
fn a_remove_that_git_refuses_changes_nothing() {
    for is_there in [true, false] {
        let own = Super::new("sub-remove-refused");
        let lib = own.source("lib");
        let sub = own.add(&lib, "lib");
        let set = |repo: &mut Repo| submodules::set_branch(repo, "lib", Some("main"));
        assert_eq!(own.run(|repo, _| set(repo)), Ok(()));
        if is_there {
            fs::write(sub.join("file"), "mine\n").unwrap();
        } else {
            fs::remove_dir_all(&sub).unwrap();
        }
        let everywhere = own.everywhere();
        for force in [false, true] {
            let result = own.run(|repo, _| submodules::remove(repo, "lib", force));
            let refused = format!("{:?}", result.unwrap_err());
            assert!(
                refused.contains("stage your changes to .gitmodules"),
                "{refused}"
            );
            assert_eq!(own.everywhere(), everywhere, "{is_there} {force}");
        }
    }
}

/// The name in `.gitmodules` says which git folder it is, and that file comes with the repository. The submodule itself
/// is always removed, as git does it.
#[test]
fn remove_deletes_a_git_folder_only_when_nobody_else_can_use_it() {
    struct State {
        path: &'static str,
        git_folder: PathBuf,
        /// Only in there.
        commit: String,
        stays: bool,
    }
    type Setup<'a> = &'a dyn Fn(&mut Super, &Path) -> State;
    let second = |own: &Super, commit: String| State {
        path: "a",
        git_folder: own.modules("B"),
        commit,
        stays: true,
    };
    // With the checkout at `lib`.
    let plain = |own: &Super, commit: String, stays: bool| State {
        path: "lib",
        git_folder: own.modules("lib"),
        commit,
        stays,
    };
    let add_worktree = |own: &Super, sub: &Path| {
        let path = own.fixture.folder.join("linked-lib");
        own.git(
            sub,
            &["worktree", "add", "-q", "--detach", path.to_str().unwrap()],
        );
        path
    };
    let make_old = |own: &Super, lib: &Path| {
        let sub = own.folder("lib");
        let (from, to) = (lib.to_str().unwrap(), sub.to_str().unwrap());
        own.fixture.run(&["clone", "-q", from, to]);
        own.submodule(&["add", "-q", "--", from, "lib"]);
        own.commit_entries();
        assert!(sub.join(".git").is_dir());
        sub
    };
    let states: [(&str, Setup); 31] = [
        ("one alone", &|own, lib| {
            let sub = own.add(lib, "lib");
            plain(own, own.commit_here(&sub), false)
        }),
        ("not checked out", &|own, lib| {
            let sub = own.add(lib, "lib");
            let commit = own.commit_here(&sub);
            own.submodule(&["deinit", "-q", "lib"]);
            own.submodule(&["init", "-q", "lib"]);
            plain(own, commit, false)
        }),
        ("names swapped", &|own, lib| {
            let commit = own.add_two(lib);
            own.swap_names(true);
            second(own, commit)
        }),
        ("a name dropped", &|own, lib| {
            let commit = own.add_two(lib);
            own.swap_names(false);
            second(own, commit)
        }),
        ("a name dropped, not checked out", &|own, lib| {
            let commit = own.add_two(lib);
            own.submodule(&["deinit", "-q", "a"]);
            own.swap_names(false);
            second(own, commit)
        }),
        ("a name dropped, no folder of the other", &|own, lib| {
            let commit = own.add_two(lib);
            own.submodule(&["deinit", "-q", "a"]);
            own.swap_names(false);
            fs::remove_dir_all(own.folder("b")).unwrap();
            second(own, commit)
        }),
        // The disk can have known it by this name too.
        ("no folder of the other, in capitals", &|own, lib| {
            let commit = own.add_two(lib);
            own.submodule(&["deinit", "-q", "a"]);
            own.swap_names(false);
            fs::remove_dir_all(own.folder("b")).unwrap();
            own.set_work_tree(&own.modules("B"), "../../../B");
            second(own, commit)
        }),
        ("no folder of the other, by a short name", &|own, lib| {
            let commit = own.add_two(lib);
            own.submodule(&["deinit", "-q", "a"]);
            own.swap_names(false);
            fs::remove_dir_all(own.folder("b")).unwrap();
            own.set_work_tree(&own.modules("B"), "../../../LONGNA~1");
            State {
                stays: cfg!(windows),
                ..second(own, commit)
            }
        }),
        ("no folder of the other, with another s", &|own, lib| {
            own.add_as(lib, "A", "a");
            let commit = own.commit_here(&own.add_as(lib, "B", "mass"));
            own.submodule(&["deinit", "-q", "a"]);
            own.swap_names(false);
            fs::remove_dir_all(own.folder("mass")).unwrap();
            own.set_work_tree(&own.modules("B"), "../../../ma\u{17F}s");
            second(own, commit)
        }),
        // A commit from a disk that tells case apart can have both.
        ("the folder of the other is its own one", &|own, lib| {
            let commit = own.commit_here(&own.add_as(lib, "B", "LIB"));
            own.submodule(&["deinit", "-q", "LIB"]);
            own.set_work_tree(&own.modules("B"), "../../../LIB");
            let to_lib = ["config", "-f", ".gitmodules", "submodule.B.path", "lib"];
            own.fixture.run(&to_lib);
            own.point("lib", &own.head(lib));
            own.commit_entries();
            State {
                git_folder: own.modules("B"),
                ..plain(own, commit, true)
            }
        }),
        ("a link that leads nowhere now", &|own, lib| {
            let commit = own.commit_here(&own.add(lib, "lib"));
            own.submodule(&["deinit", "-q", "lib"]);
            let target = own.fixture.folder.join("gone");
            fs::create_dir(&target).unwrap();
            link_folder(&target, &own.folder("old"));
            fs::remove_dir(target).unwrap();
            own.set_work_tree(&own.modules("lib"), "../../../old");
            plain(own, commit, true)
        }),
        ("the other one is nowhere any more", &|own, lib| {
            let commit = own.add_two(lib);
            own.fixture.run(&["rm", "-q", "--cached", "b"]);
            fs::remove_dir_all(own.folder("b")).unwrap();
            own.swap_names(false);
            second(own, commit)
        }),
        ("only in the file, and checked out", &|own, lib| {
            let commit = own.add_two(lib);
            own.submodule(&["deinit", "-q", "a"]);
            own.fixture.run(&["rm", "-q", "--cached", "b"]);
            own.set_work_tree(&own.modules("B"), "../../../a");
            own.swap_names(true);
            second(own, commit)
        }),
        ("moved back, both folders", &|own, lib| {
            own.move_and_back(lib);
            let commit = own.commit_here(&own.folder("new"));
            State {
                path: "old",
                git_folder: own.modules("lib"),
                commit,
                stays: true,
            }
        }),
        ("moved back, the other folder is gone", &|own, lib| {
            own.move_and_back(lib);
            let commit = own.commit_here(&own.folder("new"));
            fs::remove_dir_all(own.folder("new")).unwrap();
            State {
                path: "old",
                git_folder: own.modules("lib"),
                commit,
                stays: false,
            }
        }),
        // No config names the folder that git left behind any more.
        ("moved back and updated", &|own, lib| {
            own.move_and_back(lib);
            let commit = own.commit_here(&own.folder("new"));
            own.submodule(&["update", "-q"]);
            State {
                path: "old",
                git_folder: own.modules("lib"),
                commit,
                stays: true,
            }
        }),
        // As after a remove that was cancelled.
        ("moved back and not checked out", &|own, lib| {
            own.move_and_back(lib);
            let commit = own.commit_here(&own.folder("new"));
            own.submodule(&["deinit", "-q", "-f", "old"]);
            State {
                path: "old",
                git_folder: own.modules("lib"),
                commit,
                stays: true,
            }
        }),
        ("renamed on the disk, where git ignores it", &|own, lib| {
            let sub = own.add(lib, "lib");
            let commit = own.commit_here(&sub);
            fs::write(own.folder(".git/info/exclude"), "deep\n").unwrap();
            fs::create_dir_all(own.folder("deep/er")).unwrap();
            fs::rename(&sub, own.folder("deep/er/lib")).unwrap();
            // The way back up is another one there.
            let git_file = format!("gitdir: {}\n", own.modules("lib").to_str().unwrap());
            fs::write(own.folder("deep/er/lib/.git"), git_file).unwrap();
            plain(own, commit, true)
        }),
        // Its way back up leads nowhere there, until it is moved back.
        ("renamed on the disk, to another depth", &|own, lib| {
            let sub = own.add(lib, "lib");
            let commit = own.commit_here(&sub);
            fs::create_dir_all(own.folder("deep/er")).unwrap();
            fs::rename(&sub, own.folder("deep/er/lib")).unwrap();
            plain(own, commit, true)
        }),
        // Git does not say that there is a repository in a folder with something of the index in it.
        ("moved into the folder where it was", &|own, lib| {
            let commit = own.commit_here(&own.add(lib, "lib"));
            own.move_to("lib/core", lib);
            State {
                path: "lib/core",
                ..plain(own, commit, true)
            }
        }),
        ("moved, and a file where it was", &|own, lib| {
            let commit = own.commit_here(&own.add(lib, "lib"));
            own.move_to("vendor", lib);
            let blob = own.fixture.run(&["rev-parse", ":.gitmodules"]);
            let entry = format!("100644,{blob},lib/README");
            own.fixture
                .run(&["update-index", "--add", "--cacheinfo", &entry]);
            State {
                path: "vendor",
                ..plain(own, commit, true)
            }
        }),
        ("others that lead nowhere", &|own, lib| {
            let sub = own.add(lib, "lib");
            for (folder, place) in [("pruned", "worktrees/pruned"), ("other", "modules/lib-2")] {
                fs::create_dir(own.folder(folder)).unwrap();
                fs::write(own.folder(folder).join("file"), "").unwrap();
                let git_file = format!("gitdir: ../.git/{place}\n");
                fs::write(own.folder(folder).join(".git"), git_file).unwrap();
            }
            // Windows does not know such a one from one that leads to a server, which nobody looks at.
            plain(own, own.commit_here(&sub), cfg!(windows))
        }),
        ("another repository beside it", &|own, lib| {
            let sub = own.add(lib, "lib");
            let to = own.folder("other");
            own.fixture
                .run(&["clone", "-q", lib.to_str().unwrap(), to.to_str().unwrap()]);
            plain(own, own.commit_here(&sub), false)
        }),
        ("another spelling", &|own, lib| {
            let sub = own.add_as(lib, "mass", "lib");
            let commit = own.commit_here(&sub);
            let other = "ma\u{17F}s";
            own.write_entry(other, "two", "../lib");
            own.point("two", &own.head(lib));
            own.commit_entries();
            State {
                git_folder: own.modules("mass"),
                ..plain(own, commit, own.modules(other).exists())
            }
        }),
        ("a worktree of its own", &|own, lib| {
            let sub = own.add(lib, "lib");
            let worktree = add_worktree(own, &sub);
            plain(own, own.commit_here(&worktree), true)
        }),
        ("a worktree that is gone", &|own, lib| {
            let sub = own.add(lib, "lib");
            let worktree = add_worktree(own, &sub);
            let commit = own.commit_here(&worktree);
            fs::remove_dir_all(worktree).unwrap();
            plain(own, commit, false)
        }),
        // On a drive that is not here now.
        ("a locked worktree that is gone", &|own, lib| {
            let sub = own.add(lib, "lib");
            let worktree = add_worktree(own, &sub);
            let commit = own.commit_here(&worktree);
            own.git(&sub, &["worktree", "lock", worktree.to_str().unwrap()]);
            fs::remove_dir_all(worktree).unwrap();
            plain(own, commit, true)
        }),
        ("a worktree of a nested one", &|own, lib| {
            let outer = own.source("outer");
            own.add_in(&outer, lib, "in", "in");
            let sub = own.add(&outer, "lib");
            assert_eq!(own.update(&[]), Ok(Vec::new()));
            let worktree = add_worktree(own, &sub.join("in"));
            State {
                git_folder: own.modules("lib/modules/in"),
                ..plain(own, own.commit_here(&worktree), true)
            }
        }),
        ("the old layout", &|own, lib| {
            let sub = make_old(own, lib);
            plain(own, own.commit_here(&sub), false)
        }),
        ("in a linked worktree", &|own, lib| {
            own.add(lib, "lib");
            own.enter_worktree();
            let commit = own.commit_here(&own.folder("lib"));
            let git_folder = own.fixture.folder.join("repo/.git/worktrees/linked");
            State {
                git_folder: git_folder.join("modules/lib"),
                ..plain(own, commit, false)
            }
        }),
        ("the one of the main worktree", &|own, lib| {
            let sub = own.add(lib, "lib");
            let (git_folder, commit) = (own.modules("lib"), own.commit_here(&sub));
            own.enter_worktree();
            State {
                git_folder,
                ..plain(own, commit, true)
            }
        }),
    ];
    let mut wrong = Vec::new();
    for (links, force) in [(Links::Inside, false), (Links::Refuse, true)] {
        for (name, setup) in states {
            let mut own = Super::with_links("sub-remove-who", links);
            let lib = own.source("lib");
            let state = setup(&mut own, &lib);
            let result = own.run(|repo, _| submodules::remove(repo, state.path, force));
            let link = own.fixture.run(&["ls-files", "-s", state.path]);
            let stays = own.has(&state.git_folder, &state.commit);
            if result != Ok(()) || !link.is_empty() || stays != state.stays {
                wrong.push(format!("{name}, {force}: {result:?} {link:?} {stays}"));
            }
        }
    }
    assert!(wrong.is_empty(), "{}", wrong.join("\n"));

    // The first one corrects what the git folder says about its checkout, and then git refuses it.
    for links in BOTH {
        let own = Super::with_links("sub-remove-again", links);
        own.move_and_back(&own.source("lib"));
        let commit = own.commit_here(&own.folder("new"));
        fs::write(own.folder("old/file"), "mine\n").unwrap();
        let remove = |force| own.run(|repo, _| submodules::remove(repo, "old", force));
        assert!(has_failed(&remove(false)));
        assert_eq!(remove(true), Ok(()));
        assert!(!own.folder("old").exists() && own.has(&own.modules("lib"), &commit));
    }

    // Git moves no repository with more than one worktree to its place, so nothing goes.
    let own = Super::new("sub-remove-old");
    let sub = make_old(&own, &own.source("lib"));
    let commit = own.commit_here(&add_worktree(&own, &sub));
    let everywhere = own.everywhere();
    for force in [false, true] {
        let result = own.run(|repo, _| submodules::remove(repo, "lib", force));
        assert!(has_failed(&result), "{result:?}");
        assert_eq!(own.everywhere(), everywhere);
        assert!(own.has(&sub.join(".git"), &commit));
    }

    // Another checkout can come while git runs.
    let own = Super::new("sub-remove-late");
    let lib = own.source("lib");
    let commit = own.commit_here(&own.add(&lib, "lib"));
    own.add(&lib, "other");
    own.submodule(&["deinit", "-q", "other"]);
    let other = own.folder("other/.git");
    let check_out = move |verb: &str| {
        if verb == "submodule" {
            fs::write(&other, "gitdir: ../.git/modules/lib\n").unwrap();
        }
    };
    let (result, _) = own.verbs(check_out, |repo, _| submodules::remove(repo, "lib", false));
    assert_eq!(result, Ok(()));
    assert!(!own.folder("lib").exists() && own.has(&own.modules("lib"), &commit));
}

/// The git folder of one name can lie in that of another, and many disks take `a` and `A` for one.
#[test]
fn remove_never_takes_the_git_folder_of_another_submodule_along() {
    for (name, other) in [
        ("a", "a/b"),
        ("a/b", "a"),
        ("Lib", "lib"),
        ("é", "e\u{301}"),
    ] {
        for is_in_file in [true, false] {
            let own = Super::new("sub-nested-names");
            let lib = own.source("lib");
            own.add_as(&lib, name, "one");
            // In the config are those of other branches too. On a Mac git would write the last name like the first one.
            let (file, setting) = if is_in_file {
                (".gitmodules", "path = two")
            } else {
                (".git/config", "url = ../lib")
            };
            let mut text = fs::read_to_string(own.folder(file)).unwrap();
            text += &format!("[submodule \"{other}\"]\n\t{setting}\n");
            fs::write(own.folder(file), text).unwrap();
            let everywhere = own.everywhere();
            let result = own.run(|repo, _| submodules::remove(repo, "one", true));
            assert_eq!(result, invalid(Invalid::Name, name), "{other}");
            assert_eq!(own.everywhere(), everywhere);
        }
    }
}

/// Git takes the last path of a name in the file of the worktree, and the first one in that of a commit. So the git
/// folder can be that of the submodule at either.
#[test]
fn a_name_with_two_paths_is_no_submodule() {
    let own = Super::new("sub-two-paths");
    let lib = own.source("lib");
    own.add(&lib, "lib");
    own.write_entry("lib", "two", "../lib");
    own.point("two", &own.head(&lib));
    own.fixture.run(&["add", ".gitmodules"]);
    let everywhere = own.everywhere();
    for path in ["lib", "two"] {
        for force in [false, true] {
            let result = own.run(|repo, _| submodules::remove(repo, path, force));
            assert_eq!(result, invalid(Invalid::NotASubmodule, path));
        }
        let message = format!("No submodule at {path}.");
        assert_eq!(own.update(&[path]), failed(path, &message));
        let result = own.run(|repo, _| submodules::sync(repo, &[path.to_owned()]));
        assert_eq!(result, invalid(Invalid::NotASubmodule, path));
    }
    assert_eq!(own.update(&[]), Ok(Vec::new()));
    assert_eq!(own.everywhere(), everywhere);
}

/// Disks do not agree on which names are one: that of a Mac takes "ſ" for "s" and "ß" for "ss".
#[test]
fn remove_never_deletes_the_git_folder_behind_another_spelling() {
    for (name, other) in [("mass", "ma\u{17F}s"), ("strasse", "stra\u{DF}e")] {
        let own = Super::new("sub-spelling");
        let lib = own.source("lib");
        own.add_as(&lib, name, "one");
        own.write_entry(other, "two", "../lib");
        own.point("two", &own.head(&lib));
        own.fixture.run(&["add", ".gitmodules"]);
        let is_one = own.modules(other).exists();
        assert!(is_one || !cfg!(target_os = "macos"), "{other}");
        let everywhere = own.everywhere();
        let result = own.run(|repo, _| submodules::remove(repo, "two", true));
        if is_one {
            assert_eq!(result, invalid(Invalid::Name, other));
            assert_eq!(own.everywhere(), everywhere);
        } else {
            assert_eq!(result, Ok(()));
        }
        assert!(own.modules(name).join("HEAD").exists(), "{other}");
    }

    // As git writes them.
    for name in ["Plain.name-1", "\u{E9}t\u{E9}/\u{1EC7}"] {
        let own = Super::new("sub-spelling-same");
        own.add_as(&own.source("lib"), name, "one");
        assert!(own.modules(name).join("HEAD").exists());
        let result = own.run(|repo, _| submodules::remove(repo, "one", false));
        assert_eq!(result, Ok(()), "{name}");
        assert!(!own.modules(name).exists(), "{name}");
    }
}

/// Only other branches may know it, and no config names it. What belongs to the submodule itself goes along.
#[test]
fn remove_refuses_a_git_folder_with_another_one_in_it() {
    let own = Super::new("sub-inner-git-folder");
    let lib = own.source("lib");
    own.add_as(&lib, "a", "one");
    let make = |folder: &str| {
        let folder = own.modules("a").join(folder);
        own.fixture
            .run(&["init", "-q", "--bare", folder.to_str().unwrap()]);
        folder
    };
    let other = make("deep/b");
    let everywhere = own.everywhere();
    let remove = |force| own.run(|repo, _| submodules::remove(repo, "one", force));
    for force in [false, true] {
        assert_eq!(remove(force), invalid(Invalid::Name, "a"));
        assert_eq!(own.everywhere(), everywhere);
    }

    fs::remove_dir_all(other).unwrap();
    make("modules/x");
    // Its worktree is gone.
    let entry = make("worktrees/x");
    fs::write(entry.join("gitdir"), "../../../nowhere/.git\n").unwrap();
    // The branches of a remote lie beside its `HEAD`.
    let sub = own.folder("one");
    let origin = "refs/remotes/origin";
    own.git(
        &sub,
        &["update-ref", &format!("{origin}/objects/x"), "HEAD"],
    );
    assert!(own.modules("a").join(origin).join("HEAD").exists());
    assert_eq!(remove(false), Ok(()));
    assert!(!own.modules("a").exists());
}

/// What is no git folder can hold those of submodules that only other branches have.
#[test]
fn remove_deletes_only_a_git_folder() {
    let own = Super::new("sub-no-git-folder");
    let lib = own.source("lib");
    own.add_as(&lib, "a/b", "one");
    own.write_entry("a", "two", "../lib");
    own.point("two", &own.head(&lib));
    own.fixture.run(&[
        "config",
        "-f",
        ".gitmodules",
        "--remove-section",
        "submodule.a/b",
    ]);
    own.fixture
        .run(&["config", "--remove-section", "submodule.a/b"]);
    own.fixture.run(&["add", ".gitmodules"]);
    let result = own.run(|repo, _| submodules::remove(repo, "two", true));
    assert_eq!(result, Ok(()));
    assert!(own.modules("a/b/HEAD").exists());
}

/// Whether the link is there before or comes while git runs: what it leads to stays.
#[test]
fn remove_deletes_nothing_behind_a_link() {
    fn remove(repo: &mut Repo, _: &Network) -> Done {
        submodules::remove(repo, "lib", true)
    }
    // The git after which the link comes, where, and what is done by then.
    let rows: [(Option<&str>, &str, bool); 6] = [
        (None, ".git/modules/lib/link", false),
        (None, ".git/modules/lib", false),
        (None, ".git/modules", false),
        (Some("submodule"), "lib/link", false),
        (Some("rm"), ".git/modules/lib/link", true),
        (Some("rm"), ".git/modules", true),
    ];
    for &links in WITH_LINKS {
        for (when, link, is_removed) in rows {
            let own = Super::with_links("sub-remove-links", links);
            let lib = own.source("lib");
            own.add(&lib, "lib");
            let outside = own.fixture.folder.join("outside");
            // What was there moves out, or a folder with a file is made there.
            let make = {
                let (place, outside) = (own.folder(link), outside.clone());
                move || {
                    if fs::rename(&place, &outside).is_err() {
                        fs::create_dir(&outside).unwrap();
                        fs::write(outside.join("HEAD"), "x\n").unwrap();
                    }
                    link_folder(&outside, &place);
                }
            };
            if when.is_none() {
                make();
            }
            let everywhere = own.everywhere();
            let result = match when {
                // One of the gits that no cancel stops.
                Some("rm") => {
                    own.fixture
                        .after_late
                        .replace(Some(Box::new(move |_| make())));
                    own.run(remove)
                }
                Some(verb) => {
                    let after = move |ended: &str| {
                        if ended == verb {
                            make();
                        }
                    };
                    own.verbs(after, remove).0
                }
                None => own.run(remove),
            };
            let is_name = !link.ends_with("link");
            if links == Links::Inside && when == Some("submodule") {
                // Git itself refuses then, or takes only the link away.
                assert!(outside.join("HEAD").exists());
                continue;
            }
            if is_name {
                assert_eq!(result, invalid(Invalid::Name, "lib"), "{when:?} {link}");
            } else {
                let Err(OpsError::PathInsideLink(named)) = result else {
                    panic!("{links:?} {when:?} {link}: {result:?}");
                };
                assert!(Path::new(&named).ends_with(link), "{named}");
            }
            let kept = if link == ".git/modules" {
                "lib/HEAD"
            } else {
                "HEAD"
            };
            assert!(outside.join(kept).exists(), "{when:?} {link}");
            let index = own.fixture.run(&["ls-files", "--", "lib"]);
            assert_eq!(index.is_empty(), is_removed, "{when:?} {link}");
            if when.is_none() {
                assert_eq!(own.everywhere(), everywhere, "{link}");
            }
        }
    }
}

/// Before the submodule is gone from the index a cancel leaves it there. After that the git folder goes too: it would be
/// in the way of the next submodule with this name.
#[test]
fn remove_ends_what_it_began_after_a_cancel() {
    let mut results = Vec::new();
    for last in 1.. {
        let own = Super::new("sub-remove-cancel");
        let lib = own.source("lib");
        own.add(&lib, "lib");
        let gits = Cell::new(0);
        let mut prepare = |git: &mut GitCommand| {
            gits.set(gits.get() + 1);
            if gits.get() == last {
                let cancel = own.fixture.cancel.clone();
                git.on_finished = Some(Box::new(move |_| cancel.cancel()));
            }
        };
        let result = own
            .fixture
            .with_prepared(&mut prepare, |repo| submodules::remove(repo, "lib", false));
        if gits.get() < last {
            assert_eq!(result, Ok(()));
            break;
        }
        let is_there = !own.fixture.run(&["ls-files", "--", "lib"]).is_empty();
        assert_eq!(own.modules("lib").exists(), is_there, "{last}");
        assert_eq!(result, Err(GitError::Cancelled.into()), "{last}");
        assert!(is_there, "{last}");
        results.push(result);
    }
    assert!(results.len() > 3);

    // One that comes with the `rm` itself.
    let mut own = Super::new("sub-remove-late");
    own.fixture.cancels_late = true;
    let lib = own.source("lib");
    own.add(&lib, "lib");
    let result = own.run(|repo, _| submodules::remove(repo, "lib", false));
    assert_eq!(result, Ok(()));
    assert!(!own.modules("lib").exists() && !own.folder("lib").exists());
}

// MARK: - Add, sync, URL and branch

#[test]
fn a_new_submodule_is_staged_and_on_no_branch() {
    for links in BOTH {
        let own = Super::with_links("sub-add", links);
        let (inner, lib) = (own.source("inner"), own.source("lib"));
        own.add_in(&lib, &inner, "inner", "inner");
        own.git(&lib, &["branch", "old", "HEAD~1"]);
        let add = |url: &str, path: &str, branch: Option<&str>, recursive| {
            own.run(|repo, network| submodules::add(repo, network, url, path, branch, recursive))
        };
        let everywhere = own.everywhere();
        let path = lib.to_str().unwrap();
        assert_eq!(add(path, "a", None, true), invalid(Invalid::Url, path));
        let secret = "http://ada:secret@histq.invalid/x";
        let shown = "http://histq.invalid/x";
        assert_eq!(add(secret, "a", None, true), invalid(Invalid::Url, shown));
        let refused = add("../lib", "a", Some("-x"), true);
        assert!(matches!(refused, Err(OpsError::InvalidName { .. })));
        assert_eq!(own.everywhere(), everywhere);

        assert_eq!(add("../lib", "libs/a", None, true), Ok(()));
        assert_eq!(add("../lib", "b", Some("old"), false), Ok(()));
        let old = own.git(&lib, &["rev-parse", "old"]);
        for (path, commit) in [("libs/a", own.head(&lib)), ("b", old)] {
            let folder = own.folder(path);
            assert_eq!(own.head(&folder), commit);
            assert_eq!(own.try_git(&folder, &["symbolic-ref", "-q", "HEAD"]), None);
            let staged = own.fixture.run(&["ls-files", "-s", "--", path]);
            assert!(staged.starts_with(&format!("160000 {commit} 0")));
        }
        assert_eq!(own.head(&own.folder("libs/a/inner")), own.head(&inner));
        let branch = ["config", "-f", ".gitmodules", "submodule.b.branch"];
        assert_eq!(own.fixture.run(&branch), "old");
        assert!(own.fixture.kinds().is_empty(), "recorded");

        // Only what is in it fails, and it stays.
        own.git(
            &lib,
            &[
                "config",
                "-f",
                ".gitmodules",
                "submodule.inner.url",
                "../gone",
            ],
        );
        own.commit(&lib, "3\n");
        own.git(&lib, &["add", ".gitmodules"]);
        own.commit(&lib, "4\n");
        let result = add("../lib", "c", None, true).map(|()| Vec::new());
        let failures = failures(result);
        assert_eq!(failures.len(), 1);
        assert_eq!(failures[0].0, "c/inner");
        assert_eq!(own.head(&own.folder("c")), own.head(&lib));
    }
}

/// Git reads the file in the worktree, or that of the index without one, and takes a folder for all submodules in it.
#[test]
fn a_sync_copies_only_urls_that_were_looked_at() {
    for links in BOTH {
        let own = Super::with_links("sub-sync", links);
        let lib = own.source("lib");
        let subs = ["libs/one", "libs/two"].map(|path| own.add(&lib, path));
        let set = |path: &str, url: &str| {
            let key = format!("submodule.{path}.url");
            own.fixture.run(&["config", "-f", ".gitmodules", &key, url]);
        };
        let urls = || {
            let in_config = own.config("submodule.libs/one.url").unwrap();
            let remote = own.git(&subs[0], &["config", "remote.origin.url"]);
            [in_config, remote]
        };
        let sync = |paths: &[&str]| {
            let paths: Vec<_> = paths.iter().map(|&path| path.to_owned()).collect();
            own.verbs(|_| (), |repo, _| submodules::sync(repo, &paths))
        };
        let known = urls();
        // The other one does not count.
        set("libs/two", "ext::x");
        set("libs/one", "http://histq.invalid/x");
        let (result, verbs) = sync(&["libs"]);
        assert_eq!(result, invalid(Invalid::NotASubmodule, "libs"));
        assert!(!verbs.contains(&"submodule".into()));
        assert_eq!(sync(&["libs/one"]).0, Ok(()));
        assert_eq!(urls(), ["http://histq.invalid/x"; 2]);

        set("libs/one", "ext::x");
        own.fixture.run(&["add", ".gitmodules"]);
        fs::remove_file(own.folder(".gitmodules")).unwrap();
        for paths in [&[][..], &["libs/one"]] {
            assert_eq!(sync(paths), (Ok(()), vec![]));
        }
        assert_eq!(urls(), ["http://histq.invalid/x"; 2]);
        assert_ne!(urls(), known);
    }
}

/// A sync of git itself goes into all levels and copies what it finds there.
#[test]
fn a_sync_looks_at_every_level_before_git_copies_its_urls() {
    for links in BOTH {
        let own = Super::with_links("sub-sync-levels", links);
        let (inner, lib) = (own.source("inner"), own.source("lib"));
        own.add_in(&lib, &inner, "inner", "inner");
        let (broken, sub) = (own.add(&lib, "broken"), own.add(&lib, "lib"));
        assert_eq!(own.update(&[]), Ok(Vec::new()));
        let sync = |paths: &[String]| own.run(|repo, _| submodules::sync(repo, paths));
        let set = |repo: &Path, name: &str, url: &str| {
            let key = format!("submodule.{name}.url");
            own.git(repo, &["config", "-f", ".gitmodules", &key, url]);
        };
        let nested = || {
            let in_config = own.git(&sub, &["config", "submodule.inner.url"]);
            let remote = own.git(&sub.join("inner"), &["config", "remote.origin.url"]);
            [in_config, remote]
        };
        // None of these stops the others: one without a repository, one without a commit in the index, and one whose
        // path nobody may use.
        fs::remove_file(broken.join(".git")).unwrap();
        fs::create_dir(broken.join(".git")).unwrap();
        own.write_entry("ghost", "ghost", "../lib");
        own.write_entry("odd", "-odd", "ext::x");
        own.point("-odd", &own.head(&lib));
        own.fixture.run(&["config", "submodule.odd.active", "true"]);
        set(&own.fixture.repo, "lib", "http://histq.invalid/lib");
        set(&sub, "inner", "http://histq.invalid/inner");
        assert_eq!(sync(&[]), Ok(()));
        assert_eq!(own.config("submodule.odd.url"), None);
        assert_eq!(nested(), ["http://histq.invalid/inner"; 2]);

        set(&own.fixture.repo, "lib", "http://histq.invalid/lib2");
        set(&sub, "inner", "ext::x");
        for paths in [vec![], vec!["lib".to_owned()]] {
            assert_eq!(sync(&paths), invalid(Invalid::Url, "ext::x"));
            assert_eq!(nested(), ["http://histq.invalid/inner"; 2]);
        }
        // The level above is done by then.
        let url = own.config("submodule.lib.url");
        assert_eq!(url.as_deref(), Some("http://histq.invalid/lib2"));
    }
}

/// Git would set the URL of the submodule for the remote of the repository around it, and stage that as a submodule.
#[test]
fn no_url_is_set_in_the_repository_around_a_submodule() {
    for links in BOTH {
        let own = Super::with_links("sub-url-around", links);
        let lib = own.source("lib");
        let sub = own.add(&lib, "lib");
        let origin = "https://around.histq.invalid/x";
        own.fixture.run(&["remote", "add", "origin", origin]);
        fs::create_dir(own.folder("new")).unwrap();
        for folder in ["lib", "new"] {
            fs::write(own.folder(folder).join(".git"), "gitdir: ../.git\n").unwrap();
        }
        let url = "https://git.histq.invalid/lib";
        let config = || fs::read(own.fixture.repo.join(".git/config")).unwrap();
        let (before, everywhere) = (config(), own.everywhere());
        let operations: [(&str, Operation); 4] = [
            ("lib", &|repo, _| submodules::set_url(repo, "lib", url)),
            ("lib", &|repo, _| submodules::sync(repo, &["lib".into()])),
            ("lib", &|repo, _| submodules::sync(repo, &[])),
            ("new", &|repo, network| {
                submodules::add(repo, network, "../lib", "new", None, false)
            }),
        ];
        for (number, (path, operation)) in operations.into_iter().enumerate() {
            let result = own.run(operation);
            assert_eq!(config(), before, "{number}");
            assert_eq!(result, invalid(Invalid::NotOwnRepository, path), "{number}");
            assert_eq!(own.everywhere(), everywhere, "{number}");
        }

        // Without a checkout there is no way up.
        fs::remove_file(sub.join(".git")).unwrap();
        assert_eq!(
            own.run(|repo, _| submodules::set_url(repo, "lib", url)),
            Ok(())
        );
        assert_eq!(own.config("submodule.lib.url").as_deref(), Some(url));
        assert_eq!(own.config("remote.origin.url").as_deref(), Some(origin));
        let file = ["config", "-f", ".gitmodules", "submodule.lib.url"];
        assert_eq!(own.fixture.run(&file), url);
    }
}

#[test]
fn the_url_and_the_branch_of_a_submodule_are_set() {
    for links in BOTH {
        let own = Super::with_links("sub-set", links);
        let sub = own.add(&own.source("lib"), "lib");
        let in_file = |variable: &str| {
            let key = format!("submodule.lib.{variable}");
            own.fixture.try_run(&["config", "-f", ".gitmodules", &key])
        };
        let set_url = |url: &str| own.run(|repo, _| submodules::set_url(repo, "lib", url));
        let set_branch =
            |branch: Option<&str>| own.run(|repo, _| submodules::set_branch(repo, "lib", branch));
        let url = "https://git.histq.invalid/lib";
        assert_eq!(set_url(url), Ok(()));
        assert_eq!(in_file("url").as_deref(), Some(url));
        assert_eq!(own.config("submodule.lib.url").as_deref(), Some(url));
        assert_eq!(own.git(&sub, &["config", "remote.origin.url"]), url);
        assert_eq!(set_url("ext::x"), invalid(Invalid::Url, "ext::x"));

        assert_eq!(set_branch(Some("dev")), Ok(()));
        assert_eq!(in_file("branch").as_deref(), Some("dev"));
        assert!(matches!(
            set_branch(Some("-x")),
            Err(OpsError::InvalidName { .. })
        ));
        assert_eq!(set_branch(None), Ok(()));
        assert_eq!(in_file("branch"), None);
        assert_eq!(in_file("url").as_deref(), Some(url));
        let staged = ["diff", "--cached", "--name-only"];
        assert_eq!(own.fixture.run(&staged), "");
    }
}

/// Git takes the path of a folder for all submodules in it.
#[test]
fn a_path_is_that_of_one_submodule_in_the_index() {
    let url = "https://git.histq.invalid/lib";
    type Run<'a> = &'a dyn Fn(&mut Repo, &str) -> Done;
    let operations: [(&str, Run); 5] = [
        ("sync", &|repo, path| submodules::sync(repo, &[path.into()])),
        ("remove", &|repo, path| {
            submodules::remove(repo, path, false)
        }),
        ("remove by force", &|repo, path| {
            submodules::remove(repo, path, true)
        }),
        ("set url", &|repo, path| {
            submodules::set_url(repo, path, url)
        }),
        ("set branch", &|repo, path| {
            submodules::set_branch(repo, path, Some("x"))
        }),
    ];
    let mut wrong = Vec::new();
    for links in BOTH {
        let make = || {
            let own = Super::with_links("sub-exact", links);
            let lib = own.source("lib");
            own.add(&lib, "folder/a");
            for path in ["folder", "nowhere", "file"] {
                own.write_entry(&format!("by {path}"), path, "http://histq.invalid/x");
            }
            own.commit_entries();
            (own, lib)
        };
        for path in ["folder", "nowhere", "file"] {
            for (name, operation) in operations {
                let (own, _) = make();
                let everywhere = own.everywhere();
                let result = own.run(|repo, _| operation(repo, path));
                let is_same = own.everywhere() == everywhere;
                if result != invalid(Invalid::NotASubmodule, path) || !is_same {
                    wrong.push(format!("{name} of {path}, {links:?}: {result:?} {is_same}"));
                }
            }
            let (own, _) = make();
            let message = format!("No submodule at {path}.");
            assert_eq!(own.update(&[path]), failed(path, &message));
        }
        // One in conflict is one too.
        for (name, operation) in operations {
            let (own, lib) = make();
            let trees = ["2\n", "3\n", "4\n"].map(|text| {
                own.point("folder/a", &own.commit(&lib, text));
                own.fixture.run(&["write-tree"])
            });
            let [base, theirs, ours] = trees.each_ref().map(|tree| &**tree);
            own.fixture.run(&["read-tree", "-m", base, ours, theirs]);
            let result = own.run(|repo, _| operation(repo, "folder/a"));
            // Without force git keeps it.
            let is_refused = name == "remove" && has_failed(&result);
            if result != Ok(()) && !is_refused {
                wrong.push(format!("{name} in conflict, {links:?}: {result:?}"));
            }
        }
    }
    assert!(wrong.is_empty(), "{}", wrong.join("\n"));
}

// MARK: - After something else moved a pointer

/// Only one that nobody has touched moves, and those in it.
#[test]
fn an_auto_update_moves_only_what_nobody_has_touched() {
    for links in BOTH {
        let own = Super::with_links("sub-auto", links);
        let (inner, lib) = (own.source("inner"), own.source("lib"));
        let first = own.head(&lib);
        own.add_in(&lib, &inner, "inner", "inner");
        let old = own.head(&lib);
        let paths = [
            "already", "branch", "broken", "clean", "dirty", "failing", "gone", "mode", "moved",
            "new",
        ];
        for path in paths {
            own.add(&lib, path);
        }
        let new_inner = own.commit(&inner, "2\n");
        let entry = format!("160000,{new_inner},inner");
        own.git(&lib, &["update-index", "--cacheinfo", &entry]);
        let new = own.commit(&lib, "2\n");

        let folder = |path: &str| own.folder(path);
        own.git(&folder("already"), &["fetch", "-q", "origin"]);
        own.git(&folder("already"), &["checkout", "-q", &new]);
        own.git(&folder("branch"), &["checkout", "-q", "main"]);
        // No checkout, so there is nothing to say about it after each switch.
        fs::remove_file(folder("broken/.git")).unwrap();
        fs::create_dir(folder("broken/.git")).unwrap();
        fs::write(folder("dirty").join("untracked"), "x").unwrap();
        let gone = lib.join("nowhere");
        own.git(
            &folder("failing"),
            &["remote", "set-url", "origin", gone.to_str().unwrap()],
        );
        own.fixture.run(&["submodule", "deinit", "-q", "gone"]);
        own.fixture
            .run(&["config", "submodule.mode.update", "merge"]);
        own.git(&folder("moved"), &["checkout", "-q", &first]);
        let nested = ["-c", "protocol.file.allow=always", "submodule", "update"];
        own.git(&folder("clean"), &[&nested[..], &["--init", "-q"]].concat());

        let before = paths.iter().filter(|&&path| path != "new");
        let before: BTreeMap<_, _> = before.map(|&path| (path.to_owned(), old.clone())).collect();
        for path in paths {
            own.point(path, &new);
        }
        let result = own.run(|repo, network| submodules::auto_update(repo, network, &before));
        let result = result.unwrap();
        assert_eq!(result.updated, ["clean", "clean/inner"]);
        let branch = "main".into();
        let mode = "merge".into();
        let expected = [
            ("branch", Reason::OnBranch { branch }),
            ("dirty", Reason::Dirty),
            ("mode", Reason::UpdateMode { mode }),
            ("moved", Reason::Moved),
            ("new", Reason::NotRecordedBefore),
        ];
        let expected = expected.map(|(path, reason)| LeftAlone {
            path: path.into(),
            reason,
        });
        assert_eq!(result.skipped, expected);
        let failed: Vec<_> = result.failed.iter().map(|failure| &*failure.path).collect();
        assert_eq!(failed, ["failing"]);
        assert_eq!(own.head(&folder("clean/inner")), new_inner);
        for (path, commit) in [
            ("already", &new),
            ("branch", &old),
            ("clean", &new),
            ("dirty", &old),
            ("failing", &old),
            ("mode", &old),
            ("moved", &first),
            ("new", &old),
        ] {
            assert_eq!(own.head(&folder(path)), *commit, "{path}");
        }
        assert!(!folder("gone/.git").exists());

        // Without the file there is nothing to look for.
        fs::remove_file(own.folder(".gitmodules")).unwrap();
        let (result, verbs) = own.verbs(
            |_| (),
            |repo, network| submodules::auto_update(repo, network, &before).map(drop),
        );
        assert_eq!((result, verbs), (Ok(()), vec![]));
    }
}

// MARK: - Discard

impl Super {
    fn discard(&self, paths: &[&str]) -> Done {
        let paths: Vec<_> = paths.iter().map(|&path| path.into()).collect();
        self.run(|repo, network| discard::discard(repo, network, &paths))
    }
}

/// The files first, then the submodules that are checked out, whatever their update mode is.
#[test]
fn a_discard_puts_moved_submodules_back() {
    for &links in WITH_LINKS {
        let own = Super::with_links("sub-discard", links);
        let lib = own.source("lib");
        let sub = own.add(&lib, "libs/sub");
        let recorded = own.head(&sub);
        let moved = own.commit_here(&sub);
        let config = |key: &str, value: &str| own.fixture.run(&["config", key, value]);
        for mode in ["checkout", "none", "rebase"] {
            config("submodule.libs/sub.update", mode);
            own.git(&sub, &["checkout", "-q", &moved]);
            own.fixture.write("file", "mine\n");
            assert_eq!(own.discard(&["file", "libs/sub"]), Ok(()), "{mode}");
            assert_eq!(own.head(&sub), recorded, "{mode}");
            assert_eq!(own.fixture.run(&["status", "--porcelain"]), "", "{mode}");
        }
        assert_eq!(own.fixture.kinds(), [Kind::Discard; 3]);

        // Nothing is recorded of a submodule alone: an undo could not move it.
        own.git(&sub, &["checkout", "-q", &moved]);
        assert_eq!(own.discard(&["libs/sub/"]), Ok(()));
        assert_eq!(own.head(&sub), recorded);
        assert_eq!(own.fixture.kinds().len(), 3);

        // Not in the config: a failure only where there was something to do. The changes in it stay.
        fs::write(sub.join("file"), "mine\n").unwrap();
        own.fixture
            .run(&["config", "--remove-section", "submodule.libs/sub"]);
        assert_eq!(own.discard(&["libs/sub"]), Ok(()));
        assert_eq!(fs::read_to_string(sub.join("file")).unwrap(), "mine\n");
        own.git(&sub, &["checkout", "-q", "-f", &moved]);
        own.fixture.write("file", "mine\n");
        let before = own.everywhere();
        let expected = "The submodule at libs/sub is not initialized.";
        let result = own.discard(&["file", "libs/sub"]);
        assert_eq!(result, failed("libs/sub", expected).map(drop));
        // The files are discarded and recorded all the same.
        assert_eq!(own.head(&sub), moved);
        assert_eq!(own.fixture.kinds().len(), 4);
        let undone = own.fixture.with(|repo| step(repo, Direction::Undo));
        assert!(undone.is_ok(), "{undone:?}");
        assert_eq!(own.everywhere(), before);
    }
}

/// The user asked for this one by its name.
#[test]
fn a_discard_says_when_a_submodule_has_no_repository() {
    for rules in [PathRules::Posix, PathRules::Windows] {
        let mut own = Super::new("sub-discard-broken");
        own.fixture.rules.path = rules;
        let lib = own.source("lib");
        let sub = own.add(&lib, "libs/sub");
        fs::remove_file(sub.join(".git")).unwrap();
        let refuses = |why: &str| {
            let expected = "libs/sub has no usable repository of its own.";
            let result = own.discard(&["libs/sub"]);
            let expected = failed("libs/sub", expected).map(drop);
            assert_eq!(result, expected, "{rules:?} {why}");
        };
        fs::create_dir(sub.join(".git")).unwrap();
        refuses("an empty folder");
        fs::write(sub.join(".git/HEAD"), "ref: refs/heads/main\n").unwrap();
        refuses("a part of one");
        fs::remove_dir_all(sub.join(".git")).unwrap();
        fs::write(sub.join(".git"), "gitdir: ../../gone\n").unwrap();
        refuses("a file that leads nowhere");
    }
}

#[test]
fn a_discard_from_a_folder_puts_its_submodules_back() {
    let mut own = Super::new("sub-discard-folder");
    let lib = own.source("lib");
    let sub = own.add(&lib, "libs/sub");
    let recorded = own.head(&sub);
    own.commit_here(&sub);
    own.fixture.repo = own.fixture.repo.join("libs");
    assert_eq!(own.discard(&["sub"]), Ok(()));
    assert_eq!(own.head(&sub), recorded);
}

/// One that is in the config, but not checked out, has nothing to go back to.
#[test]
fn a_discard_clones_no_submodule() {
    let own = Super::new("sub-discard-gone");
    let lib = own.source("lib");
    let sub = own.add(&lib, "lib-here");
    own.submodule(&["deinit", "-q", "-f", "lib-here"]);
    fs::remove_dir_all(own.modules("lib-here")).unwrap();
    own.submodule(&["init", "-q", "lib-here"]);
    let before = own.everywhere();
    let (result, verbs) = own.verbs(
        |_| (),
        |repo, network| discard::discard(repo, network, &["lib-here".into()]),
    );
    assert_eq!((result, own.everywhere()), (Ok(()), before));
    assert_eq!(verbs, ["rev-parse", "ls-files"]);
    assert!(!sub.join(".git").exists());
}

/// `-lib` is one that the core gives to no git.
#[test]
fn a_submodule_with_a_refused_path_does_not_keep_the_others_from_going_back() {
    let own = Super::new("sub-discard-refused");
    let lib = own.source("lib");
    let good = own.add(&lib, "good");
    let bad = own.folder("-lib");
    own.git(
        &own.fixture.repo,
        &["clone", "-q", "--", "../lib", "./-lib"],
    );
    own.git(&bad, &["checkout", "-q", "--detach"]);
    own.point("-lib", &own.head(&bad));
    own.write_entry("bad", "-lib", "../lib");
    own.commit_entries();
    let recorded = own.head(&good);
    let moved = [&good, &bad].map(|folder| {
        let here = own.commit_here(folder);
        own.git(folder, &["checkout", "-q", &here]);
        here
    });
    own.fixture.write("file", "mine\n");
    let result = own.discard(&["-lib", "file", "good"]);
    let failures = failures(result.map(|()| Vec::new()));
    assert_eq!(failures.len(), 1, "{failures:?}");
    assert_eq!(failures[0].0, "-lib");
    assert_eq!(own.head(&good), recorded);
    assert_eq!(own.head(&bad), moved[1]);
    assert_eq!(own.fixture.kinds(), [Kind::Discard]);
    assert_eq!(own.fixture.run(&["diff", "--name-only", "--", "file"]), "");
}

/// No submodule moves after a cancel, or when the files could not be discarded.
#[test]
fn a_submodule_moves_only_after_the_files() {
    let has_waited = Cell::new(false);
    for last in 1.. {
        let own = Super::new("sub-discard-cancel");
        let lib = own.source("lib");
        let sub = own.add(&lib, "lib-here");
        let moved = own.commit_here(&sub);
        own.git(&sub, &["checkout", "-q", &moved]);
        own.fixture.write("file", "mine\n");
        let before = own.everywhere();
        let gits = Cell::new(0);
        let mut prepare = |_: &mut _| {
            gits.set(gits.get() + 1);
            if gits.get() == last {
                own.fixture.cancel.cancel();
            }
        };
        let paths = ["file".to_owned(), "lib-here".to_owned()];
        let result = own.fixture.with_prepared(&mut prepare, |repo| {
            discard::discard(repo, &own.network, &paths)
        });
        if gits.get() < last {
            assert_eq!(result, Ok(()));
            assert_ne!(own.head(&sub), moved);
            break;
        }
        assert_eq!(result, Err(OpsError::Git(GitError::Cancelled)), "{last}");
        // The checkout itself may be done.
        if own.fixture.kinds().is_empty() {
            assert_eq!(own.everywhere(), before, "{last}");
        } else {
            assert_eq!(own.fixture.run(&["diff", "--name-only", "--", "file"]), "");
            has_waited.set(has_waited.get() || own.head(&sub) == moved);
        }
    }

    assert!(has_waited.get());

    let own = Super::new("sub-discard-failed");
    let lib = own.source("lib");
    let sub = own.add(&lib, "lib-here");
    let moved = own.commit_here(&sub);
    own.git(&sub, &["checkout", "-q", &moved]);
    let result = own.discard(&["missing", "lib-here"]);
    assert!(has_failed(&result), "{result:?}");
    assert_eq!(own.head(&sub), moved);
    assert!(own.fixture.kinds().is_empty());
}

/// Git would take the repository around it for that of the submodule. And a link in it leads out.
#[test]
fn a_discard_touches_no_submodule_that_is_not_one() {
    let own = Super::new("sub-discard-own");
    let lib = own.source("lib");
    let sub = own.add(&lib, "lib-here");
    fs::write(sub.join(".git"), "gitdir: ../.git\n").unwrap();
    let before = own.everywhere();
    assert_eq!(own.discard(&["lib-here"]), not_own("lib-here").map(drop));
    assert_eq!(own.everywhere(), before);

    let own = Super::with_links("sub-discard-link", Links::Refuse);
    let lib = own.source("lib");
    let sub = own.add(&lib, "lib-here");
    let moved = own.commit_here(&sub);
    own.git(&sub, &["checkout", "-q", &moved]);
    let outside = own.fixture.folder.join("outside");
    fs::create_dir(&outside).unwrap();
    link_folder(&outside, &sub.join("link"));
    let refused = OpsError::PathInsideLink("lib-here/link".into());
    own.fixture.write("file", "mine\n");
    assert_eq!(own.discard(&["file", "lib-here"]), Err(refused));
    assert_eq!(own.head(&sub), moved);
    assert_eq!(own.fixture.kinds(), [Kind::Discard]);
}

// MARK: - Cost

/// The user waits for each git. Those that a cancel stops, and the others.
#[test]
fn a_change_of_a_submodule_starts_no_git_that_it_does_not_need() {
    let rows: [(&str, usize, usize, Operation); 11] = [
        // Those of an update, and before it the top and the entries.
        ("discard of one", 11, 0, &|repo, network| {
            discard::discard(repo, network, &["lib".into()])
        }),
        // And for the files the changes, what git is in the middle of, and the discard.
        ("discard with a file", 14, 0, &|repo, network| {
            repo.journal = None;
            discard::discard(repo, network, &["file".into(), "lib".into()])
        }),
        ("update, up to date", 12, 0, &|repo, network| {
            let request = Update {
                recursive: false,
                ..request(&["lib"])
            };
            submodules::update(repo, network, &request).map(drop)
        }),
        ("update with a fetch", 17, 0, &|repo, network| {
            let request = Update {
                recursive: false,
                ..request(&["behind"])
            };
            submodules::update(repo, network, &request).map(drop)
        }),
        ("update with a clone", 12, 0, &|repo, network| {
            let request = Update {
                recursive: false,
                ..request(&["new"])
            };
            submodules::update(repo, network, &request).map(drop)
        }),
        ("auto update of nothing", 3, 0, &|repo, network| {
            let mut before = BTreeMap::new();
            for path in ["behind", "lib", "new"] {
                let id = repo.gits.run(&["rev-parse", &format!(":{path}")]).unwrap();
                let id = String::from_utf8(id).unwrap().trim().to_owned();
                before.insert(path.to_owned(), id);
            }
            submodules::auto_update(repo, network, &before).map(drop)
        }),
        ("add", 16, 0, &|repo, network| {
            submodules::add(repo, network, "../lib", "more", None, false)
        }),
        ("sync", 7, 0, &|repo, _| submodules::sync(repo, &[])),
        ("remove", 7, 1, &|repo, _| {
            submodules::remove(repo, "lib", false)
        }),
        ("set url", 4, 0, &|repo, _| {
            submodules::set_url(repo, "lib", "../lib")
        }),
        ("set branch", 2, 0, &|repo, _| {
            submodules::set_branch(repo, "lib", Some("main"))
        }),
    ];
    for links in BOTH {
        for (name, expected, late, operation) in rows {
            let own = Super::with_links("sub-gits", links);
            let lib = own.source("lib");
            own.add(&lib, "lib");
            own.add(&lib, "behind");
            own.point("behind", &own.commit(&lib, "2\n"));
            own.write_entry("new", "new", "../lib");
            own.point("new", &own.head(&lib));
            own.fixture.run(&["add", ".gitmodules"]);
            let gits = Cell::new(0);
            let mut prepare = |_: &mut _| gits.set(gits.get() + 1);
            let result = own
                .fixture
                .with_prepared(&mut prepare, |repo| operation(repo, &own.network));
            assert_eq!(result, Ok(()), "{name}");
            let own_gits = if name.starts_with("auto") { 3 } else { 0 };
            let started = (gits.get() - own_gits, own.fixture.late_gits.get());
            assert_eq!(started, (expected, late), "{name} {links:?}");
        }
    }
}
