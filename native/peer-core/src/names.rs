//! File names: which are safe to accept, and how received files are organised on disk.

use std::{
    collections::HashSet,
    path::{Path, PathBuf},
    sync::LazyLock,
};

use fancy_regex::Regex;
use unicode_normalization::{is_nfc, UnicodeNormalization};

use crate::error::{check, Res};

const VIDEO_TYPES: [(&str, &str); 7] = [
    ("mp4", "video/mp4"),
    ("mkv", "video/x-matroska"),
    ("mov", "video/quicktime"),
    ("m4v", "video/mp4"),
    ("webm", "video/webm"),
    ("avi", "video/x-msvideo"),
    ("ts", "video/mp2t"),
];
const SUBTITLES: [&str; 4] = ["srt", "ass", "ssa", "vtt"];
const AUDIO: [&str; 15] = [
    "aac", "ac3", "eac3", "dts", "flac", "m4a", "mka", "mp3", "ogg", "opus", "wav", "wma", "aiff",
    "aif", "alac",
];

fn regex(pattern: &str) -> Regex {
    Regex::new(pattern).expect("constant pattern")
}

static EPISODE: LazyLock<Regex> = LazyLock::new(|| {
    regex(
        r"(?i)(?<![\p{L}\p{N}])(?:(?:s(?<sa>[0-9]{1,3})[ ._-]*e|(?<sb>[0-9]{1,3})x|e(?:p(?:isode)?[ ._-]*)?)(?<number>[0-9]{1,4}))(?:(?:[ ._]*e|[ ._]*-[ ._]*e?)(?<last>[0-9]{1,4}))?(?![\p{L}\p{N}])",
    )
});
static RELEASE_TAG: LazyLock<Regex> = LazyLock::new(|| {
    regex(
        r"(?i)(?<![\p{L}\p{N}])(?:[0-9]{3,4}[pi]|4k|uhd|hdr10\+?|hdr|dolby[ ._-]?vision|dv|web[ ._-]?(?:dl|rip)|blu[ ._-]?ray|bdrip|brrip|hdtv|dvd(?:rip)?|remux|(?:[xh][ ._-]?)26[45]|hevc|avc|av1|aac|dts(?:[ ._-]?hd)?|truehd|(?:e?ac3|ddp?|atmos)|10[ ._-]?bit|proper|repack|multi|dual[ ._-]?audio)(?![\p{L}\p{N}])",
    )
});
static LEADING_GROUPS: LazyLock<Regex> = LazyLock::new(|| regex(r"^(?:\[[^\]]+\][ ._-]*)+"));
static TRAILING_GROUPS: LazyLock<Regex> = LazyLock::new(|| regex(r"(?:[ ._-]*\[[^\]]+\])+$"));

/// Splits like Node's `path.extname`: a leading dot is part of the name, not an extension.
pub fn split_ext(name: &str) -> (&str, &str) {
    match name.rfind('.') {
        Some(at) if at > 0 => name.split_at(at),
        _ => (name, ""),
    }
}

fn ext(name: &str) -> String {
    split_ext(name).1.trim_start_matches('.').to_lowercase()
}

pub fn video_type(name: &str) -> Option<&'static str> {
    let ext = ext(name);
    VIDEO_TYPES
        .iter()
        .find(|(e, _)| *e == ext)
        .map(|(_, mime)| *mime)
}

pub fn is_subtitle(name: &str) -> bool {
    SUBTITLES.contains(&ext(name).as_str())
}

pub fn is_audio(name: &str) -> bool {
    AUDIO.contains(&ext(name).as_str())
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum Kind {
    Video,
    Audio,
    Subtitle,
}

pub fn kind_of(name: &str) -> Kind {
    if video_type(name).is_some() {
        Kind::Video
    } else if is_audio(name) {
        Kind::Audio
    } else {
        Kind::Subtitle
    }
}

fn is_forbidden(c: char) -> bool {
    matches!(c, '<' | '>' | ':' | '"' | '/' | '\\' | '|' | '?' | '*')
        || c.is_control()
        || matches!(c as u32, 0x202A..=0x202E | 0x2066..=0x2069)
}

/// Device names Windows reserves in every folder, whatever the extension.
fn is_reserved(stem: &str) -> bool {
    let s = stem.trim_end_matches(' ').to_lowercase();
    if matches!(
        s.as_str(),
        "con" | "prn" | "aux" | "nul" | "conin$" | "conout$"
    ) {
        return true;
    }
    s.strip_prefix("com")
        .or_else(|| s.strip_prefix("lpt"))
        .is_some_and(|n| {
            let mut chars = n.chars();
            matches!(chars.next(), Some('0'..='9' | '¹' | '²' | '³')) && chars.next().is_none()
        })
}

fn is_plain_name(name: &str) -> bool {
    !name.is_empty()
        && name.len() <= 180
        && is_nfc(name)
        && !name.contains(is_forbidden)
        && !name.starts_with(['.', ' '])
        && !name.ends_with(['.', ' '])
        && !is_reserved(name.split('.').next().unwrap_or_default())
}

pub fn check_name(name: &str, companion: bool) -> Res<()> {
    let known = if companion {
        is_subtitle(name) || is_audio(name)
    } else {
        video_type(name).is_some()
    };
    check(
        is_plain_name(name) && known,
        "Unsafe or unsupported filename",
    )
}

pub fn check_subtitle_name(name: &str) -> Res<()> {
    check(
        is_plain_name(name)
            && !name.contains("..")
            && is_subtitle(name)
            && !split_ext(name).0.trim().is_empty(),
        "Unsafe or unsupported subtitle filename",
    )
}

fn strip(re: &Regex, text: &str) -> String {
    re.replace(text, "").into_owned()
}

fn release_tag(text: &str) -> Option<usize> {
    RELEASE_TAG.find(text).ok().flatten().map(|m| m.start())
}

pub fn sanitize_segment(text: &str, fallback: &str) -> String {
    let edge = |c: char| matches!(c, '.' | '_' | '-');
    let mut clean = strip(&LEADING_GROUPS, &text.nfc().collect::<String>());
    if let Some(at) = release_tag(&clean).filter(|at| *at > 0) {
        clean.truncate(at);
    }
    let clean = strip(&TRAILING_GROUPS, &clean);
    let mut out = String::with_capacity(clean.len());
    let mut gap = false;
    for c in clean.chars() {
        if is_forbidden(c) || c.is_whitespace() || edge(c) {
            gap = true;
        } else {
            if gap && !out.is_empty() {
                out.push('_');
            }
            gap = false;
            out.push(c);
        }
    }
    while out.len() > 80 {
        out.pop();
        out.truncate(out.trim_end_matches(edge).len());
    }
    if out.is_empty() || is_reserved(&out) {
        fallback.to_owned()
    } else {
        out
    }
}

fn clean_text(text: &str) -> String {
    let edge = |c: char| matches!(c, ' ' | '-' | '[' | '(' | '{');
    let mut clean = strip(&LEADING_GROUPS, text.trim());
    if let Some(at) = release_tag(&clean) {
        clean.truncate(at);
    }
    strip(&TRAILING_GROUPS, &clean)
        .split(|c: char| c == '.' || c == '_' || c.is_whitespace())
        .filter(|part| !part.is_empty())
        .collect::<Vec<_>>()
        .join(" ")
        .trim_matches(edge)
        .to_owned()
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct VideoName {
    pub is_episode: bool,
    pub series: String,
    pub season: Option<u32>,
    pub token: String,
    pub title: String,
    pub ext: String,
}

pub fn parse_video_name(filename: &str) -> VideoName {
    let (stem, raw_ext) = split_ext(filename);
    let ext = raw_ext.to_lowercase();
    let Ok(Some(found)) = EPISODE.captures(stem) else {
        let title = clean_text(stem);
        return VideoName {
            is_episode: false,
            series: String::new(),
            season: None,
            token: String::new(),
            title: if title.is_empty() {
                stem.to_owned()
            } else {
                title
            },
            ext,
        };
    };
    let number = |name: &str| -> Option<u32> { found.name(name)?.as_str().parse().ok() };
    let season = number("sa").or_else(|| number("sb"));
    let mut token = season.map(|s| format!("S{s:02}")).unwrap_or_default();
    token += &format!("E{:02}", number("number").unwrap_or(0));
    if let Some(last) = number("last") {
        token += &format!("E{last:02}");
    }
    let whole = found.get(0).expect("group 0 always matches");
    let series = clean_text(&stem[..whole.start()]);
    let title = [
        clean_text(&stem[whole.end()..]),
        series.clone(),
        token.clone(),
    ]
    .into_iter()
    .find(|t| !t.is_empty())
    .unwrap_or_default();
    VideoName {
        is_episode: true,
        series,
        season,
        token,
        title,
        ext,
    }
}

/// Turns `Show.S01E02.tr.forced.srt` into `.tr.forced`, so players still see the language.
fn companion_suffix(name: &str, video_stem: &str) -> (String, String) {
    let (stem, raw_ext) = split_ext(name);
    let prefix = format!("{}.", video_stem.to_lowercase());
    let mut tail = stem.to_owned();
    if stem.to_lowercase().starts_with(&prefix) && stem.is_char_boundary(prefix.len()) {
        tail = stem[prefix.len()..].to_owned();
    } else {
        let parts: Vec<&str> = stem.split('.').collect();
        let n = parts.len();
        let digits = |s: &str| !s.is_empty() && s.bytes().all(|b| b.is_ascii_digit());
        let flag = |s: &str| matches!(s.to_lowercase().as_str(), "forced" | "sdh" | "cc");
        let keep = if n >= 2 && digits(parts[n - 2]) {
            1
        } else if n >= 3 && flag(parts[n - 1]) {
            3
        } else {
            n.min(2)
        };
        if n >= 2 {
            tail = parts[n - keep..].join(".");
        }
    }
    let after_digits = tail.trim_start_matches(|c: char| c.is_ascii_digit());
    if after_digits.len() < tail.len() && after_digits.starts_with([' ', '.', '_', '-']) {
        tail = after_digits
            .trim_start_matches([' ', '.', '_', '-'])
            .to_owned();
    }
    let (mut lang, mut forced, mut sdh) = (String::new(), false, false);
    for token in tail
        .split(|c: char| matches!(c, '.' | '_' | '[' | ']' | '(' | ')') || c.is_whitespace())
        .filter(|t| !t.is_empty())
        .rev()
    {
        let token = token.to_lowercase();
        let looks_like_language =
            (2..=3).contains(&token.len()) && token.bytes().all(|b| b.is_ascii_lowercase());
        if token == "forced" {
            forced = true;
        } else if token == "sdh" || token == "cc" {
            sdh = true;
        } else if looks_like_language && lang.is_empty() {
            lang = token;
        } else if !lang.is_empty() {
            break;
        }
    }
    let mut suffix = String::new();
    for bit in [
        lang.as_str(),
        if forced { "forced" } else { "" },
        if sdh { "sdh" } else { "" },
    ] {
        if !bit.is_empty() {
            suffix.push('.');
            suffix.push_str(bit);
        }
    }
    (suffix, raw_ext.to_lowercase())
}

#[derive(Debug, Clone, Default)]
pub struct PlanOptions {
    pub is_season: bool,
    pub series_hint: Option<String>,
    pub season_hint: Option<u32>,
    pub episode_index: Option<usize>,
    pub video_name: Option<String>,
}

#[derive(Debug, Clone)]
pub struct Companion {
    pub dest: PathBuf,
    pub dir: PathBuf,
    pub audio: bool,
}

#[derive(Debug, Clone)]
pub struct TargetPlan {
    pub is_series: bool,
    pub segments: Vec<String>,
    pub folder: PathBuf,
    pub video_dest: PathBuf,
    pub companions: Vec<Companion>,
}

pub fn plan_targets(
    root: &Path,
    video_name: &str,
    companions: &[&str],
    options: &PlanOptions,
    copy: Option<u32>,
) -> TargetPlan {
    let meta = parse_video_name(video_name);
    let is_series = meta.is_episode || options.is_season;
    let (segments, mut stem) = if is_series {
        let source = [
            Some(meta.series.as_str()),
            options.series_hint.as_deref(),
            Some(meta.title.as_str()),
        ]
        .into_iter()
        .flatten()
        .find(|s| !s.is_empty())
        .unwrap_or_default();
        let series = sanitize_segment(source, "Series");
        let season = meta.season.or(options.season_hint).unwrap_or(1);
        let stem = if !meta.token.is_empty() {
            format!("{series}_{}", meta.token)
        } else {
            let title = sanitize_segment(&meta.title, "Episode");
            match options.episode_index {
                Some(i) => format!("{title}_E{:02}", i + 1),
                None => title,
            }
        };
        let folder = format!("{series}_Season_{season}");
        (vec!["Series".to_owned(), series, folder], stem)
    } else {
        let movie = sanitize_segment(&meta.title, "Movie");
        (vec!["Movies".to_owned(), movie.clone()], movie)
    };
    if let Some(n) = copy {
        stem += &format!("_{n}");
    }
    let folder = segments.iter().fold(root.to_owned(), |p, s| p.join(s));
    let video_dest = folder.join(format!("{stem}{}", meta.ext));
    let key = |p: &Path| p.to_string_lossy().to_uppercase();
    let mut used = HashSet::from([key(&video_dest)]);
    let video_stem = split_ext(video_name).0;
    let companions = companions
        .iter()
        .map(|name| {
            let audio = is_audio(name);
            let (suffix, ext) = companion_suffix(name, video_stem);
            let dir = if audio {
                folder.join("Audio")
            } else {
                folder.clone()
            };
            let mut dest = dir.join(format!("{stem}{suffix}{ext}"));
            let mut n = 2;
            while !used.insert(key(&dest)) {
                dest = dir.join(format!("{stem}{suffix}.{n}{ext}"));
                n += 1;
            }
            Companion { dest, dir, audio }
        })
        .collect();
    TargetPlan {
        is_series,
        segments,
        folder,
        video_dest,
        companions,
    }
}
