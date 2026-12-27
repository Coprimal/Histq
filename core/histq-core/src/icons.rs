//! The rules of uploaded tab icons: how a reference names a stored file, and which images are accepted. Files,
//! references and names are untrusted. The type of an image comes from its first bytes and its size from its header,
//! never from its name; nothing is decoded. SVG is the host's: it takes an XML parser.

/// The largest file accepted, in bytes.
pub const MAX_BYTES: u64 = 512 * 1024;
/// The smallest and the largest width and height accepted, in pixels.
pub const MIN_SIDE: u32 = 16;
pub const MAX_SIDE: u32 = 512;
/// The marker that starts a reference.
pub const PREFIX: &str = "icon:";
/// The extensions the accepted bitmaps are stored with: PNG, JPEG, WebP.
pub const BITMAP_EXTENSIONS: [&str; 3] = ["png", "jpg", "webp"];
/// The extension an SVG is stored with.
pub const SVG_EXTENSION: &str = "svg";

/// The file name a reference names: 64 lowercase hex digits, a dot and one accepted extension, so nothing that can leave
/// the folder.
pub fn file_name(reference: &str) -> Option<&str> {
    let name = reference.strip_prefix(PREFIX)?;
    let (hash, extension) = name.split_once('.')?;
    let is_hash =
        hash.len() == 64 && (hash.bytes()).all(|byte| matches!(byte, b'0'..=b'9' | b'a'..=b'f'));
    let is_accepted = extension == SVG_EXTENSION || BITMAP_EXTENSIONS.contains(&extension);
    (is_hash && is_accepted).then_some(name)
}

/// What the header of a bitmap says.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Bitmap {
    /// The one it is stored with.
    pub extension: &'static str,
    pub width: u32,
    pub height: u32,
}

impl Bitmap {
    /// `SizeOutOfRange` for a side that is not accepted.
    pub fn size_problem(&self) -> Option<Problem> {
        let sides = MIN_SIDE..=MAX_SIDE;
        let is_accepted = sides.contains(&self.width) && sides.contains(&self.height);
        (!is_accepted).then_some(Problem::SizeOutOfRange {
            width: self.width.into(),
            height: self.height.into(),
        })
    }
}

/// Why an image is refused.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Problem {
    TooLarge { bytes: u64 },
    UnsupportedType,
    SizeOutOfRange { width: u64, height: u64 },
    Unreadable,
}

impl Problem {
    /// The text for the user.
    pub fn message(self) -> String {
        match self {
            Self::TooLarge { bytes } => format!(
                "The image is {} KB; the limit is {} KB.",
                bytes.div_ceil(1024),
                MAX_BYTES / 1024
            ),
            Self::UnsupportedType => {
                "The file is not a supported image. Use a PNG, JPEG, WebP or SVG image.".into()
            }
            Self::SizeOutOfRange { width, height } => format!(
                "The image is {width} × {height} px; each side must be {MIN_SIDE}–{MAX_SIDE} px."
            ),
            Self::Unreadable => "The image could not be read.".into(),
        }
    }
}

/// The type and pixel size of a PNG, JPEG or WebP image: `UnsupportedType` for other bytes, `Unreadable` for a header
/// that is cut short or malformed.
pub fn sniff(data: &[u8]) -> Result<Bitmap, Problem> {
    let (extension, size) = if data.starts_with(b"\x89PNG\r\n\x1a\n") {
        ("png", png_size(data))
    } else if data.starts_with(&[0xFF, 0xD8, 0xFF]) {
        ("jpg", jpeg_size(&data[2..]))
    } else if data.starts_with(b"RIFF") && data.get(8..12) == Some(b"WEBP") {
        ("webp", webp_size(&data[12..]))
    } else {
        return Err(Problem::UnsupportedType);
    };
    let (width, height) = size.ok_or(Problem::Unreadable)?;
    Ok(Bitmap {
        extension,
        width,
        height,
    })
}

/// The width and height of the IHDR chunk, which must come first.
fn png_size(data: &[u8]) -> Option<(u32, u32)> {
    let chunk = data.get(12..)?.strip_prefix(b"IHDR")?;
    // PNG allows no side of 2^31 or more.
    let side = |at: usize| {
        let side = u32::from_be_bytes(*chunk.get(at..)?.first_chunk()?);
        (1..1 << 31).contains(&side).then_some(side)
    };
    side(0).zip(side(4))
}

/// The size in the first start-of-frame segment. `rest` starts behind the start of the image.
fn jpeg_size(mut rest: &[u8]) -> Option<(u32, u32)> {
    loop {
        // Any number of FF can stand before a marker.
        let marker_at = rest.iter().take_while(|&&byte| byte == 0xFF).count();
        if marker_at == 0 {
            return None;
        }
        let (&marker, segment) = rest[marker_at..].split_first()?;
        rest = match marker {
            // Without a length.
            0x01 | 0xD0..=0xD8 => segment,
            // The end of the image or the start of its data, before any frame, or no marker or a reserved one: some
            // decoders would look for the next one inside what its length covers.
            0x00 | 0x02..=0xBF | 0xD9 | 0xDA => return None,
            _ => {
                let length = usize::from(u16::from_be_bytes(*segment.first_chunk()?));
                if matches!(marker, 0xC0..=0xCF) && !matches!(marker, 0xC4 | 0xC8 | 0xCC) {
                    let &[_, _, _, height @ .., _, _] = segment.first_chunk::<7>()?;
                    let &[_, _, _, _, _, width @ ..] = segment.first_chunk::<7>()?;
                    let [width, height] =
                        [width, height].map(|side| u16::from_be_bytes(side).into());
                    return (length >= 7 && width > 0 && height > 0).then_some((width, height));
                }
                // The length counts its own two bytes.
                segment.get(length..).filter(|_| length >= 2)?
            }
        };
    }
}

/// The canvas size of the first chunk: lossy (`VP8 `), lossless (`VP8L`) or extended (`VP8X`).
fn webp_size(data: &[u8]) -> Option<(u32, u32)> {
    let (chunk, data) = data.split_first_chunk::<8>()?;
    match &chunk[..4] {
        b"VP8 " => {
            let &[a, b, c, d] = data
                .get(3..)?
                .strip_prefix(b"\x9d\x01\x2a")?
                .first_chunk()?;
            // The two bits on top are a scale.
            let side = |bytes| u32::from(u16::from_le_bytes(bytes) & 0x3FFF);
            Some((side([a, b]), side([c, d])))
        }
        b"VP8L" => {
            let bits = u32::from_le_bytes(*data.strip_prefix(b"\x2f")?.first_chunk()?);
            Some(((bits & 0x3FFF) + 1, (bits >> 14 & 0x3FFF) + 1))
        }
        b"VP8X" => {
            let &[a, b, c, d, e, f] = data.get(4..)?.first_chunk()?;
            let side = |[a, b, c]: [u8; 3]| u32::from_le_bytes([a, b, c, 0]) + 1;
            Some((side([a, b, c]), side([d, e, f])))
        }
        _ => None,
    }
}
