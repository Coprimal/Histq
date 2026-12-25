//! The icon rules against what the C# code gave before it moved here. The Swift code gave the same names and texts, but
//! left the type and size of an image to the system.

use histq_core::icons::{MAX_BYTES, Problem, file_name, sniff};
use serde_json::Value;

fn fixture() -> Value {
    serde_json::from_str(include_str!("fixtures/icons.json")).unwrap()
}

fn list(value: &Value) -> &[Value] {
    value.as_array().unwrap()
}

fn string(value: &Value) -> &str {
    value.as_str().unwrap()
}

fn bytes(hex: &Value) -> Vec<u8> {
    let digit = |digit: &u8| (*digit as char).to_digit(16).unwrap() as u8;
    let pairs = string(hex).as_bytes().chunks(2);
    pairs
        .map(|pair| digit(&pair[0]) << 4 | digit(&pair[1]))
        .collect()
}

fn describe(data: &[u8]) -> String {
    match sniff(data) {
        Ok(image) => format!("{} {}x{}", image.extension, image.width, image.height),
        Err(Problem::UnsupportedType) => "unsupported_type".into(),
        Err(Problem::Unreadable) => "unreadable".into(),
        Err(problem) => panic!("{problem:?}"),
    }
}

#[test]
fn a_reference_names_only_a_stored_file() {
    for case in list(&fixture()["names"]) {
        assert_eq!(file_name(string(&case[0])), case[1].as_str(), "{case}");
    }
}

#[test]
fn the_texts_of_the_problems() {
    let sizes = [0, MAX_BYTES + 1, 1 << 20, (1 << 20) + 1, (1 << 31) - 1];
    let problems = sizes.map(|bytes| Problem::TooLarge { bytes });
    let sizes = [(8, 513), ((1 << 31) - 1, 0)];
    let sizes = sizes.map(|(width, height)| Problem::SizeOutOfRange { width, height });
    let others = [Problem::UnsupportedType, Problem::Unreadable];
    let problems = problems.into_iter().chain(others).chain(sizes);
    let fixture = fixture();
    assert!(
        problems
            .map(Problem::message)
            .eq(list(&fixture["messages"]).iter().map(string))
    );
}

/// What the Mac's ImageIO said of a whole file is the last item of its case. It refused more of the broken files, but
/// what it accepted has the same type and size here.
fn assert_accepted(imageio: &Value, result: &str) {
    let refused = ["unsupported_type", "unreadable"];
    let imageio = string(imageio);
    assert!(refused.contains(&imageio) || imageio == result, "{imageio}");
}

/// Every file is cut at every length: a result holds from its length on, up to the next one's.
#[test]
fn the_type_and_size_come_from_the_header() {
    let fixture = fixture();
    for (name, case) in fixture["files"].as_object().unwrap() {
        let data = bytes(&case[0]);
        let mut results = list(&case[1]).iter().peekable();
        let mut expected = "";
        for length in 0..=data.len() {
            if let Some(result) = results.next_if(|result| result[0] == length) {
                expected = string(&result[1]);
            }
            assert_eq!(
                describe(&data[..length]),
                expected,
                "{name}, {length} bytes"
            );
        }
        assert!(results.next().is_none(), "{name}");
        assert_accepted(&case[2], expected);
    }
    for case in list(&fixture["damaged"]) {
        assert_eq!(describe(&bytes(&case[0])), string(&case[1]), "{case}");
        assert_accepted(&case[2], string(&case[1]));
    }
}

/// Some decoders take `FF 00` or a reserved marker for stray bytes and would read the frame in it, others skip it by its
/// length, as the Mac's ImageIO does with `FF 00`.
#[test]
fn a_frame_cannot_hide_behind_a_marker_without_meaning() {
    let frame = |side: [u8; 2]| {
        let [a, b] = side;
        [
            0xFF, 0xC0, 0, 17, 8, a, b, a, b, 3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1,
        ]
    };
    let (hidden, shown) = (frame([0xFF, 0xFF]), frame([0, 16]));
    assert_eq!(describe(&[&[0xFF, 0xD8][..], &shown].concat()), "jpg 16x16");
    let length = 2 + hidden.len() as u8;
    for marker in [0x00, 0x02, 0xBF] {
        let start = [0xFF, 0xD8, 0xFF, marker, 0, length];
        let data = [&start[..], &hidden, &shown].concat();
        assert_eq!(describe(&data), "unreadable", "{marker:#04x}");
    }
}

#[test]
fn a_long_file_takes_no_time() {
    let data = |unit: &[u8]| {
        [
            &[0xFF, 0xD8][..],
            &unit.repeat(MAX_BYTES as usize / unit.len()),
        ]
        .concat()
    };
    for unit in [&[0xFF][..], &[0xFF, 0xD0], &[0xFF, 0xE0, 0, 2]] {
        assert_eq!(sniff(&data(unit)), Err(Problem::Unreadable));
    }
}
