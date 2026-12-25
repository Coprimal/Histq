//! The line rules of a stream, whatever pieces the output comes in.

use histq_core::process::Source::{self, Stderr, Stdout};
use histq_core::process::{Line, LineSplitter};

type Lines = Vec<(Source, Vec<u8>, bool)>;

const MAX_STDERR_LINE: usize = 64 * 1024;

fn split(delimiter: u8, max: usize, pieces: &[(Source, &[u8])]) -> Lines {
    let mut lines = Vec::new();
    let mut keep = |line: Line| lines.push((line.source, line.bytes.to_vec(), line.is_truncated));
    let mut splitter = LineSplitter::new(delimiter, max);
    for (source, bytes) in pieces {
        splitter.feed(*source, bytes, &mut keep);
    }
    splitter.finish(&mut keep);
    lines
}

/// Feeds the output cut in two at every position, and byte by byte.
fn assert_lines(
    source: Source,
    delimiter: u8,
    max: usize,
    bytes: &[u8],
    expected: &[(&str, bool)],
) {
    let expected = expected.iter();
    let expected: Lines = expected
        .map(|(line, is_cut)| (source, line.as_bytes().to_vec(), *is_cut))
        .collect();
    for at in 0..=bytes.len() {
        let (start, end) = bytes.split_at(at);
        let lines = split(delimiter, max, &[(source, start), (source, end)]);
        assert_eq!(lines, expected, "{bytes:?} cut at {at}");
    }
    let single: Vec<_> = bytes.chunks(1).map(|byte| (source, byte)).collect();
    let lines = split(delimiter, max, &single);
    assert_eq!(lines, expected, "{bytes:?} byte by byte");
}

#[test]
fn stdout_is_split_at_its_delimiter() {
    let stdout = |delimiter, bytes: &[u8], lines: &[&str]| {
        let lines: Vec<_> = lines.iter().map(|line| (*line, false)).collect();
        assert_lines(Stdout, delimiter, usize::MAX, bytes, &lines);
    };
    stdout(b'\n', b"", &[]);
    stdout(b'\n', b"\n", &[""]);
    stdout(b'\n', b"a\n\nb\n", &["a", "", "b"]);
    stdout(b'\n', b"a\nlast", &["a", "last"]);
    // A CR is part of the line.
    stdout(b'\n', b"a\r\nb\rc\n", &["a\r", "b\rc"]);
    stdout(0, b"a\nb\0\0c", &["a\nb", "", "c"]);
    stdout(b'\r', b"a\rb\n", &["a", "b\n"]);
}

#[test]
fn stderr_is_split_as_progress_without_empty_lines() {
    let stderr = |bytes: &[u8], lines: &[&str]| {
        let lines: Vec<_> = lines.iter().map(|line| (*line, false)).collect();
        // Neither the delimiter nor the limit is for stderr.
        assert_lines(Stderr, b'%', 1, bytes, &lines);
    };
    stderr(b"\n\r\n", &[]);
    stderr(b"10%\r20%\r\n\ndone\nlast", &["10%", "20%", "done", "last"]);
}

#[test]
fn a_long_stdout_line_goes_out_as_its_start() {
    let stdout = |bytes: &[u8], lines: &[(&str, bool)]| {
        assert_lines(Stdout, b'\n', 4, bytes, lines);
    };
    stdout(
        b"1234\n12345\n\nab",
        &[("1234", false), ("1234", true), ("", false), ("ab", false)],
    );
    stdout(b"123456789", &[("1234", true)]);
    stdout(b"123456789\nab\n", &[("1234", true), ("ab", false)]);
    stdout(b"1234", &[("1234", false)]);
    let lines = [("", false), ("", true), ("", false)];
    assert_lines(Stdout, b'\n', 0, b"\nab\n\n", &lines);

    // While git still writes it.
    let mut splitter = LineSplitter::new(b'\n', 4);
    let mut cut = 0;
    splitter.feed(Stdout, b"12345", |line| {
        cut += usize::from(line.is_truncated);
    });
    assert_eq!(cut, 1);
    splitter.feed(Stdout, &[b'x'; 1000], |_| panic!("the rest came"));
}

#[test]
fn a_stderr_line_over_64_kb_is_dropped() {
    let next = (Stderr, b"next".to_vec(), false);
    let full = (Stderr, vec![b'x'; MAX_STDERR_LINE], false);
    for piece in [1, 1000, MAX_STDERR_LINE, MAX_STDERR_LINE + 1, usize::MAX] {
        let split = |length| {
            let output = [&vec![b'x'; length][..], b"\nnext\r"].concat();
            let pieces: Vec<_> = output.chunks(piece).map(|bytes| (Stderr, bytes)).collect();
            split(b'\n', usize::MAX, &pieces)
        };
        assert_eq!(split(MAX_STDERR_LINE), [full.clone(), next.clone()]);
        assert_eq!(split(MAX_STDERR_LINE + 1), std::slice::from_ref(&next));
        assert_eq!(split(3 * MAX_STDERR_LINE), std::slice::from_ref(&next));
    }
}

#[test]
fn both_streams_keep_their_order_and_their_own_rest() {
    let pieces: [(Source, &[u8]); 5] = [
        (Stdout, b"one\ntw"),
        (Stderr, b"10%\r2"),
        (Stdout, b"o\nth"),
        (Stderr, b"0%"),
        (Stdout, b"ree"),
    ];
    let expected = [
        (Stdout, "one"),
        (Stderr, "10%"),
        (Stdout, "two"),
        (Stdout, "three"),
        (Stderr, "20%"),
    ];
    let expected = expected.map(|(source, line)| (source, line.as_bytes().to_vec(), false));
    assert_eq!(split(b'\n', usize::MAX, &pieces), expected);
}
