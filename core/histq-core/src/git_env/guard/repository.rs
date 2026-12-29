//! What git reads to find and open one repository, and every place it leads to.

use std::collections::{HashMap, HashSet};
use std::fs;
use std::io::ErrorKind;
use std::path::{MAIN_SEPARATOR, MAIN_SEPARATOR_STR};
use std::time::SystemTime;

use super::commands::{Contact, Remotes};
use super::config::{
    GIT_FOLDER, OPTIONAL, PATHS, PATTERNS, PROXY_PATHS, URLS, Value, config_values,
};
use super::index::{self, Passed};
use super::{HOST, RULES, refused};
use crate::base::paths::{self, is_absolute, is_dot_git, is_separator, is_unc_or_device};
use crate::git_env::cache::{include_target, read_small, read_up_to};
use crate::git_env::signature::{
    EntryKind, Kind, connected_shares, entries, entry_kind, is_certain_name, is_null_device,
    is_remote_drive, kind_at, look, resolve,
};
use crate::process::{CancelToken, GitError};

/// Something that is near.
pub(super) struct Place {
    /// Without `.` and `..`, which are taken as written.
    pub path: String,
    pub kind: Kind,
    /// Whether a link is on the way.
    pub is_linked: bool,
}

/// The remote of the user from which git-lfs may copy, when that is a path; else it has nothing.
#[derive(Clone, Default)]
pub(super) struct OwnRemote {
    pub name: String,
    /// See `Check::kept`.
    pub kept: Vec<String>,
    /// Its URLs, each as git-lfs makes a `file://` URL of it, and encoded for a key and a shell.
    pub files: Vec<String>,
}

/// One check. It looks at nothing twice.
pub(super) struct Check<'a> {
    pub folder: &'a str,
    home: Option<&'a str>,
    cancel: &'a CancelToken,
    passed: &'a Passed,
    /// Which index git reads instead of the one in the git folder.
    pub index: Option<&'a str>,
    kinds: HashMap<String, EntryKind>,
    /// The shares of the drives that the user connected, once a place on a share asked for them.
    shares: Option<Vec<(char, String)>>,
    /// Whether the last place that is not near is one that this user may not even look at.
    is_denied: bool,
    remotes: Remotes<'a>,
    /// Every `url.<base>.insteadOf` and `pushInsteadOf` of the last config: the base, what it replaces, and whether
    /// only for a push.
    rewrites: Vec<(String, String, bool)>,
    /// The remotes of the last config that have a URL, each with those.
    known: HashMap<String, Vec<String>>,
    /// The URLs from which a relative one of a submodule can start. Empty when that is not clear.
    bases: Vec<String>,
    /// The worktrees that the last config names, behind the one where it was found.
    tops: Vec<String>,
    /// Whether something says more about remotes than the config that git reads for certain. Then none of it allows
    /// anything.
    is_careful: bool,
    /// The folders whose content came with the repository.
    pub own_folders: Vec<String>,
    /// Whether the repository is not the one in which the command starts.
    pub is_nested: bool,
    /// The servers that nested remotes may name, because the user goes there with the same command.
    pub servers: Vec<String>,
    /// Those to which the user goes with this one, as they are written.
    pub asked_servers: Vec<String>,
    /// Whether nested remotes may be a path, because the user goes to one with the same command.
    pub allows_paths: bool,
    /// The paths that passed for it, each with the error for when it is not theirs.
    pub paths: Vec<(String, GitError)>,
    /// Whether the user goes to one with this one.
    pub asks_path: bool,
    /// The remote that git-lfs takes for the last repository, as long as no `.lfsconfig` says something else.
    pub own: OwnRemote,
    /// How the URLs start to which the user goes and that git must take as they are, although they start with a
    /// separator.
    pub kept: Vec<String>,
    /// Whether a merge may have stashed something, which the commit at its end puts back.
    pub has_autostash: bool,
    /// Whether the command adds a submodule.
    pub adds_module: bool,
    /// Whether the command goes on to the remotes of submodules.
    pub recurses: bool,
    /// When it does: whether the repository may have a submodule.
    pub has_modules: bool,
    /// Whether the config may want a `push` to do so.
    pub has_recursion: bool,
    /// Why git must not go to a remote that is not the default one, and to which it only goes by the URL.
    pub doubt: Option<GitError>,
    /// Whether the URL of a submodule may lead elsewhere than to the network.
    pub has_unclear_modules: bool,
    /// Whether the command ends in a `submodule update` here.
    pub updates: bool,
    /// The repositories of the last alternates.
    alternates: Vec<String>,
    /// Where the repository of `repository` has its files.
    pub work_trees: Vec<String>,
    /// Each folder that was checked and is certainly a git folder.
    pub git_folders: Vec<String>,
    /// Where the git folders of submodules can be, also of those that have no checkout.
    pub modules: Vec<String>,
    /// The linked worktrees.
    pub linked: Vec<String>,
    /// The other repositories in which git starts another git, and whether that one looks at all that is in them.
    pub others: Vec<(String, bool)>,
}

impl<'a> Check<'a> {
    pub fn new(
        folder: &'a str,
        home: Option<&'a str>,
        remotes: Remotes<'a>,
        passed: &'a Passed,
        cancel: &'a CancelToken,
    ) -> Self {
        Self {
            folder,
            home: home.filter(|home| is_absolute(home, HOST)),
            cancel,
            passed,
            index: None,
            kinds: HashMap::new(),
            shares: None,
            is_denied: false,
            remotes,
            rewrites: Vec::new(),
            known: HashMap::new(),
            bases: Vec::new(),
            tops: Vec::new(),
            is_careful: false,
            own_folders: Vec::new(),
            is_nested: false,
            servers: Vec::new(),
            asked_servers: Vec::new(),
            allows_paths: false,
            paths: Vec::new(),
            asks_path: false,
            own: OwnRemote::default(),
            kept: Vec::new(),
            has_autostash: false,
            adds_module: false,
            recurses: false,
            has_modules: false,
            has_recursion: false,
            doubt: None,
            has_unclear_modules: false,
            updates: false,
            alternates: Vec::new(),
            work_trees: Vec::new(),
            git_folders: Vec::new(),
            modules: Vec::new(),
            linked: Vec::new(),
            others: Vec::new(),
        }
    }

    // MARK: - The repository

    /// Looks for it from the folder upwards, as git does. What is not certainly a repository is checked, and the search
    /// goes on above it: git may do so too.
    pub fn repository(&mut self) -> Result<(), GitError> {
        let mut folder = trimmed(self.folder).to_owned();
        while !self.repository_at(&folder)? {
            let (_, rest) = paths::root(&folder, RULES);
            match folder.rfind(|c| is_separator(c, HOST)) {
                Some(end) if !rest.is_empty() => folder.truncate(end),
                _ => break,
            }
        }
        Ok(())
    }

    /// Whether there is certainly one in `folder`.
    pub fn repository_at(&mut self, folder: &str) -> Result<bool, GitError> {
        let is_found = self.dot_git(folder)?;
        if self.has_dot_git(folder)? {
            self.work_trees.push(folder.into());
        }
        Ok(is_found || self.git_folder(folder, folder)?)
    }

    pub fn has_dot_git(&mut self, folder: &str) -> Result<bool, GitError> {
        Ok(self.entry(&joined(folder, ".git"))?.kind != Kind::Missing)
    }

    /// Whether the `.git` of `folder` is certainly a repository.
    pub fn dot_git(&mut self, folder: &str) -> Result<bool, GitError> {
        let git = joined(folder, ".git");
        match self.entry(&git)?.kind {
            Kind::Folder => self.git_folder(&git, folder),
            Kind::File => {
                // Any other text leads nowhere, and git says so.
                let content = self.read(&git)?.unwrap_or_default();
                if !content.starts_with(GITDIR.as_bytes()) {
                    return Ok(false);
                }
                let named = self.named_in(&git, GITDIR)?;
                Ok(named.kind == Kind::Folder && self.git_folder(&named.path, folder)?)
            }
            Kind::Missing | Kind::NullDevice => Ok(false),
        }
    }

    /// Whether `git` is certainly a git folder; `top` is the worktree it was found in. Of its entries, those of the
    /// common folder and those of `objects`, `refs`, `reftable`, `info`, `logs`, `objects/info` and `objects/pack`,
    /// none may be a link that leads far.
    pub fn git_folder(&mut self, git: &str, top: &str) -> Result<bool, GitError> {
        if !self.has_head(git)? {
            return Ok(false);
        }
        let common_file = joined(git, "commondir");
        let common = if self.entry(&common_file)?.kind == Kind::Missing {
            git.to_owned()
        } else {
            let content = self.read(&common_file)?.unwrap_or_default();
            let text = path_in(&common_file, &content, "")?;
            let mut places = self.readings(&common_file, text)?;
            places.dedup_by_key(|place| {
                let real = resolve(&place.path).map(|(real, _)| paths::key(&real, RULES));
                (place.kind == Kind::Folder).then_some(real)
            });
            let Some(named) = places.pop().filter(|_| places.is_empty()) else {
                return Err(refused(&common_file, Some(text)));
            };
            if named.kind != Kind::Folder {
                return Ok(false);
            }
            named.path
        };
        for needed in ["objects", "refs"] {
            if self.entry(&joined(&common, needed))?.kind == Kind::Missing {
                return Ok(false);
            }
        }

        let mut folders = vec![git];
        if common != git {
            folders.push(&common);
        }
        for folder in folders {
            self.entries(folder)?;
            for name in ["refs", "reftable", "info", "logs"] {
                self.entries(&joined(folder, name))?;
            }
        }
        self.objects(joined(&common, "objects"))?;
        let worktrees = joined(&common, "worktrees");
        for name in self.entries(&worktrees)? {
            let file = joined(&joined(&worktrees, &name), "gitdir");
            if self.entry(&file)?.kind == Kind::File {
                self.worktree(&file)?;
            }
        }
        let config = self.config(git, &common, top)?;
        let above = [git, &common].map(|folder| above_dot_git(folder).to_owned());
        self.own_folders.extend(above);
        self.own_folders.extend(self.tops.iter().cloned());
        let modules = joined(git, "modules");
        self.has_modules |= self.recurses && self.may_have_modules(&modules, &config.found)?;
        let has_submodule = self.names(git, top, config.hash)?;
        self.has_modules |= has_submodule;
        if self.updates {
            self.submodules(&config.found, has_submodule)?;
            // Of a commit that only comes with the command, the URLs are not known.
            let contact = self.remotes.contact;
            let is_here = matches!(contact, Contact::Nobody | Contact::Promisors);
            if self.is_nested || !is_here {
                has_only_known_urls(&config.found)?;
            }
        }
        if self.recurses && self.has_modules {
            self.has_unclear_modules |= self.submodules(&config.found, true).is_err();
        }
        self.modules.push(modules);
        // With another format it is no file.
        let is_other = |(_, value): &(String, Value)| value.name == "extensions.refstorage";
        self.has_autostash = config.found.iter().any(is_other)
            || self.entry(&joined(git, "MERGE_AUTOSTASH"))?.kind != Kind::Missing;

        let file = joined(git, "HEAD");
        let head = self.read(&file)?.unwrap_or_default();
        let is_right = |head: &[u8]| {
            let is_branch = head.strip_prefix(b"ref:").is_some_and(|branch| {
                let spaces = branch.iter().take_while(|byte| b" \t\n\r".contains(byte));
                branch[spaces.count()..].starts_with(b"refs/")
            });
            is_branch || (head.len() >= 40 && head[..40].iter().all(u8::is_ascii_hexdigit))
        };
        let is_found = is_right(&head);
        // Git reads no more than this, and of a link only where it leads. How it does that on Windows is not known.
        let is_same = is_found == is_right(&head[..head.len().min(255)]);
        if !is_same || matches!(self.kind(&file), EntryKind::Link { .. }) {
            return Err(refused(&file, None));
        }
        if is_found {
            self.git_folders.push(git.to_owned());
        }
        Ok(is_found)
    }

    /// Of an old repository it is a link to a branch, which need not be there.
    fn has_head(&mut self, git: &str) -> Result<bool, GitError> {
        let head = self.entry(&joined(git, "HEAD"))?;
        Ok(head.kind != Kind::Missing || head.is_linked)
    }

    /// The place of a linked worktree, as `file` in its git folder names it. Git only looks whether it is still there.
    fn worktree(&mut self, file: &str) -> Result<(), GitError> {
        // A crash can leave it like this, and it names nothing.
        let content = self.read(file)?.unwrap_or_default();
        if content.iter().all(|byte| b"\n\r\0".contains(byte)) {
            return Ok(());
        }
        let text = path_in(file, &content, "")?;
        let is_up = |name| name == "..";
        if !text.split(|c| is_separator(c, RULES)).any(is_up) {
            // Near, whatever stands there. A look could wait long for a server that is away.
            let (root, _) = paths::root(text, RULES);
            let is_on_share = is_unc_or_device(text, RULES);
            if is_remote_drive(&root) || (is_on_share && self.connected(text).is_some()) {
                self.linked.push(without_dot_git(text).into());
                return Ok(());
            }
        }
        self.is_denied = false;
        match self.readings(file, text) {
            // That of another user, where git cannot look either.
            Err(GitError::RefusedPlace { .. }) if self.is_denied => Ok(()),
            Err(error) => Err(error),
            Ok(places) => {
                let places = places.iter().filter(|place| place.kind != Kind::Missing);
                self.linked
                    .extend(places.map(|place| without_dot_git(&place.path).into()));
                Ok(())
            }
        }
    }

    /// An `objects` folder and all that it borrows from.
    fn objects(&mut self, folder: String) -> Result<(), GitError> {
        let mut seen = HashSet::new();
        let mut pending = vec![folder];
        self.alternates.clear();
        while let Some(folder) = pending.pop() {
            if !seen.insert(paths::key(&folder, RULES)) {
                continue;
            }
            let info = joined(&folder, "info");
            for folder in [&folder, &info, &joined(&folder, "pack")] {
                self.entries(folder)?;
            }
            let file = joined(&info, "alternates");
            let content = self.read(&file)?.unwrap_or_default();
            for line in content.split(|&byte| byte == b'\n') {
                let line = str::from_utf8(line).map_err(|_| refused(&file, None))?;
                // No name on Windows ends with it.
                let line = line.trim_end_matches('\r');
                if line.is_empty() || line.starts_with('#') {
                    continue;
                }
                // Git reads escapes in quotes, and never writes them here.
                if line.starts_with('"') {
                    return Err(refused(&file, Some(line)));
                }
                let place = self.named(&file, line, &folder, None)?;
                if place.kind != Kind::Folder {
                    continue;
                }
                let real = place.is_linked.then(|| resolve(&place.path)).flatten();
                let real = real.map_or_else(|| place.path.clone(), |(real, _)| real);
                let parent = folder_of(&real);
                if joined(parent, "objects").eq_ignore_ascii_case(&real) {
                    self.alternates.push(parent.into());
                }
                pending.push(place.path);
            }
        }
        Ok(())
    }

    // MARK: - The names in the index

    /// The files in which git keeps paths of the worktree. `hash` is the length of a hash. See `index` for the answer.
    fn names(&mut self, git: &str, top: &str, hash: usize) -> Result<bool, GitError> {
        // What `rerere` still has to look at.
        let file = joined(git, "MERGE_RR");
        let content = self.read(&file)?.unwrap_or_default();
        index::read_conflicts(&content, hash).map_err(|name| refused(&file, name.as_deref()))?;
        let Some(file) = self.index else {
            return self.index(&joined(git, "index"), git, hash);
        };
        // Git starts from the top, and nobody else has a relative one.
        let place = self.named(INDEX, file, top, None)?;
        Ok(place.kind != Kind::Missing && self.index(&place.path, git, hash)?)
    }

    /// Whether there may be a submodule in it, which is only told when a command needs it.
    fn index(&mut self, file: &str, git: &str, hash: usize) -> Result<bool, GitError> {
        let is_asked = self.updates || (self.recurses && !self.has_modules);
        let has_passed = !is_asked && self.passed.has(file, hash);
        if self.entry(file)?.kind == Kind::Missing || has_passed {
            return Ok(false);
        }
        let start = SystemTime::now();
        let mut files = vec![(file.to_owned(), look(file))];
        let (shared, mut has_submodule) = self.read_index(file, hash)?;
        if let Some(end) = shared {
            let name = format!("sharedindex.{end}");
            let mut shared = joined(git, &name);
            if self.entry(&shared)?.kind == Kind::Missing {
                shared = joined(folder_of(file), &name);
                // Git looks for the first one again.
                files[0].1 = None;
            }
            files.push((shared.clone(), look(&shared)));
            // Only the first index can have one.
            has_submodule |= self.read_index(&shared, hash)?.1;
        }
        self.passed.add(hash, files, start);
        Ok(has_submodule)
    }

    fn read_index(&mut self, file: &str, hash: usize) -> Result<(Option<String>, bool), GitError> {
        // One of two million files, and four times that.
        const LIMIT: u64 = 1 << 30;
        let content = match self.entry(file)?.kind {
            Kind::Missing | Kind::NullDevice => return Ok((None, false)),
            Kind::File => read_up_to(LIMIT, file),
            Kind::Folder => None,
        };
        let content = content.ok_or_else(|| refused(file, None))?;
        index::read(&content, hash).map_err(|name| refused(file, name.as_deref()))
    }

    // MARK: - The config

    fn config(&mut self, git: &str, common: &str, top: &str) -> Result<Config, GitError> {
        let mut seen = HashSet::new();
        // Each with whether git reads it for certain. The last one is the first, and says so of the other.
        let (own, own_tree) = (joined(common, "config"), joined(git, "config.worktree"));
        let mut pending = vec![(own_tree.clone(), false), (own.clone(), true)];
        let mut found = Vec::new();
        while let Some((file, mut is_certain)) = pending.pop() {
            if !seen.insert(paths::key(&file, RULES)) {
                continue;
            }
            // For what a git before 2.42 does in a submodule by itself, that of the opened repository counts.
            is_certain |= file == own_tree && !self.is_nested && has_worktree_config(&own, &found);
            let Some(content) = self.read(&file)? else {
                continue;
            };
            let values = config_values(&content).ok_or_else(|| refused(&file, None))?;
            for mut value in values {
                // Git may see another name than this one, when it is no text.
                let is_whole = !value.subsection.contains(char::REPLACEMENT_CHARACTER);
                value.is_certain = is_certain && is_whole;
                if !matches!(&*value.name, "include.path" | "includeif.path") {
                    found.push((file.clone(), value));
                    continue;
                }
                // Whatever its condition says.
                let path = value.path(&file)?;
                let is_plain = value.name == "include.path"
                    && !value.has_subsection
                    && !path.starts_with(['~', '%', ':']);
                let path = path.strip_prefix(OPTIONAL).unwrap_or(path);
                if path.is_empty() || is_null_device(path, RULES) {
                    continue;
                }
                let place = self.named(&file, path, folder_of(&file), self.home)?;
                if place.kind == Kind::File {
                    pending.push((place.path, is_certain && is_plain));
                }
            }
        }

        // Where git starts from for a relative path.
        let mut work_trees = vec![top.to_owned()];
        let mut tops = work_trees.clone();
        if trimmed(self.folder) != top {
            tops.push(trimmed(self.folder).into());
        }
        let is_work_tree = |(_, value): &&(String, Value)| value.name == "core.worktree";
        for (count, (file, value)) in found.iter().filter(is_work_tree).enumerate() {
            let path = value.path(file)?;
            // Only as git itself writes it: one, on a drive or relative, and nothing behind it.
            let is_rooted = path.starts_with(|c| is_separator(c, RULES));
            let is_on_share = is_unc_or_device(path, RULES);
            if count == 4 || value.has_comment || (is_rooted && !is_on_share) {
                return Err(refused(file, Some(path)));
            }
            for place in self.readings(file, path)? {
                if place.kind == Kind::Folder {
                    self.work_trees.push(place.path.clone());
                    work_trees.push(place.path.clone());
                    tops.push(place.path);
                }
            }
        }
        // The only file with a fixed name in a worktree that git opens through a link. Before it opens a
        // `.gitattributes`, `.gitignore` or `.mailmap` it looks whether that is one, also on Windows.
        for work_tree in &work_trees {
            self.entry(&joined(work_tree, MODULES))?;
        }
        self.rewrites.clear();
        for (file, value) in &found {
            let name = &*value.name;
            if PATHS.contains(&name) || PROXY_PATHS.contains(&name) {
                let folders = match name {
                    "extensions.refstorage" => vec![git.to_owned(), common.to_owned()],
                    _ => tops.clone(),
                };
                self.path_value(file, name, value.path(file)?, &folders)?;
            } else if !URLS.contains(&name) && !PATTERNS.contains(&name) {
                self.other_value(file, &String::from_utf8_lossy(&value.bytes))?;
            }
            if matches!(name, "url.insteadof" | "url.pushinsteadof") {
                let replaced = value.path(file)?.into();
                // The base was no text.
                if value.subsection.contains(char::REPLACEMENT_CHARACTER) {
                    return Err(refused(file, None));
                }
                let is_push = name == "url.pushinsteadof";
                self.rewrites
                    .push((value.subsection.clone(), replaced, is_push));
            }
        }
        self.tops = work_trees;
        let has = |key: &str| found.iter().any(|(_, value)| value.name == key);
        let recurses = has("submodule.recurse");
        self.updates = (self.remotes.updates).is_some_and(|own| own || recurses);
        self.has_recursion |= recurses || has("push.recursesubmodules");

        // Git writes one, and reads it only in this file.
        let formats: Vec<_> = (found.iter())
            .filter(|(_, value)| value.name == "extensions.objectformat")
            .collect();
        let hash = match *formats {
            [] => 20,
            [(file, value)] if *file == own && !value.has_subsection => {
                let is_long = value.bytes == b"sha256";
                if is_long && !has_version(&own, &found, &[b"1"]) {
                    return Err(refused(file, None));
                }
                if is_long { 32 } else { 20 }
            }
            [(file, _), ..] => return Err(refused(file, None)),
        };
        self.remotes(git, common, hash, &found)?;
        self.own = self.own_remote(git, common, hash, &found);
        Ok(Config { hash, found })
    }

    /// The places that `text` in `file` of a git folder can name. Git goes into the git folder before it follows a
    /// relative path, but the git of Windows may only think so: behind a link that is another place.
    fn readings(&mut self, file: &str, text: &str) -> Result<Vec<Place>, GitError> {
        let folder = folder_of(file);
        if is_absolute(text, HOST) || !self.entry(folder)?.is_linked {
            return Ok(vec![self.named(file, text, folder, None)?]);
        }
        let (real, _) = resolve(folder).ok_or_else(|| refused(file, Some(text)))?;
        let written = paths::standardized(&joined(folder, text), HOST);
        let written = self
            .look(&written)?
            .ok_or_else(|| refused(file, Some(text)))?;
        Ok(vec![written, self.named(file, text, &real, None)?])
    }

    /// The value of one of `PATHS`, which starts from one of `folders` when it is relative.
    fn path_value(
        &mut self,
        file: &str,
        name: &str,
        value: &str,
        folders: &[String],
    ) -> Result<(), GitError> {
        let mut path = value.strip_prefix(OPTIONAL).unwrap_or(value);
        match name {
            // The key itself.
            "user.signingkey" if path.starts_with("key::") || path.starts_with("ssh-") => {
                return Ok(());
            }
            "fetch.bundleuri" | "bundle.uri" => match path.strip_prefix("file://") {
                Some(local) => path = local,
                None if path.contains("://") => return Ok(()),
                None => {}
            },
            // Else it is only the name of a format.
            "extensions.refstorage" => match path.split_once("://") {
                Some((_, local)) => path = local,
                None => return self.other_value(file, value),
            },
            _ => {}
        }
        if let Some(rest) = path.strip_prefix(GIT_FOLDER) {
            // Behind it git also takes a path that is absolute.
            let is_separator = |c| is_separator(c, RULES);
            if rest.starts_with(is_separator) || rest.contains(':') {
                path = rest;
            } else if rest.split(is_separator).any(|name| name == "..") {
                return Err(refused(file, Some(value)));
            } else {
                return Ok(());
            }
        }
        if path.is_empty() || is_null_device(path, RULES) {
            return Ok(());
        }
        for folder in folders {
            let place = self.named(file, path, folder, self.home)?;
            // Any folder may stand there, also a large one.
            if name == "submodule.gitdir"
                && place.kind == Kind::Folder
                && self.has_head(&place.path)?
            {
                self.modules.push(place.path);
            }
        }
        Ok(())
    }

    /// The value of any other key, which only must not start with the path of a server.
    fn other_value(&mut self, file: &str, value: &str) -> Result<(), GitError> {
        let mut path = value;
        for prefix in [OPTIONAL, GIT_FOLDER, "file://"] {
            path = path.strip_prefix(prefix).unwrap_or(path);
        }
        // `//` alone can start a comment.
        let server = path.trim_start_matches(|c| is_separator(c, RULES));
        let is_server = !server.is_empty() && !server.starts_with(char::is_whitespace);
        if is_server && is_unc_or_device(path, RULES) && self.look(path)?.is_none() {
            return Err(refused(file, Some(value)));
        }
        Ok(())
    }

    // MARK: - Remotes

    /// The remotes to which git may go here. What the user asked for is their choice. Else only a URL that leads to the
    /// network for certain is fine, and nothing is looked at.
    fn remotes(
        &mut self,
        git: &str,
        common: &str,
        hash: usize,
        found: &[(String, Value)],
    ) -> Result<(), GitError> {
        let is_asked = self.remotes.is_asked;
        let is_doubtful = |(_, value): &(String, Value)| {
            // Also `remotes`.
            let mut sections = ["branch", "remote", "submodule", "url"].iter();
            !value.is_certain && sections.any(|section| value.name.starts_with(section))
        };
        // Where git kept them before it had a config for them. It reads each in a way of its own.
        let mut old = Vec::new();
        for (folder, start) in [("remotes", "URL:"), ("branches", "")] {
            let folder = joined(common, folder);
            for name in self.entries(&folder)? {
                let file = joined(&folder, &name);
                if self.entry(&file)?.kind == Kind::File {
                    old.push((file, name, start));
                }
            }
        }
        self.kept.clear();
        self.is_careful = !old.is_empty() || found.iter().any(is_doubtful);
        let goes_to_all = |(_, value): &(String, Value)| value.name == "fetch.all";
        let contact = match self.remotes.contact {
            // Then a `fetch` without a name goes to all, or it is not clear to which.
            Contact::Default if self.is_careful || found.iter().any(goes_to_all) => Contact::Any,
            contact => contact,
        };
        // Each with its file and its remote, and whether it is only for a push.
        let mut urls: Vec<(String, String, String, bool)> = Vec::new();
        // To what else git goes, by the name of a remote or a URL, and whether the user asked for that.
        let mut names: Vec<(&String, String, bool)> = Vec::new();
        self.known.clear();
        for (file, value) in found {
            // What is no text leads nowhere for certain.
            let text = String::from_utf8_lossy(&value.bytes);
            let own = &value.subsection;
            match &*value.name {
                "remote.url" => {
                    let known = self.known.entry(own.clone()).or_default();
                    known.push(text.clone().into());
                    urls.push((file.clone(), own.clone(), text.into(), false));
                }
                "remote.pushurl" => urls.push((file.clone(), own.clone(), text.into(), true)),
                // One of them is enough.
                "remote.promisor" | "remote.partialclonefilter" => {
                    names.push((file, own.clone(), false))
                }
                "extensions.partialclone" => names.push((file, text.into(), false)),
                "branch.remote" | "branch.pushremote" | "remote.pushdefault"
                    if matches!(contact, Contact::Any | Contact::All) =>
                {
                    names.push((file, text.into(), is_asked));
                }
                // Git takes the name of a group for that of a remote, and goes to all that are in it.
                name if name.starts_with("remotes.") => {
                    let is_meant = match contact {
                        Contact::Nobody | Contact::Promisors | Contact::Default => false,
                        Contact::One(one) => is_group(value, one),
                        // The user named none.
                        Contact::Any => !is_asked,
                        Contact::All => true,
                    };
                    let words = text.split_ascii_whitespace().filter(|_| is_meant);
                    names.extend(words.map(|word| (file, word.into(), false)));
                }
                _ => {}
            }
        }

        // Git takes no remote with such a name, and newer versions take an empty URL for the end of all before it. For
        // the base of a relative URL it only looks for the key.
        let configured = self.known.clone();
        let is_careful = self.is_careful;
        self.known.retain(|name, urls| {
            let is_name = name.chars().next().is_some_and(|first| first != '/');
            !is_careful && is_name && !urls.iter().any(String::is_empty)
        });

        // The default remote is that of the branch, else `origin`, and for git from 2.37 on the only one.
        let needs_default = !matches!(contact, Contact::Nobody | Contact::Promisors)
            || self.adds_module
            || self.remotes.updates.is_some();
        let branch = if needs_default {
            self.branch(git, common, hash, found)?
        } else {
            None
        };
        let is_checked_out = |value: &Value| {
            let name = &value.subsection;
            !name.is_empty() && branch.as_ref().is_none_or(|branch| branch == name)
        };
        let own = found.iter();
        let own = own.filter(|(_, value)| value.name == "branch.remote" && is_checked_out(value));
        let own: Vec<_> = own
            .map(|(file, value)| (file, String::from_utf8_lossy(&value.bytes).into_owned()))
            .collect();
        let is_own = branch.is_some() && !own.is_empty();
        if contact == Contact::Default {
            names.extend(
                own.iter()
                    .map(|(file, name)| (*file, name.clone(), is_asked)),
            );
        }
        // Without an `origin` it can be any: git also counts those that have no URL here.
        let has_origin = self.known.contains_key("origin");
        // There the relative URL of a submodule starts. Git takes the folder for a remote without a URL.
        let bases = own.iter().map(|(_, name)| &**name);
        let bases = bases.chain((!is_own).then_some("origin"));
        let bases: Option<Vec<_>> = bases.map(|name| configured.get(name).cloned()).collect();
        self.bases = bases.unwrap_or_default().concat();

        let is_quiet = self.remotes.updates.is_none() && names.is_empty();
        if contact == Contact::Nobody || (contact == Contact::Promisors && is_quiet) {
            return Ok(());
        }
        // To tell what it has, git lists the refs of each alternate with a git in its repository.
        let alternates = self.alternates.drain(..);
        self.others.extend(alternates.map(|folder| (folder, false)));
        for (file, name, start) in old {
            let content = self.read(&file)?.unwrap_or_default();
            let content = str::from_utf8(&content).map_err(|_| refused(&file, None))?;
            let lines = content.lines().filter_map(|line| line.strip_prefix(start));
            // Without a key in front, a branch may stand behind it.
            let lines = lines.map(|line| match line.split_once('#') {
                Some((url, _)) if start.is_empty() => url,
                _ => line,
            });
            for url in lines.map(str::trim).filter(|url| !url.is_empty()) {
                urls.push((file.clone(), name.clone(), url.into(), false));
            }
        }

        let is_default = |name: &str| {
            let is_named = |other: &str| other.eq_ignore_ascii_case(name);
            // Of one with more than one URL, git may find it by one and go to another.
            let count = urls.iter().filter(|(_, other, ..)| other == name).count();
            is_named("origin")
                || own.iter().any(|(_, own)| is_named(own))
                || (!has_origin && !is_own)
                || count > 1
        };
        // Each URL that the user asked for, with its remote and whether this command takes it from there.
        let mut gone = Vec::new();
        for (at, (file, name, url, is_push)) in urls.iter().enumerate() {
            let mut unasked = names.iter().filter(|(.., is_asked)| !is_asked);
            let is_unasked = unasked.any(|(_, other, _)| other.eq_ignore_ascii_case(name));
            let is_asked = match contact {
                Contact::One(one) if one == name => is_asked && name != ".",
                Contact::All => is_asked,
                Contact::Any => is_asked && !is_unasked,
                Contact::Default if is_default(name) => is_asked && !is_unasked,
                _ if is_unasked => false,
                Contact::Default => {
                    let doubt = self.url(file, url, false).err();
                    self.doubt = self.doubt.take().or(doubt);
                    continue;
                }
                _ => continue,
            };
            self.url(file, url, is_asked)?;
            let mut others = urls[..at].iter().filter(|(_, other, ..)| other == name);
            // A push goes to all, and anything else to the first.
            let is_used = if self.remotes.pushes {
                *is_push
                    || !urls
                        .iter()
                        .any(|(_, other, _, is_push)| *is_push && other == name)
            } else {
                !is_push && others.all(|(.., is_push)| *is_push)
            };
            if is_asked {
                gone.push((name, is_used, url));
            }
        }
        for (file, name, is_asked) in names {
            if !self.known.contains_key(&name) {
                self.url(file, &name, is_asked)?;
            }
        }
        // Where the user goes, when that is clear, and only to a path. One that they did not ask for is refused by now.
        let asked = match contact {
            _ if self.is_careful => None,
            Contact::One(name) => Some(name),
            Contact::Default if branch.is_some() => match &*own {
                [(_, name)] => Some(&**name),
                [] if has_origin => Some("origin"),
                _ => None,
            },
            _ => None,
        };
        // A group goes to its members.
        let asked = asked.filter(|name| {
            (self.known.contains_key(*name) || !configured.contains_key(*name))
                && !found.iter().any(|(_, value)| is_group(value, name))
        });
        if asked.is_some() || contact == Contact::All {
            let is_meant = |name: &str| asked.is_none_or(|asked| asked == name);
            gone.retain(|(name, is_used, _)| *is_used && is_meant(name));
        } else if !gone.iter().all(|(.., url)| has_root(url)) {
            // It is not clear to which of them git goes.
            gone.clear();
        }
        let gone: Vec<_> = gone.iter().map(|(.., url)| (*url).clone()).collect();
        for url in &gone {
            self.keep(url);
        }
        // A URL in its place.
        if let Some(url) = asked.filter(|_| gone.is_empty() && is_asked) {
            self.keep(url);
        }
        let texts = urls.iter().filter(|(_, name, ..)| Some(&**name) == asked);
        let mut texts: Vec<_> = texts.map(|(_, _, url, _)| &**url).collect();
        if texts.is_empty() {
            texts.extend(asked);
        }
        let forms: Vec<_> = texts.iter().flat_map(|text| self.forms(text)).collect();
        self.asks_path = !forms.is_empty() && forms.iter().all(|url| is_path(url));
        self.asked_servers = if self.asks_path {
            let servers = forms.iter().filter_map(|url| written_server(url));
            servers.map(Into::into).collect()
        } else {
            Vec::new()
        };
        // A submodule that misses a commit asks for `origin` by that name. When no remote has it, that is a path in the
        // git folder, or in a worktree above it that the config names, but mostly none is there.
        let is_unnamed = matches!(contact, Contact::Default | Contact::Any) && !is_asked;
        if is_unnamed && !self.known.contains_key("origin") {
            let mut rewrites = self.rewrites.iter();
            let mut is_there = rewrites.any(|(_, replaced, _)| "origin".starts_with(&**replaced));
            let mut folders = vec![git.to_owned()];
            folders.extend(self.tops.iter().skip(1).cloned());
            for folder in folders {
                for name in ["origin", "origin.git"] {
                    is_there |= self.entry(&joined(&folder, name))?.kind != Kind::Missing;
                }
            }
            if is_there {
                self.url(&joined(git, "origin"), "origin", false)?;
            }
        }
        Ok(())
    }

    /// The remote that git-lfs surely takes, when its URLs are all paths. In a `push` that names one it takes that, and
    /// its URLs for a push. Else it takes that of the branch, `remote.lfsdefault`, the only one or `origin`.
    fn own_remote(
        &mut self,
        git: &str,
        common: &str,
        hash: usize,
        found: &[(String, Value)],
    ) -> OwnRemote {
        const KEYS: [&str; 8] = [
            "branch.pushremote",
            "lfs.pushurl",
            "lfs.url",
            "remote.lfsdefault",
            "remote.lfspushdefault",
            "remote.lfspushurl",
            "remote.lfsurl",
            "remote.pushdefault",
        ];
        let pushes = self.remotes.pushes;
        let mut urls = self.known.values().flatten();
        if !(pushes || urls.any(|url| is_place(url)))
            || found.iter().any(|(_, value)| KEYS.contains(&&*value.name))
        {
            return OwnRemote::default();
        }
        let named = match self.remotes.contact {
            Contact::One(name) if pushes => Some(name),
            _ => None,
        };
        // The branch does not matter then, and a group goes to its members.
        let branch = match named {
            Some(name) if found.iter().any(|(_, value)| is_group(value, name)) => {
                return OwnRemote::default();
            }
            Some(_) => String::new(),
            None => match self.branch(git, common, hash, found) {
                Ok(Some(branch)) => branch,
                _ => return OwnRemote::default(),
            },
        };
        let is_own = |value: &&Value| {
            value.name == "branch.remote" && !branch.is_empty() && value.subsection == branch
        };
        let values = found.iter().map(|(_, value)| value);
        let own: Vec<_> = values.clone().filter(is_own).collect();
        let mut others = values
            .clone()
            .filter(|value| value.name.starts_with("remote."));
        let remote = match *own {
            _ if let Some(name) = named => name.into(),
            [value] => String::from_utf8_lossy(&value.bytes).into_owned(),
            [] if self.known.contains_key("origin") => "origin".into(),
            [] => match others.next().map(|first| &first.subsection) {
                Some(only) if others.all(|other| other.subsection == *only) => only.clone(),
                _ => return OwnRemote::default(),
            },
            _ => return OwnRemote::default(),
        };
        let has = |value: &Value, key: &str| value.name == key && value.subsection == remote;
        let has_push_url = pushes && values.clone().any(|value| has(value, "remote.pushurl"));
        let is_url = |value: &&Value| {
            has(value, "remote.pushurl") || (!has_push_url && has(value, "remote.url"))
        };
        let urls = values
            .filter(is_url)
            .map(|value| String::from_utf8_lossy(&value.bytes));
        let urls: Vec<_> = urls.collect();
        // Git starts a filter and a hook at the top, for which a config can name more than one folder.
        let top = match &*self.tops {
            [top] => Some(&**top),
            _ => None,
        };
        let forms: Vec<_> = urls.iter().flat_map(|url| self.forms(url)).collect();
        // The agent of git-lfs takes a name that is a `file://` URL for the place itself.
        let names_place = remote.starts_with("file:");
        if names_place
            || !self.known.contains_key(&remote)
            || !forms.iter().all(|url| is_place(url))
        {
            return OwnRemote::default();
        }
        OwnRemote {
            name: remote,
            kept: urls.iter().flat_map(|url| self.kept(url)).collect(),
            files: forms.iter().filter_map(|url| file_url(url, top)).collect(),
        }
    }

    /// The same for a `clone` of the URL in `names`.
    pub fn cloned_remote(&self, names: &[&str]) -> OwnRemote {
        let is_asked = self.remotes.is_asked;
        let urls = names.iter().filter(|url| is_asked && is_place(url));
        OwnRemote {
            name: "origin".into(),
            kept: Vec::new(),
            files: urls
                .filter_map(|url| file_url(url, Some(self.folder)))
                .collect(),
        }
    }

    /// The starts of a URL that need an entry of their own, so that the last two of `SETTINGS` do not change `url`, to
    /// which the user goes. The longest start wins, for git and for git-lfs, and one of the repository's own beats
    /// those two already. On a server it is only the server, so that also most in the user's own config win, which
    /// nobody reads here. None for `\\?\` and `\??\`, behind which stands any server. No key has a line break.
    fn kept(&self, url: &str) -> Vec<String> {
        let mut rewrites = self.rewrites.iter();
        let is_changed = rewrites.any(|(_, start, is_push)| !is_push && url.starts_with(&**start));
        let rest = url.trim_start_matches(|c| is_separator(c, RULES));
        let name = rest.split(|c| is_separator(c, RULES)).next();
        let name = name.filter(|name| !["", ".", "..", "?", "??"].contains(name));
        match (url.len() - rest.len(), name) {
            (0, _) | (_, None) => Vec::new(),
            _ if is_changed || url.contains(['\n', '\r', '\0']) => Vec::new(),
            (1, _) => vec![url.into()],
            (_, Some(server)) => on_server(server).into(),
        }
    }

    fn keep(&mut self, url: &str) {
        let kept = self.kept(url);
        self.kept.extend(kept);
    }

    /// The branch that is checked out, empty for none. `None` when that is not clear.
    fn branch(
        &mut self,
        git: &str,
        common: &str,
        hash: usize,
        found: &[(String, Value)],
    ) -> Result<Option<String>, GitError> {
        let is_hash = |text: &str| {
            let is_hex = text.bytes().all(|byte| byte.is_ascii_hexdigit());
            text.len() == 2 * hash && is_hex
        };
        let file = joined(git, "HEAD");
        // A link can be a branch too, and another format keeps all of them elsewhere.
        let is_other = |(_, value): &(String, Value)| value.name == "extensions.refstorage";
        if self.entry(&file)?.is_linked || found.iter().any(is_other) {
            return Ok(None);
        }
        let content = self.read(&file)?.unwrap_or_default();
        let head = str::from_utf8(&content).ok();
        let Some(head) = head.and_then(|head| head.strip_suffix('\n')) else {
            return Ok(None);
        };
        if is_hash(head) {
            return Ok(Some(String::new()));
        }
        // Git takes no other name.
        let is_name = |name: &&str| {
            let is_odd =
                |c: char| c.is_control() || c.is_whitespace() || "\\:?*[~^\u{FFFD}".contains(c);
            let mut parts = name.split('/');
            let is_part =
                |part: &str| !part.is_empty() && !part.starts_with('.') && !part.ends_with(".lock");
            !name.contains(is_odd)
                && !name.contains("..")
                && !name.contains("@{")
                && parts.all(is_part)
        };
        let Some(name) = head.strip_prefix("ref: refs/heads/").filter(is_name) else {
            return Ok(None);
        };
        // It can lead to another one. When it is missing it is packed, or has no commit yet.
        let file = joined(common, &format!("refs/heads/{name}"));
        let place = self.entry(&file)?;
        let is_plain = match place.kind {
            Kind::Missing => true,
            Kind::File => {
                let content = self.read(&file)?.unwrap_or_default();
                str::from_utf8(&content).is_ok_and(|content| is_hash(content.trim_end()))
            }
            _ => false,
        };
        Ok((is_plain && !place.is_linked).then(|| name.into()))
    }

    /// Whether a fetch may find a submodule, but for one in the index. Git only looks for those of a new commit when it
    /// knows one already, or has a git folder of one. In the worktree it opens one of these only with such a key.
    fn may_have_modules(
        &mut self,
        modules: &str,
        found: &[(String, Value)],
    ) -> Result<bool, GitError> {
        const KEYS: [&str; 3] = ["submodule.active", "submodule.gitdir", "submodule.url"];
        let mut is_there = found.iter().any(|(_, value)| KEYS.contains(&&*value.name));
        is_there |= !self.entries(modules)?.is_empty();
        for top in self.tops.clone() {
            is_there |= self.entry(&joined(&top, MODULES))?.kind != Kind::Missing;
        }
        Ok(is_there)
    }

    /// The URLs from which `submodule update` clones: those in the config, and those that `init` copies there, which it
    /// does for none that has one.
    fn submodules(
        &mut self,
        found: &[(String, Value)],
        has_submodule: bool,
    ) -> Result<(), GitError> {
        let is_url = |(_, value): &&(String, Value)| value.name == "submodule.url";
        for (file, value) in found.iter().filter(is_url) {
            // Git takes it as it is, also a relative one.
            self.cloned(file, value.path(file)?, false)?;
        }
        let prefers_config = self.remotes.prefers_config && !self.is_careful;
        for work_tree in self.tops.clone() {
            let file = joined(&work_tree, MODULES);
            if let Some(content) = self.read(&file)? {
                let values = config_values(&content).ok_or_else(|| refused(&file, None))?;
                for value in values.iter().filter(|value| value.name == "submodule.url") {
                    let name = &value.subsection;
                    let is_unread =
                        prefers_config && !name.is_empty() && has_known_url(found, name);
                    if !is_unread {
                        self.submodule(&file, value.path(&file)?, false)?;
                    }
                }
            } else if has_submodule {
                // Then git reads that of the index or of `HEAD`.
                return Err(refused(&file, None));
            }
        }
        Ok(())
    }

    /// The URL of a submodule in `.gitmodules` or an argument, where git puts a relative one behind that of a remote.
    fn submodule(&mut self, file: &str, url: &str, is_asked: bool) -> Result<(), GitError> {
        if !is_relative_url(url) {
            return self.cloned(file, url, is_asked);
        }
        let error = refused(file, (file != ARGUMENTS).then_some(url));
        if self.is_careful {
            return Err(error);
        }
        let urls: Option<Vec<_>> = self.bases.iter().map(|base| behind(base, url)).collect();
        match urls.filter(|urls| !urls.is_empty()) {
            Some(urls) => {
                let mut urls = urls.iter();
                let result = urls.try_for_each(|url| self.cloned(file, url, is_asked));
                result.map_err(|_| error)
            }
            // The user sees where the remote leads, but not a link of that name.
            None if is_asked && self.rewrites.is_empty() => {
                let bases = self.bases.clone();
                let mut bases = bases.iter();
                let result = bases.try_for_each(|base| self.cloned(file, base, true));
                result.map_err(|_| error)
            }
            None => Err(error),
        }
    }

    /// A URL that `clone` gets, in a worktree. It first looks for a path of that name, and Windows takes `x:y` for a
    /// part of `x`: when that is a link, for a part of what it leads to.
    fn cloned(&mut self, file: &str, url: &str, is_asked: bool) -> Result<(), GitError> {
        self.url(file, url, is_asked)?;
        if is_asked {
            self.keep(url);
        }
        for form in self.forms(url) {
            let Some((host, _)) = form.split_once(':').filter(|(host, _)| is_host(host)) else {
                continue;
            };
            for top in self.tops.clone() {
                if matches!(
                    self.kind(&joined(&top, host)),
                    EntryKind::Link { .. } | EntryKind::Other
                ) {
                    return Err(refused(file, (file != ARGUMENTS).then_some(url)));
                }
            }
        }
        Ok(())
    }

    /// The arguments of a command that are, or could be, the name of a remote or a URL, and the URL of a new submodule.
    pub fn arguments(&mut self, names: &[&str], modules: &[&str]) -> Result<(), GitError> {
        let is_asked = self.remotes.is_asked;
        for name in names {
            if !self.known.contains_key(*name) {
                self.url(ARGUMENTS, name, is_asked)?;
                if is_asked {
                    self.keep(name);
                }
            }
        }
        for url in modules {
            self.submodule(ARGUMENTS, url, is_asked)?;
        }
        Ok(())
    }

    /// `text` as the URL of a remote, and all that `insteadOf` may make of it. Asked for, it only must not be another
    /// one than the user sees.
    fn url(&mut self, file: &str, text: &str, is_asked: bool) -> Result<(), GitError> {
        let error = refused(file, (file != ARGUMENTS).then_some(text));
        if is_asked && !self.is_fine(text, &error)? {
            return Ok(());
        }
        for url in self.forms(text) {
            if !self.is_fine(&url, &error)? {
                return Err(error);
            }
        }
        Ok(())
    }

    /// Whether git may go to `url` without being asked to. A path only when it is no link and no file, which could
    /// lead to a server, and when what is there did not come with the repository: that the walk knows at its end. Git
    /// also tries `<path>/.git` and `<path>.git`. Outside the repository those are the user's own, and nothing looks
    /// at them.
    fn is_fine(&mut self, url: &str, error: &GitError) -> Result<bool, GitError> {
        let is_near = |server: &str| {
            self.servers
                .iter()
                .any(|near| near.eq_ignore_ascii_case(server))
        };
        if url == "." || is_network(url) || written_server(url).is_some_and(is_near) {
            return Ok(true);
        }
        let Some(path) = path_on_drive(url).filter(|_| self.allows_paths) else {
            return Ok(false);
        };
        let is_plain = self.look(&path)?.is_some_and(|place| {
            !place.is_linked && matches!(place.kind, Kind::Folder | Kind::Missing)
        });
        if is_plain {
            self.paths.push((path, error.clone()));
        }
        Ok(is_plain)
    }

    /// `text` as it is, and all that `insteadOf` may make of it.
    fn forms(&self, text: &str) -> Vec<String> {
        let rewrites = self.rewrites.iter();
        let rewritten = rewrites.filter_map(|(base, replaced, _)| {
            let rest = text.strip_prefix(&**replaced)?;
            Some(format!("{base}{rest}"))
        });
        rewritten.chain([text.into()]).collect()
    }

    // MARK: - Places

    /// The place that all of `file` names behind `prefix`, as git reads a `.git` file.
    fn named_in(&mut self, file: &str, prefix: &str) -> Result<Place, GitError> {
        let content = self.read(file)?.unwrap_or_default();
        let text = path_in(file, &content, prefix)?;
        self.named(file, text, folder_of(file), None)
    }

    /// The place that `text` in `file` names; a relative one starts from `folder`. Without `home` git does not expand
    /// a `~`.
    fn named(
        &mut self,
        file: &str,
        text: &str,
        folder: &str,
        home: Option<&str>,
    ) -> Result<Place, GitError> {
        // Git reads only what stands before it.
        if text.contains('\0') {
            return Err(refused(file, Some(text)));
        }
        let path = if is_unc_or_device(text, RULES) {
            Some(text.into())
        } else if cfg!(windows) && text.starts_with(['/', '\\']) {
            // On the drive or share where the command runs.
            let (root, _) = paths::root(self.folder, HOST);
            Some(format!("{root}{}", &text[1..]))
        } else if cfg!(unix) && is_absolute(text, RULES) {
            // A drive, which only Windows has.
            return Ok(Place::missing());
        } else {
            include_target(text, Some(&format!("{folder}/")), home, HOST)
        };
        let place = match path {
            Some(path) if self.is_as_written(&path)? => self.look(&path)?,
            _ => None,
        };
        place.ok_or_else(|| refused(file, Some(text)))
    }

    /// Whether no `..` in `path` stands behind a link: git goes up from where the link leads.
    fn is_as_written(&mut self, path: &str) -> Result<bool, GitError> {
        let mut before = String::new();
        for name in path.split_inclusive(|c| is_separator(c, RULES)) {
            let is_up = name.trim_end_matches(|c| is_separator(c, RULES)) == "..";
            if is_up && self.look(&before)?.is_none_or(|place| place.is_linked) {
                // Of the folder before it, and not of the place itself.
                self.is_denied = false;
                return Ok(false);
            }
            before.push_str(name);
        }
        Ok(true)
    }

    /// What stands at `path` in a git folder; the error names where a link there leads.
    pub fn entry(&mut self, path: &str) -> Result<Place, GitError> {
        if let Some(place) = self.look(path)? {
            return Ok(place);
        }
        // Reads only the link itself, and only one whose folder is known.
        let is_link = matches!(self.kinds.get(path), Some(EntryKind::Link { .. }));
        let target = is_link.then(|| fs::read_link(path).ok()).flatten();
        let target = target.map(|target| target.to_string_lossy().into_owned());
        Err(refused(path, target.as_deref()))
    }

    /// The names in `folder`, none when it is missing. None of them is a link that leads far.
    fn entries(&mut self, folder: &str) -> Result<Vec<String>, GitError> {
        if self.entry(folder)?.kind != Kind::Folder {
            return Ok(Vec::new());
        }
        let entries = entries(folder).ok_or_else(|| refused(folder, None))?;
        for (name, may_be_link) in &entries {
            if *may_be_link {
                self.entry(&joined(folder, name))?;
            }
        }
        Ok(entries.into_iter().map(|(name, _)| name).collect())
    }

    /// The content of `file`; `None` when it is missing.
    fn read(&mut self, file: &str) -> Result<Option<Vec<u8>>, GitError> {
        match self.entry(file)?.kind {
            Kind::Missing | Kind::NullDevice => Ok(None),
            Kind::File => match read_small(file) {
                Some(content) => Ok(Some(content)),
                None => Err(refused(file, None)),
            },
            Kind::Folder => Err(refused(file, None)),
        }
    }

    /// What stands at the absolute `path`; `None` when that is not near or in doubt. No server is touched.
    fn look(&mut self, path: &str) -> Result<Option<Place>, GitError> {
        if self.cancel.is_cancelled() {
            return Err(GitError::Cancelled);
        }
        Ok(self.place(path))
    }

    fn place(&mut self, path: &str) -> Option<Place> {
        let is_on_share = is_unc_or_device(path, RULES);
        let rules = if is_on_share { RULES } else { HOST };
        let (root, _) = paths::root(path, rules);
        // The first part of the last two is no server.
        if root.is_empty() || root.starts_with(r"\\?\") || root.starts_with(r"\\.\") {
            return None;
        }
        let known = [Some(self.folder), self.home].into_iter().flatten();
        let known = known.filter_map(|folder| {
            let (way, shared) = paths::relative(folder, path, rules)?;
            Some((shared, folder, way))
        });
        let (mut current, way) = match known.max_by_key(|(shared, ..)| *shared) {
            Some((_, folder, way)) => (trimmed(folder).to_owned(), way),
            None => {
                let start = if is_on_share {
                    joined(&self.connected(path)?, "")
                } else {
                    root
                };
                let (way, _) = paths::relative(&start, path, rules)?;
                // Also a drive that is not connected now. One look tells, before the time runs out for each path on it.
                if self.kind(&start) != EntryKind::Folder && !is_denied(&start) {
                    return Some(Place::missing());
                }
                (trimmed(&start).to_owned(), way)
            }
        };
        let mut names = way.split('/').filter(|name| *name != ".");
        while let Some(name) = names.next() {
            if name == ".." {
                current.truncate(current.rfind(|c| is_separator(c, RULES))?);
                continue;
            }
            current = joined(&current, name);
            // Windows has no file with one of these in its name: it is that of a key or a pattern. The rest still
            // counts, because behind a colon they may stand.
            let plain = name.replace(['<', '>', '"', '|', '?', '*'], "_");
            if !is_certain_name(&plain, RULES) {
                return None;
            }
            if plain != name {
                return Some(Place::missing());
            }
            match self.kind(&current) {
                EntryKind::Folder => {}
                EntryKind::Missing => return Some(Place::missing()),
                EntryKind::File if names.next().is_some() => return Some(Place::missing()),
                EntryKind::File => {
                    return Some(Place {
                        path: current,
                        kind: Kind::File,
                        is_linked: false,
                    });
                }
                EntryKind::Link { .. } if !is_on_share => {
                    let path = names.fold(current, |path, name| joined(&path, name));
                    let (real, is_missing) = resolve(&path)?;
                    return Some(Place {
                        kind: if is_missing {
                            Kind::Missing
                        } else {
                            kind_at(&real)?
                        },
                        path,
                        is_linked: true,
                    });
                }
                EntryKind::Link { .. } => return None,
                EntryKind::Other => {
                    self.is_denied = is_denied(&current);
                    return None;
                }
            }
        }
        Some(Place {
            path: current,
            kind: Kind::Folder,
            is_linked: false,
        })
    }

    /// What the user connected a drive to on the share of `path`, which is near like that drive.
    fn connected(&mut self, path: &str) -> Option<String> {
        let shares = self.shares.get_or_insert_with(connected_shares);
        let mut shares = shares.iter().map(|(_, share)| share);
        let is_same = |share: &&String| paths::relative(share, path, RULES).is_some();
        shares.find(is_same).cloned()
    }

    /// Whether `way` leads from `root` through plain folders to another one. Nothing behind a link is touched.
    pub fn is_plain(&mut self, root: &str, way: &str) -> bool {
        let mut current = root.to_owned();
        way.split('/').filter(|name| *name != ".").all(|name| {
            current = joined(&current, name);
            self.kind(&current) == EntryKind::Folder
        })
    }

    fn kind(&mut self, path: &str) -> EntryKind {
        let known = self.kinds.get(path).copied();
        known.unwrap_or_else(|| {
            let kind = entry_kind(path);
            self.kinds.insert(path.into(), kind);
            kind
        })
    }
}

/// What the config of a repository says.
struct Config {
    /// The length of a hash.
    hash: usize,
    /// All values, each with its file.
    found: Vec<(String, Value)>,
}

impl Place {
    fn missing() -> Self {
        Self {
            path: String::new(),
            kind: Kind::Missing,
            is_linked: false,
        }
    }
}

/// What a `.git` file starts with.
const GITDIR: &str = "gitdir: ";
/// The variable that names another index.
pub(super) const INDEX: &str = "GIT_INDEX_FILE";
/// Where a worktree says which submodules it has.
const MODULES: &str = ".gitmodules";
/// What an error names instead of an argument.
pub(super) const ARGUMENTS: &str = "arguments";

/// The path that all of `file` names behind `prefix`. Git reads it only up to a NUL, which it never writes itself.
fn path_in<'a>(file: &str, content: &'a [u8], prefix: &str) -> Result<&'a str, GitError> {
    let text = str::from_utf8(content).ok();
    let path = text.and_then(|text| text.strip_prefix(prefix));
    let path = path.map(|path| path.trim_end_matches(['\n', '\r']));
    match path {
        Some(path) if !path.is_empty() && !path.contains('\0') => Ok(path),
        path => Err(refused(file, path.filter(|path| !path.is_empty()))),
    }
}

/// The worktree whose `.git` stands at `path`.
fn without_dot_git(path: &str) -> &str {
    let name = path.rsplit(|c| is_separator(c, RULES)).next();
    if name == Some(".git") {
        folder_of(path)
    } else {
        path
    }
}

/// The folder with the first `.git` on the way to `path`, else `path`.
fn above_dot_git(path: &str) -> &str {
    let mut end = 0;
    for name in path.split(|c| is_separator(c, HOST)) {
        if is_dot_git(name) {
            return &path[..end];
        }
        end += name.len() + 1;
    }
    path
}

/// Whether `value` is of the group of remotes with that name.
fn is_group(value: &Value, name: &str) -> bool {
    let end = value.name.strip_prefix("remotes");
    let end = end.filter(|end| end.starts_with('.'));
    let group = end.map(|end| format!("{}{end}", value.subsection));
    group.is_some_and(|group| group.trim_start_matches('.').eq_ignore_ascii_case(name))
}

/// Whether the format of the repository has one of `versions`. Without a version git takes no notice of an extension.
/// It reads this in the file `own` alone, without what that includes.
fn has_version(own: &str, found: &[(String, Value)], versions: &[&[u8]]) -> bool {
    let mut values = own_values(own, found, "core.repositoryformatversion").peekable();
    values.peek().is_some() && values.all(|value| versions.contains(&&*value.bytes))
}

/// Whether git reads the `config.worktree` of a repository, for certain.
fn has_worktree_config(own: &str, found: &[(String, Value)]) -> bool {
    let mut values = own_values(own, found, "extensions.worktreeconfig").peekable();
    values.peek().is_some()
        && values.all(|value| value.bytes.eq_ignore_ascii_case(b"true"))
        && has_version(own, found, &[b"0", b"1"])
}

fn own_values<'a>(
    own: &'a str,
    found: &'a [(String, Value)],
    key: &'a str,
) -> impl Iterator<Item = &'a Value> {
    let is_own = move |(file, value): &&(String, Value)| {
        file == own && value.name == key && !value.has_subsection
    };
    found.iter().filter(is_own).map(|(_, value)| value)
}

/// Whether git certainly reads a URL for the submodule `name` in the config.
fn has_known_url(found: &[(String, Value)], name: &str) -> bool {
    found.iter().any(|(_, value)| {
        value.is_certain && value.name == "submodule.url" && value.subsection == name
    })
}

/// `submodule update` clones each submodule that is active, and takes the URL from `.gitmodules` when the config has
/// none.
fn has_only_known_urls(found: &[(String, Value)]) -> Result<(), GitError> {
    let mut active = found
        .iter()
        .filter(|(_, value)| value.name == "submodule.active");
    match active
        .find(|(_, value)| !value.has_subsection || !has_known_url(found, &value.subsection))
    {
        Some((file, _)) => Err(refused(file, None)),
        None => Ok(()),
    }
}

/// Whether `git submodule` puts `url` behind that of a remote.
pub(super) fn is_relative_url(url: &str) -> bool {
    ["./", "../", r".\", r"..\"]
        .iter()
        .any(|start| url.starts_with(start))
}

/// Whether git goes to the network with `url` for certain, seen with git 2.56 on Windows. Any other text can be a path,
/// and even a file there can lead to a server.
fn is_network(url: &str) -> bool {
    if url.contains(|c: char| c == '\\' || c.is_control()) {
        return false;
    }
    let Some((host, path)) = url.split_once(':') else {
        return false;
    };
    // A `clone` first looks for a path of that name, and with enough `..` there is one, whatever stands before them.
    if path.split('/').any(|name| name.starts_with("..")) {
        return false;
    }
    if let Some(rest) = path.strip_prefix("//") {
        let schemes = ["https", "http", "ssh", "git"];
        let is_known = schemes.iter().any(|name| host.eq_ignore_ascii_case(name));
        return is_known && !rest.is_empty() && !rest.starts_with('/');
    }
    // One letter is a drive, and behind two colons stands what a helper gets. For Windows `x:y:$DATA` and `x:$I30` are
    // parts of `x`.
    host.len() > 1 && is_host(host) && !path.contains(':') && !path.starts_with('$')
}

/// What git makes of the relative `url` of a submodule behind that of a remote. `None` when that is not clear, because
/// it leaves the path of the remote, or because there is another `..` in it.
fn behind(remote: &str, url: &str) -> Option<String> {
    if !is_network(remote) || url.contains('\\') {
        return None;
    }
    let remote = remote.strip_suffix('/').unwrap_or(remote);
    let start = match remote.split_once("://") {
        Some((scheme, rest)) => scheme.len() + "://".len() + rest.find('/')? + 1,
        None => remote.find(':')? + 1,
    };
    let (host, mut path) = remote.split_at(start);
    if path.is_empty() {
        return None;
    }
    let mut rest = url;
    loop {
        if let Some(next) = rest.strip_prefix("../") {
            rest = next;
            path = match path.rsplit_once('/') {
                Some((folder, _)) if !folder.is_empty() => folder,
                None if !path.is_empty() => "",
                // Git would go on with the host, or it is a path from the root, which needs more care.
                _ => return None,
            };
        } else if let Some(next) = rest.strip_prefix("./") {
            rest = next;
        } else {
            break;
        }
    }
    let separator = if path.is_empty() { "" } else { "/" };
    let rest = rest.strip_suffix('/').unwrap_or(rest);
    let is_clear = !rest.split('/').any(|name| name.starts_with(".."));
    is_clear.then(|| format!("{host}{path}{separator}{rest}"))
}

fn is_host(text: &str) -> bool {
    let is_known = |c: char| c.is_ascii_alphanumeric() || "._-@".contains(c);
    text.chars().all(is_known) && text.contains(|c: char| c.is_ascii_alphanumeric())
}

/// The same in the one form of a name, to compare it.
pub(super) fn server_of(url: &str) -> Option<String> {
    written_server(url).map(str::to_ascii_lowercase)
}

/// The server that `url` names with a path, when that is clear.
fn written_server(url: &str) -> Option<&str> {
    let path = url.strip_prefix("file:").unwrap_or(url);
    let is_separator = |c| is_separator(c, RULES);
    let mut names = path.split(is_separator);
    let is_server = names.next() == Some("") && names.next() == Some("");
    let server = names.next().filter(|name| is_server && is_host(name))?;
    // Git reads escapes in a `file://`.
    let is_clear = !path.contains('%') && names.all(|name| name != "..");
    is_clear.then_some(server)
}

/// Whether `url` surely is a path, wherever it leads. `.` is the repository itself.
pub(super) fn is_path(url: &str) -> bool {
    let is_absolute = url.starts_with(|c| is_separator(c, RULES));
    url != "." && (is_absolute || server_of(url).is_some() || names_no_server(url))
}

/// Whether it starts with a separator, so that the last two of `SETTINGS` would change it.
fn has_root(url: &str) -> bool {
    url.starts_with(|c| is_separator(c, RULES))
}

/// How each URL on `server` starts.
pub(super) fn on_server(server: &str) -> [String; 2] {
    [format!("//{server}/"), format!(r"\\{server}\")]
}

/// Whether `url` leads to no network, but maybe to a server.
fn is_place(url: &str) -> bool {
    is_path(url) || url.starts_with("file://")
}

/// How git-lfs writes the path `url` as a URL, for the key of an entry: it finds that by a pattern without spaces,
/// before 3.8.1 it cuts the line at the first `=`, and it decodes both before it compares them. A relative one starts
/// at `folder`. `None` when that is not clear, and for the root of a drive, so that git-lfs copies nothing.
fn file_url(url: &str, folder: Option<&str>) -> Option<String> {
    if url.contains(['\n', '\r', '\0']) {
        return None;
    }
    if let Some(path) = url.strip_prefix("file://") {
        // It takes that as it is.
        let path = path.trim_end_matches('/');
        let server = if path.starts_with('/') { "" } else { "//" };
        let is_place = is_below_root(&format!("{server}{}", decoded(path)));
        return is_place.then(|| format!("file://{}", encoded(path, "%")));
    }
    let path = if is_unc_or_device(url, RULES) {
        url.into()
    } else if has_root(url) {
        // On the drive of the folder in which git runs.
        let root = if cfg!(windows) {
            paths::root(folder?, HOST).0
        } else {
            String::new()
        };
        is_below_root(url).then(|| format!("{root}{url}"))?
    } else if is_absolute(url, RULES) {
        url.into()
    } else if url.contains(':') {
        // From a folder of its own on that drive.
        return None;
    } else {
        format!("{}/{url}", folder?)
    };
    let path = path.replace('\\', "/");
    let start = if path.starts_with("//") { "//" } else { "/" };
    // Nothing leads out of a share or a drive.
    let fixed = match path.chars().next() {
        _ if start == "//" => 2,
        Some('/') => 0,
        _ => 1,
    };
    let mut names: Vec<&str> = Vec::new();
    for name in path.split('/') {
        match name {
            "?" | "??" => return None,
            // The name of a device.
            "." if start == "//" && names.is_empty() => return None,
            "" | "." => {}
            ".." => names.truncate(fixed.max(names.len().saturating_sub(1))),
            name => names.push(name),
        }
    }
    let path = format!("{start}{}", names.join("/"));
    is_below_root(&path).then(|| format!("file://{}", encoded(&path, "")))
}

/// Whether the path, which starts with a separator, names more than a server or a drive.
fn is_below_root(path: &str) -> bool {
    let mut names = path
        .split(|c| is_separator(c, RULES))
        .filter(|name| !name.is_empty());
    let is_root =
        |name: &str| path.starts_with("//") || path.starts_with(r"\\") || name.ends_with(':');
    names
        .next()
        .is_some_and(|first| !is_root(first) || names.next().is_some())
}

/// Without what ends the path of a URL or the key, and with nothing in it that a shell knows, but for `kept`.
fn encoded(path: &str, kept: &str) -> String {
    let mut all = String::new();
    for byte in path.bytes() {
        let c = char::from(byte);
        if c.is_ascii_alphanumeric() || "-._~/:".contains(c) || kept.contains(c) {
            all.push(c);
        } else {
            all.push_str(&format!("%{byte:02X}"));
        }
    }
    all
}

fn decoded(path: &str) -> String {
    let mut all = Vec::new();
    let mut rest = path.as_bytes();
    while let [first, next @ ..] = rest {
        let code = next.get(..2).and_then(|code| str::from_utf8(code).ok());
        let code = code.and_then(|code| u8::from_str_radix(code, 16).ok());
        (rest, _) = match code.filter(|_| *first == b'%') {
            Some(byte) => (&next[2..], all.push(byte)),
            None => (next, all.push(*first)),
        };
    }
    String::from_utf8_lossy(&all).into_owned()
}

/// Whether `url` surely is a path that names no server: one on a drive, or a relative one. What starts with a separator
/// can name one in too many ways.
fn names_no_server(url: &str) -> bool {
    let file = url.strip_prefix("file:///");
    match file.unwrap_or(url).split_once(':') {
        // Behind two colons stands what a helper gets. Git reads escapes in a `file://`.
        Some((drive, rest)) => {
            drive.len() == 1
                && drive.starts_with(|c: char| c.is_ascii_alphabetic())
                && !rest.starts_with(':')
                && !(file.is_some() && rest.contains('%'))
        }
        None => file.is_none() && !url.starts_with(|c| is_separator(c, RULES)),
    }
}

/// The path that `url` is, when that is one on a drive and as clear as can be. `Check::look` takes no relative one and
/// no other `:`.
fn path_on_drive(url: &str) -> Option<String> {
    let (drive, path) = url.split_once(':')?;
    let is_drive = drive.len() == 1 && drive.starts_with(|c: char| c.is_ascii_alphabetic());
    let mut names = path.split(|c| is_separator(c, RULES));
    let is_clear = !path.contains('~') && names.all(|name| name != "..");
    (is_drive && is_clear).then(|| {
        if cfg!(windows) {
            url.into()
        } else {
            // Only the tests have a drive there.
            path.replace('\\', "/")
        }
    })
}

fn is_denied(path: &str) -> bool {
    fs::symlink_metadata(path).is_err_and(|error| error.kind() == ErrorKind::PermissionDenied)
}

/// Without the separators at its end, where a look would follow a link.
pub(crate) fn trimmed(folder: &str) -> &str {
    let trimmed = folder.trim_end_matches(|c| is_separator(c, HOST));
    if trimmed.is_empty() { folder } else { trimmed }
}

pub(crate) fn joined(folder: &str, path: &str) -> String {
    let folder = folder.trim_end_matches(|c| is_separator(c, HOST));
    let path = path.replace('/', MAIN_SEPARATOR_STR);
    format!("{folder}{MAIN_SEPARATOR}{path}")
}

fn folder_of(file: &str) -> &str {
    let end = file.rfind(|c| is_separator(c, HOST));
    &file[..end.unwrap_or_default()]
}

#[cfg(test)]
mod tests {
    use std::time::Duration;

    use super::*;
    use crate::git_env::guard::NONE;
    use crate::git_env::guard::index::MARGIN;
    use crate::git_env::signature::real_path;

    fn temporary(name: &str) -> String {
        let folder =
            std::env::temp_dir().join(format!("histq-guard-{name}-{}", std::process::id()));
        fs::create_dir_all(&folder).unwrap();
        real_path(folder.to_str().unwrap()).unwrap()
    }

    #[test]
    fn an_index_is_read_again_only_when_it_changed() {
        let folder = temporary("passed");
        let (passed, cancel) = (Passed::default(), CancelToken::new());
        let check = |file: &str| {
            let mut check = Check::new(&folder, None, NONE, &passed, &cancel);
            check.index(file, &folder, 20).is_ok()
        };
        // Its one entry is missing, so it passes only when it is not read.
        let bad = [b"DIRC\0\0\0\x02\0\0\0\x01".as_slice(), &[0; 20]].concat();
        let empty = [b"DIRC\0\0\0\x02\0\0\0\0".as_slice(), &[0; 20]].concat();
        let split = b"DIRC\0\0\0\x02\0\0\0\0link\0\0\0\x14";
        let split = [split.as_slice(), &[7; 20], &[0; 20]].concat();
        let index = joined(&folder, "index");
        let shared = joined(
            &folder,
            "sharedindex.0707070707070707070707070707070707070707",
        );
        let remember = |files: &[&str]| {
            let files = files.iter().map(|file| ((*file).into(), look(file)));
            let later = SystemTime::now() + 2 * MARGIN;
            passed.add(20, files.collect(), later);
        };
        // `remember` skips the wait for a certain time, so the clock of the files must go on: on Windows by 16 ms.
        let write_again = |file: &str| {
            std::thread::sleep(Duration::from_millis(50));
            fs::write(file, &bad).unwrap();
        };

        fs::write(&index, &bad).unwrap();
        assert!(!check(&index) && !check(&index) && !passed.has(&index, 20));
        remember(&[&index]);
        assert!(check(&index) && !passed.has(&index, 32));
        write_again(&index);
        assert!(!check(&index));

        // The shared one of a split index counts like the index itself.
        fs::write(&index, &split).unwrap();
        fs::write(&shared, &bad).unwrap();
        assert!(!check(&index));
        remember(&[&index, &shared]);
        assert!(check(&index));
        write_again(&shared);
        assert!(!check(&index));

        // One that changed just now could change again and look the same.
        fs::write(&shared, &empty).unwrap();
        assert!(check(&index) && !passed.has(&index, 20));
        std::thread::sleep(MARGIN + Duration::from_millis(100));
        assert!(check(&index) && passed.has(&index, 20));
        fs::remove_dir_all(folder).unwrap();
    }

    /// The answers of `git submodule init` in git 2.54, or `None` for one that is not taken.
    #[test]
    fn a_relative_url_of_a_submodule_is_joined_as_git_does_it() {
        for (remote, url, joined) in [
            (
                "https://h/t/x.git",
                "../lib.git",
                Some("https://h/t/lib.git"),
            ),
            ("https://h/t/x.git/", "../lib/", Some("https://h/t/lib")),
            ("https://h/t/x.git", "./lib", Some("https://h/t/x.git/lib")),
            ("https://h/t/x.git", "./.././../lib", Some("https://h/lib")),
            ("https://h/t/x.git", "../", Some("https://h/t/")),
            ("https://h/t/x//", "../lib", Some("https://h/t/x/lib")),
            ("https://h:80/a//b", "../../lib", Some("https://h:80/a/lib")),
            (
                "ssh://[::1]/t/x",
                "../lib.git",
                Some("ssh://[::1]/t/lib.git"),
            ),
            ("git@h:t/x.git", "../lib.git", Some("git@h:t/lib.git")),
            ("git@h:t/x.git", "../../lib", Some("git@h:lib")),
            ("git@h:x.git", "../lib.git", Some("git@h:lib.git")),
            ("git@h:x.git", "./lib", Some("git@h:x.git/lib")),
            (
                "git@h:/srv/x.git/",
                "../lib.git",
                Some("git@h:/srv/lib.git"),
            ),
            // Git makes `git@h:/lib` and, of the last two, `https://lib` and `.:lib`.
            ("git@h:/x", "../lib", None),
            ("https://h/x", "../../lib", None),
            ("git@h:x", "../../lib", None),
            ("https://h/", "../lib", None),
            ("https://h/t/x", "../a/../b", None),
            ("https://h/t/x", "./...", None),
            ("https://h/t/x", r"..\lib", None),
            ("https://h/t/x", r"./a\b", None),
            ("//h/t/x", "../lib", None),
            ("https://h/../x", "./lib", None),
        ] {
            assert_eq!(behind(remote, url).as_deref(), joined, "{remote} {url}");
        }
    }

    /// On Unix `//a/b` still opens, so a folder can stand for the share of a connected drive.
    #[cfg(unix)]
    #[test]
    fn the_share_of_a_connected_drive_is_near() {
        let folder = &temporary("near");
        for name in ["repo", "wt"] {
            fs::create_dir_all(joined(folder, name)).unwrap();
        }
        std::os::unix::fs::symlink(joined(folder, "wt"), joined(folder, "link")).unwrap();
        let (repo, share) = (format!("{folder}/repo"), format!("/{folder}"));
        let (cancel, passed) = (CancelToken::new(), Passed::default());
        let check = |shares: &[&str], name: &str| {
            let mut check = Check::new(&repo, None, NONE, &passed, &cancel);
            let shares = shares.iter().map(|share| ('Z', (*share).into()));
            check.shares = Some(shares.collect());
            let place = check.place(&format!("{share}/{name}"));
            let file = format!("{folder}/gitdir");
            fs::write(&file, format!("{share}/{name}\n")).unwrap();
            (place.map(|place| place.kind), check.worktree(&file).is_ok())
        };
        // One that is connected to a folder deeper in the share.
        let deep = format!("{share}/repo");
        for connected in [&*share, &deep, &share.to_uppercase()] {
            let shares = ["//histq.invalid/x", connected];
            // An uppercase one is the same share, but a volume here may tell the case apart.
            if fs::metadata(connected).is_ok() {
                assert_eq!(check(&shares, "wt"), (Some(Kind::Folder), true));
                assert_eq!(check(&shares, "gone/.git"), (Some(Kind::Missing), true));
                // Git only looks at that of a worktree, so the guard does not.
                assert_eq!(check(&shares, "link/.git"), (None, true));
            }
        }
        assert_eq!(check(&["//histq.invalid/x"], "wt"), (None, false));
        assert_eq!(check(&[], "wt"), (None, false));
        fs::remove_dir_all(folder).unwrap();
    }
}
