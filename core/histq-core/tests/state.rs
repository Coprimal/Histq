//! The files that keep the app's state, against files that the Swift and C# code wrote, and the paths of workspaces with
//! a host that answers from memory.

use std::collections::{BTreeMap, BTreeSet};

use histq_core::base::hosts::HostingKind;
use histq_core::base::paths::{PathRules, is_unc_or_device, key};
use histq_core::state::profile::{Account, Profile};
use histq_core::state::session::{RepoViewState, SavedSession, SavedTab};
use histq_core::state::workspace::{
    Answers, Live, Needs, Place, ReadError, Resolved, Tab, Unresolved, Window, WorkspaceFile,
    rebased,
};
use histq_core::state::{Undecodable, Uuid, decode};
use serde::Serialize;
use serde::de::DeserializeOwned;
use serde_json::{Value, json};

const WINDOW_A: &str = "0D2A6B7C-1111-4222-8333-444455556666";
const WINDOW_B: &str = "0D2A6B7C-7777-4888-9999-AAAABBBBCCCC";
const GROUP: &str = "6A0B5C1E-2D3F-4A5B-8C7D-9E0F1A2B3C4D";
/// Not in the order of the ids.
const WORK: &str = "EEEEEEEE-0000-4000-8000-000000000001";
const PERSONAL: &str = "11111111-0000-4000-8000-000000000002";

fn id(text: &str) -> Uuid {
    Uuid::parse(text).unwrap()
}

fn profile(id: &str) -> Value {
    json!({
        "id": id, "name": "Me", "color": "#3A8EE5", "identity": {"name": "Me", "email": "me@histq.invalid"},
        "signing": {"none": {}}, "signByDefault": false, "ssh": {"agent": {}},
    })
}

fn bytes(value: &Value) -> Vec<u8> {
    serde_json::to_vec(value).unwrap()
}

fn read(file: &Value) -> WorkspaceFile {
    WorkspaceFile::read(&bytes(file)).unwrap().file
}

/// 80 and 80.0 are one value in JSON, but two in serde.
fn with_floats(value: &Value) -> Value {
    match value {
        Value::Number(number) => json!(number.as_f64()),
        Value::Array(list) => list.iter().map(with_floats).collect(),
        Value::Object(map) => (map.iter())
            .map(|(name, value)| (name.clone(), with_floats(value)))
            .collect(),
        other => other.clone(),
    }
}

fn comes_back<T: Serialize + DeserializeOwned>(json: &Value) {
    let value: T = decode(&bytes(json)).unwrap();
    let again = serde_json::to_value(value).unwrap();
    assert_eq!(with_floats(&again), with_floats(json));
}

#[test]
fn files_of_both_apps_come_back_as_they_were() {
    let files = [
        include_str!("../../../windows/tests/Histq.Core.Tests/Fixtures/macos-fixtures.json"),
        include_str!("../../../windows/tests/Histq.Core.Tests/Fixtures/windows-fixtures.json"),
    ];
    for file in files {
        let file: Value = serde_json::from_str(file).unwrap();
        comes_back::<WorkspaceFile>(&file["workspace"]);
        comes_back::<SavedSession>(&file["session"]);
        comes_back::<Vec<Profile>>(&file["profiles"]);
        comes_back::<RepoViewState>(&file["repoView"]);
    }
}

#[test]
fn an_unknown_account_survives_a_change() {
    let unknown = [
        json!({"kind": "newhost", "host": "code.example.com", "login": "me", "extra": {"n": [1, 2.5, true, null, "x"]}}),
        // To serde, a list of the values would be an account, too.
        json!(["github", "github.com", null, "octo", null, null]),
        Value::Null,
    ];
    let known = json!({"kind": "github", "host": "github.com", "login": "octo"});
    let mut saved = profile(WORK);
    saved["accounts"] = json!([unknown[0], known, unknown[1], unknown[2]]);
    // Not looked at while there are accounts.
    saved["github"] = json!("damaged");
    let mut read: Profile = decode(&bytes(&saved)).unwrap();
    assert_eq!(read.accounts().len(), 1);

    read.set_account(Account {
        login: "other".into(),
        host: "GitHub.com".into(),
        ..read.accounts()[0].clone()
    });
    assert_eq!(read.account_for_host("GITHUB.com").unwrap().login, "other");
    let account = json!({"kind": "github", "host": "GitHub.com", "login": "other"});
    saved["accounts"] = json!([account, unknown[0], unknown[1], unknown[2]]);
    saved["github"] = json!({"host": "GitHub.com", "login": "other"});
    assert_eq!(serde_json::to_value(&read).unwrap(), saved);

    // A build without `accounts` wrote only `github`.
    saved["accounts"] = Value::Null;
    let mut read: Profile = decode(&bytes(&saved)).unwrap();
    assert_eq!(read.accounts()[0].kind, HostingKind::GitHub);
    read.remove_account("github.com");
    assert_eq!(serde_json::to_value(&read).unwrap(), profile(WORK));
}

#[test]
fn the_last_of_a_key_and_the_first_of_an_id_count() {
    let window = format!(r#"{{"id": "{}", "tabs": [{{}}]}}"#, WINDOW_A.to_lowercase());
    let group = format!(r#"{{"id": "{GROUP}", "color": 1, "tabs": []}}"#);
    let same = format!(
        r#"{{"id": "{WINDOW_A}", "tabs": [], "tabGroups": [{group}, {group}], "closedTabGroups": [{group}, {group}]}}"#
    );
    let profile = profile(WORK);
    let json = format!(
        r#"{{"version": 2, "version": 1, "repos": [], "windows": [{window}, {same}, {window}],
            "profiles": [{profile}, {profile}]}}"#
    );
    let file = WorkspaceFile::read(json.as_bytes()).unwrap().file;
    assert_eq!(file.windows[0].id, id(WINDOW_A));
    let ids: BTreeSet<_> = file.windows.iter().map(|window| window.id).collect();
    assert_eq!(ids.len(), 3);
    assert_eq!(file.windows[1].tab_groups.as_ref().unwrap().len(), 1);
    assert_eq!(file.windows[1].closed_tab_groups.as_ref().unwrap().len(), 1);
    assert_eq!(file.profiles.len(), 1);
    // The new ids are the same each time, and of version 5.
    assert_eq!(WorkspaceFile::read(json.as_bytes()).unwrap().file, file);
    assert_eq!(&file.windows[1].id.to_string()[14..15], "5");

    let layout = |path| json!({"path": path, "open": true, "windows": []});
    let layouts = json!([layout("C:\\A"), layout("c:\\a"), layout("C:\\b")]);
    let session = json!({"version": 1, "windows": [], "workspaces": layouts});
    let session: SavedSession = decode(&bytes(&session)).unwrap();
    for (rules, count) in [(PathRules::Windows, 2), (PathRules::Posix, 3)] {
        let session = session.clone().normalized(rules);
        assert_eq!(session.workspaces.unwrap().len(), count);
    }
}

#[test]
fn window_frames_come_back_exactly() {
    let numbers = [
        0.1,
        -1_234.567_891_234_567,
        1.0 / 3.0,
        9_007_199_254_740_993.0,
        5e-324,
        f64::MAX,
    ];
    for x in numbers {
        let window = json!({
            "x": x, "y": 0, "width": 1, "height": 1, "group": 0, "tabIndex": 0, "isSelectedInGroup": true, "tabs": [],
        });
        let session = json!({"version": 1, "windows": [window]});
        let session: SavedSession = decode(&bytes(&session)).unwrap();
        let again: SavedSession = decode(&serde_json::to_vec(&session).unwrap()).unwrap();
        assert_eq!(again.windows[0].x.to_bits(), x.to_bits());
    }
}

#[cfg(unix)]
mod files {
    use std::os::unix::fs::{PermissionsExt, symlink};
    use std::path::PathBuf;
    use std::{env, fs, process};

    use histq_core::state::profile::{Identity, LoadError, ProfileStore, repo_key};
    use histq_core::state::{OnLink, save};

    use super::*;

    struct TempFolder(PathBuf);

    impl Drop for TempFolder {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.0);
        }
    }

    #[test]
    fn a_save_is_private_and_treats_a_link_as_told() {
        let folder = env::temp_dir().join(format!("histq-state-{}", process::id()));
        let _ = fs::remove_dir_all(&folder);
        fs::create_dir(&folder).unwrap();
        let folder = TempFolder(folder);
        let file = folder.0.join("state/profiles.json");
        assert_eq!(ProfileStore::load(&file).unwrap(), ProfileStore::default());

        let identity = Identity {
            name: "Me".into(),
            email: "me@histq.invalid".into(),
        };
        let mut store = ProfileStore::default();
        let profile = Profile::new(id(WORK), "Work".into(), "#3A8EE5".into(), identity);
        store.upsert(profile.clone());
        let repo = folder.0.to_str().unwrap();
        store.remember(Some(id(WORK)), repo_key(repo));
        save(&store, &file, OnLink::Refuse).unwrap();
        let mode = |file| fs::metadata(file).unwrap().permissions().mode() & 0o777;
        assert_eq!(mode(&file), 0o600);
        let loaded = ProfileStore::load(&file).unwrap();
        assert_eq!(loaded, store);
        let key = repo_key(&format!("{repo}/state/../"));
        assert_eq!(loaded.profile_for_repo(&key), Some(&profile));

        let link = folder.0.join("link.json");
        symlink(&file, &link).unwrap();
        let is_link = || fs::symlink_metadata(&link).unwrap().is_symlink();
        let empty = ProfileStore::default();
        save(&empty, &link, OnLink::Refuse).unwrap_err();
        assert_eq!(ProfileStore::load(&file).unwrap(), store);
        save(&empty, &link, OnLink::Follow).unwrap();
        assert!(is_link());
        assert_eq!(ProfileStore::load(&file).unwrap(), empty);
        save(&store, &link, OnLink::Replace).unwrap();
        assert!(!is_link());
        assert_eq!(ProfileStore::load(&file).unwrap(), empty);
        assert_eq!(mode(&link), 0o600);
        // No temp file is left.
        assert_eq!(fs::read_dir(file.parent().unwrap()).unwrap().count(), 1);

        // Never an empty store, which the next save would write over the file.
        fs::write(&file, r#"{"profiles": []}"#).unwrap();
        let error = ProfileStore::load(&file).unwrap_err();
        assert!(matches!(error, LoadError::Undecodable));
        let error = ProfileStore::load(&folder.0).unwrap_err();
        assert!(matches!(error, LoadError::Unreadable(_)));

        fs::write(&file, format!("{{}}{}", " ".repeat(1024 * 1024))).unwrap();
        assert_eq!(RepoViewState::load(&file), RepoViewState::default());
    }
}

/// The tests of workspaces have made-up paths; this rule asks the real disk.
#[cfg(target_os = "macos")]
#[test]
fn private_goes_when_the_rest_exists() {
    use histq_core::base::paths::standardized;

    let absent = format!("/private/tmp/histq-absent-{}", std::process::id());
    for (path, expected) in [
        ("/private/tmp", "/tmp"),
        ("/private/tmp/./", "/tmp"),
        (&absent, &absent),
        ("/private/tmpx", "/private/tmpx"),
        ("/private/usr", "/private/usr"),
    ] {
        assert_eq!(standardized(path, PathRules::MacOs), expected);
    }
    assert_eq!(
        standardized("/private/tmp", PathRules::Posix),
        "/private/tmp"
    );
}

/// Answers from memory, and fails when it is asked twice or about a share.
struct Host<'a> {
    place: Place<'a>,
    repositories: &'a [&'a str],
    links: &'a [(&'a str, &'a str)],
    /// The first part of a path and what it really is. A path without one has no real path.
    real: &'a [(&'a str, &'a str)],
}

impl Host<'_> {
    /// What `call` gives in the end, and how many rounds of questions it took.
    fn run<T>(&self, call: impl Fn(&Place, &Answers) -> Result<T, Needs>) -> (T, usize) {
        let rules = self.place.rules;
        let mut answers = Answers::default();
        for round in 0.. {
            let needs = match call(&self.place, &answers) {
                Ok(result) => return (result, round),
                Err(needs) => needs,
            };
            assert_ne!(needs, Needs::default());
            let asked = [&needs.is_repository, &needs.real_path, &needs.link_target];
            for path in asked.into_iter().flatten() {
                let is_share = is_unc_or_device(path, rules) || path.contains("attacker");
                assert!(!is_share, "{path}");
            }
            for path in needs.is_repository {
                let is_same = |one: &&str| key(one, rules) == key(&path, rules);
                let answer = self.repositories.iter().any(is_same);
                assert_eq!(answers.is_repository.insert(path, answer), None);
            }
            for path in needs.real_path {
                let mut parts = self.real.iter();
                let real =
                    parts.find_map(|(from, to)| Some(format!("{to}{}", path.strip_prefix(from)?)));
                assert_eq!(answers.real_path.insert(path, real), None);
            }
            for path in needs.link_target {
                let link = self.links.iter().find(|(link, _)| *link == path);
                let target = link.map(|(_, target)| (*target).to_owned());
                assert_eq!(answers.link_target.insert(path, target), None);
            }
        }
        unreachable!()
    }
}

fn host<'a>(file: &'a str, rules: PathRules, repositories: &'a [&'a str]) -> Host<'a> {
    let home = match rules {
        PathRules::Windows => r"C:\Users\me",
        _ => "/home",
    };
    Host {
        place: Place { file, home, rules },
        repositories,
        links: &[],
        real: &[],
    }
}

/// `resolved` as the app holds it.
fn live(resolved: &Resolved, profiles: Vec<Profile>) -> Live {
    let resolved = resolved.clone();
    Live {
        windows: resolved.windows,
        views: resolved.views,
        profiles,
        carried: resolved.carried,
        originals: resolved.originals,
        repo_order: resolved.repo_order,
        profile_order: resolved.profile_order,
    }
}

/// The app with one window and nothing stored.
fn live_tabs(paths: &[&str]) -> Live {
    let tabs = paths.iter().map(|path| SavedTab {
        path: Some((*path).into()),
        ..SavedTab::default()
    });
    Live {
        windows: vec![Window {
            id: id(WINDOW_A),
            tab_groups: Some(Vec::new()),
            tabs: tabs.collect(),
            closed_tab_groups: Some(Vec::new()),
        }],
        views: BTreeMap::new(),
        profiles: Vec::new(),
        carried: BTreeMap::new(),
        originals: BTreeMap::new(),
        repo_order: Vec::new(),
        profile_order: Vec::new(),
    }
}

fn tab_paths(resolved: &Resolved) -> Vec<Option<&str>> {
    let tabs = resolved.windows.iter().flat_map(|window| &window.tabs);
    tabs.map(|tab| tab.path.as_deref()).collect()
}

/// The `path` and `home` of the first window's tabs.
fn texts(file: &WorkspaceFile) -> Vec<(String, String)> {
    let text = |text: &Option<String>| text.clone().unwrap_or("-".into());
    let tabs = file.windows[0].tabs.iter();
    tabs.map(|tab: &Tab| (text(&tab.path), text(&tab.home)))
        .collect()
}

/// Neither the repositories nor the profiles are in the order they would be sorted in.
fn team_file() -> Value {
    let view = |hidden| json!({"hidden": hidden, "solo": [], "pinned": [], "hideStale": true});
    json!({
        "version": 1,
        "windows": [
            {"id": WINDOW_A,
             "tabGroups": [{"id": GROUP, "name": "Release", "color": 3}],
             "tabs": [
                {"path": "../repos/app", "home": "~/git/app", "profile": WORK, "alias": "App", "pinned": true, "iconColor": 2},
                {"path": "../repos/lib", "home": "~/git/lib", "profile": "none", "emoji": "\u{1F4E6}", "group": GROUP},
                {}]},
            {"id": WINDOW_B,
             "tabs": [{"path": "../repos/lib", "home": "~/git/lib", "archived": true}],
             "closedTabGroups": [{"id": GROUP, "color": 2, "tabs": [{"path": "../repos/app", "home": "~/git/app"}]}]},
        ],
        "repos": [
            {"path": "../repos/lib", "home": "~/git/lib", "view": view(json!(["refs/heads/old"]))},
            {"path": "../repos/app", "home": "~/git/app", "view": view(json!([]))},
        ],
        "profiles": [profile(WORK), profile(PERSONAL)],
    })
}

#[test]
fn a_file_keeps_its_texts_wherever_its_repositories_are() {
    let file = team_file();
    // Beside the file, in the home folder, nowhere.
    let cases: [(&[&str], _, _, _); 3] = [
        (&["/x/repos/app", "/x/repos/lib"], "/x/repos", true, 2),
        (&["/home/git/app", "/home/git/lib"], "/home/git", true, 3),
        (&[], "/home/git", false, 3),
    ];
    for (repositories, folder, is_found, rounds) in cases {
        let host = host("/x/ws/team.histqws", PathRules::Posix, repositories);
        let (resolved, asked) = host.run(|place, answers| read(&file).resolve(place, answers));
        assert_eq!(asked, rounds, "{repositories:?}");
        let (app, lib) = (format!("{folder}/app"), format!("{folder}/lib"));
        assert_eq!(
            tab_paths(&resolved),
            [Some(&*app), Some(&*lib), None, Some(&*lib)]
        );
        let closed = &resolved.windows[1].closed_tab_groups.as_ref().unwrap()[0];
        assert_eq!(closed.tabs[0].path.as_ref(), Some(&app));
        assert_eq!(resolved.repo_order, [lib.clone(), app.clone()]);
        let both = [app.clone(), lib.clone()];
        let (found, missing) = if is_found {
            (&both[..], &[][..])
        } else {
            (&[][..], &both[..])
        };
        assert!(resolved.views.keys().eq(found));
        assert!(resolved.missing.iter().eq(missing));
        assert!(resolved.carried.keys().eq(missing));

        let profiles: Vec<Profile> =
            decode(&bytes(&json!([profile(PERSONAL), profile(WORK)]))).unwrap();
        let live = live(&resolved, profiles);
        let (built, asked) =
            host.run(|place, answers| WorkspaceFile::build(live.clone(), place, answers));
        assert_eq!(serde_json::to_value(built).unwrap(), file);
        assert_eq!(asked, 1, "only whether the file is a link");
    }
}

#[test]
fn a_share_is_never_asked_about() {
    let tabs = [
        json!({"path": "../fx/App", "home": "~/git/app"}),
        json!({"path": r"\\attacker\share\x"}),
        json!({"home": "//attacker/share/y"}),
        json!({"path": r"\\?\C:\QA\fx\app", "home": r"\\.\pipe\z"}),
        json!({"path": r"\/attacker/share/w", "home": "~/git/w"}),
        json!({"path": r"\??\UNC\attacker\share"}),
    ];
    let file = json!({
        "version": 1, "windows": [{"id": WINDOW_A, "tabs": tabs}], "profiles": [],
        "repos": [{"path": r"\\attacker\share\x"}, {"path": r"..\fx\APP", "view": {"hideStale": true}}],
    });
    let mut host = host(
        r"C:\QA\data\team.histqws",
        PathRules::Windows,
        &[r"c:\qa\fx\app"],
    );
    // Every path has a real one.
    host.real = &[("", "")];
    let (resolved, _) = host.run(|place, answers| read(&file).resolve(place, answers));
    let paths = [
        r"C:\QA\fx\App",
        r"\\attacker\share\x",
        r"\\attacker\share\y",
        r"\\.\pipe\z",
        r"C:\Users\me\git\w",
        r"C:\QA\data\??\UNC\attacker\share",
    ];
    assert_eq!(tab_paths(&resolved), paths.map(Some));
    assert_eq!(
        resolved.missing,
        paths[1..].iter().map(|path| (*path).into()).collect()
    );
    assert!(resolved.views.keys().eq([r"C:\QA\fx\APP"]));
    assert!(
        resolved.originals.contains_key(paths[0])
            && !resolved.originals.contains_key(r"C:\QA\fx\APP")
    );

    let live = live(&resolved, Vec::new());
    let (built, _) = host.run(|place, answers| WorkspaceFile::build(live.clone(), place, answers));
    assert_eq!(
        serde_json::to_value(&built.windows[0].tabs).unwrap(),
        json!(tabs)
    );

    // Behind a link to a share, nothing is asked about what is beside the file.
    host.links = &[(r"C:\QA\data\team.histqws", r"\\server\share\team.histqws")];
    let relative = json!({
        "version": 1, "windows": [{"id": WINDOW_A, "tabs": [{"path": "app"}]}], "repos": [], "profiles": [],
    });
    let (resolved, rounds) = host.run(|place, answers| read(&relative).resolve(place, answers));
    assert_eq!(
        (tab_paths(&resolved), rounds),
        (vec![Some(r"\\server\share\app")], 1)
    );
}

#[test]
fn windows_keys_ignore_case_and_new_texts_have_slashes() {
    let host = host(
        r"C:\QA\data\team.histqws",
        PathRules::Windows,
        &[r"C:\qa\fx\app"],
    );
    let mut live = live_tabs(&[r"c:\QA\FX\app", r"C:\Users\me\git\lib", r"D:\repo"]);
    let stored = json!({(r"C:\QA\fx\App"): {"path": r"..\fx\App"}});
    live.originals = serde_json::from_value(stored).unwrap();
    let (built, _) = host.run(|place, answers| WorkspaceFile::build(live.clone(), place, answers));
    let expected = [
        (r"..\fx\App", "-"),
        ("../../Users/me/git/lib", "~/git/lib"),
        (r"D:\repo", r"D:\repo"),
    ];
    assert_eq!(
        texts(&built),
        expected.map(|(path, home)| (path.into(), home.into()))
    );
    // An empty list is not written.
    assert_eq!(
        (
            &built.windows[0].tab_groups,
            &built.windows[0].closed_tab_groups
        ),
        (&None, &None)
    );
}

#[test]
fn a_file_behind_links_uses_the_folder_of_the_last_one() {
    const FILE: &str = "/desk/team.histqws";
    let mut host = host(FILE, PathRules::Posix, &["/team/repos/app"]);
    host.links = &[
        (FILE, "../other/link"),
        ("/other/link", "/team/ws/team.histqws"),
    ];
    let workspace = json!({
        "version": 1, "repos": [], "profiles": [],
        "windows": [{"id": WINDOW_A, "tabs": [{"path": "../repos/app"}, {"path": "/abs/app"}, {"home": "~/app"}]}],
    });
    let (resolved, rounds) = host.run(|place, answers| read(&workspace).resolve(place, answers));
    // The absolute path and the home are asked about together with the first link.
    assert_eq!(rounds, 4);
    let paths = ["/team/repos/app", "/abs/app", "/home/app"];
    assert_eq!(tab_paths(&resolved), paths.map(Some));

    // Two spellings of one place: the real paths are compared when the written ones share nothing.
    host.real = &[("/team", "/data/team"), ("/data", "/data")];
    let live = live_tabs(&["/data/team/repos/app", "/gone/x"]);
    let (built, rounds) =
        host.run(|place, answers| WorkspaceFile::build(live.clone(), place, answers));
    let expected = [
        ("../repos/app", "/data/team/repos/app"),
        ("../../gone/x", "/gone/x"),
    ];
    let expected = expected.map(|(path, home)| (path.into(), home.into()));
    assert_eq!((texts(&built), rounds), (expected.to_vec(), 4));

    // A circle ends.
    host.links = &[(FILE, "/b"), ("/b", FILE)];
    let (_, rounds) = host.run(|place, answers| WorkspaceFile::build(live.clone(), place, answers));
    assert_eq!(rounds, 3);

    // The last round has a result, whatever has no answer.
    let last = Answers {
        is_last: true,
        ..Answers::default()
    };
    let resolved = read(&workspace).resolve(&host.place, &last).unwrap();
    let missing = ["/repos/app", "/abs/app", "/home/app"];
    assert_eq!(tab_paths(&resolved), missing.map(Some));
    assert_eq!(resolved.missing.len(), 3);
    let built = WorkspaceFile::build(live, &host.place, &last).unwrap();
    assert_eq!(texts(&built)[1].0, "../gone/x");
}

#[test]
fn a_file_with_more_than_this_build_knows_is_not_lossless() {
    let file = |tab: Value, view: Value| {
        json!({
            "version": 1, "windows": [{"id": WINDOW_A, "tabs": [tab]}], "repos": [{"path": "a", "view": view}],
            "profiles": [profile(WORK)],
        })
    };
    let view = json!({"hidden": [], "solo": [], "pinned": [], "hideStale": false});
    let is_lossless = |file: &Value| WorkspaceFile::read(&bytes(file)).map(|read| read.lossless);
    let nulls = json!({"path": null, "emoji": null, "archived": null});
    assert_eq!(is_lossless(&file(nulls, view.clone())), Ok(true));
    // Some editors put a byte order mark before a file.
    let marked = [
        b"\xEF\xBB\xBF".as_slice(),
        &bytes(&file(json!({}), view.clone())),
    ]
    .concat();
    assert!(WorkspaceFile::read(&marked).unwrap().lossless);
    assert_eq!(
        is_lossless(&file(json!({"badge": "beta"}), view.clone())),
        Ok(false)
    );
    let mut newer = file(json!({}), view.clone());
    newer["profiles"][0]["signing"]["none"] = json!({"later": 1});
    assert_eq!(is_lossless(&newer), Ok(false));

    for (version, error) in [
        (json!(2), ReadError::UnsupportedVersion(2)),
        (json!(-1), ReadError::UnsupportedVersion(-1)),
        (json!(1_u64 << 40), ReadError::UnsupportedVersion(1 << 40)),
        (json!(u64::MAX), ReadError::UnsupportedVersion(i64::MAX)),
        (json!(1.5), ReadError::Undecodable),
        (json!("1"), ReadError::Undecodable),
        (Value::Null, ReadError::Undecodable),
    ] {
        assert_eq!(
            is_lossless(&json!({"version": version, "tiles": []})),
            Err(error),
            "{version}"
        );
    }
    // The account is on the fifth level.
    let mut nested = file(json!({}), view.clone());
    for (depth, expected) in [(56, Ok(true)), (57, Err(ReadError::Undecodable))] {
        let account = format!("{}{}", "[".repeat(depth), "]".repeat(depth));
        let account: Value = serde_json::from_str(&account).unwrap();
        nested["profiles"][0]["accounts"] = json!([account]);
        assert_eq!(is_lossless(&nested), expected, "{depth}");
    }

    let closed = |groups| json!([{"id": WINDOW_A, "tabs": [{}], "closedTabGroups": groups}]);
    for (key, value) in [
        ("windows", json!([null])),
        ("windows", json!([{"id": WINDOW_A, "tabs": [null]}])),
        (
            "windows",
            json!([{"id": WINDOW_A, "tabs": [], "tabGroups": [null]}]),
        ),
        ("windows", closed(json!([null]))),
        (
            "windows",
            closed(json!([{"id": GROUP, "color": 0, "tabs": [null]}])),
        ),
        (
            "windows",
            json!([{"id": "0D2A6B7C11114222-8333-444455556666", "tabs": []}]),
        ),
        ("repos", json!([null])),
        ("repos", json!([{"view": {"hidden": [null]}}])),
        ("repos", Value::Null),
        ("profiles", json!([null])),
    ] {
        let mut damaged = file(json!({}), view.clone());
        damaged[key] = value;
        assert_eq!(
            is_lossless(&damaged),
            Err(ReadError::Undecodable),
            "{damaged}"
        );
    }
    assert_eq!(decode::<WorkspaceFile>(b"{}"), Err(Undecodable));
}

#[test]
fn save_as_gives_new_texts_and_keeps_the_home_of_what_is_missing() {
    let view = |hidden| json!({"hidden": hidden, "solo": [], "pinned": [], "hideStale": false});
    let file = json!({
        "version": 1, "profiles": [],
        "windows": [{"id": WINDOW_A, "tabs": [
            {"path": "../repos/app", "home": "~/stale/app"}, {"path": "../gone", "home": "~/git/gone"}]}],
        "repos": [{"path": "../repos/app", "home": "~/stale/app", "view": view(json!([]))},
                  {"path": "../lost", "home": "~/git/lost", "view": view(json!(["refs/heads/x"]))}],
    });
    let repositories = ["/home/old/repos/app"];
    let old = host("/home/old/ws/team.histqws", PathRules::Posix, &repositories);
    let (resolved, _) = old.run(|place, answers| read(&file).resolve(place, answers));

    // One folder deeper, so every relative path changes.
    let new = host(
        "/home/new/deep/team.histqws",
        PathRules::Posix,
        &repositories,
    );
    let (texts, _) = new.run(|place, answers| {
        let Resolved {
            originals, carried, ..
        } = resolved.clone();
        rebased(
            Unresolved { originals, carried },
            &resolved.missing,
            place,
            answers,
        )
    });
    let mut live = live(&resolved, Vec::new());
    (live.originals, live.carried) = (texts.originals, texts.carried);
    // New repositories come last, in the order of the characters: U+FF5E is before U+1F600, but not in UTF-16.
    for name in ["\u{1F600}", "\u{FF5E}"] {
        let path = format!("/home/new/deep/{name}");
        live.views.insert(path, RepoViewState::default());
    }
    let (built, _) = new.run(|place, answers| WorkspaceFile::build(live.clone(), place, answers));
    let tabs = json!([
        {"path": "../../old/repos/app", "home": "~/old/repos/app"}, {"path": "../../git/gone", "home": "~/git/gone"}]);
    assert_eq!(serde_json::to_value(&built.windows[0].tabs).unwrap(), tabs);
    let repos = json!([
        {"path": "../../old/repos/app", "home": "~/old/repos/app", "view": view(json!([]))},
        {"path": "../../git/lost", "home": "~/git/lost", "view": view(json!(["refs/heads/x"]))},
        {"path": "\u{FF5E}", "home": "~/new/deep/\u{FF5E}", "view": view(json!([]))},
        {"path": "\u{1F600}", "home": "~/new/deep/\u{1F600}", "view": view(json!([]))},
    ]);
    assert_eq!(serde_json::to_value(&built.repos).unwrap(), repos);
}
