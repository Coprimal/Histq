//! What a git command opens beside its own repository, read from its arguments and its environment.

use std::borrow::Cow;
use std::ffi::OsString;

use super::super::cache::{is_variable, variable};
use super::{HOST, OF_COMMIT, SETTINGS, WITHOUT_REWRITES};
use crate::base::paths::is_absolute;

/// What stands in front of the verb and changes nothing here.
const GLOBAL: [&str; 4] = [
    "--icase-pathspecs",
    "--literal-pathspecs",
    "--no-optional-locks",
    "--no-pager",
];

/// The commands that open no repository nested in the worktree, each with the only options that count as known. `x=`
/// needs a value behind it, and so does `x*`. Seen with git 2.54 and every file it asks for, in repositories whose
/// config wants it to go into submodules. What stays out on purpose:
/// - `log -m` and the like: `log.diffMerges=remerge` merges again, and looks into a submodule for that,
/// - `ls-files -m`, `-o`, `-d` and `-k`, which look at the worktree,
/// - `merge-tree`, which looks into a submodule that both sides changed.
const READS: [(&str, &[&str]); 29] = [
    ("--exec-path", &[]),
    ("--version", &[]),
    (
        "blame",
        &[
            "--incremental",
            "--no-color-by-age",
            "--no-color-lines",
            "--no-textconv",
            "--porcelain",
            "-L*",
        ],
    ),
    (
        "cat-file",
        &["--batch-check", "--batch-check=", "-e", "-p", "-s", "-t"],
    ),
    ("check-ref-format", &["--branch"]),
    (
        "config",
        &[
            "--file",
            "--get",
            "--get-all",
            "--get-regexp",
            "--global",
            "--includes",
            "--list",
            "--local",
            "--name-only",
            "--no-includes",
            "--null",
            "--show-origin",
            "--show-scope",
            "--system",
            "--type=",
            "--worktree",
            "-f",
            "-l",
            "-z",
        ],
    ),
    // These need more than their options: see `is_diff_of_trees`.
    ("diff", DIFF),
    (
        "diff-index",
        &["--cached", "--ignore-submodules=", "--quiet"],
    ),
    ("diff-tree", DIFF),
    (
        "for-each-ref",
        &["--count=", "--format=", "--points-at", "--sort="],
    ),
    ("format-patch", DIFF),
    // Needs `--no-recurse-submodules`.
    (
        "grep",
        &[
            "--full-name",
            "--no-color",
            "--no-column",
            "--no-recurse-submodules",
            "--no-textconv",
            "--null",
            "-E",
            "-F",
            "-I",
            "-e",
            "-i",
            "-l",
            "-n",
        ],
    ),
    ("hash-object", &["--stdin", "-t"]),
    ("log", DIFF),
    (
        "ls-files",
        &[
            "--cached",
            "--full-name",
            "--stage",
            "--unmerged",
            "-c",
            "-s",
            "-u",
            "-z",
        ],
    ),
    // Needs `--get-url`, or it asks the remote.
    ("ls-remote", &["--get-url"]),
    (
        "ls-tree",
        &[
            "--full-name",
            "--full-tree",
            "--name-only",
            "-d",
            "-l",
            "-r",
            "-t",
            "-z",
        ],
    ),
    (
        "merge-base",
        &["--all", "--fork-point", "--is-ancestor", "-a"],
    ),
    ("remote", &["-v"]),
    ("remote get-url", &["--all", "--push"]),
    (
        "rev-list",
        &[
            "--all",
            "--count",
            "--exclude=",
            "--first-parent",
            "--ignore-missing",
            "--left-right",
            "--max-count=",
            "--no-walk",
            "--no-walk=",
            "--not",
            "--parents",
            "--stdin",
            "-n",
        ],
    ),
    (
        "rev-parse",
        &[
            "--absolute-git-dir",
            "--git-common-dir",
            "--git-dir",
            "--git-path",
            "--is-bare-repository",
            "--path-format=",
            "--quiet",
            "--short",
            "--show-cdup",
            "--show-prefix",
            "--show-toplevel",
            "--symbolic-full-name",
            "--verify",
            "-q",
        ],
    ),
    ("show", DIFF),
    ("show-ref", &["--quiet", "--verify", "-q"]),
    ("stash list", DIFF),
    ("symbolic-ref", &["--quiet", "--short", "-q"]),
    ("var", &[]),
    ("version", &[]),
    ("worktree list", &["--porcelain", "-z"]),
];

/// The options of the log and of what compares two commits. None takes a value from the next argument, which would look
/// like a commit.
const DIFF: &[&str] = &[
    "--all",
    "--binary",
    "--cached",
    "--date-order",
    "--date=",
    "--diff-merges=first-parent",
    "--dst-prefix=",
    "--encoding=",
    "--exclude=",
    "--first-parent",
    "--follow",
    "--format=",
    "--ignore-missing",
    "--ignore-submodules=",
    "--left-right",
    "--max-count=",
    "--name-only",
    "--name-status",
    "--no-attach",
    "--no-base",
    "--no-color",
    "--no-commit-id",
    "--no-cover-letter",
    "--no-diff-merges",
    "--no-ext-diff",
    "--no-follow",
    "--no-notes",
    "--no-relative",
    "--no-renames",
    "--no-show-signature",
    "--no-signature",
    "--no-signoff",
    "--no-textconv",
    "--no-thread",
    "--no-walk",
    "--no-walk=",
    "--numstat",
    "--quiet",
    "--raw",
    "--reverse",
    "--root",
    "--shortstat",
    "--src-prefix=",
    "--stdin",
    "--stdout",
    "--submodule=short",
    "--topo-order",
    "-1",
    "-G*",
    "-M",
    "-S*",
    "-U*",
    "-g",
    "-p",
    "-r",
    "-w",
    "-z",
];

/// The commands that open no git folder of a submodule by its name, each with its options as in `READS`. Seen with
/// git 2.36.6, in a repository whose config wants everything of git that goes into submodules. Not `merge`, `stash
/// apply` and what else merges: they open it when both sides changed the submodule. Not `commit`: with an editor and
/// `commit.verbose` it shows a diff.
const SHALLOW: [(&str, &[&str]); 4] = [
    ("add", &["-A"]),
    ("clean", &["-d", "-f", "-q"]),
    ("stash push", &["--message=", "-u"]),
    (
        "status",
        &[
            "--branch",
            "--ignore-submodules=",
            "--porcelain=",
            "--untracked-files=",
            "-z",
        ],
    ),
];

/// The commands that write no file of the worktree, each with its options as in `READS`: of git-lfs they start the
/// clean filter and `post-commit`, and neither asks for a URL. See `Parsed::cleaning` for the rest. What stays out
/// shows a diff, or may do so in an editor. Seen with git 2.54, and read in git-lfs 3.8.1.
const CLEANS: [(&str, &[&str]); 2] = [
    ("add", &["-A"]),
    (
        "commit",
        &[
            "--amend",
            "--file=",
            "--gpg-sign",
            "--no-edit",
            "--no-gpg-sign",
            // The standard input.
            "-",
            "-F",
            "-m",
        ],
    ),
];

/// The verbs that ask a remote, in git 2.54.
const CONTACTS: [&str; 15] = [
    "archive",
    "backfill",
    "clone",
    "fetch",
    "fetch-pack",
    "http-fetch",
    "http-push",
    "ls-remote",
    "maintenance",
    "pull",
    "push",
    "remote",
    "request-pull",
    "send-pack",
    "submodule",
];

/// Those that start no filter and none of the hooks of git-lfs, which are `pre-push`, `post-checkout`, `post-commit`
/// and `post-merge`. All but `config` show or change the URL of a remote, or go to one.
const NO_LFS: [&str; 4] = ["config", "fetch", "ls-remote", "remote"];

/// Those with which the user asks for one or more remotes.
const ASKS: [&str; 5] = ["clone", "fetch", "ls-remote", "pull", "push"];

/// The subcommands of `remote` that only change or show the config and the refs, but for `add --fetch`.
const NO_CONTACT: [&str; 6] = ["add", "get-url", "remove", "rename", "rm", "set-url"];

/// The remotes to which a git goes.
#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) enum Contact<'a> {
    Nobody,
    /// Only those of a partial clone, which any command asks for what is missing. The next ones do so too.
    Promisors,
    /// The name of a remote or a URL.
    One(&'a str),
    /// Only that of a `fetch` or `pull` without a name.
    Default,
    /// The command names none, or not clearly.
    Any,
    All,
}

/// What a git does with the remotes.
#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) struct Remotes<'a> {
    pub contact: Contact<'a>,
    /// Whether the user asked for it, and git may use files.
    pub is_asked: bool,
    /// Whether it ends in a `submodule update`; `Some(false)` when only the repository's `submodule.recurse` says so.
    pub updates: Option<bool>,
    /// Whether it is certainly a `submodule update`, which only reads the URL of a submodule in `.gitmodules` when none
    /// stands in the config.
    pub prefers_config: bool,
    /// Whether it takes the `pushurl` of a remote.
    pub pushes: bool,
}

/// Which remote git-lfs takes for a command.
#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) enum LfsRemote {
    /// Not clear, or none that may be a path.
    Unknown,
    /// See `Check::own`.
    OfRepository,
    /// The URL from which a `clone` clones.
    Cloned,
}

pub(super) struct Command<'a> {
    /// Whether no repository nested in the worktree is opened, for certain.
    pub is_own: bool,
    /// Whether no git before 2.54 opens the git folder of a submodule by its name, for certain.
    pub is_shallow: bool,
    pub remotes: Remotes<'a>,
    /// The same for the nested repositories.
    pub nested_remotes: Remotes<'static>,
    /// Whether it only goes to those when the repository's config says so.
    pub asks_config: bool,
    /// Whether it finds them in the index or by a `.gitmodules`. A `push` takes them from the commits that it sends.
    pub needs_module: bool,
    /// Whether it clones submodules that only a commit names which comes with it.
    pub brings_submodules: bool,
    /// The arguments that are, or could be, the name of a remote or a URL.
    pub names: Vec<&'a str>,
    /// The same for the URL of a new submodule.
    pub modules: Vec<&'a str>,
    /// Whether it starts a git in another worktree: `remove` runs `status` there.
    pub enters_worktrees: bool,
    /// The only one, when that is clear. Git also takes the end of a path.
    pub worktree: Option<&'a str>,
    pub lfs_remote: LfsRemote,
    /// Whether it starts no git-lfs, and shows or changes each URL that is written somewhere, or goes to one.
    pub keeps_urls: bool,
    /// The settings of one in `CLEANS`. A hook of the user gets them too, and may push to a remote that is a path.
    pub cleaning: Option<&'static [(&'static str, &'static str)]>,
}

impl<'a> Command<'a> {
    /// `args` in any encoding: what is no text is no known option, and no known remote. `obeys` says whether this git
    /// stops for `GIT_NO_LAZY_FETCH`.
    pub fn new(args: &'a [Cow<'a, str>], env: &[(OsString, OsString)], obeys: bool) -> Self {
        let parsed = Parsed::new(args);
        let is_own = parsed.is_own(env);
        let is_shallow = parsed.is_certain
            && match parsed.verb {
                "fetch" => parsed.recurses(env).is_none(),
                _ => parsed.known(&SHALLOW).is_some(),
            };
        let uses_files = variable(env, "GIT_ALLOW_PROTOCOL")
            .is_none_or(|allowed| allowed.split(':').any(|name| name == "file"));
        // Else git takes the URL for one that a repository brought along.
        let is_of_user = variable(env, "GIT_PROTOCOL_FROM_USER").is_none_or(|value| value == "1");
        let may_use_files = uses_files && is_of_user;
        let modules = parsed.modules();
        let is_asking = !parsed.may_be_other && ASKS.contains(&parsed.verb);
        let updates = parsed.updates(env);
        let prefers_config =
            parsed.is_certain && parsed.verb == "submodule" && updates == Some(true);
        let fetches_in_modules = updates == Some(true) && !parsed.options.contains(&"--no-fetch");

        let asks_nobody = obeys && variable(env, "GIT_NO_LAZY_FETCH") == Some("1");
        let promisors = if asks_nobody {
            Contact::Nobody
        } else {
            Contact::Promisors
        };
        let contact = match parsed.verb {
            _ if parsed.may_be_other => Contact::Any,
            "ls-remote" | "remote" if is_own => Contact::Nobody,
            "remote" if parsed.only_changes_remotes() => Contact::Nobody,
            "submodule" => promisors,
            verb if !CONTACTS.contains(&verb) => promisors,
            "fetch" | "pull" if parsed.options.contains(&"--all") => Contact::All,
            "fetch" | "pull" if parsed.has_no_name() => Contact::Default,
            _ => parsed.remote().map_or(Contact::Any, Contact::One),
        };
        // In doubt it is none that the user asked for.
        let is_clear = contact != Contact::Any || parsed.names.is_empty();
        let recurses = parsed.recurses(env);
        let nested_contact = match contact {
            _ if fetches_in_modules => Contact::Any,
            Contact::Nobody => Contact::Nobody,
            Contact::Promisors => promisors,
            _ if recurses.is_none() => promisors,
            // Git hands down no name, whatever it got itself. But a `push` does.
            _ if parsed.is_certain && matches!(parsed.verb, "fetch" | "pull") => Contact::Default,
            _ => Contact::Any,
        };
        let enters_worktrees = parsed.enters_worktrees();
        let worktree = parsed.names.get(1).filter(|path| is_absolute(path, HOST));
        let is_elsewhere = parsed.may_be_other || args.iter().any(|arg| arg == "-C");
        // What a `submodule` clones has another remote than this repository.
        let clones_modules =
            !modules.is_empty() || (fetches_in_modules && parsed.verb == "submodule");
        let lfs_remote = if is_elsewhere || !may_use_files || clones_modules {
            LfsRemote::Unknown
        } else if parsed.verb == "clone" {
            LfsRemote::Cloned
        } else {
            LfsRemote::OfRepository
        };
        let is_certain_verb = |verbs: &[&str]| !parsed.may_be_other && verbs.contains(&parsed.verb);
        let goes_nowhere = contact == Contact::Nobody && is_certain_verb(&NO_LFS);
        let keeps_urls = is_own
            || goes_nowhere
            || is_certain_verb(&["config"])
            || (may_use_files && is_certain_verb(&NO_LFS));
        let names = match contact {
            Contact::One(name) => vec![name],
            Contact::Any if is_asking || parsed.may_be_other => parsed.names.clone(),
            _ => Vec::new(),
        };
        Self {
            is_own,
            is_shallow,
            remotes: Remotes {
                contact,
                is_asked: (is_asking && is_clear || !modules.is_empty()) && may_use_files,
                updates,
                prefers_config,
                pushes: parsed.verb == "push",
            },
            nested_remotes: Remotes {
                contact: nested_contact,
                is_asked: false,
                updates: updates
                    .filter(|_| parsed.verb != "submodule" || parsed.is_told_to_recurse()),
                prefers_config,
                pushes: false,
            },
            asks_config: recurses == Some(false) && parsed.is_certain,
            needs_module: parsed.is_certain && matches!(parsed.verb, "fetch" | "pull"),
            brings_submodules: parsed.brings_submodules(),
            modules,
            enters_worktrees,
            worktree: worktree.copied().filter(|_| enters_worktrees),
            lfs_remote,
            keeps_urls,
            cleaning: parsed
                .cleaning(args)
                .filter(|_| may_use_files && !is_elsewhere),
            names,
        }
    }
}

struct Parsed<'a> {
    /// Whether nothing unknown stands in front of the verb.
    is_certain: bool,
    /// Whether it could be another one, because an option in front of it may have a value.
    may_be_other: bool,
    verb: &'a str,
    /// Up to `--` or `--end-of-options`.
    options: Vec<&'a str>,
    /// Up to `--`, without the options and the verb.
    names: Vec<&'a str>,
    /// Whether there is a `--`, so that no name is a path.
    has_end: bool,
    /// How many names stand in front of `--end-of-options`, for a remote also `--`; `None` without it.
    names_before: Option<usize>,
}

impl<'a> Parsed<'a> {
    fn new(args: &'a [Cow<'a, str>]) -> Self {
        let mut args = args.iter().map(|arg| &**arg);
        let mut is_certain = true;
        let mut may_be_other = false;
        let mut verb = "";
        while let Some(arg) = args.next() {
            if GLOBAL.contains(&arg) {
                continue;
            }
            let is_known = READS.iter().any(|(name, _)| *name == arg);
            if arg.starts_with('-') && !is_known {
                is_certain = false;
                if matches!(arg, "-c" | "-C") {
                    args.next();
                } else {
                    may_be_other = true;
                }
                continue;
            }
            verb = arg;
            break;
        }
        let mut parsed = Self {
            is_certain,
            may_be_other,
            verb,
            options: Vec::new(),
            names: Vec::new(),
            has_end: false,
            names_before: None,
        };
        for arg in args {
            match arg {
                "--" if !CONTACTS.contains(&verb) && verb != "worktree" => {
                    parsed.has_end = true;
                    break;
                }
                "--" | "--end-of-options" if parsed.names_before.is_none() => {
                    parsed.names_before = Some(parsed.names.len());
                }
                _ if arg.starts_with('-') && parsed.names_before.is_none() => {
                    parsed.options.push(arg);
                }
                _ => parsed.names.push(arg),
            }
        }
        parsed
    }

    /// The name of this command in `table`, when it has only the options that are known there.
    fn known(&self, table: &[(&'static str, &[&str])]) -> Option<&'static str> {
        let command = self
            .names
            .first()
            .map(|name| format!("{} {name}", self.verb));
        let find = |wanted: &str| table.iter().find(|(name, _)| *name == wanted);
        let whole = command.as_deref().and_then(find);
        let (name, known) = whole.or_else(|| find(self.verb))?;
        let is_known = |option: &&str| {
            known.iter().any(|known| {
                let value = known
                    .strip_suffix('*')
                    .map(|name| option.strip_prefix(name));
                match value {
                    Some(value) => value.is_some_and(|value| !value.is_empty()),
                    None if known.ends_with('=') => option.starts_with(known),
                    None => option == known,
                }
            })
        };
        self.options.iter().all(is_known).then_some(*name)
    }

    /// See `Command::cleaning`. Without a message a `commit` opens an editor.
    fn cleaning(&self, args: &[Cow<str>]) -> Option<&'static [(&'static str, &'static str)]> {
        if self.known(&CLEANS)? == "add" {
            return Some(&SETTINGS[..WITHOUT_REWRITES]);
        }
        let has_message = |option: &&str| {
            matches!(*option, "--no-edit" | "-F" | "-m") || option.starts_with("--file=")
        };
        // A `-c` beats the settings.
        let is_verbose = |arg: &Cow<str>| arg.to_ascii_lowercase().starts_with("commit.verbose");
        let is_quiet = self.options.iter().any(has_message) && !args.iter().any(is_verbose);
        is_quiet.then_some(&OF_COMMIT)
    }

    fn is_own(&self, env: &[(OsString, OsString)]) -> bool {
        let Some(name) = self.known(&READS) else {
            return false;
        };
        let has = |option| self.options.contains(&option);
        // Else the repository's config may ask for the commits or the changes of a submodule.
        let is_short = || {
            has("--submodule=short")
                || config_value(env, "diff.submodule").as_deref() == Some("short")
        };
        self.is_certain
            && match name {
                "remote" => self.names.is_empty(),
                "ls-remote" => has("--get-url"),
                "grep" => has("--no-recurse-submodules"),
                "diff-index" => has("--cached"),
                "diff" => is_short() && (has("--cached") || self.is_diff_of_trees()),
                "diff-tree" | "format-patch" | "log" | "show" | "stash list" => is_short(),
                _ => true,
            }
    }

    /// Whether a `diff` compares two commits. With one alone it looks at the worktree.
    fn is_diff_of_trees(&self) -> bool {
        self.has_end
            && match *self.names {
                // Not `:/a..b` or `HEAD^{/a..b}`, which are one.
                [range] => range.contains("..") && !range.contains([':', '{']),
                [_, _] => true,
                _ => false,
            }
    }

    /// See `Remotes::updates`. The other commands of `submodule` clone nothing, but for `add` what the user names.
    fn updates(&self, env: &[(OsString, OsString)]) -> Option<bool> {
        match self.verb {
            "submodule" => (self.names.first() == Some(&"update")).then_some(true),
            "pull" if self.is_told_to_recurse() => Some(true),
            "pull" if self.options.contains(&"--no-recurse-submodules") => None,
            "pull" => match config_value(env, "submodule.recurse").as_deref() {
                Some("false" | "no") => None,
                // What the parameters say is not read.
                value => Some(value.is_some() || has_parameters(env)),
            },
            _ => self.may_be_other.then_some(false),
        }
    }

    /// See `Command::modules`.
    fn modules(&self) -> Vec<&'a str> {
        match (self.verb, &*self.names, self.names_before) {
            ("submodule", ["add", ..], Some(at)) => {
                self.names.get(at).copied().into_iter().collect()
            }
            ("submodule", ["add", rest @ ..], None) => rest.into(),
            _ => Vec::new(),
        }
    }

    fn only_changes_remotes(&self) -> bool {
        let may_fetch = |option: &&str| {
            option.starts_with("--f") || (!option.starts_with("--") && option.contains('f'))
        };
        self.names
            .first()
            .is_some_and(|name| NO_CONTACT.contains(name))
            && !self.options.iter().any(may_fetch)
    }

    fn is_told_to_recurse(&self) -> bool {
        self.options
            .iter()
            .any(|option| option.starts_with("--rec"))
    }

    /// See `Command::brings_submodules`. Without the `init` a new one of a submodule is none that git clones.
    fn brings_submodules(&self) -> bool {
        let is_verb = |verb| self.verb == verb || (self.may_be_other && self.names.contains(&verb));
        let is_init = |option: &&str| matches!(*option, "-i" | "--init" | "--require-init");
        let inits = || self.options.iter().any(is_init);
        self.is_told_to_recurse() && (is_verb("clone") || (is_verb("submodule") && inits()))
    }

    /// Of a `worktree` command. The others only look whether the worktree is there, or write a new one.
    fn enters_worktrees(&self) -> bool {
        const OTHERS: [&str; 5] = ["add", "list", "lock", "prune", "unlock"];
        self.verb == "worktree" && !self.names.first().is_some_and(|name| OTHERS.contains(name))
    }

    /// The only remote that is asked, when that is clear.
    fn remote(&self) -> Option<&'a str> {
        let is_clear = self.is_certain && ASKS.contains(&self.verb) && self.names_before == Some(0);
        let name = self.names.first().copied();
        name.filter(|_| is_clear && !self.options.contains(&"--multiple"))
    }

    /// Whether a `fetch` or `pull` surely has none. An `--al` is an `--all` too.
    fn has_no_name(&self) -> bool {
        let mut options = self.options.iter();
        self.is_certain
            && self.names.is_empty()
            && !options.any(|option| option.starts_with("--al"))
    }

    /// Whether git may ask the remotes of the submodules too; `Some(false)` when only the repository's config says so.
    fn recurses(&self, env: &[(OsString, OsString)]) -> Option<bool> {
        let value = |key| {
            let value = config_value(env, key);
            value.map(|value| !matches!(&*value, "false" | "no"))
        };
        let has = |option| self.options.contains(&option);
        match self.verb {
            "clone" | "ls-remote" => None,
            "push" => {
                let is_told =
                    |option: &&str| option.starts_with("--rec") && !option.ends_with("=no");
                let is_off = has("--no-recurse-submodules") || self.is_told_to_recurse();
                let keys = [value("push.recurseSubmodules"), value("submodule.recurse")];
                if self.options.iter().any(is_told) {
                    Some(true)
                } else if is_off {
                    None
                } else if keys.contains(&Some(true)) || has_parameters(env) {
                    Some(true)
                } else {
                    // Else that of the environment beats the repository's.
                    (keys == [None, None]).then_some(false)
                }
            }
            _ => {
                let is_off = |key| value(key) == Some(false);
                // The end of a `pull` has a key of its own.
                let is_off = is_off("fetch.recurseSubmodules")
                    && (self.verb != "pull" || is_off("submodule.recurse"));
                let recurses =
                    !has("--no-recurse-submodules") && (!is_off || self.is_told_to_recurse());
                recurses.then_some(true)
            }
        }
    }
}

/// The value of `key` in the config that the environment brings along, which beats every file. `None` also when a
/// `-c` of another git stands there, which beats that.
fn config_value(env: &[(OsString, OsString)], key: &str) -> Option<String> {
    if has_parameters(env) {
        return None;
    }
    let count: usize = variable(env, "GIT_CONFIG_COUNT")?.parse().ok()?;
    let entries = env.iter().filter_map(|(name, value)| {
        let number: usize = name
            .to_str()?
            .strip_prefix("GIT_CONFIG_KEY_")?
            .parse()
            .ok()?;
        (number < count && value.to_str()?.eq_ignore_ascii_case(key)).then_some(number)
    });
    let value = variable(env, &format!("GIT_CONFIG_VALUE_{}", entries.max()?))?;
    Some(value.into())
}

/// Whether a `-c` of another git stands there.
fn has_parameters(env: &[(OsString, OsString)]) -> bool {
    env.iter()
        .any(|(name, _)| is_variable(name, "GIT_CONFIG_PARAMETERS"))
}
