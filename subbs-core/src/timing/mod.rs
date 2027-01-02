//! Finds how far a subtitle file is from the timing of another subtitle for the same video, or from
//! the speech in the video when there is no other subtitle.
//!
//! Only the times are compared, never the words, so the two can be in different languages.

pub mod align;
pub mod cues;
pub mod matroska;
pub mod sound;
#[cfg(test)]
pub mod testing;
pub mod tools;

use align::{Alignment, Refusal};
use cues::Interval;
use serde::{Deserialize, Serialize};
use std::{
    collections::HashMap,
    fmt,
    path::{Path, PathBuf},
    process::Command,
};
use tools::Tools;

/// What could not be used. The app has a message for each.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum Problem {
    Subtitle,
    Reference,
    Video,
    /// FFmpeg did not start or cannot be used.
    Tools,
    Cancelled,
}

/// A problem with its details, which are for the log and not translated.
#[derive(Debug, Serialize)]
pub struct Failure {
    pub code: Problem,
    pub message: String,
}

impl Failure {
    pub fn new(code: Problem, message: impl fmt::Display) -> Self {
        Self {
            code,
            message: message.to_string(),
        }
    }
}

impl fmt::Display for Failure {
    fn fmt(&self, f: &mut fmt::Formatter) -> fmt::Result {
        write!(f, "{:?}: {}", self.code, self.message)
    }
}

impl std::error::Error for Failure {}

/// A subtitle track inside a video. `index` counts the subtitle tracks from zero.
#[derive(Debug, Clone, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct EmbeddedTrack {
    pub index: usize,
    pub language: String,
    pub name: String,
    pub codec: String,
    #[serde(skip)]
    pub cues: Vec<Interval>,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase", default)]
#[derive(Default)]
pub struct Request {
    /// The video whose embedded subtitles may be used.
    pub video: Option<PathBuf>,
    /// Other subtitle files for the same video.
    pub references: Vec<PathBuf>,
    /// Compare with this embedded track only.
    pub embedded_index: Option<usize>,
    /// Listen to this when no other subtitle can be used.
    pub sound: Option<sound::Source>,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Reference {
    pub path: Option<PathBuf>,
    pub index: Option<usize>,
    pub language: String,
    pub name: String,
    /// Set when the speech in the video was the reference.
    pub sound: Option<sound::Heard>,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase", tag = "status")]
pub enum Outcome {
    #[serde(rename_all = "camelCase")]
    Aligned {
        #[serde(flatten)]
        alignment: Alignment,
        reference: Reference,
    },
    /// There was something to compare with, but nothing that fits.
    NoMatch,
    /// Too few lines in the subtitle, or in everything it could be compared with.
    TooShort,
    NoReference,
    /// The rest is about the sound of the video.
    NoSound,
    LittleSpeech,
    VideoTooShort,
}

/// The subtitle tracks inside a video, with their times when `with_cues` is set.
pub fn embedded_tracks(
    video: &Path,
    tools: &Tools,
    with_cues: bool,
) -> Result<Vec<EmbeddedTrack>, Failure> {
    match matroska::read(video, with_cues).map_err(|e| Failure::new(Problem::Video, e))? {
        Some(tracks) => Ok(tracks),
        None => match tools.ffprobe {
            Some(tool) => probe(tool, tools, video, with_cues),
            None => Ok(Vec::new()),
        },
    }
}

/// `report` gets the finished share while the sound is decoded, which is the slow part.
pub fn align_file(
    target: &Path,
    request: &Request,
    tools: &Tools,
    report: &mut dyn FnMut(f64),
) -> Result<Outcome, Failure> {
    let target_cues = cues::read(target).map_err(|e| Failure::new(Problem::Subtitle, e))?;
    let mut candidates: Vec<(Reference, Vec<Interval>)> = Vec::new();
    // One file that cannot be read does not stop the others from being used.
    let mut unread = None;
    for path in request.references.iter().filter(|path| *path != target) {
        match cues::read(path) {
            Ok(cues) => candidates.push((
                Reference {
                    path: Some(path.clone()),
                    index: None,
                    language: String::new(),
                    name: String::new(),
                    sound: None,
                },
                cues,
            )),
            Err(e) => unread = Some(Failure::new(Problem::Reference, e)),
        }
    }
    if let Some(video) = &request.video {
        for track in embedded_tracks(video, tools, true)? {
            if request
                .embedded_index
                .is_none_or(|only| only == track.index)
            {
                candidates.push((
                    Reference {
                        path: None,
                        index: Some(track.index),
                        language: track.language,
                        name: track.name,
                        sound: None,
                    },
                    track.cues,
                ));
            }
        }
    }
    tools.check()?;
    let outcome = compare(&target_cues, candidates);
    match (&outcome, &request.sound, unread) {
        // A few lines, such as the forced ones in many films, are as good as no other subtitle.
        (Outcome::NoReference | Outcome::TooShort, Some(source), _) => {
            hear(&target_cues, source, tools, report)
        }
        (Outcome::NoReference, None, Some(failure)) => Err(failure),
        _ => Ok(outcome),
    }
}

fn compare(target_cues: &[Interval], candidates: Vec<(Reference, Vec<Interval>)>) -> Outcome {
    if candidates.is_empty() {
        return Outcome::NoReference;
    }
    let mut best: Option<(Alignment, Reference)> = None;
    let mut compared = false;
    for (reference, reference_cues) in candidates {
        match align::align(&reference_cues, target_cues) {
            Ok(mut found) => {
                compared = true;
                // Subtitles inside the video were made for it. Another file could be just as late.
                if reference.index.is_some() && found.confident {
                    found.score += 1.0;
                }
                if best.as_ref().is_none_or(|(b, _)| found.score > b.score) {
                    best = Some((found, reference));
                }
            }
            Err(Refusal::NoMatch) => compared = true,
            Err(Refusal::TooShort) => {}
        }
    }
    match best {
        Some((alignment, reference)) => Outcome::Aligned {
            alignment,
            reference,
        },
        None if compared => Outcome::NoMatch,
        None => Outcome::TooShort,
    }
}

fn hear(
    target_cues: &[Interval],
    source: &sound::Source,
    tools: &Tools,
    report: &mut dyn FnMut(f64),
) -> Result<Outcome, Failure> {
    let found = sound::listen(source, tools, report)?;
    let found = found.and_then(|parts| sound::align(&parts, target_cues));
    tools.check()?;
    Ok(match found {
        Ok((alignment, heard)) => Outcome::Aligned {
            alignment,
            reference: Reference {
                path: None,
                index: None,
                language: String::new(),
                name: String::new(),
                sound: Some(heard),
            },
        },
        Err(sound::Refusal::NoSound) => Outcome::NoSound,
        Err(sound::Refusal::TooFewLines) => Outcome::TooShort,
        Err(sound::Refusal::VideoTooShort) => Outcome::VideoTooShort,
        Err(sound::Refusal::LittleSpeech) => Outcome::LittleSpeech,
        Err(sound::Refusal::NoMatch) => Outcome::NoMatch,
    })
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct Probed {
    streams: Vec<ProbedStream>,
    packets: Vec<ProbedPacket>,
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct ProbedStream {
    index: i64,
    codec_name: String,
    tags: HashMap<String, String>,
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct ProbedPacket {
    stream_index: i64,
    pts_time: String,
    duration_time: String,
    size: String,
}

/// For containers other than Matroska, such as MP4.
fn probe(
    tool: &Path,
    tools: &Tools,
    video: &Path,
    with_cues: bool,
) -> Result<Vec<EmbeddedTrack>, Failure> {
    let mut command = Command::new(tool);
    command.args(["-v", "error", "-select_streams", "s", "-of", "json"]);
    let mut entries = "stream=index,codec_name:stream_tags=language,title".to_owned();
    if with_cues {
        entries.push_str(":packet=stream_index,pts_time,duration_time,size");
    }
    command.args(["-show_entries", &entries]).arg(video);
    parse_probe(&tools.output(command)?).map_err(|e| Failure::new(Problem::Video, e))
}

fn parse_probe(json: &[u8]) -> serde_json::Result<Vec<EmbeddedTrack>> {
    let mut data: Probed = serde_json::from_slice(json)?;
    data.streams.sort_by_key(|s| s.index);
    let mut tracks: Vec<EmbeddedTrack> = Vec::new();
    let mut positions = HashMap::new();
    for (index, stream) in data.streams.into_iter().enumerate() {
        positions.insert(stream.index, index);
        tracks.push(EmbeddedTrack {
            index,
            language: stream.tags.get("language").cloned().unwrap_or_default(),
            name: stream.tags.get("title").cloned().unwrap_or_default(),
            codec: stream.codec_name,
            cues: Vec::new(),
        });
    }
    let millis = |s: &str| s.parse::<f64>().ok().map(|v| (v * 1000.0).round() as i64);
    for packet in &data.packets {
        // MP4 marks the pauses between lines with packets that hold only an empty text length.
        if packet.size.parse::<u64>().is_ok_and(|size| size <= 2) {
            continue;
        }
        if let (Some(&at), Some(start), Some(length)) = (
            positions.get(&packet.stream_index),
            millis(&packet.pts_time),
            millis(&packet.duration_time),
        ) {
            tracks[at].cues.push(Interval::new(start, start + length));
        }
    }
    Ok(tracks)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::AtomicBool;

    #[test]
    fn reads_probed_packets_and_skips_the_pauses() {
        let tracks = parse_probe(
            br#"{"packets":[
                {"stream_index":3,"pts_time":"0.000000","duration_time":"1.500000","size":"2"},
                {"stream_index":3,"pts_time":"1.500000","duration_time":"2.000000","size":"14"},
                {"stream_index":2,"pts_time":"9.000000","duration_time":"1.000000","size":"20"}],
              "streams":[{"index":2,"codec_name":"mov_text","tags":{"language":"eng"}},
                {"index":3,"codec_name":"mov_text","tags":{"language":"tur","title":"Full"}}]}"#,
        )
        .unwrap();
        assert_eq!(tracks.len(), 2);
        assert_eq!(tracks[0].cues, [Interval::new(9000, 10000)]);
        assert_eq!(tracks[1].cues, [Interval::new(1500, 3500)]);
        assert_eq!((tracks[1].index, tracks[1].name.as_str()), (1, "Full"));
    }

    const LINE: &str = "1\n00:00:01,000 --> 00:00:02,000\nHi\n";

    fn run(target: &Path, request: &Request) -> Result<Outcome, Failure> {
        let stop = AtomicBool::new(false);
        let tools = Tools {
            ffmpeg: None,
            ffprobe: None,
            stop: &stop,
        };
        align_file(target, request, &tools, &mut |_| {})
    }

    #[test]
    fn a_file_is_never_compared_with_itself() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("a.srt");
        std::fs::write(&path, LINE).unwrap();
        let request = Request {
            references: vec![path.clone()],
            ..Default::default()
        };
        assert!(matches!(run(&path, &request), Ok(Outcome::NoReference)));
    }

    #[test]
    fn each_file_that_cannot_be_read_is_named() {
        let dir = tempfile::tempdir().unwrap();
        let (path, missing) = (dir.path().join("a.srt"), dir.path().join("gone.srt"));
        std::fs::write(&path, LINE).unwrap();
        let code = |target: &Path, request: Request| run(target, &request).unwrap_err().code;
        assert_eq!(code(&missing, Request::default()), Problem::Subtitle);
        let other = |references: Vec<PathBuf>| Request {
            references,
            ..Default::default()
        };
        assert_eq!(
            code(&path, other(vec![missing.clone()])),
            Problem::Reference
        );
        let video = Request {
            video: Some(missing.clone()),
            ..Default::default()
        };
        assert_eq!(code(&path, video), Problem::Video);
        // With another one that can be read, there is still something to compare with.
        let readable = dir.path().join("b.srt");
        std::fs::write(&readable, LINE).unwrap();
        assert!(matches!(
            run(&path, &other(vec![missing, readable])),
            Ok(Outcome::TooShort)
        ));
        let sound = Request {
            sound: Some(sound::Source {
                path: path.clone(),
                index: 0,
            }),
            ..Default::default()
        };
        assert_eq!(code(&path, sound), Problem::Tools);
    }
}
