//! A throwaway diff view for the gate: `git show` as one list of lines, with the syntax colors of the core.

use std::ops::Range;
use std::path::PathBuf;

use gtk::prelude::*;
use gtk::{gdk, gio, graphene, pango};
use histq_core::TextRules;
use histq_core::process::CancelToken;
use histq_core::syntax::{Language, ScanState, Token, TokenKind, scan_line};

use crate::canvas::{Canvas, Rows};
use crate::git;
use crate::palette::{ADDED, FAINT_TEXT, REMOVED, TEXT, faded, rgb};
use crate::text::Texts;

const ROW: f32 = 20.0;
const NUMBER: f32 = 56.0;
const RULES: TextRules = TextRules::Canonical;

#[derive(Clone, Copy, PartialEq, Eq)]
enum Kind {
    /// A file's name or a hunk's place.
    Header,
    Same,
    Added,
    Removed,
}

struct Line {
    kind: Kind,
    /// In the old and the new file.
    numbers: [Option<u32>; 2],
    text: String,
    tokens: Vec<Token>,
}

pub struct DiffRows {
    lines: Vec<Line>,
    texts: Texts<usize>,
    numbers: Texts<u32>,
}

/// The diff of `commit` in `repo`, read on a thread of its own.
pub async fn load(repo: PathBuf, commit: String) -> Result<DiffRows, String> {
    let read = gio::spawn_blocking(move || {
        let args = [
            "show",
            "--format=",
            "--no-color",
            "--no-ext-diff",
            "--no-textconv",
        ];
        let mut args = args.to_vec();
        args.extend(["--end-of-options", &commit]);
        let output = git::command(&repo, &args).run(&CancelToken::new());
        let output = output.map_err(|error| format!("{error:?}"))?;
        Ok::<_, String>(parse(&String::from_utf8_lossy(&output.stdout)))
    });
    let lines = read.await.map_err(|_| "the reader panicked".to_owned())??;
    Ok(DiffRows {
        lines,
        texts: Texts::new("Monospace 10"),
        numbers: Texts::new("Monospace 9"),
    })
}

fn parse(diff: &str) -> Vec<Line> {
    let mut lines = Vec::new();
    let mut language = None;
    let mut numbers = [0, 0];
    let mut states = [ScanState::Code; 2];
    let mut in_hunk = false;
    for line in diff.lines() {
        let header = |text: &str| Line {
            kind: Kind::Header,
            numbers: [None; 2],
            text: text.to_owned(),
            tokens: Vec::new(),
        };
        if let Some(names) = line.strip_prefix("diff --git ") {
            in_hunk = false;
            language = Language::for_path(names, RULES);
            lines.push(header(names));
        } else if let Some(place) = line.strip_prefix("@@ ") {
            in_hunk = true;
            states = [ScanState::Code; 2];
            // -old[,count] +new[,count] @@
            let mut starts = place.split(' ').map(|part| {
                let number = part[1.min(part.len())..].split(',').next();
                number.and_then(|number| number.parse().ok()).unwrap_or(0)
            });
            numbers = [starts.next().unwrap_or(0), starts.next().unwrap_or(0)];
            lines.push(header(line));
        } else if in_hunk {
            let kind = match line.as_bytes().first() {
                Some(b'+') => Kind::Added,
                Some(b'-') => Kind::Removed,
                Some(b' ') => Kind::Same,
                _ => continue,
            };
            let text = line[1..].to_owned();
            let sides = [kind != Kind::Added, kind != Kind::Removed];
            let mut tokens = Vec::new();
            if let Some(language) = language {
                let units: Vec<u16> = text.encode_utf16().collect();
                for side in (0..2).filter(|&side| sides[side]) {
                    tokens.clear();
                    states[side] = scan_line(&units, states[side], language, RULES, &mut tokens);
                }
            }
            let mut shown = [None; 2];
            for side in (0..2).filter(|&side| sides[side]) {
                shown[side] = Some(numbers[side]);
                numbers[side] += 1;
            }
            lines.push(Line {
                kind,
                numbers: shown,
                text,
                tokens,
            });
        }
    }
    lines
}

impl Rows for DiffRows {
    fn count(&self) -> usize {
        self.lines.len()
    }

    fn row_height(&self) -> f32 {
        ROW
    }

    fn draw(&mut self, canvas: &Canvas, snapshot: &gtk::Snapshot, rows: Range<usize>) {
        let width = canvas.width() as f32;
        for at in rows {
            let line = &self.lines[at];
            let fill = match line.kind {
                Kind::Header => Some(gdk::RGBA::new(1.0, 1.0, 1.0, 0.06)),
                Kind::Added => Some(faded(ADDED, 0.14)),
                Kind::Removed => Some(faded(REMOVED, 0.15)),
                Kind::Same => None,
            };
            if let Some(fill) = fill {
                snapshot.append_color(&fill, &graphene::Rect::new(0.0, 0.0, width, ROW));
            }
            for (side, number) in line.numbers.iter().enumerate() {
                if let Some(number) = number {
                    let layout = self.numbers.get(canvas, *number, |layout| {
                        layout.set_text(&number.to_string());
                    });
                    let x = NUMBER * (side + 1) as f32 - 8.0 - layout.pixel_size().0 as f32;
                    append_text(snapshot, &layout, x, &FAINT_TEXT);
                }
            }
            let text = self.texts.get(canvas, at, |layout| {
                layout.set_text(&line.text);
                layout.set_attributes(Some(&colors(line)));
            });
            let color = match line.kind {
                Kind::Header => &FAINT_TEXT,
                _ => &TEXT,
            };
            append_text(snapshot, &text, 2.0 * NUMBER + 8.0, color);
            snapshot.translate(&graphene::Point::new(0.0, ROW));
        }
    }
}

fn append_text(snapshot: &gtk::Snapshot, layout: &pango::Layout, x: f32, color: &gdk::RGBA) {
    snapshot.save();
    snapshot.translate(&graphene::Point::new(x, 2.0));
    snapshot.append_layout(layout, color);
    snapshot.restore();
}

/// The syntax colors of a line. The core counts in UTF-16 units, Pango in bytes.
fn colors(line: &Line) -> pango::AttrList {
    let mut offsets = Vec::with_capacity(line.text.len() + 1);
    for (offset, letter) in line.text.char_indices() {
        offsets.extend(std::iter::repeat_n(offset as u32, letter.len_utf16()));
    }
    offsets.push(line.text.len() as u32);

    let list = pango::AttrList::new();
    for token in &line.tokens {
        let color = match token.kind {
            TokenKind::Keyword => rgb(0xFC5FA3),
            TokenKind::String => rgb(0xFC6A5D),
            TokenKind::Number => rgb(0xD0BF69),
            TokenKind::Comment => rgb(0x98A5B2),
            TokenKind::Type => rgb(0x5DD8FF),
            TokenKind::Punctuation | TokenKind::Plain => continue,
        };
        let part = |value: f32| (value * 65535.0) as u16;
        let mut attribute = pango::AttrColor::new_foreground(
            part(color.red()),
            part(color.green()),
            part(color.blue()),
        );
        attribute.set_start_index(offsets[token.start as usize]);
        attribute.set_end_index(offsets[(token.start + token.length) as usize]);
        list.insert(attribute);
    }
    list
}
