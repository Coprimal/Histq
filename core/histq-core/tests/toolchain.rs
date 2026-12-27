//! The search for git, with the cases of the Swift and the C# suite. Shell scripts stand in for git.

use histq_core::base::paths::PathRules;
use histq_core::toolchain::{
    GitVersion, WindowsPlaces, usable_folders, windows_git_folders, windows_ssh_folders,
};

fn version(major: i32, minor: i32, patch: i32) -> GitVersion {
    GitVersion {
        major,
        minor,
        patch,
    }
}

#[test]
fn a_version_is_read_from_every_platforms_output() {
    for (output, expected) in [
        (
            "git version 2.39.5 (Apple Git-154)\n",
            Some(version(2, 39, 5)),
        ),
        ("git version 2.47.0.rc1", Some(version(2, 47, 0))),
        ("git version 2.45.1.windows.1\r\n", Some(version(2, 45, 1))),
        ("git version 2.50", Some(version(2, 50, 0))),
        ("git version 2.50.x", Some(version(2, 50, 0))),
        ("warning: x\ngit version 2.50.1", Some(version(2, 50, 1))),
        ("bash: git: command not found", None),
        ("git version two", None),
        ("git version 2", None),
        ("git version 2..1", None),
        ("git version -2.40", None),
        ("git version 99999999999.1", None),
        ("", None),
    ] {
        assert_eq!(GitVersion::parse(output), expected, "{output}");
    }
    assert!(version(2, 35, 9) < GitVersion::MINIMUM);
    assert!(version(2, 36, 0) >= GitVersion::MINIMUM);
    assert!(version(3, 0, 0) > version(2, 99, 99));
}

#[test]
fn windows_searches_the_path_and_then_the_usual_folders() {
    let places = WindowsPlaces {
        path: Some(r#"C:\Tools\bin; ;"C:\Program Files\Git\cmd";relative;;C:\Windows\System32"#),
        program_files: Some(r"C:\Program Files"),
        program_files_x86: None,
        local_app_data: Some(r"C:\Users\me\AppData\Local\"),
        user_profile: Some(r"C:\Users\me"),
    };
    let expected = [
        r"C:\Tools\bin",
        r"C:\Program Files\Git\cmd",
        "relative",
        r"C:\Windows\System32",
        r"C:\Program Files\Git\cmd",
        r"C:\Users\me\AppData\Local\Programs\Git\cmd",
        r"C:\Users\me\scoop\apps\git\current\cmd",
    ];
    assert_eq!(windows_git_folders(&places), expected);
    let x86 = WindowsPlaces {
        program_files_x86: Some(r"C:\Program Files (x86)"),
        user_profile: Some(r" \ "),
        ..WindowsPlaces::default()
    };
    assert_eq!(
        windows_git_folders(&x86),
        [r"C:\Program Files (x86)\Git\cmd"]
    );
    assert!(windows_git_folders(&WindowsPlaces::default()).is_empty());
}

#[test]
fn windows_takes_ssh_from_the_system_and_then_from_gits_install() {
    let system = r"C:\Windows\System32\OpenSSH";
    let folders = windows_ssh_folders(Some(r" C:\Windows\ "), Some(r"C:\Git\cmd\git.exe"));
    assert_eq!(folders, [system, r"C:\Git\usr\bin"]);
    assert_eq!(windows_ssh_folders(Some(r"C:\Windows"), None), [system]);
    assert!(windows_ssh_folders(None, Some(" ")).is_empty());
    assert!(windows_ssh_folders(Some(r" \"), None).is_empty());

    for (git, expected) in [
        (
            r"C:\Program Files\Git\bin\git.exe",
            Some(r"C:\Program Files\Git\usr\bin"),
        ),
        (r"C:\Git\mingw64\bin\git.exe", Some(r"C:\Git\usr\bin")),
        (r"C:\Git\mingw32\bin\git.exe", Some(r"C:\Git\usr\bin")),
        (r"c:/Git/CLANGARM64/BIN/git.exe", Some(r"C:\Git\usr\bin")),
        (r"C:\x\..\Git\.\cmd\git.exe", Some(r"C:\Git\usr\bin")),
        (r"C:\scoop\shims\git.exe", None),
        (r"C:\Git\mingw64\cmd", None),
        // Any user can make a folder in the root of a drive.
        (r"C:\bin\git.exe", None),
        (r"C:\mingw64\bin\git.exe", None),
        (r"C:\git.exe", None),
        (r"C:\", None),
        (r"\\server\share\Git\cmd\git.exe", None),
        (r"Git\cmd\git.exe", None),
    ] {
        let folders = windows_ssh_folders(None, Some(git));
        assert_eq!(folders, Vec::from_iter(expected), "{git}");
    }
}

/// The filter comes before anything touches the disk: on Windows even a check reaches the server of a UNC path.
#[test]
fn only_plain_absolute_folders_are_searched_once_each() {
    let folders = |list: &[&str], rules| {
        let list: Vec<String> = list.iter().map(ToString::to_string).collect();
        usable_folders(&list, rules)
            .map(str::to_owned)
            .collect::<Vec<_>>()
    };
    let windows = [
        r"C:\a",
        "relative",
        ".",
        "",
        r"\rooted",
        r"C:drive-relative",
        r"\\server\share",
        "//server/share",
        r"\\?\C:\a",
        r"\\.\pipe",
        r"\??\UNC\server\share",
        r"C:\b",
        r"c:\B",
        "d:/c",
    ];
    assert_eq!(
        folders(&windows, PathRules::Windows),
        [r"C:\a", r"C:\b", "d:/c"]
    );
    // The entries of a PATH, as on Linux.
    let path: Vec<_> = "/usr/bin::.:relative/bin:/a:/usr/bin:/A"
        .split(':')
        .collect();
    assert_eq!(folders(&path, PathRules::Posix), ["/usr/bin", "/a", "/A"]);
}

#[cfg(unix)]
mod unix {
    use super::*;
    use std::os::unix::fs::PermissionsExt;
    use std::path::PathBuf;
    use std::time::{Duration, Instant};
    use std::{env, fs, process, thread};

    use histq_core::process::{CancelToken, StopMode};
    use histq_core::toolchain::{Git, OnUnusable, ToolchainError, find, gits_in};

    /// A temporary folder, removed at the end.
    struct Folder(PathBuf);

    impl Folder {
        fn new(name: &str) -> Self {
            let name = format!("histq-toolchain-{name}-{}", process::id());
            let folder = env::temp_dir().join(name);
            let _ = fs::remove_dir_all(&folder);
            fs::create_dir(&folder).unwrap();
            Self(folder)
        }

        /// The folder `name` with a `git` that runs `script`.
        fn git(&self, name: &str, script: &str) -> String {
            let folder = self.0.join(name);
            fs::create_dir(&folder).unwrap();
            let git = folder.join("git");
            fs::write(&git, format!("#!/bin/sh\n{script}\n")).unwrap();
            fs::set_permissions(&git, fs::Permissions::from_mode(0o700)).unwrap();
            folder.into_os_string().into_string().unwrap()
        }
    }

    impl Drop for Folder {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.0);
        }
    }

    fn find_in(folders: &[&String], on_unusable: OnUnusable) -> Result<Git, ToolchainError> {
        let folders: Vec<String> = folders.iter().map(ToString::to_string).collect();
        let cancel = CancelToken::new();
        find(gits_in(&folders), on_unusable, StopMode::Interrupt, &cancel)
    }

    fn check(path: &str) -> Result<Git, ToolchainError> {
        let paths = [path.to_owned()];
        find(
            paths,
            OnUnusable::Next,
            StopMode::KillTree,
            &CancelToken::new(),
        )
    }

    #[test]
    fn the_first_executable_git_is_taken() {
        let root = Folder::new("order");
        let empty = root.0.join("empty").into_os_string().into_string().unwrap();
        fs::create_dir(&empty).unwrap();
        let plain = root.git("plain", "echo git version 2.50.0");
        let plain_git = format!("{plain}/git");
        fs::set_permissions(&plain_git, fs::Permissions::from_mode(0o600)).unwrap();
        // A folder has an execute bit too.
        let folder = root.0.join("folder");
        fs::create_dir_all(folder.join("git")).unwrap();
        let folder = folder.into_os_string().into_string().unwrap();
        let second = root.git("second", "echo git version 2.40.1");
        let third = root.git("third", "echo git version 2.41.0");
        let relative = "relative".to_owned();

        for on_unusable in [OnUnusable::Stop, OnUnusable::Next] {
            let folders = [&empty, &plain, &folder, &relative, &second, &third];
            let git = Git {
                path: format!("{second}/git"),
                version: version(2, 40, 1),
            };
            assert_eq!(find_in(&folders, on_unusable), Ok(git));
            let error = find_in(&[&empty, &plain, &relative], on_unusable);
            assert_eq!(error, Err(ToolchainError::NotFound));
        }
        // A path that was chosen is not passed over.
        for path in [
            &plain_git,
            "/no/such/git",
            "bin/git",
            &format!("{folder}/git"),
        ] {
            let error = ToolchainError::NotExecutable(path.into());
            assert_eq!(check(path), Err(error));
        }
    }

    /// The Mac app stops at the first git it cannot use; the Windows app goes on and reports the first problem.
    #[test]
    fn the_caller_chooses_what_an_unusable_git_does() {
        let root = Folder::new("unusable");
        let old = root.git("old", "echo git version 2.35.1");
        let silent = root.git("silent", "echo no version here; exit 0");
        let broken = root.git("broken", "");
        fs::write(format!("{broken}/git"), "#!/no/such/program\n").unwrap();
        let good = root.git("good", "echo git version 2.36.0");

        let too_old = ToolchainError::TooOld(version(2, 35, 1));
        let unrecognized = ToolchainError::UnrecognizedVersion("no version here\n".into());
        let not_executable = ToolchainError::NotExecutable(format!("{broken}/git"));
        for (first, error) in [
            (&old, too_old),
            (&silent, unrecognized),
            (&broken, not_executable),
        ] {
            let stopped = find_in(&[first, &good], OnUnusable::Stop);
            assert_eq!(stopped, Err(error.clone()));
            let found = find_in(&[first, &good], OnUnusable::Next).unwrap();
            assert_eq!(found.path, format!("{good}/git"));
            assert_eq!(found.version, version(2, 36, 0));
            let none = find_in(&[first, &old, &silent], OnUnusable::Next);
            assert_eq!(none, Err(error));
        }
    }

    /// What it printed is kept, however it ended.
    #[test]
    fn a_git_that_fails_is_unrecognized() {
        let root = Folder::new("fails");
        let git = |name, script| format!("{}/git", root.git(name, script));
        let output = |path: &str| match check(path) {
            Err(ToolchainError::UnrecognizedVersion(output)) => output,
            other => panic!("{other:?}"),
        };
        let failed = git("failed", "echo git version 2.50.0; exit 3");
        assert_eq!(output(&failed), "git version 2.50.0\n");
        let killed = git("killed", "echo git version 2.50.0; kill -KILL $$");
        assert_eq!(output(&killed), "git version 2.50.0\n");
        // Stopped after 5 s.
        let hangs = git("hangs", "echo started; exec /bin/sleep 60");
        assert_eq!(output(&hangs), "started\n");
        // Endless output does not fill the memory.
        let endless = git("endless", "exec /usr/bin/yes");
        assert!(output(&endless).len() <= 64 * 1024);
    }

    /// The program gets nothing of this process's environment but the home folder.
    #[test]
    fn git_runs_with_a_minimal_environment() {
        let root = Folder::new("environment");
        let script = "/usr/bin/env | /usr/bin/sed 's/=.*//' | /usr/bin/sort";
        let git = format!("{}/git", root.git("env", script));
        let Err(ToolchainError::UnrecognizedVersion(names)) = check(&git) else {
            panic!("a version")
        };
        // The shell adds the other three.
        let names = names
            .lines()
            .filter(|name| !["PWD", "SHLVL", "_"].contains(name));
        assert_eq!(names.collect::<Vec<_>>(), ["HOME", "LC_ALL", "PATH"]);
    }

    #[test]
    fn a_cancel_ends_the_search() {
        let root = Folder::new("cancel");
        let hangs = root.git("hangs", "exec /bin/sleep 60");
        let good = root.git("good", "echo git version 2.50.0");
        let cancel = CancelToken::new();
        let canceller = cancel.clone();
        let thread = thread::spawn(move || {
            thread::sleep(Duration::from_millis(100));
            canceller.cancel();
        });
        let start = Instant::now();
        let result = find(
            gits_in(&[hangs, good]),
            OnUnusable::Next,
            StopMode::KillTree,
            &cancel,
        );
        thread.join().unwrap();
        assert_eq!(result, Err(ToolchainError::Cancelled));
        assert!(start.elapsed() < Duration::from_secs(4));
    }

    /// `/usr/bin/git` only looks up the real git, so that runs instead, also when a link leads to the shim.
    #[test]
    #[cfg(target_os = "macos")]
    fn the_shim_is_replaced_by_the_git_of_the_developer_folder() {
        let printed = process::Command::new("/usr/bin/xcode-select")
            .arg("-p")
            .output()
            .unwrap();
        let developer = String::from_utf8(printed.stdout).unwrap();
        let real = format!("{}/usr/bin/git", developer.trim());
        assert!(fs::exists(&real).unwrap(), "needs the Command Line Tools");
        let root = Folder::new("shim");
        let link = root.0.join("git");
        std::os::unix::fs::symlink("/usr/bin/git", &link).unwrap();
        for path in ["/usr/bin/git", link.to_str().unwrap()] {
            assert_eq!(check(path).unwrap().path, real);
        }
    }
}

#[cfg(windows)]
mod windows {
    use histq_core::process::{CancelToken, StopMode};
    use histq_core::toolchain::{OnUnusable, ToolchainError, find};
    use std::{env, fs, process};

    /// Only an .exe runs: cmd.exe would read the arguments of a script again. A file that is no program does not start.
    #[test]
    fn a_script_and_a_broken_program_are_not_executable() {
        let folder = env::temp_dir().join(format!("histq-toolchain-{}", process::id()));
        fs::create_dir_all(&folder).unwrap();
        for name in ["git.cmd", "git.exe"] {
            let path = folder.join(name).into_os_string().into_string().unwrap();
            fs::write(&path, "@echo git version 2.50.0\r\n").unwrap();
            let result = find(
                [path.clone()],
                OnUnusable::Next,
                StopMode::KillTree,
                &CancelToken::new(),
            );
            assert_eq!(result, Err(ToolchainError::NotExecutable(path)));
        }
        fs::remove_dir_all(&folder).unwrap();
    }
}
