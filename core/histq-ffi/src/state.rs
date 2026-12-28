//! The calls on workspace files. The header has their messages.

use std::collections::{BTreeMap, BTreeSet};

use histq_core::base::paths::PathRules;
use histq_core::state::workspace::{
    self, Answers, Live, Needs, Original, ReadError, Repo, Unresolved, WorkspaceFile,
};
use serde::{Deserialize, Serialize};

use crate::{Error, Message};

#[derive(Clone, Copy, Deserialize)]
enum RulesName {
    #[serde(rename = "posix")]
    Posix,
    #[serde(rename = "macos")]
    MacOs,
    #[serde(rename = "windows")]
    Windows,
}

impl From<RulesName> for PathRules {
    fn from(rules: RulesName) -> Self {
        match rules {
            RulesName::Posix => Self::Posix,
            RulesName::MacOs => Self::MacOs,
            RulesName::Windows => Self::Windows,
        }
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Place {
    file: String,
    home: String,
    rules: RulesName,
}

impl Place {
    fn get(&self) -> workspace::Place<'_> {
        workspace::Place {
            file: &self.file,
            home: &self.home,
            rules: self.rules.into(),
        }
    }
}

#[derive(Serialize)]
#[serde(rename_all = "snake_case")]
enum Reply<T> {
    Done(T),
    Needs(Needs),
}

fn reply(result: Result<impl Serialize, Needs>) -> Message {
    let reply = result.map_or_else(Reply::Needs, Reply::Done);
    Message::new(&reply, Vec::new())
}

pub(crate) fn read_workspace(file: &[u8]) -> Result<Message, Error> {
    match WorkspaceFile::read(file) {
        Ok(read) => Ok(Message::new(&read, Vec::new())),
        Err(ReadError::Undecodable) => Err(Error::new("undecodable")),
        Err(ReadError::UnsupportedVersion(version)) => {
            Err(Error::new("unsupported_version").with("version", version))
        }
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Resolve {
    file: WorkspaceFile,
    place: Place,
    answers: Answers,
}

impl Resolve {
    pub fn run(self) -> Message {
        reply(self.file.resolve(&self.place.get(), &self.answers))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Build {
    live: Live,
    place: Place,
    answers: Answers,
}

impl Build {
    pub fn run(self) -> Message {
        let place = self.place.get();
        reply(WorkspaceFile::build(self.live, &place, &self.answers))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Rebase {
    originals: BTreeMap<String, Original>,
    carried: BTreeMap<String, Repo>,
    missing: BTreeSet<String>,
    place: Place,
    answers: Answers,
}

impl Rebase {
    pub fn run(self) -> Message {
        let old = Unresolved {
            originals: self.originals,
            carried: self.carried,
        };
        let place = self.place.get();
        reply(workspace::rebased(
            old,
            &self.missing,
            &place,
            &self.answers,
        ))
    }
}
