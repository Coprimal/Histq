//! Clones of folders, and what one that failed leaves behind.

mod repository;
#[cfg(unix)]
mod script;

use std::ffi::OsString;
use std::fs;
use std::path::{Path, PathBuf};

use histq_core::ops::clone::{Left, clone};
use histq_core::ops::{NameKind, OpsError};
use histq_core::process::{CancelToken, GitCommand, GitError, GitOutput};

use repository::Fixture;

/// The repository of `fixture` is what is cloned.
fn with_source(name: &str) -> Fixture {
    let fixture = Fixture::new(name);
    fixture.commit("file", "1\n", "Add");
    fixture
}

fn new_folder(fixture: &Fixture) -> PathBuf {
    fixture.folder.join("new")
}

/// As the apps run it: beside the new folder.
fn run(
    fixture: &Fixture,
    url: &str,
    folder: &Path,
    refuse: bool,
    prepare: impl FnOnce(&mut GitCommand),
    cancel: &CancelToken,
) -> Result<(), OpsError> {
    let mut git = fixture.git();
    git.program.clone_from(&fixture.program);
    git.cwd.clone_from(&fixture.folder);
    prepare(&mut git);
    let start = |git: GitCommand| -> Result<GitOutput, GitError> { git.run(cancel) };
    let folder = folder.to_str().unwrap();
    clone(git, url, folder, refuse, cancel, start)
}

fn clone_source(fixture: &Fixture, refuse: bool) -> Result<(), OpsError> {
    let url = fixture.repo.to_str().unwrap();
    let cancel = CancelToken::new();
    run(fixture, url, &new_folder(fixture), refuse, |_| (), &cancel)
}

#[test]
fn a_clone_goes_only_where_nothing_is_when_the_host_says_so() {
    let fixture = with_source("clone-existing");
    let new = new_folder(&fixture);
    let read = || fs::read(new.join("file")).unwrap();
    let exists = Err(OpsError::FolderExists(new.to_str().unwrap().into()));
    // A folder that is empty: git takes it.
    fs::create_dir(&new).unwrap();
    assert_eq!(clone_source(&fixture, true), exists);
    assert_eq!(fs::read_dir(&new).unwrap().count(), 0);
    assert_eq!(clone_source(&fixture, false), Ok(()));
    assert_eq!(read(), b"1\n");

    // One with something in it: git refuses it itself, and leaves it.
    fs::write(new.join("file"), "own\n").unwrap();
    assert_eq!(clone_source(&fixture, true), exists);
    let result = clone_source(&fixture, false);
    assert!(repository::has_failed(&result), "{result:?}");
    assert_eq!(read(), b"own\n");

    fs::remove_dir_all(&new).unwrap();
    assert_eq!(clone_source(&fixture, true), Ok(()));
    assert_eq!(read(), b"1\n");

    #[cfg(unix)]
    for target in ["elsewhere", "nowhere"] {
        fs::remove_dir_all(&new)
            .or_else(|_| fs::remove_file(&new))
            .unwrap();
        fs::create_dir_all(fixture.folder.join("elsewhere")).unwrap();
        std::os::unix::fs::symlink(target, &new).unwrap();
        assert_eq!(clone_source(&fixture, true), exists);
        let with_slash = fixture.folder.join("new/");
        let cancel = CancelToken::new();
        let url = fixture.repo.to_str().unwrap();
        let result = run(&fixture, url, &with_slash, true, |_| (), &cancel);
        assert_eq!(result, exists);
        assert!(!fixture.folder.join("nowhere").exists());
        let elsewhere = fs::read_dir(fixture.folder.join("elsewhere"));
        assert_eq!(elsewhere.unwrap().count(), 0);
    }
}

#[test]
fn a_url_is_no_option_and_no_command() {
    let fixture = with_source("clone-url");
    let new = new_folder(&fixture);
    let cancel = CancelToken::new();
    let marker = fixture.folder.join("ran");
    let marker = marker.to_str().unwrap();
    let url = format!("ext::touch {marker}");
    let result = run(&fixture, &url, &new, true, |_| (), &cancel);
    assert!(repository::has_failed(&result), "{result:?}");
    let option = format!("--upload-pack=touch {marker}");
    for (url, shown) in [
        ("", ""),
        (&option, &option),
        ("https://a:b@x.invalid/\n", "https://x.invalid/\n"),
    ] {
        let result = run(&fixture, url, &new, true, |_| (), &cancel);
        let (what, value) = (NameKind::RemoteUrl, shown.into());
        assert_eq!(result, Err(OpsError::InvalidName { what, value }));
    }
    assert!(!fs::exists(marker).unwrap() && !new.exists());

    cancel.cancel();
    let url = fixture.repo.to_str().unwrap();
    let result = run(&fixture, url, &new, true, |_| (), &cancel);
    assert_eq!(result, Err(GitError::Cancelled.into()));
    assert!(!new.exists());
}

/// Git leaves the new repository there, without its files.
#[test]
fn a_clone_that_cannot_write_its_files_says_what_stays() {
    let fixture = with_source("clone-checkout");
    let new = new_folder(&fixture);
    fixture.commit(".gitattributes", "file filter=broken\n", "Filter");
    let url = fixture.repo.to_str().unwrap();
    let broken = |git: &mut GitCommand| {
        for (name, value) in [
            ("GIT_CONFIG_COUNT", "2"),
            ("GIT_CONFIG_KEY_0", "filter.broken.smudge"),
            ("GIT_CONFIG_VALUE_0", "false"),
            ("GIT_CONFIG_KEY_1", "filter.broken.required"),
            ("GIT_CONFIG_VALUE_1", "true"),
        ] {
            git.env.push((OsString::from(name), OsString::from(value)));
        }
    };
    let cancel = CancelToken::new();
    let result = run(&fixture, url, &new, false, broken, &cancel);
    let Err(OpsError::CloneLeft { path, left, error }) = result else {
        panic!("{result:?}");
    };
    assert_eq!((Path::new(&path), left), (&*new, Left::ByGit));
    assert!(repository::has_failed(&Err::<(), _>(*error)));
    assert!(new.join(".git").exists());

    fs::remove_dir_all(&new).unwrap();
    let result = run(&fixture, url, &new, true, broken, &cancel);
    assert!(repository::has_failed(&result), "{result:?}");
    assert!(!new.exists());
}

#[cfg(unix)]
mod unfinished {
    use std::thread;
    use std::time::Duration;

    use super::*;

    /// A git that runs `script`, with the new folder in `$NEW`, and then says no.
    fn with_git(name: &str, script: &str) -> Fixture {
        let mut fixture = with_source(name);
        let git = fixture.folder.join("git");
        let outside = fixture.folder.join("outside");
        fs::create_dir(&outside).unwrap();
        fs::write(outside.join("x"), "1\n").unwrap();
        let outside = outside.display();
        let script = format!("NEW=$5; OUTSIDE='{outside}'\n{script}\nexit 1");
        script::write(&git, &script);
        fixture.program = git;
        fixture
    }

    #[test]
    fn a_clone_that_is_stopped_leaves_nothing_or_says_so() {
        for refuse in [true, false] {
            for is_cancel in [true, false] {
                let hangs = "mkdir -p \"$NEW/.git\"; echo 1 > \"$NEW/.git/x\"; chmod 400 \"$NEW/.git/x\"; exec sleep 60";
                let fixture = with_git("clone-stopped", hangs);
                let new = new_folder(&fixture);
                let cancel = CancelToken::new();
                let result = thread::scope(|scope| {
                    if is_cancel {
                        scope.spawn(|| {
                            while !new.join(".git/x").exists() {
                                thread::sleep(Duration::from_millis(5));
                            }
                            cancel.cancel();
                        });
                    }
                    let prepare = |git: &mut GitCommand| {
                        git.timeout = (!is_cancel).then_some(Duration::from_secs(2));
                    };
                    run(&fixture, "x", &new, refuse, prepare, &cancel)
                });
                let error = if is_cancel {
                    GitError::Cancelled
                } else {
                    GitError::Timeout
                };
                let expected = if refuse {
                    error.into()
                } else {
                    OpsError::CloneLeft {
                        path: new.to_str().unwrap().into(),
                        left: Left::ByGit,
                        error: Box::new(error.into()),
                    }
                };
                assert_eq!(result, Err(expected), "{refuse} {is_cancel}");
                assert_eq!(new.exists(), !refuse);
            }
        }
    }

    /// Two clones into one folder at the same time: the second one takes nothing from the first.
    #[test]
    fn the_folder_is_taken_before_git_starts() {
        let fixture = with_git("clone-taken", "ls -A \"$NEW\" > \"$OUTSIDE/seen\"");
        let new = new_folder(&fixture);
        let cancel = CancelToken::new();
        let mut second = None;
        let git = fixture.git();
        let result = clone(git, "x", new.to_str().unwrap(), true, &cancel, |_| {
            fs::write(new.join("first"), "1\n").unwrap();
            second = Some(clone_source(&fixture, true));
            fs::remove_file(new.join("first")).unwrap();
            Err(GitError::LaunchFailed("no git".into()))
        });
        let exists = OpsError::FolderExists(new.to_str().unwrap().into());
        assert_eq!(second, Some(Err(exists)));
        assert!(!fixture.folder.join("outside/seen").exists());
        // Git never ran, and what was made for it is gone.
        assert_eq!(result, Err(GitError::LaunchFailed("no git".into()).into()));
        assert!(!new.exists());
    }

    /// Only what the clone surely made is removed, and never what a link leads to.
    #[test]
    fn what_may_be_of_somebody_else_stays() {
        let rows = [
            (":", None),
            ("rmdir \"$NEW\"", None),
            ("echo 1 > \"$NEW/x\"", Some(Left::NotAClone)),
            (
                "ln -s \"$OUTSIDE\" \"$NEW/.git\"",
                Some(Left::HoldsLink {
                    link: "new/.git".into(),
                }),
            ),
            (
                "rmdir \"$NEW\"; ln -s \"$OUTSIDE\" \"$NEW\"",
                Some(Left::NotAFolder),
            ),
            ("rmdir \"$NEW\"; echo 1 > \"$NEW\"", Some(Left::NotAFolder)),
            // The user made another repository there while this clone went on.
            (
                "rmdir \"$NEW\"; mkdir -p \"$NEW/.git\"",
                Some(Left::Replaced),
            ),
            // A change of the time sets that of the start too on a Mac.
            #[cfg(target_os = "macos")]
            (
                "mkdir -p \"$NEW/.git\"; touch -t 200001010000 \"$NEW\"",
                Some(Left::Replaced),
            ),
        ];
        for (script, expected) in rows {
            let fixture = with_git("clone-left", script);
            let new = new_folder(&fixture);
            let result = clone_source(&fixture, true);
            if let Some(mut expected) = expected {
                let Err(OpsError::CloneLeft { left, error, .. }) = result else {
                    panic!("{script}: {result:?}");
                };
                if let Left::HoldsLink { link } = &mut expected {
                    *link = fixture.folder.join(&*link).to_str().unwrap().into();
                }
                assert_eq!(left, expected, "{script}");
                assert!(repository::has_failed(&Err::<(), _>(*error)));
                assert!(new.symlink_metadata().is_ok(), "{script}");
            } else {
                assert!(repository::has_failed(&result), "{script}: {result:?}");
                assert!(!new.exists(), "{script}");
            }
            assert!(fixture.folder.join("outside/x").exists(), "{script}");
        }

        // The system does not let it go.
        let locked =
            "mkdir -p \"$NEW/.git/x\"; echo 1 > \"$NEW/.git/x/y\"; chmod 500 \"$NEW/.git/x\"";
        let fixture = with_git("clone-locked", locked);
        let result = clone_source(&fixture, true);
        let new = new_folder(&fixture);
        let unlock = std::process::Command::new("/bin/chmod")
            .args(["-R", "700", new.to_str().unwrap()])
            .status();
        assert!(unlock.unwrap().success());
        let Err(OpsError::CloneLeft { left, .. }) = result else {
            panic!("{result:?}");
        };
        assert!(matches!(left, Left::Disk { .. }), "{left:?}");
        assert!(new.join(".git/x/y").exists());
    }
}
