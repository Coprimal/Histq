//! What a repository's config says about drivers, credential helpers and remotes. All of these gits only read config.
//!
//! These lists guard something, so they are complete or an error: what git wrote must be whole records.

use std::collections::{BTreeMap, BTreeSet};
use std::ffi::OsString;
use std::path::Path;
use std::str;
use std::time::Duration;

use serde::Serialize;

use crate::process::{CancelToken, GitCommand, GitError};

/// For a git without a timeout.
const TIMEOUT: Duration = Duration::from_secs(10);
/// `git config` ends with 1 when no key matches.
pub const NO_MATCH: [i32; 2] = [0, 1];

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum ListingError {
    Git(GitError),
    /// Git wrote something else than whole records, or a path or the name of a hook that is not UTF-8.
    Malformed,
    /// The name of a filter driver is not UTF-8. No variable can hold it, so nothing could turn the driver off.
    FilterDriverNotUtf8,
    DiffDriverNotUtf8,
    CredentialHelperNotUtf8,
    /// The repository's own config has these keys, with which a fetch that nobody clicked could give the user's
    /// credentials to somebody else.
    RepoSetsNetworkConfig {
        keys: Vec<String>,
    },
}

impl From<GitError> for ListingError {
    fn from(error: GitError) -> Self {
        Self::Git(error)
    }
}

/// Runs one git after the other.
pub struct Gits<'a> {
    /// Makes a command that has all but its arguments and the exit codes it may end with.
    pub new: &'a mut dyn FnMut() -> GitCommand,
    pub cancel: &'a CancelToken,
}

impl Gits<'_> {
    /// What git writes to stdout for `args`.
    pub fn run(&mut self, args: &[&str]) -> Result<Vec<u8>, ListingError> {
        self.run_allowing(args, &[0])
    }

    pub fn run_allowing(&mut self, args: &[&str], codes: &[i32]) -> Result<Vec<u8>, ListingError> {
        let mut git = self.command(args);
        git.allowed_exit_codes = codes.to_vec();
        Ok(git.run(self.cancel)?.stdout)
    }

    /// The git for `args`, to run elsewhere.
    pub fn command(&mut self, args: &[&str]) -> GitCommand {
        let mut git = (self.new)();
        git.args.extend(args.iter().map(OsString::from));
        // Never the caller's: a failure that counts as a success would look like an empty list.
        git.allowed_exit_codes = vec![0];
        git.timeout.get_or_insert(TIMEOUT);
        git
    }

    /// Runs `work` with gits in `folder`.
    pub fn inside<T>(&mut self, folder: &str, work: impl FnOnce(&mut Gits) -> T) -> T {
        let mut new = || {
            let mut git = (self.new)();
            git.cwd = Path::new(folder).into();
            git
        };
        work(&mut Gits {
            new: &mut new,
            cancel: self.cancel,
        })
    }
}

// MARK: - Records

/// The parts of `output`, each of which ends with `end`.
fn parts(output: &[u8], end: u8) -> Result<Vec<&[u8]>, ListingError> {
    if output.is_empty() {
        return Ok(Vec::new());
    }
    let whole = output.strip_suffix(&[end]).ok_or(ListingError::Malformed)?;
    Ok(whole.split(|&byte| byte == end).collect())
}

/// The records of a git that got `-z`.
pub fn records(output: &[u8]) -> Result<Vec<&[u8]>, ListingError> {
    parts(output, 0)
}

/// A record of `git config --show-scope`.
pub struct Scoped<'a> {
    /// Not the repository's own: its scopes are `local`, `worktree` and what git may add. Apple's git keeps its
    /// keychain helper in a file whose scope is `unknown`.
    pub is_users: bool,
    pub record: &'a [u8],
}

/// The records of a git that got `-z` and `--show-scope`.
pub fn scoped_records(output: &[u8]) -> Result<Vec<Scoped<'_>>, ListingError> {
    let records = records(output)?;
    let (pairs, rest) = records.as_chunks();
    if !rest.is_empty() {
        return Err(ListingError::Malformed);
    }
    let scoped = pairs.iter().map(|&[scope, record]| Scoped {
        is_users: matches!(scope, b"system" | b"global" | b"command" | b"unknown"),
        record,
    });
    Ok(scoped.collect())
}

/// The lines of git's output, also the empty ones.
pub fn lines(output: &[u8]) -> Result<Vec<&[u8]>, ListingError> {
    parts(output, b'\n')
}

/// The path that is all of git's output. It may have newlines of its own.
pub fn line(output: &[u8]) -> Result<String, ListingError> {
    let line = output.strip_suffix(b"\n").map(<[u8]>::to_vec);
    line.and_then(|line| String::from_utf8(line).ok())
        .ok_or(ListingError::Malformed)
}

/// The key and the value of a record; a key can stand there without one.
pub fn entry(record: &[u8]) -> (&[u8], Option<&[u8]>) {
    match record.iter().position(|&byte| byte == b'\n') {
        Some(at) => (&record[..at], Some(&record[at + 1..])),
        None => (record, None),
    }
}

/// The name in a `<section>.<name>.<variable>`; `section` with its dot. The name may have dots, and may be empty:
/// `* filter=` uses that driver. `diff.external` names none.
fn subsection<'a>(key: &'a [u8], section: &[u8]) -> Option<&'a [u8]> {
    let rest = key.strip_prefix(section)?;
    Some(&rest[..rest.iter().rposition(|&byte| byte == b'.')?])
}

fn text(bytes: &[u8]) -> String {
    String::from_utf8_lossy(bytes).into_owned()
}

// MARK: - Drivers

/// In the words of `Access::Read`.
#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
pub struct Drivers {
    pub filter_drivers: Vec<String>,
    pub diff_drivers: Vec<String>,
}

/// Lists the keys for `drivers`; the git may end with `NO_MATCH`.
pub const DRIVERS: [&str; 5] = [
    "config",
    "-z",
    "--name-only",
    "--get-regexp",
    r"^(filter|diff)\.",
];

/// The filter and diff drivers of every config that git reads there.
pub fn read_drivers(gits: &mut Gits) -> Result<Drivers, ListingError> {
    drivers(&records(&gits.run_allowing(&DRIVERS, &NO_MATCH)?)?)
}

/// The drivers that `keys` configure, one name for each key.
pub fn drivers(keys: &[&[u8]]) -> Result<Drivers, ListingError> {
    let names = |section: &[u8], error: ListingError| -> Result<Vec<String>, ListingError> {
        let names = keys.iter().filter_map(|key| subsection(key, section));
        names
            .map(|name| String::from_utf8(name.to_vec()).map_err(|_| error.clone()))
            .collect()
    };
    Ok(Drivers {
        filter_drivers: names(b"filter.", ListingError::FilterDriverNotUtf8)?,
        diff_drivers: names(b"diff.", ListingError::DiffDriverNotUtf8)?,
    })
}

// MARK: - The network

/// What the config says about the network, but for the remotes and their groups.
#[derive(Default)]
pub struct NetworkConfig {
    /// The user's own `credential.helper` and `credential.<url>.helper` entries in git's order, the empty ones too:
    /// they clear the list.
    pub helpers: Vec<(String, String)>,
    /// The names in the `hook.<name>.<variable>` keys of every config, once each.
    pub hooks: BTreeSet<Vec<u8>>,
    /// The keys that the repository's own config has, as git writes them.
    pub repo_keys: Vec<String>,
}

/// One listing of `credential.*`, `http.*`, `hook.*`, `remote.<name>.proxy` and the two rewrites of URLs. A `hook.*`
/// (from git 2.54 on) names a command that git runs whatever `core.hooksPath` says, and it would see the tokens.
pub fn network_config(gits: &mut Gits) -> Result<NetworkConfig, ListingError> {
    let pattern = r"^(credential\..*|http\..*|hook\..*|remote\..*\.proxy|url\..*\.(insteadof|pushinsteadof))$";
    let args = ["config", "-z", "--show-scope", "--get-regexp", pattern];
    let output = gits.run_allowing(&args, &NO_MATCH)?;
    let mut config = NetworkConfig::default();
    for Scoped { is_users, record } in scoped_records(&output)? {
        let (key, value) = entry(record);
        if let Some(name) = subsection(key, b"hook.") {
            config.hooks.insert(name.to_vec());
        }
        if !is_users {
            config.repo_keys.push(text(key));
            continue;
        }
        // Git fails at a helper without a value.
        if key.starts_with(b"credential.")
            && key.ends_with(b".helper")
            && let Some(value) = value
        {
            let [key, value] = [key, value].map(|part| String::from_utf8(part.to_vec()));
            let (Ok(key), Ok(value)) = (key, value) else {
                return Err(ListingError::CredentialHelperNotUtf8);
            };
            config.helpers.push((key, value));
        }
    }
    Ok(config)
}

/// What a fetch that nobody clicked adds to the config: the user's own credential helpers, and every hook of every
/// config turned off, since `core.hooksPath` only stops hook files. An error when the repository's config could send
/// the user's credentials elsewhere: its own helpers are cleared, and only ssh, https and git run whatever its rewrites
/// say, but nothing stops its proxy.
pub fn credential_helpers(gits: &mut Gits) -> Result<Vec<(String, String)>, ListingError> {
    let NetworkConfig {
        helpers: mut entries,
        hooks,
        repo_keys: mut keys,
    } = network_config(gits)?;
    keys.retain(|key| {
        let harmless = ["credential.", "url.", "hook."];
        !harmless.iter().any(|section| key.starts_with(section))
    });
    if !keys.is_empty() {
        return Err(ListingError::RepoSetsNetworkConfig { keys });
    }
    for name in hooks {
        let name = String::from_utf8(name).map_err(|_| ListingError::Malformed)?;
        entries.push((format!("hook.{name}.enabled"), "false".into()));
    }
    Ok(entries)
}

// MARK: - Submodules

/// What the config says about submodules. That is what an init, an add or somebody by hand wrote, not `.gitmodules`.
pub struct Submodules {
    /// Each with its name, in git's order.
    pub urls: Vec<(Vec<u8>, Vec<u8>)>,
    placed: BTreeSet<Vec<u8>>,
    /// Whether `extensions.submodulePathConfig` is there: then git places all of them so.
    has_extension: bool,
}

impl Submodules {
    pub fn read(gits: &mut Gits) -> Result<Self, ListingError> {
        let pattern = r"^(extensions\.submodulepathconfig|submodule\..*\.(url|gitdir))$";
        let output = gits.run_allowing(&["config", "-z", "--get-regexp", pattern], &NO_MATCH)?;
        let (mut urls, mut placed, mut has_extension) = (Vec::new(), BTreeSet::new(), false);
        for record in records(&output)? {
            let (key, value) = entry(record);
            let Some(name) = subsection(key, b"submodule.") else {
                has_extension = true;
                continue;
            };
            if key.ends_with(b".url") {
                urls.push((name.into(), value.unwrap_or_default().into()));
            } else {
                placed.insert(name.into());
            }
        }
        Ok(Self {
            urls,
            placed,
            has_extension,
        })
    }

    /// Whether the config says where the git folder of the submodule `name` is, so that it can be another one than
    /// `modules/<name>`. From 2.54 on git goes there.
    pub fn places(&self, name: &str) -> bool {
        self.has_extension || self.placed.contains(name.as_bytes())
    }
}

// MARK: - Remotes

/// The names of the remote groups of every config that git reads there, as git compares them with the name of a fetch:
/// `git fetch <name>` fetches the members of a group before it looks for a remote with that name.
pub fn remote_groups(gits: &mut Gits) -> Result<Vec<Vec<u8>>, ListingError> {
    let args = ["config", "-z", "--name-only", "--get-regexp", r"^remotes\."];
    let output = gits.run_allowing(&args, &NO_MATCH)?;
    let names = records(&output)?.into_iter();
    let names = names.filter_map(|key| key.strip_prefix(b"remotes."));
    Ok(names.map(<[u8]>::to_vec).collect())
}

/// The group to which a fetch of one of `names` would come back, or with `None` that of any name. Git starts a fetch
/// for each member of a group of two or more, which is such a group again when one has that name. The name of a smaller
/// group it takes for that of a remote.
pub fn remote_group_loop(
    gits: &mut Gits,
    names: Option<&[String]>,
) -> Result<Option<String>, ListingError> {
    let output = gits.run_allowing(&["config", "-z", "--get-regexp", r"^remotes\."], &NO_MATCH)?;
    let mut groups: BTreeMap<&[u8], Vec<&[u8]>> = BTreeMap::new();
    for record in records(&output)? {
        let (key, value) = entry(record);
        if let Some(name) = key.strip_prefix(b"remotes.") {
            let members = value
                .unwrap_or_default()
                .split(|byte| b" \t\n".contains(byte));
            let members = members.filter(|member| !member.is_empty());
            groups.entry(name).or_default().extend(members);
        }
    }
    groups.retain(|_, members| members.len() > 1);
    let starts: Vec<&[u8]> = match names {
        Some(names) => names.iter().map(String::as_bytes).collect(),
        None => groups.keys().copied().collect(),
    };
    let mut seen = BTreeSet::new();
    for start in starts {
        let start = [start];
        // The groups on the way, each with the members that are still to follow.
        let mut way = vec![(&b""[..], start.iter())];
        while let Some((_, members)) = way.last_mut() {
            let Some(&member) = members.next() else {
                way.pop();
                continue;
            };
            let Some(next) = groups.get(member) else {
                continue;
            };
            if way.iter().any(|(name, _)| *name == member) {
                return Ok(Some(text(member)));
            }
            if seen.insert(member) {
                way.push((member, next.iter()));
            }
        }
    }
    Ok(None)
}

pub fn remote_names(gits: &mut Gits) -> Result<Vec<String>, ListingError> {
    let output = gits.run(&["remote"])?;
    Ok(lines(&output)?.into_iter().map(text).collect())
}

/// Every URL that a fetch from `remote`, or a push to it, contacts: after the rewrites. An error for what is no remote.
pub fn remote_urls(
    gits: &mut Gits,
    remote: &str,
    is_push: bool,
) -> Result<Vec<String>, ListingError> {
    let mut args = vec!["remote", "get-url"];
    if is_push {
        args.push("--push");
    }
    args.extend(["--all", "--end-of-options", remote]);
    let output = gits.run(&args)?;
    Ok(lines(&output)?.into_iter().map(text).collect())
}

/// The remotes of `git fetch --all`, in the order of `git remote`: those that do not say otherwise.
pub fn fetch_all_remotes(gits: &mut Gits) -> Result<Vec<String>, ListingError> {
    let mut remotes = remote_names(gits)?;
    let pattern = r"^remote\..*\.(skipfetchall|skipdefaultupdate)$";
    let args = ["config", "-z", "--type=bool", "--get-regexp", pattern];
    let output = gits.run_allowing(&args, &NO_MATCH)?;
    // One setting with two names. The last one counts.
    let mut is_skipped = BTreeMap::new();
    for record in records(&output)? {
        let (key, value) = entry(record);
        if let Some(name) = subsection(key, b"remote.") {
            is_skipped.insert(text(name), value == Some(b"true"));
        }
    }
    remotes.retain(|remote| is_skipped.get(remote) != Some(&true));
    Ok(remotes)
}

/// Whether a push to `remote` goes where a fetch comes from.
pub fn pushes_where_it_fetches(gits: &mut Gits, remote: &str) -> Result<bool, ListingError> {
    let fetches: BTreeSet<_> = remote_urls(gits, remote, false)?.into_iter().collect();
    let pushes = remote_urls(gits, remote, true)?.into_iter().collect();
    Ok(fetches == pushes)
}
