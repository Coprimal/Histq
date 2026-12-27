//! One row of the commit graph, with the sizes of the macOS app (`App/Graph/GraphRowDrawing.swift`, regular rows).

use std::collections::HashMap;
use std::ops::Range;

use gtk::prelude::*;
use gtk::{gdk, glib, graphene, gsk, pango};
use histq_core::graph::{GraphSegment, SegmentShape};
use histq_core::log_store::{LogRow, LogStore};

use crate::canvas::{Canvas, Rows};
use crate::palette::{FAINT_TEXT, LANES, TAG_FILL, TEXT, faded};
use crate::text::Texts;

const ROW: f32 = 30.0;
const MIDDLE: f32 = ROW / 2.0;
/// The band's height, and a node's diameter.
const BAND: f32 = ROW - 6.0;
const LANE: f32 = BAND + 4.0;
const LINE: f32 = 1.5;
const BEND: f32 = BAND / 3.0;
const DASH: f32 = 3.0;
const MERGE_DOT: f32 = 10.0;

/// The columns, from the left; the message takes what is left.
const REFS: f32 = 240.0;
const GRAPH: f32 = 420.0;
const AUTHOR: f32 = 180.0;
const DATE: f32 = 160.0;
const GAP: f32 = 12.0;

const AVATARS: usize = 32;
const BADGES: [&str; 3] = ["main", "origin/main", "v1.0.0"];

#[derive(PartialEq, Eq, Hash)]
enum Text {
    Subject(usize),
    Author(Box<str>),
    Date(usize),
}

/// The bent lines, drawn from the graph column's left top, by whether they come in at the top, their lanes, color and
/// dashes: a few hundred at most.
type Bends = HashMap<(bool, u32, u32, u8, bool), gsk::RenderNode>;

pub struct GraphRows {
    store: LogStore,
    avatars: Vec<gdk::Texture>,
    texts: Texts<Text>,
    badges: Texts<&'static str>,
    bends: Bends,
}

impl GraphRows {
    pub fn new(store: LogStore) -> Self {
        Self {
            store,
            avatars: (0..AVATARS).map(avatar).collect(),
            texts: Texts::new("Sans 10"),
            badges: Texts::new("Sans Medium 9"),
            bends: HashMap::new(),
        }
    }

    fn draw_row(&mut self, canvas: &Canvas, snapshot: &gtk::Snapshot, at: usize, width: f32) {
        let row = self.store.row(at).expect("a row in view");
        let color = LANES[usize::from(row.color()) % LANES.len()];
        let node = REFS + drawn_x(row.lane());
        let edge = REFS + GRAPH;

        let band = rect(node, (ROW - BAND) / 2.0, edge - node, BAND);
        snapshot.append_color(&faded(color, 0.09), &band);
        let edge_bar = rect(edge - 2.0, (ROW - BAND) / 2.0, 2.0, BAND);
        snapshot.append_color(&color, &edge_bar);
        if at.is_multiple_of(5) {
            draw_badges(canvas, snapshot, &mut self.badges, at, color);
            let line = rect(REFS, MIDDLE - 0.5, node - REFS, 1.0);
            snapshot.append_color(&faded(color, 0.7), &line);
        }

        snapshot.save();
        snapshot.translate(&graphene::Point::new(REFS, 0.0));
        for (segments, is_top) in [(row.top(), true), (row.bottom(), false)] {
            for segment in segments {
                if shows(segment, is_top, &row) {
                    draw_segment(snapshot, &mut self.bends, segment, is_top);
                }
            }
        }
        snapshot.restore();

        if row.parents().len() > 1 {
            draw_circle(snapshot, node, MERGE_DOT, &color);
        } else {
            draw_circle(snapshot, node, BAND, &color);
            let size = BAND - 2.0 * LINE;
            let bounds = rect(node - size / 2.0, MIDDLE - size / 2.0, size, size);
            let author = usize::from(row.people()[0]);
            snapshot.append_texture(&self.avatars[author % AVATARS], &bounds);
        }

        let message = edge + GAP;
        let author = width - AUTHOR - DATE - GAP;
        let texts = &mut self.texts;
        let subject = texts.get(canvas, Text::Subject(at), |layout| {
            layout.set_text(row.subject());
            layout.set_width(to_pango(author - message - GAP));
        });
        draw_text(snapshot, &subject, message, &TEXT);
        let name = texts.get(canvas, Text::Author(row.author_name().into()), |layout| {
            layout.set_text(row.author_name());
            layout.set_width(to_pango(AUTHOR - GAP));
        });
        draw_text(snapshot, &name, author, &FAINT_TEXT);
        let time = texts.get(canvas, Text::Date(at), |layout| {
            layout.set_text(&date(row.author_time()));
        });
        draw_text(snapshot, &time, width - DATE - GAP, &FAINT_TEXT);
    }
}

impl Rows for GraphRows {
    fn count(&self) -> usize {
        self.store.len()
    }

    fn row_height(&self) -> f32 {
        ROW
    }

    fn draw(&mut self, canvas: &Canvas, snapshot: &gtk::Snapshot, rows: Range<usize>) {
        let width = canvas.width() as f32;
        for at in rows {
            self.draw_row(canvas, snapshot, at, width);
            snapshot.translate(&graphene::Point::new(0.0, ROW));
        }
    }
}

// MARK: - Lanes

/// Where a lane's node is drawn in the graph column. A lane without room is pinned to the last place that has it.
fn drawn_x(lane: u32) -> f32 {
    lane_x(lane).min(last_x())
}

fn lane_x(lane: u32) -> f32 {
    6.0 + lane as f32 * LANE + LANE / 2.0
}

fn last_x() -> f32 {
    GRAPH - 6.0 - BAND / 2.0
}

/// The lines of a pinned lane are not drawn, except into or out of the row's own node.
fn shows(segment: &GraphSegment, is_top: bool, row: &LogRow) -> bool {
    let shows = |lane, at_center| lane_x(lane) <= last_x() || (at_center && lane == row.lane());
    shows(segment.from, !is_top) && shows(segment.to, is_top)
}

fn draw_segment(snapshot: &gtk::Snapshot, bends: &mut Bends, segment: &GraphSegment, is_top: bool) {
    let &GraphSegment {
        from,
        to,
        color,
        shape,
        dashed,
        ..
    } = segment;
    if shape != SegmentShape::Straight {
        let node = bends
            .entry((is_top, from, to, color, dashed))
            .or_insert_with(|| bend(segment));
        snapshot.append_node(node);
        return;
    }
    let color = LANES[usize::from(color) % LANES.len()];
    let x = drawn_x(from) - LINE / 2.0;
    let y = if is_top { 0.0 } else { MIDDLE };
    if dashed {
        for dash in 0..3 {
            let y = y + dash as f32 * 2.0 * DASH;
            snapshot.append_color(&color, &rect(x, y, LINE, DASH));
        }
    } else {
        snapshot.append_color(&color, &rect(x, y, LINE, MIDDLE));
    }
}

/// Down lane `from` and across to the node, or across from the node and down lane `to`.
fn bend(segment: &GraphSegment) -> gsk::RenderNode {
    let (from, to) = (drawn_x(segment.from), drawn_x(segment.to));
    let radius = BEND.min((to - from).abs());
    let turn = radius.copysign(to - from);
    let path = gsk::PathBuilder::new();
    if segment.shape == SegmentShape::BendIn {
        path.move_to(from, 0.0);
        path.line_to(from, MIDDLE - radius);
        path.arc_to(from, MIDDLE, from + turn, MIDDLE);
        path.line_to(to, MIDDLE);
    } else {
        path.move_to(from, MIDDLE);
        path.line_to(to - turn, MIDDLE);
        path.arc_to(to, MIDDLE, to, MIDDLE + radius);
        path.line_to(to, ROW);
    }

    let dashes: &[f32] = if segment.dashed { &[DASH, DASH] } else { &[] };
    let stroke = gsk::Stroke::builder(LINE).dash(dashes).build();
    let color = LANES[usize::from(segment.color) % LANES.len()];
    let snapshot = gtk::Snapshot::new();
    snapshot.append_stroke(&path.to_path(), &stroke, &color);
    snapshot.to_node().expect("a line")
}

// MARK: - Badges, nodes and texts

/// Made-up badges, one to three.
fn draw_badges(
    canvas: &Canvas,
    snapshot: &gtk::Snapshot,
    badges: &mut Texts<&'static str>,
    at: usize,
    color: gdk::RGBA,
) {
    let mut x = GAP;
    for (number, name) in BADGES.into_iter().take(1 + at / 5 % 3).enumerate() {
        let layout = badges.get(canvas, name, |layout| layout.set_text(name));
        let (text, _) = layout.pixel_size();
        let bounds = rect(x, (ROW - 20.0) / 2.0, text as f32 + 12.0, 20.0);
        snapshot.push_rounded_clip(&gsk::RoundedRect::from_rect(bounds, 5.0));
        let fill = if number == 2 {
            TAG_FILL
        } else {
            faded(color, 0.38)
        };
        snapshot.append_color(&fill, &bounds);
        snapshot.pop();
        draw_text(snapshot, &layout, x + 6.0, &gdk::RGBA::WHITE);
        x += bounds.width() + 4.0;
    }
}

fn draw_circle(snapshot: &gtk::Snapshot, x: f32, diameter: f32, color: &gdk::RGBA) {
    let radius = diameter / 2.0;
    let bounds = rect(x - radius, MIDDLE - radius, diameter, diameter);
    snapshot.push_rounded_clip(&gsk::RoundedRect::from_rect(bounds, radius));
    snapshot.append_color(color, &bounds);
    snapshot.pop();
}

/// In the middle of the row.
fn draw_text(snapshot: &gtk::Snapshot, layout: &pango::Layout, x: f32, color: &gdk::RGBA) {
    let (_, height) = layout.pixel_size();
    snapshot.save();
    let y = (MIDDLE - height as f32 / 2.0).round();
    snapshot.translate(&graphene::Point::new(x, y));
    snapshot.append_layout(layout, color);
    snapshot.restore();
}

fn date(seconds: i64) -> String {
    let time = glib::DateTime::from_unix_local(seconds);
    let text = time.and_then(|time| time.format("%d %b %Y, %H:%M"));
    text.map(Into::into).unwrap_or_default()
}

/// A made-up picture: a circle with a color of its own.
fn avatar(number: usize) -> gdk::Texture {
    const SIZE: usize = 64;
    let center = SIZE as f32 / 2.0;
    let mut pixels = Vec::with_capacity(SIZE * SIZE * 4);
    for at in 0..SIZE * SIZE {
        let (x, y) = ((at % SIZE) as f32 + 0.5, (at / SIZE) as f32 + 0.5);
        let alpha = (center - (x - center).hypot(y - center)).clamp(0.0, 1.0);
        let light = (0.6 + 0.4 * y / SIZE as f32) * alpha;
        let part = |step| ((90 + (number + 1) * step % 160) as f32 * light) as u8;
        pixels.extend([part(37), part(71), part(113), (alpha * 255.0) as u8]);
    }
    let format = gdk::MemoryFormat::R8g8b8a8Premultiplied;
    let (side, bytes) = (SIZE as i32, glib::Bytes::from_owned(pixels));
    gdk::MemoryTexture::new(side, side, format, &bytes, SIZE * 4).upcast()
}

fn to_pango(width: f32) -> i32 {
    width.max(0.0) as i32 * pango::SCALE
}

fn rect(x: f32, y: f32, width: f32, height: f32) -> graphene::Rect {
    graphene::Rect::new(x, y, width, height)
}
