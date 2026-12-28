//! Finds a git that the app can use: a path the user chose, or the first good one in a list of folders. Only absolute
//! folders are searched, so a git in a repository or in the current folder never runs. On macOS `/usr/bin/git` is only a
//! shim, which opens an installer when the Command Line Tools are missing: `xcode-select` is asked first, and then the
//! git behind the shim runs instead, as the shim adds 10 ms to every start.

use std::collections::HashSet;
use std::ffi::OsString;
use std::fs;
use std::path::Path;
use std::time::Duration;

use crate::base::paths::PathRules;
use crate::process::{CancelToken, GitCommand, GitError, GitOutput, Source, StopMode};

const FILE_NAME: &str = if cfg!(windows) { "git.exe" } else { "git" };
const HOST_RULES: PathRules = if cfg!(windows) {
    PathRules::Windows
} else {
    PathRules::Posix
};
const TIMEOUT: Duration = Duration::from_secs(5);
/// Far more than `git --version` prints. The program may be anything.
const MAX_OUTPUT_BYTES: usize = 64 * 1024;

// MARK: - Version

/// A git version such as 2.39.5.
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord)]
pub struct GitVersion {
    pub major: i32,
    pub minor: i32,
    pub patch: i32,
}

impl GitVersion {
    /// `GIT_CONFIG_COUNT` needs 2.31, `worktree list --porcelain -z` and a boolean `core.fsmonitor` need 2.36.
    pub const MINIMUM: Self = Self {
        major: 2,
        minor: 36,
        patch: 0,
    };

    /// Reads what `git --version` prints: `git version 2.39.5 (Apple Git-154)`, `git version 2.47.0.rc1`,
    /// `git version 2.45.0.windows.1`.
    pub fn parse(output: &str) -> Option<Self> {
        let (_, rest) = output.split_once("git version ")?;
        let token = rest.split(char::is_whitespace).next()?;
        let mut numbers = token.split('.').map(|part| {
            let end = part.find(|c: char| !c.is_ascii_digit());
            part[..end.unwrap_or(part.len())].parse().ok()
        });
        Some(Self {
            major: numbers.next()??,
            minor: numbers.next()??,
            patch: numbers.next().flatten().unwrap_or(0),
        })
    }
}

// MARK: - Folders

/// The variables that say where git can be on Windows.
#[derive(Clone, Copy, Debug, Default)]
pub struct WindowsPlaces<'a> {
    /// `PATH`
    pub path: Option<&'a str>,
    /// `ProgramFiles`
    pub program_files: Option<&'a str>,
    /// `ProgramFiles(x86)`
    pub program_files_x86: Option<&'a str>,
    /// `LOCALAPPDATA`
    pub local_app_data: Option<&'a str>,
    /// `USERPROFILE`
    pub user_profile: Option<&'a str>,
}

/// Where to look for git on Windows, in order: the entries of PATH, then the folders of the usual installs. They come
/// as they are; the search passes over those that are not absolute.
pub fn windows_git_folders(places: &WindowsPlaces) -> Vec<String> {
    let entries = places.path.unwrap_or_default().split(';');
    let entries = entries.map(|entry| entry.trim().trim_matches('"').trim());
    let entries = entries.filter(|entry| !entry.is_empty());
    let mut folders: Vec<String> = entries.map(Into::into).collect();
    for (root, folder) in [
        (places.program_files, r"Git\cmd"),
        (places.program_files_x86, r"Git\cmd"),
        (places.local_app_data, r"Programs\Git\cmd"),
        (places.user_profile, r"scoop\apps\git\current\cmd"),
    ] {
        let root = root.and_then(windows_root);
        folders.extend(root.map(|root| format!(r"{root}\{folder}")));
    }
    folders
}

/// Where to look for the OpenSSH tools on Windows, in order: the system's own, then those that Git for Windows has beside
/// `git`. Any other layout has none, and neither has an install in the root of a drive: any user can make a folder there.
pub fn windows_ssh_folders(system_root: Option<&str>, git: Option<&str>) -> Vec<String> {
    let system = system_root.and_then(windows_root);
    let system = system.map(|root| format!(r"{root}\System32\OpenSSH"));
    let install = git.and_then(|git| windows_git_install(git.trim()));
    let beside_git = install.map(|install| format!(r"{install}\usr\bin"));
    system.into_iter().chain(beside_git).collect()
}

/// The value of a variable that names a folder, without the separators at its end.
fn windows_root(value: &str) -> Option<&str> {
    let root = value.trim().trim_end_matches(['\\', '/']);
    (!root.is_empty()).then_some(root)
}

/// The folder that Git for Windows is installed in, from the place of its git: `cmd`, `bin` or `mingw64\bin` in it.
fn windows_git_install(git: &str) -> Option<String> {
    if !is_plain_absolute(git, PathRules::Windows) {
        return None;
    }
    let (drive, rest) = git.split_at(2);
    let mut parts = Vec::new();
    for part in rest.split(['\\', '/']) {
        match part {
            "" | "." => {}
            ".." => drop(parts.pop()),
            _ => parts.push(part),
        }
    }
    let is_one_of =
        |part: &str, names: &[&str]| names.iter().any(|name| part.eq_ignore_ascii_case(name));
    let _file = parts.pop()?;
    let folder = parts.pop()?;
    if !is_one_of(folder, &["cmd", "bin"]) {
        return None;
    }
    if is_one_of(folder, &["bin"]) {
        parts.pop_if(|part| is_one_of(part, &["mingw64", "mingw32", "clangarm64"]));
    }
    let drive = drive.to_ascii_uppercase();
    (!parts.is_empty()).then(|| format!(r"{drive}\{}", parts.join(r"\")))
}

/// `/x`, or `C:\x` on Windows. So never a UNC or device path there: even a look at one reaches the server it names.
fn is_plain_absolute(path: &str, rules: PathRules) -> bool {
    match (rules, path.as_bytes()) {
        (PathRules::Posix | PathRules::MacOs, [b'/', ..]) => true,
        (PathRules::Windows, [drive, b':', b'\\' | b'/', ..]) => drive.is_ascii_alphabetic(),
        _ => false,
    }
}

/// The folders to search: only plain absolute ones, each once.
pub fn usable_folders(folders: &[String], rules: PathRules) -> impl Iterator<Item = &str> {
    let mut seen = HashSet::new();
    let folders = folders.iter().map(String::as_str);
    folders.filter(move |folder| {
        let key = match rules {
            PathRules::Posix | PathRules::MacOs => (*folder).to_owned(),
            PathRules::Windows => folder.to_lowercase(),
        };
        is_plain_absolute(folder, rules) && seen.insert(key)
    })
}

/// The gits in `folders`, in order. A folder is looked at only when its turn comes. On Linux the folders are the entries
/// of PATH.
pub fn gits_in(folders: &[String]) -> impl Iterator<Item = String> {
    usable_folders(folders, HOST_RULES)
        .map(|folder| path_text(&Path::new(folder).join(FILE_NAME)))
        .filter(|git| is_executable(git))
}

/// Without a loss: every path here is made of texts.
fn path_text(path: &Path) -> String {
    path.to_string_lossy().into_owned()
}

/// A file this process may run. On Windows only an .exe: a script would run in cmd.exe, which reads the arguments again.
fn is_executable(path: &str) -> bool {
    fs::metadata(path).is_ok_and(|file| file.is_file()) && may_run(path)
}

#[cfg(windows)]
fn may_run(path: &str) -> bool {
    let extension = Path::new(path).extension();
    extension.is_some_and(|extension| extension.eq_ignore_ascii_case("exe"))
}

#[cfg(unix)]
pub(crate) fn may_run(path: &str) -> bool {
    std::ffi::CString::new(path).is_ok_and(|path| {
        // SAFETY: a valid C string.
        unsafe { libc::access(path.as_ptr(), libc::X_OK) == 0 }
    })
}

// MARK: - Search

/// A git that runs and is recent enough.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Git {
    pub path: String,
    pub version: GitVersion,
}

/// Why there is no usable git.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum ToolchainError {
    Cancelled,
    /// The only git is the shim of macOS, and the Command Line Tools are not installed.
    ToolsMissing,
    NotFound,
    /// The path is not absolute or no program, or it could not be started.
    NotExecutable(String),
    /// Older than `GitVersion::MINIMUM`.
    TooOld(GitVersion),
    /// `git --version` failed or printed something else: its output, untrimmed. It comes from an unknown program.
    UnrecognizedVersion(String),
}

/// What the search does after a git that cannot be used, where the two apps have always differed. The host chooses.
/// Missing Command Line Tools never end it.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum OnUnusable {
    /// It ends, and that is the error.
    Stop,
    /// It goes on. When no git can be used, the error is the first one.
    Next,
}

/// The first of `paths` that is a usable git. They are taken as they come: `gits_in` finds those in folders, and a path
/// that the user chose comes alone. Every path costs a `git --version`, and the shim of macOS an `xcode-select -p` too.
pub fn find(
    paths: impl IntoIterator<Item = String>,
    on_unusable: OnUnusable,
    stop_mode: StopMode,
    cancel: &CancelToken,
) -> Result<Git, ToolchainError> {
    let mut is_missing_tools = false;
    let mut first_error = None;
    for path in paths {
        match check(path, stop_mode, cancel) {
            Ok(git) => return Ok(git),
            Err(ToolchainError::ToolsMissing) => is_missing_tools = true,
            Err(error) if on_unusable == OnUnusable::Stop || error == ToolchainError::Cancelled => {
                return Err(error);
            }
            Err(error) => first_error = first_error.or(Some(error)),
        }
    }
    Err(first_error.unwrap_or(if is_missing_tools {
        ToolchainError::ToolsMissing
    } else {
        ToolchainError::NotFound
    }))
}

fn check(path: String, stop_mode: StopMode, cancel: &CancelToken) -> Result<Git, ToolchainError> {
    // In this order: the second one touches the disk.
    if !is_plain_absolute(&path, HOST_RULES) || !is_executable(&path) {
        return Err(ToolchainError::NotExecutable(path));
    }
    #[cfg(target_os = "macos")]
    let path = behind_shim(path, stop_mode, cancel)?;
    let (output, result) = capture(&path, "--version", stop_mode, cancel);
    let version = match result {
        Ok(_) => GitVersion::parse(&output),
        Err(GitError::Cancelled) => return Err(ToolchainError::Cancelled),
        Err(GitError::LaunchFailed(_)) => return Err(ToolchainError::NotExecutable(path)),
        Err(_) => None,
    };
    match version {
        None => Err(ToolchainError::UnrecognizedVersion(output)),
        Some(version) if version < GitVersion::MINIMUM => Err(ToolchainError::TooOld(version)),
        Some(version) => Ok(Git { path, version }),
    }
}

/// The git that the shim would run, when `path` is the shim or a link to it. `xcode-select -p` prints the developer
/// folder, of the Command Line Tools or of Xcode, and never opens the installer.
#[cfg(target_os = "macos")]
fn behind_shim(
    path: String,
    stop_mode: StopMode,
    cancel: &CancelToken,
) -> Result<String, ToolchainError> {
    if !fs::canonicalize(&path).is_ok_and(|real| real == Path::new("/usr/bin/git")) {
        return Ok(path);
    }
    let (output, result) = capture("/usr/bin/xcode-select", "-p", stop_mode, cancel);
    let developer = output.trim();
    match result {
        Err(GitError::Cancelled) => Err(ToolchainError::Cancelled),
        Ok(_) if developer.starts_with('/') => {
            let real = path_text(&Path::new(developer).join("usr/bin/git"));
            Ok(if is_executable(&real) { real } else { path })
        }
        _ => Err(ToolchainError::ToolsMissing),
    }
}

/// Runs `program` with one argument. Its stdout comes also when it fails.
fn capture(
    program: &str,
    arg: &str,
    stop_mode: StopMode,
    cancel: &CancelToken,
) -> (String, Result<GitOutput, GitError>) {
    let program = Path::new(program);
    // The program's own folder: it exists for sure.
    let mut command = GitCommand::new(program, program.parent().unwrap_or(program), stop_mode);
    command.args = vec![arg.into()];
    command.env = minimal_environment();
    command.timeout = Some(TIMEOUT);
    command.max_stdout_bytes = Some(MAX_OUTPUT_BYTES);
    let mut stdout = Vec::new();
    let result = command.stream(cancel, |source, bytes| {
        if source == Source::Stdout {
            stdout.extend_from_slice(bytes);
        }
    });
    (String::from_utf8_lossy(&stdout).into_owned(), result)
}

/// The home folder, English output and the system's folders.
#[cfg(unix)]
fn minimal_environment() -> Vec<(OsString, OsString)> {
    let mut env = vec![
        ("PATH".into(), "/usr/bin:/bin:/usr/sbin:/sbin".into()),
        ("LC_ALL".into(), "C".into()),
    ];
    env.extend(std::env::home_dir().map(|home| ("HOME".into(), home.into())));
    env
}

/// The home folder, English output and what a program needs to start on Windows.
#[cfg(windows)]
fn minimal_environment() -> Vec<(OsString, OsString)> {
    let variable = |name| std::env::var_os(name).filter(|value| !value.is_empty());
    let mut env = vec![("LC_ALL".into(), "C".into())];
    for name in ["SystemRoot", "windir", "TEMP", "TMP"] {
        env.extend(variable(name).map(|value| (name.into(), value)));
    }
    if let Some(root) = variable("SystemRoot") {
        let mut path = Path::new(&root).join("System32").into_os_string();
        path.push(";");
        path.push(root);
        env.push(("PATH".into(), path));
    }
    if let Some(home) = std::env::home_dir() {
        env.push(("USERPROFILE".into(), home.clone().into()));
        env.push(("HOME".into(), home.into()));
    }
    env
}
