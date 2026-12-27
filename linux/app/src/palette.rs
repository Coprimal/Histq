//! The colors of the macOS app (`App/GlassStyle.swift`).

use gtk::gdk::RGBA;

pub const SURFACE: RGBA = rgb(0x252527);
pub const TEXT: RGBA = RGBA::new(1.0, 1.0, 1.0, 0.92);
pub const FAINT_TEXT: RGBA = RGBA::new(1.0, 1.0, 1.0, 0.55);
pub const TAG_FILL: RGBA = RGBA::new(1.0, 1.0, 1.0, 0.14);

/// The Vivid lane colors.
pub const LANES: [RGBA; 8] = [
    rgb(0x4091FD),
    rgb(0xFC9F30),
    rgb(0x58CD78),
    rgb(0xE8519F),
    rgb(0x44D4E2),
    rgb(0xE9DD3C),
    rgb(0xC58FF3),
    rgb(0xEF6856),
];

pub const ADDED: RGBA = rgb(0x5CC98A);
pub const REMOVED: RGBA = rgb(0xF0605C);

pub const fn rgb(hex: u32) -> RGBA {
    const fn part(hex: u32, shift: u32) -> f32 {
        ((hex >> shift) & 0xFF) as f32 / 255.0
    }
    RGBA::new(part(hex, 16), part(hex, 8), part(hex, 0), 1.0)
}

pub fn faded(color: RGBA, alpha: f32) -> RGBA {
    RGBA::new(color.red(), color.green(), color.blue(), alpha)
}
