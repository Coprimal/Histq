//! Who Histq acts as in a tab: the commit identity, the signing, the SSH key and the accounts on code hosts; and the
//! file that keeps the profiles. It holds no secrets: tokens are in the system's store, keys stay where they are.

use std::collections::{BTreeMap, HashSet};
use std::error;
use std::fmt;
use std::fs;
use std::io;
use std::path::Path;

use serde::de::Error as _;
use serde::{Deserialize, Deserializer, Serialize, Serializer};
use serde_json::Value;

use super::{Uuid, decode};
use crate::base::hosts::{HostingKind, validated_host};
#[cfg(unix)]
use crate::base::paths::{PathRules, standardized};

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(try_from = "SavedProfile", into = "SavedProfile")]
pub struct Profile {
    pub id: Uuid,
    pub name: String,
    /// The `#RRGGBB` of its badge.
    pub color: String,
    pub identity: Identity,
    pub signing: Signing,
    /// Sign new commits without being asked.
    pub sign_by_default: bool,
    pub ssh: SshKey,
    accounts: Vec<Account>,
    /// Accounts this build cannot read, of a newer kind: kept as they were, so that a save never drops one.
    unknown_accounts: Vec<Value>,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct Identity {
    pub name: String,
    pub email: String,
}

/// Swift writes an enum as an object with the case for its key, also a case without values: `{"none":{}}`.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum Signing {
    None {},
    Gpg {
        #[serde(rename = "keyID")]
        key_id: String,
    },
    #[serde(rename_all = "camelCase")]
    Ssh {
        key_path: String,
    },
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum SshKey {
    /// Whatever the SSH agent and `~/.ssh/config` offer.
    Agent {},
    /// Only this private key.
    KeyFile { path: String },
}

/// An account on a code host. It holds no token.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Account {
    #[serde(serialize_with = "write_kind", deserialize_with = "read_kind")]
    pub kind: HostingKind,
    /// As entered: the stored token is found by it.
    pub host: String,
    /// Where the instance is on that host; `None` at its root.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub base_path: Option<String>,
    pub login: String,
    /// The username git sends with the token; `None` for the kind's own.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub git_username: Option<String>,
    /// The OAuth app the token came from; `None` for Histq's own.
    #[serde(rename = "oauthClientID", skip_serializing_if = "Option::is_none")]
    pub oauth_client_id: Option<String>,
}

fn write_kind<S: Serializer>(kind: &HostingKind, serializer: S) -> Result<S::Ok, S::Error> {
    serializer.serialize_str(kind.raw_name())
}

pub(crate) fn read_kind<'de, D: Deserializer<'de>>(
    deserializer: D,
) -> Result<HostingKind, D::Error> {
    let name = String::deserialize(deserializer)?;
    HostingKind::from_raw_name(&name).ok_or_else(|| D::Error::custom("an unknown kind"))
}

impl Profile {
    /// A profile that neither signs nor has an account, and leaves the key to the SSH agent.
    pub fn new(id: Uuid, name: String, color: String, identity: Identity) -> Self {
        Self {
            id,
            name,
            color,
            identity,
            signing: Signing::None {},
            sign_by_default: false,
            ssh: SshKey::Agent {},
            accounts: Vec::new(),
            unknown_accounts: Vec::new(),
        }
    }

    pub fn accounts(&self) -> &[Account] {
        &self.accounts
    }

    /// `None` also when `host` is no valid host.
    pub fn account_for_host(&self, host: &str) -> Option<&Account> {
        validated_host(host)?;
        (self.accounts.iter()).find(|account| account.host.eq_ignore_ascii_case(host))
    }

    /// Adds `account`, or puts it in place of the one on its host: a profile has one account per host.
    pub fn set_account(&mut self, account: Account) {
        let is_same_host = |one: &Account| one.host.eq_ignore_ascii_case(&account.host);
        let place = self.accounts.iter().position(is_same_host);
        self.accounts.retain(|one| !is_same_host(one));
        self.accounts
            .insert(place.unwrap_or(self.accounts.len()), account);
    }

    pub fn remove_account(&mut self, host: &str) {
        self.accounts
            .retain(|account| !account.host.eq_ignore_ascii_case(host));
    }
}

/// A profile as it is saved.
#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct SavedProfile {
    id: Uuid,
    name: String,
    color: String,
    identity: Identity,
    signing: Signing,
    sign_by_default: bool,
    ssh: SshKey,
    /// The accounts this build reads, then the others.
    #[serde(skip_serializing_if = "Option::is_none")]
    accounts: Option<Vec<Value>>,
    /// The first GitHub account, for builds that know no `accounts`. Read only from a file such a build wrote.
    #[serde(skip_serializing_if = "Option::is_none")]
    github: Option<Value>,
}

#[derive(Serialize, Deserialize)]
struct GitHubAccount {
    host: String,
    login: String,
}

impl TryFrom<SavedProfile> for Profile {
    type Error = serde_json::Error;

    fn try_from(saved: SavedProfile) -> Result<Self, Self::Error> {
        let mut accounts = Vec::new();
        let mut unknown_accounts = Vec::new();
        if let Some(saved) = saved.accounts {
            for account in saved {
                // Serde would take a list of the values for a struct, too.
                match Account::deserialize(&account) {
                    Ok(known) if account.is_object() => accounts.push(known),
                    _ => unknown_accounts.push(account),
                }
            }
        } else if let Some(github) = saved.github {
            let GitHubAccount { host, login } = GitHubAccount::deserialize(github)?;
            accounts.push(Account {
                kind: HostingKind::GitHub,
                host,
                base_path: None,
                login,
                git_username: None,
                oauth_client_id: None,
            });
        }
        Ok(Self {
            id: saved.id,
            name: saved.name,
            color: saved.color,
            identity: saved.identity,
            signing: saved.signing,
            sign_by_default: saved.sign_by_default,
            ssh: saved.ssh,
            accounts,
            unknown_accounts,
        })
    }
}

impl From<Profile> for SavedProfile {
    fn from(profile: Profile) -> Self {
        let to_value = |value| serde_json::to_value(value).expect("only string keys");
        let github = (profile.accounts.iter()).find(|account| account.kind == HostingKind::GitHub);
        let github = github.map(|account| GitHubAccount {
            host: account.host.clone(),
            login: account.login.clone(),
        });
        let known = profile.accounts.into_iter().map(to_value);
        let accounts: Vec<_> = known.chain(profile.unknown_accounts).collect();
        Self {
            id: profile.id,
            name: profile.name,
            color: profile.color,
            identity: profile.identity,
            signing: profile.signing,
            sign_by_default: profile.sign_by_default,
            ssh: profile.ssh,
            accounts: Some(accounts).filter(|accounts| !accounts.is_empty()),
            github: github.map(|github| serde_json::to_value(github).expect("only string keys")),
        }
    }
}

/// The saved profiles, the default one, and the last one of each repository. The app loads it once, looks profiles up in
/// memory, and saves it (`save`) after each change.
#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProfileStore {
    /// In the order the user sees them.
    profiles: Vec<Profile>,
    /// The profile of repositories that have none remembered. `None`, or an id that no profile has, is no profile: git
    /// uses the user's own config.
    #[serde(rename = "defaultProfileID", skip_serializing_if = "Option::is_none")]
    pub default_profile_id: Option<Uuid>,
    /// By `repo_key`.
    repo_profiles: BTreeMap<String, Uuid>,
}

#[derive(Debug)]
pub enum LoadError {
    Unreadable(io::Error),
    Undecodable,
}

impl fmt::Display for LoadError {
    fn fmt(&self, f: &mut fmt::Formatter) -> fmt::Result {
        match self {
            Self::Unreadable(error) => write!(f, "the profiles file cannot be read: {error}"),
            Self::Undecodable => f.write_str("the profiles file is damaged"),
        }
    }
}

impl error::Error for LoadError {}

impl ProfileStore {
    /// An empty store when there is no file. A file that cannot be read is an error and no empty store, which the next
    /// save would write over the user's profiles.
    pub fn load(file: &Path) -> Result<Self, LoadError> {
        match fs::read(file) {
            Ok(json) => decode(&json).map_err(|_| LoadError::Undecodable),
            Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(Self::default()),
            Err(error) => Err(LoadError::Unreadable(error)),
        }
    }

    pub fn profiles(&self) -> &[Profile] {
        &self.profiles
    }

    pub fn profile(&self, id: Uuid) -> Option<&Profile> {
        self.profiles.iter().find(|profile| profile.id == id)
    }

    pub fn default_profile(&self) -> Option<&Profile> {
        self.profile(self.default_profile_id?)
    }

    /// The profile the repository was last used with, or the default one when it has none or that one is gone.
    pub fn profile_for_repo(&self, repo_key: &str) -> Option<&Profile> {
        let remembered = self.repo_profiles.get(repo_key);
        let remembered = remembered.and_then(|id| self.profile(*id));
        remembered.or_else(|| self.default_profile())
    }

    /// Adds `profile`, or puts it in place of the one with its id.
    pub fn upsert(&mut self, profile: Profile) {
        match self.profiles.iter_mut().find(|one| one.id == profile.id) {
            Some(one) => *one = profile,
            None => self.profiles.push(profile),
        }
    }

    /// Adds the profiles whose id is new, the first of each, and gives them. It never changes a profile the user has.
    pub fn import(&mut self, profiles: Vec<Profile>) -> &[Profile] {
        let count = self.profiles.len();
        let mut known: HashSet<_> = self.profiles.iter().map(|profile| profile.id).collect();
        let new = profiles
            .into_iter()
            .filter(|profile| known.insert(profile.id));
        self.profiles.extend(new);
        &self.profiles[count..]
    }

    /// Its repositories go back to the default profile.
    pub fn delete(&mut self, id: Uuid) {
        self.profiles.retain(|profile| profile.id != id);
        self.repo_profiles.retain(|_, one| *one != id);
        self.default_profile_id = self.default_profile_id.filter(|one| *one != id);
    }

    /// `None` forgets the repository's profile.
    pub fn remember(&mut self, id: Option<Uuid>, repo_key: String) {
        match id {
            Some(id) => self.repo_profiles.insert(repo_key, id),
            None => self.repo_profiles.remove(&repo_key),
        };
    }
}

/// The real path of the folder `repo`, so that a link and its target remember one profile; its standard form when there
/// is no such folder. Not for Windows, where a key has the case on disk and no share may be looked at.
#[cfg(unix)]
pub fn repo_key(repo: &str) -> String {
    let path = standardized(repo, PathRules::Posix);
    let real = fs::canonicalize(&path).ok();
    real.and_then(|real| real.into_os_string().into_string().ok())
        .unwrap_or(path)
}
