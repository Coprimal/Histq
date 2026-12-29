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

use self::commands::{Command, Contact, Remotes};
use self::index::Passed;
use self::nested::{Nested, Work};
use self::repository::{ARGUMENTS, Check, INDEX};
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
/// Of a git that asks no remote.
const NONE: Remotes = Remotes {
    contact: Contact::Nobody,
    is_asked: false,
    updates: None,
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
        if self.rules != RULES {
            return Ok(());
        }
        let is_set = |name: &&&str| env.iter().any(|(other, _)| is_variable(other, name));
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
        check.arguments(&command.names, &command.modules)?;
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
        self.nested.check(&work, &self.passed, cancel)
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

/// Whether the checkout at `folder` has a repository of its own, and git leaves the places that are near for nothing in
/// it. Its `~` is that of the app.
pub(crate) fn has_near_repository(folder: &str) -> bool {
    let home = std::env::home_dir();
    let home = home.as_deref().and_then(Path::to_str);
    let (passed, cancel) = (Passed::default(), CancelToken::new());
    let mut check = Check::new(folder, home, NONE, &passed, &cancel);
    check.dot_git(trimmed(folder)).unwrap_or(false)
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
