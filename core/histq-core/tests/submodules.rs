//! Submodules in repositories that nobody trusts: a real git reads them, and none may answer for the repository around
//! a checkout or for one outside of the worktree.

#[cfg(unix)]
mod script;

use std::collections::BTreeMap;
use std::io::Write as _;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::time::{Duration, Instant};
use std::{env, fs};

use histq_core::base::paths::PathRules;
use histq_core::git_env::Platform;
use histq_core::git_env::listings::ListingError;
use histq_core::process::{CancelToken, GitCommand, StopMode};
use histq_core::read::submodules::{Links, Reader, State, Submodule, is_checkout};

/// What the apps send.
const HOST: PathRules = if cfg!(windows) {
    PathRules::Windows
} else {
    PathRules::Posix
};

/// A folder of this test in the build folder.
struct TempFolder(PathBuf);

impl TempFolder {
    fn new(name: &str) -> Self {
        let path = Path::new(env!("CARGO_TARGET_TMPDIR")).join(name);
        let _ = fs::remove_dir_all(&path);
        fs::create_dir_all(&path).unwrap();
        // The Mac's path in a cross build has no drive.
        Self(std::path::absolute(path).unwrap())
    }

    fn at(&self, name: &str) -> String {
        let name = name.replace('/', std::path::MAIN_SEPARATOR_STR);
        self.0.join(name).into_os_string().into_string().unwrap()
    }

    /// Runs git in the folder `name` and gives its output without the final newline.
    fn git(&self, name: &str, args: &[&str]) -> String {
        self.git_with(name, args, b"")
    }

    fn git_with(&self, name: &str, args: &[&str], input: &[u8]) -> String {
        let user = ["-c", "user.name=Ada", "-c", "user.email=ada@histq.invalid"];
        let local = ["-c", "protocol.file.allow=always"];
        let mut git = Command::new(git_program())
            .args(user)
            .args(local)
            .args(args)
            .current_dir(self.at(name))
            .env_clear()
            .envs(self.env())
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .spawn()
            .unwrap();
        git.stdin.take().unwrap().write_all(input).unwrap();
        let output = git.wait_with_output().unwrap();
        assert!(output.status.success(), "{args:?}");
        String::from_utf8(output.stdout).unwrap().trim_end().into()
    }

    /// A repository with one commit, whose hash it gives.
    fn repo(&self, name: &str) -> String {
        fs::create_dir_all(self.at(name)).unwrap();
        self.git(name, &["init", "-q", "-b", "main"]);
        self.commit(name, "one")
    }

    fn commit(&self, name: &str, message: &str) -> String {
        self.git(name, &["commit", "-q", "--allow-empty", "-m", message]);
        self.git(name, &["rev-parse", "HEAD"])
    }

    /// Makes `path` a submodule of the repository `parent` that should be at `hash`.
    fn submodule(&self, parent: &str, path: &str, hash: &str) {
        self.gitmodules(
            parent,
            format!("[submodule \"{path}\"]\n\tpath = {path}\n").as_bytes(),
        );
        let link = format!("160000,{hash},{path}");
        self.git(parent, &["update-index", "--add", "--cacheinfo", &link]);
    }

    fn gitmodules(&self, parent: &str, text: &[u8]) {
        let path = self.at(&format!("{parent}/.gitmodules"));
        let old = fs::read(&path).unwrap_or_default();
        fs::write(path, [&old, text].concat()).unwrap();
    }

    fn env(&self) -> BTreeMap<String, String> {
        let mut env = BTreeMap::from([
            ("GIT_CONFIG_NOSYSTEM".into(), "1".into()),
            ("HOME".into(), self.at("home")),
        ]);
        for name in ["PATH", "SystemRoot"] {
            env.extend(env::var(name).map(|value| (name.into(), value)));
        }
        env
    }

    fn reads<T>(
        &self,
        links: Links,
        read: impl FnOnce(&mut Reader) -> Result<T, ListingError>,
    ) -> T {
        self.reads_with(links, git_program(), None, read).unwrap()
    }

    fn reads_with<T>(
        &self,
        links: Links,
        program: PathBuf,
        timeout: Option<Duration>,
        read: impl FnOnce(&mut Reader) -> Result<T, ListingError>,
    ) -> Result<T, ListingError> {
        self.reads_by(HOST, links, program, timeout, read)
    }

    /// The rules of Windows also work on another system, but for what its own paths look like.
    fn reads_by<T>(
        &self,
        rules: PathRules,
        links: Links,
        program: PathBuf,
        timeout: Option<Duration>,
        read: impl FnOnce(&mut Reader) -> Result<T, ListingError>,
    ) -> Result<T, ListingError> {
        let platform = Platform {
            hooks_off: if cfg!(windows) { "NUL" } else { "/dev/null" }.into(),
            ssh_program: "ssh".into(),
            ask_pass: None,
            unc_rules: rules,
            path_rules: rules,
            ignore_env_case: cfg!(windows),
            clone_protocols: None,
            root_folder: "/".into(),
            git_folder: None,
        };
        let mut new_git = || {
            let mut git = GitCommand::new(&program, "", StopMode::KillTree);
            git.timeout = timeout;
            git
        };
        read(&mut Reader {
            new_git: &mut new_git,
            cancel: &CancelToken::new(),
            base: self.env(),
            platform: &platform,
            links,
        })
    }

    fn list(&self, name: &str) -> Vec<String> {
        let list = self.reads(Links::Refuse, |reader| reader.list(&self.at(name)));
        list.iter().map(line).collect()
    }
}

impl Drop for TempFolder {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.0);
    }
}

fn git_program() -> PathBuf {
    if cfg!(unix) {
        // The Linux build VM's own git is too old for Histq.
        return env::var_os("HISTQ_TEST_GIT").map_or_else(|| "/usr/bin/git".into(), PathBuf::from);
    }
    let path = env::var_os("PATH").unwrap();
    let mut gits = env::split_paths(&path).map(|folder| folder.join("git.exe"));
    gits.find(|git| git.is_file()).expect("git on the PATH")
}

/// The path, the state and the count of changes.
fn line(submodule: &Submodule) -> String {
    let state = match &submodule.state {
        State::NotInitialized => "not initialized".into(),
        State::NotCheckedOut => "not checked out".into(),
        State::CheckedOut { head, branch } => {
            let is_moved = *head != submodule.recorded;
            format!("{branch:?} moved {is_moved}")
        }
    };
    format!("{} {state} {}", submodule.path, submodule.changes)
}

#[test]
fn only_a_checkout_with_its_own_repository_is_read() {
    let folder = TempFolder::new("histq-submodules-own");
    let outer = folder.repo("repo");
    let first = folder.repo("repo/libs/a");
    folder.commit("repo/libs/a", "two");
    fs::write(folder.at("repo/libs/a/new"), "").unwrap();
    let deep = folder.repo("repo/libs/a/deep");
    folder.git("repo/libs/a/deep", &["checkout", "-q", "--detach"]);
    folder.submodule("repo/libs/a", "deep", &deep);
    folder.submodule("repo", "libs/a", &first);

    // Git goes on above a `.git` that is no repository, and would answer for the one around it.
    let mut empty = vec!["empty", "none"];
    if cfg!(unix) {
        // The list of folders above which git looks no further is split there.
        empty.push("x:y/z");
    }
    for path in &empty {
        fs::create_dir_all(folder.at(&format!("repo/{path}"))).unwrap();
        folder.submodule("repo", path, &outer);
        folder.git("repo", &["config", &format!("submodule.{path}.url"), "x"]);
        if *path != "none" {
            fs::create_dir(folder.at(&format!("repo/{path}/.git"))).unwrap();
        }
    }

    // No git can name these, or not for sure.
    let conflict = format!("160000 {outer} 1\tboth\n160000 {first} 2\tboth\n");
    let mut index = conflict.into_bytes();
    index.extend(format!("160000 {outer} 0\tb").bytes());
    index.extend(b"\xff\n");
    folder.git_with("repo", &["update-index", "--index-info"], &index);
    folder.gitmodules(
        "repo",
        b"[submodule \"c\"]\n\tpath = both\n[submodule \"d\"]\n\tpath = b\xff\n",
    );

    let mut expected = vec![
        "empty not checked out 0",
        "libs/a Some(\"main\") moved true 3",
        "libs/a/deep None moved false 0",
        "none not checked out 0",
    ];
    if cfg!(unix) {
        expected.push("x:y/z not checked out 0");
    }
    assert_eq!(folder.list("repo"), expected);

    // Its commits are there all the same, in the repository around.
    for path in &empty {
        let checkout = folder.at(&format!("repo/{path}"));
        for links in [Links::Inside, Links::Refuse] {
            let hashes = [&*outer];
            let result = folder.reads_with(links, git_program(), None, |reader| {
                reader.commits(&checkout, &hashes)
            });
            // Git fails where it finds no repository.
            assert!(result.unwrap_or_default().is_empty(), "{path}");
        }
    }
}

/// The ways in which git itself puts a checkout into a worktree.
#[test]
fn a_checkout_may_have_its_repository_elsewhere() {
    let folder = TempFolder::new("histq-submodules-places");
    let hash = folder.repo("source");
    let deep = folder.at("source");
    folder.git("source", &["submodule", "--quiet", "add", &deep, "deep"]);
    let source = folder.commit("source", "two");
    folder.repo("repo");
    // Git quotes this one in its config.
    for path in ["added", "c#/x y"] {
        folder.git("repo", &["submodule", "--quiet", "add", &deep, path]);
    }
    folder.git(
        "repo",
        &["submodule", "--quiet", "update", "--init", "--recursive"],
    );
    for path in ["absorbed", "own"] {
        folder.git(".", &["clone", "-q", &deep, &format!("repo/{path}")]);
        folder.git(
            "repo",
            &["submodule", "--quiet", "add", &format!("./{path}"), path],
        );
    }
    folder.git(
        "repo",
        &["submodule", "--quiet", "absorbgitdirs", "absorbed"],
    );
    folder.git(".", &["clone", "-q", "source", "clone"]);
    let linked = folder.at("repo/linked");
    folder.git("clone", &["worktree", "add", "-q", "-b", "linked", &linked]);
    folder.submodule("repo", "linked", &source);
    folder.commit("repo", "submodules");
    folder.git(
        "repo",
        &["worktree", "add", "-q", "--detach", "../worktree"],
    );
    for path in ["added", "c#/x y"] {
        folder.git(
            "worktree",
            &[
                "submodule",
                "--quiet",
                "update",
                "--init",
                "--recursive",
                path,
            ],
        );
    }

    let nested = |path: &str, branch: &str| {
        [
            format!("{path} {branch} moved false 0"),
            format!("{path}/deep None moved false 0"),
        ]
    };
    let flat = |path: &str, branch: &str| {
        [
            format!("{path} Some(\"{branch}\") moved false 0"),
            format!("{path}/deep not initialized 0"),
        ]
    };
    let in_repo = [
        flat("absorbed", "main"),
        nested("added", "Some(\"main\")"),
        nested("c#/x y", "Some(\"main\")"),
        flat("linked", "linked"),
        flat("own", "main"),
    ];
    let in_worktree = [
        &["absorbed not checked out 0".into()][..],
        &nested("added", "None"),
        &nested("c#/x y", "None"),
        &["own not checked out 0".into()],
    ];
    for rules in [HOST, PathRules::Windows] {
        let list = |name: &str| {
            let read = folder.reads_by(rules, Links::Refuse, git_program(), None, |reader| {
                reader.list(&folder.at(name))
            });
            read.unwrap().iter().map(line).collect::<Vec<_>>()
        };
        assert_eq!(list("repo"), in_repo.concat(), "{rules:?}");
        assert_eq!(list("worktree"), in_worktree.concat(), "{rules:?}");
        for path in [
            "repo/added",
            "repo/own",
            "repo/linked",
            "worktree/added/deep",
        ] {
            let commits = folder.reads_by(rules, Links::Refuse, git_program(), None, |reader| {
                reader.commits(&folder.at(path), &[&*hash])
            });
            assert_eq!(commits.unwrap().len(), 1, "{path} by {rules:?}");
        }
    }
}

#[test]
fn a_repository_whose_work_tree_is_elsewhere_is_no_checkout() {
    let folder = TempFolder::new("histq-submodules-redirected");
    folder.repo("repo");
    folder.repo("other");
    let hash = folder.repo("source");
    let elsewhere = folder.at("other");
    for (path, is_file, worktree) in [
        ("a", true, &*elsewhere),
        ("b", false, "../.."),
        ("c", true, "../repo"),
        ("d", true, ".."),
    ] {
        let checkout = format!("repo/{path}");
        folder.git(".", &["clone", "-q", "source", &checkout]);
        if is_file {
            // It names any folder.
            let git = folder.at(&format!("{checkout}/.git"));
            let named = format!("git-{path}");
            fs::rename(&git, folder.at(&named)).unwrap();
            fs::write(git, format!("gitdir: ../../{named}\n")).unwrap();
        }
        folder.git(&checkout, &["config", "core.worktree", worktree]);
        folder.submodule("repo", path, &hash);
        folder.git("repo", &["config", &format!("submodule.{path}.url"), "x"]);
    }
    for links in [Links::Inside, Links::Refuse] {
        let list = folder.reads(links, |reader| reader.list(&folder.at("repo")));
        let list: Vec<_> = list.iter().map(line).collect();
        let expected = ["a", "b", "c", "d"].map(|path| format!("{path} not checked out 0"));
        assert_eq!(list, expected, "{links:?}");
        for path in ["a", "b", "c", "d"] {
            let checkout = folder.at(&format!("repo/{path}"));
            let commits = folder.reads(links, |reader| reader.commits(&checkout, &[&*hash]));
            assert_eq!(commits, [], "{path} {links:?}");
            let change = folder.reads(links, |reader| reader.change(&checkout, None, &hash, 9));
            assert_eq!(change, None, "{path} {links:?}");
        }
    }
}

/// Even a look at such a place can send the user's credentials there.
#[test]
fn a_checkout_that_leads_to_a_server_is_refused_before_any_look() {
    let folder = TempFolder::new("histq-submodules-server");
    let hash = folder.repo("repo");
    folder.repo("repo/sub");
    let git = folder.at("repo/sub/.git");
    fs::rename(&git, folder.at("git")).unwrap();
    let named = "gitdir: ../../git\n";
    let config = fs::read_to_string(folder.at("git/config")).unwrap();
    let core = |line: &str| format!("{config}[core]\n{line}\n");
    let is_read = || {
        // It does not exist, so a git would be an error.
        let program = folder.0.join("no-git");
        let (checkout, parent) = (folder.at("repo/sub"), folder.at("repo"));
        let start = Instant::now();
        let is_checkout = is_checkout(&checkout, &parent, Links::Refuse, PathRules::Windows);
        let commits = folder.reads_by(PathRules::Windows, Links::Refuse, program, None, |reader| {
            reader.commits(&checkout, &[&*hash])
        });
        // The name of a server that does not answer takes seconds.
        assert!(start.elapsed() < Duration::from_secs(2));
        assert_eq!(is_checkout, commits.is_err());
        is_checkout
    };
    let write = |git_file: &str, common: Option<&str>, config: &str| {
        fs::write(&git, git_file).unwrap();
        let common_file = folder.at("git/commondir");
        let _ = fs::remove_file(&common_file);
        if let Some(common) = common {
            fs::write(common_file, common).unwrap();
        }
        fs::write(folder.at("git/config"), config).unwrap();
        is_read()
    };
    assert!(write(named, None, &config));
    assert!(write(named, Some(".\n"), &config));
    for server in [
        "//histq.invalid/x",
        r"\\histq.invalid\x",
        r"\\?\UNC\histq.invalid\x",
        r"\??\UNC\histq.invalid\x",
    ] {
        assert!(
            !write(&format!("gitdir: {server}\n"), None, &config),
            "{server}"
        );
        assert!(!write(named, Some(server), &config), "{server}");
        for line in [
            format!("worktree = {server}"),
            format!("\tWorkTree={server}"),
            format!("worktree = \"{server}\""),
        ] {
            assert!(!write(named, None, &core(&line)), "{line}");
        }
    }
    for line in [
        r"worktree = \u002f/histq.invalid/x",
        "worktree = \\\n//histq.invalid/x",
        "worktree = \"/\"/histq.invalid/x",
        "[core] worktree = //histq.invalid/x",
        "[a]b=1\r\n[core]worktree\t = //histq.invalid/x",
        "worktree = ../repo/sub # //histq.invalid/x",
        "worktree = /repo",
        "worktree =",
    ] {
        assert!(!write(named, None, &core(line)), "{line}");
    }
    for line in [
        "worktree = ../repo/sub",
        "worktree = \"../repo/sub\"",
        "worktree = ../gone",
        "[extensions]\nworktreeConfig = true",
        "[branch \"worktree\"]\nremote = //histq.invalid/x",
        "[include]\npath = gone",
    ] {
        assert!(write(named, None, &core(line)), "{line}");
    }
    fs::write(
        folder.at("git/more"),
        "[include]\npath = //histq.invalid/x\n",
    )
    .unwrap();
    for path in ["//histq.invalid/x", "more", "../git/more"] {
        let include = core(&format!("[include]\npath = {path}"));
        assert!(!write(named, None, &include), "{path}");
        let include = core(&format!("[includeIf \"gitdir:/x\"]\npath = {path}"));
        assert!(!write(named, None, &include), "{path}");
    }
    let alternates = folder.at("git/objects/info/alternates");
    fs::create_dir_all(folder.at("git/objects/info")).unwrap();
    fs::write(&alternates, "//histq.invalid/x\n").unwrap();
    assert!(!write(named, None, &config));
    fs::remove_file(alternates).unwrap();
    assert!(write(named, None, &config));
    let several = |count| core(&"worktree = ../repo/sub\n".repeat(count));
    assert!(write(named, None, &several(4)));
    assert!(!write(named, None, &several(5)));
    // That of a linked worktree.
    let more = folder.at("git/config.worktree");
    fs::write(&more, "[core]\nworktree = //histq.invalid/x\n").unwrap();
    assert!(!write(named, None, &config));
}

/// By the rules of Windows two separators at the start name a server and a share; on Unix such a path still opens.
#[cfg(unix)]
#[test]
fn a_checkout_on_a_share_may_have_its_repository_there() {
    let folder = TempFolder::new("histq-submodules-share");
    folder.repo("repo");
    folder.repo("repo/sub");
    let git = folder.at("repo/sub/.git");
    fs::rename(&git, folder.at("git")).unwrap();
    let share = |name: &str| format!("/{}", folder.at(name));
    let is_read = |git_file: &str, common: &str, worktree: &str| {
        fs::write(&git, format!("gitdir: {git_file}\n")).unwrap();
        fs::write(folder.at("git/commondir"), common).unwrap();
        let config = format!("[core]\nworktree = {worktree}\n");
        fs::write(folder.at("git/config"), config).unwrap();
        let (checkout, parent) = (share("repo/sub"), share("repo"));
        is_checkout(&checkout, &parent, Links::Refuse, PathRules::Windows)
    };
    assert!(is_read("../../git", ".", "../repo/sub"));
    assert!(is_read(&share("git"), &share("git"), &share("repo/sub")));
    std::os::unix::fs::symlink(folder.at("git"), folder.at("link")).unwrap();
    for other in ["../../gone", "../../link", "//histq.invalid/x/git"] {
        assert!(!is_read(other, ".", "../repo/sub"), "{other}");
        assert!(!is_read("../../git", other, "../repo/sub"), "{other}");
    }
    for other in ["../link/x", "//histq.invalid/x"] {
        assert!(!is_read("../../git", ".", other), "{other}");
    }
}

#[test]
fn a_way_to_a_checkout_has_no_link_unless_links_are_followed() {
    let folder = TempFolder::new("histq-submodules-links");
    folder.repo("repo");
    folder.repo("repo/real/sub");
    folder.repo("repo/.git/modules/m");
    folder.repo("far/sub");
    fs::create_dir_all(folder.at("repo/linked")).unwrap();
    for (kind, make_link) in LINKS {
        let links = [
            ("way", "repo/real"),
            ("leaf", "repo/real/sub"),
            ("out", "far"),
            ("up", "repo"),
            ("linked/.git", "repo/real/sub/.git"),
        ];
        let links = links.map(|(link, target)| (folder.at(&format!("repo/{link}")), target));
        for (link, target) in &links {
            make_link(&folder.at(target), link);
        }
        for (path, inside, refuse) in [
            ("real/sub", true, true),
            ("way/sub", true, false),
            ("leaf", true, false),
            // On Windows git could go to a server through it.
            ("linked", cfg!(unix), false),
            ("out/sub", false, false),
            ("out", false, false),
            ("up", false, false),
            (".git/modules/m", false, false),
            ("../far/sub", false, false),
            ("real/sub/gone", false, false),
        ] {
            let checkout = folder.at(&format!("repo/{path}"));
            let is_checkout = [Links::Inside, Links::Refuse]
                .map(|links| is_checkout(&checkout, &folder.at("repo"), links, PathRules::HOST));
            assert_eq!(is_checkout, [inside, refuse], "{path} by {kind}");
        }

        let hash = folder.git("repo/real/sub", &["rev-parse", "HEAD"]);
        let commits = |links, path| {
            let found = folder.reads(links, |reader| reader.commits(&folder.at(path), &[&*hash]));
            found.len()
        };
        for (path, inside) in [("repo/leaf", 1), ("repo/linked", usize::from(cfg!(unix)))] {
            let found = [Links::Inside, Links::Refuse].map(|links| commits(links, path));
            assert_eq!(found, [inside, 0], "{path} by {kind}");
        }
        for (link, _) in links {
            // That of a folder on Windows.
            fs::remove_file(&link)
                .or_else(|_| fs::remove_dir(link))
                .unwrap();
        }
    }
}

/// Makes the second one, which leads to the first.
type MakeLink = fn(&str, &str);

#[cfg(unix)]
const LINKS: [(&str, MakeLink); 1] = [("symlink", |target, link| {
    std::os::unix::fs::symlink(target, link).unwrap();
})];

#[cfg(windows)]
const LINKS: [(&str, MakeLink); 2] = [
    ("junction", |target, link| {
        let made = Command::new("cmd")
            .args(["/C", "mklink", "/J", link, target])
            .output();
        assert!(made.unwrap().status.success(), "{link}");
    }),
    ("symlink", |target, link| {
        let made = std::os::windows::fs::symlink_dir(target, link);
        made.expect("an administrator, or Windows in developer mode");
    }),
];

#[cfg(unix)]
#[test]
fn a_timeout_is_no_broken_checkout() {
    let folder = TempFolder::new("histq-submodules-timeout");
    folder.repo("repo");
    let hash = folder.repo("repo/sub");
    folder.submodule("repo", "sub", &hash);
    // One fails at once, before the other is late.
    let git = folder.0.join("git");
    let real = git_program();
    let timeout = Some(Duration::from_secs(3));
    let list = |links| {
        folder.reads_with(links, git.clone(), timeout, |reader| {
            reader.list(&folder.at("repo"))
        })
    };
    for (broken, late) in [("symbolic-ref", "porcelain"), ("--verify", "filter")] {
        let case = format!("*{broken}*) exit 128;; *{late}*) exec sleep 60;;");
        let real = real.display();
        script::write(
            &git,
            &format!("case \"$*\" in {case} esac; exec '{real}' \"$@\""),
        );
        for links in [Links::Inside, Links::Refuse] {
            assert_eq!(
                list(links),
                Err(ListingError::Git(histq_core::process::GitError::Timeout)),
                "{late}"
            );
        }
    }
}

#[test]
fn a_driver_that_cannot_be_turned_off_is_no_broken_checkout() {
    let folder = TempFolder::new("histq-submodules-driver");
    folder.repo("repo");
    let hash = folder.repo("repo/sub");
    folder.submodule("repo", "sub", &hash);
    let config = folder.at("repo/sub/.git/config");
    let old = fs::read(&config).unwrap();
    let driver = b"[filter \"\xff\"]\n\tclean = evil\n";
    fs::write(config, [&old[..], driver].concat()).unwrap();
    let list = folder.reads_with(Links::Refuse, git_program(), None, |reader| {
        reader.list(&folder.at("repo"))
    });
    assert_eq!(list, Err(ListingError::FilterDriverNotUtf8));
}

/// Its status shows only a nested submodule at another commit: git would read its files with the filters of its own
/// config, which nothing turned off.
#[cfg(unix)]
#[test]
fn a_status_runs_no_filter_of_a_nested_submodule() {
    let folder = TempFolder::new("histq-submodules-filter");
    folder.repo("repo");
    folder.repo("repo/sub");
    let deep = "repo/sub/deep";
    folder.repo(deep);
    fs::write(folder.at("repo/sub/deep/file"), "one").unwrap();
    fs::write(folder.at("repo/sub/deep/.gitattributes"), "* filter=evil\n").unwrap();
    folder.git(deep, &["add", "."]);
    let hash = folder.commit(deep, "files");
    let marker = folder.at("ran");
    let clean = format!("touch '{marker}'; cat");
    folder.git(deep, &["config", "filter.evil.clean", &clean]);
    // As long as before, so that git has to read it.
    fs::write(folder.at("repo/sub/deep/file"), "two").unwrap();
    folder.submodule("repo/sub", "deep", &hash);
    folder.git("repo/sub", &["add", ".gitmodules"]);
    let hash = folder.commit("repo/sub", "deep");
    folder.submodule("repo", "sub", &hash);

    let expected = [
        "sub Some(\"main\") moved false 0",
        "sub/deep Some(\"main\") moved false 1",
    ];
    assert_eq!(folder.list("repo"), expected);
    assert!(!Path::new(&marker).exists());
    // It would run.
    folder.git("repo/sub", &["status"]);
    assert!(Path::new(&marker).exists());
}
