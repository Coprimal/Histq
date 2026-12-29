//! The call for the regions of a merge and the op for the versions of a file in conflict. The header has both.

use histq_core::merge::{Content, SourceError, Stages, find_regions, read_source};
use serde::{Deserialize, Serialize};

use crate::model::bytes_only;
use crate::process::Git;
use crate::read::run;
use crate::text::too_large;
use crate::{Error, Message, Op, Span};

impl From<SourceError> for Error {
    fn from(error: SourceError) -> Self {
        match error {
            SourceError::NotConflicted => Self::new("not_conflicted"),
            SourceError::UnreadableSize { object } => {
                Self::new("unreadable_size").with("object", object)
            }
            SourceError::Read(error) => error.into(),
        }
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Regions {
    base: usize,
    a: usize,
}

impl Regions {
    pub fn run(&self, bytes: &[u8]) -> Result<Message, Error> {
        i32::try_from(bytes.len()).map_err(|_| too_large())?;
        let base = bytes.split_at_checked(self.base);
        let (base, sides) = base.ok_or_else(|| Error::invalid_field("base"))?;
        let sides = sides.split_at_checked(self.a);
        let (a, b) = sides.ok_or_else(|| Error::invalid_field("a"))?;
        let mut regions = Vec::new();
        for region in find_regions(base, a, b) {
            regions.extend((region.kind as u32).to_le_bytes());
            for lines in [region.base, region.a, region.b] {
                regions.extend((lines.start as u32).to_le_bytes());
                regions.extend((lines.end as u32).to_le_bytes());
            }
        }
        Ok(bytes_only(regions))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ReadSource {
    git: Git,
    path: String,
    size_limit: Option<i64>,
}

#[derive(Serialize)]
struct StageSpans {
    base: Option<Span>,
    a: Option<Span>,
    b: Option<Span>,
}

#[derive(Serialize)]
#[serde(rename_all = "snake_case")]
enum ContentJson {
    Text(StageSpans),
    Binary(StageSpans),
    ModifyDelete(StageSpans),
    TooLarge { size: i64, stages: Vec<u8> },
}

impl ReadSource {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let content = run(self.git, op, request, |git, cancel| {
            read_source(git, &self.path, self.size_limit, cancel)
        })?;
        let mut bytes = Vec::new();
        let mut pack = |stages: Stages| {
            let [base, a, b] = stages.map(|stage| {
                let mut stage = stage?;
                let span = Span(bytes.len() as u64, stage.len() as u64);
                bytes.append(&mut stage);
                Some(span)
            });
            StageSpans { base, a, b }
        };
        let content = match content {
            Content::Text(stages) => ContentJson::Text(pack(stages)),
            Content::Binary(stages) => ContentJson::Binary(pack(stages)),
            Content::ModifyDelete(stages) => ContentJson::ModifyDelete(pack(stages)),
            Content::TooLarge { size, stages } => ContentJson::TooLarge { size, stages },
        };
        Ok(Message::new(&content, bytes))
    }
}
