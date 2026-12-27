//! Reads when each line of an SRT, WebVTT or ASS file is on screen.

use encoding_rs::{UTF_16BE, UTF_16LE};
use regex::Regex;
use std::{fs, io, path::Path, sync::LazyLock};

const MAX_BYTES: u64 = 25 * 1024 * 1024;

/// Milliseconds from the start of the video.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
pub struct Interval {
    pub start: i64,
    pub end: i64,
}

impl Interval {
    pub fn new(start: i64, end: i64) -> Self {
        Self { start, end }
    }
}

static ARROW: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"^\s*(?:(\d{1,3}):)?(\d{1,2}):(\d{1,2})[,.](\d{1,3})\s*-->\s*(?:(\d{1,3}):)?(\d{1,2}):(\d{1,2})[,.](\d{1,3})",
    )
    .unwrap()
});
static ASS_TIME: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"^\s*(\d{1,3}):(\d{1,2}):(\d{1,2})[.,:](\d{1,3})\s*$").unwrap());
/// Shapes drawn with ASS commands, which are not lines anyone says.
static DRAWING: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"\{[^}]*\\p[1-9]").unwrap());

pub fn read(path: &Path) -> io::Result<Vec<Interval>> {
    if fs::metadata(path)?.len() > MAX_BYTES {
        return Err(io::Error::new(
            io::ErrorKind::InvalidData,
            "The subtitle file is larger than 25 MB.",
        ));
    }
    let bytes = fs::read(path)?;
    // Only the times matter and they are plain ASCII, so an old single-byte encoding needs no guessing.
    let text = match bytes.as_slice() {
        [0xFF, 0xFE, rest @ ..] => UTF_16LE.decode_without_bom_handling(rest).0,
        [0xFE, 0xFF, rest @ ..] => UTF_16BE.decode_without_bom_handling(rest).0,
        _ => String::from_utf8_lossy(&bytes),
    };
    Ok(parse(&text))
}

pub fn parse(text: &str) -> Vec<Interval> {
    let text = text.replace("\r\n", "\n").replace('\r', "\n");
    let mut cues = if text
        .lines()
        .any(|l| l.trim().eq_ignore_ascii_case("[events]"))
    {
        parse_ass(&text)
    } else {
        parse_arrows(&text)
    };
    cues.retain(|c| c.end > c.start);
    cues.sort_unstable();
    cues
}

fn parse_arrows(text: &str) -> Vec<Interval> {
    let mut cues = Vec::new();
    let mut lines = text.lines().peekable();
    while let Some(line) = lines.next() {
        let Some(found) = ARROW.captures(line) else {
            continue;
        };
        let time = |first: usize| {
            millis(std::array::from_fn(|i| {
                found.get(first + i).map_or("", |m| m.as_str())
            }))
        };
        // A cue with no text shows nothing.
        if lines.peek().is_some_and(|next| !next.trim().is_empty()) {
            cues.push(Interval::new(time(1), time(5)));
        }
    }
    cues
}

fn parse_ass(text: &str) -> Vec<Interval> {
    let mut cues = Vec::new();
    let mut events = false;
    let (mut start, mut end, mut columns) = (1, 2, 10);
    for line in text.lines().map(str::trim) {
        if line.starts_with('[') {
            events = line.eq_ignore_ascii_case("[events]");
        } else if let Some(format) = strip_label(line, "format:").filter(|_| events) {
            let names: Vec<_> = format.split(',').map(|n| n.trim().to_lowercase()).collect();
            let at = |name: &str| names.iter().position(|n| n == name);
            if let (Some(s), Some(e)) = (at("start"), at("end")) {
                (start, end, columns) = (s, e, names.len());
            }
        } else if let Some(event) = strip_label(line, "dialogue:").filter(|_| events) {
            let parts: Vec<_> = event.splitn(columns, ',').collect();
            let time = |at: usize| {
                let found = ASS_TIME.captures(parts.get(at)?)?;
                Some(millis(std::array::from_fn(|i| {
                    found.get(1 + i).map_or("", |m| m.as_str())
                })))
            };
            let words = parts.get(columns - 1).copied().unwrap_or("");
            if words.trim().is_empty() || DRAWING.is_match(words) {
                continue;
            }
            if let (Some(s), Some(e)) = (time(start), time(end)) {
                cues.push(Interval::new(s, e));
            }
        }
    }
    cues
}

fn strip_label<'a>(line: &'a str, label: &str) -> Option<&'a str> {
    line.get(..label.len())
        .filter(|head| head.eq_ignore_ascii_case(label))
        .map(|_| &line[label.len()..])
}

/// Hours, minutes, seconds and a decimal fraction of one to three digits.
fn millis(parts: [&str; 4]) -> i64 {
    let [h, m, s, fraction] = parts.map(|p| p.parse::<i64>().unwrap_or(0));
    let unit = [100, 10, 1][parts[3].len().clamp(1, 3) - 1];
    ((h * 60 + m) * 60 + s) * 1000 + fraction * unit
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn srt_and_vtt() {
        let cues = parse(
            "WEBVTT\n\n1\n00:01.500 --> 00:02.000 line:0\nHello\n\n2\n01:00:00,5 --> 01:00:01,25\r\nTwo\r\nlines\n\n3\n00:00:05,000 --> 00:00:06,000\n\n4\n00:00:09,000 --> 00:00:08,000\nBackwards\n",
        );
        assert_eq!(
            cues,
            [
                Interval::new(1500, 2000),
                Interval::new(3_600_500, 3_601_250)
            ]
        );
    }

    #[test]
    fn ass_uses_its_own_columns_and_skips_drawings_and_comments() {
        let cues = parse(
            "[Script Info]\nTitle: x\n[Events]\nFormat: Start, End, Style, Text\nDialogue: 0:00:02.50,0:00:04.00,Main,{\\i1}Hi, there\nComment: 0:00:05.00,0:00:06.00,Main,note\nDialogue: 0:00:07.00,0:00:08.00,Sign,{\\an7\\p1}m 0 0 l 10 0\nDialogue: 0:00:09.00,0:00:10.00,Main,\n",
        );
        assert_eq!(cues, [Interval::new(2500, 4000)]);
    }

    #[test]
    fn legacy_and_utf16_files() {
        let dir = tempfile::tempdir().unwrap();
        let text = "1\n00:00:01,000 --> 00:00:02,000\nI\u{15f}\u{131}k\n";
        let turkish = dir.path().join("tr.srt");
        fs::write(&turkish, encoding_rs::WINDOWS_1254.encode(text).0).unwrap();
        let wide = dir.path().join("wide.srt");
        let mut bytes = vec![0xFF, 0xFE];
        bytes.extend(text.encode_utf16().flat_map(u16::to_le_bytes));
        fs::write(&wide, bytes).unwrap();
        for path in [turkish, wide] {
            assert_eq!(read(&path).unwrap(), [Interval::new(1000, 2000)]);
        }
    }

    #[test]
    fn odd_lines_do_not_panic() {
        for text in [
            "",
            "-->",
            "[Events]\nDialogue:",
            "[Events]\nDialogue: é,é,é",
            "[Events]\nFormat: Start, End\nDialogue: 0:00:01.00,0:00:02.00",
            "é[Events]",
        ] {
            parse(text);
        }
    }
}
