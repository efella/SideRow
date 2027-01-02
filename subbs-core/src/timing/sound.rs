//! Matches a subtitle with the speech in the sound of a video, for when there is no other subtitle.
//!
//! Five parts spread over the video are enough, so most of the file is never read. Nothing is
//! recognised as words: speech is sound between 250 and 3400 Hz that stands out from what is around
//! it and goes up and down at the speed of syllables. Where the subtitle shows text, there should be
//! speech, and several parts have to agree on the same shift.

use super::{
    align::{in_parallel, rate_pairs, starts, Alignment},
    cues::Interval,
    tools::Tools,
    Failure, Problem,
};
use serde::{Deserialize, Serialize};
use std::{path::PathBuf, process::Command};

pub const RATE: usize = 16_000;
/// Speech is measured in steps of 10 ms.
const STEP: i64 = 10;
const SAMPLES: usize = RATE / 1000 * STEP as usize;

/// Where the parts are, as a share of the video. The start and the end have logos and credits.
const PARTS: [f64; 5] = [0.15, 0.35, 0.55, 0.75, 0.88];
const LONGEST_PART: f64 = 240.0;
/// Of the video, so that two parts never overlap.
const PART_SHARE: f64 = 0.13;
const SHORTEST_VIDEO: f64 = 360.0;

/// The largest shift that is looked for, in steps.
const RANGE: i64 = 5 * 60 * 1000 / STEP;
/// The shifts that are tried are this far apart. The start times of the lines do the rest.
const COARSE: i64 = 5;
/// Parts whose best shifts are this close agree.
const SAME_SHIFT: i64 = 1500 / STEP;
const MIN_LINES: usize = 10;

/// Measured with 36 made-up films of 10 to 100 minutes, with computer voices under music and noise.
/// With 216 subtitles of other films, never more than two parts agreed, the sound and the subtitle
/// never agreed better than 0.25 (from -1 to 1), never stood out from other shifts by more than 4.7
/// standard deviations, and speech never grew by more than 0.18 where lines start. With the right
/// subtitle these were at least 0.3, 7.1 and 0.2. Of those, 35 were accepted, at most 0.07 seconds
/// off, and one was refused because too few parts agreed.
const MIN_PARTS: usize = 3;
const MIN_AGREEMENT: f64 = 0.25;
const MIN_CONTRAST: f64 = 5.0;
const MIN_RISE: f64 = 0.1;
const SURE_PARTS: usize = 4;
const SURE_CONTRAST: f64 = 6.0;

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Source {
    /// The video, or a file with only its sound.
    pub path: PathBuf,
    /// Counts the audio tracks from zero.
    #[serde(default)]
    pub index: usize,
}

/// How many of the parts with speech agree on the result.
#[derive(Debug, Clone, Copy, PartialEq, Serialize)]
pub struct Heard {
    pub fits: usize,
    pub parts: usize,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Refusal {
    /// The file has no sound.
    NoSound,
    TooFewLines,
    VideoTooShort,
    LittleSpeech,
    NoMatch,
}

/// One part of the sound. `start` is in milliseconds from the start of the video.
pub struct Part {
    pub start: i64,
    /// From 0 to 1, for every step.
    speech: Vec<f32>,
}

impl Part {
    pub fn new(start: i64, samples: &[i16]) -> Self {
        Self {
            start,
            speech: speech(samples),
        }
    }

    /// Whether anyone seems to speak for more than a few seconds.
    fn speaks(&self) -> bool {
        let steps = self.speech.iter().filter(|s| **s > 0.2).count();
        steps as i64 * STEP >= 5_000
    }
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct Probed {
    streams: Vec<ProbedStream>,
    format: ProbedFormat,
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct ProbedStream {
    channel_layout: String,
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct ProbedFormat {
    duration: String,
}

/// Decodes the parts with FFmpeg. `progress` gets the finished share.
pub fn listen(
    source: &Source,
    tools: &Tools,
    progress: &mut dyn FnMut(f64),
) -> Result<Result<Vec<Part>, Refusal>, Failure> {
    let missing = || Failure::new(Problem::Tools, "No FFmpeg");
    let (ffmpeg, ffprobe) = (
        tools.ffmpeg.ok_or_else(missing)?,
        tools.ffprobe.ok_or_else(missing)?,
    );
    let mut command = Command::new(ffprobe);
    command
        .args(["-v", "error", "-select_streams", "a", "-of", "json"])
        .args(["-show_entries", "stream=channel_layout:format=duration"])
        .arg(&source.path);
    let found: Probed = serde_json::from_slice(&tools.output(command)?)
        .map_err(|e| Failure::new(Problem::Video, e.to_string()))?;
    // A track that only the player knows falls back to the first one.
    let track = if source.index < found.streams.len() {
        source.index
    } else {
        0
    };
    let Some(stream) = found.streams.get(track) else {
        return Ok(Err(Refusal::NoSound));
    };
    let length: f64 = found.format.duration.parse().unwrap_or(0.0);
    if length < SHORTEST_VIDEO {
        return Ok(Err(Refusal::VideoTooShort));
    }
    let part = (length * PART_SHARE).min(LONGEST_PART);
    // Films have almost all speech in the middle channel. The other two are for files without it.
    let middle = ["5.", "6.", "7."]
        .iter()
        .any(|layout| stream.channel_layout.starts_with(layout));
    let mut filter = String::new();
    if middle {
        filter.push_str("pan=mono|c0=0.7*FC+0.15*FL+0.15*FR,");
    }
    // Fills gaps with silence, so that the sound stays where it is in the video.
    filter.push_str("aresample=16000:async=1:first_pts=0");

    let mut parts = Vec::with_capacity(PARTS.len());
    for (done, share) in PARTS.iter().enumerate() {
        progress(done as f64 / PARTS.len() as f64);
        let start = length * share - part / 2.0;
        let mut command = Command::new(ffmpeg);
        command
            .args(["-v", "error", "-nostdin"])
            .args(["-ss", &format!("{start:.3}"), "-t", &format!("{part:.3}")])
            .arg("-i")
            .arg(&source.path)
            .args(["-map", &format!("0:a:{track}"), "-af", &filter])
            .args(["-ac", "1", "-ar", "16000", "-f", "s16le", "pipe:1"]);
        let samples: Vec<i16> = tools
            .output(command)?
            .chunks_exact(2)
            .map(|b| i16::from_le_bytes([b[0], b[1]]))
            .collect();
        parts.push(Part::new((start * 1000.0).round() as i64, &samples));
    }
    progress(1.0);
    Ok(Ok(parts))
}

pub fn align(parts: &[Part], target: &[Interval]) -> Result<(Alignment, Heard), Refusal> {
    let lines = starts(target);
    if lines.len() < MIN_LINES {
        return Err(Refusal::TooFewLines);
    }
    let parts: Vec<&Part> = parts.iter().filter(|p| p.speaks()).collect();
    if parts.len() < MIN_PARTS {
        return Err(Refusal::LittleSpeech);
    }
    let sums: Vec<Vec<f64>> = parts.iter().map(|p| sums(&p.speech)).collect();
    let found = in_parallel(rate_pairs(), |(scale, names)| {
        let peak = search(&parts, &sums, target, scale);
        let fit = peak.map(|p| sharpen(&parts, &sums, &lines, scale, p.shift));
        (peak, fit, scale, names)
    });
    let best = found
        .iter()
        .filter_map(|(peak, ..)| peak.map(|p| p.agreement))
        .fold(0.0, f64::max);
    let (peak, (offset, rise), scale, names) = found
        .into_iter()
        .filter_map(|(peak, fit, scale, names)| Some((peak?, fit?, scale, names)))
        .filter(|(peak, ..)| peak.agreement >= best * 0.85)
        .max_by(|a, b| {
            // No change of rate wins when a change does not fit clearly better.
            let value = |rise: f64, same: bool| rise + if same { 0.01 } else { 0.0 };
            value(a.1 .1, a.3.is_none()).total_cmp(&value(b.1 .1, b.3.is_none()))
        })
        .ok_or(Refusal::NoMatch)?;
    if peak.fits < MIN_PARTS
        || peak.agreement < MIN_AGREEMENT
        || peak.contrast < MIN_CONTRAST
        || rise < MIN_RISE
    {
        return Err(Refusal::NoMatch);
    }
    let moved = |time: i64| (time as f64 * scale).round() as i64 + offset - time;
    Ok((
        Alignment {
            scale,
            offset_ms: offset,
            from_fps: names.map(|n| n.0),
            to_fps: names.map(|n| n.1),
            first_shift_ms: moved(lines[0]),
            last_shift_ms: moved(lines[lines.len() - 1]),
            matched: peak.fits as f64 / parts.len() as f64,
            score: peak.agreement,
            confident: peak.fits >= SURE_PARTS && peak.contrast >= SURE_CONTRAST,
            uneven: false,
        },
        Heard {
            fits: peak.fits,
            parts: parts.len(),
        },
    ))
}

#[derive(Debug, Clone, Copy)]
struct Peak {
    /// Steps to add to the subtitle.
    shift: i64,
    agreement: f64,
    contrast: f64,
    /// Parts that would choose the same shift on their own.
    fits: usize,
}

fn search(parts: &[&Part], sums: &[Vec<f64>], target: &[Interval], scale: f64) -> Option<Peak> {
    let each: Vec<Vec<f64>> = parts
        .iter()
        .zip(sums)
        .map(|(part, sums)| agreement(part, sums, target, scale))
        .collect();
    let all: Vec<f64> = (0..each[0].len())
        .map(|at| each.iter().map(|part| part[at]).sum::<f64>() / each.len() as f64)
        .collect();
    let top = |values: &[f64]| (0..values.len()).max_by(|a, b| values[*a].total_cmp(&values[*b]));
    let best = top(&all)?;
    let mean = all.iter().sum::<f64>() / all.len() as f64;
    let spread = all.iter().map(|v| (v - mean).powi(2)).sum::<f64>() / all.len() as f64;
    let near = SAME_SHIFT / COARSE;
    Some(Peak {
        shift: best as i64 * COARSE - RANGE,
        agreement: all[best],
        contrast: (all[best] - mean) / spread.max(1e-9).sqrt(),
        fits: each
            .iter()
            .filter_map(|part| top(part))
            .filter(|at| (*at as i64 - best as i64).abs() <= near)
            .count(),
    })
}

/// For every shift, how well speech and text go together in one part, from -1 to 1.
fn agreement(part: &Part, sums: &[f64], target: &[Interval], scale: f64) -> Vec<f64> {
    let length = part.speech.len() as i64;
    let n = length as f64;
    let total = sums[sums.len() - 1];
    let squares: f64 = part.speech.iter().map(|s| f64::from(*s).powi(2)).sum();
    let spread = squares - total * total / n;
    let place =
        |time: i64| ((time as f64 * scale - part.start as f64) / STEP as f64).round() as i64;
    let lines: Vec<(i64, i64)> = joined(target)
        .into_iter()
        .map(|(start, end)| (place(start), place(end)))
        .filter(|(start, end)| *end > -RANGE && *start < length + RANGE)
        .collect();
    (-RANGE..=RANGE)
        .step_by(COARSE as usize)
        .map(|shift| {
            let (mut both, mut shown) = (0.0, 0);
            for (start, end) in &lines {
                let (from, to) = (
                    (start + shift).clamp(0, length),
                    (end + shift).clamp(0, length),
                );
                both += sums[to as usize] - sums[from as usize];
                shown += to - from;
            }
            let shown = shown as f64;
            // A line or two can fit anywhere.
            if shown < n * 0.03 {
                return 0.0;
            }
            let text = shown - shown * shown / n;
            (both - shown * total / n) / (spread * text).max(1e-9).sqrt()
        })
        .collect()
}

/// Text stays on screen after the last word, which pulls the best shift to the front. The moments
/// when lines start have no such error: speech grows there. Returns the shift in milliseconds and
/// how much it grows.
fn sharpen(
    parts: &[&Part],
    sums: &[Vec<f64>],
    lines: &[i64],
    scale: f64,
    shift: i64,
) -> (i64, f64) {
    const REACH: i64 = 800 / STEP;
    const SIDE: i64 = 600 / STEP;
    let places: Vec<(usize, i64)> = parts
        .iter()
        .enumerate()
        .flat_map(|(i, part)| {
            let inside = SIDE + REACH..part.speech.len() as i64 - SIDE - REACH;
            lines
                .iter()
                .map(move |line| (*line as f64 * scale - part.start as f64) / STEP as f64)
                .map(move |at| at.round() as i64 + shift)
                .filter(move |at| inside.contains(at))
                .map(move |at| (i, at))
        })
        .collect();
    let growth = |by: i64| {
        let sum: f64 = places
            .iter()
            .map(|(part, at)| {
                let speech = |time: i64| sums[*part][(at + by + time) as usize];
                speech(SIDE) - 2.0 * speech(0) + speech(-SIDE)
            })
            .sum();
        sum / SIDE as f64 / places.len().max(1) as f64
    };
    let (by, rise) = (-REACH..=REACH)
        .map(|by| (by, growth(by)))
        .max_by(|a, b| a.1.total_cmp(&b.1))
        .unwrap();
    ((shift + by) * STEP, rise)
}

/// When any text shows, with overlapping lines joined.
fn joined(cues: &[Interval]) -> Vec<(i64, i64)> {
    let mut spans: Vec<(i64, i64)> = Vec::with_capacity(cues.len());
    for cue in cues {
        match spans.last_mut() {
            Some(last) if cue.start <= last.1 => last.1 = last.1.max(cue.end),
            _ => spans.push((cue.start, cue.end)),
        }
    }
    spans
}

/// The sum of everything before each place.
fn sums(values: &[f32]) -> Vec<f64> {
    let mut total = 0.0;
    std::iter::once(0.0)
        .chain(values.iter().map(|v| {
            total += f64::from(*v);
            total
        }))
        .collect()
}

/// How much each step sounds like speech, from 0 to 1.
fn speech(samples: &[i16]) -> Vec<f32> {
    let loud = loudness(samples);
    if loud.is_empty() {
        return Vec::new();
    }
    let floor = floor(&loud);
    let short = average(&loud, 2);
    let long = average(&loud, 15);
    let swing: Vec<f32> = short
        .iter()
        .zip(&long)
        .map(|(a, b)| (a - b).powi(2))
        .collect();
    let (swing, near) = (average(&swing, 30), average(&loud, 7));
    (0..loud.len())
        .map(|i| {
            let above = ((near[i] - floor[i]) / 18.0).clamp(0.0, 1.0);
            let syllables = (swing[i].max(0.0).sqrt() / 6.0).min(1.0);
            above * syllables
        })
        .collect()
}

/// Decibels between 250 and 3400 Hz in each step.
fn loudness(samples: &[i16]) -> Vec<f32> {
    let (mut high, mut low) = (Filter::new(250.0, true), Filter::new(3400.0, false));
    samples
        .chunks_exact(SAMPLES)
        .map(|step| {
            let power: f32 = step
                .iter()
                .map(|s| low.next(high.next(f32::from(*s) / 32768.0)).powi(2))
                .sum();
            10.0 * (power / SAMPLES as f32 + 1e-6).log10()
        })
        .collect()
}

/// The quiet level around each step: a fifth of the 16 seconds around it is quieter.
fn floor(loud: &[f32]) -> Vec<f32> {
    const TENTHS: usize = 10;
    let coarse: Vec<f32> = loud
        .chunks(TENTHS)
        .map(|c| c.iter().sum::<f32>() / c.len() as f32)
        .collect();
    let quiet: Vec<f32> = (0..coarse.len())
        .map(|i| {
            let mut around = coarse[i.saturating_sub(80)..(i + 81).min(coarse.len())].to_vec();
            let at = around.len() / 5;
            *around.select_nth_unstable_by(at, f32::total_cmp).1
        })
        .collect();
    (0..loud.len()).map(|i| quiet[i / TENTHS]).collect()
}

/// The mean of each value and `side` values before and after it.
fn average(values: &[f32], side: usize) -> Vec<f32> {
    let sums = sums(values);
    (0..values.len())
        .map(|i| {
            let (from, to) = (i.saturating_sub(side), (i + side + 1).min(values.len()));
            ((sums[to] - sums[from]) / (to - from) as f64) as f32
        })
        .collect()
}

/// A second order Butterworth filter.
struct Filter {
    b: [f32; 3],
    a: [f32; 2],
    past: [f32; 2],
}

impl Filter {
    fn new(hertz: f32, high: bool) -> Self {
        let (sin, cos) = (std::f32::consts::TAU * hertz / RATE as f32).sin_cos();
        let alpha = sin / std::f32::consts::SQRT_2;
        let side = if high { 1.0 + cos } else { 1.0 - cos } / 2.0;
        let middle = if high { -2.0 * side } else { 2.0 * side };
        let whole = 1.0 + alpha;
        Self {
            b: [side / whole, middle / whole, side / whole],
            a: [-2.0 * cos / whole, (1.0 - alpha) / whole],
            past: [0.0; 2],
        }
    }

    fn next(&mut self, x: f32) -> f32 {
        let y = self.b[0] * x + self.past[0];
        self.past[0] = self.b[1] * x - self.a[0] * y + self.past[1];
        self.past[1] = self.b[2] * x - self.a[1] * y;
        y
    }
}

#[cfg(test)]
mod tests {
    use super::{super::testing, super::testing::*, *};

    const NTSC: f64 = 24000.0 / 1001.0;

    /// The parts of a film of this length with these lines.
    fn parts(cues: &[Interval], minutes: i64) -> Vec<Part> {
        let length = (minutes as f64 * 60.0 * PART_SHARE).min(LONGEST_PART);
        PARTS
            .iter()
            .map(|share| {
                let start = ((minutes as f64 * 60.0 * share - length / 2.0) * 1000.0) as i64;
                let samples = testing::sound(cues, start, (length * 1000.0) as i64);
                Part::new(start, &samples)
            })
            .collect()
    }

    fn error(found: &Alignment, scale: f64, offset: i64, minutes: i64) -> i64 {
        let line = |t: i64| (t as f64 * (found.scale - scale)).abs() as i64;
        line(minutes * 60_000) + (found.offset_ms - offset).abs()
    }

    #[test]
    fn a_fixed_offset_is_found_in_the_sound() {
        let film = film(21, 45);
        let parts = parts(&film, 45);
        for offset in [-240_000, -7_300, -400, 0, 950, 31_000, 200_000] {
            let target = spoil(&translation(&film, 22), 1.0, offset);
            let (found, heard) = align(&parts, &target).unwrap();
            assert_eq!(found.scale, 1.0, "{offset} {found:?}");
            assert!(error(&found, 1.0, offset, 45) < 200, "{offset} {found:?}");
            assert!(found.confident && heard.parts == 5, "{heard:?} {found:?}");
        }
    }

    #[test]
    fn a_drift_between_23_976_and_25_is_found_in_the_sound() {
        let film = film(23, 100);
        let parts = parts(&film, 100);
        for (from, to, names) in [
            (NTSC, 25.0, (Some("23.976"), Some("25"))),
            (25.0, NTSC, (Some("25"), Some("23.976"))),
            (24.0, NTSC, (Some("24"), Some("23.976"))),
        ] {
            let target = spoil(&translation(&film, 24), from / to, 4_200);
            let (found, _) = align(&parts, &target).unwrap();
            assert_eq!((found.from_fps, found.to_fps), names, "{found:?}");
            assert!(error(&found, from / to, 4_200, 100) < 200, "{found:?}");
        }
    }

    #[test]
    fn a_film_with_little_speech_is_refused() {
        let film = film(25, 60);
        // Someone speaks in the first third only, and the subtitle has every line.
        let spoken: Vec<_> = film.iter().copied().filter(|c| c.end < 1_200_000).collect();
        let refusal = align(&parts(&spoken, 60), &film).unwrap_err();
        assert_eq!(refusal, Refusal::LittleSpeech);
        // Two parts with speech would agree, and that is not enough.
        let spoken: Vec<_> = film.iter().copied().filter(|c| c.end < 1_500_000).collect();
        let refusal = align(&parts(&spoken, 60), &film).unwrap_err();
        assert_eq!(refusal, Refusal::LittleSpeech);
        // Hum and a hiss without anyone speaking.
        assert_eq!(
            align(&parts(&[], 60), &film).unwrap_err(),
            Refusal::LittleSpeech
        );
    }

    #[test]
    fn the_subtitle_of_another_film_is_refused() {
        for (seed, minutes) in [(31, 24), (32, 24), (33, 60), (34, 100)] {
            let parts = parts(&film(seed, minutes), minutes);
            for other in 0..12 {
                let target = film(900 + seed * 20 + other, minutes);
                let found = align(&parts, &target);
                assert_eq!(found.unwrap_err(), Refusal::NoMatch, "{seed} {other}");
            }
        }
    }

    #[test]
    fn a_subtitle_for_another_cut_is_refused_or_uncertain() {
        let film = film(35, 60);
        let mut target = translation(&film, 36);
        // A minute is missing in the middle, so the first two parts and the last two differ.
        for cue in target.iter_mut().filter(|c| c.start > 1_700_000) {
            *cue = Interval::new(cue.start - 60_000, cue.end - 60_000);
        }
        target.sort_unstable();
        if let Ok((found, heard)) = align(&parts(&film, 60), &target) {
            assert!(!found.confident && heard.fits < heard.parts, "{found:?}");
        }
    }

    #[test]
    fn too_few_lines_for_the_sound() {
        let film = film(37, 30);
        let parts = parts(&film, 30);
        assert_eq!(align(&parts, &film[..8]).unwrap_err(), Refusal::TooFewLines);
        assert_eq!(align(&[], &film).unwrap_err(), Refusal::LittleSpeech);
        // A part where the file ended early, or had no sound at all.
        assert!(!Part::new(0, &[]).speaks() && !Part::new(0, &[5; 90]).speaks());
    }
}
