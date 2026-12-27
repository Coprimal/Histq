//! Laid-out texts, kept between frames: laying a text out costs far more than drawing it again.

use std::collections::HashMap;
use std::hash::Hash;

use gtk::pango;
use gtk::prelude::*;

/// Texts of one font, by a key of the caller. It forgets what was not used lately.
pub struct Texts<K> {
    font: pango::FontDescription,
    /// Texts move from `old` to `recent` when they are used. A full `recent` becomes the new `old`.
    recent: HashMap<K, pango::Layout>,
    old: HashMap<K, pango::Layout>,
}

/// About ten screens of rows with a few texts each.
const LIMIT: usize = 2000;

impl<K: Eq + Hash> Texts<K> {
    pub fn new(font: &str) -> Self {
        Self {
            font: pango::FontDescription::from_string(font),
            recent: HashMap::new(),
            old: HashMap::new(),
        }
    }

    /// The text of `key`, which `make` gives the first time.
    pub fn get(
        &mut self,
        widget: &impl IsA<gtk::Widget>,
        key: K,
        make: impl FnOnce(&pango::Layout),
    ) -> pango::Layout {
        if let Some(layout) = self.recent.get(&key) {
            return layout.clone();
        }
        let layout = self.old.remove(&key).unwrap_or_else(|| {
            let layout = widget.create_pango_layout(None);
            layout.set_font_description(Some(&self.font));
            layout.set_single_paragraph_mode(true);
            layout.set_ellipsize(pango::EllipsizeMode::End);
            make(&layout);
            layout
        });
        if self.recent.len() >= LIMIT {
            self.old = std::mem::take(&mut self.recent);
        }
        self.recent.insert(key, layout.clone());
        layout
    }
}
