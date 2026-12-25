//! Turns git's output into lines.

use super::Source;

/// The longest line of stderr. A longer one is no useful progress.
const MAX_STDERR_LINE: usize = 64 * 1024;

/// One line without its end, as git wrote it: not always UTF-8.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Line<'a> {
    pub source: Source,
    pub bytes: &'a [u8],
    /// The line went over the limit: this is its start, and the rest is dropped.
    pub is_truncated: bool,
}

/// Splits stdout at one byte and keeps empty lines; splits stderr at `\n` and `\r`, as progress comes, and drops empty
/// lines. Where the output is cut into reads makes no difference, and the memory stays bounded: a stdout line over the
/// limit goes out as its start while git still writes it, a stderr line over 64 KB is dropped.
pub struct LineSplitter {
    delimiter: u8,
    max_line_bytes: usize,
    stdout: Pending,
    stderr: Pending,
}

/// The start of a line whose end has not come yet.
#[derive(Default)]
struct Pending {
    bytes: Vec<u8>,
    /// The line went over its limit, so what comes up to its end is dropped.
    is_over: bool,
}

impl LineSplitter {
    pub fn new(delimiter: u8, max_line_bytes: usize) -> Self {
        Self {
            delimiter,
            max_line_bytes,
            stdout: Pending::default(),
            stderr: Pending::default(),
        }
    }

    /// Takes the next output and hands out every line it ends.
    pub fn feed(&mut self, source: Source, bytes: &[u8], mut line: impl FnMut(Line<'_>)) {
        let delimiter = self.delimiter;
        match source {
            Source::Stdout => {
                let is_end = |byte| byte == delimiter;
                let max = self.max_line_bytes;
                self.stdout.feed(bytes, is_end, max, |bytes, is_truncated| {
                    line(Line {
                        source,
                        bytes,
                        is_truncated,
                    });
                });
            }
            Source::Stderr => {
                let is_end = |byte| matches!(byte, b'\n' | b'\r');
                let max = MAX_STDERR_LINE;
                self.stderr.feed(bytes, is_end, max, |bytes, is_truncated| {
                    if !bytes.is_empty() && !is_truncated {
                        line(Line {
                            source,
                            bytes,
                            is_truncated,
                        });
                    }
                });
            }
        }
    }

    /// Hands out the last line of each stream when it has no end.
    pub fn finish(&mut self, mut line: impl FnMut(Line<'_>)) {
        for (source, pending) in [
            (Source::Stdout, &mut self.stdout),
            (Source::Stderr, &mut self.stderr),
        ] {
            let Pending { bytes, .. } = std::mem::take(pending);
            if !bytes.is_empty() {
                line(Line {
                    source,
                    bytes: &bytes,
                    is_truncated: false,
                });
            }
        }
    }
}

impl Pending {
    /// `line` gets each line, or its first `max` bytes and true as soon as it is longer.
    fn feed(
        &mut self,
        mut bytes: &[u8],
        is_end: impl Fn(u8) -> bool,
        max: usize,
        mut line: impl FnMut(&[u8], bool),
    ) {
        while let Some(end) = bytes.iter().position(|&byte| is_end(byte)) {
            if self.bytes.is_empty() && !self.is_over && end <= max {
                // Most lines: not copied.
                line(&bytes[..end], false);
            } else {
                self.add(&bytes[..end], max, &mut line);
                if !self.is_over {
                    line(&self.bytes, false);
                }
                self.bytes.clear();
                self.is_over = false;
            }
            bytes = &bytes[end + 1..];
        }
        self.add(bytes, max, &mut line);
    }

    fn add(&mut self, bytes: &[u8], max: usize, line: &mut impl FnMut(&[u8], bool)) {
        if self.is_over {
            return;
        }
        let room = max - self.bytes.len();
        self.bytes
            .extend_from_slice(&bytes[..bytes.len().min(room)]);
        if bytes.len() > room {
            line(&self.bytes, true);
            self.bytes.clear();
            self.is_over = true;
        }
    }
}
