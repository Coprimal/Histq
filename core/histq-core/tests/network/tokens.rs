//! Who gets a token. Each git writes down its arguments and its environment before it starts, and what stands in for the
//! https transport writes down what it could sign in with. So a test sees what git really had, and not what the core
//! says.

use std::cell::Cell;
use std::mem;
use std::os::unix::fs::symlink;
use std::time::{Duration, Instant};

use histq_core::base::hosts::HostingKind;
use histq_core::git_env::Credential;
use histq_core::git_env::listings::ListingError;
use histq_core::ops::network::Withheld;
use histq_core::ops::pull::{
    PullMode, PullRequest, Pulled, fetch_refspec, prune_branch, pull_branch, pull_request_diff,
    run_pull,
};
use histq_core::ops::submodules::{self, Update};
use histq_core::process::{CancelToken, GitCommand};

use super::*;
use crate::repository::{git_program, use_base};
use crate::script;

const HOST: &str = "git.histq.invalid";
const SECOND_HOST: &str = "second.histq.invalid";
const OTHER_HOST: &str = "other.histq.invalid";
const TOKEN: &str = "planted-first-0123456789";
const SECOND_TOKEN: &str = "planted-second-0123456789";
/// The git verbs that go to a remote.
const TO_REMOTES: [&str; 3] = ["fetch", "ls-remote", "push"];

/// `git remote-https <remote> <url>`. Like git's own it asks for a password for its host, then for another host, as
/// after a redirect. It serves the folder that the URL names to who has one. A refusal says all that it got.
const TRANSPORT: &str = r#"
url=$2; rest=${url#*://}; host=${rest%%/*}; user=
case "$host" in *@*) user=${host%@*}; host=${host##*@} ;; esac
ask() { { printf 'protocol=%s\nhost=%s\n' "$1" "$2"; test -z "$3" || printf 'username=%s\n' "$3"; echo; } |
  git credential fill 2>/dev/null | sed -n 's/^username=//p; s/^password=//p' | tr '\n' ' '; }
got=$(ask "${url%%://*}" "$host" "$user")
header=$(git config --get-urlmatch http.extraheader "$url")
echo "$host: $got$header" >> "$FOLDER/contacts"
elsewhere=$(ask https elsewhere.histq.invalid)
test -z "$elsewhere" || echo "elsewhere: $elsewhere" >> "$FOLDER/contacts"
if test -e "$FOLDER/refuses" || test -z "$got$header"; then
  echo "fatal: Authentication failed for '$url' $got$header" >&2
  exit 128
fi
while read -r line; do
  case "$line" in
    capabilities) printf 'connect\n\n' ;;
    "connect git-"*) echo; exec git "${line#connect git-}" "/${rest#*/}" ;;
    *) exit 0 ;;
  esac
done
"#;

/// A git that keeps a log. A file `before-<verb>` is a script that runs first.
const GIT: &str = r#"
{ echo GIT; for arg; do printf 'arg %s\n' "$arg"; done; env | sed 's/^/env /'; echo END; } >> "$FOLDER/gits"
if test -f "$FOLDER/before-$1"; then . "$FOLDER/before-$1"; fi
exec "$REAL" "$@"
"#;

/// What one git was started with.
struct Ran {
    args: Vec<String>,
    env: String,
}

impl Ran {
    fn verb(&self) -> &str {
        &self.args[0]
    }

    fn has_token(&self) -> bool {
        self.env.contains(TOKEN) || self.env.contains(SECOND_TOKEN)
    }
}

/// A repository whose remotes are on hosts.
struct Hosts {
    fixture: Fixture,
    network: Network,
}

impl Hosts {
    /// `origin` is on the host of the second account.
    fn new(name: &str) -> Self {
        let mut fixture = with_commit(name);
        let folder = fixture.folder.to_str().unwrap().to_owned();
        let real = git_program();
        let real = real.to_str().unwrap();
        let program = |script: &str| format!("FOLDER='{folder}' REAL='{real}'\n{script}");

        // Git takes its own programs from here, and any other program from `bin` first.
        let own_programs = fixture.run(&["--exec-path"]);
        let [programs, bin] = ["programs", "bin"].map(|name| fixture.folder.join(name));
        fs::create_dir(&programs).unwrap();
        fs::create_dir(&bin).unwrap();
        for entry in fs::read_dir(own_programs).unwrap() {
            let entry = entry.unwrap();
            let name = entry.file_name();
            if !name.to_str().unwrap().starts_with("git-remote-") {
                symlink(entry.path(), programs.join(name)).unwrap();
            }
        }
        for scheme in ["http", "https"] {
            let transport = programs.join(format!("git-remote-{scheme}"));
            script::write(&transport, &program(TRANSPORT));
        }
        let git = fixture.folder.join("git");
        script::write(&git, &program(GIT));
        fixture.program = git;

        let mut network = network(&fixture);
        network.credentials = vec![
            credential(HostingKind::GitHub, HOST, TOKEN),
            credential(HostingKind::GitLab, SECOND_HOST, SECOND_TOKEN),
        ];
        let user_config = format!("{folder}/user-config");
        fs::write(&user_config, "").unwrap();
        let path = network.base["PATH"].clone();
        for (name, value) in [
            ("GIT_EXEC_PATH", programs.to_str().unwrap().into()),
            ("PATH", format!("{}:{path}", bin.to_str().unwrap())),
            ("GIT_CONFIG_GLOBAL", user_config),
        ] {
            network.base.insert(name.into(), value);
        }
        use_base(&mut network);
        let hosts = Self { fixture, network };
        hosts.add("origin", SECOND_HOST);
        hosts.git(&["branch", "-q", "--set-upstream-to=origin/main"]);
        hosts.git(&["branch", "-q", "--no-track", "topic"]);
        hosts
    }

    /// A remote on `host`, with the branches `main` and `old` and the tag `v1`, which nobody here has.
    fn add(&self, name: &str, host: &str) -> PathBuf {
        let folder = add_bare(&self.fixture, name);
        let path = folder.to_str().unwrap();
        let fixture = &self.fixture;
        fixture.run(&["push", "-q", path, "main:old", "main:refs/tags/v1"]);
        fixture.run(&["remote", "add", name, &format!("https://{host}{path}")]);
        fixture.run(&[
            "fetch",
            "-q",
            path,
            &format!("refs/heads/*:refs/remotes/{name}/*"),
        ]);
        folder
    }

    /// The URL of `origin` on `host`.
    fn url(&self, host: &str) -> String {
        let path = self.fixture.folder.join("origin.git");
        format!("https://{host}{}", path.to_str().unwrap())
    }

    /// Not one of those that are logged.
    fn git(&self, args: &[&str]) {
        self.fixture.run(args);
    }

    fn write(&self, name: &str, text: &str) {
        fs::write(self.fixture.folder.join(name), text).unwrap();
    }

    /// Runs once, before the next git with that verb.
    fn before(&self, verb: &str, script: &str) {
        let script = format!("rm \"$FOLDER/before-{verb}\"\n{script}\n");
        self.write(&format!("before-{verb}"), &script);
    }

    fn start(&self) {
        for file in ["gits", "contacts"] {
            self.write(file, "");
        }
    }

    fn run<T>(&self, change: impl FnOnce(&mut Repo, &Network) -> T) -> T {
        self.start();
        self.run_prepared(&mut |_| (), |repo| change(repo, &self.network))
    }

    /// The gits have the environment of a write, as those of the apps.
    fn run_prepared<T>(
        &self,
        prepare: &mut dyn FnMut(&mut GitCommand),
        work: impl FnOnce(&mut Repo) -> T,
    ) -> T {
        let variables = self.network.env.iter();
        let variables: Vec<_> = variables
            .map(|(name, value)| (name.into(), value.into()))
            .collect();
        let mut prepare = |git: &mut GitCommand| {
            git.env.clone_from(&variables);
            prepare(git);
        };
        self.fixture.with_prepared(&mut prepare, work)
    }

    /// Those since the last start, without one that a cancel ended while it wrote itself down.
    fn gits(&self) -> Vec<Ran> {
        let log = self.read("gits");
        let mut gits: Vec<Ran> = Vec::new();
        let (mut args, mut env) = (Vec::new(), String::new());
        for line in log.lines() {
            if line == "GIT" {
                (args, env) = (Vec::new(), String::new());
            } else if line == "END" {
                let (args, env) = (mem::take(&mut args), mem::take(&mut env));
                gits.push(Ran { args, env });
            } else if let Some(arg) = line.strip_prefix("arg ") {
                args.push(arg.into());
            } else {
                env.push_str(line);
                env.push('\n');
            }
        }
        gits
    }

    /// What the transports could sign in with.
    fn contacts(&self) -> Vec<String> {
        self.read("contacts").lines().map(Into::into).collect()
    }

    fn read(&self, name: &str) -> String {
        fs::read_to_string(self.fixture.folder.join(name)).unwrap()
    }

    /// No git had a token, and no transport found one.
    fn assert_no_token(&self, what: &str) {
        for git in self.gits() {
            assert!(!git.has_token(), "{what}: {:?}", git.args);
        }
        let contacts = self.contacts();
        let has_token = |contact: &String| contact.contains("planted-");
        assert!(!contacts.iter().any(has_token), "{what}: {contacts:?}");
    }

    /// Of all gits since the start, only those that go to a remote had a token, that was `token`, and none had it in an
    /// argument. No file has one now.
    fn assert_only_token(&self, token: &str, what: &str) {
        let other = if token == TOKEN { SECOND_TOKEN } else { TOKEN };
        for git in self.gits() {
            let args = &git.args;
            assert!(!args.concat().contains("planted-"), "{what}: {args:?}");
            assert!(!git.env.contains(other), "{what}: {args:?}");
            let may_have = TO_REMOTES.contains(&git.verb());
            assert_eq!(git.has_token(), may_have, "{what}: {args:?}");
            if may_have {
                for line in git.env.lines() {
                    // Those of trace2 are off, or git would look for a file in the config of the user.
                    let is_trace = line.starts_with("env GIT_TRACE") && !line.ends_with("=0");
                    let is_trace = is_trace || line.starts_with("env GIT_CURL_VERBOSE");
                    assert!(!is_trace, "{what}: {args:?} {line}");
                }
            }
        }
        for contact in self.contacts() {
            assert!(!contact.contains(other), "{what}: {contact}");
            assert!(!contact.starts_with("elsewhere"), "{what}: {contact}");
        }
        assert_no_token_in(&self.fixture.folder, what);
        assert!(!self.fixture.folder.join("hooks").exists(), "{what}");
    }
}

/// All but the two logs of the tests.
fn assert_no_token_in(folder: &Path, what: &str) {
    for entry in fs::read_dir(folder).unwrap() {
        let path = entry.unwrap().path();
        let kind = path.symlink_metadata().unwrap().file_type();
        if kind.is_dir() {
            assert_no_token_in(&path, what);
        } else if kind.is_file() && !path.ends_with("gits") && !path.ends_with("contacts") {
            let text = String::from_utf8_lossy(&fs::read(&path).unwrap()).into_owned();
            assert!(!text.contains("planted-"), "{what}: {}", path.display());
        }
    }
}

fn credential(kind: HostingKind, host: &str, token: &str) -> Credential<'static> {
    Credential {
        kind,
        host: host.to_owned().into(),
        username: "ada".into(),
        token: token.to_owned().into(),
    }
}

/// Every operation, with the gits that it starts: with an account, and without one.
type Operation = (&'static str, [usize; 2], fn(&mut Repo, &Network) -> Done);
type Done = Result<(), OpsError>;

const OPERATIONS: [Operation; 11] = [
    ("fetch.all", [9, 4], |repo, network| {
        network::fetch_all(repo, network, true)
    }),
    ("fetch.remote", [8, 3], |repo, network| {
        network::fetch(repo, network, "origin", true)
    }),
    ("fetch.tag", [7, 2], |repo, network| {
        network::fetch_tag(repo, network, "origin", "v1")
    }),
    ("fetch.background", [18, 8], |repo, network| {
        network::background_fetch(repo, network, true).map(|tags| assert_eq!(tags.len(), 1))
    }),
    ("remote_tags.read", [9, 4], |repo, network| {
        network::remote_tags(repo, network, "origin").map(|tags| assert!(tags.is_some()))
    }),
    ("remote_tags.background", [12, 7], |repo, network| {
        network::background_tags(repo, network).map(|tags| assert_eq!(tags.len(), 1))
    }),
    ("push.branch", [6, 1], |repo, network| {
        network::push_branch(repo, network, &main_to("origin"))
    }),
    ("push.tag", [6, 1], |repo, network| {
        network::push_tag(repo, network, "origin", "v1")
    }),
    ("push.delete", [6, 1], |repo, network| {
        network::delete(repo, network, "origin", RefKind::Tag, "v1")
    }),
    ("push.rename_branch", [12, 2], |repo, network| {
        network::rename_branch(repo, network, "origin", "old", "new")
    }),
    ("push.mirror", [6, 1], |repo, network| {
        network::push_mirror(repo, network, "origin")
    }),
];

/// The same for those that are for one branch. The remote has nothing new, but each merge or rebase runs.
const PULLS: [Operation; 7] = [
    ("pull.run", [12, 2], |repo, network| {
        run_pull(repo, network, PullMode::FastForward, false, true).map(is_done)
    }),
    ("pull.run in two", [12, 7], |repo, network| {
        run_pull(repo, network, PullMode::FastForward, false, false).map(is_done)
    }),
    ("pull.run with a rebase", [14, 9], |repo, network| {
        run_pull(repo, network, PullMode::Rebase, false, false).map(is_done)
    }),
    ("fetch.refspec", [6, 1], |repo, network| {
        fetch_refspec(repo, network, "origin", "heads/main:pr/1")
    }),
    ("pull.branch", [10, 5], |repo, network| {
        let mode = PullMode::FastForward;
        pull_branch(repo, network, "topic", "origin", "main", mode, None)
    }),
    ("fetch.prune_branch", [8, 3], |repo, network| {
        prune_branch(repo, network, "origin", "gone").map(|pruned| assert!(!pruned))
    }),
    ("fetch.pull_request", [11, 6], |repo, network| {
        let main = Path::new(repo.folder).join(".git/refs/heads/main");
        let main = fs::read_to_string(main).unwrap();
        let request = PullRequest {
            source_branch: "main",
            target_branch: "main",
            source_commit: main.trim(),
            target_commit: main.trim(),
        };
        pull_request_diff(repo, network, "origin", &request).map(|diff| assert!(diff.is_empty()))
    }),
];

fn is_done(pulled: Pulled) {
    assert_eq!(pulled, Pulled::Done);
}

fn all() -> impl Iterator<Item = Operation> {
    OPERATIONS.into_iter().chain(PULLS)
}

/// Only a git that goes to the remote has the token of its host, and nothing of the other account. What the user's
/// environment and config say about traces never comes to it.
#[test]
fn each_operation_gives_a_token_only_to_the_git_that_needs_it() {
    let mut hosts = Hosts::new("tokens-each");
    let traces = [
        "GIT_TRACE",
        "GIT_TRACE_CURL",
        "GIT_TRACE_SETUP",
        "GIT_CURL_VERBOSE",
    ];
    for name in traces {
        hosts.network.base.insert(name.into(), "1".into());
    }
    let file = hosts.fixture.folder.join("trace").to_str().unwrap().into();
    hosts.network.base.insert("GIT_TRACE2_EVENT".into(), file);
    let redact = ("GIT_TRACE_REDACT".into(), "0".into());
    hosts.network.base.extend([redact]);
    use_base(&mut hosts.network);
    let mut config = "[trace2]\n\tenvVars = HISTQ_GIT_TOKEN_0\n".to_owned();
    for target in ["normalTarget", "perfTarget", "eventTarget"] {
        let file = hosts.fixture.folder.join(target);
        config += &format!("\t{target} = {}\n", file.display());
    }
    hosts.write("user-config", &config);

    for (name, [gits, _], operation) in all() {
        assert_eq!(hosts.run(operation), Ok(()), "{name}");
        hosts.assert_only_token(SECOND_TOKEN, name);
        let contacts = hosts.contacts();
        assert!(!contacts.is_empty(), "{name}");
        for contact in contacts {
            let expected = format!("{SECOND_HOST}: ada {SECOND_TOKEN} ");
            assert_eq!(contact, expected, "{name}");
        }
        assert_eq!(hosts.gits().len(), gits, "{name}");
    }
}

/// The user waits for each git.
#[test]
fn without_an_account_nobody_asks_the_gate() {
    let mut hosts = Hosts::new("tokens-none");
    hosts.network.credentials.clear();
    let own_helper = "!f() { echo username=me; echo password=own; }; f";
    let base = &mut hosts.network.base;
    base.insert("GIT_CONFIG_COUNT".into(), "2".into());
    base.insert("GIT_CONFIG_KEY_1".into(), "credential.helper".into());
    base.insert("GIT_CONFIG_VALUE_1".into(), own_helper.into());
    use_base(&mut hosts.network);
    for (name, [_, gits], operation) in all() {
        assert_eq!(hosts.run(operation), Ok(()), "{name}");
        hosts.assert_no_token(name);
        assert_eq!(hosts.gits().len(), gits, "{name}");
        let own = |contact: &String| contact.ends_with(": me own ");
        assert!(hosts.contacts().iter().any(own), "{name}");
    }
}

/// The server, or a program on the way, says all that it got.
#[test]
fn no_failure_says_a_token() {
    let mut hosts = Hosts::new("tokens-refused");
    hosts.write("refuses", "");
    let run_all = |hosts: &Hosts, token: &str| {
        for (name, _, operation) in all() {
            let result = hosts.run(|repo, network| match name {
                // It only leaves the remote out.
                "remote_tags.background" => {
                    let tags = network::background_tags(repo, network);
                    assert_eq!(tags, Ok(BTreeMap::new()));
                    Err(OpsError::NoOperation)
                }
                _ => operation(repo, network),
            });
            let said = format!("{:?}", result.unwrap_err());
            assert!(!said.contains("planted-"), "{name}: {said}");
            let is_told = name == "remote_tags.background" || said.contains("failed for");
            assert!(is_told, "{name}: {said}");
            hosts.assert_only_token(token, name);
            assert!(hosts.contacts()[0].contains(token), "{name}");
        }
    };
    run_all(&hosts, SECOND_TOKEN);

    // This one gets its token in a header, for a host that is not that of the account.
    let organization = "team.visualstudio.com";
    let azure = credential(HostingKind::AzureDevOps, "dev.azure.com", TOKEN);
    hosts.network.credentials.push(azure);
    hosts.network.credentials.remove(0);
    hosts.git(&["remote", "set-url", "origin", &hosts.url(organization)]);
    run_all(&hosts, TOKEN);
    let expected = format!("{organization}: Authorization: Bearer {TOKEN}");
    assert_eq!(hosts.contacts(), [expected]);
}

#[test]
fn a_git_that_is_late_says_no_token_and_nothing_starts_after_it() {
    let mut hosts = Hosts::new("tokens-late");
    hosts.add("second", SECOND_HOST);
    hosts.network.timeout_ms = 4000;
    for (index, verb) in [(0, "fetch"), (1, "fetch"), (3, "fetch"), (6, "push")] {
        let (name, _, operation) = OPERATIONS[index];
        hosts.before(verb, "exec sleep 60");
        let start = Instant::now();
        let result = hosts.run(operation);
        assert!(start.elapsed() < Duration::from_secs(30), "{name}");
        let late = OpsError::Git(GitError::Timeout);
        match result.unwrap_err() {
            OpsError::RemotesFailed { failures, .. } => {
                let failures = failures.into_iter().map(|failure| failure.error);
                assert!(failures.eq([late.clone(), late]), "{name}");
            }
            error => assert_eq!(error, late, "{name}"),
        }
        let gits = hosts.gits();
        let last = gits.last().unwrap();
        assert_eq!(
            last.verb(),
            verb,
            "{name}: not even the gate is asked again"
        );
        assert!(!last.args.contains(&"second".into()), "{name}");
        hosts.assert_only_token(SECOND_TOKEN, name);
    }

    // What the gate takes counts too, and no time is never "no limit". Its last git is the only one with this verb.
    let (_, _, fetch) = OPERATIONS[1];
    for (timeout, before) in [(1500, "sleep 3"), (0, "")] {
        hosts.network.timeout_ms = timeout;
        hosts.before("rev-parse", before);
        let result = hosts.run(fetch);
        assert_eq!(result, Err(OpsError::Git(GitError::Timeout)));
        assert!(hosts.gits().iter().all(|git| git.verb() != "fetch"));
    }
}

/// A cancel at each git ends the operation there, with nothing left on the disk.
#[test]
fn a_cancel_stops_at_every_git() {
    let mut hosts = Hosts::new("tokens-cancel");
    // No operation goes on to this one.
    hosts.add("second", SECOND_HOST);
    for (name, [gits, _], operation) in all() {
        for last in 0..gits {
            let cancel = CancelToken::new();
            hosts.fixture.cancel = cancel.clone();
            hosts.start();
            let made = Cell::new(0);
            let result = hosts.run_prepared(
                &mut |git| {
                    if made.replace(made.get() + 1) == last {
                        let cancel = cancel.clone();
                        git.on_started = Some(Box::new(move |_| {
                            cancel.cancel();
                            Ok(())
                        }));
                    }
                },
                |repo| operation(repo, &hosts.network),
            );
            let what = format!("{name} at {last}");
            assert_eq!(result, Err(OpsError::Git(GitError::Cancelled)), "{what}");
            assert_eq!(made.get(), last + 1, "{what}");
            let gits = hosts.gits();
            let to_remotes = |git: &&Ran| TO_REMOTES.contains(&git.verb());
            let before = gits.iter().take(last).filter(to_remotes).count();
            assert_eq!(hosts.contacts().len(), before, "{what}");
            hosts.assert_only_token(SECOND_TOKEN, &what);
        }
    }
}

/// The server has it then, whatever the user wanted meanwhile. The next git of the operation does not start.
#[test]
fn a_push_that_went_through_is_done_after_a_cancel() {
    let mut hosts = Hosts::new("tokens-done");
    let origin = hosts.fixture.folder.join("origin.git");
    let run = |hosts: &mut Hosts, operation: fn(&mut Repo, &Network) -> Done| {
        let cancel = CancelToken::new();
        hosts.fixture.cancel = cancel.clone();
        let push = Cell::new(0);
        hosts.run_prepared(
            &mut |git| {
                // The first push is the last git of the six.
                if push.replace(push.get() + 1) == 5 {
                    let cancel = cancel.clone();
                    git.on_finished = Some(Box::new(move |_| cancel.cancel()));
                }
            },
            |repo| operation(repo, &hosts.network),
        )
    };
    let tip = hosts.fixture.commit("file", "2\n", "Edit");
    let push = run(&mut hosts, |repo, network| {
        network::push_branch(repo, network, &main_to("origin"))
    });
    assert_eq!(push, Ok(()));
    assert_eq!(hash(&hosts.fixture, &origin, "main"), Some(tip));

    let (_, _, rename) = OPERATIONS[9];
    let renamed = run(&mut hosts, rename);
    assert_eq!(renamed, Err(OpsError::Git(GitError::Cancelled)));
    for branch in ["old", "new"] {
        assert!(hash(&hosts.fixture, &origin, branch).is_some());
    }
}

// MARK: - The gate

/// What becomes of a fetch and of a push.
#[derive(Clone, Debug)]
enum Expected {
    Token,
    /// Git's own error: nobody says why there was no token.
    Refused,
    Withheld(Withheld),
}

/// The keys of the user's config, those of the repository's, and what becomes of a fetch and of a push. `origin` is no
/// key, but what stands in its URL before the path.
type Row<'a> = (
    &'a [(&'a str, &'a str)],
    &'a [(&'a str, &'a str)],
    [Expected; 2],
);

#[test]
fn a_token_stays_here_when_it_could_go_elsewhere() {
    use Expected::{Refused, Token};

    let keys = |keys: &[&str]| keys.iter().map(|&key| key.into()).collect();
    let config = |names: &[&str]| {
        let keys = keys(names);
        let kept = Expected::Withheld(Withheld::RepoNetworkConfig { keys });
        [kept.clone(), kept]
    };
    let unknown = |host: &str| Expected::Withheld(Withheld::NoAccount { host: host.into() });
    let [second, other] = [SECOND_HOST, OTHER_HOST].map(|host| format!("https://{host}/"));
    let instead = format!("url.{other}.insteadOf");
    let push_instead = format!("url.{other}.pushInsteadOf");
    let header = format!("http.{second}.extraHeader");
    let port = format!("{SECOND_HOST}:8443");
    let marker = "touch \"$FOLDER/ran\"; false";
    let modules = Expected::Withheld(Withheld::SubmoduleRecursion {
        keys: keys(&["submodule.recurse"]),
    });
    let rows: [Row; 17] = [
        (&[], &[], [Token, Token]),
        // Other URLs than those in the config of the remote.
        (&[(&instead, &second)], &[], [unknown(OTHER_HOST), Refused]),
        (&[(&push_instead, &second)], &[], [Token, Refused]),
        (
            &[],
            &[(&instead, &second)],
            config(&[&format!("url.{other}.insteadof")]),
        ),
        (&[], &[("remote.origin.pushurl", &other)], [Token, Refused]),
        (
            &[],
            &[("remote.origin.url", &other)],
            [unknown(OTHER_HOST), Refused],
        ),
        (
            &[],
            &[("origin", &format!("http://{SECOND_HOST}"))],
            [Refused, Refused],
        ),
        (
            &[],
            &[("origin", &format!("https://{port}"))],
            [unknown(&port), Refused],
        ),
        (
            &[],
            &[("origin", &format!("https://x@{SECOND_HOST}"))],
            [Refused, Refused],
        ),
        // The repository's own config changes the network.
        (
            &[],
            &[("http.proxy", "http://127.0.0.1:1"), (&header, "")],
            config(&["http.proxy", &header.replace("extraH", "extrah")]),
        ),
        (
            &[],
            &[("http.sslVerify", "false"), ("remote.origin.proxy", "x")],
            config(&["remote.origin.proxy", "http.sslverify"]),
        ),
        (
            &[],
            &[("credential.helper", marker)],
            config(&["credential.helper"]),
        ),
        (
            &[],
            &[("hook.x.command", marker), ("hook.x.event", "pre-push")],
            config(&["hook.x.command", "hook.x.event"]),
        ),
        (
            &[],
            &[("include.path", "../../included")],
            config(&["http.proxy"]),
        ),
        // The environment is stronger than these, so none of them runs beside the token.
        (
            &[],
            &[
                ("core.sshCommand", marker),
                ("core.askPass", marker),
                ("core.gitProxy", marker),
                ("core.fsmonitor", marker),
            ],
            [Token, Token],
        ),
        (
            &[],
            &[("submodule.lib.url", &other), ("submodule.recurse", "true")],
            [modules.clone(), modules],
        ),
        (&[], &[("submodule.recurse", "true")], [Token, Token]),
    ];
    for (user, repo, expected) in rows {
        let hosts = Hosts::new("tokens-gate");
        hosts.write("included", "[http]\n\tproxy = x\n");
        let user_config = hosts.fixture.folder.join("user-config");
        let user_config = user_config.to_str().unwrap();
        for (key, value) in user {
            hosts.git(&["config", "--file", user_config, key, value]);
        }
        for (key, value) in repo {
            if *key == "origin" {
                let url = hosts.url(SECOND_HOST);
                let url = url.replace(second.trim_end_matches('/'), value);
                hosts.git(&["remote", "set-url", "origin", &url]);
            } else {
                hosts.git(&["config", "--add", key, value]);
            }
        }
        let [(_, _, fetch), _, _, _, _, (_, _, push), ..] = OPERATIONS[1..] else {
            unreachable!();
        };
        for (operation, expected) in [fetch, push].into_iter().zip(expected) {
            let what = format!("{user:?} {repo:?} {expected:?}");
            let result = hosts.run(operation);
            assert!(!hosts.fixture.folder.join("ran").exists(), "{what}");
            match (expected, result) {
                (Token, Ok(())) => {
                    hosts.assert_only_token(SECOND_TOKEN, &what);
                    continue;
                }
                (Refused, result @ Err(OpsError::Git(_))) => {
                    assert_eq!(class(&result), Some(FailureClass::Auth), "{what}");
                }
                (Expected::Withheld(expected), Err(OpsError::TokenWithheld { reason, error })) => {
                    assert_eq!(reason, expected, "{what}");
                    let error = Err::<(), _>(*error);
                    assert_eq!(class(&error), Some(FailureClass::Auth), "{what}");
                }
                (_, result) => panic!("{what}: {result:?}"),
            }
            hosts.assert_no_token(&what);
        }
    }
}

/// An account whose token cannot be used is still an account, and other failures than a missing password have their own
/// words.
#[test]
fn only_a_host_without_an_account_is_named() {
    let mut hosts = Hosts::new("tokens-unusable");
    let (_, _, fetch) = OPERATIONS[1];
    hosts.add("unknown", OTHER_HOST);
    let Err(OpsError::RemotesFailed { failures, .. }) = hosts.run(OPERATIONS[0].2) else {
        panic!("done");
    };
    let [RemoteFailure { remote, error }] = &failures[..] else {
        panic!("{failures:?}");
    };
    assert_eq!(remote, "unknown");
    let expected = Withheld::NoAccount {
        host: OTHER_HOST.into(),
    };
    assert!(matches!(error, OpsError::TokenWithheld { reason, .. } if *reason == expected));
    let own = format!("{SECOND_HOST}: ada {SECOND_TOKEN} ");
    assert_eq!(hosts.contacts(), [own, format!("{OTHER_HOST}: ")]);
    hosts.git(&["remote", "remove", "unknown"]);

    hosts.network.credentials[1].token = "un usable".into();
    assert_eq!(class(&hosts.run(fetch)), Some(FailureClass::Auth));

    hosts.network.credentials.clear();
    let host = SECOND_HOST.into();
    let expected = Withheld::NoAccount { host };
    for (_, _, operation) in &OPERATIONS[..2] {
        match hosts.run(operation) {
            Err(OpsError::TokenWithheld { reason, .. }) => assert_eq!(reason, expected),
            result => panic!("{result:?}"),
        }
    }
    let account = credential(HostingKind::GitLab, SECOND_HOST, SECOND_TOKEN);
    hosts.network.credentials.push(account);
    hosts.git(&["config", "http.proxy", "x"]);
    hosts.before("fetch", "echo 'fatal: no' >&2; exit 128");
    assert_eq!(class(&hosts.run(fetch)), Some(FailureClass::Other));
}

/// The gate looks right before each git, so what one of them finds does not count for the next.
#[test]
fn a_config_that_changes_between_two_gits_counts() {
    let hosts = Hosts::new("tokens-changed");
    let set_proxy = r#""$REAL" config http.proxy http://127.0.0.1:1"#;
    let expected = Withheld::RepoNetworkConfig {
        keys: vec!["http.proxy".into()],
    };
    hosts.add("second", SECOND_HOST);
    hosts.before("fetch", set_proxy);
    let Err(OpsError::RemotesFailed { failures, .. }) = hosts.run(OPERATIONS[0].2) else {
        panic!("done");
    };
    let [
        RemoteFailure {
            remote,
            error: OpsError::TokenWithheld { reason, .. },
        },
    ] = &failures[..]
    else {
        panic!("{failures:?}");
    };
    assert_eq!((&**remote, reason), ("second", &expected));
    let with_token = |hosts: &Hosts| -> Vec<bool> {
        let gits = hosts.gits();
        let gits = gits.iter().filter(|git| TO_REMOTES.contains(&git.verb()));
        gits.map(Ran::has_token).collect()
    };
    assert_eq!(with_token(&hosts), [true, false]);

    hosts.git(&["config", "--unset", "http.proxy"]);
    hosts.before("push", set_proxy);
    match hosts.run(OPERATIONS[9].2) {
        Err(OpsError::TokenWithheld { reason, .. }) => assert_eq!(reason, expected),
        result => panic!("{result:?}"),
    }
    assert_eq!(with_token(&hosts), [true, false]);

    // The list of tags after a fetch in the background is one more git that goes there.
    hosts.git(&["config", "--unset", "http.proxy"]);
    hosts.git(&["remote", "remove", "second"]);
    hosts.before("fetch", set_proxy);
    let result = hosts.run(|repo, network| network::background_fetch(repo, network, true));
    assert_eq!(with_token(&hosts), [true, false], "{result:?}");

    // Behind the last look only the host of the account can still get the token.
    hosts.git(&["config", "--unset", "http.proxy"]);
    let url = hosts.url(OTHER_HOST);
    let move_remote = format!(r#""$REAL" config remote.origin.url '{url}'"#);
    hosts.before("fetch", &move_remote);
    assert!(hosts.run(OPERATIONS[1].2).is_err());
    assert_eq!(hosts.contacts(), [format!("{OTHER_HOST}: ")]);
}

/// Then git says what is wrong with the config, and nobody knows where it goes.
#[test]
fn a_fetch_of_remotes_that_nobody_can_list_gets_no_token() {
    let hosts = Hosts::new("tokens-unlisted");
    hosts.git(&["config", "remote.origin.skipFetchAll", "maybe"]);
    let result = hosts.run(OPERATIONS[0].2);
    assert!(matches!(result, Err(OpsError::Git(_))), "{result:?}");
    let gits = hosts.gits();
    assert_eq!(gits.last().unwrap().args, ["fetch", "--prune", "--all"]);
    hosts.assert_no_token("unlisted");
}

/// The hook of the repository runs as in a push without a token, and never sees one. Its folder goes with the push.
#[test]
fn a_push_with_a_token_runs_the_hook_without_it() {
    let mut hosts = Hosts::new("tokens-hook");
    let hook = hosts.fixture.repo.join(".git/hooks/pre-push");
    fs::create_dir_all(hook.parent().unwrap()).unwrap();
    let seen = hosts.fixture.folder.join("seen");
    let write_seen = format!("{{ echo RAN; env; }} >> '{}'", seen.display());
    script::write(&hook, &write_seen);
    assert_eq!(hosts.run(OPERATIONS[9].2), Ok(()));
    hosts.assert_only_token(SECOND_TOKEN, "hook");
    let text = hosts.read("seen");
    assert_eq!(text.matches("RAN\n").count(), 2, "both pushes run it");
    assert!(!text.contains("HISTQ_GIT_"), "{text}");

    script::write(&hook, "exit 1");
    let (_, _, push) = OPERATIONS[7];
    let refused = hosts.run(push);
    assert_eq!(class(&refused), Some(FailureClass::Other));
    hosts.assert_only_token(SECOND_TOKEN, "a hook that says no");

    // What stands at the place of the folder is never used, and nobody deletes it.
    let folder = hosts.fixture.folder.join("hooks");
    fs::create_dir(&folder).unwrap();
    fs::write(folder.join("pre-push"), "exit 0").unwrap();
    let result = hosts.run(push);
    let Err(OpsError::Disk { path, .. }) = result else {
        panic!("{result:?}");
    };
    assert_eq!(Path::new(&path), folder);
    assert!(folder.join("pre-push").exists());
    hosts.network.hooks_folder = None;
    let result = hosts.run(push);
    assert!(
        matches!(result, Err(OpsError::Unsupported(_))),
        "{result:?}"
    );
    assert!(hosts.contacts().is_empty());
}

/// Git would give its whole environment to a hook of the repository that sees each ref move.
#[test]
fn no_other_hook_runs_beside_a_token() {
    let hosts = Hosts::new("tokens-other-hooks");
    let hook = hosts.fixture.repo.join(".git/hooks/reference-transaction");
    fs::create_dir_all(hook.parent().unwrap()).unwrap();
    let seen = hosts.fixture.folder.join("seen");
    script::write(&hook, &format!("env >> '{}'", seen.display()));
    // A pull runs its merge without a token, and that may run this hook.
    for (name, _, operation) in OPERATIONS.iter().chain([&PULLS[3]]) {
        if name.starts_with("fetch") {
            // The fetch brings it again.
            let delete = ["update-ref", "-d", "refs/tags/v1"];
            hosts.git(&[&["-c", "core.hooksPath=/dev/null"], &delete[..]].concat());
        }
        assert_eq!(hosts.run(operation), Ok(()), "{name}");
        hosts.git(&["rev-parse", "--verify", "-q", "refs/tags/v1"]);
        assert!(!seen.exists(), "{name}");
    }
    hosts.git(&["update-ref", "refs/heads/moved", "main"]);
    assert!(seen.exists(), "without a token it runs");
}

/// The merge or the rebase of a pull runs the hooks and the filters of the repository, so it is another git.
#[test]
fn what_runs_after_the_fetch_of_a_pull_sees_no_token() {
    for (mode, hook) in [
        (PullMode::FastForward, "post-merge"),
        (PullMode::Rebase, "pre-rebase"),
    ] {
        for is_plain in [true, false] {
            let hosts = Hosts::new("tokens-pull");
            let what = format!("{mode:?} {is_plain}");
            let fixture = &hosts.fixture;
            // What comes in passes a filter.
            let first = fixture.run(&["rev-parse", "HEAD"]);
            fixture.commit(".gitattributes", "* filter=own\n", "Filter");
            let theirs = fixture.commit("new", "1\n", "Their");
            let origin = fixture.folder.join("origin.git");
            hosts.git(&["push", "-q", origin.to_str().unwrap(), "main"]);
            hosts.git(&["reset", "-q", "--hard", &first]);
            fixture.commit("own", "1\n", "Own");
            let seen = fixture.folder.join("seen");
            let write_seen =
                |name: &str| format!("{{ echo RAN {name}; env; }} >> '{}'", seen.display());
            let hooks = fixture.repo.join(".git/hooks");
            fs::create_dir_all(&hooks).unwrap();
            // The second one sees each ref move, but not those of the fetch.
            for hook in [hook, "reference-transaction"] {
                script::write(&hooks.join(hook), &write_seen(hook));
            }
            let filter = fixture.folder.join("filter");
            script::write(&filter, &format!("{}\ncat", write_seen("filter")));
            hosts.git(&["config", "filter.own.smudge", filter.to_str().unwrap()]);

            let pulled = hosts.run(|repo, network| run_pull(repo, network, mode, false, is_plain));
            assert_eq!(pulled, Ok(Pulled::Done), "{what}");
            hosts.assert_only_token(SECOND_TOKEN, &what);
            assert_eq!(hosts.contacts().len(), 1, "{what}");
            let text = hosts.read("seen");
            for name in [hook, "reference-transaction", "filter"] {
                assert!(text.contains(&format!("RAN {name}\n")), "{what}: {name}");
            }
            assert!(!text.contains("HISTQ_GIT_"), "{what}: {text}");
            let base = ["merge-base", "--is-ancestor", &theirs, "main"];
            hosts.git(&base);
        }
    }
}

/// Git would open a window or ask in a terminal that nobody sees.
#[test]
fn without_a_program_that_refuses_to_ask_no_git_gets_a_token() {
    let mut hosts = Hosts::new("tokens-ask-pass");
    hosts.network.platform.ask_pass = None;
    for (name, _, operation) in all() {
        assert_eq!(
            hosts.run(operation),
            Err(OpsError::AskPassMissing),
            "{name}"
        );
        hosts.assert_no_token(name);
        assert!(hosts.contacts().is_empty(), "{name}");
    }
}

// MARK: - Groups of remotes

/// The groups with their members, and the one that comes back.
type Groups<'a> = (&'a [(&'a str, &'a str)], Option<&'a str>);

/// Git would start one fetch after the other without an end, so no real fetch runs here at all.
#[test]
fn a_group_that_contains_itself_starts_no_fetch() {
    let rows: [Groups; 7] = [
        (&[("origin", "origin second")], Some("origin")),
        (&[("origin", "second\torigin")], Some("origin")),
        (
            &[("origin", "second"), ("origin", "origin")],
            Some("origin"),
        ),
        (
            &[("origin", "a second"), ("a", "b second"), ("b", "x a")],
            Some("a"),
        ),
        // Git takes the name of a group with one member for that of a remote.
        (&[("origin", "origin")], None),
        (&[("origin", "a second"), ("a", "second second")], None),
        // Nobody fetches this one.
        (&[("a", "a second")], None),
    ];
    for (groups, expected) in rows {
        let hosts = Hosts::new("groups");
        hosts.add("second", SECOND_HOST);
        for (name, members) in groups {
            hosts.git(&["config", "--add", &format!("remotes.{name}"), members]);
        }
        hosts.write("before-fetch", "echo 'fatal: stopped' >&2; exit 128");
        for (name, _, fetch) in &OPERATIONS[..2] {
            let result = hosts.run(fetch);
            let gits = hosts.gits();
            let is_started = gits.iter().any(|git| git.verb() == "fetch");
            if let Some(group) = expected {
                let group = group.to_owned();
                assert_eq!(result, Err(OpsError::RemoteGroupLoop(group)), "{groups:?}");
                assert!(!is_started, "{name} {groups:?}");
            } else {
                assert!(is_started, "{name} {groups:?}: {result:?}");
            }
        }
    }
}

/// `git fetch <name>` goes to all its members, of which the gate knows nothing.
#[test]
fn a_group_gets_no_token() {
    let hosts = Hosts::new("groups-token");
    hosts.add("second", SECOND_HOST);
    hosts.add("other", OTHER_HOST);
    hosts.git(&["config", "remotes.origin", "second other"]);
    let name = "origin".to_owned();
    let expected = Withheld::RemoteGroup { name };
    match hosts.run(OPERATIONS[1].2) {
        Err(OpsError::TokenWithheld { reason, .. }) => assert_eq!(reason, expected),
        result => panic!("{result:?}"),
    }
    hosts.assert_no_token("group");
    // A push goes to the remote itself.
    assert_eq!(hosts.run(OPERATIONS[6].2), Ok(()));
    hosts.assert_only_token(SECOND_TOKEN, "push");
    assert_eq!(hosts.contacts().len(), 1);

    // Nobody clicked, so nobody goes there.
    let tags = hosts.run(|repo, network| network::background_fetch(repo, network, true));
    let Err(OpsError::RemotesFailed { failures, tags }) = tags else {
        panic!("{tags:?}");
    };
    let failed: Vec<_> = failures.iter().map(|failure| &*failure.remote).collect();
    assert_eq!(failed, ["other"]);
    assert!(tags.keys().eq(["second"]));
}

// MARK: - In the background

#[test]
fn a_background_fetch_says_what_failed_and_which_tags_there_are() {
    let mut hosts = Hosts::new("background");
    let fetch =
        |hosts: &Hosts| hosts.run(|repo, network| network::background_fetch(repo, network, true));
    let main = hosts.fixture.run(&["rev-parse", "main"]);
    let of_v1 = BTreeMap::from([("v1".to_owned(), main)]);
    hosts.add("pushes", SECOND_HOST);
    hosts.git(&["config", "remote.pushes.pushurl", "./elsewhere"]);
    let expected = BTreeMap::from([("origin".to_owned(), of_v1)]);
    assert_eq!(fetch(&hosts), Ok(expected.clone()));

    // Also when it is the only one, and never as a missing account.
    let failure = |hosts: &Hosts| match fetch(hosts) {
        Err(OpsError::RemotesFailed { failures, tags }) => (failures, tags),
        result => panic!("{result:?}"),
    };
    hosts.add("unknown", OTHER_HOST);
    let (failures, tags) = failure(&hosts);
    assert_eq!(tags, expected);
    let [RemoteFailure { remote, error }] = &failures[..] else {
        panic!("{failures:?}");
    };
    assert_eq!(remote, "unknown");
    let error = Err::<(), _>(error.clone());
    assert_eq!(class(&error), Some(FailureClass::Auth));
    for remote in ["origin", "pushes"] {
        hosts.git(&["remote", "remove", remote]);
    }
    // Without a token git asks for a password, but nothing that the repository names.
    let marker = hosts.fixture.folder.join("ran");
    let program = format!("!touch '{}'; false", marker.display());
    hosts.git(&["config", "core.askPass", &program[1..]]);
    hosts.git(&["config", "credential.helper", &program]);
    assert_eq!(failure(&hosts).0, failures);
    assert!(!marker.exists());

    // A path is none of its transports: this repository could name any.
    hosts.git(&["remote", "remove", "unknown"]);
    let path = hosts.fixture.folder.join("origin.git");
    hosts.git(&["remote", "add", "path", path.to_str().unwrap()]);
    let (failures, _) = failure(&hosts);
    assert_eq!(failures[0].remote, "path");

    hosts.git(&["config", "http.proxy", "x"]);
    let keys = vec!["http.proxy".into()];
    let refused = OpsError::Listing(ListingError::RepoSetsNetworkConfig { keys });
    assert_eq!(fetch(&hosts), Err(refused.clone()));
    let tags = hosts.run(network::background_tags);
    assert_eq!(tags, Err(refused));
    assert!(hosts.contacts().is_empty());

    hosts.git(&["config", "--unset", "http.proxy"]);
    hosts.network.timeout_ms = 0;
    let (failures, _) = failure(&hosts);
    assert_eq!(failures[0].error, OpsError::Git(GitError::Timeout));
}

// MARK: - Submodules

/// Sees the environment of what a submodule can make git run.
const SPY: &str = r#"echo "RUN $0" >> "$FOLDER/spied"; env >> "$FOLDER/spied""#;

/// A bare repository, its URL and the commit of its `main`.
type Source = (PathBuf, String, String);

impl Hosts {
    /// One on `host` with a commit that nobody here has.
    fn source(&self, name: &str, host: &str) -> Source {
        let folder = add_bare(&self.fixture, name);
        let url = format!("https://{host}{}", folder.to_str().unwrap());
        // As the usual servers.
        let allowed = ["config", "uploadpack.allowAnySHA1InWant", "true"];
        in_bare(&self.fixture, &folder, &allowed).unwrap();
        let commit = commit_there(&self.fixture, &folder, "main");
        (folder, url, commit)
    }

    /// A submodule that is not cloned.
    fn write_submodule(&self, path: &str, url: &str, commit: &str) {
        for (variable, value) in [("path", path), ("url", url)] {
            let key = format!("submodule.{path}.{variable}");
            self.git(&["config", "-f", ".gitmodules", &key, value]);
        }
        let entry = format!("160000,{commit},{path}");
        self.git(&["update-index", "--add", "--cacheinfo", &entry]);
    }

    /// One that is checked out, with hooks and a filter of its own. Gives its folder.
    fn check_out_submodule(&self, path: &str, source: &Source) -> PathBuf {
        let (folder, url, commit) = source;
        self.write_submodule(path, url, commit);
        let sub = self.fixture.repo.join(path);
        let at = sub.to_str().unwrap().to_owned();
        let own = |args: &[&str]| self.git(&[&["-C", &*at], args].concat());
        self.git(&["clone", "-q", folder.to_str().unwrap(), &at]);
        self.git(&["submodule", "-q", "absorbgitdirs", path]);
        self.git(&["config", &format!("submodule.{path}.url"), url]);
        own(&["remote", "set-url", "origin", url]);
        own(&["checkout", "-q", "--detach"]);

        let to = self.fixture.folder.to_str().unwrap();
        let spy = self.fixture.folder.join("spy");
        script::write(&spy, &format!("FOLDER='{to}'\n{SPY}\ncat"));
        own(&["config", "filter.spy.smudge", spy.to_str().unwrap()]);
        let modules = self.fixture.repo.join(".git/modules").join(path);
        for folder in ["hooks", "info"] {
            fs::create_dir_all(modules.join(folder)).unwrap();
        }
        for hook in ["post-checkout", "reference-transaction"] {
            let hook = modules.join("hooks").join(hook);
            script::write(&hook, &format!("FOLDER='{to}'\n{SPY}"));
        }
        fs::write(modules.join("info/attributes"), "* filter=spy\n").unwrap();
        sub
    }

    /// Another commit there, which changes a file. Gives its id.
    fn change_there(&self, source: &Source, text: &str) -> String {
        let work = self.fixture.folder.join("work");
        let _ = fs::remove_dir_all(&work);
        let at = work.to_str().unwrap();
        self.git(&["clone", "-q", source.0.to_str().unwrap(), at]);
        fs::write(work.join("file"), text).unwrap();
        self.git(&["-C", at, "commit", "-q", "-a", "-m", "Edit"]);
        self.git(&["-C", at, "push", "-q", "origin", "main"]);
        self.fixture.run(&["-C", at, "rev-parse", "HEAD"])
    }

    /// Only a fetch and a clone had a token, and no protocol that is for users alone. What the submodules ran saw none.
    fn assert_only_fetches_have_a_token(&self, what: &str) {
        for git in self.gits() {
            let args = &git.args;
            assert!(!args.concat().contains("planted-"), "{what}: {args:?}");
            let is_fetch = goes_to_a_submodule(&git);
            assert_eq!(git.has_token(), is_fetch, "{what}: {args:?}");
            let is_limited = git.env.contains("env GIT_PROTOCOL_FROM_USER=0\n");
            assert!(is_limited || !is_fetch, "{what}: {args:?}");
        }
        // The log of the spy is one of the files.
        assert_no_token_in(&self.fixture.folder, what);
    }

    /// The arguments of each git that goes to a remote or writes a file.
    fn steps(&self) -> Vec<String> {
        let gits = self.gits().into_iter().filter(|git| {
            let has = |arg: &str| git.args.iter().any(|other| other == arg);
            goes_to_a_submodule(git) || (has("submodule") && !has("init"))
        });
        gits.map(|git| git.args.join(" ")).collect()
    }
}

fn goes_to_a_submodule(git: &Ran) -> bool {
    let has = |arg: &str| git.args.iter().any(|other| other == arg);
    git.verb() == "fetch" || (has("update") && !has("--no-fetch"))
}

fn update_all(repo: &mut Repo, network: &Network) -> Done {
    let request = Update {
        paths: Vec::new(),
        initialize: true,
        recursive: true,
        restoring: false,
    };
    submodules::update(repo, network, &request).map(drop)
}

/// The checkout runs programs that the submodule names. Each level gets the token of its own host.
#[test]
fn only_the_fetch_or_the_clone_of_a_submodule_gets_a_token() {
    let hosts = Hosts::new("tokens-submodules");
    assert!(hosts.fixture.rules.protocol_from_user);
    let known = hosts.source("known", SECOND_HOST);
    hosts.check_out_submodule("known", &known);
    let old = hosts.change_there(&known, "2\n");
    hosts.write_submodule("known", &known.1, &old);
    let checkout = "--literal-pathspecs submodule update --checkout";
    let fetch = "fetch --no-recurse-submodules";

    assert_eq!(hosts.run(update_all), Ok(()));
    // Those of the gate, and the check of the submodule before each step in it.
    assert_eq!(hosts.gits().len(), 27);
    let steps = [
        format!("{fetch} --no-all"),
        format!("{checkout} --no-fetch -- known"),
    ];
    assert_eq!(hosts.steps(), steps);
    hosts.assert_only_fetches_have_a_token("a fetch");
    let second = format!("{SECOND_HOST}: ada {SECOND_TOKEN} ");
    assert_eq!(hosts.contacts(), [&*second]);
    let spied = hosts.read("spied");
    for program in ["spy", "post-checkout", "reference-transaction"] {
        let has_run = |line: &str| line.starts_with("RUN ") && line.ends_with(program);
        assert!(spied.lines().any(has_run), "{program}");
    }

    // One that is on no branch there any more.
    let gone = hosts.change_there(&known, "3\n");
    set_there(&hosts.fixture, &known.0, "refs/heads/main", &old);
    hosts.write_submodule("known", &known.1, &gone);
    assert_eq!(hosts.run(update_all), Ok(()));
    let steps = [
        format!("{fetch} --no-all"),
        format!("{fetch} --end-of-options origin {gone}"),
        format!("{checkout} --no-fetch -- known"),
    ];
    assert_eq!(hosts.steps(), steps);
    hosts.assert_only_fetches_have_a_token("a fetch by id");
    assert_eq!(hosts.contacts(), [&*second, &*second]);

    // A clone, and one in it from another host.
    let inner = hosts.source("inner", HOST);
    let outer = hosts.source("outer", SECOND_HOST);
    let work = hosts.fixture.folder.join("outer-work");
    let at = work.to_str().unwrap();
    hosts.git(&["clone", "-q", outer.0.to_str().unwrap(), at]);
    let entry = format!("[submodule \"in\"]\n\tpath = in\n\turl = {}\n", inner.1);
    fs::write(work.join(".gitmodules"), entry).unwrap();
    let entry = format!("160000,{},in", inner.2);
    hosts.git(&["-C", at, "add", ".gitmodules"]);
    hosts.git(&["-C", at, "update-index", "--add", "--cacheinfo", &entry]);
    hosts.git(&["-C", at, "commit", "-q", "-m", "Add in"]);
    hosts.git(&["-C", at, "push", "-q", "origin", "main"]);
    let commit = hosts.fixture.run(&["-C", at, "rev-parse", "HEAD"]);
    hosts.write_submodule("outer", &outer.1, &commit);
    assert_eq!(hosts.run(update_all), Ok(()));
    let steps = [
        format!("{checkout} --no-fetch -- known"),
        format!("{checkout} -- outer"),
        format!("{checkout} -- in"),
    ];
    assert_eq!(hosts.steps(), steps);
    hosts.assert_only_fetches_have_a_token("a clone");
    assert_eq!(
        hosts.contacts(),
        [second, format!("{HOST}: x-access-token {TOKEN} ")]
    );
    for git in hosts.gits().iter().filter(|git| git.has_token()) {
        let is_inner = git.args.last().unwrap() == "in";
        let other = if is_inner { SECOND_TOKEN } else { TOKEN };
        assert!(!git.env.contains(other), "{:?}", git.args);
    }
    let cloned = hosts.fixture.repo.join("outer/in");
    let head = ["-C", cloned.to_str().unwrap(), "rev-parse", "HEAD"];
    assert_eq!(hosts.fixture.run(&head), inner.2);
}

/// Its git folder names a folder that is gone, so git needs another one there, and nowhere else.
#[test]
fn a_submodule_that_moved_between_branches_gets_its_token() {
    let hosts = Hosts::new("tokens-moved");
    let known = hosts.source("known", SECOND_HOST);
    let sub = hosts.check_out_submodule("known", &known);
    let new = hosts.change_there(&known, "2\n");
    hosts.write_submodule("known", &known.1, &new);
    fs::remove_dir_all(sub).unwrap();
    let config = hosts.fixture.repo.join(".git/modules/known/config");
    let file = config.to_str().unwrap();
    hosts.git(&["config", "-f", file, "core.worktree", "../../../gone/known"]);
    assert_eq!(hosts.run(update_all), Ok(()));
    let second = format!("{SECOND_HOST}: ada {SECOND_TOKEN} ");
    assert_eq!(hosts.contacts(), [second]);
    hosts.assert_only_fetches_have_a_token("moved");
    let is_there = |git: &Ran| git.env.contains("env GIT_WORK_TREE=.\n");
    for git in hosts.gits() {
        let has = |arg: &str| git.args.iter().any(|other| other == arg);
        let is_look = has("--git-dir") && !has("--is-bare-repository") && !has("--show-cdup");
        if git.verb() == "fetch" || is_look {
            assert!(is_there(&git), "{:?}", git.args);
        }
        let is_elsewhere = [
            "submodule",
            "ls-files",
            "--is-bare-repository",
            "--show-cdup",
        ];
        if is_elsewhere.into_iter().any(has) {
            assert!(!is_there(&git), "{:?}", git.args);
        }
    }
}

/// Its git folder names the other place, where it was in between.
#[test]
fn a_submodule_that_moved_back_gets_its_token() {
    let hosts = Hosts::new("tokens-moved-back");
    let known = hosts.source("known", SECOND_HOST);
    hosts.check_out_submodule("known", &known);
    let new = hosts.change_there(&known, "2\n");
    hosts.write_submodule("known", &known.1, &new);
    let config = hosts.fixture.repo.join(".git/modules/known/config");
    let file = config.to_str().unwrap();
    hosts.git(&["config", "-f", file, "core.worktree", "../../../gone/known"]);
    assert_eq!(hosts.run(update_all), Ok(()));
    let second = format!("{SECOND_HOST}: ada {SECOND_TOKEN} ");
    assert_eq!(hosts.contacts(), [second]);
    hosts.assert_only_fetches_have_a_token("moved back");
}

/// Its `.git` can name the repository around it, whose remote has an account.
#[test]
fn a_submodule_without_a_repository_of_its_own_gets_no_token() {
    let hosts = Hosts::new("tokens-not-own");
    let known = hosts.source("known", SECOND_HOST);
    let sub = hosts.check_out_submodule("known", &known);
    hosts.write_submodule("known", &known.1, &hosts.change_there(&known, "2\n"));
    fs::write(sub.join(".git"), "gitdir: ../.git\n").unwrap();
    let failure = submodules::Failure {
        path: "known".into(),
        message: "known has no usable repository of its own.".into(),
    };
    let expected = OpsError::SubmodulesFailed {
        failures: vec![failure],
        skipped: Vec::new(),
    };
    assert_eq!(hosts.run(update_all), Err(expected));
    hosts.assert_no_token("around");
    assert!(hosts.steps().is_empty());
}

/// The gate is asked anew before each fetch, and no error says a token.
#[test]
fn a_submodule_that_changes_between_two_fetches_gets_no_token() {
    let hosts = Hosts::new("tokens-between");
    let known = hosts.source("known", SECOND_HOST);
    hosts.check_out_submodule("known", &known);
    let gone = hosts.change_there(&known, "2\n");
    set_there(&hosts.fixture, &known.0, "refs/heads/main", &known.2);
    hosts.write_submodule("known", &known.1, &gone);

    let file = hosts.fixture.repo.join(".git/modules/known/config");
    let config = fs::read_to_string(&file).unwrap();
    // It would run beside a token.
    let changed = format!("{config}[core]\n\tsshCommand = false\n[http]\n\tproxy = http://x\n");
    hosts.start();
    let result = hosts.run_prepared(
        &mut |git| {
            let (file, changed) = (file.clone(), changed.clone());
            git.on_finished = Some(Box::new(move |finished| {
                if finished.verb == "fetch" {
                    fs::write(file, changed).unwrap();
                }
            }));
        },
        |repo| update_all(repo, &hosts.network),
    );
    let said = format!("{:?}", result.unwrap_err());
    assert!(said.contains("Authentication failed"), "{said}");
    assert!(!said.contains("planted-"), "{said}");
    let gits = hosts.gits();
    let fetches = gits.iter().filter(|git| git.verb() == "fetch");
    let had_token: Vec<_> = fetches.map(Ran::has_token).collect();
    assert_eq!(had_token, [true, false]);

    // A refusal says all that the transport got.
    fs::write(&file, config).unwrap();
    hosts.write("refuses", "");
    let said = format!("{:?}", hosts.run(update_all).unwrap_err());
    assert!(said.contains("Authentication failed"), "{said}");
    assert!(!said.contains("planted-"), "{said}");
    hosts.assert_only_fetches_have_a_token("a refusal");
}
