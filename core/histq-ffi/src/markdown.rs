//! The calls on markdown from a code host. The header has their messages.

use histq_core::markdown::{self, Context};
use serde::{Deserialize, Serialize};

use crate::text::{Text, bad_bytes};
use crate::{Error, Message, Span};

fn text_of(bytes: &[u8]) -> Result<&str, Error> {
    str::from_utf8(bytes).map_err(|_| bad_bytes())
}

fn reply(text: String) -> Message {
    Message {
        json: Vec::new(),
        bytes: text.into_bytes(),
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Render<'a> {
    text: Span,
    #[serde(borrow)]
    mentions_at: Option<Text<'a>>,
    #[serde(borrow)]
    origin: Option<Text<'a>>,
    #[serde(default)]
    suggestions_from: Vec<Option<Span>>,
}

impl Render<'_> {
    pub fn run(&self, bytes: &[u8]) -> Result<Message, Error> {
        let old = self.suggestions_from.iter();
        let old = old.map(|old| old.map(|span| text_of(span.of(bytes)?)).transpose());
        let old: Vec<_> = old.collect::<Result<_, Error>>()?;
        let context = Context {
            mentions_at: self.mentions_at.as_deref(),
            origin: self.origin.as_deref(),
            suggestions_from: &old,
        };
        let text = text_of(self.text.of(bytes)?)?;
        Ok(reply(markdown::html(text, &context)))
    }
}

#[derive(Serialize)]
struct Found {
    suggestions: Vec<Suggestion>,
}

#[derive(Serialize)]
struct Suggestion {
    above: u16,
    below: u16,
    lines: Vec<String>,
}

pub(crate) fn suggestions(bytes: &[u8]) -> Result<Message, Error> {
    let suggestions = markdown::suggestions(text_of(bytes)?).into_iter();
    let suggestions = suggestions.map(|one| Suggestion {
        above: one.above,
        below: one.below,
        lines: one.lines,
    });
    let suggestions = suggestions.collect();
    Ok(Message::new(&Found { suggestions }, Vec::new()))
}

pub(crate) fn removing_suggestions(bytes: &[u8]) -> Result<Message, Error> {
    let kept = markdown::removing_suggestions(text_of(bytes)?);
    Ok(reply(kept.into_owned()))
}
