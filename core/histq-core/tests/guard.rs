//! The check of a repository, and of those nested in it, before a git starts there. By the rules of Windows even a
//! look at a server that a file of the repository names is an attack, so each of these names one that does not answer:
//! a look would take seconds.

#[cfg(windows)]
mod repository;

use std::ffi::OsString;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::sync::Arc;
use std::time::{Duration, Instant};
use std::{env, fs};

use histq_core::base::paths::PathRules;
use histq_core::git_env::guard::Guard;
use histq_core::process::{CancelToken, GitCommand, GitError, StopMode};
use histq_core::toolchain::GitVersion;

const SERVERS: [&str; 4] = [
    "//histq.invalid/x",
    r"\\histq.invalid\x",
    r"\\?\UNC\histq.invalid\x",
    r"\??\UNC\histq.invalid\x",
];

/// The first git that opens no submodule in the git folder of another.
const NEW: Option<GitVersion> = version(54);

const fn version(minor: i32) -> Option<GitVersion> {
    Some(GitVersion {
        major: 2,
        minor,
        patch: 0,
    })
}

/// A folder of this test in the build folder, with a repository, a linked worktree of it and the user's home.
struct Fixture {
    folder: PathBuf,
    env: Vec<(OsString, OsString)>,
}

impl Fixture {
    fn new(name: &str) -> Self {
        Self::at_path(&Path::new(env!("CARGO_TARGET_TMPDIR")).join(name))
    }

    fn at_path(folder: &Path) -> Self {
        let _ = fs::remove_dir_all(folder);
        // The Mac's path in a cross build has no drive.
        let folder = std::path::absolute(folder).unwrap();
        fs::create_dir_all(folder.join("home")).unwrap();
        fs::create_dir_all(folder.join("repo/src/deep")).unwrap();
        let mut env = vec![
            ("GIT_CONFIG_NOSYSTEM".into(), "1".into()),
            ("HOME".into(), folder.join("home").into()),
        ];
        // Without the last two git on Windows has no place for the file that it hands to a `textconv`.
        for name in ["PATH", "SystemRoot", "TEMP", "TMP"] {
            env.extend(env::var_os(name).map(|value| (name.into(), value)));
        }
        let fixture = Self { folder, env };
        fixture.git("repo", &["init", "-q", "-b", "main"]);
        fixture.commit("repo");
        fixture.git("repo", &["worktree", "add", "-q", "../linked"]);
        fixture
    }

    fn at(&self, name: &str) -> String {
        let name = name.replace('/', std::path::MAIN_SEPARATOR_STR);
        let path = self.folder.join(name);
        path.into_os_string().into_string().unwrap()
    }

    fn git(&self, name: &str, args: &[&str]) {
        let user = ["-c", "user.name=Ada", "-c", "user.email=ada@histq.invalid"];
        let status = Command::new(git_program())
            .args(user)
            .args(["-c", "protocol.file.allow=always"])
            .args(args)
            .current_dir(self.at(name))
            .env_clear()
            .envs(self.env.iter().map(|(name, value)| (name, value)))
            .status();
        assert!(status.unwrap().success(), "{args:?}");
    }

    fn commit(&self, name: &str) {
        self.git(name, &["commit", "-q", "--allow-empty", "-m", "one"]);
    }

    fn write(&self, name: &str, text: &str) {
        fs::create_dir_all(Path::new(&self.at(name)).parent().unwrap()).unwrap();
        fs::write(self.at(name), text).unwrap();
    }

    /// Of the repository alone.
    fn check(&self, folder: &str) -> Result<(), GitError> {
        let guard = Guard::new(PathRules::Windows, NEW);
        let args = OWN.map(Into::into);
        guard.check(Path::new(folder), &args, &self.env, &CancelToken::new())
    }

    /// Whether a git with `args`, one word each, may start in `repo`.
    fn may_run(&self, guard: &Guard, args: &str, more: &[(&str, &str)]) -> bool {
        self.may_run_in(&self.at("repo"), guard, args, more)
    }

    fn may_run_in(&self, folder: &str, guard: &Guard, args: &str, more: &[(&str, &str)]) -> bool {
        let args: Vec<_> = args.split(' ').map(Into::into).collect();
        let mut env = self.env.clone();
        env.extend(more.iter().map(|(name, value)| (name.into(), value.into())));
        match guard.check(Path::new(folder), &args, &env, &CancelToken::new()) {
            Ok(()) => true,
            Err(GitError::RefusedPlace { .. }) => false,
            Err(other) => panic!("{args:?}: {other:?}"),
        }
    }

    fn passes(&self, name: &str) {
        assert_eq!(self.check(&self.at(name)), Ok(()), "{name}");
    }

    /// What a guarded command in the folder `name` is refused for. Neither it nor a look at a server happens.
    fn refusal(&self, name: &str) -> (String, Option<String>) {
        // It does not exist, so a start would be another error.
        let program = self.folder.join("no-git");
        let mut git = GitCommand::new(program, self.at(name), StopMode::KillTree);
        git.env.clone_from(&self.env);
        git.args = OWN.map(Into::into).into();
        git.guard = Some(Arc::new(Guard::new(PathRules::Windows, NEW)));
        git.on_started = Some(Box::new(|_| panic!("started")));
        git.on_finished = Some(Box::new(|_| panic!("finished")));
        let start = Instant::now();
        let result = git.run(&CancelToken::new());
        assert!(start.elapsed() < Duration::from_secs(2));
        match result {
            Err(GitError::RefusedPlace { file, place }) => (file, place),
            other => panic!("{other:?}"),
        }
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

/// A link to a folder.
fn link_folder(target: &str, path: &str) {
    #[cfg(unix)]
    std::os::unix::fs::symlink(target, path).unwrap();
    #[cfg(windows)]
    std::os::windows::fs::symlink_dir(target, path)
        .expect("an administrator, or Windows in developer mode");
}

/// A command that opens no nested repository.
const OWN: [&str; 2] = ["rev-parse", "HEAD"];

/// What keeps the diffs of a read out of submodules, whatever the repository's config says.
const PINNED: [(&str, &str); 3] = [
    ("GIT_CONFIG_COUNT", "1"),
    ("GIT_CONFIG_KEY_0", "diff.submodule"),
    ("GIT_CONFIG_VALUE_0", "short"),
];

/// `value` as a config file holds it.
fn quoted(value: &str) -> String {
    format!("\"{}\"", value.replace('\\', r"\\").replace('"', "\\\""))
}

#[test]
fn a_file_that_names_a_server_is_refused_before_any_look() {
    let folder = Fixture::new("histq-guard-files");
    folder.git("home", &["init", "-q"]);
    let outside = folder.at("home/.git/objects");
    for (file, prefix, opened) in [
        ("plain/.git", "gitdir: ", "plain"),
        ("repo/.git/commondir", "", "repo"),
        ("repo/.git/worktrees/linked/commondir", "", "linked"),
        ("repo/.git/worktrees/linked/gitdir", "", "repo"),
        ("repo/.git/worktrees/linked/gitdir", "", "linked"),
        ("repo/.git/objects/info/alternates", "", "repo"),
        (
            "repo/.git/objects/info/alternates",
            "# a\n../../../gone\n",
            "repo/src/deep",
        ),
        ("repo/.git/objects/info/alternates", "", "linked"),
        // Of an alternate.
        ("home/.git/objects/info/alternates", "", "repo"),
    ] {
        let old = fs::read(folder.at(file)).ok();
        for server in SERVERS {
            if file.starts_with("home") {
                folder.write("repo/.git/objects/info/alternates", &outside);
            }
            folder.write(file, &format!("{prefix}{server}\n"));
            let expected = (folder.at(file), Some(server.into()));
            assert_eq!(folder.refusal(opened), expected, "{opened}");
        }
        let _ = fs::remove_file(folder.at("repo/.git/objects/info/alternates"));
        match old {
            Some(old) => fs::write(folder.at(file), old).unwrap(),
            // That of the alternates may be gone by now.
            None => fs::remove_file(folder.at(file)).unwrap_or_default(),
        }
        folder.passes(if opened == "plain" { "repo" } else { opened });
    }
}

#[test]
fn a_config_that_names_a_server_is_refused_before_any_look() {
    let folder = Fixture::new("histq-guard-config");
    folder.write("repo/.git/more", "[include]\npath = evil\n");
    let config = fs::read_to_string(folder.at("repo/.git/config")).unwrap();
    let keys = [
        // Those that git was seen to open.
        ("include", "path"),
        ("includeIf \"gitdir:/no/such\"", "path"),
        ("core", "worktree"),
        ("core", "excludesFile"),
        ("core", "attributesFile"),
        ("core", "hooksPath"),
        ("mailmap", "file"),
        ("blame", "ignoreRevsFile"),
        ("diff", "orderFile"),
        ("fetch", "bundleURI"),
        // Others, and what is no path.
        ("commit", "template"),
        ("gpg \"ssh\"", "allowedSignersFile"),
        ("http \"https://a.invalid\"", "sslCAInfo"),
        ("user", "signingKey"),
        ("submodule \"a\"", "gitdir"),
        ("credential", "helper"),
        ("alias", "x"),
        ("any \"b\"", "thing"),
    ];
    for (section, key) in keys {
        for file in [
            "repo/.git/config",
            "repo/.git/config.worktree",
            "repo/.git/evil",
        ] {
            for server in SERVERS {
                if file.ends_with("evil") {
                    folder.write("repo/.git/config", "[include]\npath = more\n");
                }
                let text = format!("[{section}]\n\t{key} = {}\n", quoted(server));
                folder.write(file, &format!("{config}{text}"));
                let expected = (folder.at(file), Some(server.into()));
                assert_eq!(folder.refusal("repo/src"), expected, "{text}");
                fs::remove_file(folder.at(file)).unwrap();
            }
            folder.write("repo/.git/config", &config);
        }
    }

    let server = "//histq.invalid/x";
    for line in [
        "[core]excludesFile=:(optional)//histq.invalid/x",
        "[core]excludesFile=%(prefix)///histq.invalid/x",
        "[any]thing=%(prefix)///histq.invalid/x",
        "[fetch]bundleURI=file:////histq.invalid/x",
        "[any]thing=file:////histq.invalid/x",
        "[extensions]refStorage=files:////histq.invalid/x",
        "[core]excludesFile=/\"/histq.invalid\"/\\\nx # a comment",
        "\u{FEFF}[CORE]\r\n\tEXCLUDESFILE\t=\t//histq.invalid/x\r\n",
        "[core \"no\"]a=1\n[a \"]\\\"\"]b\n[core]excludesFile=//histq.invalid/x",
    ] {
        folder.write("repo/.git/config", line);
        let (file, place) = folder.refusal("repo");
        assert_eq!(file, folder.at("repo/.git/config"), "{line}");
        assert!(place.unwrap().ends_with(server), "{line}");
    }
    // Git would stop there, but it takes what comes before that.
    for line in [
        "[core",
        "[core]\nbare",
        "[core]\nbare = \"a",
        "[core]\nbare = a\\q",
        "[core]\n_ = 1",
        "[core]\nbare = \0",
        "[include]\npath = \\u002f/histq.invalid",
    ] {
        let is_whole = line.ends_with("bare");
        folder.write("repo/.git/config", line);
        if is_whole {
            folder.passes("repo");
        } else {
            let expected = (folder.at("repo/.git/config"), None);
            assert_eq!(folder.refusal("repo"), expected, "{line}");
        }
    }
    folder.write(
        "repo/.git/config",
        "[a]\nb = \"//me:secret\\n@histq.invalid/x\"\n",
    );
    let place = folder.refusal("repo").1.unwrap();
    assert_eq!(place, "//me:secret\u{FFFD}@histq.invalid/x");
}

/// Git reads a name only up to a NUL, and what stands behind it must not make a missing file of it. Windows opens
/// `evil` for some other names too.
#[test]
fn a_name_that_reads_as_another_is_refused() {
    let folder = Fixture::new("histq-guard-names");
    let network = [("GIT_ALLOW_PROTOCOL", "ssh")];
    let guard = Guard::new(PathRules::Windows, NEW);
    let evil = folder.at("repo/evil").replace('\\', "/");
    for (file, prefix) in [
        ("repo/src/.git", "gitdir: "),
        ("repo/.git/commondir", ""),
        ("repo/.git/worktrees/linked/gitdir", ""),
        ("repo/.git/objects/info/alternates", ""),
        ("repo/.git/remotes/old", "URL: "),
    ] {
        let old = fs::read(folder.at(file)).ok();
        for end in ["\0?", "\0", "/gone\0*", ":a?b", ":a"] {
            folder.write(file, &format!("{prefix}{evil}{end}\n"));
            let args = "ls-remote --end-of-options old";
            assert!(!folder.may_run(&guard, args, &network), "{file}: {end:?}");
        }
        match old {
            Some(old) => fs::write(folder.at(file), old).unwrap(),
            None => fs::remove_file(folder.at(file)).unwrap(),
        }
        folder.passes("repo");
    }
    // One letter and a NUL is no host.
    folder.write("repo/.git/remotes/old", "URL: a\0:x\n");
    assert!(!folder.may_run(&guard, "fetch old", &network));

    // The branch of an old repository without a commit.
    #[cfg(unix)]
    {
        fs::remove_file(folder.at("home/.git/HEAD")).unwrap_or_default();
        folder.git("home", &["init", "-q"]);
        fs::remove_file(folder.at("home/.git/HEAD")).unwrap();
        link_folder("refs/heads/none", &folder.at("home/.git/HEAD"));
        folder.git("home", &["config", "core.hooksPath", "//histq.invalid/x"]);
        assert_eq!(folder.refusal("home").0, folder.at("home/.git/config"));
    }
}

/// These name no server, or git opens none for them.
#[test]
fn what_people_have_in_a_repository_passes() {
    let folder = Fixture::new("histq-guard-honest");
    let config = fs::read_to_string(folder.at("repo/.git/config")).unwrap();
    for name in ["repo", "repo/src/deep", "repo/.git", "linked", "home", "."] {
        folder.passes(name);
    }
    folder.git(".", &["clone", "-q", "--bare", "repo", "bare"]);
    folder.git(".", &["clone", "-q", "--shared", "repo", "shared"]);
    folder.git("repo", &["submodule", "add", "-q", "../bare", "sub"]);
    folder.git("repo", &["config", "extensions.worktreeConfig", "true"]);
    folder.git(
        "linked",
        &["config", "--worktree", "core.sparseCheckout", "true"],
    );
    folder.git("repo", &["worktree", "add", "-q", "--detach", "../gone"]);
    fs::remove_dir_all(folder.at("gone")).unwrap();
    // As a crash leaves it. Where git needs a path it is none.
    for text in ["", "\n", "\0\0\0"] {
        folder.write("repo/.git/worktrees/gone/gitdir", text);
        folder.passes("repo");
        folder.write("repo/.git/worktrees/linked/commondir", text);
        assert!(folder.check(&folder.at("linked")).is_err());
        folder.write("repo/.git/worktrees/linked/commondir", "../..\n");
    }
    for name in ["bare", "bare/refs", "shared", "repo/sub", "linked", "repo"] {
        folder.passes(name);
    }
    // Git fails there, without a look at another place.
    folder.write("broken/.git", "gitdir: ../repo/.git/worktrees/no\n");
    folder.passes("broken");
    folder.write("broken/.git", "gitdir: ../copy\n");
    folder.write("copy/HEAD", "ref: refs/heads/main\n");
    folder.write("copy/commondir", "gone\n");
    folder.passes("broken");
    folder.write("broken/.git", "no path");
    folder.passes("broken");
    // A folder without a repository, in which git goes on above.
    fs::create_dir_all(folder.at("repo/src/.git")).unwrap();
    folder.passes("repo/src/deep");

    folder.write(
        "home/.gitconfig-work",
        "[user]\n\temail = ada@histq.invalid\n",
    );
    folder.write("repo/.husky/pre-commit", "");
    let windows = r"C:\Users\ada\hooks";
    let texts = [
        // A drive that is not there.
        ("include", "path", "Q:/histq/gone"),
        ("include", "path", "~/.gitconfig-work"),
        ("include", "path", "NUL"),
        ("include", "path", "/dev/null"),
        ("includeIf \"gitdir:~/work/\"", "path", "~/.gitconfig-work"),
        (
            "includeIf \"hasconfig:remote.*.url:https://a/**\"",
            "path",
            "~/gone",
        ),
        ("includeIf \"gitdir://histq.invalid/x/\"", "path", "gone"),
        ("core", "excludesFile", "~/.gitignore"),
        ("core", "excludesFile", ""),
        ("core", "attributesFile", "%(prefix)/etc/gitattributes"),
        ("core", "hooksPath", ".husky"),
        ("core", "hooksPath", windows),
        ("core", "hooksPath", "/dev/null"),
        ("commit", "template", ":(optional).gitmessage"),
        (
            "core",
            "sshCommand",
            "C:/Windows/System32/OpenSSH/ssh.exe -i ~/.ssh/a",
        ),
        ("core", "commentString", "//"),
        ("diff", "wordRegex", r"\\w+"),
        ("diff \"a\"", "wordRegex", r"\\w+"),
        ("diff \"a\"", "xfuncname", r"\\section"),
        ("diff \"a\"", "funcname", r"\\section"),
        ("core", "editor", "code --wait //x"),
        (
            "credential",
            "helper",
            "!f() { echo //histq.invalid/x; }; f",
        ),
        ("alias", "x", "!git log // \\\\a"),
        ("filter \"lfs\"", "process", "git-lfs filter-process"),
        ("fetch", "bundleURI", "https://ada:secret@histq.invalid/x"),
        ("extensions", "refStorage", "files"),
        ("http", "proxy", "http://histq.invalid:8080"),
        ("http", "pinnedPubkey", "sha256//AAAA=;sha256//BBBB="),
        ("user", "signingKey", "Ada <ada@histq.invalid>"),
        ("user", "signingKey", "key::ssh-ed25519 AAAA"),
        ("user", "signingKey", "~/.ssh/id_ed25519.pub"),
        ("url \"//histq.invalid/x\"", "insteadOf", "work:"),
        ("url \"https://a\"", "insteadOf", r"\\histq.invalid\x"),
        ("remote \"a\"", "url", r"\\histq.invalid\x"),
        ("remote \"a\"", "pushurl", "//histq.invalid/x"),
        ("submodule \"a\"", "url", "//histq.invalid/x"),
        ("branch \"a\"", "remote", "//histq.invalid/x"),
        ("safe", "directory", "%(prefix)///histq.invalid/x"),
    ];
    for (section, key, value) in texts {
        let text = format!("[{section}]\n{key} = {} ; why\n", quoted(value));
        folder.write("repo/.git/config", &format!("{config}{text}"));
        assert_eq!(folder.check(&folder.at("repo/src")), Ok(()), "{text}");
    }
    folder.write("repo/.git/config", &config);

    // By other rules nothing is checked. Nor is a repository that the command would not take.
    folder.write("plain/.git", "gitdir: //histq.invalid/x\n");
    let plain = folder.at("plain");
    let cancel = CancelToken::new();
    let own = OWN.map(Into::into);
    let guard = Guard::new(PathRules::Posix, NEW);
    let posix = guard.check(Path::new(&plain), &own, &folder.env, &cancel);
    assert_eq!(posix, Ok(()));
    let mut elsewhere = folder.env.clone();
    elsewhere.push(("GIT_DIR".into(), folder.at("plain/.git").into()));
    let guard = Guard::new(PathRules::Windows, NEW);
    let refused = guard.check(Path::new(&folder.at("repo")), &own, &elsewhere, &cancel);
    let (file, place) = ("GIT_DIR".into(), None);
    assert_eq!(refused, Err(GitError::RefusedPlace { file, place }));
    // Only git's own folder may be the worktree, for a git that runs in there: then git opens nothing else.
    for (opened, tree, is_open) in [
        ("repo/.git", ".", true),
        ("repo/.git", "..", false),
        ("repo", ".", false),
        ("repo/src", ".", false),
        ("plain", ".", false),
    ] {
        let mut here = folder.env.clone();
        here.push(("GIT_WORK_TREE".into(), tree.into()));
        let checked = guard.check(Path::new(&folder.at(opened)), &own, &here, &cancel);
        assert_eq!(checked.is_ok(), is_open, "{opened} {tree}: {checked:?}");
    }
    cancel.cancel();
    let cancelled = guard.check(Path::new(&plain), &own, &folder.env, &cancel);
    assert_eq!(cancelled, Err(GitError::Cancelled));
}

/// By the rules of Windows two separators at the start name a server and a share; on Unix such a path still opens.
#[cfg(unix)]
#[test]
fn on_a_share_only_that_share_is_open_and_no_link_counts() {
    let folder = Fixture::new("histq-guard-share");
    let share = |name: &str| format!("/{}", folder.at(name));
    let outside = "//histq.invalid/x";
    folder.write("far/config", "[broken");
    for (hooks, is_open) in [
        (share("repo/hooks"), true),
        ("../home/hooks".into(), true),
        (outside.into(), false),
    ] {
        folder.git("repo", &["config", "core.hooksPath", &hooks]);
        for opened in ["repo", "repo/src/deep", "linked"] {
            assert_eq!(folder.check(&share(opened)).is_ok(), is_open, "{hooks}");
        }
    }
    // It is there, but the command runs on a drive: a look into it would find a broken config.
    let config = fs::read_to_string(folder.at("repo/.git/config")).unwrap();
    let include = format!("[include]\npath = {}\n", share("far/config"));
    folder.write("repo/.git/config", &include);
    let expected = (folder.at("repo/.git/config"), Some(share("far/config")));
    assert_eq!(folder.refusal("repo"), expected);
    folder.write("repo/.git/config", &config.replace(outside, "hooks"));

    for link in LINKS {
        let path = folder.at(link);
        fs::create_dir_all(Path::new(&path).parent().unwrap()).unwrap();
        let old = fs::rename(&path, folder.at("old")).is_ok();
        std::os::unix::fs::symlink(folder.at("old"), &path).unwrap();
        assert!(folder.check(&share("repo")).is_err(), "{link}");
        // Git takes a link for a `HEAD` only when it leads to `refs/`.
        let is_head = link.ends_with("HEAD");
        assert_eq!(folder.check(&folder.at("repo")).is_err(), is_head, "{link}");
        fs::remove_file(&path).unwrap();
        if old {
            fs::rename(folder.at("old"), path).unwrap();
        }
    }
    assert_eq!(folder.check(&share("repo")), Ok(()));
    // In a nested repository, and in a worktree that only a config names.
    let guard = Guard::new(PathRules::Windows, NEW);
    let may = |args: &str| folder.may_run_in(&share("repo"), &guard, args, &[]);
    folder.git("repo/src", &["init", "-q"]);
    folder.git("repo/src", &["config", "core.worktree", "../deep"]);
    for link in ["repo/src/.gitmodules", "repo/src/deep/.gitmodules"] {
        assert!(may("status"));
        link_folder(&folder.at("gone"), &folder.at(link));
        assert!(!may("status") && may("rev-parse HEAD"), "{link}");
        fs::remove_file(folder.at(link)).unwrap();
    }

    // On a drive a link may stand on the way, but behind one git goes up from where it leads.
    std::os::unix::fs::symlink(folder.at("home"), folder.at("repo/near")).unwrap();
    for (hooks, is_near) in [("near/x", true), ("near/../x", false), ("src/../x", true)] {
        folder.git("repo", &["config", "core.hooksPath", hooks]);
        assert_eq!(folder.check(&folder.at("repo")).is_ok(), is_near, "{hooks}");
    }
}

/// Where a link to a server counts, each with what is there or could be.
const LINKS: [&str; 15] = [
    "repo/.git",
    "repo/.git/HEAD",
    "repo/.git/index",
    "repo/.git/packed-refs",
    "repo/.git/objects",
    "repo/.git/objects/ab",
    "repo/.git/objects/info",
    "repo/.git/objects/pack/a.idx",
    "repo/.git/refs",
    "repo/.git/refs/remotes",
    "repo/.git/reftable/tables.list",
    "repo/.gitmodules",
    "repo/.git/logs",
    "repo/.git/info/attributes",
    "repo/.git/worktrees/linked",
];

#[cfg(windows)]
#[test]
fn a_link_to_a_server_is_refused_and_one_on_a_drive_passes() {
    use std::os::windows::fs::{symlink_dir, symlink_file};
    let folder = Fixture::new("histq-guard-links");
    fs::create_dir_all(folder.at("home/real")).unwrap();
    let link = |target: &str, path: &str, is_file: bool| {
        let make = if is_file { symlink_file } else { symlink_dir };
        make(target, path).expect("an administrator, or Windows in developer mode");
    };
    for name in LINKS {
        let path = folder.at(name);
        fs::create_dir_all(Path::new(&path).parent().unwrap()).unwrap();
        let is_file = Path::new(&path).is_file() || path.ends_with("idx");
        let old = fs::rename(&path, folder.at("old")).is_ok();
        link(r"\\histq.invalid\x", &path, is_file);
        assert_eq!(folder.refusal("repo").0, path);
        let remove = |path: &str| fs::remove_file(path).or_else(|_| fs::remove_dir(path));
        remove(&path).unwrap();
        if old {
            link(&folder.at("old"), &path, is_file);
            // How git sees a link there is not known.
            let is_head = name.ends_with("HEAD");
            assert_eq!(folder.check(&folder.at("repo")).is_err(), is_head, "{name}");
            remove(&path).unwrap();
            fs::rename(folder.at("old"), path).unwrap();
        }
    }
    // Where a submodule has its hooks, also for a git that looks no further there.
    let hooks = folder.at("repo/.git/modules/sub/hooks");
    fs::create_dir_all(Path::new(&hooks).parent().unwrap()).unwrap();
    link(r"\\histq.invalid\x", &hooks, false);
    let guard = Guard::new(PathRules::Windows, None);
    assert!(!folder.may_run(&guard, "merge x", &[]));
    fs::remove_dir(&hooks).unwrap();
    // In the worktree, on the way of a value.
    link(r"\\histq.invalid\x", &folder.at("repo/hooks"), false);
    link(&folder.at("home/real"), &folder.at("repo/near"), false);
    for (hooks, is_near) in [("hooks", false), ("hooks/x", false), ("near", true)] {
        folder.git("repo", &["config", "core.hooksPath", hooks]);
        assert_eq!(folder.check(&folder.at("repo")).is_ok(), is_near, "{hooks}");
    }
}

// MARK: - The index

const FILE: u32 = 0o100_644;
const FOLDER: u32 = 0o040_000;
const SUBMODULE: u32 = 0o160_000;

/// An index as somebody could make it by hand. Its checksum is empty, which git accepts.
struct Index {
    content: Vec<u8>,
    version: u32,
    count: u32,
    previous: Vec<u8>,
}

impl Index {
    fn new(version: u32) -> Self {
        let mut content = b"DIRC".to_vec();
        content.extend(version.to_be_bytes());
        content.extend([0; 4]);
        Self {
            content,
            version,
            count: 0,
            previous: Vec::new(),
        }
    }

    fn of(version: u32, names: &[&[u8]]) -> Self {
        let mut index = Self::new(version);
        for name in names {
            index.add(name, FILE);
        }
        index
    }

    fn add(&mut self, name: &[u8], mode: u32) {
        let start = self.content.len();
        self.content.extend([0; 24]);
        self.content.extend(mode.to_be_bytes());
        self.content.extend([0; 12]);
        self.content.extend([1; 20]);
        let length = u16::try_from(name.len().min(0xFFF)).unwrap();
        self.content.extend(length.to_be_bytes());
        if self.version == 4 {
            let same = name
                .iter()
                .zip(&self.previous)
                .take_while(|(one, other)| one == other);
            let same = same.count();
            self.content
                .push(u8::try_from(self.previous.len() - same).unwrap());
            self.content.extend([&name[same..], b"\0"].concat());
            self.previous = name.to_vec();
        } else {
            self.content.extend(name);
            let length = (self.content.len() - start + 8) & !7;
            self.content.resize(start + length, 0);
        }
        self.count += 1;
        self.content[8..12].copy_from_slice(&self.count.to_be_bytes());
    }

    /// The end of its entries.
    fn end(&self) -> u32 {
        self.content.len().try_into().unwrap()
    }

    fn with(mut self, extensions: &[(&[u8; 4], Vec<u8>)]) -> Vec<u8> {
        for (name, data) in extensions {
            self.content.extend(*name);
            self.content
                .extend(u32::try_from(data.len()).unwrap().to_be_bytes());
            self.content.extend(data);
        }
        self.content.extend([0; 20]);
        self.content
    }
}

/// An untracked cache with one folder and one untracked name in it.
fn untracked_cache(folder: &[u8], name: &[u8]) -> Vec<u8> {
    let mut data = b"\x02x\0".to_vec();
    data.extend([0; 2 * 36 + 4 + 2 * 20]);
    data.extend(b".gitignore\0\x02\x00\x01\0\x01\x00");
    data.extend([folder, b"\0", name, b"\0"].concat());
    // Three empty bitmaps.
    data.extend([0; 3 * 12 + 1]);
    data
}

fn numbers(numbers: &[u32]) -> Vec<u8> {
    numbers
        .iter()
        .flat_map(|number| number.to_be_bytes())
        .collect()
}

/// By the rules of Windows each leads elsewhere.
const FAR: [&[u8]; 32] = [
    b"//histq.invalid/x/y",
    b"\\\\histq.invalid\\x\\y",
    b"\\??\\UNC\\histq.invalid\\x",
    b"/x",
    b"a//histq.invalid",
    b"C:x",
    b"C:/x",
    b"1:x",
    "é:x".as_bytes(),
    b"\xE9:x",
    b"../x",
    b"..",
    b"a/../../x",
    b"a\\..\\x",
    b"a/./x",
    b"a/...",
    b"a/.. /x",
    b"a/. ./x",
    b"a/ /x",
    b"a/:x",
    b"a/..:b/x",
    b".git/hooks/x",
    b"a/.GIT/x",
    b"a/.git",
    b"a/.git. . /x",
    b"a/.git::$INDEX_ALLOCATION/x",
    b"a/.git :x",
    b"a/git~1/x",
    b"a/GIT~23.",
    "a/.g\u{200C}it/x".as_bytes(),
    b"a/",
    b"a\\",
];

/// Git in WSL lets them in, and in the worktree they stay.
const NEAR: [&[u8]; 18] = [
    b".gitattributes",
    b".github/a",
    b"...a",
    b"a ",
    b"a.",
    b"a/.git-x",
    b"a/.gitx",
    b"a/C:b",
    b"a/b:c",
    b"a\\b",
    b"ab:c",
    b"aux.c",
    b"dir. /a",
    b"git~",
    b"git~1a",
    b"nul",
    b"x\xFF\xFE",
    "\u{FEFF}é?".as_bytes(),
];

/// Git looks at the names in an index as they are written there, also for a read.
#[test]
fn an_index_with_a_name_that_leads_elsewhere_is_refused() {
    let folder = Fixture::new("histq-guard-index");
    let index = "repo/.git/index";
    let write = |file: &str, content: Vec<u8>| fs::write(folder.at(file), content).unwrap();
    let refuses = |file: &str, opened: &str, what: &dyn std::fmt::Debug| {
        let guard = Guard::new(PathRules::Windows, NEW);
        for args in ["rev-parse HEAD", "status"] {
            let args: Vec<_> = args.split(' ').map(Into::into).collect();
            let cancel = CancelToken::new();
            let result = guard.check(Path::new(&folder.at(opened)), &args, &folder.env, &cancel);
            let Err(GitError::RefusedPlace { file: found, .. }) = result else {
                panic!("{what:?}: {args:?}: {result:?}");
            };
            assert_eq!(found, folder.at(file), "{what:?}");
        }
    };

    for far in FAR {
        let what = String::from_utf8_lossy(far);
        for version in [2, 3, 4] {
            write(index, Index::of(version, &[b"a/b", far]).with(&[]));
            refuses(index, "repo", &(version, &what));
        }
        let mut entries = Index::new(2);
        entries.add(far, SUBMODULE);
        write(index, entries.with(&[]));
        refuses(index, "repo/src/deep", &what);
        if far != b"a/" {
            let mut entries = Index::new(3);
            entries.add(&[far, b"/"].concat(), FOLDER);
            write(index, entries.with(&[(b"sdir", Vec::new())]));
            refuses(index, "repo", &("sparse", &what));
            for data in [untracked_cache(far, b"x"), untracked_cache(b"x", far)] {
                write(index, Index::new(2).with(&[(b"UNTR", data)]));
                refuses(index, "repo", &("untracked", &what));
            }
        }
    }
    let far: &[u8] = b"//histq.invalid/x";
    let place = Some("//histq.invalid/x".into());
    write(index, Index::of(2, &[far]).with(&[]));
    assert_eq!(folder.refusal("repo"), (folder.at(index), place));

    // The shared index of a split one, whose own entry without a name only changes one there.
    let shared = "repo/.git/sharedindex.0707070707070707070707070707070707070707";
    let split = Index::of(2, &[b"", b"b"]).with(&[(b"link", vec![7; 20])]);
    write(index, split);
    write(shared, Index::of(2, &[b"a", far]).with(&[]));
    refuses(shared, "repo", &"shared");
    write(shared, Index::of(2, &[b"a"]).with(&[]));
    folder.passes("repo");
    fs::remove_file(folder.at(shared)).unwrap();

    // The index of a worktree is not that of the repository.
    write(index, Index::of(2, &[b"a"]).with(&[]));
    let linked = "repo/.git/worktrees/linked/index";
    write(linked, Index::of(2, &[far]).with(&[]));
    refuses(linked, "linked", &"linked");
    folder.passes("repo");

    let conflicts = "repo/.git/MERGE_RR";
    let id = "0123456789012345678901234567890123456789";
    for (text, is_near) in [
        (format!("{id}\ta/b\0{id}.12\tc\0"), true),
        (String::new(), true),
        (format!("{id}\ta/b\0{id}.12\t//histq.invalid/x\0"), false),
        (format!("{id}\t../x"), false),
        (format!("{id}\t\0"), false),
        (format!("{id}. 1\ta\0"), false),
        (format!("{id} a\0"), false),
        ("a\0".into(), false),
    ] {
        write(conflicts, text.clone().into());
        if is_near {
            folder.passes("repo");
        } else {
            refuses(conflicts, "repo", &text);
        }
    }
}

/// With several threads git starts to read where a table says.
#[test]
fn an_index_that_git_reads_in_another_way_is_refused() {
    let folder = Fixture::new("histq-guard-offsets");
    let index = folder.at("repo/.git/index");
    let is_open = |content: &[u8]| {
        fs::write(&index, content).unwrap();
        folder.check(&folder.at("repo")).is_ok()
    };
    // Each takes 72 bytes in version 2. In version 4 the first takes 67, the second 65, and the last shares nothing
    // with the one before it.
    let names: [&[u8]; 3] = [b"a/b", b"a/c", b"d"];
    for (version, table, is_right) in [
        (2, &[1, 12, 3][..], true),
        (2, &[1, 12, 1, 84, 2], true),
        (2, &[1, 12, 1, 84, 1, 156, 1], true),
        (2, &[1, 12, 1, 85, 2], false),
        (2, &[1, 84, 2], false),
        (2, &[1, 12, 2], false),
        (2, &[1, 12, 4], false),
        (2, &[1, 12, 3, 12, 1], false),
        (2, &[2, 12, 3], false),
        (2, &[1, 12], false),
        (2, &[], false),
        (4, &[1, 12, 2, 144, 1], true),
        (4, &[1, 12, 1, 79, 2], false),
        (4, &[1, 12, 3], true),
    ] {
        let entries = Index::of(version, &names);
        let end = entries.end();
        let table = numbers(table);
        let ending = [end.to_be_bytes().to_vec(), vec![0; 20]].concat();
        let content = entries.with(&[(b"IEOT", table.clone()), (b"EOIE", ending)]);
        assert_eq!(is_open(&content), is_right, "{version}: {table:?}");
    }
    let end = Index::of(2, &names).end();
    let ending = |end: u32| [end.to_be_bytes().to_vec(), vec![0; 20]].concat();
    assert!(is_open(
        &Index::of(2, &names).with(&[(b"EOIE", ending(end))])
    ));
    let early = ending(end - 72);
    assert!(!is_open(&Index::of(2, &names).with(&[(b"EOIE", early)])));
    // One that only stands in another extension.
    let hidden = [b"EOIE".to_vec(), numbers(&[24]), ending(end)].concat();
    assert!(!is_open(&Index::of(2, &names).with(&[(b"XXXX", hidden)])));

    // Git reads no name of these, so it opens nothing.
    let good = Index::of(2, &names).with(&[(b"TREE", b"\x001 0\n".to_vec())]);
    let changed = |at: usize, byte: u8| {
        let mut content = good.clone();
        content[at] = byte;
        content
    };
    assert!(is_open(&good) && is_open(b"") && is_open(b"DIRC"));
    assert!(is_open(&changed(0, b'd')) && is_open(&changed(7, 5)));
    // Of these it may.
    let tree = good.len() - 20 - 5 - 8;
    for (at, byte) in [
        // How many entries there are, how long a name is, a flag that no git knows, and how long an extension is.
        (11, 2),
        (11, 4),
        (8, 255),
        (12 + 61, 2),
        (12 + 60, 0x40),
        (tree + 7, 4),
        (tree + 7, 6),
        (tree + 4, 1),
    ] {
        assert!(!is_open(&changed(at, byte)), "{at}: {byte}");
    }
    for length in 32..good.len() {
        // Without the extension it is whole again.
        assert_eq!(is_open(&good[..length]), length == tree + 20, "{length}");
    }
    assert!(!is_open(&Index::of(2, &[b"a", b""]).with(&[])));
    // Only the zeros behind its last name are cut.
    let whole = Index::of(2, &[b"a/b"]).with(&[]);
    assert!(is_open(&whole) && !is_open(&whole[..whole.len() - 1]));
    // More flags stand in front of a name.
    let marked = |flags: u16| {
        let name = [&flags.to_be_bytes()[..], b"a/b"].concat();
        let mut content = Index::of(3, &[&name]).with(&[]);
        content[12 + 60..][..2].copy_from_slice(&[0x40, 3]);
        content
    };
    assert!(is_open(&marked(0x2000)) && !is_open(&marked(1)));
    // It says that there are more folders than it has.
    let cached = |count: u8| {
        let mut data = untracked_cache(b"x", b"y");
        let at = data
            .windows(5)
            .position(|part| part == b"\x02\x00\x01\0\x01");
        data[at.unwrap()] = count;
        Index::of(2, &names).with(&[(b"UNTR", data)])
    };
    assert!(is_open(&cached(2)) && !is_open(&cached(3)));
    // It takes more from the name before it than that has.
    let mut compressed = Index::of(4, &names).with(&[]);
    assert_eq!(compressed[79 + 62], 1);
    assert!(is_open(&compressed));
    compressed[79 + 62] = 9;
    assert!(!is_open(&compressed));

    // Git reads the format once, in the config of the repository, and it says how long a hash is.
    let config = fs::read_to_string(folder.at("repo/.git/config")).unwrap();
    let format = "[extensions]\n\tobjectFormat = sha1\n";
    folder.write("repo/.git/other", format);
    for (added, is_right) in [
        (format, true),
        ("[include]\n\tpath = other\n", false),
        (&format.repeat(2), false),
    ] {
        folder.write("repo/.git/config", &format!("{config}{added}"));
        assert_eq!(is_open(&good), is_right, "{added}");
    }
}

/// As git itself writes them.
#[test]
fn an_honest_index_passes() {
    let folder = Fixture::new("histq-guard-indexes");
    let index = folder.at("repo/.git/index");
    for name in ["a/b/c", "a/d", "e", "src/x"] {
        folder.write(&format!("repo/{name}"), name);
    }
    folder.git("repo", &["add", "-A"]);
    folder.git("repo", &["commit", "-q", "-m", "files"]);
    // The version of an index, in which `needed` stand.
    let check = |repo: &str, needed: &[&str]| {
        let index = folder.at(&format!("{repo}/.git/index"));
        let content = fs::read(&index).unwrap();
        for needed in needed {
            let mut parts = content.windows(needed.len());
            assert!(parts.any(|part| part == needed.as_bytes()), "{needed}");
        }
        for name in [repo, &format!("{repo}/src")] {
            assert_eq!(folder.check(&folder.at(name)), Ok(()), "{needed:?}");
        }
        // It was read, and not passed over.
        fs::write(&index, &content[..content.len() - 1]).unwrap();
        assert!(folder.check(&folder.at(repo)).is_err(), "{needed:?}");
        fs::write(&index, &content).unwrap();
        content[7]
    };
    assert_eq!(check("repo", &["TREE"]), 2);
    folder.write("repo/later", "");
    folder.git("repo", &["add", "-N", "later"]);
    assert_eq!(check("repo", &["later"]), 3);
    folder.git("repo", &["update-index", "--index-version", "4"]);
    assert_eq!(check("repo", &[]), 4);
    folder.git("repo", &["update-index", "--force-untracked-cache"]);
    folder.write("repo/new/deep/file", "");
    folder.git("repo", &["status", "--porcelain"]);
    check("repo", &["UNTR", "new/"]);
    folder.git("repo", &["update-index", "--split-index"]);
    folder.write("repo/e", "changed");
    folder.git("repo", &["add", "e"]);
    check("repo", &["link"]);
    folder.git("repo", &["update-index", "--no-split-index"]);
    folder.git("repo", &["update-index", "--no-untracked-cache"]);
    folder.git("repo", &["reset", "-q", "--hard"]);
    folder.git(
        "repo",
        &["sparse-checkout", "init", "--cone", "--sparse-index"],
    );
    check("repo", &["sdir", "src/"]);
    folder.git("repo", &["sparse-checkout", "disable"]);

    folder.git(".", &["init", "-q", "--object-format=sha256", "long"]);
    folder.write("long/src/a", "a");
    folder.git("long", &["add", "-A"]);
    folder.git("long", &["commit", "-q", "-m", "files"]);
    check("long", &["TREE"]);

    // With so many git writes the table for its threads.
    let id = "ce013625030ba8dba906f756967f9e9ca394464a";
    let list: String = (0..25_000)
        .map(|at| format!("100644 {id}\tf/{at:06}/a\n"))
        .collect();
    let mut git = Command::new(git_program())
        .args(["-c", "index.threads=4", "update-index", "--index-info"])
        .current_dir(folder.at("repo"))
        .env_clear()
        .envs(folder.env.clone())
        .stdin(std::process::Stdio::piped())
        .spawn()
        .unwrap();
    std::io::Write::write_all(&mut git.stdin.take().unwrap(), list.as_bytes()).unwrap();
    assert!(git.wait().unwrap().success());
    for version in ["4", "2"] {
        folder.git(
            "repo",
            &[
                "-c",
                "index.threads=4",
                "update-index",
                "--index-version",
                version,
            ],
        );
        let found = check("repo", &["IEOT", "EOIE"]);
        assert_eq!(found.to_string(), version);
    }

    for version in [2, 3, 4] {
        let mut entries = Index::of(version, &NEAR);
        entries.add(b"sub", SUBMODULE);
        entries.add(&[b'x'; 5_000], FILE);
        let untracked = NEAR.map(|name| (b"UNTR", untracked_cache(name, name)));
        fs::write(&index, entries.with(&untracked)).unwrap();
        folder.passes("repo");
        let mut folders = untracked_cache(b"x", b"new/");
        fs::write(
            &index,
            Index::new(version).with(&[(b"UNTR", folders.clone())]),
        )
        .unwrap();
        folder.passes("repo");
        folders.truncate(folders.len() - 40);
        fs::write(&index, Index::new(version).with(&[(b"UNTR", folders)])).unwrap();
        assert!(folder.check(&folder.at("repo")).is_err());
    }
}

/// The index of a nested repository counts for a command that opens it, and the one that a variable names for any.
#[test]
fn every_index_that_a_command_opens_is_read() {
    let folder = Fixture::new("histq-guard-which");
    folder.git(".", &["clone", "-q", "--bare", "repo", "bare"]);
    folder.git("repo", &["submodule", "add", "-q", "../bare", "sub"]);
    folder.git("repo/src", &["init", "-q"]);
    let guard = Guard::new(PathRules::Windows, NEW);
    let bad = Index::of(2, &[b"//histq.invalid/x"]).with(&[]);
    for index in ["repo/.git/modules/sub/index", "repo/src/.git/index"] {
        let old = fs::read(folder.at(index)).ok();
        assert!(folder.may_run(&guard, "status", &[]), "{index}");
        fs::write(folder.at(index), &bad).unwrap();
        assert!(!folder.may_run(&guard, "status", &[]), "{index}");
        assert!(folder.may_run(&guard, "rev-parse HEAD", &[]), "{index}");
        fs::remove_file(folder.at(index)).unwrap();
        if let Some(old) = old {
            fs::write(folder.at(index), old).unwrap();
        }
    }

    let other = folder.at("home/index");
    let may = |file: &str| folder.may_run(&guard, "rev-parse HEAD", &[("GIT_INDEX_FILE", file)]);
    assert!(may(&other) && may("gone") && may("") && !may("//histq.invalid/x"));
    fs::write(&other, &bad).unwrap();
    assert!(!may(&other) && !may("../home/index"));
    fs::copy(folder.at("repo/.git/index"), &other).unwrap();
    fs::write(folder.at("repo/.git/index"), &bad).unwrap();
    assert!(may(&other) && !may(""));
}

// MARK: - Nested repositories

const EVIL: &str = "gitdir: //histq.invalid/x\n";

/// Those that leave nested repositories alone, as the apps send them.
const READS: [&str; 34] = [
    "log --no-show-signature --encoding=UTF-8 -z --exclude=refs/stash --all --date-order --format=%H --",
    "log --no-show-signature --ignore-missing --no-walk=unsorted --stdin --no-ext-diff --no-textconv --root -M \
     --numstat -z --format=%H",
    "--literal-pathspecs log --no-show-signature --encoding=UTF-8 -z --no-ext-diff --no-textconv --format=%H \
     --name-status --follow --end-of-options HEAD -- a",
    "--literal-pathspecs log --no-color --no-notes --no-follow --no-diff-merges --no-renames --no-relative \
     --no-ext-diff --no-textconv -z --name-only --date=short --format=%H -Gone --end-of-options HEAD --",
    "log -g -z --no-show-signature --date=unix --format=%H --end-of-options HEAD --",
    "stash list -z --no-show-signature --format=%H",
    "for-each-ref --count=1 --format=%(refname) refs/heads",
    "rev-list --count --stdin --not --exclude=a --all",
    "rev-list --count --left-right a...b --",
    "rev-parse --path-format=absolute --git-path hooks --show-toplevel",
    "symbolic-ref -q --short HEAD",
    "worktree list --porcelain -z",
    "--literal-pathspecs blame --porcelain --no-textconv --no-color-lines --no-color-by-age -L1,9 HEAD -- a",
    "cat-file --batch-check=%(objecttype)",
    "cat-file blob --end-of-options HEAD:a",
    "--literal-pathspecs ls-tree -r -z --full-name --end-of-options HEAD -- a",
    "ls-files -s -z --full-name -- a",
    "ls-files -u -z",
    "config -z --show-scope --get-regexp ^diff",
    "remote",
    "remote -v",
    "remote get-url --push --all --end-of-options origin",
    "ls-remote --get-url --end-of-options origin",
    "--literal-pathspecs diff-tree -r -p --root --diff-merges=first-parent --no-commit-id --no-color --no-ext-diff \
     --no-textconv --src-prefix=a/ --dst-prefix=b/ --no-relative -M -U3 -w --end-of-options HEAD -- a",
    "--literal-pathspecs diff --cached --no-color --no-ext-diff --no-textconv -M -U3 --ignore-submodules=dirty \
     --end-of-options HEAD -- a",
    "diff --no-color --name-status -z -M --end-of-options a b --",
    "--literal-pathspecs diff --no-color --no-ext-diff --no-textconv -M --ignore-submodules=dirty \
     --end-of-options a...b --",
    "diff-index --cached --quiet --ignore-submodules=none HEAD --",
    "show --no-ext-diff --no-textconv --end-of-options HEAD:a",
    "--literal-pathspecs grep --null --no-color --full-name --no-column --no-recurse-submodules --no-textconv -I -n \
     -F -e one HEAD --",
    "format-patch --stdout --binary --no-cover-letter --no-base --no-signoff --no-thread --no-attach --no-signature \
     -M a..b --end-of-options",
    "merge-base --is-ancestor --end-of-options a b",
    "show-ref --verify --quiet refs/heads/a",
    "hash-object -t tree --stdin",
];

/// Those that open them, or may.
const OTHERS: [&str; 34] = [
    "status --porcelain=v2 -z --branch --untracked-files=all --ignore-submodules=dirty",
    "commit -m one",
    "fetch --end-of-options origin",
    "fetch --no-write-fetch-head --end-of-options . a:refs/heads/b",
    "add -A",
    "checkout a",
    "stash push -u",
    "stash",
    "clean -n",
    "submodule status",
    "worktree add ../b",
    "merge-tree --write-tree a b",
    "remote update",
    "ls-remote origin",
    "unknown",
    "diff --",
    "diff --cached-too --",
    "diff HEAD --",
    // Without `--` the second may be a path, and these name one commit.
    "diff HEAD a",
    "diff :/a..b --",
    "diff HEAD^{/a..b} --",
    "diff -U 3 HEAD --",
    "diff-index HEAD --",
    "diff-files",
    "ls-files --others -z",
    "ls-files -s --recurse-submodules",
    "ls-files -m",
    "grep one HEAD --",
    // With `log.diffMerges=remerge`.
    "log -m --name-only",
    "show --diff-merges=on HEAD",
    "log -p --submodule",
    "log -p --submodule=log",
    "log -p --subm=log",
    "-c diff.submodule=log log -p",
];

#[test]
fn only_what_opens_a_nested_repository_is_refused_for_one() {
    let folder = with_submodule("histq-guard-nested");
    let guard = Guard::new(PathRules::Windows, NEW);
    let may_all = |all: &[&str]| all.iter().all(|args| folder.may_run(&guard, args, &PINNED));
    assert!(may_all(&READS) && may_all(&OTHERS));

    let config = folder.at("repo/.git/modules/sub/config");
    let honest = fs::read_to_string(&config).unwrap();
    // One after the other: a submodule, one without a checkout, and folders nobody tracks.
    for (file, text) in [
        ("repo/sub/.git", EVIL),
        (
            "repo/.git/modules/sub/config",
            "[include]\npath = //histq.invalid/x\n",
        ),
        (
            "repo/.git/modules/sub/objects/info/alternates",
            "//histq.invalid/x\n",
        ),
        ("repo/new/deep/.git", EVIL),
        ("repo/new/.GIT/commondir", "//histq.invalid/x\n"),
        ("repo/sub/new/.git", EVIL),
    ] {
        if text != EVIL || file.contains("new") {
            let _ = fs::remove_file(folder.at("repo/sub/.git"));
        }
        folder.write(&file.replace("commondir", "HEAD"), "ref: refs/heads/main\n");
        folder.write(file, text);
        for args in READS {
            assert!(folder.may_run(&guard, args, &PINNED), "{file}: {args}");
        }
        // A volume may tell the case apart.
        if Path::new(&folder.at(file).replace(".GIT", ".git")).exists() {
            for args in OTHERS {
                assert!(!folder.may_run(&guard, args, &PINNED), "{file}: {args}");
            }
        }
        fs::remove_file(folder.at(file)).unwrap();
        fs::write(&config, &honest).unwrap();
        folder.write("repo/sub/.git", "gitdir: ../.git/modules/sub\n");
        assert!(may_all(&OTHERS), "{file}");
    }

    // Without the pin the repository's config decides what a diff shows: `diff.submodule=log` opens submodules.
    folder.write("repo/sub/.git", EVIL);
    let mut late = PINNED.to_vec();
    late.push(("GIT_CONFIG_PARAMETERS", "'diff.submodule=log'"));
    let log = [PINNED[0], PINNED[1], ("GIT_CONFIG_VALUE_0", "log")];
    for (args, is_diff) in [
        ("log -p", true),
        ("show HEAD", true),
        ("diff a b --", true),
        ("remote", false),
    ] {
        for env in [&[][..], &log, &late] {
            assert_eq!(folder.may_run(&guard, args, env), !is_diff, "{args}");
        }
        assert!(folder.may_run(&guard, args, &PINNED));
    }
    assert!(folder.may_run(&guard, "show --submodule=short HEAD", &[]));

    // What runs with every refresh turns the program of `core.fsmonitor` off without a `-c`, which would make the git
    // unknown.
    let off = [("GIT_CONFIG_PARAMETERS", "'core.fsmonitor'='false'")];
    for args in [
        "diff-index --cached --quiet --ignore-submodules=none a --",
        "ls-files -u -z --full-name -- :/",
    ] {
        assert!(folder.may_run(&guard, args, &off));
        assert!(!folder.may_run(&guard, &format!("-c core.fsmonitor=false {args}"), &[]));
    }
}

const NETWORK: [(&str, &str); 1] = [("GIT_ALLOW_PROTOCOL", "ssh:https:git")];
const NOT_OF_USER: [(&str, &str); 1] = [("GIT_PROTOCOL_FROM_USER", "0")];

/// A repository with a remote and a submodule, both of a server in the network.
fn with_submodule(name: &str) -> Fixture {
    add_submodule(Fixture::new(name))
}

fn add_submodule(folder: Fixture) -> Fixture {
    folder.git(".", &["clone", "-q", "--bare", "repo", "bare"]);
    folder.git("repo", &["submodule", "add", "-q", "../bare", "sub"]);
    folder.git("repo", &["remote", "add", "origin", "https://a.invalid/x"]);
    let url = "https://a.invalid/sub";
    folder.git("repo/sub", &["remote", "set-url", "origin", url]);
    folder.git("repo", &["config", "submodule.sub.url", url]);
    let module = format!("[submodule \"sub\"]\npath = sub\nurl = {url}\n");
    folder.write("repo/.gitmodules", &module);
    folder
}

const NO_BUNDLES: [(&str, &str); 2] = [("fetch.bundleURI", ""), ("transfer.bundleURI", "false")];
const NO_FILES: (&str, &str) = (
    "lfs.customtransfer.lfs-standalone-file.path",
    "histq-refused",
);
const NO_ROOTS: [(&str, &str); 2] = [
    ("url.https://localhost:1/slash/.insteadOf", "/"),
    ("url.https://localhost:1/backslash/.insteadOf", r"\"),
];
const NO_DIFF: (&str, &str) = ("commit.verbose", "false");
const SHARE: &str = "//histq.invalid/x";
const SHARE_FILE: &str = "file:////histq.invalid/x";
/// What keeps every URL on that server as it is, but for a longer `insteadOf` of the user.
const SERVER: [&str; 2] = ["//histq.invalid/", r"\\histq.invalid\"];

/// `first`, and what lets git-lfs copy from each of `files`, which are the URLs of the remote `name`.
fn and_own(first: &[(&str, &str)], name: &str, files: &[&str]) -> Vec<(String, String)> {
    let owned = |(key, value): (&str, &str)| (key.to_owned(), value.to_owned());
    let mut all: Vec<_> = first.iter().copied().map(owned).collect();
    if !files.is_empty() {
        all.extend([("remote.lfsdefault", name), ("remote.lfspushdefault", name)].map(owned));
    }
    for (at, file) in files.iter().enumerate() {
        let agent = format!("histq-own-{}", at + 1);
        let args = format!("-c 'lfs.url={file}' -c 'lfs.pushurl={file}' lfs standalone-file");
        let of_agent = |key: &str| format!("lfs.customtransfer.{agent}.{key}");
        all.extend([
            (of_agent("path"), "git".into()),
            (of_agent("args"), args),
            (of_agent("concurrent"), "false".into()),
            (format!("lfs.{file}.standalonetransferagent"), agent.clone()),
        ]);
    }
    all
}

/// All five, what keeps each of `kept` as it is, and the same.
fn all_settings_of(name: &str, kept: &[&str], files: &[&str]) -> Vec<(String, String)> {
    let keys = kept.iter().map(|url| format!("url.{url}.insteadOf"));
    let keys: Vec<_> = keys.collect();
    let mut first = [&NO_BUNDLES[..], &[NO_FILES], &NO_ROOTS].concat();
    first.extend(keys.iter().map(|key| &**key).zip(kept.iter().copied()));
    and_own(&first, name, files)
}

fn all_settings(kept: &[&str], files: &[&str]) -> Vec<(String, String)> {
    all_settings_of("origin", kept, files)
}

/// The `file://` URL of a path on this computer.
fn file_url(path: &str) -> String {
    let path = path.replace('\\', "/");
    let encoded = path.trim_start_matches('/').bytes().map(|byte| match byte {
        b'-' | b'.' | b'_' | b'~' | b'/' | b':' => char::from(byte).to_string(),
        _ if byte.is_ascii_alphanumeric() => char::from(byte).to_string(),
        _ => format!("%{byte:02X}"),
    });
    format!("file:///{}", encoded.collect::<String>())
}

/// The `.lfsconfig` of a commit can send git-lfs to a path. It only may use one when the user's remote is one, and what
/// counts for that is the remote that git-lfs takes, also where git goes to none.
#[test]
fn git_lfs_uses_no_path_beside_a_remote_in_the_network() {
    let folder = Fixture::new("histq-guard-lfs");
    let guard = Guard::new(PathRules::Windows, NEW);
    let git = "repo/.git/config";
    let old = fs::read_to_string(folder.at(git)).unwrap();
    let mut wrong = Vec::new();
    let mut check = |config: &str, args: &str, wanted: &[(String, String)]| {
        folder.write(git, &format!("{old}{config}"));
        let words: Vec<_> = args.split(' ').map(Into::into).collect();
        let (at, cancel) = (folder.at("repo"), CancelToken::new());
        let settings = guard.settings(Path::new(&at), &words, &folder.env, &cancel);
        if settings.as_deref() != Ok(wanted) {
            wrong.push(format!("{args}: {config}{settings:?}"));
        }
    };
    let remote = |name: &str, url: &str| format!("[remote \"{name}\"]\nurl = {url}\n");
    let of_branch = |name: &str| format!("[branch \"main\"]\nremote = {name}\n");
    let far = remote("origin", "https://a.invalid/x");
    let share = remote("origin", SHARE);
    let none = all_settings(&[], &[]);
    let near_share = all_settings(&SERVER, &[SHARE_FILE]);
    let on_drive = all_settings(&[], &["file:///D:/x"]);
    let up_on_drive = all_settings_of("up", &[], &["file:///D:/x"]);

    for args in [
        "switch other",
        "restore -- a",
        "stash pop",
        "-c merge.directoryRenames=false merge other",
        "push --end-of-options origin",
        "pull",
    ] {
        check(&far, args, &none);
        check(&share, args, &near_share);
    }
    // Git compares the case too.
    let kept = ["//HISTQ.invalid/", r"\\HISTQ.invalid\"];
    let wanted = all_settings(&kept, &["file:////HISTQ.invalid/x"]);
    check(&remote("origin", "//HISTQ.invalid/x"), "pull", &wanted);
    let main = of_branch("up");
    for (config, wanted) in [
        // The remote that git-lfs takes is a path.
        (
            remote("origin", "file://histq.invalid/x"),
            &all_settings(&[], &["file://histq.invalid/x"]),
        ),
        (remote("origin", "D:/x"), &on_drive),
        (
            remote("origin", "../x"),
            &all_settings(&[], &[&file_url(&folder.at("x"))]),
        ),
        (remote("up", "D:/x"), &up_on_drive),
        (remote("up", "D:/x") + &far + &main, &up_on_drive),
        // It is none, or none is there.
        (String::new(), &none),
        (remote("origin", "git@a.invalid:x"), &none),
        (remote("up", "https://a.invalid/x") + &share + &main, &none),
        (share.clone() + &main, &none),
        (share.clone() + &of_branch("."), &none),
        (share.clone() + "url = https://a.invalid/x\n", &none),
        (share.clone() + "pushurl = https://a.invalid/x\n", &none),
        (remote("up", "D:/x") + &remote("b", "D:/y"), &none),
        (
            remote("up", "D:/x") + "[remote \"b\"]\nfetch = +a:b\n",
            &none,
        ),
        // More decides where it goes, or git may not read all of it.
        (
            share.clone() + "[url \"https://a.invalid/\"]\ninsteadOf = //\n",
            &none,
        ),
        (share.clone() + "[remote]\nlfsDefault = origin\n", &none),
        (share.clone() + "[remote]\npushDefault = origin\n", &none),
        (share.clone() + "[remote]\nlfsPushDefault = origin\n", &none),
        (
            share.clone() + "[branch \"main\"]\npushRemote = origin\n",
            &none,
        ),
        (share.clone() + "[lfs]\nurl = https://a.invalid/x\n", &none),
        (
            share.clone() + "[lfs]\npushUrl = https://a.invalid/x\n",
            &none,
        ),
        (share.clone() + "lfsUrl = https://a.invalid/x\n", &none),
        (share.clone() + "lfsPushUrl = https://a.invalid/x\n", &none),
        (
            share.clone() + &of_branch("origin") + "remote = up\n",
            &none,
        ),
    ] {
        check(&config, "switch other", wanted);
    }
    folder.write("repo/.git/more", &share);
    check("[include]\npath = more\n", "switch other", &near_share);
    check(
        "[includeIf \"gitdir:/x/\"]\npath = more\n",
        "switch other",
        &none,
    );
    // Not clear in which folder.
    check(&share, "-C sub switch other", &none);

    // A `push` that names its remote goes there alone, whatever the branch has.
    let near = |url: &str| remote("up", url);
    let (up, origin) = (
        "push --end-of-options up main",
        "push --end-of-options origin main",
    );
    let to_up = all_settings_of("up", &SERVER, &[SHARE_FILE]);
    let web = "pushurl = https://a.invalid/x\n";
    for (config, args, wanted) in [
        (share.clone() + &near("https://a.invalid/x"), up, &none),
        (near("D:/x") + &far + &main, origin, &none),
        (far.clone() + &near(SHARE), up, &to_up),
        (
            near("https://a.invalid/x") + &share + &main,
            origin,
            &near_share,
        ),
        // Only its URLs for a push count.
        (far.clone() + "pushurl = D:/x\n", origin, &on_drive),
        (
            far.clone() + "pushurl = D:/x\n",
            "pull --end-of-options origin main",
            &none,
        ),
        (share.clone() + web, origin, &none),
        (far.clone() + "pushurl = D:/x\n" + web, origin, &none),
        // Git goes to those of the group instead.
        (
            remote("origin", "D:/x") + "[remotes]\norigin = up\n" + &near("https://a.invalid/x"),
            origin,
            &none,
        ),
    ] {
        check(&config, args, wanted);
    }

    // For a `clone` the repository around it says nothing.
    for config in [&far, &share] {
        check(config, "clone -- https://a.invalid/x new", &none);
        check(config, "clone -- git@a.invalid:x new", &none);
        check(config, "clone -- //histq.invalid/x new", &near_share);
        check(config, "clone -- D:/x new", &on_drive);
    }
    // Without a branch it is `origin`, and a branch that nobody can read may have another one.
    folder.git("repo", &["checkout", "-q", "--detach"]);
    check(&(share.clone() + &main), "switch other", &near_share);
    folder.write("repo/.git/HEAD", "ref: refs/heads/a..b\n");
    check(&share, "switch other", &none);
    assert!(wrong.is_empty(), "{wrong:#?}");
}

/// Git also takes another place for a URL that starts with a separator, so that must not meet one of the user's.
#[test]
fn only_what_can_start_git_lfs_reads_no_url_with_a_root() {
    let folder = Fixture::new("histq-guard-roots");
    let guard = Guard::new(PathRules::Windows, NEW);
    let git = "repo/.git/config";
    let old = fs::read_to_string(folder.at(git)).unwrap();
    let far = "[remote \"origin\"]\nurl = https://a.invalid/x\n";
    let mut wrong = Vec::new();
    let mut check = |config: &str, args: &str, wanted: &[(String, String)]| {
        folder.write(git, &format!("{old}{far}{config}"));
        let words: Vec<_> = args.split(' ').map(Into::into).collect();
        let (at, cancel) = (folder.at("repo"), CancelToken::new());
        let settings = guard.settings(Path::new(&at), &words, &folder.env, &cancel);
        if settings.as_deref() != Ok(wanted) {
            wrong.push(format!("{args}: {config}{settings:?}"));
        }
    };
    let share = "[remote \"share\"]\nurl = //histq.invalid/x\n[remotes]\ng = share\n";
    let none = all_settings(&[], &[]);
    let few = &none[..3];
    let to_share = all_settings(&SERVER, &[]);
    // Neither a filter nor a hook of git-lfs, but some show or change the URL of a remote.
    for args in [
        "fetch",
        "fetch --all",
        "fetch --end-of-options origin",
        "ls-remote --get-url origin",
        "ls-remote --end-of-options origin",
        "remote -v",
        "remote get-url origin",
        "remote rename origin b",
        "config --list",
        "config --remove-section a",
        "rev-parse HEAD",
        "cat-file -p HEAD",
        "log --submodule=short",
    ] {
        check("", args, few);
        check(share, args, few);
    }
    check(share, "fetch --end-of-options share", few);
    // Beside a share the guard refuses this one.
    check("", "-c a.b=c remote -v", few);
    // These go to no remote.
    for args in [
        "am",
        "apply a",
        "checkout -- a",
        "cherry-pick a",
        "-c a.b=c merge other",
        "rebase main",
        "reset --hard",
        "restore -- a",
        "revert a",
        "stash pop",
        "status",
        "switch other",
        "worktree add ../new",
        "clone -- https://a.invalid/x new",
        "anything else",
    ] {
        check("", args, &none);
        check(share, args, &none);
    }
    let contacts = [
        "pull",
        "pull --all",
        "pull --end-of-options origin main",
        "push",
        "push --end-of-options origin main",
        "submodule add -- https://a.invalid/x new",
        "submodule update",
    ];
    for args in contacts {
        check("", args, &none);
        // Only one goes there too.
        let goes_there = args == "pull --all";
        check(share, args, if goes_there { &to_share } else { &none });
    }
    // With this key the path alone changes nothing.
    let with_key = format!("{share}[remote]\nlfsDefault = share\n");
    check(&with_key, "push --end-of-options share main", &to_share);
    check(share, "pull --end-of-options share main", &to_share);
    let push = "push --end-of-options origin main";
    for (config, wanted) in [
        (r#"[remote "b"]url = \\\\histq.invalid\\x"#, &none),
        ("[remote \"b\"]\nurl = /x\n", &none),
        ("[remote \"b\"]\npushurl = //histq.invalid/x\n", &none),
        ("[remote]\npushDefault = //histq.invalid/x\n", &none),
        ("[branch \"b\"]\nremote = //histq.invalid/x\n", &none),
        ("[branch \"b\"]\npushRemote = //histq.invalid/x\n", &none),
        ("[submodule \"b\"]\nurl = //histq.invalid/x\n", &none),
        // No URL to which it goes, or none for certain.
        ("[includeIf \"gitdir:/x/\"]\npath = more\n", &none),
        (
            "pushurl = //histq.invalid/x\n[remote]\nlfsDefault = origin\n",
            &to_share,
        ),
        (
            "pushurl = https://a.invalid/y\nurl = //histq.invalid/x\n",
            &none,
        ),
        // None of these starts with one.
        ("[remote \"b\"]\nurl = D:/x\n", &none),
        ("[remote \"b\"]\nurl = ../x\n", &none),
        ("[remote \"b\"]\nurl = file://histq.invalid/x\n", &none),
        ("[remote \"b\"]\nurl = a:/x\n", &none),
        // Git rewrites a URL only once.
        ("[url \"//histq.invalid/\"]\ninsteadOf = b:\n", &none),
    ] {
        folder.write("repo/.git/more", share);
        check(config, push, wanted);
    }
    for (args, wanted) in [
        ("push --end-of-options //histq.invalid/x main", &to_share),
        (r"push --end-of-options \\histq.invalid\x main", &to_share),
        ("pull --end-of-options /x main", &all_settings(&["/x"], &[])),
        // What it clones has another remote than this repository.
        ("submodule add -- //histq.invalid/x new", &to_share),
        // Then a nested one may be `//histq.invalid/y`.
        (
            "pull --end-of-options file://histq.invalid/x main",
            &to_share,
        ),
        ("pull --end-of-options D:/x main", &none),
    ] {
        check("", args, wanted);
    }
    let pull = "pull --end-of-options origin main";
    let main = "[branch \"main\"]\nremote = share\n[remote]\nlfsDefault = share\n";
    for (config, args, wanted) in [
        // A `pull` takes the first URL, and none of a push.
        ("pushurl = //histq.invalid/x\n", pull, &none),
        ("url = //histq.invalid/x\n", pull, &none),
        ("url = //histq.invalid/x\n", push, &to_share),
        // An empty one can be the end of all before it, so it is not clear where git goes.
        ("url =\nurl = //histq.invalid/x\n", push, &none),
        (main, "pull", &to_share),
        (main, "submodule add -- ../y new", &to_share),
    ] {
        let config = format!("{config}{share}");
        check(&config, args, wanted);
    }
    for (file, text) in [
        ("repo/.git/remotes/b", "URL: //histq.invalid/x\n"),
        ("repo/.git/branches/b", "//histq.invalid/x#main\n"),
    ] {
        check("", push, &none);
        folder.write(file, text);
        check("", push, &none);
        check("", "push --end-of-options b main", &to_share);
        check("", "switch other", &none);
        fs::remove_file(folder.at(file)).unwrap();
    }
    assert!(wrong.is_empty(), "{wrong:#?}");
}

/// A `git` in `repo` as the apps run it.
fn guarded(folder: &Fixture, guard: Option<Guard>, args: &[&str]) -> GitCommand {
    let mut git = GitCommand::new(git_program(), folder.at("repo"), StopMode::KillTree);
    git.env.clone_from(&folder.env);
    git.args = args.iter().map(Into::into).collect();
    git.guard = guard.map(Arc::new);
    git
}

/// Beside a remote that is a path. A repository can name one only for that.
#[test]
fn git_lfs_uses_no_path_where_git_may_not_or_nobody_asked() {
    let folder = Fixture::new("histq-guard-unasked");
    let guard = Guard::new(PathRules::Windows, NEW);
    let config = "[remote \"origin\"]\nurl = D:/x\n[remote \"up\"]\nurl = https://a.invalid/x\n\
                  [remote \"z\"]\nurl = /z\n";
    let old = fs::read_to_string(folder.at("repo/.git/config")).unwrap();
    folder.write("repo/.git/config", &format!("{old}{config}"));
    let mut wrong = Vec::new();
    let mut check = |env: Option<(&str, &str)>, args: &str, wanted: &[(String, String)]| {
        let words: Vec<_> = args.split(' ').map(Into::into).collect();
        let mut all = folder.env.clone();
        all.extend(env.map(|(name, value)| (name.into(), value.into())));
        let (at, cancel) = (folder.at("repo"), CancelToken::new());
        let settings = guard.settings(Path::new(&at), &words, &all, &cancel);
        if settings.as_deref() != Ok(wanted) {
            wrong.push(format!("{env:?} {args}: {settings:?}"));
        }
    };
    let none = all_settings(&[], &[]);
    let own = all_settings(&[], &["file:///D:/x"]);
    let gone = [
        ("GIT_ALLOW_PROTOCOL", "https"),
        ("GIT_ALLOW_PROTOCOL", "ssh:https:git"),
        ("GIT_ALLOW_PROTOCOL", ""),
        ("GIT_PROTOCOL_FROM_USER", "0"),
    ];
    for env in gone {
        for args in [
            "switch other",
            "pull --end-of-options up main",
            "push --end-of-options up main",
            "submodule update",
            "submodule update --no-fetch",
            "fetch --end-of-options up",
            "ls-remote --end-of-options up",
            "clone -- https://a.invalid/x new",
            "commit --file=-",
            "add -A",
        ] {
            check(Some(env), args, &none);
        }
        // They go nowhere, and show or change what stands there.
        for args in [
            "remote -v",
            "remote get-url z",
            "ls-remote --get-url z",
            "remote rename z y",
            "config --list",
            "config --unset a.b",
        ] {
            check(Some(env), args, &none[..3]);
        }
    }
    for env in [
        None,
        Some(("GIT_ALLOW_PROTOCOL", "ssh:https:http:git:file")),
    ] {
        check(env, "switch other", &own);
        check(env, "pull --end-of-options origin main", &own);
        check(env, "submodule update --no-fetch", &own);
        // What it clones has remotes of its own, and nobody asked for those.
        check(env, "submodule update", &none);
        check(env, "submodule add -- https://a.invalid/x new", &none);
        check(env, "submodule add -- D:/x new", &none);
        check(env, "submodule add -- ../x new", &none);
    }
    assert!(wrong.is_empty(), "{wrong:#?}");
}

/// As git-lfs makes one of it, and encoded, because before 3.8.1 it cuts the line of a key at the first `=`, and
/// because a shell gets it too.
#[test]
fn a_remote_that_is_a_path_gets_the_url_that_git_lfs_looks_for() {
    let folder = Fixture::new("histq-guard-lfs-url");
    let guard = Guard::new(PathRules::Windows, NEW);
    let old = fs::read_to_string(folder.at("repo/.git/config")).unwrap();
    let mut wrong = Vec::new();
    let mut check = |config: &str, args: &[&str], kept: &[&str], files: &[&str]| {
        folder.write("repo/.git/config", &format!("{old}{config}"));
        let words: Vec<_> = args.iter().map(Into::into).collect();
        let (at, cancel) = (folder.at("repo"), CancelToken::new());
        let settings = guard.settings(Path::new(&at), &words, &folder.env, &cancel);
        if settings.as_deref() != Ok(&*all_settings(kept, files)) {
            wrong.push(format!("{args:?}: {config}{settings:?}"));
        }
    };
    let origin = |url: &str| format!("[remote \"origin\"]\nurl = {}\n", quoted(url));
    let near = file_url(&folder.at("a b"));
    for (url, file) in [
        ("D:/a b=c%d", "file:///D:/a%20b%3Dc%25d"),
        ("D:/a?b#c\td", "file:///D:/a%3Fb%23c%09d"),
        ("D:/it's!\u{e9}", "file:///D:/it%27s%21%C3%A9"),
        ("D:/x/", "file:///D:/x"),
        (r"d:\x\y.git", "file:///d:/x/y.git"),
        ("D:/../a/./b//../c", "file:///D:/a/c"),
        ("file:///D:/x/", "file:///D:/x"),
        ("file:///D:/a b=c", "file:///D:/a%20b%3Dc"),
        ("file:///D:/a%20b", "file:///D:/a%20b"),
        (
            "file:////histq.invalid/a%20b",
            "file:////histq.invalid/a%20b",
        ),
        ("file://histq.invalid/x/", "file://histq.invalid/x"),
        ("//histq.invalid/x/", "file:////histq.invalid/x"),
        (r"\\histq.invalid\x y\z", "file:////histq.invalid/x%20y/z"),
        ("//histq.invalid/x/../../y", "file:////histq.invalid/x/y"),
        ("../a b", &near),
    ] {
        let is_on_share = url.starts_with(['/', '\\']);
        let kept = if is_on_share { &SERVER[..] } else { &[] };
        check(&origin(url), &["switch", "other"], kept, &[file]);
    }
    // An entry for a root would count for all below it, and it is not clear where the others lead.
    for url in [
        "/",
        "/..",
        "//",
        "D:/",
        r"D:\",
        "D:/x/..",
        r"\\?\D:\x",
        r"\??\D:\x",
        "//./x/y",
        "D:x",
        "file://histq.invalid",
        "file://histq.invalid/",
        "file:///",
        "file:///%2F",
        "file:///D:/",
        "file:///D:/%2F",
        "file:///%44:/",
    ] {
        check(&origin(url), &["switch", "other"], &[], &[]);
    }
    for url in ["//histq.invalid", "//histq.invalid/.."] {
        check(&origin(url), &["switch", "other"], &SERVER, &[]);
    }
    // The agent would go to the name.
    let named = format!("[remote {}]\nurl = D:/x\n", quoted(SHARE_FILE));
    check(&named, &["switch", "other"], &[], &[]);
    // What the repository makes of a URL stays so.
    let rewrites = |key: &str| format!("[url \"D:/\"]\n{key} = //histq.invalid/\n");
    let both = ["file:///D:/x", SHARE_FILE];
    let switch = ["switch", "other"];
    check(
        &(origin(SHARE) + &rewrites("insteadOf")),
        &switch,
        &[],
        &both,
    );
    check(
        &(origin(SHARE) + &rewrites("pushInsteadOf")),
        &switch,
        &SERVER,
        &both,
    );
    // The whole URL would beat this one.
    let drive = if cfg!(windows) { &near[8..10] } else { "" };
    let rooted = file_url(&format!("{drive}/srv/x"));
    check(
        &(origin("/srv/x") + "[url \"D:/\"]\ninsteadOf = /srv/\n"),
        &switch,
        &[],
        &["file:///D:/x", &rooted],
    );
    check(&origin("/srv/x"), &switch, &["/srv/x"], &[&rooted]);

    check("", &["clone", "--", "../a b", "new"], &[], &[&near]);
    check("", &["clone", "--", "D:/x/", "new"], &[], &["file:///D:/x"]);
    assert!(wrong.is_empty(), "{wrong:#?}");
}

/// They write no file of the worktree, and a hook of the user may go to a remote that is a path.
#[test]
fn an_add_and_a_commit_leave_each_url_as_it_is() {
    let folder = Fixture::new("histq-guard-commit");
    let guard = Guard::new(PathRules::Windows, NEW);
    let old = fs::read_to_string(folder.at("repo/.git/config")).unwrap();
    let all = all_settings(&[], &[]);
    let first = [&NO_BUNDLES[..], &[NO_FILES]].concat();
    let first_of_commit = [&first[..], &[NO_DIFF]].concat();
    let of_commit = and_own(&first_of_commit, "", &[]);
    let mut wrong = Vec::new();
    let mut check = |args: &str, wanted: &[(String, String)]| {
        let words: Vec<_> = args.split(' ').map(Into::into).collect();
        let (at, cancel) = (folder.at("repo"), CancelToken::new());
        let settings = guard.settings(Path::new(&at), &words, &folder.env, &cancel);
        if settings.as_deref() != Ok(wanted) {
            wrong.push(format!("{args}: {settings:?}"));
        }
    };
    for (url, files) in [
        ("https://a.invalid/x", &[][..]),
        ("D:/x", &["file:///D:/x"]),
        (SHARE, &[SHARE_FILE]),
    ] {
        let of_add = &and_own(&first, "origin", files);
        let of_commit = and_own(&first_of_commit, "origin", files);
        let config = format!("{old}[remote \"origin\"]\nurl = {url}\n");
        folder.write("repo/.git/config", &config);
        check("add -A", of_add);
        check("--literal-pathspecs add -A -- a", of_add);
        for args in [
            "commit --file=-",
            "commit -F -",
            "commit -m a",
            "commit --amend --no-edit --no-gpg-sign",
            "-c merge.directoryRenames=false commit --amend --file=- --gpg-sign",
        ] {
            check(args, &of_commit);
        }
    }
    folder.write("repo/.git/config", &old);
    // With an editor or a diff in it they can write one, or what they do is not known.
    for args in [
        "commit",
        "commit --amend",
        "commit --file=- -v",
        "commit --file=- --edit",
        "-c Commit.Verbose=2 commit --file=-",
        "-C sub commit --file=-",
        "--other commit --file=-",
        "add -p",
        "add -e",
    ] {
        check(args, &all);
    }
    // The end of this merge puts back what it had stashed.
    let commit = "commit --file=-";
    folder.write("repo/.git/MERGE_AUTOSTASH", "");
    check(commit, &all);
    fs::remove_file(folder.at("repo/.git/MERGE_AUTOSTASH")).unwrap();
    check(commit, &of_commit);
    // There it is no file.
    folder.write(
        "repo/.git/config",
        &format!("{old}[extensions]\nrefStorage = reftable\n"),
    );
    check(commit, &all);
    assert!(wrong.is_empty(), "{wrong:#?}");
}

/// Git shows the diff of all that is not staged when there is nothing to commit, and for that starts the filter.
#[test]
fn a_guarded_commit_starts_no_smudge_filter() {
    let folder = Fixture::new("histq-guard-smudge");
    for (key, value) in [
        ("user.name", "Ada"),
        ("user.email", "ada@histq.invalid"),
        ("filter.x.clean", "cat"),
        ("filter.x.smudge", "echo x >> ../smudged && cat"),
        ("diff.x.textconv", "cat"),
        ("commit.verbose", "2"),
    ] {
        folder.git("repo", &["config", key, value]);
    }
    folder.write("repo/.gitattributes", "*.bin filter=x diff=x\n");
    folder.write("repo/a.bin", "1\n");
    folder.git("repo", &["add", "-A"]);
    folder.git("repo", &["commit", "-qm", "one"]);
    folder.write("repo/a.bin", "2\n");
    let commits = |guard| {
        let git = guarded(&folder, guard, &["commit", "-m", "two"]);
        let error = git.run(&CancelToken::new()).unwrap_err();
        (fs::remove_file(folder.at("smudged")).is_ok(), error)
    };
    let (is_smudged, error) = commits(None);
    assert!(is_smudged, "{error:?}");
    let (is_smudged, error) = commits(Some(Guard::new(PathRules::Windows, NEW)));
    assert!(!is_smudged, "{error:?}");
}

/// What git itself says it got.
#[test]
fn a_guarded_git_gets_the_settings_behind_its_own() {
    let folder = Fixture::new("histq-guard-settings");
    folder.git("repo", &["remote", "add", "origin", "https://a.invalid/x"]);
    // Any command that is not known gets all of them.
    let alias = "alias.lines=config --list --show-scope";
    let settings = |guard: Option<Guard>, more: &[(&str, &str)]| {
        let mut git = guarded(&folder, guard, &["-c", alias, "lines"]);
        let more = more.iter().map(|(name, value)| (name.into(), value.into()));
        git.env.extend(more);
        let output = git.run(&CancelToken::new()).unwrap().stdout;
        let output = String::from_utf8(output).unwrap();
        let lines = output
            .lines()
            .filter_map(|line| line.strip_prefix("command\t"));
        let mut lines: Vec<_> = lines.map(str::to_owned).collect();
        // Its own option is still the last one.
        assert_eq!(lines.pop().as_deref(), Some(alias));
        lines
    };
    let own = [
        ("GIT_CONFIG_COUNT", "1"),
        ("GIT_CONFIG_KEY_0", "fetch.bundleURI"),
        ("GIT_CONFIG_VALUE_0", "https://a.invalid/x"),
        ("GIT_CONFIG_PARAMETERS", r"'user.name'='Ada'\''s' 'a.b=c d'"),
    ];
    let own_lines = [
        "fetch.bundleuri=https://a.invalid/x",
        "user.name=Ada's",
        "a.b=c d",
    ];
    let added = [
        "fetch.bundleuri=",
        "transfer.bundleuri=false",
        "lfs.customtransfer.lfs-standalone-file.path=histq-refused",
        "url.https://localhost:1/slash/.insteadof=/",
        r"url.https://localhost:1/backslash/.insteadof=\",
    ];
    let windows = || Some(Guard::new(PathRules::Windows, NEW));
    assert_eq!(settings(windows(), &own), [&own_lines[..], &added].concat());
    assert_eq!(settings(windows(), &[]), added);
    assert_eq!(settings(windows(), &[("GIT_CONFIG_PARAMETERS", "")]), added);
    for guard in [None, Some(Guard::new(PathRules::Posix, NEW))] {
        assert_eq!(settings(guard, &own), own_lines);
    }

    let url = "/it's! \u{e9}";
    folder.git("repo", &["remote", "set-url", "origin", url]);
    let at = folder.at("repo");
    let drive = if cfg!(windows) { &at[..2] } else { "" };
    let file = file_url(&format!("{drive}{url}"));
    let of_share = [
        &*format!("url.{url}.insteadof={url}"),
        "remote.lfsdefault=origin",
        "remote.lfspushdefault=origin",
        "lfs.customtransfer.histq-own-1.path=git",
        &format!(
            "lfs.customtransfer.histq-own-1.args=-c 'lfs.url={file}' -c 'lfs.pushurl={file}' lfs standalone-file"
        ),
        "lfs.customtransfer.histq-own-1.concurrent=false",
        &format!("lfs.{file}.standalonetransferagent=histq-own-1"),
    ];
    assert_eq!(
        settings(windows(), &own),
        [&own_lines[..], &added, &of_share].concat()
    );
}

/// Paths on this computer stand in for the share. On Unix they start with a separator too.
#[test]
fn a_guarded_git_still_goes_to_a_remote_that_is_a_path() {
    let folder = Fixture::new("histq-guard-real-share");
    folder.git(".", &["clone", "-q", "--bare", "repo", "near"]);
    folder.git(".", &["clone", "-q", "--bare", "repo", "bare"]);
    let near = format!(
        "file:///{}",
        folder.at("near").replace('\\', "/").trim_start_matches('/')
    );
    let share = folder.at("bare");
    folder.git("repo", &["remote", "add", "origin", &near]);
    folder.git("repo", &["remote", "add", "share", &share]);
    folder.git("repo", &["config", "user.name", "Ada"]);
    folder.git("repo", &["config", "user.email", "ada@histq.invalid"]);
    folder.commit("repo");
    let run = |args: &str| {
        let words: Vec<_> = args.split(' ').collect();
        let git = guarded(&folder, Some(Guard::new(PathRules::Windows, NEW)), &words);
        let output = git.run(&CancelToken::new());
        let output = output.unwrap_or_else(|error| panic!("{args}: {error:?}"));
        String::from_utf8(output.stdout).unwrap()
    };
    for args in [
        "push -q --end-of-options share main",
        "push -q --end-of-options origin main",
        "fetch -q --end-of-options share",
        "fetch -q --all",
        "pull -q --end-of-options share main",
        "merge -q share/main",
    ] {
        run(args);
    }
    let lines = |name: &str, url: &str| format!("{name}\t{url} (fetch)\n{name}\t{url} (push)\n");
    assert_eq!(
        run("remote -v"),
        lines("origin", &near) + &lines("share", &share)
    );
    assert_eq!(run("remote get-url share"), format!("{share}\n"));
    assert_eq!(run("ls-remote --get-url share"), format!("{share}\n"));
    run(&format!("clone -q -- {share} ../copy"));

    // A hook gets the settings too. Without its drive the path starts with a separator on Windows too.
    let rooted = &share[share.find(['/', '\\']).unwrap()..];
    folder.git("repo", &["remote", "set-url", "share", rooted]);
    let hook = "repo/.git/hooks/post-commit";
    folder.write(hook, "#!/bin/sh\ngit push -q share HEAD:refs/heads/hook\n");
    #[cfg(unix)]
    fs::set_permissions(
        folder.at(hook),
        std::os::unix::fs::PermissionsExt::from_mode(0o755),
    )
    .unwrap();
    folder.write("repo/new", "");
    run("add -A");
    // Not one of those that are known.
    run("commit -q -m a");
    assert!(!fs::exists(folder.at("bare/refs/heads/hook")).unwrap());
    run("commit --amend --no-edit");
    assert!(fs::exists(folder.at("bare/refs/heads/hook")).unwrap());
}

/// The guard does not read that config, and the longest start of a URL wins.
#[test]
fn a_share_still_goes_where_the_config_of_the_user_says() {
    let folder = Fixture::new("histq-guard-moved");
    folder.git(".", &["clone", "-q", "--bare", "repo", "bare"]);
    let new = folder.at("").replace('\\', "/");
    for (at, start) in ["//histq.invalid/", "//histq.invalid/git/"]
        .iter()
        .enumerate()
    {
        let config = format!("[url {}]\ninsteadOf = {start}\n", quoted(&new));
        folder.write("home/.gitconfig", &config);
        let (url, name) = (format!("{start}bare"), format!("refs/heads/new{at}"));
        folder.write("repo/.git/config", "[core]\nrepositoryFormatVersion = 0\n");
        folder.git("repo", &["remote", "add", "origin", &url]);
        let head = format!("HEAD:{name}");
        let args = ["push", "-q", "--end-of-options", "origin", &head];
        let push = guarded(&folder, Some(Guard::new(PathRules::Windows, NEW)), &args);
        push.run(&CancelToken::new()).unwrap();
        assert!(fs::exists(folder.at(&format!("bare/{name}"))).unwrap());
    }
}

/// The guard does not see that git goes to such a URL, here because it stands in the user's own config.
#[cfg(unix)]
#[test]
fn a_url_that_the_guard_does_not_know_leads_nowhere() {
    let folder = Fixture::new("histq-guard-closed");
    folder.git(".", &["clone", "-q", "--bare", "repo", "bare"]);
    let share = folder.at("bare");
    folder.git("repo", &["config", "--global", "remote.mine.url", &share]);
    let push = |guard| {
        let args = ["push", "--end-of-options", "mine", "HEAD:refs/heads/new"];
        guarded(&folder, guard, &args).run(&CancelToken::new())
    };
    let error = push(Some(Guard::new(PathRules::Windows, NEW))).unwrap_err();
    let error = format!("{error:?}");
    // A git that was built without curl names only the helper it lacks.
    let is_https = ["https://localhost:1/slash/", "'remote-https' is not"];
    assert!(is_https.iter().any(|text| error.contains(text)), "{error}");
    assert!(!fs::exists(folder.at("bare/refs/heads/new")).unwrap());
    push(None).unwrap();
    assert!(fs::exists(folder.at("bare/refs/heads/new")).unwrap());
}

/// What git 2.56 on Windows opened no server for, whatever stands behind it, and the rest.
#[test]
fn a_url_that_nobody_asked_for_must_lead_to_the_network() {
    let folder = with_submodule("histq-guard-spellings");
    let guard = Guard::new(PathRules::Windows, NEW);
    let config = fs::read_to_string(folder.at("repo/.git/config")).unwrap();
    let modules = fs::read_to_string(folder.at("repo/.gitmodules")).unwrap();
    let network = [
        "https://a.invalid/x",
        "HTTPS://a.invalid//b/x",
        "http://a.invalid:1//b/x",
        "ssh://git@a.invalid/x",
        "ssh://[::1]/x",
        "git://a.invalid/x",
        "a.invalid:x",
        "git@a.invalid:t/x.git",
        "my-host:/t/x",
        "ab:x",
        "https:/x",
        "host:x",
        "user@host:x.git",
        "https://a.invalid/$x",
        ".",
    ];
    let others = [
        "//histq.invalid/x",
        r"\\histq.invalid\x",
        r"/\histq.invalid\x",
        "file://histq.invalid/x",
        "file:////histq.invalid/x",
        "file:///%2Fhistq.invalid/x",
        r"file:///%5C%5Chistq.invalid%5Cx",
        r"https:\\histq.invalid\x",
        r"https://a.invalid\x",
        "https:///x",
        "https://",
        r"ab:\\histq.invalid\x",
        // A `clone` looks for a path of that name first.
        "https://a.invalid/../../lnk",
        "ssh://a.invalid/../../lnk",
        "https://../x",
        "https://a.invalid/x/..",
        "https://a.invalid/.. /x",
        "ab:/../lnk",
        "ab:x/../lnk",
        "ab:../lnk",
        "ab:x:$DATA",
        "ab:x:y",
        "ab:$I30:$INDEX_ALLOCATION",
        "ab:$I30/lnk",
        "codecommit://x",
        "ab::x",
        r"ab::\\histq.invalid\x",
        "ext::sh -c x",
        "other://a.invalid/x",
        "a:x",
        "C:/x",
        r"C:\x",
        "~:x",
        ".:x",
        "..:x",
        "a/b:x",
        "[::1]:x",
        " https://a.invalid/x",
        "a b:x",
        "/x",
        "x",
        "../x",
        "~/x.git",
        "",
    ];
    let urls = network.map(|url| (url, true)).into_iter();
    for (url, is_fine) in urls.chain(others.map(|url| (url, false))) {
        for more in [NETWORK, NOT_OF_USER] {
            let args = ["fetch", "--end-of-options", url].map(Into::into);
            let mut env = folder.env.clone();
            env.extend(more.map(|(name, value)| (name.into(), value.into())));
            let repo = folder.at("repo");
            let result = guard.check(Path::new(&repo), &args, &env, &CancelToken::new());
            assert_eq!(result.is_ok(), is_fine, "{url}");
        }
        let promisor = format!("[remote \"far\"]\nurl = {}\npromisor\n", quoted(url));
        folder.write("repo/.git/config", &format!("{config}{promisor}"));
        assert_eq!(folder.may_run(&guard, "status", &[]), is_fine, "{url}");
        folder.write("repo/.git/config", &config);
        // Behind `./` or `../` it starts from the remote.
        let module = format!("[submodule \"far\"]\nurl = {}\n", quoted(url));
        folder.write("repo/.gitmodules", &format!("{modules}{module}"));
        let may = folder.may_run(&guard, "submodule update", &[]);
        assert_eq!(may, is_fine || url == "../x", "{url}");
        folder.write("repo/.gitmodules", &modules);
    }
}

/// For the remote that the user asks for anything is fine, and for no other.
#[test]
fn only_what_the_user_asks_for_may_be_a_path() {
    let folder = with_submodule("histq-guard-asked");
    let guard = Guard::new(PathRules::Windows, NEW);
    let git = |text: &str| ("repo/.git/config", text.to_owned());
    let sub = |text: &str| ("repo/.git/modules/sub/config", text.to_owned());
    let far = "[remote \"far\"]\nurl = //histq.invalid/x\n";
    let promisor = "[remote \"far\"]\nurl = //histq.invalid/x\npromisor = true\n";
    let places = [
        git("[remote \"origin\"]\nurl = //histq.invalid/x\n"),
        git(far),
        git(promisor),
        git("[remote \"origin\"]\nurl = //histq.invalid/x\npromisor\n"),
        sub(far),
        sub(promisor),
        (
            "repo/.gitmodules",
            "[submodule \"far\"]\nurl = //histq.invalid/x\n".into(),
        ),
        git("[url \"//histq.invalid/\"]\ninsteadOf = https://a.invalid/\n"),
        sub("[remote \"origin\"]\nurl = //histq.invalid/x\n"),
    ];
    let read = [("GIT_ALLOW_PROTOCOL", ""), ("GIT_NO_LAZY_FETCH", "1")];
    let write = &[][..];
    // Whether it may run with a server as the URL of
    // 1. `origin`, 2. another remote, 3. another promisor, 4. `origin` as a promisor,
    // 5. a remote in a submodule, 6. a promisor there, 7. a submodule, 8. what `insteadOf` makes of `origin`,
    // 9. `origin` in a submodule.
    for (args, more, expected) in [
        ("status", write, "yynnynyyy"),
        ("checkout x", write, "yynnynyyy"),
        ("status", &read, "yyyyyyyyy"),
        ("fetch --end-of-options origin", write, "yynyynynn"),
        ("push --end-of-options origin", write, "yynyynyny"),
        (
            "push --recurse-submodules=no --end-of-options origin",
            write,
            "yynyynyny",
        ),
        (
            "push --recurse-submodules=on-demand --end-of-options origin",
            write,
            "yynynnynn",
        ),
        (
            "fetch --no-recurse-submodules --end-of-options origin",
            write,
            "yynyynyny",
        ),
        ("ls-remote --end-of-options origin", write, "yynyynyny"),
        ("fetch --end-of-options .", write, "yynnynyyn"),
        ("fetch --all", write, "yyyyynynn"),
        ("fetch", write, "yynnynynn"),
        ("pull --no-rebase", write, "yynnynynn"),
        ("pull --recurse-submodules", write, "yynnnnnnn"),
        ("clone -- https://b.invalid/x new", write, "yynnynyyy"),
        ("clone -- https://a.invalid/x new", write, "yynnynyny"),
        ("clone -- //histq.invalid/x new", write, "yynnyyyyy"),
        // Not clear which one.
        ("fetch origin", write, "nnnnynynn"),
        ("remote update", write, "nnnnnnynn"),
        (
            "remote add --fetch new https://a.invalid/x",
            write,
            "nnnnnnynn",
        ),
        (
            "remote add --end-of-options new https://a.invalid/x",
            write,
            "yyyyyyyyy",
        ),
        ("remote remove --end-of-options far", write, "yyyyyyyyy"),
        (
            "remote rename --end-of-options far other",
            write,
            "yyyyyyyyy",
        ),
        (
            "remote set-url --end-of-options far https://a.invalid/x",
            write,
            "yyyyyyyyy",
        ),
        (
            "remote get-url --all --end-of-options far",
            write,
            "yyyyyyyyy",
        ),
        ("submodule update", write, "yynnnnnnn"),
        (
            "submodule update --no-fetch --checkout -- sub",
            write,
            "yynnynnny",
        ),
        (
            "submodule add -b x -- https://a.invalid/x new",
            write,
            "yynnynyny",
        ),
        (
            "submodule add -- https://b.invalid/x new",
            write,
            "yynnynyyy",
        ),
        ("submodule add -- //histq.invalid/x new", write, "yynnynyyy"),
        ("submodule init", write, "yynnynyyy"),
        ("submodule sync --recursive", write, "yynnynyyy"),
        ("submodule set-url -- sub x", write, "yynnynyyy"),
        ("remote -v", write, "yyyyyyyyy"),
        (
            "ls-remote --get-url --end-of-options origin",
            write,
            "yyyyyyyyy",
        ),
        ("push --all --end-of-options origin", write, "yynyynyny"),
        ("--unknown fetch", write, "nnnnnnynn"),
        ("--unknown x fetch", write, "nnnnnnnnn"),
        // A git without files, or one that takes the URL for that of a repository.
        ("status", &NETWORK, "yynnynyyy"),
        ("fetch --end-of-options origin", &NETWORK, "nynnynynn"),
        ("fetch --end-of-options origin", &NOT_OF_USER, "nynnynynn"),
        ("fetch --all", &NETWORK, "nnnnynynn"),
        ("fetch --al", &NETWORK, "nnnnynynn"),
        ("fetch", &NETWORK, "nynnynynn"),
        ("-c fetch.all=true fetch", &NETWORK, "nnnnnnynn"),
        ("fetch --no-recurse-submodules", &NOT_OF_USER, "nynnynyny"),
        ("submodule update", &NETWORK, "yynnnnnnn"),
        (
            "submodule add -- https://a.invalid/x new",
            &NETWORK,
            "yynnynyny",
        ),
        (
            "submodule add -- //histq.invalid/x new",
            &NETWORK,
            "nnnnnnnnn",
        ),
        ("remote remove --end-of-options far", &NETWORK, "yyyyyyyyy"),
    ] {
        let is_refused = expected == "nnnnnnnnn";
        assert!(folder.may_run(&guard, args, more) != is_refused, "{args}");
        let found = places.iter().map(|(file, text)| {
            let old = fs::read_to_string(folder.at(file)).unwrap();
            folder.write(file, &format!("{old}{text}"));
            let may = folder.may_run(&guard, args, more);
            folder.write(file, &old);
            if may { 'y' } else { 'n' }
        });
        assert_eq!(found.collect::<String>(), expected, "{args} {more:?}");
    }
}

/// Other ways to a remote than its URL.
#[test]
fn a_remote_that_only_the_config_brings_in_is_not_asked_for() {
    let folder = with_submodule("histq-guard-names");
    let config = fs::read_to_string(folder.at("repo/.git/config")).unwrap();
    let guard = Guard::new(PathRules::Windows, NEW);
    let may = |args: &str, more: &[(&str, &str)]| folder.may_run(&guard, args, more);
    let (origin, all) = ("fetch --end-of-options origin", "fetch --all");
    // Each with the commands that it stops.
    for (text, commands) in [
        // Of a partial clone.
        (
            "[remote \"far\"]\nurl = /x\npartialCloneFilter = blob:none",
            &[origin][..],
        ),
        (
            "[remote \"far\"]\nurl = /x\n[extensions]\npartialClone = far",
            &[origin],
        ),
        (
            "[extensions]\npartialClone = //histq.invalid/x",
            &[origin, all],
        ),
        ("[remote \"//histq.invalid/x\"]\npromisor", &[origin, all]),
        (
            "[remote \"far\"]\nurl = https://a.invalid/x\nurl =\npromisor",
            &[origin, all],
        ),
        // Git may look at the URL as it is written, whatever replaces it.
        (
            "[url \"https://a.invalid/\"]\ninsteadOf = //histq.invalid/\n[remote \"far\"]\n\
             url = //histq.invalid/x\npromisor",
            &[origin],
        ),
        // Of a group.
        (
            "[remote \"far\"]\nurl = /x\n[remotes]\norigin = origin\tfar",
            &[origin],
        ),
        (
            "[remotes]\norigin = origin //histq.invalid/x",
            &[origin, all],
        ),
        (
            "[remotes \"O\"]\nx = origin /x",
            &["fetch --end-of-options O.x", all],
        ),
        // `.` is the repository itself, and nothing else.
        (
            "[remote \".\"]\nurl = //histq.invalid/x",
            &["fetch --end-of-options ."],
        ),
        (
            "[url \"//histq.invalid/\"]\ninsteadOf = .",
            &["fetch --end-of-options ."],
        ),
    ] {
        folder.write("repo/.git/config", &format!("{config}{text}\n"));
        for args in [origin, all, "fetch --end-of-options .", commands[0]] {
            // The recursion goes to nothing evil here.
            let is_promisor = text.contains("artial") || text.contains("promisor");
            let is_refused = commands.contains(&args) || (is_promisor && args != all);
            assert_eq!(may(args, &[]), !is_refused, "{args}: {text}");
        }
        // As the value of that key no command takes a server.
        let is_open = !text.starts_with("[ext");
        let remove = "remote remove --end-of-options far";
        assert_eq!(may(remove, &[]), is_open, "{text}");
    }
    // One that is no text.
    let bytes = [config.as_bytes(), b"[remote \"far\"]\nurl = /\xFF\n"].concat();
    fs::write(folder.at("repo/.git/config"), bytes).unwrap();
    assert!(may("status", &[]) && may(all, &[]) && !may(all, &NETWORK));
    // Without a name git takes no group.
    let group = "[remote \"far\"]\nurl = /x\n[remotes]\ndefault = far\n";
    folder.write("repo/.git/config", &format!("{config}{group}"));
    assert!(may("pull", &[]) && may(origin, &[]) && !may("remote update", &[]));
    let group = "[remotes]\ndefault = origin /x\n";
    folder.write("repo/.git/config", &format!("{config}{group}"));
    assert!(may("pull", &[]) && !may("remote update", &[]));
    // Without files also where a branch or the config names one.
    for (key, args) in [
        ("branch \"main\"]\nremote", "fetch"),
        ("branch \"main\"]\npushRemote", "push"),
        ("remote]\npushDefault", "push"),
    ] {
        for (name, is_fine) in [("//histq.invalid/x", false), ("origin", true), (".", true)] {
            let text = format!("{config}[{key} = {name}\n");
            folder.write("repo/.git/config", &text);
            assert_eq!(may(args, &NETWORK), is_fine, "{key}: {name}");
            assert!(may("fetch", &[]) && may(origin, &NETWORK), "{key}: {name}");
            assert!(may("fetch", &NETWORK) || args == "fetch", "{key}: {name}");
        }
    }
    // Behind the name of the section git puts a dot.
    let text = format!("{config}[remote.o \"x\"]\nurl = /x\n");
    folder.write("repo/.git/config", &text);
    assert!(!may("fetch --end-of-options o.x", &NETWORK) && may(origin, &NETWORK));
    folder.write("repo/.git/config", &config);
    // Where git kept them before it had a config for them.
    let old = "fetch --end-of-options old";
    for (file, text) in [
        ("repo/.git/remotes/old", "URL: /x\nPull: a:b\n"),
        ("repo/.git/branches/old", "/x#main\n"),
    ] {
        folder.write(file, text);
        // Git reads it in a way of its own, so then no name is known.
        assert!(!may(old, &NETWORK) && !may(origin, &NETWORK), "{file}");
        assert!(!may("ls-remote --end-of-options add", &NETWORK));
        assert!(may(old, &[]) && !may(all, &NETWORK), "{file}");
        folder.write(file, &text.replace("/x", "https://a.invalid/x"));
        assert!(!may(old, &NETWORK) && !may(origin, &NETWORK), "{file}");
        assert!(may(all, &NETWORK), "{file}");
        fs::remove_file(folder.at(file)).unwrap();
    }

    // What the config of a folder below says, in which git goes on above, is not said of the repository.
    folder.write("repo/src/HEAD", "x\n");
    for name in ["objects", "refs"] {
        fs::create_dir_all(folder.at("repo/src").to_owned() + "/" + name).unwrap();
    }
    let far = "[remote \"far\"]\nurl = https://b.invalid/x\n";
    let text = format!("{far}[url \"//histq.invalid/\"]\ninsteadOf = https://a.invalid/\n");
    folder.write("repo/src/config", &text);
    let may = |args| folder.may_run_in(&folder.at("repo/src"), &guard, args, &NETWORK);
    assert!(may(origin) && !may("fetch --end-of-options far"));
}

/// Teams keep a project and its submodules on one share or drive, and the user goes there anyway.
#[test]
fn nested_remotes_may_be_where_the_user_goes() {
    let folder = with_submodule("histq-guard-team");
    let guard = Guard::new(PathRules::Windows, NEW);
    let (git, sub) = ("repo/.git/config", "repo/.git/modules/sub/config");
    let read = |file: &str| fs::read_to_string(folder.at(file)).unwrap();
    let (old_git, old_sub) = (read(git), read(sub));
    let far = |url: &str| format!("[remote \"far\"]\nurl = {}\n", quoted(url));
    let branch = "[branch \"main\"]\nremote = far\n";
    for (own, nested, is_near) in [
        ("//nas.invalid/t/x", "//nas.invalid/t/sub", true),
        (r"\\NAS.invalid\t\x", "file://nas.invalid/other/sub", true),
        ("file://nas.invalid/t/x", r"\\nas.invalid\t\sub", true),
        ("//nas.invalid/t/x", "//histq.invalid/x", false),
        ("//nas.invalid/t/x", "//nas.invalid/../x", false),
        ("//nas.invalid/t/x", "file://nas.invalid/%2e%2e/x", false),
        ("//nas.invalid/t/x", "/nas.invalid/x", false),
        ("//?/t/x", "//?/UNC/histq.invalid/x", false),
        ("https://nas.invalid/t/x", "//nas.invalid/t/sub", false),
        // A path that names no server is no more than the one to which they go.
        (r"D:\t\x", r"D:\t\sub", true),
        ("D:/t/x", "file:///D:/t/sub", false),
        ("//nas.invalid/t/x", "e:/sub", true),
        ("../x", "../sub", false),
        ("../x", "D:/t/sub", true),
        ("/t/x", "D:/t/sub", true),
        ("https://a.invalid/x", r"D:\t\sub", false),
        (".", r"D:\t\sub", false),
        ("https://a.invalid/../x", r"D:\t\sub", false),
        ("codecommit://x", r"D:\t\sub", false),
        (r"D:\t\x", "//histq.invalid/x", false),
        (r"D:\t\x", r"\\histq.invalid\x", false),
        (r"D:\t\x", r"/\histq.invalid\x", false),
        (r"D:\t\x", r"\/histq.invalid\x", false),
        (r"D:\t\x", r"\??\UNC\histq.invalid\x", false),
        (r"D:\t\x", "file://histq.invalid/x", false),
        (r"D:\t\x", "file:////histq.invalid/x", false),
        (r"D:\t\x", "file:///%2Fhistq.invalid/x", false),
        (r"D:\t\x", "file:///%5C%5Chistq.invalid/x", false),
        (r"D:\t\x", "file:///D:/%2e%2e/x", false),
        (r"D:\t\x", r"file:///\histq.invalid\x", false),
        (r"D:\t\x", r"a::\\histq.invalid\x", false),
        (r"D:\t\x", r"ab:\\histq.invalid\x", false),
    ] {
        folder.write(git, &format!("{old_git}{}{branch}", far(own)));
        for promisor in ["", "promisor\n"] {
            let nested_url = format!("url = {}\n", quoted(nested));
            let text = format!("{old_sub}[remote \"origin\"]\n{nested_url}{promisor}");
            folder.write(sub, &text);
            let push = "push --recurse-submodules=on-demand";
            let push_far = format!("{push} --end-of-options far");
            for args in ["fetch --end-of-options far", "pull", &push_far] {
                let may = folder.may_run(&guard, args, &[]);
                assert_eq!(may, is_near, "{args}: {own} {nested}");
            }
            // Only when they go there.
            for (args, more) in [
                ("fetch --end-of-options origin", &[][..]),
                ("fetch --all", &[]),
                (push, &[]),
                ("submodule update", &[]),
                ("fetch --end-of-options far", &NETWORK),
                ("fetch", &NOT_OF_USER),
            ] {
                assert!(!folder.may_run(&guard, args, more), "{args}: {nested}");
            }
        }
    }

    // Not where only another branch goes, and not when one of its URLs leads to the network.
    folder.write(
        sub,
        &format!("{old_sub}[remote \"origin\"]\nurl = D:/stub\n"),
    );
    for text in [
        "[branch \"zz\"]\nremote = far\n",
        "[branch \"main\"]\nremote = far\n[remote \"far\"]\npushurl = https://a.invalid/x\n",
    ] {
        folder.write(git, &format!("{old_git}{}{text}", far("D:/x")));
        for args in ["fetch", "pull", "fetch --all"] {
            assert!(!folder.may_run(&guard, args, &[]), "{args}: {text}");
        }
    }
    folder.write(git, &format!("{old_git}{}{branch}", far("D:/x")));
    assert!(folder.may_run(&guard, "pull", &[]));
    // Not when it is not clear which branch it is.
    let main = read("repo/.git/refs/heads/main");
    folder.write("repo/.git/refs/heads/main", "ref: refs/heads/x\n");
    assert!(!folder.may_run(&guard, "pull", &[]));
    folder.write("repo/.git/refs/heads/main", &main);
    // The default remote without one of the branch.
    let bare = old_git.replace("https://a.invalid/x", "D:/x");
    folder.write(git, &bare);
    assert!(folder.may_run(&guard, "pull", &[]) && folder.may_run(&guard, "fetch", &[]));
    folder.write(git, &bare.replace("[remote \"origin\"]", "[other]"));
    assert!(!folder.may_run(&guard, "pull", &[]));

    // Not for another promisor of the repository itself.
    let own = format!("{old_git}{}{branch}", far("//nas.invalid/x"));
    folder.write(sub, &format!("{old_sub}{}", far("//nas.invalid/sub")));
    let promisor = "[remote \"b\"]\nurl = //nas.invalid/x\npromisor\n";
    folder.write(git, &format!("{own}{promisor}"));
    assert!(!folder.may_run(&guard, "fetch --end-of-options far", &[]));

    // A `pull` ends in a `submodule update` when the config wants it, also in those of a submodule.
    let evil = "[submodule \"far\"]\nurl = //histq.invalid/x\n";
    folder.write("repo/sub/.gitmodules", evil);
    folder.write(git, &own);
    assert!(folder.may_run(&guard, "pull", &[]));
    folder.write(git, &format!("{own}[submodule]\nrecurse\n"));
    let off = [
        ("GIT_CONFIG_COUNT", "1"),
        ("GIT_CONFIG_KEY_0", "submodule.recurse"),
        ("GIT_CONFIG_VALUE_0", "false"),
    ];
    assert!(!folder.may_run(&guard, "pull", &[]) && folder.may_run(&guard, "pull", &off));
    assert!(folder.may_run(&guard, "pull --no-recurse-submodules", &[]));
    folder.write(git, &old_git);
    folder.write(sub, &old_sub);
    assert!(folder.may_run(&guard, "submodule update", &[]));
    assert!(!folder.may_run(&guard, "submodule update --init --recursive", &[]));
}

/// Of what the user goes to, only a path of their own on a drive also counts for a nested remote. What is in the opened
/// repository can be a link to a server, or a repository that names one.
#[test]
fn a_nested_remote_may_only_be_a_path_of_the_user() {
    // The volume of the build folder can have no short names. Without the one that the temporary folder of Windows can
    // have itself: a URL with a `~` is refused.
    let temporary = fs::canonicalize(env::temp_dir()).unwrap();
    let temporary = temporary.to_str().unwrap().trim_start_matches(r"\\?\");
    let name = format!("histq-guard-own-paths-{}", std::process::id());
    let folder = add_submodule(Fixture::at_path(&Path::new(temporary).join(name)));
    let guard = Guard::new(PathRules::Windows, NEW);
    let (git, sub) = ("repo/.git/config", "repo/.git/modules/sub/config");
    let read = |file: &str| fs::read_to_string(folder.at(file)).unwrap();
    let (old_git, old_sub) = (read(git), read(sub));
    let origin = |url: &str| format!("[remote \"origin\"]\nurl = {}\n", quoted(url));
    let with = |old: &str, url: &str| old.replace("[remote \"origin\"]", "[other]") + &origin(url);
    // On a drive also elsewhere.
    let on_drive = |name: &str| {
        let start = if cfg!(unix) { "C:" } else { "" };
        format!("{start}{}", folder.at(name))
    };
    fs::create_dir_all(folder.at("team/sub")).unwrap();
    folder.write("team/file", "x");
    folder.git("repo", &["init", "-q", "evil"]);
    fs::remove_dir_all(folder.at("repo/evil/.git")).unwrap();
    fs::create_dir_all(folder.at("deep")).unwrap();
    link_folder(&folder.at("team/sub"), &folder.at("team/link"));
    link_folder(&folder.at("team/no"), &folder.at("team/lost"));
    link_folder(&folder.at("."), &folder.at("home/all"));

    let mut wrong = Vec::new();
    let mut check = |opened: &str, own: &str, nested: &str, is_fine: bool| {
        folder.write(git, &with(&old_git, own));
        folder.write(sub, &with(&old_sub, nested));
        for args in ["fetch --end-of-options origin", "pull"] {
            if folder.may_run_in(&folder.at(opened), &guard, args, &[]) != is_fine {
                wrong.push(format!("{args} in {opened}: {own} {nested}"));
            }
        }
    };
    for name in ["team/sub", "team/none", "repo-2/sub"] {
        check("repo", "D:/t/x", &on_drive(name), true);
        check("repo", &on_drive("team/x"), &on_drive(name), true);
        check("repo", "//nas.invalid/t/x", &on_drive(name), true);
    }
    for name in [
        "repo",
        "repo/evil",
        "repo/evil/none",
        "repo/.git",
        "repo/.git/evil",
        // What the commits of the repository bring is there too.
        "linked",
        "linked/evil",
        // No plain folder.
        "team/file",
        "team/link",
        "team/link/x",
        "team/lost",
        "team/../team/sub",
        "team/SUB~1",
        "team/sub:x",
        "team/sub.",
    ] {
        check("repo", "D:/t/x", &on_drive(name), false);
    }
    for nested in ["../lnk", "./x", "x", "D:x", "file:///D:/t/sub"] {
        check("repo", "./up", nested, false);
        check("repo", "D:/t/x", nested, false);
    }
    // Opened by another name of its folder.
    check("home/all/repo", "D:/t/x", &on_drive("repo/evil"), false);
    check("home/all/repo", "D:/t/x", &on_drive("team/sub"), true);
    if Path::new(&folder.at("REPO")).exists() {
        check("REPO", "D:/t/x", &on_drive("repo/evil"), false);
        check("REPO", "D:/t/x", &on_drive("team/sub"), true);
    } else {
        eprintln!("SKIPPED: the disk of {:?} tells case apart", folder.folder);
    }
    #[cfg(windows)]
    {
        let short = repository::short_path(&folder.folder);
        let short = short.expect("a temporary folder on a volume with short names");
        let opened = short.join("repo");
        let opened = opened.to_str().unwrap();
        for name in ["repo/evil", "repo/.git/evil", "linked/evil"] {
            check(opened, "D:/t/x", &on_drive(name), false);
        }
        check(opened, "D:/t/x", &on_drive("team/sub"), true);
    }
    // The worktree of another submodule, which only its config names.
    check("repo", "D:/t/x", &on_drive("deep/x"), true);
    folder.git("repo", &["init", "-q", "other"]);
    folder.git("repo/other", &["config", "core.worktree", "../../../deep"]);
    check("repo", "D:/t/x", &on_drive("deep/x"), false);
    check("repo", "D:/t/x", &on_drive("team/sub"), true);
    fs::remove_dir_all(folder.at("repo/other")).unwrap();

    // Opened in the linked worktree, in the submodule alone, or with its git folder elsewhere.
    let apart = folder.at("home/apart.git");
    folder.git(".", &["init", "-q", "--separate-git-dir", &apart, "apart"]);
    folder.git("apart", &["init", "-q", "in"]);
    folder.write("home/apart.git/config", &origin("D:/t/x"));
    folder.git("linked", &["init", "-q", "in"]);
    folder.git("repo/sub", &["init", "-q", "in"]);
    folder.write(git, &with(&old_git, "D:/t/x"));
    folder.write(sub, &with(&old_sub, "D:/t/x"));
    for (opened, name, is_fine) in [
        ("linked", "team/sub", true),
        ("linked", "repo/evil", false),
        ("linked", "repo/.git/evil", false),
        ("repo/sub", "team/sub", true),
        ("repo/sub", "repo/evil", false),
        ("repo/sub", "repo/.git/evil", false),
        ("apart", "team/sub", true),
        ("apart", "apart/evil", false),
        // Git also tries it with a `.git`.
        ("apart", "home/apart", false),
        ("apart", "home/apar", true),
    ] {
        let config = format!("{opened}/in/.git/config");
        folder.write(&config, &origin(&on_drive(name)));
        let args = "fetch --recurse-submodules --end-of-options origin";
        let push = "push --recurse-submodules=on-demand --end-of-options origin";
        // A fetch asks none that is no submodule.
        assert!(folder.may_run_in(&folder.at(opened), &guard, args, &[]) || opened == "linked");
        if folder.may_run_in(&folder.at(opened), &guard, push, &[]) != is_fine {
            wrong.push(format!("push in {opened}: {name}"));
        }
    }
    assert_eq!(wrong, Vec::<String>::new());

    // Of more than one the error always names the same.
    fs::remove_dir_all(folder.at("repo/sub/in")).unwrap();
    folder.write(git, &with(&old_git, "D:/t/x"));
    let (one, other) = (on_drive("repo/b"), on_drive("repo/a"));
    let urls = with(&old_sub, &one) + &format!("url = {}\n", quoted(&other));
    folder.write(sub, &urls);
    let args = ["fetch", "--end-of-options", "origin"].map(Into::into);
    let opened = folder.at("repo");
    let result = guard.check(Path::new(&opened), &args, &folder.env, &CancelToken::new());
    let Err(GitError::RefusedPlace { place, .. }) = result else {
        panic!("{result:?}");
    };
    assert_eq!(place, Some(other));
    let _ = fs::remove_dir_all(&folder.folder);
}

/// Git takes the name of a group for that, also when a remote has it too.
#[test]
fn a_group_with_the_name_of_a_remote_is_no_path_of_the_user() {
    let folder = with_submodule("histq-guard-group");
    let guard = Guard::new(PathRules::Windows, NEW);
    let (git, sub) = ("repo/.git/config", "repo/.git/modules/sub/config");
    let read = |file: &str| fs::read_to_string(folder.at(file)).unwrap();
    let (old_git, old_sub) = (read(git), read(sub));
    let fetch = "fetch --end-of-options far";
    for (own, nested) in [
        ("D:/t/x", "D:/t/sub"),
        ("//nas.invalid/t/x", "//nas.invalid/t/sub"),
    ] {
        let far = format!("{old_git}[remote \"far\"]\nurl = {own}\n");
        folder.write(
            sub,
            &format!("{old_sub}[remote \"origin\"]\nurl = {nested}\n"),
        );
        for (group, is_fine) in [
            ("", true),
            ("[remotes]\nother = origin\n", true),
            ("[remotes]\nfar = origin\n", false),
            ("[remotes \"FAR\"]\nx = origin\n", true),
        ] {
            folder.write(git, &format!("{far}{group}"));
            assert_eq!(
                folder.may_run(&guard, fetch, &[]),
                is_fine,
                "{own}: {group}"
            );
        }
    }
}

/// Git reads the files in which it once kept remotes in ways of its own, and wrote none for many years.
#[test]
fn an_old_file_of_a_remote_makes_none_known() {
    let folder = with_submodule("histq-guard-old-remotes");
    let guard = Guard::new(PathRules::Windows, NEW);
    let (git, sub) = ("repo/.git/config", "repo/.git/modules/sub/config");
    let read = |file: &str| fs::read_to_string(folder.at(file)).unwrap();
    let (old_git, old_sub) = (read(git), read(sub));
    let promisor = "[remote \"p\"]\npromisor = true\n[extensions]\npartialClone = p\n";
    let bare = old_sub.replace("[remote \"origin\"]", "[other]");
    let bare = bare.replace("remote = origin", "");
    let checkout = &["checkout --end-of-options old --"][..];
    let fetches = &["fetch --end-of-options origin", "pull"][..];
    let https = "https://a.invalid/x";
    let url = format!("[remote \"p\"]\nurl = {https}\n");
    let mut wrong = Vec::new();
    for (config, folder_of, text, commands) in [
        (git, "repo/.git", format!("{old_git}{promisor}"), checkout),
        (
            sub,
            "repo/.git/modules/sub",
            format!("{bare}[branch \"main\"]\nremote = p\n"),
            fetches,
        ),
    ] {
        for (file, content) in [
            ("branches/p", format!("\n{https}\n")),
            ("branches/p", format!("{https}\n")),
            ("branches/p", String::new()),
            ("remotes/p", format!("URL: {https}\n")),
        ] {
            folder.write(config, &text);
            let file = format!("{folder_of}/{file}");
            folder.write(&file, &content);
            for args in commands {
                if folder.may_run(&guard, args, &[]) {
                    wrong.push(format!("{file} {content:?}: {args}"));
                }
            }
            fs::remove_file(folder.at(&file)).unwrap();
        }
        // An empty folder is of a template.
        folder.write(config, &format!("{text}{url}"));
        for name in ["branches", "remotes"] {
            fs::create_dir_all(folder.at(folder_of).to_owned() + "/" + name).unwrap();
        }
        for args in commands {
            assert!(folder.may_run(&guard, args, &[]), "{folder_of}: {args}");
        }
        folder.write(git, &old_git);
        folder.write(sub, &old_sub);
    }
    // The base of a relative URL, for a command that asks no remote.
    let add = "submodule add -- ../y new";
    assert!(folder.may_run(&guard, add, &[]));
    folder.write("repo/.git/branches/p", &format!("{https}\n"));
    if folder.may_run(&guard, add, &[]) {
        wrong.push(add.into());
    }
    assert_eq!(wrong, Vec::<String>::new());
}

/// A fetch without a name goes to the default remote, and so does the one that git starts in a submodule.
#[test]
fn a_fetch_without_a_name_goes_only_to_the_default_remote() {
    let folder = with_submodule("histq-guard-default");
    let guard = Guard::new(PathRules::Windows, NEW);
    let sub_folder = folder.at("repo/sub");
    let sub = "repo/.git/modules/sub/config";
    let read = |file: &str| fs::read_to_string(folder.at(file)).unwrap();
    let old = read(sub);
    let bare = old.replace("[remote \"origin\"]", "[other]");
    let bare = bare.replace("remote = origin", "");
    let parents = [
        "fetch --end-of-options origin",
        "fetch --all",
        "fetch",
        "pull",
    ];
    // Whether the parent may fetch, and the submodule itself in the background.
    let results = || {
        let own = parents.map(|args| folder.may_run(&guard, args, &[]));
        assert!(own.iter().all(|may| *may == own[0]), "{own:?}");
        let unnamed = "fetch --no-recurse-submodules";
        let inner = folder.may_run_in(&sub_folder, &guard, unnamed, &NOT_OF_USER);
        (own[0], inner)
    };
    let mirror = "[remote \"far\"]\nurl = D:\\\\mirror\n";
    let https = "url = https://a.invalid/x\n";
    for (text, expected) in [
        (format!("{old}{mirror}"), (true, true)),
        (
            format!("{old}{mirror}[branch \"main\"]\nremote = origin\n"),
            (true, true),
        ),
        (
            format!("{old}{mirror}[branch \"main\"]\nremote = .\n"),
            (true, true),
        ),
        (
            format!("{old}{mirror}[branch \"main\"]\nremote = far\n"),
            (false, false),
        ),
        (
            format!("{old}[branch \"main\"]\nremote = \\\\\\\\histq.invalid\\\\x\n"),
            (false, false),
        ),
        (
            format!("{old}[branch \"main\"]\nremote = gone\n"),
            (false, false),
        ),
        // Another branch.
        (
            format!("{old}{mirror}[branch \"x\"]\nremote = far\n"),
            (true, true),
        ),
        (
            format!("{old}[branch \"x\"]\nremote = //histq.invalid/x\n"),
            (true, true),
        ),
        // The only one, or one of which git may think so.
        (format!("{bare}[remote \"up\"]\n{https}"), (true, true)),
        (format!("{bare}{mirror}"), (false, false)),
        (
            format!("{bare}[remote \"up\"]\n{https}{mirror}"),
            (false, false),
        ),
        (
            format!("{bare}[remote \"up\"]\n{https}{mirror}[branch \"main\"]\nremote = up\n"),
            (true, true),
        ),
        // Git finds it by the second URL, and goes to the first.
        (format!("{old}{mirror}{https}"), (false, false)),
        // Then it goes to all.
        (
            format!("{old}{mirror}[fetch]\nall = true\n"),
            (false, false),
        ),
        (format!("{old}{mirror}[fetch]\nall\n"), (false, false)),
        // In a submodule without an `origin` a path of that name counts, and what replaces it.
        (
            format!("{bare}[remote \"up\"]\n{https}[url \"//histq.invalid/\"]\ninsteadOf = or\n"),
            (false, false),
        ),
    ] {
        folder.write(sub, &text);
        assert_eq!(results(), expected, "{text}");
    }
    folder.write(sub, &format!("{bare}[remote \"up\"]\n{https}"));
    let modules = read("repo/.gitmodules");
    // Without the file each remote of a submodule counts.
    for has_file in [true, false] {
        for name in ["origin", "origin.git"] {
            let place = folder.at("repo/.git/modules/sub/") + name;
            assert_eq!(results(), (true, true), "{name}");
            fs::create_dir(&place).unwrap();
            assert_eq!(results(), (false, false), "{name}");
            fs::remove_dir(place).unwrap();
        }
        if has_file {
            fs::remove_file(folder.at("repo/.gitmodules")).unwrap();
        }
    }
    folder.write("repo/.gitmodules", &modules);
    // One that is known is no path.
    folder.write(sub, &old);
    fs::create_dir(folder.at("repo/.git/modules/sub/origin")).unwrap();
    assert_eq!(results(), (true, true));
    for (file, text) in [
        ("repo/.git/modules/sub/remotes/far", "URL: D:/x\n"),
        ("repo/.git/modules/sub/branches/far", "D:/x\n"),
    ] {
        folder.write(file, text);
        // It makes no other name known for certain.
        assert_eq!(results(), (false, false), "{file}");
        folder.write(sub, &format!("{old}[branch \"main\"]\nremote = far\n"));
        assert_eq!(results(), (false, false), "{file}");
        folder.write(sub, &old);
        fs::remove_file(folder.at(file)).unwrap();
    }

    // Which branch it is, or that it could be any.
    folder.write(sub, &format!("{old}{mirror}[branch \"x\"]\nremote = far\n"));
    let (head, main) = (
        "repo/.git/modules/sub/HEAD",
        "repo/.git/modules/sub/refs/heads/main",
    );
    let (old_head, old_main) = (read(head), read(main));
    let hash = "1".repeat(40);
    for (head_text, main_text, is_fine) in [
        ("ref: refs/heads/main", &*old_main, true),
        (&*hash, &old_main, true),
        ("ref: refs/heads/a/new", &old_main, true),
        ("ref: refs/heads/x", &old_main, false),
        ("ref: refs/heads/main", "ref: refs/heads/x\n", false),
        ("ref: refs/heads/main", "x\n", false),
        ("ref: refs/heads/a.lock", &old_main, false),
        ("ref: refs/heads/a..b", &old_main, false),
        ("ref: refs/heads/a@{b", &old_main, false),
        ("ref: refs/heads/.invalid", &old_main, false),
        ("ref: refs/heads/a.", &old_main, false),
        ("ref: refs/heads/a//b", &old_main, false),
        ("ref: refs/heads/a b", &old_main, false),
        ("ref:  refs/heads/main", &old_main, false),
        ("ref: refs/heads", &old_main, false),
        ("ref: refs/tags/x", &old_main, false),
    ] {
        folder.write(head, &format!("{head_text}\n"));
        folder.write(main, main_text);
        assert_eq!(results().1, is_fine, "{head_text}: {main_text}");
    }
    folder.write(head, &old_head);
    folder.write(main, &old_main);
    let format = "[extensions]\nrefStorage = files\n";
    let text = format!("{old}{mirror}{format}[branch \"x\"]\nremote = far\n");
    folder.write(sub, &text);
    assert!(!results().1);

    // For a missing commit git looks for a remote with the URL that `.gitmodules` names.
    folder.write(sub, &format!("{old}{mirror}"));
    for (url, is_fine) in [
        (r"D:\mirror", false),
        ("//histq.invalid/x", false),
        ("../x", true),
        ("https://b.invalid/x", true),
    ] {
        let module = format!("[submodule \"b\"]\nurl = {}\n", quoted(url));
        folder.write("repo/.gitmodules", &format!("{modules}{module}"));
        assert_eq!(results(), (is_fine, true), "{url}");
    }
    fs::remove_file(folder.at("repo/.gitmodules")).unwrap();
    assert_eq!(results(), (false, true));
    folder.write("repo/.gitmodules", &modules);
    assert_eq!(results(), (true, true));
    // An update hands down the name of another remote.
    let git = read("repo/.git/config");
    folder.write("repo/.git/config", &format!("{git}[submodule]\nrecurse\n"));
    assert!(!folder.may_run(&guard, "pull", &[]) && folder.may_run(&guard, "fetch", &[]));
    folder.write("repo/.git/config", &git);
    assert!(!folder.may_run(&guard, "submodule update", &[]));
    let push = "push --recurse-submodules=on-demand --end-of-options origin";
    assert!(!folder.may_run(&guard, push, &[]));

    // What `.gitmodules` of a submodule names is not known, so none may have another one.
    let modules_of_sub = folder.at("repo/.git/modules/sub/modules");
    fs::create_dir(&modules_of_sub).unwrap();
    assert_eq!(results(), (false, true));
    fs::remove_dir(modules_of_sub).unwrap();
    folder.git("repo", &["init", "-q", "sub/deep"]);
    assert_eq!(results(), (false, true));
    fs::remove_dir_all(folder.at("repo/sub/deep")).unwrap();
    assert_eq!(results(), (true, true));
    // Also in a worktree that only a config names.
    folder.git("repo", &["init", "-q", "other/deep"]);
    assert_eq!(results(), (true, true));
    let work_tree = "[core]\nworktree = ../../../other\n";
    folder.write(sub, &format!("{old}{mirror}{work_tree}"));
    assert!(!results().0);
    // A folder that changed in a submodule is none in it.
    folder.write(sub, &format!("{old}{mirror}"));
    folder.write("repo/sub/a/b/x", "x");
    guard.watch(Some(&folder.at("repo")));
    assert_eq!(results(), (true, true));
    guard.changed(Some(&["sub/a/b/x"]));
    assert_eq!(results(), (true, true));
}

/// Git finds the repositories of others in a worktree only as submodules.
#[test]
fn without_a_submodule_only_the_promisors_of_nested_ones_count() {
    let folder = Fixture::new("histq-guard-plain-nested");
    let guard = Guard::new(PathRules::Windows, NEW);
    let read = |file: &str| fs::read_to_string(folder.at(file)).unwrap();
    folder.git("repo", &["remote", "add", "origin", "https://a.invalid/x"]);
    // A second remote that the inner worktree has too, and a clone of something on a drive.
    folder.git("repo", &["worktree", "add", "-q", "inner"]);
    folder.git("repo", &["init", "-q", "vendor/clone"]);
    let git = "repo/.git/config";
    let backup = "[remote \"backup\"]\nurl = D:\\\\backup\n";
    let config = format!("{}{backup}", read(git));
    folder.write(git, &config);
    let clone = "repo/vendor/clone/.git/config";
    let origin = "[remote \"origin\"]\nurl = //histq.invalid/x\n";
    let old_clone = read(clone);
    folder.write(clone, &format!("{old_clone}{origin}"));
    let commands = [
        "fetch --end-of-options origin",
        "fetch",
        "pull",
        "pull --recurse-submodules",
    ];
    // It takes them from the commits that it sends.
    let push = "push --recurse-submodules=on-demand --end-of-options origin";
    assert!(!folder.may_run(&guard, push, &[]));
    let results = || {
        let results = commands.map(|args| folder.may_run(&guard, args, &[]));
        assert!(results.iter().all(|may| *may == results[0]), "{results:?}");
        results[0]
    };
    assert!(results() && results());
    // With any sign of a submodule git may go into them.
    for text in [
        "[submodule \"x\"]\nactive\n",
        "[submodule \"x\"]\nactive = true\n",
        "[submodule]\nactive = .\n",
        "[submodule \"x\"]\nurl = https://a.invalid/x\n",
    ] {
        folder.write(git, &format!("{config}{text}"));
        assert!(!results(), "{text}");
    }
    folder.write(git, &config);
    let modules = folder.at("repo/.git/modules");
    fs::create_dir(&modules).unwrap();
    assert!(results());
    fs::create_dir(modules.clone() + "/x").unwrap();
    assert!(!results());
    fs::remove_dir_all(modules).unwrap();
    folder.write("repo/.gitmodules", "");
    assert!(!results());
    fs::remove_file(folder.at("repo/.gitmodules")).unwrap();
    assert!(results());
    folder.commit("repo/vendor/clone");
    folder.git("repo", &["add", "vendor/clone"]);
    // The index is not read again for a `status`.
    std::thread::sleep(Duration::from_secs(3));
    assert!(folder.may_run(&guard, "status", &[]) && !results());
    folder.git("repo", &["rm", "-qf", "--cached", "vendor/clone"]);
    // The promisors still count.
    folder.write(clone, &format!("{old_clone}{origin}promisor\n"));
    assert!(!results());
}

/// Git compares only a part of the mode of a submodule, but the whole one of a sparse folder.
#[test]
fn an_entry_is_a_submodule_when_git_takes_it_for_one() {
    let folder = Fixture::new("histq-guard-modes");
    let guard = Guard::new(PathRules::Windows, NEW);
    folder.git("repo", &["remote", "add", "origin", "https://a.invalid/x"]);
    folder.git("repo", &["init", "-q", "clone"]);
    let far = "[remote \"origin\"]\nurl = //histq.invalid/x\n";
    folder.write("repo/clone/.git/config", far);
    for (mode, is_module) in [
        (SUBMODULE, true),
        (0o160_644, true),
        (0o160_755, true),
        (0o360_000, true),
        (FOLDER, true),
        (0o040_755, false),
        (FILE, false),
        (0o120_000, false),
    ] {
        let mut index = Index::new(2);
        index.add(b"clone", mode);
        fs::write(folder.at("repo/.git/index"), index.with(&[])).unwrap();
        // Only with a submodule does it go to the remote of a nested repository.
        assert_eq!(!folder.may_run(&guard, "fetch", &[]), is_module, "{mode:o}");
    }
}

/// By itself a `push` stays in its repository.
#[test]
fn a_push_goes_into_submodules_only_when_it_is_told_to() {
    let folder = with_submodule("histq-guard-push");
    let guard = Guard::new(PathRules::Windows, NEW);
    let sub = "repo/.git/modules/sub/config";
    let read = |file: &str| fs::read_to_string(folder.at(file)).unwrap();
    let far = "[remote \"far\"]\nurl = D:/x\n";
    folder.write(sub, &format!("{}{far}", read(sub)));
    let config = read("repo/.git/config");
    let env = |key, value| {
        [
            ("GIT_CONFIG_COUNT", "1"),
            ("GIT_CONFIG_KEY_0", key),
            ("GIT_CONFIG_VALUE_0", value),
        ]
    };
    let (push, own) = ("push.recurseSubmodules", "submodule.recurse");
    for (args, more, expected) in [
        // Without a key in the repository's config, and with each of the two.
        ("", &[][..], "ynn"),
        ("", &env(push, "no"), "yyy"),
        ("", &env(own, "false"), "yyy"),
        ("", &env(push, "on-demand"), "nnn"),
        ("", &env(own, "true"), "nnn"),
        ("--no-recurse-submodules ", &env(own, "true"), "yyy"),
        ("--recurse-submodules=no ", &[], "yyy"),
        ("--recurse-submodules=on-demand ", &env(push, "no"), "nnn"),
        ("--recurse-submodules=only ", &[], "nnn"),
        (
            "--no-recurse-submodules --recurse-submodules=check ",
            &[],
            "nnn",
        ),
    ] {
        let keys = [
            "",
            "[push]\nrecurseSubmodules = on-demand\n",
            "[submodule]\nrecurse\n",
        ];
        let found = keys.map(|key| {
            folder.write("repo/.git/config", &format!("{config}{key}"));
            let args = format!("push {args}--end-of-options origin");
            let may = folder.may_run(&guard, &args, more);
            if may { 'y' } else { 'n' }
        });
        assert_eq!(String::from_iter(found), expected, "{args} {more:?}");
    }
    folder.write("repo/.git/config", &config);
    let args = "-c push.recurseSubmodules=yes push --end-of-options origin";
    assert!(!folder.may_run(&guard, args, &[]));
}

/// Git reads a `config.worktree` only when the config beside it says so, and an `includeIf` only sometimes. What stands
/// there may forbid something, but never allow it.
#[test]
fn config_that_git_may_not_read_allows_nothing() {
    let folder = with_submodule("histq-guard-unread");
    let guard = Guard::new(PathRules::Windows, NEW);
    let (git, sub) = ("repo/.git/config", "repo/.git/modules/sub/config");
    let read = |file: &str| fs::read_to_string(folder.at(file)).unwrap();
    let (old_git, old_sub) = (read(git), read(sub));
    let bare = old_sub.replace("[remote \"origin\"]", "[other]");
    let bare = bare.replace("remote = origin", "");
    let url = |name: &str, url: &str| format!("[remote \"{name}\"]\nurl = {url}\n");
    let (evil, https) = ("//histq.invalid/x", "https://a.invalid/x");
    let far = url("far", evil);
    let (origin, up) = (url("origin", https), url("up", https));
    let branch = |remote: &str| format!("[branch \"main\"]\nremote = {remote}\n");
    let on = "[extensions]\nworktreeConfig = true\n";
    let maybe = "[includeIf \"gitdir:/nowhere/\"]\npath = more\n";
    let no_version = bare.replace("repositoryformatversion = 0", "");
    assert_ne!(no_version, bare);
    let fetches = ["fetch --end-of-options origin", "pull"];
    let in_sub = |config: String, other: (&str, String)| {
        let other = (format!("repo/.git/modules/sub/{}", other.0), other.1);
        vec![(sub.to_owned(), config), other]
    };
    let mut wrong = Vec::new();
    for (name, files, commands) in [
        (
            "a promisor",
            vec![
                (
                    git.into(),
                    format!(
                        "{old_git}[remote \"p\"]\npromisor = true\n[extensions]\npartialClone = p\n"
                    ),
                ),
                ("repo/.git/config.worktree".into(), url("p", https)),
            ],
            &["checkout --end-of-options old --"][..],
        ),
        (
            "config.worktree",
            in_sub(format!("{bare}{far}"), ("config.worktree", origin.clone())),
            &fetches,
        ),
        (
            "includeIf",
            in_sub(format!("{bare}{far}{maybe}"), ("more", origin.clone())),
            &fetches,
        ),
        (
            "a branch in config.worktree",
            in_sub(
                format!("{bare}{far}{up}"),
                ("config.worktree", branch("up")),
            ),
            &fetches,
        ),
        (
            "a branch in an includeIf",
            in_sub(format!("{bare}{far}{maybe}"), ("more", branch(https))),
            &fetches,
        ),
        (
            "the remote of the parent",
            vec![
                (git.into(), format!("{old_git}{maybe}")),
                (
                    "repo/.git/more".into(),
                    format!("{}{}", branch("loc"), url("loc", evil)),
                ),
                (
                    sub.into(),
                    format!("{bare}{}", url("origin", "//histq.invalid/y")),
                ),
            ],
            &["pull"],
        ),
        // Only `include.path` is one, and git knows no `:(optional)` there.
        (
            "an include with a name",
            in_sub(
                format!("{bare}{far}[include \"x\"]\npath = more\n"),
                ("more", origin.clone()),
            ),
            &fetches,
        ),
        (
            "an include with an empty name",
            in_sub(
                format!("{bare}{far}[include \"\"]\npath = more\n"),
                ("more", origin.clone()),
            ),
            &fetches,
        ),
        (
            "an optional include",
            in_sub(
                format!("{bare}{far}[include]\npath = :(optional)more\n"),
                ("more", origin.clone()),
            ),
            &fetches,
        ),
        // Without a remote of the branch git before 2.42 reads this one in another repository.
        (
            "config.worktree of a submodule",
            in_sub(
                format!("{bare}{far}{on}"),
                ("config.worktree", origin.clone()),
            ),
            &fetches,
        ),
        (
            "an includeIf without a condition",
            in_sub(
                format!("{bare}{far}[includeIf]\npath = more\n"),
                ("more", origin.clone()),
            ),
            &fetches,
        ),
        // Which folder these start from is not certain.
        (
            "an include at home",
            vec![
                (sub.into(), format!("{bare}{far}[include]\npath = ~/more\n")),
                ("home/more".into(), origin.clone()),
            ],
            &fetches,
        ),
        // Git only fills in `%(prefix)/`, which is refused anyway. Any other such name counts as not certain too.
        (
            "an include with a percent sign",
            in_sub(
                format!("{bare}{far}[include]\npath = %x/more\n"),
                ("%x/more", origin.clone()),
            ),
            &fetches,
        ),
        (
            "a plain include in an includeIf",
            vec![
                (sub.into(), format!("{bare}{far}{maybe}")),
                (
                    "repo/.git/modules/sub/more".into(),
                    "[include]\npath = third\n".into(),
                ),
                ("repo/.git/modules/sub/third".into(), origin.clone()),
            ],
            &fetches,
        ),
        // With any of these sections no name is known.
        (
            "a submodule in an includeIf",
            in_sub(
                format!("{old_sub}{maybe}"),
                ("more", format!("[submodule \"x\"]\nurl = {https}\n")),
            ),
            &fetches,
        ),
        (
            "an insteadOf in an includeIf",
            in_sub(
                format!("{old_sub}{maybe}"),
                (
                    "more",
                    "[url \"https://b.invalid/\"]\ninsteadOf = https://c.invalid/\n".into(),
                ),
            ),
            &fetches,
        ),
        (
            "a group in an includeIf",
            in_sub(
                format!("{old_sub}{maybe}"),
                ("more", "[remotes]\nall = origin\n".into()),
            ),
            &fetches,
        ),
        (
            "the name for a push",
            in_sub(
                format!("{bare}{up}[remote]\npushDefault = up\n{maybe}"),
                ("more", format!("[submodule \"x\"]\nurl = {https}\n")),
            ),
            &fetches,
        ),
        (
            "an old file of a remote with an includeIf",
            vec![
                (
                    git.into(),
                    format!("{old_git}[remote \"p\"]\npromisor = true\n{maybe}"),
                ),
                ("repo/.git/remotes/p".into(), format!("URL: {https}\n")),
                ("repo/.git/more".into(), url("two", https)),
            ],
            &["status"],
        ),
        // The base of a relative URL.
        (
            "the parent of a submodule",
            vec![
                (
                    git.into(),
                    old_git.replace("[remote \"origin\"]", "[other]") + maybe,
                ),
                ("repo/.git/more".into(), origin.clone()),
                (
                    "repo/.gitmodules".into(),
                    "[submodule \"b\"]\nurl = ../y\n".into(),
                ),
            ],
            &["submodule update", "submodule add -- ../y new"],
        ),
        // Where the user goes: by a path, and by one that the config takes for a name.
        (
            "a path of the user",
            vec![
                (git.into(), format!("{old_git}{maybe}")),
                ("repo/.git/more".into(), url("two", https)),
                (sub.into(), format!("{bare}{}", url("origin", "D:/y"))),
            ],
            &["fetch --end-of-options D:/x"],
        ),
        (
            "a name that is a path",
            vec![
                (
                    git.into(),
                    format!("{old_git}{}", url("//nas.invalid/x", evil)),
                ),
                (
                    sub.into(),
                    format!("{bare}{}", url("origin", "//histq.invalid/y")),
                ),
            ],
            &["fetch --end-of-options //nas.invalid/x"],
        ),
        // Git takes no name that starts with a slash, so it is a path.
        (
            "a remote with a slash",
            vec![(
                sub.into(),
                format!("{bare}{}{}", url(evil, https), branch(evil)),
            )],
            &fetches,
        ),
        // Nor an empty one.
        (
            "a remote without a name",
            vec![(
                sub.into(),
                format!("{bare}{}{}", url("", https), branch("")),
            )],
            &fetches,
        ),
        // Git counts the remotes of its config, and this is none of them.
        (
            "an old file of a remote",
            in_sub(
                format!("{bare}{far}"),
                ("remotes/origin", format!("URL: {https}\n")),
            ),
            &fetches,
        ),
        // There git starts, because its own folder lies below. With two remotes it is `origin` by name.
        (
            "origin as a path in the worktree",
            in_sub(
                format!("{bare}{up}{}", url("two", https)),
                ("../../../sub/origin", "gitdir: //histq.invalid/x\n".into()),
            ),
            &fetches,
        ),
    ] {
        let old: Vec<_> = files
            .iter()
            .map(|(file, _)| (file, fs::read(folder.at(file)).ok()))
            .collect();
        for (file, text) in &files {
            folder.write(file, text);
        }
        for args in commands {
            if folder.may_run(&guard, args, &[]) {
                wrong.push(format!("{name}: {args}"));
            }
        }
        for (file, content) in old {
            match content {
                Some(content) => fs::write(folder.at(file), content).unwrap(),
                None => fs::remove_file(folder.at(file)).unwrap(),
            }
        }
        for args in fetches {
            assert!(folder.may_run(&guard, args, &[]), "after {name}");
        }
    }

    // Two names that are no text and only look the same: the branch has a path.
    let bytes = [
        bare.as_bytes(),
        b"[remote \"a\xFF\"]\nurl = https://a.invalid/x\n[branch \"main\"]\nremote = a\xFE\n",
    ];
    fs::write(folder.at(sub), bytes.concat()).unwrap();
    for args in fetches {
        if folder.may_run(&guard, args, &[]) {
            wrong.push(format!("no text: {args}"));
        }
    }
    folder.write(sub, &old_sub);

    // In the opened repository, for a fetch that nobody asked for.
    let own = old_git.replace("[remote \"origin\"]", "[other]") + &far;
    let version = "repositoryformatversion = 0";
    assert!(own.contains(version));
    let include = "[include]\npath = more\n";
    folder.write("repo/.git/config.worktree", &origin);
    for (name, config, more, is_fine) in [
        ("config.worktree", format!("{own}{on}"), "", true),
        (
            "off",
            format!("{own}{}", on.replace("true", "false")),
            "",
            false,
        ),
        (
            "odd",
            format!("{own}{}", on.replace("true", "2x")),
            "",
            false,
        ),
        (
            "twice",
            format!("{own}{on}worktreeConfig = false\n"),
            "",
            false,
        ),
        (
            "named",
            format!("{own}{}", on.replace("s]", "s \"x\"]")),
            "",
            false,
        ),
        ("included", format!("{own}{include}"), on, false),
        (
            "no version",
            format!("{}{on}", own.replace(version, "")),
            "",
            false,
        ),
        (
            "new version",
            format!(
                "{}{on}",
                own.replace(version, "repositoryformatversion = 2")
            ),
            "",
            false,
        ),
        ("a plain include", format!("{own}{include}"), &*origin, true),
    ] {
        folder.write("repo/.git/more", more);
        folder.write(git, &config);
        if name == "a plain include" {
            fs::remove_file(folder.at("repo/.git/config.worktree")).unwrap();
        }
        let may = folder.may_run(&guard, "fetch --no-recurse-submodules", &NOT_OF_USER);
        if is_fine {
            assert!(may, "{name}");
        } else if may {
            wrong.push(format!("the version: {name}"));
        }
    }
    // Other config there changes nothing.
    folder.write(git, &format!("{old_git}{maybe}"));
    folder.write("repo/.git/more", "[user]\nname = Ada\n[core]\nabbrev = 9\n");
    assert!(folder.may_run(&guard, "fetch --no-recurse-submodules", &NOT_OF_USER));
    assert_eq!(wrong, Vec::<String>::new());
}

/// What a `pull` with a `submodule update` at its end clones, stands in the commit that it brings.
#[test]
fn a_pull_clones_nothing_that_only_the_new_commit_names() {
    let folder = with_submodule("histq-guard-pulled");
    let guard = Guard::new(PathRules::Windows, NEW);
    let git = "repo/.git/config";
    let config = fs::read_to_string(folder.at(git)).unwrap();
    let recurse = "[submodule]\nrecurse = true\n";
    let mut wrong = Vec::new();
    for (text, is_fine) in [
        ("", true),
        ("[submodule]\nactive = .\n", false),
        ("[submodule \"x\"]\nactive = true\n", false),
        ("[submodule \"x\"]\nactive\n", false),
        (
            "[submodule \"x\"]\nactive = true\nurl = https://a.invalid/y\n",
            true,
        ),
        ("[submodule \"x\"]\nactive = true\nurl =\n", false),
        // This URL is of no submodule.
        (
            "[submodule]\nactive = .\nurl = https://a.invalid/y\n",
            false,
        ),
    ] {
        for (key, args) in [(recurse, "pull"), ("", "pull --recurse-submodules")] {
            folder.write(git, &format!("{config}{text}{key}"));
            let may = folder.may_run(&guard, args, &[]);
            if may && !is_fine {
                wrong.push(format!("{args}: {text}"));
            }
            assert!(may || !is_fine, "{args}: {text}");
        }
        folder.write(git, &format!("{config}{text}"));
        for args in ["pull", "fetch", "pull --no-recurse-submodules", "status"] {
            assert!(folder.may_run(&guard, args, &[]), "{args}: {text}");
        }
    }
    folder.write(git, &config);
    // Git may not read the URL.
    let maybe = "[includeIf \"gitdir:/nowhere/\"]\npath = more\n";
    let active = "[submodule \"x\"]\nactive = true\n";
    folder.write(git, &format!("{config}{active}{maybe}"));
    let url = "[submodule \"x\"]\nurl = https://a.invalid/y\n";
    folder.write("repo/.git/more", url);
    if folder.may_run(&guard, "pull --recurse-submodules", &[]) {
        wrong.push("a URL in an includeIf".into());
    }
    folder.write(git, &config);
    // A submodule gets another commit too, also without a fetch.
    let sub = "repo/.git/modules/sub/config";
    let old_sub = fs::read_to_string(folder.at(sub)).unwrap();
    let args = "submodule update --recursive --no-fetch";
    assert!(folder.may_run(&guard, args, &[]));
    folder.write(sub, &format!("{old_sub}{active}"));
    if folder.may_run(&guard, args, &[]) {
        wrong.push("a submodule of a submodule".into());
    }
    folder.write(sub, &old_sub);
    // Nor do the submodules of a submodule that the command moves to another commit, or those of a new clone.
    let url = "https://a.invalid/x new";
    for (args, is_fine) in [
        ("submodule update --init --recursive".into(), false),
        ("submodule update -i --recursive".into(), false),
        ("submodule update --require-init --recursive".into(), false),
        ("submodule update --recursive".into(), true),
        ("submodule update --init".into(), true),
        ("submodule sync --recursive".into(), true),
        (format!("clone --recurse-submodules -- {url}"), false),
        (format!("clone --recursive -- {url}"), false),
        (format!("--x y clone --recursive -- {url}"), false),
        (format!("clone -- {url}"), true),
    ] {
        let may = folder.may_run(&guard, &args, &[]);
        if may && !is_fine {
            wrong.push(args);
        } else {
            assert_eq!(may, is_fine, "{args}");
        }
    }
    // One of these may say so too.
    let old = fs::read_to_string(folder.at("repo/.gitmodules")).unwrap();
    let evil = "[submodule \"far\"]\nurl = //histq.invalid/x\n";
    folder.write("repo/.gitmodules", &format!("{old}{evil}"));
    let more = [("GIT_CONFIG_PARAMETERS", "'submodule.recurse=true'")];
    assert!(folder.may_run(&guard, "pull", &[]));
    if folder.may_run(&guard, "pull", &more) {
        wrong.push("the parameters".into());
    }
    assert_eq!(wrong, Vec::<String>::new());
}

/// It takes the submodules from the commits that it sends.
#[test]
fn a_push_that_recurses_judges_all_nested_remotes() {
    let folder = Fixture::new("histq-guard-pushed");
    let guard = Guard::new(PathRules::Windows, NEW);
    folder.git("repo", &["remote", "add", "origin", "https://a.invalid/x"]);
    folder.git("repo", &["init", "-q", "vendor"]);
    folder.commit("repo/vendor");
    folder.git("repo", &["add", "vendor"]);
    folder.commit("repo");
    folder.git("repo", &["rm", "-qf", "--cached", "vendor"]);
    folder.commit("repo");
    let evil = "//histq.invalid/x";
    folder.git("repo/vendor", &["remote", "add", "origin", evil]);
    let push = "push --end-of-options origin refs/heads/main:refs/heads/main";
    let may = |args: &str, more: &[(&str, &str)]| folder.may_run(&guard, args, more);
    let more = [(
        "GIT_CONFIG_PARAMETERS",
        "'push.recurseSubmodules=on-demand'",
    )];
    assert!(
        may(push, &[])
            && may(
                "push --no-recurse-submodules --end-of-options origin",
                &more
            )
    );
    let mut wrong = Vec::new();
    if may(push, &more) {
        wrong.push("the parameters");
    }
    folder.git("repo", &["config", "push.recurseSubmodules", "on-demand"]);
    if may(push, &[]) {
        wrong.push("the config");
    }
    // What is not clear counts as one.
    if may("-c submodule.active=. fetch --end-of-options origin", &[]) {
        wrong.push("an option in front");
    }
    assert!(may("fetch --end-of-options origin", &[]) && may("pull", &[]));
    assert_eq!(wrong, Vec::<&str>::new());
}

/// Where git finds no repository it goes on above.
#[test]
fn only_what_git_takes_for_a_head_ends_the_search() {
    let folder = Fixture::new("histq-guard-head");
    let config = fs::read_to_string(folder.at("repo/.git/config")).unwrap();
    for name in ["objects", "refs"] {
        fs::create_dir_all(folder.at("repo/src/deep/.git").to_owned() + "/" + name).unwrap();
    }
    let head = "repo/src/deep/.git/HEAD";
    let hooks = "[core]\nhooksPath = //histq.invalid/x\n";
    folder.write("repo/.git/config", &format!("{config}{hooks}"));
    let is_open = || folder.check(&folder.at("repo/src/deep")).is_ok();
    folder.write(head, "ref: refs/heads/main\n");
    assert_eq!(folder.check(&folder.at("repo/src/deep")), Ok(()));
    let mut wrong = Vec::new();
    folder.write(head, &format!("ref:{}refs/heads/main\n", " ".repeat(300)));
    if is_open() {
        wrong.push("spaces");
    }
    #[cfg(unix)]
    {
        folder.write("repo/src/deep/hash", &"1".repeat(40));
        fs::remove_file(folder.at(head)).unwrap();
        link_folder("../hash", &folder.at(head));
        if is_open() {
            wrong.push("a link");
        }
        // The repository above has nothing to do with it.
        folder.write("repo/.git/config", &config);
        if is_open() {
            wrong.push("a link by itself");
        }
        folder.write("repo/.git/config", &format!("{config}{hooks}"));
        fs::remove_file(folder.at(head)).unwrap();
        folder.write("repo/src/deep/.git/refs/heads/x", &"1".repeat(40));
        link_folder("refs/heads/x", &folder.at(head));
        if is_open() {
            wrong.push("a link to a branch");
        }
    }

    // It says how long a hash is only with the version that knows this key.
    let format = "[extensions]\nobjectFormat = sha256\n";
    let version = "repositoryformatversion = 0";
    let is_open = || folder.check(&folder.at("repo")).is_ok();
    fs::remove_file(folder.at("repo/.git/index")).unwrap_or_default();
    for (name, text, is_fine) in [
        (
            "right",
            config.replace(version, "repositoryformatversion = 1") + format,
            true,
        ),
        ("no version", config.replace(version, "") + format, false),
        ("version 0", config.clone() + format, false),
        (
            "a name",
            config.replace(version, "repositoryformatversion = 1")
                + "[extensions \"x\"]\nobjectFormat = sha256\n",
            false,
        ),
    ] {
        folder.write("repo/.git/config", &text);
        if is_fine {
            assert!(is_open(), "{name}");
        } else if is_open() {
            wrong.push(name);
        }
    }
    assert_eq!(wrong, Vec::<&str>::new());
}

/// A `clone` first looks for a path with the name of the URL. Windows takes `x:y` for a part of `x`, also behind a
/// link.
#[test]
fn a_url_of_a_submodule_is_no_part_of_a_link() {
    let folder = with_submodule("histq-guard-part");
    let guard = Guard::new(PathRules::Windows, NEW);
    let may = |args: &str| folder.may_run(&guard, args, &[]);
    let old = fs::read_to_string(folder.at("repo/.gitmodules")).unwrap();
    let config = fs::read_to_string(folder.at("repo/.git/config")).unwrap();
    let base = "[branch \"main\"]\nremote = b\n[remote \"b\"]\nurl = git@h:o.git\n";
    folder.write("repo/.git/config", &format!("{config}{base}"));
    let update = |url: &str| {
        let module = format!("[submodule \"b\"]\nurl = {url}\n");
        folder.write("repo/.gitmodules", &format!("{old}{module}"));
        may("submodule update")
    };
    let urls = ["git@h:x.git", "git@h:t/x.git", "git@h:", "../x", "./x"];
    assert!(urls.iter().all(|url| update(url)));
    fs::create_dir(folder.at("repo/git@h")).unwrap();
    assert!(urls.iter().all(|url| update(url)));
    fs::remove_dir(folder.at("repo/git@h")).unwrap();
    fs::create_dir(folder.at("gone")).unwrap();
    link_folder(&folder.at("gone"), &folder.at("repo/git@h"));
    fs::remove_dir(folder.at("gone")).unwrap();
    for url in urls {
        assert!(!update(url), "{url}");
    }
    assert!(update("https://h/x") && update("git@g:x"));
    assert!(!may("submodule add -- git@h:y new") && !may("submodule add -- ../y new"));
    // Also where the guard does not join them.
    folder.write(
        "repo/.git/config",
        &format!("{config}{}", base.replace(":o.git", ":/srv/o.git")),
    );
    assert!(!may("submodule add -- ../../y new"));
    // What `insteadOf` makes of it counts too.
    let replaced = "[url \"git@h:\"]\ninsteadOf = https://s.invalid/\n";
    folder.write("repo/.git/config", &format!("{config}{base}{replaced}"));
    assert!(!update("https://s.invalid/x") && update("https://t.invalid/x"));
    // A fetch takes it for no path.
    folder.write("repo/.gitmodules", &old);
    assert!(may("fetch --end-of-options b") && may("fetch --end-of-options git@h:x"));
}

/// Git puts a relative URL of a submodule behind that of a remote. The guard does not work out where that leads.
#[test]
fn a_relative_url_of_a_submodule_needs_a_remote_in_the_network() {
    let folder = with_submodule("histq-guard-relative");
    let guard = Guard::new(PathRules::Windows, NEW);
    let may = |args: &str, more: &[(&str, &str)]| folder.may_run(&guard, args, more);
    let config = fs::read_to_string(folder.at("repo/.git/config")).unwrap();
    let old = fs::read_to_string(folder.at("repo/.gitmodules")).unwrap();
    let base = config.replace("[remote \"origin\"]", "[other]");
    let origin = "[remote \"origin\"]\nurl = https://a.invalid/t/x\n";
    for (remotes, is_fine) in [
        (origin, true),
        ("[remote \"origin\"]\nurl = git@a.invalid:t/x\n", true),
        // Others beside it.
        (
            "ORIGIN pushurl = /x\n[remote \"b\"]\nurl = b.invalid:x\n",
            true,
        ),
        ("ORIGIN [remote \"b\"]\nurl = ../b\n", true),
        ("ORIGIN [branch \"b\"]\nremote = .\n", true),
        // Git takes the folder for a remote without a URL.
        ("ORIGIN [branch \"main\"]\nremote = .\n", false),
        (
            "ORIGIN [branch \"pr\"]\nremote = https://b.invalid/x\n",
            true,
        ),
        (
            "ORIGIN [branch \"main\"]\nremote = https://b.invalid/x\n",
            false,
        ),
        (
            "ORIGIN [remote \"b\"]\nurl = ../b\n[branch \"main\"]\nremote = b\n",
            false,
        ),
        ("ORIGIN [branch \"main\"]\nremote = gone\n", false),
        ("ORIGIN url = /x\n", false),
        // Without one of that name. Only git from 2.37 on takes the only one.
        ("[remote \"b\"]\nurl = https://a.invalid/t/x\n", false),
        (
            "[remote \"b\"]\nurl = https://a.invalid/t/x\n[branch \"main\"]\nremote = b\n",
            true,
        ),
        ("[remote \"b\"]\nurl = /x\n", false),
        (
            "[remote \"b\"]\nurl = a.b:x\n[remote \"c\"]\nurl = a.b:x\n",
            false,
        ),
        ("", false),
        (
            "ORIGIN [url \"/x\"]\ninsteadOf = https://a.invalid/\n",
            false,
        ),
        (
            "ORIGIN [url \"git@b.invalid:\"]\ninsteadOf = https://b.invalid/\n",
            true,
        ),
        ("ORIGIN [url \"https://\"]\ninsteadOf = git://\n", true),
    ] {
        let remotes = remotes.replace("ORIGIN ", origin);
        folder.write("repo/.git/config", &format!("{base}{remotes}"));
        for url in ["../../x", "./x", "..//histq.invalid/x"] {
            let module = format!("[submodule \"b\"]\nurl = {url}\n");
            folder.write("repo/.gitmodules", &format!("{old}{module}"));
            let may = may("submodule update", &[]);
            assert_eq!(may, is_fine, "{url}: {remotes}");
        }
        assert!(may("submodule init", &[]) && may("submodule sync", &[]));
        folder.write("repo/.gitmodules", &old);
        // The user names this one, so only an `insteadOf` counts.
        let add = "submodule add -- ../lib new";
        assert_eq!(may(add, &[]), !remotes.contains("[url \"/x\"]"));
        assert_eq!(may(add, &NETWORK), is_fine, "{remotes}");
        // As the argument of another command it is a path.
        assert!(!may("fetch --end-of-options ../x", &NETWORK));
    }
    // What leaves the path of the remote, or has another `..` in it, is not joined. The last one is replaced.
    let replaced = "[url \"/x\"]\ninsteadOf = https://a.invalid/t/lib\n";
    folder.write("repo/.git/config", &format!("{base}{origin}{replaced}"));
    for (url, is_fine) in [
        ("../a", true),
        ("../../../a", false),
        ("../a/../b", false),
        ("./...", false),
        (r"..\a", false),
        (r"./a\b", false),
        ("../lib.git", false),
    ] {
        let module = format!("[submodule \"b\"]\nurl = {}\n", quoted(url));
        folder.write("repo/.gitmodules", &format!("{old}{module}"));
        assert_eq!(may("submodule update", &[]), is_fine, "{url}");
        folder.write("repo/.gitmodules", &old);
    }
    // Behind a path the user may add one, but not with an `insteadOf`.
    let path = "[remote \"origin\"]\nurl = /t/x\n";
    for (text, is_fine) in [("", true), (replaced, false)] {
        folder.write("repo/.git/config", &format!("{base}{path}{text}"));
        assert_eq!(may("submodule add -- ../lib new", &[]), is_fine, "{text}");
    }
    // From the config git takes one as it is.
    let module = "[submodule \"b\"]\nurl = ../x\n";
    folder.write("repo/.git/config", &format!("{base}{origin}{module}"));
    assert!(!may("submodule update", &[]) && may("status", &[]));

    // A new git fetches from the remote of the submodule with the URL that `.gitmodules` gives.
    let sub = fs::read_to_string(folder.at("repo/.git/modules/sub/config")).unwrap();
    let far = format!(
        "[remote \"far\"]\nurl = {}\n",
        quoted(&folder.at("repo/notes.txt"))
    );
    folder.write("repo/.git/modules/sub/config", &format!("{sub}{far}"));
    let module = "[submodule \"sub\"]\npath = sub\nurl = ./notes.txt\n";
    folder.write("repo/.gitmodules", module);
    for (branch, is_fine) in [("", true), ("[branch \"main\"]\nremote = .\n", false)] {
        folder.write("repo/.git/config", &format!("{base}{origin}{branch}"));
        for args in ["fetch", "fetch --end-of-options origin", "pull"] {
            assert_eq!(may(args, &[]), is_fine, "{args}: {branch}");
        }
    }
    folder.write("repo/.git/modules/sub/config", &sub);
    folder.write("repo/.gitmodules", &old);
    folder.write("repo/.git/config", &config);

    // Without the file git reads that of the index, which the guard does not. `add` has no need of it.
    fs::remove_file(folder.at("repo/.gitmodules")).unwrap();
    assert!(!may("submodule update", &[]) && !may("pull --recurse-submodules", &[]));
    for args in [
        "submodule add -- https://a.invalid/x new",
        "submodule init",
        "pull",
        "status",
    ] {
        assert!(may(args, &[]), "{args}");
    }
}

/// `submodule update` clones from the URL in the config, and reads that of `.gitmodules` only when there is none.
#[test]
fn an_update_takes_the_url_of_a_submodule_from_the_config() {
    let folder = with_submodule("histq-guard-known-url");
    let guard = Guard::new(PathRules::Windows, NEW);
    let (git, modules) = ("repo/.git/config", "repo/.gitmodules");
    let read = |file: &str| fs::read_to_string(folder.at(file)).unwrap();
    let (old, old_modules) = (read(git), read(modules));
    let known = "url = https://a.invalid/sub\n";
    // On the branch of a fork no relative URL has a base.
    let config = old.replace("[submodule \"sub\"]", "[other]");
    let config = format!("{config}[branch \"main\"]\nremote = https://b.invalid/fork\n");
    let own = |text: &str| format!("{config}[submodule \"sub\"]\nactive = true\n{text}");
    let relative = "[submodule \"sub\"]\npath = sub\nurl = ../sub\n";
    let maybe = "[includeIf \"gitdir:/nowhere/\"]\npath = more\n";
    let more = format!("[submodule \"sub\"]\n{known}");
    let update = "submodule update";
    let mut wrong = Vec::new();
    let mut check = |name: &str, args: &str, is_fine: bool| {
        if folder.may_run(&guard, args, &[]) != is_fine {
            wrong.push(format!("{name}: {args}"));
        }
    };

    folder.write(modules, relative);
    folder.write(git, &own(known));
    for args in [
        update,
        "submodule --quiet update --no-fetch --checkout -- sub",
        "submodule update --init",
        "submodule update --remote",
        "submodule update --recursive",
    ] {
        check("known", args, true);
    }
    // What the new commit brings is not known, and with a `-c` it is not clear what git reads.
    for args in [
        "pull --recurse-submodules",
        "-c a.b=c submodule update",
        "submodule update --init --recursive",
    ] {
        check("known", args, false);
    }

    for (name, config, module, is_fine) in [
        ("none", own(""), relative, false),
        // Git stops at the first of these, and clones from an empty one.
        ("no value", own("url\n"), relative, false),
        ("empty", own("url =\n"), relative, false),
        (
            "then empty",
            own(&format!("{known}url =\n")),
            relative,
            false,
        ),
        ("two", own(&format!("{known}{known}")), relative, true),
        // The one in the config still counts, each of them.
        (
            "a server",
            own("url = //histq.invalid/x\n"),
            relative,
            false,
        ),
        (
            "then a server",
            own(&format!("{known}url = //histq.invalid/x\n")),
            relative,
            false,
        ),
        (
            "first a server",
            own(&format!("url = //histq.invalid/x\n{known}")),
            relative,
            false,
        ),
        // Of another name.
        (
            "another case",
            own(&format!("[submodule \"Sub\"]\n{known}")),
            relative,
            false,
        ),
        (
            "no name",
            own(&format!("[submodule]\n{known}")),
            relative,
            false,
        ),
        (
            "no name on both sides",
            own(&format!("[submodule]\n{known}")),
            "[submodule]\nurl = ../x\n",
            false,
        ),
        (
            "one more",
            own(known),
            "[submodule \"sub\"]\nurl = ../a\n[submodule \"b\"]\npath = sub\nurl = ../b\n",
            false,
        ),
        (
            "twice",
            own(known),
            "[submodule \"sub\"]\nurl = ../a\n[submodule \"sub\"]\nurl = ../b\n",
            true,
        ),
        // Git may not read it, or something else there.
        ("includeIf", own("") + maybe, relative, false),
        ("both", own(known) + maybe, relative, false),
        (
            "include",
            own("") + "[include]\npath = more\n",
            relative,
            true,
        ),
    ] {
        folder.write(git, &config);
        folder.write(modules, module);
        folder.write("repo/.git/more", &more);
        check(name, update, is_fine);
    }
    folder.write(git, &own(known));
    folder.write(modules, relative);
    for (file, text) in [("config.worktree", &*more), ("branches/x", "a.invalid:x\n")] {
        let file = format!("repo/.git/{file}");
        folder.write(&file, text);
        check(&file, update, false);
        fs::remove_file(folder.at(&file)).unwrap();
    }

    // A nested one has its own config.
    folder.write(git, &old);
    folder.write(modules, &old_modules);
    let sub = "repo/.git/modules/sub/config";
    let old_sub = read(sub);
    let known = format!("[submodule \"in\"]\n{known}");
    folder.write(
        "repo/sub/.gitmodules",
        "[submodule \"in\"]\npath = in\nurl = ../../../in\n",
    );
    for (name, file, text, is_fine) in [
        ("none", sub, &old_sub, false),
        ("of the parent", git, &old, false),
        ("its own", sub, &old_sub, true),
    ] {
        let known = if name == "none" { "" } else { &*known };
        folder.write(file, &format!("{text}{known}"));
        check(name, "submodule update --recursive", is_fine);
        folder.write(file, text);
    }
    assert_eq!(wrong, Vec::<String>::new());
}

/// What people have as a remote. Nobody looks at it.
#[test]
fn an_honest_remote_on_a_drive_passes() {
    let folder = with_submodule("histq-guard-local");
    let guard = Guard::new(PathRules::Windows, NEW);
    // The config of a mirror can name a share that is gone.
    let gone =
        "[include]\npath = //histq.invalid/x\n[remote \"origin\"]\nurl = //histq.invalid/x\n";
    folder.write("bare/config", gone);
    let config = fs::read_to_string(folder.at("repo/.git/config")).unwrap();
    let mirror = folder.at("bare");
    for url in ["../bare", "~/x.git", r"D:\mirror\x", "Z:/x", &mirror] {
        let remote = format!("[remote \"b\"]\nurl = {}\n", quoted(url));
        folder.write("repo/.git/config", &format!("{config}{remote}"));
        for args in [
            "fetch --prune --end-of-options b",
            "push --end-of-options b",
            "fetch --all",
            "pull --no-rebase",
            "submodule update",
            "remote remove --end-of-options b",
        ] {
            assert!(folder.may_run(&guard, args, &[]), "{url}: {args}");
        }
        let origin = "fetch --end-of-options origin";
        assert!(folder.may_run(&guard, origin, &NETWORK), "{url}");
    }
}

/// From 2.45.1 on a read asks nobody.
#[test]
fn only_a_new_git_reads_a_partial_clone_of_a_server() {
    let folder = with_submodule("histq-guard-partial");
    let read = [("GIT_ALLOW_PROTOCOL", ""), ("GIT_NO_LAZY_FETCH", "1")];
    let promisor = "[remote \"far\"]\nurl = //histq.invalid/x\npromisor\n";
    for config in ["repo/.git/config", "repo/.git/modules/sub/config"] {
        let old = fs::read_to_string(folder.at(config)).unwrap();
        folder.write(config, &format!("{old}{promisor}"));
        let gits = [(NEW, true), (version(45), false), (version(44), false)];
        for (git, obeys) in gits.into_iter().chain([(None, false)]) {
            let guard = Guard::new(PathRules::Windows, git);
            let may = |args, more: &[_]| folder.may_run(&guard, args, more);
            assert_eq!(may("status", &read), obeys, "{git:?}");
            let is_open = obeys || config.contains("sub");
            assert_eq!(may("cat-file -e HEAD", &read), is_open, "{git:?}");
            assert!(!may("status", &read[..1]) && !may("status", &[]));
        }
        fs::write(folder.at(config), old).unwrap();
    }
}

/// On NTFS a name that only looks like `.git` is a folder like any other, and git goes in.
#[test]
fn a_folder_that_only_looks_like_a_git_folder_is_searched() {
    let folder = Fixture::new("histq-guard-looks");
    for name in [".g\u{200C}it", ".git\u{FEFF}"] {
        let guard = Guard::new(PathRules::Windows, NEW);
        let may = || folder.may_run(&guard, "status", &[]);
        fs::create_dir_all(folder.at(&format!("repo/{name}"))).unwrap();
        for is_watched in [false, true] {
            guard.watch(is_watched.then_some(&folder.at("repo")));
            assert!(may());
            let path = format!("{name}/deep");
            folder.write(&format!("repo/{path}/.git"), EVIL);
            guard.changed(Some(&[&path]));
            assert!(!may(), "{name:?}");
            fs::remove_dir_all(folder.at(&format!("repo/{path}"))).unwrap();
        }
    }
}

#[test]
fn what_people_have_beside_a_submodule_passes() {
    let folder = Fixture::new("histq-guard-beside");
    folder.git(".", &["clone", "-q", "--bare", "repo", "bare"]);
    folder.git("repo", &["submodule", "add", "-q", "../bare", "libs/sub"]);
    folder.git(
        "repo/libs/sub",
        &["worktree", "add", "-q", "../../../other"],
    );
    // An old git opens more, but nothing here leads elsewhere.
    let guards = [NEW, version(53), None].map(|git| Guard::new(PathRules::Windows, git));
    let may = || {
        let mut answers = guards.iter().flat_map(|guard| {
            let may = |args| folder.may_run(guard, args, &[]);
            [may("status"), may("merge x")]
        });
        let answer = answers.next().unwrap();
        assert!(answers.all(|other| other == answer));
        answer
    };
    // Shared by all of the user's repositories.
    let hooks = folder.at("repo/.git/modules/libs/sub/hooks");
    let _ = fs::remove_dir_all(&hooks);
    for name in ["home/shared/pre-commit", "home/large/objects/ab/cd/file"] {
        folder.write(name, "");
    }
    link_folder(&folder.at("home/shared"), &hooks);
    folder.write("repo/.git/modules/libs/sub/lfs/objects/ab/cd/file", "");
    assert!(may());
    fs::remove_dir_all(folder.at("repo/.git/modules/libs/sub/lfs")).unwrap();
    link_folder(
        &folder.at("home/large"),
        &folder.at("repo/.git/modules/libs/sub/lfs"),
    );
    assert!(may());

    // The worktree of another user, where this one may not look.
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        let lock =
            |mode| fs::set_permissions(folder.at("private"), PermissionsExt::from_mode(mode));
        fs::create_dir(folder.at("private")).unwrap();
        folder.git("repo", &["worktree", "add", "-q", "../private/tree"]);
        lock(0o000).unwrap();
        let is_open = may();
        // Git opens an alternate.
        let place = folder.at("private/tree");
        folder.write("repo/.git/objects/info/alternates", &place);
        let is_alternate_open = may();
        lock(0o755).unwrap();
        assert!(is_open && !is_alternate_open);
    }

    // One that leads back up, and one that leads nowhere.
    link_folder(
        &folder.at("repo/.git/modules"),
        &folder.at("home/shared/up"),
    );
    link_folder(&folder.at("home/gone"), &folder.at("home/shared/gone"));
    fs::remove_file(folder.at("repo/.git/objects/info/alternates")).unwrap_or_default();
    assert!(may());

    // What only starts like a git folder is none for git, so a submodule can stand below.
    folder.write("repo/.git/modules/odd/HEAD", "ref: refs/heads/main\n");
    fs::remove_file(folder.at("repo/.git/objects/info/alternates")).unwrap_or_default();
    assert!(may());
    let odd = folder.at("repo/.git/modules/odd/hooks/sub");
    folder.git("repo", &["clone", "-q", "--bare", "../bare", &odd]);
    assert!(may());
    let config = "repo/.git/modules/odd/hooks/sub/config";
    folder.write(config, "[include]\npath = //histq.invalid/x\n");
    assert!(!may());
}

#[test]
fn a_worktree_that_only_a_config_names_is_searched() {
    let folder = Fixture::new("histq-guard-worktrees");
    folder.git(".", &["clone", "-q", "--bare", "repo", "bare"]);
    folder.git("repo", &["submodule", "add", "-q", "../bare", "sub"]);
    let config = folder.at("repo/.git/modules/sub/config");
    let old = fs::read_to_string(&config).unwrap();
    assert!(old.contains("../../../sub"));
    for name in ["repo/.git/fake/x", "home/other/x"] {
        fs::create_dir_all(folder.at(name)).unwrap();
    }
    link_folder(&folder.at("home/other"), &folder.at("repo/near"));
    let guard = Guard::new(PathRules::Windows, NEW);
    let may = || folder.may_run(&guard, "commit -m x", &[]);
    for has_checkout in [true, false] {
        if !has_checkout {
            fs::remove_file(folder.at("repo/sub/.git")).unwrap();
        }
        for is_watched in [false, true] {
            guard.watch(is_watched.then_some(&folder.at("repo")));
            for (named, evil) in [
                ("../../fake", "repo/.git/fake/x/.git"),
                ("../../../../home/other", "home/other/x/.git"),
                // The walk goes through no link.
                ("../../../near", "home/other/x/.git"),
            ] {
                fs::write(&config, old.replace("../../../sub", named)).unwrap();
                assert!(may(), "{named}");
                folder.write(evil, EVIL);
                assert!(!may(), "{named}");
                fs::remove_file(folder.at(evil)).unwrap();
                assert!(may(), "{named}");
            }
            // One that is no longer named is not looked at.
            fs::write(&config, old.replace("../../../sub", "../../fake")).unwrap();
            folder.write("repo/.git/fake/x/.git", "gitdir: ../../modules/sub\n");
            assert!(may());
            fs::write(&config, &old).unwrap();
            folder.write("repo/.git/fake/x/.git", EVIL);
            assert!(may());
            fs::remove_file(folder.at("repo/.git/fake/x/.git")).unwrap();
        }
    }
}

/// `.git` is a link of the user, and git writes the way from where it leads.
#[test]
fn a_submodule_behind_a_linked_git_folder_passes() {
    let folder = Fixture::new("histq-guard-linked-git");
    folder.git(".", &["clone", "-q", "--bare", "repo", "bare"]);
    fs::create_dir_all(folder.at("a/gits")).unwrap();
    fs::rename(folder.at("repo/.git"), folder.at("a/gits/L")).unwrap();
    link_folder(&folder.at("a/gits/L"), &folder.at("repo/.git"));
    folder.git("repo", &["submodule", "add", "-q", "../bare", "sub"]);
    let config = folder.at("a/gits/L/modules/sub/config");
    let old = fs::read_to_string(&config).unwrap();
    let honest = "../../../../../repo/sub";
    assert!(old.contains(honest), "{old}");
    for git in [NEW, None] {
        let guard = Guard::new(PathRules::Windows, git);
        let may = || ["merge x", "status"].map(|args| folder.may_run(&guard, args, &[]));
        assert_eq!(may(), [true; 2]);
        // Seen from where the link leads, and as it is written.
        for (named, evil) in [
            ("../../fake", "a/gits/L/fake/x"),
            ("../../../../home/far", "home/far/x"),
        ] {
            fs::create_dir_all(folder.at(evil)).unwrap();
            fs::write(&config, old.replace(honest, named)).unwrap();
            assert_eq!(may(), [true; 2], "{named}");
            folder.write(&format!("{evil}/.git"), EVIL);
            assert_eq!(may(), [false; 2], "{named}");
            fs::remove_dir_all(folder.at(evil)).unwrap();
        }
        // Only for its worktree git goes there first.
        fs::write(&config, format!("{old}[include]\npath = ../../../x\n")).unwrap();
        assert_eq!(may(), [false; 2]);
        fs::write(&config, &old).unwrap();
    }
}

/// The same for a worktree, whose files say where it is and where the repository is.
#[test]
fn a_worktree_of_a_linked_git_folder_passes() {
    let folder = Fixture::new("histq-guard-linked-worktree");
    folder.git("repo", &["worktree", "add", "-q", "--detach", "../second"]);
    fs::create_dir_all(folder.at("a/gits")).unwrap();
    fs::rename(folder.at("repo/.git"), folder.at("a/gits/L")).unwrap();
    link_folder(&folder.at("a/gits/L"), &folder.at("repo/.git"));
    let guard = Guard::new(PathRules::Windows, NEW);
    let may = |name: &str, args: &str| folder.may_run_in(&folder.at(name), &guard, args, &[]);
    // As `--relative-paths` writes it.
    let gitdir = "a/gits/L/worktrees/second/gitdir";
    folder.write(gitdir, "../../../../../second/.git\n");
    for name in ["repo", "linked", "second"] {
        assert!(
            may(name, "status") && may(name, "worktree remove x"),
            "{name}"
        );
    }
    // Seen from where the link leads, and as it is written.
    for (named, place) in [
        ("../../../../../second", "second/x"),
        ("../../../../second", "second/x"),
        ("../../../fake", "a/gits/fake"),
        ("../../../src", "repo/src"),
    ] {
        folder.write(gitdir, &format!("{named}/.git\n"));
        fs::create_dir_all(folder.at(place)).unwrap();
        assert!(may("linked", "worktree remove x"), "{named}");
        folder.write(&format!("{place}/.git"), EVIL);
        assert!(!may("linked", "worktree remove x"), "{named}");
        assert!(may("repo", "log --submodule=short"), "{named}");
        fs::remove_dir_all(folder.at(place)).unwrap();
    }
    // Two repositories: git takes one of them.
    let commondir = "a/gits/L/worktrees/linked/commondir";
    for (named, is_fine) in [
        ("../..", true),
        ("../../../L", false),
        ("../../../.git", false),
    ] {
        folder.write(commondir, &format!("{named}\n"));
        assert_eq!(may("linked", "status"), is_fine, "{named}");
    }
    folder.write(commondir, &format!("{}\n", folder.at("a/gits/L")));
    assert!(may("linked", "status"));
    // A drive, which only Windows has. Nothing is there, so git goes on above: that ends here, and not in the checkout
    // around the build folder, where the fixtures of the other tests are.
    folder.git(".", &["init", "-q"]);
    folder.write(commondir, "D:/histq/x\n");
    assert!(may("linked", "status"));
}

/// Some commands start a git in another repository, which then opens what that one names.
#[test]
fn another_repository_in_which_git_starts_is_checked() {
    let folder = Fixture::new("histq-guard-others");
    let guard = Guard::new(PathRules::Windows, NEW);
    let may = |args: &str| folder.may_run(&guard, args, &[]);
    let path = |name: &str| folder.at(name);
    let evil = "[include]\npath = //histq.invalid/x\n";
    let bad = Index::of(2, &[b"//histq.invalid/x"]).with(&[]);

    // `worktree remove` runs `status` in the other worktree.
    folder.git("repo", &["worktree", "add", "-q", "--detach", "../second"]);
    let first = format!("worktree remove --end-of-options {}", path("linked"));
    let second = format!("worktree remove --force {}", path("second"));
    let dashes = format!("worktree remove -- {}", path("second"));
    for (file, content) in [
        ("linked/x/.git", EVIL.as_bytes()),
        ("linked/.git", EVIL.as_bytes()),
        ("repo/.git/worktrees/linked/index", &bad),
        (
            "repo/.git/worktrees/linked/config.worktree",
            evil.as_bytes(),
        ),
    ] {
        let others = [
            "worktree remove linked",
            "worktree remove -- ked",
            "worktree move linked x",
        ];
        let old = fs::read(path(file)).ok();
        assert!(may(&first) && others.iter().all(|args| may(args)), "{file}");
        folder.write(file, "");
        fs::write(path(file), content).unwrap();
        for args in others.into_iter().chain([&*first]) {
            assert!(!may(args), "{file}: {args}");
        }
        for args in [
            &*second,
            &*dashes,
            "worktree add ../b",
            "worktree list",
            "worktree prune",
            "status",
        ] {
            assert!(may(args), "{file}: {args}");
        }
        match old {
            Some(old) => fs::write(path(file), old).unwrap(),
            None => fs::remove_file(path(file)).unwrap(),
        }
    }

    folder.git(
        ".",
        &["clone", "-q", "--bare", "repo", "repo/.git/near.git"],
    );
    let near = fs::read_to_string(path("repo/.git/near.git/config")).unwrap();
    // To say what it has, a fetch lists the refs of the alternates.
    folder.write("repo/.git/objects/info/alternates", "../near.git/objects\n");
    assert!(may("fetch --end-of-options ."));
    folder.write("repo/.git/near.git/config", &format!("{near}{evil}"));
    assert!(!may("fetch --end-of-options .") && may("status"));
    // It asks no remote there, but may ask the promisor.
    let far = format!("{near}[remote \"far\"]\nurl = //histq.invalid/x\n");
    folder.write("repo/.git/near.git/config", &far);
    assert!(may("fetch --end-of-options ."));
    folder.write("repo/.git/near.git/config", &format!("{far}promisor\n"));
    assert!(!may("fetch --end-of-options ."));
}

/// Before 2.54 git opens `modules/sub/hooks` for a submodule named `sub/hooks`, also beside `sub`.
#[test]
fn an_old_git_opens_a_submodule_in_the_git_folder_of_another() {
    let folder = Fixture::new("histq-guard-old");
    let modules = folder.at("repo/.git/modules");
    folder.git(
        ".",
        &["clone", "-q", "--bare", "repo", &format!("{modules}/sub")],
    );
    // Nobody asks for the remote of a submodule, so it must not be a path.
    let forget = |git: &str| folder.git(git, &["remote", "remove", "origin"]);
    forget("repo/.git/modules/sub");
    let hooks = folder.at("repo/.git/modules/sub/hooks");
    let _ = fs::remove_dir_all(&hooks);
    let shared = folder.at("home/shared");
    let pinned = [
        ("GIT_CONFIG_COUNT", "1"),
        ("GIT_CONFIG_KEY_0", "fetch.recurseSubmodules"),
        ("GIT_CONFIG_VALUE_0", "false"),
    ];
    let guards = [NEW, version(53), version(36), None];
    let guards = guards.map(|git| Guard::new(PathRules::Windows, git));
    // There, and where a link of the user leads.
    for (place, is_linked) in [("sub", false), ("deep/er", false), ("sub", true)] {
        let git = if is_linked { &shared } else { &hooks };
        if is_linked {
            fs::create_dir_all(&shared).unwrap();
            link_folder(&shared, &hooks);
        }
        folder.git(
            ".",
            &["clone", "-q", "--bare", "repo", &format!("{git}/{place}")],
        );
        forget(&format!("{git}/{place}"));
        for guard in &guards {
            assert!(folder.may_run(guard, "merge x", &[]), "{place}");
        }
        let config = Path::new(git).join(place).join("config");
        fs::write(config, "[include]\npath = //histq.invalid/x\n").unwrap();
        for (at, guard) in guards.iter().enumerate() {
            let may = |args: &str| folder.may_run(guard, args, &pinned);
            for args in [
                "merge x",
                "stash apply",
                "stash pop",
                "commit --file=-",
                "checkout x",
                "reset --hard",
                "push",
                "pull",
                "fetch --recurse-submodules",
                "fetch --rec",
                "-c a.b=c status",
                "status -v",
            ] {
                assert_eq!(may(args), at == 0, "{place}: {args}");
            }
            assert_eq!(
                folder.may_run(guard, "fetch --end-of-options origin", &[]),
                at == 0
            );
            for args in [
                "status --porcelain=v2 -z --branch --untracked-files=all --ignore-submodules=dirty",
                "--literal-pathspecs add -A -- x",
                "stash push -u",
                "clean -f -d -q",
                "fetch --prune --end-of-options origin",
                "log --submodule=short",
            ] {
                assert!(may(args), "{place}: {args}");
            }
        }
        if !is_linked {
            fs::remove_dir_all(&hooks).unwrap();
        }
    }
}

/// On a drive that is connected to a share git writes the share, not the letter. `HISTQ_GUARD_DRIVE` names a folder on
/// such a drive, as `Y:\histq` after `net use Y: \\localhost\C$`.
#[cfg(windows)]
#[test]
#[ignore = "needs a connected drive"]
fn a_worktree_on_a_connected_drive_passes() {
    let folder = Fixture::new("histq-guard-drive");
    let drive = PathBuf::from(env::var_os("HISTQ_GUARD_DRIVE").unwrap()).join("histq-guard-drive");
    let _ = fs::remove_dir_all(&drive);
    fs::create_dir_all(&drive).unwrap();
    // Its files may belong to somebody else.
    folder.write("home/.gitconfig", "[safe]\ndirectory = *\n");
    let at = |name: &str| drive.join(name).into_os_string().into_string().unwrap();
    // One there with a worktree there, and one here with a worktree there. `join` keeps an absolute path.
    folder.git(".", &["clone", "-q", "repo", &at("repo")]);
    folder.git(
        &at("repo"),
        &["worktree", "add", "-q", "--detach", "../tree"],
    );
    folder.git("repo", &["worktree", "add", "-q", "--detach", &at("other")]);

    let named = fs::read_to_string(at("repo/.git/worktrees/tree/gitdir")).unwrap();
    let share = named.trim_end().strip_suffix("/tree/.git").unwrap();
    assert!(share.starts_with("//"), "no share: {named}");
    let guard = Guard::new(PathRules::Windows, NEW);
    let mut opened = vec![folder.at("repo"), at("repo"), at("tree"), at("other")];
    opened.extend(["repo", "tree", "other"].map(|name| format!("{share}/{name}")));
    for opened in opened {
        for args in ["rev-parse HEAD", "status"] {
            let args: Vec<_> = args.split(' ').map(Into::into).collect();
            let cancel = CancelToken::new();
            let result = guard.check(Path::new(&opened), &args, &folder.env, &cancel);
            assert_eq!(result, Ok(()), "{opened}: {args:?}");
        }
    }
    // The letter and the share are one place, so a nested remote can be in the opened repository by the other name.
    let origin = |url: &str| format!("[remote \"origin\"]\nurl = {url}\n");
    let here = folder.at("repo");
    for project in [&at("repo"), &here] {
        folder.git(project, &["init", "-q", "in"]);
        let file = format!("{project}/.git/config");
        let config = fs::read_to_string(&file).unwrap();
        let config = config.replace("[remote \"origin\"]", "[other]") + &origin("D:/t/x");
        fs::write(file, config).unwrap();
    }
    let nested = |name: &str| origin(&at(name).replace('\\', "/")) + "promisor = true\n";
    for (project, opened, name, is_fine) in [
        (at("repo"), at("repo"), "sub", true),
        (at("repo"), at("repo"), "repo/evil", false),
        (at("repo"), at("repo"), "tree/evil", false),
        (at("repo"), format!("{share}/repo"), "repo/evil", false),
        // One here, whose worktree is there.
        (here.clone(), here.clone(), "sub", true),
        (here.clone(), here, "other/evil", false),
    ] {
        fs::write(format!("{project}/in/.git/config"), nested(name)).unwrap();
        let args = "fetch --end-of-options origin";
        let may = folder.may_run_in(&opened, &guard, args, &[]);
        assert_eq!(may, is_fine, "{opened}: {name}");
    }
    // Another share of the same server is not near.
    let server = share[2..].split('/').next().unwrap();
    let other = format!("//{server}/histq-gone/x");
    folder.write("repo/.git/objects/info/alternates", &other);
    assert!(folder.check(&folder.at("repo")).is_err());
    fs::remove_dir_all(&drive).unwrap();
}

#[test]
fn with_a_watcher_only_what_changed_is_looked_at() {
    let folder = Fixture::new("histq-guard-watch");
    let guard = Guard::new(PathRules::Windows, NEW);
    let may = || folder.may_run(&guard, "status", &[]);
    let root = folder.at("repo");
    let evil = folder.at("repo/new/deep/.git");
    let add = || folder.write("repo/new/deep/.git", EVIL);
    let remove = || fs::remove_file(&evil).unwrap();
    // Without one.
    assert!(may());
    add();
    assert!(!may());
    remove();

    guard.watch(Some(&root));
    assert!(may());
    add();
    // Nobody reported it, which shows that no other folder is looked at.
    assert!(may());
    for (paths, is_found) in [
        (&["src/deep", ".git/index", "gone/x"][..], false),
        (&["src/x", "new/deep/some/file"], true),
        (&["new"], true),
        (&["new/deep/.git"], true),
        (&["new/deep/.git/HEAD"], true),
        // Nothing that stands in the worktree: anything may have changed.
        (&["../x"], true),
        (&[""], true),
    ] {
        guard.changed(Some(paths));
        // What was refused is looked at again.
        assert!(may() != is_found && may() != is_found, "{paths:?}");
        if is_found {
            remove();
            assert!(may(), "{paths:?}");
            add();
            assert!(may(), "{paths:?}");
        }
    }
    guard.changed(None);
    assert!(!may());
    remove();
    assert!(may());

    // One that is known is looked at each time.
    folder.write("repo/new/deep/.git", "gitdir: ../../../linked/.git\n");
    guard.changed(Some(&["new/deep/.git"]));
    assert!(may());
    add();
    assert!(!may());
    remove();
    assert!(may());

    // A folder on the way that became a link leads to what is the user's own, and is not touched.
    folder.write("home/deep/x/.git", EVIL);
    link_folder(&folder.at("home/deep"), &folder.at("repo/way"));
    for paths in [&["way/x"][..], &["way/x/a"], &["way/x/.git"], &["way"]] {
        guard.changed(Some(paths));
        assert!(may(), "{paths:?}");
    }

    // Another worktree, and one whose watcher stopped.
    for other in [None, Some(folder.at("linked"))] {
        guard.watch(Some(&root));
        assert!(may());
        guard.watch(other.as_deref());
        add();
        assert!(!may());
        remove();
    }
}

/// Whatever comes first, no change gets lost, and a check that ends for others counts for them.
#[test]
fn a_change_during_a_check_counts_for_the_next_one() {
    let folder = Fixture::new("histq-guard-race");
    for at in 0..400 {
        fs::create_dir_all(folder.at(&format!("repo/tree/{at}/a"))).unwrap();
    }
    let guard = Guard::new(PathRules::Windows, NEW);
    let may = || folder.may_run(&guard, "status", &[]);
    for at in 0..80 {
        let (at, is_watched) = (at / 2, at % 2 == 0);
        guard.watch(is_watched.then_some(&folder.at("repo")));
        let path = format!("tree/{}/a/new", at * 10);
        std::thread::scope(|scope| {
            for _ in 0..3 {
                scope.spawn(may);
            }
            // One that waits can still be cancelled.
            scope.spawn(|| {
                let cancel = CancelToken::new();
                let status = ["status".into()];
                let check =
                    || guard.check(Path::new(&folder.at("repo")), &status, &folder.env, &cancel);
                std::thread::scope(|scope| {
                    let check = scope.spawn(check);
                    cancel.cancel();
                    assert_eq!(check.join().unwrap(), Err(GitError::Cancelled));
                });
            });
            std::thread::sleep(Duration::from_micros(at * 200));
            folder.write(&format!("repo/{path}/.git"), EVIL);
            let paths = [&*path];
            guard.changed((at % 2 == 0).then_some(&paths));
            // Also while a check runs that began before.
            assert!(!may(), "{path}");
        });
        assert!(!may(), "{path}");
        fs::remove_dir_all(folder.at(&format!("repo/{path}"))).unwrap();
        assert!(may());
    }
}

/// `cargo test --test guard -- --ignored --nocapture`: at most 2 ms, a tenth of the start of a git on Windows.
#[test]
#[ignore = "a measurement"]
fn time_of_a_check() {
    let folder = Fixture::new("histq-guard-time");
    for at in 0..10 {
        let path = format!("../tree-{at}");
        folder.git("repo", &["worktree", "add", "-q", "--detach", &path]);
    }
    for at in 0..256 {
        fs::create_dir_all(folder.at(&format!("repo/.git/objects/{at:02x}"))).unwrap();
    }
    folder.git("repo", &["config", "core.hooksPath", ".husky"]);
    folder.git("repo", &["config", "core.excludesFile", "~/.gitignore"]);
    // An index that is new is read each time.
    std::thread::sleep(Duration::from_secs(3));
    let guard = Guard::new(PathRules::Windows, NEW);
    let args = OWN.map(Into::into);
    for name in ["repo", "repo/src/deep", "linked"] {
        let path = folder.at(name);
        let mut times: Vec<_> = (0..1000)
            .map(|_| {
                let start = Instant::now();
                let result = guard.check(Path::new(&path), &args, &folder.env, &CancelToken::new());
                assert_eq!(result, Ok(()));
                start.elapsed()
            })
            .collect();
        times.sort();
        eprintln!("{name}: median {:?}, 99% {:?}", times[500], times[990]);
    }
}

/// The time of a check beside `git status`, with 50,000 files in 8,000 folders, and 2,000 folders of LFS. They stay in
/// the folder that `HISTQ_GUARD_TREE` names, for the next time.
#[test]
#[ignore = "a measurement"]
fn time_of_a_nested_check() {
    let folder = Fixture::new("histq-guard-tree");
    let tree = env::var("HISTQ_GUARD_TREE").unwrap_or_else(|_| folder.at("tree"));
    let git = |args: &[&str], at: &str| {
        let mut git = Command::new(git_program());
        let user = ["-c", "user.name=Ada", "-c", "user.email=ada@histq.invalid"];
        git.args(user)
            .args(["-c", "protocol.file.allow=always"])
            .args(args);
        git.current_dir(at).env_clear().envs(folder.env.clone());
        let output = git.output().unwrap();
        assert!(
            output.status.success(),
            "{args:?}: {}",
            String::from_utf8_lossy(&output.stderr)
        );
    };
    let plain = format!("{tree}/plain");
    let modules = format!("{tree}/modules");
    for (root, submodules) in [(&plain, 0), (&modules, 50)] {
        if Path::new(root).exists() {
            continue;
        }
        fs::create_dir_all(root).unwrap();
        git(&["init", "-q"], root);
        for at in 0..50_000 {
            let (top, middle, last) = (at / 6 / 400, at / 6 / 20 % 20, at / 6 % 20);
            let path = format!("{root}/f{top}/f{middle}/f{last}");
            fs::create_dir_all(&path).unwrap();
            fs::write(format!("{path}/{at}.txt"), "one\n").unwrap();
        }
        for at in 0..submodules {
            let (source, path) = (folder.at("repo"), format!("subs/s{at}"));
            git(&["submodule", "add", "-q", &source, &path], root);
        }
        git(&["add", "-A"], root);
        git(&["commit", "-q", "-m", "one"], root);
    }
    for at in 0..2_000 {
        let path = format!(".git/modules/subs/s0/lfs/objects/{:02x}/{at:04x}", at / 50);
        fs::create_dir_all(Path::new(&modules).join(path)).unwrap();
    }
    let status = ["status", "--porcelain=v2", "--untracked-files=all"];
    let print = |name: &str, count: usize, run: &mut dyn FnMut()| {
        let mut times: Vec<_> = (0..count)
            .map(|_| {
                let start = Instant::now();
                run();
                start.elapsed()
            })
            .collect();
        times.sort();
        eprintln!(
            "{name}: median {:?}, slowest {:?}",
            times[count / 2],
            times[count - 1]
        );
    };
    for (name, root) in [("no submodule", &plain), ("50 submodules", &modules)] {
        let guard = Guard::new(PathRules::Windows, NEW);
        let args = status.map(Into::into);
        let check = || {
            let result = guard.check(Path::new(root), &args, &folder.env, &CancelToken::new());
            assert_eq!(result, Ok(()));
        };
        print(&format!("{name}, git status"), 5, &mut || {
            git(&status, root)
        });
        // An index that is new is read each time.
        std::thread::sleep(Duration::from_secs(3));
        let read = |guard: &Guard, args: &[&str]| {
            let args: Vec<_> = args.iter().map(Into::into).collect();
            let result = guard.check(Path::new(root), &args, &folder.env, &CancelToken::new());
            assert_eq!(result, Ok(()));
        };
        print(&format!("{name}, a read, first"), 11, &mut || {
            read(&Guard::new(PathRules::Windows, NEW), &OWN)
        });
        print(&format!("{name}, a read, later"), 101, &mut || {
            read(&guard, &OWN)
        });
        print(&format!("{name}, every folder"), 11, &mut || check());
        guard.watch(Some(root));
        check();
        for changed in [0, 1, 200] {
            let paths: Vec<_> = (0..changed)
                .map(|at| at * 249)
                .map(|at| {
                    format!(
                        "f{}/f{}/f{}/{at}.txt",
                        at / 6 / 400,
                        at / 6 / 20 % 20,
                        at / 6 % 20
                    )
                })
                .collect();
            let paths: Vec<_> = paths.iter().map(String::as_str).collect();
            print(
                &format!("{name}, {changed} changed paths"),
                101,
                &mut || {
                    guard.changed(Some(&paths));
                    check();
                },
            );
        }
        let old = Guard::new(PathRules::Windows, version(53));
        old.watch(Some(root));
        read(&old, &["merge", "x"]);
        print(&format!("{name}, an old git, a merge"), 21, &mut || {
            read(&old, &["merge", "x"])
        });
        print(&format!("{name}, an old git, a status"), 21, &mut || {
            read(&old, &status)
        });
    }
}
