//! The control of the probe: a surface that changes as a whole at every step and costs nothing to draw. What it
//! misses, the display misses, and not the drawing of a view.

use std::ops::Range;

use gtk::prelude::*;
use gtk::{gdk, graphene};

use crate::canvas::{Canvas, Rows};

/// As many rows as the graph of the gate, of the same height.
pub struct ControlRows;

impl Rows for ControlRows {
    fn count(&self) -> usize {
        1_000_000
    }

    fn row_height(&self) -> f32 {
        30.0
    }

    fn draw(&mut self, canvas: &Canvas, snapshot: &gtk::Snapshot, rows: Range<usize>) {
        let part = |step: usize| (rows.start * step % 256) as f32 / 255.0;
        let color = gdk::RGBA::new(part(37), part(71), part(113), 1.0);
        // Higher than the view: the first row in view can start above it.
        let (width, height) = (canvas.width() as f32, canvas.height() as f32 + 30.0);
        snapshot.append_color(&color, &graphene::Rect::new(0.0, 0.0, width, height));
    }
}
