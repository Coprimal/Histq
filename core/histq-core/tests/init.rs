//! New repositories in folders that the user picks, and the places where there may be none.

mod repository;

use std::collections::BTreeMap;
use std::fs;
use std::path::{MAIN_SEPARATOR_STR, Path};

use histq_core::ops::OpsError;
use histq_core::ops::init::{Protected, Unfit, init};
use histq_core::process::{CancelToken, GitError};

use repository::{Fixture, link_folder, read_files};

fn run(fixture: &Fixture, folder: &str, protected: Option<&Protected>) -> Result<(), OpsError> {
    let mut git = fixture.git();
    git.program.clone_from(&fixture.program);
    init(git, folder, protected, &CancelToken::new())
}

fn text(path: &Path) -> String {
    path.to_str().unwrap().into()
}

#[test]
fn a_folder_becomes_a_repository_and_keeps_its_files() {
    let fixture = Fixture::new("init");
    let home = text(&fixture.folder.join("me"));
    let protected = Protected {
        home: Some(home.clone()),
        ..Protected::default()
    };
    for (number, protected) in [Some(&protected), None].into_iter().enumerate() {
        let parent = fixture.folder.join(number.to_string());
        fs::create_dir_all(parent.join("full/src")).unwrap();
        fs::create_dir(parent.join("empty")).unwrap();
        fs::write(parent.join("full/src/a"), "1\n").unwrap();
        for name in ["full", "empty", "-new"] {
            let folder = text(&parent.join(name));
            // The second time it is one already, which git allows.
            for folder in [folder.clone() + MAIN_SEPARATOR_STR, folder] {
                assert_eq!(run(&fixture, &folder, protected), Ok(()), "{folder}");
            }
            assert!(parent.join(name).join(".git/HEAD").is_file(), "{name}");
        }
        assert_eq!(fs::read(parent.join("full/src/a")).unwrap(), b"1\n");
        let full = text(&parent.join("full"));
        let status = fixture.run(&["-C", &full, "status", "--porcelain"]);
        assert_eq!(status, "?? src/");

        let missing = text(&parent.join("missing/new"));
        let result = run(&fixture, &missing, protected);
        if protected.is_some() {
            let (reason, path) = (Unfit::NoParent, missing);
            assert_eq!(result, Err(OpsError::InitRefused { reason, path }));
        } else {
            assert!(matches!(result, Err(OpsError::Git(_))), "{result:?}");
        }
        assert!(!parent.join("missing").exists());
    }
    // On a Mac this is left to the user.
    assert_eq!(run(&fixture, &home, None), Ok(()));

    let cancel = CancelToken::new();
    cancel.cancel();
    let late = fixture.folder.join("late");
    let result = init(fixture.git(), &text(&late), None, &cancel);
    assert_eq!(result, Err(GitError::Cancelled.into()));
    assert!(!late.exists());
}

/// There is no git to run, so a guard that lets one through shows, and makes nothing.
#[test]
fn a_protected_folder_is_refused_by_every_way_to_it() {
    let mut fixture = Fixture::new("init-protected");
    let real_git = fixture.program.clone();
    fixture.program = fixture.folder.join("no-git");
    let top = &fixture.folder;
    let at = |name: &str| {
        let name = name.replace('/', MAIN_SEPARATOR_STR);
        text(top) + MAIN_SEPARATOR_STR + &name
    };
    for name in ["system/inner", "data/inner", "me/inner", "plain"] {
        fs::create_dir_all(top.join(name)).unwrap();
    }
    for name in ["system", "data", "me"] {
        link_folder(&top.join(name), &top.join(format!("to-{name}")));
    }
    link_folder(&top.join("to-system"), &top.join("plain/twice"));
    let root = top.ancestors().last().unwrap();
    link_folder(root, &top.join("to-root"));
    // The system can name its own folders through a link.
    let protected = ["", "to-"].map(|link| Protected {
        home: Some(at(&format!("{link}me"))),
        // Those that are no full path mean nothing.
        roots: vec![String::new(), at(&format!("{link}system"))],
        exact: vec!["plain".into(), at(&format!("{link}data"))],
    });
    let files = || {
        let mut files = BTreeMap::new();
        read_files(top, "", &mut files);
        files
    };
    let before = files();

    let (home, folder) = (Some(Unfit::Home), Some(Unfit::ProtectedFolder));
    let mut rows = vec![
        (at("system"), folder),
        (at("system/inner"), folder),
        (at("system/new"), folder),
        (at("plain/../system/new"), folder),
        (at("to-system"), folder),
        (at("to-system/inner"), folder),
        (at("to-system/new"), folder),
        (at("plain/twice/new"), folder),
        (at("data"), folder),
        (at("to-data"), folder),
        (at("to-data/inner"), None),
        (at("to-data/new"), None),
        (at("me"), home),
        (at("to-me"), home),
        (at("to-me/new"), None),
        (at("to-root"), Some(Unfit::Root)),
        (at("plain/new"), None),
        (text(root), Some(Unfit::Root)),
        ("new".into(), Some(Unfit::NotAFullPath)),
        (String::new(), Some(Unfit::NotAFullPath)),
    ];
    if cfg!(any(windows, target_os = "macos")) {
        // One folder on the disk.
        rows.push((at("SYSTEM/new"), folder));
        rows.push((at("TO-ME"), home));
    }
    if cfg!(windows) {
        let network = Some(Unfit::NetworkOrDevicePath);
        rows.extend([
            (r"\\histq-test.invalid\share\repo".into(), network),
            ("//histq-test.invalid/share/repo".into(), network),
            (r"\\?\".to_owned() + &at("plain"), network),
            // The system drops dots and spaces at the end of a path, and one dot at the end of each name.
            (at("me."), home),
            (at("system. ."), folder),
            (at("system./new"), folder),
        ]);
    }
    let rows = protected.iter().flat_map(|protected| {
        rows.iter()
            .map(move |(path, reason)| (protected, path, *reason))
    });
    for (protected, path, reason) in rows {
        let result = run(&fixture, path, Some(protected));
        if let Some(reason) = reason {
            let path = path.clone();
            let refused = Err(OpsError::InitRefused { reason, path });
            assert_eq!(result, refused, "{refused:?}");
        } else {
            let is_git_missing = matches!(result, Err(OpsError::Git(GitError::LaunchFailed(_))));
            assert!(is_git_missing, "{path}: {result:?}");
        }
    }
    if cfg!(windows) {
        // Not the folder `system`, but the system finds that one when it looks for the parent alone.
        fixture.program = real_git;
        for protected in &protected {
            let result = run(&fixture, &at("system. ./new"), Some(protected));
            assert!(result.is_err(), "{result:?}");
        }
    }
    assert_eq!(files(), before);
}
