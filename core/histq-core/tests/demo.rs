//! The repository of the tour: what is in it, and that its removal takes nothing else away.
//!
//! Every folder here, also those that stand for a home, is in the folder of a fixture: a guard that lets something
//! through must not reach anything of the user.

mod repository;

use std::array;
use std::cell::Cell;
use std::collections::BTreeMap;
use std::ffi::OsString;
use std::fs;
use std::path::{MAIN_SEPARATOR_STR, Path, PathBuf};

use histq_core::git_env::listings::Gits;
use histq_core::ops::OpsError;
use histq_core::ops::demo::{DATES, Demo, NoDemo, create, remove, sweep};
use histq_core::process::{CancelToken, GitCommand, GitError};

use repository::{Fixture, link_folder, read_files};

const MARKER: &str = ".histq-demo";

fn text(path: &Path) -> String {
    path.to_str().unwrap().into()
}

/// Where the demos of `fixture` are.
fn parent(fixture: &Fixture) -> PathBuf {
    fixture.folder.join("Onboarding")
}

fn files(folder: &Path) -> BTreeMap<String, (u32, Vec<u8>)> {
    let mut files = BTreeMap::new();
    read_files(folder, "", &mut files);
    files
}

// MARK: - Create

/// An hour apart, in two zones.
fn dates() -> [String; DATES] {
    array::from_fn(|at| {
        let zone = ["+0530", "-0330"][at % 2];
        format!("{} {zone}", 1_700_000_000 + 3600 * at)
    })
}

/// `prepare` gets each git with its number, from 1 on.
fn make(
    fixture: &Fixture,
    cancel: &CancelToken,
    mut prepare: impl FnMut(usize, &mut GitCommand),
) -> Result<Demo, OpsError> {
    let mut number = 0;
    let mut new = || {
        number += 1;
        let mut git = fixture.git();
        git.program.clone_from(&fixture.program);
        prepare(number, &mut git);
        git
    };
    let mut gits = Gits {
        new: &mut new,
        cancel,
    };
    create(&mut gits, &text(&parent(fixture)), &dates())
}

/// The ids hold the content, the authors, the messages, the dates and the order of all commits. The builder that the Mac
/// app had before gave the same ones for the same dates.
const REFS: [&str; 6] = [
    "0bdbdf9857837f37a988c1c46e54e5bde0fa233d refs/heads/feature/login",
    "f48197ed5f80a1862130e779ec1031d2313bc786 refs/heads/feature/search",
    "9f21930daa2e7e8eb5302d89b40edd1b741265af refs/heads/fix/typo",
    "a5df2b86d32365c64f3695cdee5666f8300405cb refs/heads/main",
    "24a25b487b19928796e3fbe6459a3b978ff37856 refs/stash",
    "06913fa5487634e18cada946937e86fe711a0242 refs/tags/v1.0",
];

#[test]
fn a_demo_is_the_same_whatever_the_user_has_set() {
    let mut fixture = Fixture::new("demo");
    fixture.commit("keep", "1\n", "Keep");
    let before = fixture.everything();
    let template = fixture.folder.join("template");
    let hooks = template.join("hooks");
    fs::create_dir_all(&hooks).unwrap();
    for hook in ["pre-commit", "commit-msg", "post-checkout"] {
        let hook = hooks.join(hook);
        fs::write(&hook, "#!/bin/sh\nexit 1\n").unwrap();
        #[cfg(unix)]
        set_mode(&hook, 0o700);
    }
    // Git can come with a template of its own, which it copies into each new repository.
    let own = "[commit]\n\tgpgSign = true\n[tag]\n\tgpgSign = true\n[core]\n\tautocrlf = true\n";
    fs::write(template.join("config"), own).unwrap();
    let template = format!("init.templateDir={}", text(&template));
    let config = fixture.folder.join("config");
    let hooks = text(&hooks).replace('\\', "/");
    let hostile = format!(
        "[commit]\n\tgpgSign = true\n[tag]\n\tgpgSign = true\n[gpg]\n\tprogram = no-such-gpg\n\
         [init]\n\tdefaultBranch = trunk\n[core]\n\thooksPath = {hooks}\n\tautocrlf = true\n\
         [merge]\n\tff = only\n[user]\n\tname = Eve\n"
    );
    fs::write(&config, hostile).unwrap();
    let git_folder = fixture.repo.join(".git");
    let variables: [(&str, OsString); 8] = [
        ("GIT_CONFIG_GLOBAL", config.into()),
        ("GIT_CONFIG_PARAMETERS", "'commit.gpgsign'='true'".into()),
        ("GIT_DIR", git_folder.clone().into()),
        ("GIT_WORK_TREE", fixture.repo.clone().into()),
        ("GIT_INDEX_FILE", git_folder.join("index").into()),
        ("GIT_AUTHOR_DATE", "1600000000 +0000".into()),
        ("XDG_CONFIG_HOME", fixture.folder.join("xdg").into()),
        ("HOME", fixture.folder.join("me").into()),
    ];
    let prepare = |_, git: &mut GitCommand| {
        git.args.extend(["-c", &template].map(Into::into));
        git.env
            .retain(|(name, _)| variables.iter().all(|(own, _)| name != own));
        let variables = variables.iter().cloned();
        git.env
            .extend(variables.map(|(name, value)| (name.into(), value)));
    };
    let demo = make(&fixture, &CancelToken::new(), prepare).unwrap();
    assert_eq!(fixture.everything(), before);

    let parent = parent(&fixture);
    assert_eq!(demo.folder.parent(), Some(&*parent));
    let name = demo.folder.file_name().unwrap().to_str().unwrap();
    let digits = name.strip_prefix("demo-").unwrap();
    let is_digit = |c| matches!(c, '0'..='9' | 'a'..='f');
    assert!(digits.len() == 8 && digits.chars().all(is_digit), "{name}");
    assert_eq!(demo.repo, demo.folder.join("histq-demo"));
    assert_eq!(fs::read(demo.folder.join(MARKER)).unwrap(), b"");

    fixture.repo.clone_from(&demo.repo);
    let refs = fixture.run(&["for-each-ref", "--format=%(objectname) %(refname)"]);
    assert_eq!(refs.lines().collect::<Vec<_>>(), REFS);
    assert_eq!(fixture.run(&["symbolic-ref", "HEAD"]), "refs/heads/main");
    assert_eq!(
        fixture.run(&["write-tree"]),
        "b577ebd7e2002bcc904292111f5a7feb3a95359b"
    );
    let status = ["status", "--porcelain", "-uall"];
    assert_eq!(fixture.run(&status), "M  src/app.swift\n?? notes.txt");
    let notes = fs::read(demo.repo.join("notes.txt")).unwrap();
    assert_eq!(notes, b"Ideas for the next release.\n");
    let worktrees = fixture.run(&["worktree", "list", "--porcelain"]);
    assert_eq!(worktrees.matches("worktree ").count(), 2);
    assert!(worktrees.contains("/histq-demo-fix-typo\n"), "{worktrees}");
    assert!(worktrees.ends_with("branch refs/heads/fix/typo"));
    fixture.repo = demo.folder.join("histq-demo-fix-typo");
    assert_eq!(fixture.run(&status), "");
    // Git wrote this one, and a status does not tell the line ends.
    let readme = fs::read(fixture.repo.join("README.md")).unwrap();
    assert!(!readme.contains(&b'\r'));

    let home = text(&fixture.folder.join("me"));
    let removed = remove(&text(&demo.folder), &text(&parent), &[&home]);
    assert_eq!(removed, Ok(()));
    assert_eq!(fs::read_dir(&parent).unwrap().count(), 0);
}

/// With the demo of somebody else, which must stay.
fn with_neighbor(name: &str) -> Fixture {
    let fixture = Fixture::new(name);
    mark(&parent(&fixture).join("demo-other"));
    fixture
}

fn assert_only_neighbor(fixture: &Fixture, what: &str) {
    let entries = fs::read_dir(parent(fixture)).unwrap();
    let names: Vec<_> = entries.map(|entry| entry.unwrap().file_name()).collect();
    assert_eq!(names, ["demo-other"], "{what}");
    let marker = parent(fixture).join("demo-other").join(MARKER);
    assert!(marker.is_file(), "{what}");
}

fn cancel_at(wanted: usize, cancel: &CancelToken) -> impl FnMut(usize, &mut GitCommand) {
    move |number, git| {
        if number == wanted {
            let cancel = cancel.clone();
            git.on_started = Some(Box::new(move |_| {
                cancel.cancel();
                Ok(())
            }));
        }
    }
}

/// With a real git at some places, and with a program that does nothing at each one before the worktree is made.
#[test]
fn a_demo_that_is_stopped_leaves_nothing() {
    let mut fixture = with_neighbor("demo-stopped");
    let count = Cell::new(0);
    let demo = make(&fixture, &CancelToken::new(), |number, _| count.set(number)).unwrap();
    fs::remove_dir_all(&demo.folder).unwrap();
    let count = count.get();
    let stop = |fixture: &Fixture, number| {
        let cancel = CancelToken::new();
        let result = make(fixture, &cancel, cancel_at(number, &cancel));
        // The last git can have ended before the cancel reached it.
        if number == count
            && let Ok(demo) = &result
        {
            fs::remove_dir_all(&demo.folder).unwrap();
        } else {
            assert_eq!(result, Err(GitError::Cancelled.into()), "{number}");
        }
        assert_only_neighbor(fixture, &number.to_string());
    };
    for number in [1, 2, 3, count / 2, count - 3, count - 2, count - 1, count] {
        stop(&fixture, number);
    }
    if cfg!(unix) {
        fixture.program = "/usr/bin/true".into();
        // The files of a worktree that is not there cannot be written.
        (1..count - 3).for_each(|number| stop(&fixture, number));
    }

    let cancel = CancelToken::new();
    cancel.cancel();
    let result = make(&fixture, &cancel, |_, _| ());
    assert_eq!(result, Err(GitError::Cancelled.into()));
    assert_only_neighbor(&fixture, "before the start");
    fixture.program = fixture.folder.join("no-git");
    let result = make(&fixture, &CancelToken::new(), |_, _| ());
    let is_git_missing = matches!(result, Err(OpsError::Git(GitError::LaunchFailed(_))));
    assert!(is_git_missing, "{result:?}");
    assert_only_neighbor(&fixture, "without git");
}

/// The home folder can be a repository, and a second instance of the app can sweep the demo while it is made.
#[test]
fn a_repository_around_a_demo_is_left_alone() {
    let fixture = Fixture::new("demo-around");
    fixture.commit("keep", "1\n", "Keep");
    fixture.write("mine", "mine\n");
    let before = fixture.everything();
    let parent = fixture.repo.join("Onboarding");
    for wanted in 2..8 {
        let mut number = 0;
        let mut new = || {
            number += 1;
            if number == wanted {
                let demo = fs::read_dir(&parent).unwrap().next().unwrap();
                let git_folder = demo.unwrap().path().join("histq-demo/.git");
                fs::remove_dir_all(git_folder).unwrap();
            }
            fixture.git()
        };
        let mut gits = Gits {
            new: &mut new,
            cancel: &CancelToken::new(),
        };
        let result = create(&mut gits, &text(&parent), &dates());
        assert_eq!(fixture.everything(), before, "{wanted}");
        assert!(matches!(result, Err(OpsError::Git(_))), "{result:?}");
    }
}

/// Another folder stands in the place of the new one when the demo fails.
#[test]
fn a_folder_that_is_not_the_new_one_stays() {
    let fixture = Fixture::new("demo-replaced");
    let cancel = CancelToken::new();
    let moved = fixture.folder.join("moved");
    let place = Cell::new(PathBuf::new());
    let result = make(&fixture, &cancel, |number, _| {
        if number == 2 {
            let folder = fs::read_dir(parent(&fixture)).unwrap().next().unwrap();
            let folder = folder.unwrap().path();
            fs::rename(&folder, &moved).unwrap();
            mark(&folder);
            place.set(folder);
            cancel.cancel();
        }
    });
    assert_eq!(result, Err(GitError::Cancelled.into()));
    assert!(place.take().join(MARKER).is_file());
    assert!(moved.join(MARKER).is_file());
}

// MARK: - Remove

/// Makes `folder` with the file of a demo and another one.
fn mark(folder: &Path) {
    fs::create_dir_all(folder.join("repo")).unwrap();
    fs::write(folder.join("repo/file"), "1\n").unwrap();
    fs::write(folder.join(MARKER), "").unwrap();
}

fn refused(reason: NoDemo, path: &str) -> OpsError {
    OpsError::DemoRefused {
        reason,
        path: path.into(),
    }
}

/// How the folder of a fixture is changed before; in it the folder to remove, its parent and a home; and why it stays.
/// There are `demos/demo-1` and `other/demo-2`.
type Refusal = (fn(&Path), &'static str, &'static str, &'static str, NoDemo);

/// Takes the file of `demos/demo-1` away, and gives its path.
fn without_marker(top: &Path) -> PathBuf {
    let marker = top.join("demos/demo-1").join(MARKER);
    fs::remove_file(&marker).unwrap();
    marker
}

const DEMO: &str = "demos/demo-1";

const REFUSALS: &[Refusal] = &[
    (
        |top| drop(without_marker(top)),
        DEMO,
        "demos",
        "me",
        NoDemo::NotADemo,
    ),
    (
        |top| fs::create_dir(without_marker(top)).unwrap(),
        DEMO,
        "demos",
        "me",
        NoDemo::NotADemo,
    ),
    (
        |top| link_folder(&top.join("other"), &without_marker(top)),
        DEMO,
        "demos",
        "me",
        NoDemo::NotADemo,
    ),
    #[cfg(unix)]
    (
        |top| {
            let target = top.join("other/demo-2").join(MARKER);
            std::os::unix::fs::symlink(target, without_marker(top)).unwrap();
        },
        DEMO,
        "demos",
        "me",
        NoDemo::NotADemo,
    ),
    (
        |top| link_folder(&top.join("other/demo-2"), &top.join("demos/demo-2")),
        "demos/demo-2",
        "demos",
        "me",
        NoDemo::NotADemo,
    ),
    (
        |top| link_folder(&top.join("other/demo-2"), &top.join("demos/demo-2")),
        "demos/demo-2/",
        "demos",
        "me",
        NoDemo::NotADemo,
    ),
    (|_| (), "demos/gone", "demos", "me", NoDemo::NotADemo),
    (
        |_| (),
        "demos/demo-1/.histq-demo",
        DEMO,
        "me",
        NoDemo::NotADemo,
    ),
    (
        |top| link_folder(&top.join("demos"), &top.join("linked")),
        "linked/demo-1",
        "linked",
        "me",
        NoDemo::LinkOnPath,
    ),
    (
        |top| link_folder(&top.join("demos"), &top.join("linked")),
        "linked/demo-1",
        "demos",
        "me",
        NoDemo::LinkOnPath,
    ),
    (
        |top| {
            mark(&top.join("real/demos/demo-1"));
            link_folder(&top.join("real"), &top.join("linked"));
        },
        "linked/demos/demo-1",
        "linked/demos",
        "me",
        NoDemo::LinkOnPath,
    ),
    (|_| (), "other/demo-2", "demos", "me", NoDemo::WrongParent),
    (
        |top| mark(&top.join("demos/sub/demo-1")),
        "demos/sub/demo-1",
        "demos",
        "me",
        NoDemo::WrongParent,
    ),
    (
        |top| mark(&top.join("demos")),
        "demos",
        "demos",
        "me",
        NoDemo::WrongParent,
    ),
    (
        |_| (),
        "demos/../other/demo-2",
        "demos",
        "me",
        NoDemo::WrongParent,
    ),
    (|_| (), DEMO, "demos", DEMO, NoDemo::ProtectedFolder),
    (
        |_| (),
        DEMO,
        "demos",
        "demos/demo-1/users/me",
        NoDemo::ProtectedFolder,
    ),
    (
        |_| (),
        DEMO,
        "demos",
        "demos/x/../demo-1/me/",
        NoDemo::ProtectedFolder,
    ),
    // The home is known by another name.
    (
        |top| link_folder(&top.join("demos/demo-1/repo"), &top.join("linked")),
        DEMO,
        "demos",
        "linked",
        NoDemo::ProtectedFolder,
    ),
    #[cfg(any(windows, target_os = "macos"))]
    (
        |_| (),
        DEMO,
        "demos",
        "demos/DEMO-1/repo",
        NoDemo::ProtectedFolder,
    ),
    #[cfg(target_os = "macos")]
    (
        |top| mark(&top.join("demos/demo-\u{E9}")),
        "demos/demo-\u{E9}",
        "demos",
        "demos/demo-e\u{301}/me",
        NoDemo::ProtectedFolder,
    ),
];

#[test]
fn what_may_not_be_a_demo_stays() {
    for (row, &(prepare, folder, parent, home, reason)) in REFUSALS.iter().enumerate() {
        let fixture = Fixture::new("demo-refused");
        mark(&fixture.folder.join(DEMO));
        mark(&fixture.folder.join("other/demo-2"));
        prepare(&fixture.folder);
        let before = files(&fixture.folder);
        let at = |name: &str| {
            let name = name.replace('/', MAIN_SEPARATOR_STR);
            text(&fixture.folder) + MAIN_SEPARATOR_STR + &name
        };
        let folder = at(folder);
        let result = remove(&folder, &at(parent), &[&at("me"), &at(home)]);
        assert_eq!(result, Err(refused(reason, &folder)), "{row}");
        assert_eq!(files(&fixture.folder), before, "{row}");
    }
    // These would count from the folder of this process.
    let fixture = Fixture::new("demo-relative");
    let home = text(&fixture.folder.join("me"));
    for (folder, parent) in [(DEMO, "demos"), ("", "")] {
        let result = remove(folder, parent, &[&home]);
        assert_eq!(result, Err(refused(NoDemo::WrongParent, folder)));
    }
}

#[test]
fn a_demo_goes_however_it_is_written_and_nothing_else_does() {
    let mut spellings = vec![
        (DEMO, "demos"),
        ("demos/demo-1/", "demos/"),
        ("demos//./demo-1/x/..", "other/../demos"),
        // The parent is another name of the folder that the demo is in.
        (DEMO, "linked"),
    ];
    if cfg!(any(windows, target_os = "macos")) {
        spellings.push((DEMO, "DEMOS"));
    }
    for (folder, parent) in spellings {
        let fixture = Fixture::new("demo-remove");
        let top = &fixture.folder;
        mark(&top.join(DEMO));
        fs::create_dir(top.join("demos/demo-2")).unwrap();
        fs::write(top.join("demos/demo-2/file"), "1\n").unwrap();
        mark(&top.join("demos/demo-3"));
        mark(&top.join("other"));
        link_folder(&top.join("demos"), &top.join("linked"));
        let mut before = files(top);
        before.retain(|path, _| !path.starts_with("demos/demo-1/"));

        link_folder(&top.join("other"), &top.join("demos/demo-1/link"));
        link_folder(&top.join("other"), &top.join("demos/demo-1/repo/link"));
        #[cfg(unix)]
        {
            let link = top.join("demos/demo-1/file");
            std::os::unix::fs::symlink(top.join("other/repo/file"), link).unwrap();
        }
        // As the objects of git.
        let object = top.join("demos/demo-1/repo/object");
        fs::write(&object, "1\n").unwrap();
        let mut permissions = fs::metadata(&object).unwrap().permissions();
        permissions.set_readonly(true);
        fs::set_permissions(&object, permissions).unwrap();

        let at = |name: &str| {
            let name = name.replace('/', MAIN_SEPARATOR_STR);
            text(top) + MAIN_SEPARATOR_STR + &name
        };
        let result = remove(&at(folder), &at(parent), &[&at("me")]);
        assert_eq!(result, Ok(()), "{folder} {parent}");
        assert!(!top.join(DEMO).exists(), "{folder}");
        assert_eq!(files(top), before, "{folder} {parent}");
    }
}

/// While it lives, the system does not let the file go.
struct Held {
    #[cfg(unix)]
    folder: PathBuf,
    #[cfg(windows)]
    _file: fs::File,
}

impl Held {
    #[cfg(unix)]
    fn new(file: &Path) -> Self {
        let folder = file.parent().unwrap().to_owned();
        set_mode(&folder, 0o500);
        Self { folder }
    }

    #[cfg(windows)]
    fn new(file: &Path) -> Self {
        use std::os::windows::fs::OpenOptionsExt;

        let file = fs::OpenOptions::new().read(true).share_mode(0).open(file);
        Self {
            _file: file.unwrap(),
        }
    }
}

#[cfg(unix)]
impl Drop for Held {
    fn drop(&mut self) {
        set_mode(&self.folder, 0o700);
    }
}

#[cfg(unix)]
fn set_mode(path: &Path, mode: u32) {
    use std::os::unix::fs::PermissionsExt;

    fs::set_permissions(path, fs::Permissions::from_mode(mode)).unwrap();
}

#[test]
fn a_removal_that_stopped_can_be_done_again() {
    let fixture = Fixture::new("demo-halfway");
    let parent = parent(&fixture);
    let folder = parent.join("demo-1");
    mark(&folder);
    let home = text(&fixture.folder.join("me"));
    let held = Held::new(&folder.join("repo/file"));
    let result = remove(&text(&folder), &text(&parent), &[&home]);
    assert!(matches!(result, Err(OpsError::Disk { .. })), "{result:?}");
    assert!(folder.join(MARKER).is_file() && folder.join("repo/file").exists());
    drop(held);
    assert_eq!(sweep(&text(&parent), &[&home]), Ok(Vec::new()));
    assert!(parent.exists() && !folder.exists());
}

#[test]
fn a_sweep_takes_only_marked_demos() {
    let fixture = Fixture::new("demo-sweep");
    let top = &fixture.folder;
    let parent = parent(&fixture);
    let home = text(&top.join("me"));
    let homes = [&*home];
    // There is none yet, and a file is none.
    assert_eq!(sweep(&text(&parent), &homes), Ok(Vec::new()));
    fs::write(top.join("file"), "").unwrap();
    assert_eq!(sweep(&text(&top.join("file")), &homes), Ok(Vec::new()));

    for name in ["demo-1", "demo-3", "keep-me", "Demo-4"] {
        mark(&parent.join(name));
    }
    mark(&top.join("target"));
    fs::create_dir(parent.join("demo-2")).unwrap();
    fs::write(parent.join("demo-2/file"), "1\n").unwrap();
    fs::write(parent.join("demo-file"), "1\n").unwrap();
    link_folder(&top.join("target"), &parent.join("demo-link"));
    let linked = top.join("linked");
    link_folder(&parent, &linked);
    let mut expected = files(top);
    let refusal = refused(NoDemo::LinkOnPath, &text(&linked));
    assert_eq!(sweep(&text(&linked), &homes), Err(refusal));
    assert_eq!(files(top), expected);

    let mut left = sweep(&text(&parent), &homes).unwrap();
    left.sort_by(|(one, _), (other, _)| one.cmp(other));
    let left = left.into_iter().map(|(path, error)| {
        let OpsError::DemoRefused { reason, .. } = error else {
            panic!("{error:?}");
        };
        let name = Path::new(&path).file_name().unwrap().to_owned();
        (name.into_string().unwrap(), reason)
    });
    let stay = ["demo-2", "demo-file", "demo-link"];
    let stay = stay.map(|name| (name.to_owned(), NoDemo::NotADemo));
    assert_eq!(left.collect::<Vec<_>>(), stay);
    let is_gone = |path: &str| {
        path.starts_with("Onboarding/demo-1/") || path.starts_with("Onboarding/demo-3/")
    };
    expected.retain(|path, _| !is_gone(path));
    assert_eq!(files(top), expected);
}
