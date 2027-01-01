//! Keeps git away from the servers that the files of a repository name.
//!
//! On Windows even a look at `\\server\share` sends the user's credentials to that server, and git opens such a place
//! as soon as one of the repository's own files names it. So before a git starts, the guard reads what that git would
//! read to find and open its repository: the `.git` file, `commondir`, the config with every include, the alternates,
//! the places of the linked worktrees, the names in the index (`index`), and links in the git folder and at
//! `.gitmodules`. Every place is looked at before it is opened. The guard refuses what leads to a server, and IN DOUBT
//! IT REFUSES TOO.
//!
//! A place is near, and git may open it,
//! - on a drive of this computer; a link there counts when it leads to such a drive again,
//! - on the drive or share of the folder in which the command runs, or of the user's home: the user is there already,
//! - on any other drive with a letter, and on the share behind one, which is what git writes for it: the user connected
//!   it, so its server has their credentials.
//!
//! On the last two no link counts, because it could lead to another server. The folders above those of the user are not
//! looked at: they opened them.
//!
//! NESTED REPOSITORIES get the same check, because most commands open them too (`nested`), all but those that
//! `commands` knows to stay in their own. So does another repository in which a command starts a git.
//!
//! REMOTES. Too much decides where a URL leads, so the guard does not work it out, and only looks at a path on a drive,
//! as said below. The remote that the user asks a git for is their choice: a share is fine. Of all else that git goes
//! to by itself, only a URL passes that leads to the network for certain: the promisors of a partial clone, which any
//! command may ask for what is missing, the submodules it clones, the remotes of nested repositories, and every remote
//! for a git that may not use files, which looks at the path before it says so. A `clone` first takes any URL for a
//! path, so one with a `..` never passes, and `x:y` not beside a link `x`.
//!
//! Nested ones may also be where the user goes, when that is a path: on the same server, or on a drive. That is a full
//! path without a `..`, where a plain folder stands or nothing. It must not lie in the opened repository or a worktree
//! that the check knows: the repository could bring a link there, or a repository that names a server. Only the remote
//! that the command names counts for that, or the default one when it names none, and no group of remotes.
//!
//! Without a name git goes to its default remote alone: that of the branch in `HEAD`, else `origin` or the only one. So
//! does the fetch that it starts in a submodule. But when a commit is missing there, a new git first looks for a remote
//! with the URL that `.gitmodules` names. So the other remotes of a submodule only stay out when each URL there surely
//! leads to the network, and when no submodule has one of its own. And a `fetch` or `pull` without any submodule asks
//! nothing nested, but for the promisors. A `push` that recurses takes them from the commits that it sends, so there
//! every remote of every nested repository counts.
//!
//! SETTINGS. What only comes while git runs cannot be checked, so each git that passes gets the config in `SETTINGS`,
//! which keeps git-lfs from every path that a `.lfsconfig` names. The last two also change what git itself takes for a
//! URL. So each such URL to which the user goes gets an entry that keeps it, or all on its server, as it is, and one
//! that the guard does not know of leads nowhere. When the remote that git-lfs takes is a path, it may copy from there,
//! and from no other (see `OwnRemote`). That needs a git that may use files, and that the user asked for it or that it
//! asks no remote, because the repository's config names the remote. Then its programs may run too. But git-lfs also
//! starts where they do not: in a clone, and in a push with a token. Left open is a relative path in a `.lfsconfig` to
//! a link in the worktree that leads to a server. Git only makes such a link with `core.symlinks`, which Git for
//! Windows leaves off.
//!
//! WHAT GIT MAY NOT READ ALLOWS NOTHING. All that a config says is judged, but only what git reads for certain makes a
//! remote known, the default one, or the base of a relative URL: the config of the repository with each plain
//! `include.path`, and its `config.worktree` when that config turns it on. With anything about remotes, branches or
//! submodules elsewhere, as behind an `includeIf`, or with any file in `remotes` or `branches`, every remote of the
//! repository counts, and its name as a path. And what stands in a commit that only comes with the command is not
//! known: a new submodule with its URL there is refused.
//!
//! Not looked for: the paths of resolved conflicts in the index (`REUC`), which only `checkout -m`, `rerere forget` and
//! `update-index --unresolve` use, a link that comes with the commits of a `pull` and has the name of the host in the
//! URL of a submodule which that `pull` then clones, the arguments of `worktree repair` and the repositories of
//! `for-each-repo`, which the apps never run, links deeper in the git folder than `Check::git_folder` says, a path
//! inside a command, `-C` and `--git-dir` in the arguments, and the user's and the system's config, so also its
//! `insteadOf`, `fetch.all`, `submodule.recurse`, `submodule.active` and `push.recurseSubmodules`. A program that the
//! config names can do anything anyway, so for those only a server at the start of the value is refused.

mod commands;
mod config;
mod index;
mod nested;
mod repository;

use std::ffi::OsString;
use std::path::Path;

use self::commands::{Command, Contact, LfsRemote, Remotes};
use self::index::Passed;
use self::nested::{Nested, Work};
use self::repository::{ARGUMENTS, Check, INDEX, OwnRemote, on_server};
pub(crate) use self::repository::{joined, trimmed};
use super::cache::{is_variable, variable};
use crate::base::paths::{self, PathRules};
use crate::base::redact;
use crate::process::{CancelToken, GitError};
use crate::toolchain::GitVersion;

const HOST: PathRules = PathRules::HOST;
/// What a server is. How else a path reads is the host's to say, so that the guard also works in tests elsewhere.
const RULES: PathRules = PathRules::Windows;

/// Variables that lead git to another repository than the one the guard finds. No git of the apps has one.
const ELSEWHERE: [&str; 5] = [
    "GIT_DIR",
    "GIT_WORK_TREE",
    "GIT_COMMON_DIR",
    "GIT_OBJECT_DIRECTORY",
    "GIT_ALTERNATE_OBJECT_DIRECTORIES",
];

/// For a git that runs in a git folder: that is its worktree then. Its config can name one that is gone, as that of a
/// submodule that has another path on another branch, and no git starts there. Without a `GIT_DIR`: with that one git no
/// longer looks who owns the folder.
pub(crate) const OWN_WORK_TREE: (&str, &str) = ("GIT_WORK_TREE", ".");

/// The first git that refuses the name of a submodule that leads into the git folder of another, wherever it opens one.
const REFUSES_NAMES: GitVersion = GitVersion {
    major: 2,
    minor: 54,
    patch: 0,
};
/// From here on no git asks for missing objects when `GIT_NO_LAZY_FETCH` is set. 2.44.0 does not know it, and 2.45.0
/// still fetches many at once.
const OBEYS_NO_LAZY_FETCH: GitVersion = GitVersion {
    major: 2,
    minor: 45,
    patch: 1,
};
/// What keeps git from a path that only comes after the check. Git copies each path in a list of bundles, which stands
/// at the URL in `fetch.bundleURI` or comes from the server. And the `.lfsconfig` of any commit can name one for
/// git-lfs. With the next entry git-lfs copies nothing from a `file://` URL, because nobody has that program. It looks
/// at any other path before it takes a program, but first it applies `insteadOf`: then it asks this computer, where
/// nothing answers at that port. Each has a key of its own, because git-lfs keeps no order of two values.
const SETTINGS: [(&str, &str); 5] = [
    ("fetch.bundleURI", ""),
    ("transfer.bundleURI", "false"),
    (
        "lfs.customtransfer.lfs-standalone-file.path",
        "histq-refused",
    ),
    ("url.https://localhost:1/slash/.insteadOf", "/"),
    ("url.https://localhost:1/backslash/.insteadOf", r"\"),
];
/// How many of them stay for a git that must take each URL as it is written.
const WITHOUT_REWRITES: usize = 3;
/// Those of a `commit` that only cleans: a verbose one with nothing to commit shows a diff, and writes files for that.
const OF_COMMIT: [(&str, &str); 4] = [
    SETTINGS[0],
    SETTINGS[1],
    SETTINGS[2],
    ("commit.verbose", "false"),
];
/// Where git takes the config of a `-c`.
const PARAMETERS: &str = "GIT_CONFIG_PARAMETERS";
/// Of a git that asks no remote.
const NONE: Remotes = Remotes {
    contact: Contact::Nobody,
    is_asked: false,
    updates: None,
    prefers_config: false,
    pushes: false,
};

/// Checks the repository of a folder before a git starts there, and those nested in it.
pub struct Guard {
    rules: PathRules,
    refuses_names: bool,
    obeys_no_lazy_fetch: bool,
    nested: Nested,
    passed: Passed,
}

impl Guard {
    /// For the git of that version; with `None` for an old one, which costs more. By any other rules than those of
    /// Windows it lets everything through.
    pub fn new(rules: PathRules, git: Option<GitVersion>) -> Self {
        Self {
            rules,
            refuses_names: git.is_some_and(|git| git >= REFUSES_NAMES),
            obeys_no_lazy_fetch: git.is_some_and(|git| git >= OBEYS_NO_LAZY_FETCH),
            nested: Nested::default(),
            passed: Passed::default(),
        }
    }

    /// `GitError::RefusedPlace` when a git with `args` and `env` in `folder` would leave the places that are near.
    pub fn check(
        &self,
        folder: &Path,
        args: &[OsString],
        env: &[(OsString, OsString)],
        cancel: &CancelToken,
    ) -> Result<(), GitError> {
        self.settings(folder, args, env, cancel).map(|_| ())
    }

    /// The same check, and the config that this git needs behind its own when it passes.
    pub fn settings(
        &self,
        folder: &Path,
        args: &[OsString],
        env: &[(OsString, OsString)],
        cancel: &CancelToken,
    ) -> Result<Vec<(String, String)>, GitError> {
        if self.rules != RULES {
            return Ok(Vec::new());
        }
        let is_own_tree = |(name, value): &(OsString, OsString)| {
            is_variable(name, OWN_WORK_TREE.0) && value == OWN_WORK_TREE.1
        };
        let is_set = |name: &&&str| {
            let mut others = env.iter().filter(|variable| !is_own_tree(variable));
            others.any(|(other, _)| is_variable(other, name))
        };
        if let Some(name) = ELSEWHERE.iter().find(is_set) {
            return Err(refused(name, None));
        }
        let Some(folder) = folder.to_str() else {
            return Err(refused(&folder.to_string_lossy(), None));
        };
        let is_index = |(name, _): &&(OsString, OsString)| is_variable(name, INDEX);
        let index = env.iter().find(is_index).map(|(_, file)| file.to_str());
        if index == Some(None) {
            return Err(refused(INDEX, None));
        }
        let home = variable(env, "HOME").or_else(|| variable(env, "USERPROFILE"));
        let args: Vec<_> = args.iter().map(|arg| arg.to_string_lossy()).collect();
        let command = Command::new(&args, env, self.obeys_no_lazy_fetch);
        if command.brings_submodules {
            return Err(refused(ARGUMENTS, None));
        }
        let mut check = Check::new(folder, home, command.remotes, &self.passed, cancel);
        // Git takes an empty one for none.
        check.index = index.flatten().filter(|file| !file.is_empty());
        let mut nested = command.nested_remotes;
        check.adds_module = !command.modules.is_empty();
        let recurses = matches!(nested.contact, Contact::Default | Contact::Any);
        check.recurses = recurses && command.needs_module;
        check.repository()?;
        let is_found = check.git_folders.iter().any(|git| git == trimmed(folder));
        if env.iter().any(is_own_tree) && !is_found {
            // It would be another worktree than that of the repository which was found.
            return Err(refused(OWN_WORK_TREE.0, None));
        }
        check.arguments(&command.names, &command.modules)?;
        let settings = settings(&command, &check, recurses);
        // By now it is clear.
        nested.updates = nested.updates.and(check.updates.then_some(true));
        let goes_on = (check.has_modules || !command.needs_module)
            && (check.has_recursion || !command.asks_config);
        if recurses && !goes_on {
            nested.contact = Contact::Promisors;
        } else if nested.contact == Contact::Default && (check.updates || check.has_unclear_modules)
        {
            // An update hands down the name of another remote, and a fetch that misses a commit looks for one by its
            // URL.
            nested.contact = Contact::Any;
        }
        // What a commit of the repository brings is in each worktree.
        check.own_folders.extend(check.linked.iter().cloned());
        if let Some(folder) = command.worktree {
            check.others.push((folder.into(), true));
        } else if command.enters_worktrees {
            let linked = check.linked.drain(..);
            check.others.extend(linked.map(|folder| (folder, true)));
        }
        if command.is_own {
            // It can still ask for missing objects.
            check.work_trees.clear();
            check.modules.clear();
        }
        let skips_own = self.refuses_names || command.is_shallow;
        let work = Work::new(check, home, nested, skips_own);
        self.nested.check(&work, &self.passed, cancel)?;
        Ok(settings)
    }

    /// A watcher now reports what changes in the worktree `root`, with `changed`; `None` when it stopped. Without one
    /// each command goes through the whole worktree. What was known before is forgotten.
    pub fn watch(&self, root: Option<&str>) {
        self.nested.watch(root);
    }

    /// These paths changed, relative to the watched worktree; `None` when anything may have.
    pub fn changed(&self, paths: Option<&[&str]>) {
        self.nested.changed(paths);
    }
}

/// The config for a git that passed.
fn settings(command: &Command, check: &Check, recurses: bool) -> Vec<(String, String)> {
    let own = match command.lfs_remote {
        LfsRemote::Unknown => OwnRemote::default(),
        _ if command.keeps_urls => OwnRemote::default(),
        LfsRemote::OfRepository => check.own.clone(),
        LfsRemote::Cloned => check.cloned_remote(&command.names),
    };
    let settings = match command.cleaning {
        // Its end puts back what a merge had stashed.
        Some(settings) if !check.has_autostash => settings,
        _ if command.keeps_urls => &SETTINGS[..WITHOUT_REWRITES],
        _ => &SETTINGS,
    };
    let mut entries: Vec<(String, String)> = Vec::new();
    let mut add = |key: String, value: &str| {
        let entry = (key, value.into());
        if !entries.contains(&entry) {
            entries.push(entry);
        }
    };
    for (key, value) in settings {
        add((*key).into(), value);
    }
    if settings.len() == SETTINGS.len() {
        // A nested remote may be a path on a server to which the user goes.
        let servers = check.asked_servers.iter().filter(|_| recurses);
        let servers = servers.flat_map(|server| on_server(server));
        for url in check.kept.iter().chain(&own.kept).cloned().chain(servers) {
            add(format!("url.{url}.insteadOf"), &url);
        }
    }
    if !own.files.is_empty() {
        // Up to 3.8.0 a `.lfsconfig` may name the remote, and git-lfs opens a name that is a `file://` URL.
        add("remote.lfsdefault".into(), &own.name);
        add("remote.lfspushdefault".into(), &own.name);
    }
    for (at, url) in own.files.iter().enumerate() {
        // What git-lfs itself has for a `file://` URL. That is another git-lfs, which reads the `.lfsconfig` again, and
        // git may have written another one since the first took this agent. So it gets the only URL that it may open.
        let agent = format!("histq-own-{}", at + 1);
        let args = format!("-c 'lfs.url={url}' -c 'lfs.pushurl={url}' lfs standalone-file");
        add(format!("lfs.customtransfer.{agent}.path"), "git");
        add(format!("lfs.customtransfer.{agent}.args"), &args);
        add(format!("lfs.customtransfer.{agent}.concurrent"), "false");
        add(format!("lfs.{url}.standalonetransferagent"), &agent);
    }
    entries
}

/// Whether the checkout at `folder` has a repository of its own, and git leaves the places that are near for nothing in
/// it. Its `~` is that of the app.
pub(crate) fn has_near_repository(folder: &str) -> bool {
    let home = std::env::home_dir();
    let home = home.as_deref().and_then(Path::to_str);
    let (passed, cancel) = (Passed::default(), CancelToken::new());
    let mut check = Check::new(folder, home, NONE, &passed, &cancel);
    check.dot_git(trimmed(folder)).unwrap_or(false)
}

/// Adds config to the environment of a git, behind what is there and in front of its own `-c`. Not in
/// `GIT_CONFIG_COUNT`: Git for Windows starts a filter through a shell, which makes a path of its own of the value `/`.
pub(crate) fn add_config(env: &mut Vec<(OsString, OsString)>, config: &[(String, String)]) {
    if config.is_empty() {
        return;
    }
    let mut all = OsString::new();
    env.retain(|(name, value)| {
        let is_other = !is_variable(name, PARAMETERS);
        if !is_other {
            all.clone_from(value);
        }
        is_other
    });
    // As git does it.
    let quoted = |text: &str| text.replace('\'', r"'\''").replace('!', r"'\!'");
    for (key, value) in config {
        if !all.is_empty() {
            all.push(" ");
        }
        all.push(format!("'{}'='{}'", quoted(key), quoted(value)));
    }
    env.push((PARAMETERS.into(), all));
}

fn refused(file: &str, place: Option<&str>) -> GitError {
    GitError::RefusedPlace {
        file: redact::one_line(file),
        place: place.map(redact::one_line),
    }
}

/// The one form of a path, to compare it.
fn key(path: &str) -> String {
    paths::key(&paths::standardized(path, HOST), HOST)
}
