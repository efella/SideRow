//! Matches two sets of subtitle times.
//!
//! People talk and pause at the same moments whatever language the subtitle is in, so the right
//! correction is the one where both files show and hide text together. For each common frame rate
//! change, the total time both show text is worked out for every possible shift. The shift whose
//! on and off pattern agrees best is then sharpened with the start times of single lines.

use super::cues::Interval;
use serde::Serialize;

/// The search works in steps of 10 ms, the precision of ASS files.
const TICK: i64 = 10;
/// The largest shift that is looked for.
const RANGE: i64 = 20 * 60 * 1000 / TICK;
const MIN_LINES: usize = 10;
const MIN_LENGTH: i64 = 60 * 1000 / TICK;
/// Lines that start closer together than this count as one, such as signs drawn once per frame.
const SAME_START: i64 = 200;
/// How far apart two lines may start and still be the same line.
const SAME_LINE: i64 = 400;
/// Shifts this close to the best one belong to the same peak.
const PEAK: i64 = 5000 / TICK;

/// Measured with 150 made-up pairs per length. Unrelated episodes of 24 minutes reached an
/// agreement (from -1 to 1) of 0.20 and matched 21% of their lines, and unrelated clips of any
/// length stood out from other shifts by at most 5.6 standard deviations. Rough translations of
/// the same episode never fell below 0.74, 78% and 13.9.
const MIN_AGREEMENT: f64 = 0.3;
const MIN_CONTRAST: f64 = 6.0;
const MIN_MATCHED: f64 = 0.45;
const HIGH_MATCHED: f64 = 0.75;

const NTSC: f64 = 24000.0 / 1001.0;
const RATES: [(f64, &str); 3] = [(NTSC, "23.976"), (24.0, "24"), (25.0, "25")];

/// The corrected time is `time * scale + offset_ms`.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Alignment {
    pub scale: f64,
    pub offset_ms: i64,
    /// The frame rate the subtitle was timed for, and the one of the reference, if they differ.
    pub from_fps: Option<&'static str>,
    pub to_fps: Option<&'static str>,
    /// How far the first line moves.
    pub first_shift_ms: i64,
    /// How far the last line moves.
    pub last_shift_ms: i64,
    /// Share of lines that start together with a line in the reference, from 0 to 1.
    pub matched: f64,
    /// For choosing between references.
    pub score: f64,
    pub confident: bool,
    /// A part of the subtitle fits much worse than the rest, as when scenes were cut.
    pub uneven: bool,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Refusal {
    TooShort,
    NoMatch,
}

pub fn align(reference: &[Interval], target: &[Interval]) -> Result<Alignment, Refusal> {
    let shown = Shown::new(reference, 1.0);
    let reference_starts = starts(reference);
    let target_starts = starts(target);
    let enough = |s: &Shown, starts: &[i64]| starts.len() >= MIN_LINES && s.length() >= MIN_LENGTH;
    if !enough(&shown, &reference_starts) || !enough(&Shown::new(target, 1.0), &target_starts) {
        return Err(Refusal::TooShort);
    }

    let mut pairs = Vec::with_capacity(RATES.len() * RATES.len());
    for (from, from_name) in RATES {
        for (to, to_name) in RATES {
            let same = from == to;
            // One pair with equal rates stands for all of them.
            if same && from_name != RATES[0].1 {
                continue;
            }
            let scale = from / to;
            let names = (!same).then_some((from_name, to_name));
            pairs.push((scale, names));
        }
    }
    let found: Vec<_> = in_parallel(pairs, |(scale, names)| {
        search(&shown, &Shown::new(target, scale)).map(|peak| (peak, scale, names))
    })
    .into_iter()
    .flatten()
    .collect();
    let best = found.iter().map(|(p, ..)| p.agreement).fold(0.0, f64::max);

    // Nearby frame rates differ by a second or two over an episode, which blurs the agreement only
    // a little. The start times tell them apart.
    let (peak, scale, names, fit) = found
        .into_iter()
        .filter(|(p, ..)| p.agreement >= best * 0.85)
        .map(|(peak, scale, names)| {
            let fit = Fit::new(&reference_starts, &target_starts, scale, peak.shift * TICK);
            (peak, scale, names, fit)
        })
        .max_by(|a, b| {
            // No change of rate wins when a change does not fit clearly better.
            let value =
                |x: &(_, _, Option<_>, Fit)| x.3.closeness + if x.2.is_none() { 0.02 } else { 0.0 };
            value(a).total_cmp(&value(b))
        })
        .ok_or(Refusal::NoMatch)?;

    if peak.agreement < MIN_AGREEMENT || peak.contrast < MIN_CONTRAST || fit.matched < MIN_MATCHED {
        return Err(Refusal::NoMatch);
    }
    let moved = |time: i64| (time as f64 * scale).round() as i64 + fit.offset - time;
    Ok(Alignment {
        scale,
        offset_ms: fit.offset,
        from_fps: names.map(|n| n.0),
        to_fps: names.map(|n| n.1),
        first_shift_ms: moved(target_starts[0]),
        last_shift_ms: moved(target_starts[target_starts.len() - 1]),
        matched: fit.matched,
        score: peak.agreement * fit.matched,
        confident: fit.matched >= HIGH_MATCHED && !fit.uneven,
        uneven: fit.uneven,
    })
}

/// Runs `work` on every item at the same time and keeps the order. A crash in one of them is passed
/// on, because choosing from the results that are left could give a wrong timing.
fn in_parallel<T: Send, R: Send>(items: Vec<T>, work: impl Fn(T) -> R + Sync) -> Vec<R> {
    let work = &work;
    std::thread::scope(|scope| {
        let running: Vec<_> = items
            .into_iter()
            .map(|item| scope.spawn(move || work(item)))
            .collect();
        running
            .into_iter()
            .map(|thread| {
                thread
                    .join()
                    .unwrap_or_else(|crash| std::panic::resume_unwind(crash))
            })
            .collect()
    })
}

/// When a subtitle shows text, in ticks, with overlapping lines joined.
struct Shown {
    spans: Vec<(i64, i64)>,
    /// Ticks of text before each span.
    before: Vec<i64>,
}

impl Shown {
    fn new(cues: &[Interval], scale: f64) -> Self {
        let tick = |time: i64| (time as f64 * scale / TICK as f64).round() as i64;
        let mut spans: Vec<(i64, i64)> = Vec::with_capacity(cues.len());
        for cue in cues {
            let (start, end) = (tick(cue.start), tick(cue.end));
            match spans.last_mut() {
                Some(last) if start <= last.1 => last.1 = last.1.max(end),
                _ if end > start => spans.push((start, end)),
                _ => {}
            }
        }
        let mut total = 0;
        let before = spans
            .iter()
            .map(|(start, end)| {
                total += end - start;
                total - (end - start)
            })
            .collect();
        Self { spans, before }
    }

    fn start(&self) -> i64 {
        self.spans.first().map_or(0, |s| s.0)
    }

    fn end(&self) -> i64 {
        self.spans.last().map_or(0, |s| s.1)
    }

    fn length(&self) -> i64 {
        self.end() - self.start()
    }

    /// Ticks of text before `time`.
    fn until(&self, time: i64) -> i64 {
        let next = self.spans.partition_point(|s| s.0 < time);
        if next == 0 {
            return 0;
        }
        let (start, end) = self.spans[next - 1];
        self.before[next - 1] + time.min(end) - start
    }
}

struct Peak {
    /// Ticks to add to the subtitle.
    shift: i64,
    agreement: f64,
    contrast: f64,
}

fn search(reference: &Shown, target: &Shown) -> Option<Peak> {
    let shorter = reference.length().min(target.length());
    let together = shared_time(reference, target);
    let score_at = |at: usize, both: i64| -> Option<(i64, f64)> {
        let shift = at as i64 - RANGE;
        let start = reference.start().max(target.start() + shift);
        let end = reference.end().min(target.end() + shift);
        let window = end - start;
        // With little left to compare, anything can look alike.
        if window * 2 < shorter {
            return None;
        }
        let n = window as f64;
        let a = (reference.until(end) - reference.until(start)) as f64;
        let b = (target.until(end - shift) - target.until(start - shift)) as f64;
        let spread = (a * (n - a) * b * (n - b)).sqrt();
        if spread > 0.0 {
            let correlation = (both as f64 * n - a * b) / spread;
            Some((shift, correlation * (n / shorter as f64).sqrt()))
        } else {
            None
        }
    };
    let mut best: Option<(i64, f64)> = None;
    for (at, &both) in together.iter().enumerate() {
        if let Some((shift, score)) = score_at(at, both) {
            if best.is_none_or(|b| score.total_cmp(&b.1).is_ge()) {
                best = Some((shift, score));
            }
        }
    }
    let (shift, agreement) = best?;
    let (mut count, mut sum, mut squares) = (0.0, 0.0, 0.0);
    for (at, &both) in together.iter().enumerate() {
        if (at as i64 - RANGE - shift).abs() <= PEAK {
            continue;
        }
        if let Some((_, score)) = score_at(at, both) {
            count += 1.0;
            sum += score;
            squares += score * score;
        }
    }
    let mean: f64 = sum / f64::max(count, 1.0);
    let deviation = (squares / f64::max(count, 1.0) - mean * mean)
        .max(1e-6)
        .sqrt();
    Some(Peak {
        shift,
        agreement,
        contrast: (agreement - mean) / deviation,
    })
}

/// For every shift from `-RANGE` to `RANGE`, how long both show text at the same time.
///
/// Two spans that slide past each other share a time that grows, stays level and shrinks again.
/// Its slope changes at only four shifts, so noting those for each pair and adding them up twice
/// gives the exact total for all shifts at once.
fn shared_time(reference: &Shown, target: &Shown) -> Vec<i64> {
    let mut slopes = vec![0i64; (2 * RANGE + 1) as usize];
    let (mut slope, mut value) = (0, 0);
    for &(a, b) in &reference.spans {
        for &(c, d) in &target.spans {
            if b - c <= -RANGE {
                // The rest of the target starts even later.
                break;
            }
            if a - d > RANGE {
                continue;
            }
            for (at, change) in [(a - d, 1), (a - c, -1), (b - d, -1), (b - c, 1)] {
                if at < -RANGE {
                    slope += change;
                    value += change * (-RANGE - at);
                } else if at <= RANGE {
                    slopes[(at + RANGE) as usize] += change;
                }
            }
        }
    }
    slopes
        .iter()
        .map(|change| {
            let now = value;
            slope += change;
            value += slope;
            now
        })
        .collect()
}

/// When lines start, in milliseconds.
fn starts(cues: &[Interval]) -> Vec<i64> {
    let mut starts: Vec<i64> = Vec::with_capacity(cues.len());
    let mut previous = i64::MIN / 2;
    for cue in cues {
        // Measured from the line before, so that a sign redrawn on every frame stays one line.
        if cue.start - previous >= SAME_START {
            starts.push(cue.start);
        }
        previous = cue.start;
    }
    starts
}

struct Fit {
    offset: i64,
    matched: f64,
    closeness: f64,
    uneven: bool,
}

impl Fit {
    fn new(reference: &[i64], target: &[i64], scale: f64, coarse: i64) -> Self {
        let scaled: Vec<i64> = target
            .iter()
            .map(|t| (*t as f64 * scale).round() as i64)
            .collect();
        let mut offset = coarse;
        for reach in [1500, 1000, 600] {
            let mut gaps: Vec<i64> = scaled
                .iter()
                .map(|t| nearest(reference, t + offset))
                .filter(|gap| gap.abs() <= reach)
                .collect();
            if gaps.is_empty() {
                break;
            }
            let middle = gaps.len() / 2;
            offset += *gaps.select_nth_unstable(middle).1;
        }

        let moved: Vec<i64> = scaled.iter().map(|t| t + offset).collect();
        let (matched, closeness) = agreement(reference, &moved);
        // The file with fewer lines sets the bar: extra sound descriptions or signs in the other
        // one have nothing to match.
        let (back, back_closeness) = agreement(&moved, reference);
        let third = moved.len() / 3;
        let parts = [
            &moved[..third],
            &moved[third..2 * third],
            &moved[2 * third..],
        ]
        .map(|part| {
            let from = reference.partition_point(|t| *t < part[0] - SAME_LINE);
            let to = reference.partition_point(|t| *t <= part[part.len() - 1] + SAME_LINE);
            f64::max(
                agreement(reference, part).0,
                agreement(part, &reference[from..to]).0,
            )
        });
        let worst = parts.iter().copied().fold(1.0, f64::min);
        let top = parts.iter().copied().fold(0.0, f64::max);
        Self {
            offset,
            matched: matched.max(back),
            closeness: closeness.max(back_closeness),
            uneven: worst < MIN_MATCHED && top - worst > 0.25,
        }
    }
}

/// The share of `times` with a counterpart in `among`, and the same with close ones worth more.
fn agreement(among: &[i64], times: &[i64]) -> (f64, f64) {
    if times.is_empty() || among.is_empty() {
        return (0.0, 0.0);
    }
    let (mut count, mut close) = (0.0, 0.0);
    for time in times {
        let gap = nearest(among, *time).abs();
        if gap <= SAME_LINE {
            count += 1.0;
            close += 1.0 - gap as f64 / SAME_LINE as f64;
        }
    }
    (count / times.len() as f64, close / times.len() as f64)
}

/// From `time` to the closest of `among`, which is sorted and not empty.
fn nearest(among: &[i64], time: i64) -> i64 {
    let next = among.partition_point(|t| *t < time);
    let after = among.get(next).map(|t| t - time);
    let before = next.checked_sub(1).map(|i| among[i] - time);
    match (before, after) {
        (Some(b), Some(a)) => {
            if -b < a {
                b
            } else {
                a
            }
        }
        (Some(gap), None) | (None, Some(gap)) => gap,
        (None, None) => i64::MAX / 2,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A small repeatable random generator, so that the tests need no crate for it.
    struct Random(u64);

    impl Random {
        fn next(&mut self) -> f64 {
            self.0 = self.0.wrapping_add(0x9E37_79B9_7F4A_7C15);
            let mut z = self.0;
            z = (z ^ (z >> 30)).wrapping_mul(0xBF58_476D_1CE4_E5B9);
            z = (z ^ (z >> 27)).wrapping_mul(0x94D0_49BB_1331_11EB);
            ((z ^ (z >> 31)) >> 11) as f64 / (1u64 << 53) as f64
        }

        fn between(&mut self, low: f64, high: f64) -> i64 {
            (low + (high - low) * self.next()) as i64
        }
    }

    /// Lines with the rhythm of a film: bursts of talk with short gaps, then longer pauses.
    fn film(seed: u64, minutes: i64) -> Vec<Interval> {
        let mut random = Random(seed);
        let mut cues = Vec::new();
        let mut time = random.between(5_000.0, 60_000.0);
        while time < minutes * 60_000 {
            let length = random.between(900.0, 4500.0);
            cues.push(Interval::new(time, time + length));
            let pause = if random.next() < 0.75 {
                random.between(40.0, 1500.0)
            } else {
                random.between(3_000.0, 25_000.0)
            };
            time += length + pause;
        }
        cues
    }

    /// The same film by another translator, who splits, joins, drops and times lines differently.
    fn translation(cues: &[Interval], seed: u64) -> Vec<Interval> {
        let mut random = Random(seed);
        let mut result: Vec<Interval> = Vec::new();
        for cue in cues {
            let dice = random.next();
            let mut line = Interval::new(
                cue.start + random.between(-180.0, 220.0),
                cue.end + random.between(-350.0, 500.0),
            );
            if dice < 0.08 {
                continue;
            }
            if dice < 0.16 && result.last().is_some_and(|p| cue.start - p.end < 800) {
                result.last_mut().unwrap().end = line.end;
                continue;
            }
            if dice > 0.92 && cue.end - cue.start > 2500 {
                let middle = (line.start + line.end) / 2;
                result.push(Interval::new(line.start, middle));
                line.start = middle + 40;
            }
            result.push(line);
        }
        result.sort_unstable();
        result
    }

    /// Undoes the correction `scale` and `offset`, giving the badly timed file.
    fn spoil(cues: &[Interval], scale: f64, offset: i64) -> Vec<Interval> {
        let back = |t: i64| ((t - offset) as f64 / scale).round() as i64;
        cues.iter()
            .map(|c| Interval::new(back(c.start), back(c.end)))
            .filter(|c| c.start >= 0)
            .collect()
    }

    /// The largest error left in any line, which is what a viewer would notice.
    fn error(found: &Alignment, scale: f64, offset: i64, minutes: i64) -> i64 {
        let line = |t: i64| {
            let ours = t as f64 * found.scale + found.offset_ms as f64;
            (ours - (t as f64 * scale + offset as f64)).abs() as i64
        };
        line(0).max(line(minutes * 60_000))
    }

    #[test]
    fn constant_shifts_both_ways() {
        for (seed, minutes) in [(1, 24), (2, 45), (3, 110)] {
            let reference = film(seed, minutes);
            for offset in [
                -380_000, -61_250, -2_400, -300, 0, 450, 1_700, 33_000, 290_000,
            ] {
                let target = spoil(&translation(&reference, seed + 100), 1.0, offset);
                let found = align(&reference, &target).unwrap();
                assert_eq!(found.scale, 1.0, "{seed} {offset} {found:?}");
                assert!(
                    error(&found, 1.0, offset, minutes) < 80,
                    "{offset} {found:?}"
                );
                assert!(found.confident && !found.uneven, "{offset} {found:?}");
                assert_eq!((found.from_fps, found.to_fps), (None, None));
            }
        }
    }

    #[test]
    fn frame_rate_drift_both_ways() {
        for (seed, minutes) in [(4, 24), (5, 50), (6, 120)] {
            let reference = film(seed, minutes);
            for (from, to, names) in [
                (25.0, NTSC, ("25", "23.976")),
                (NTSC, 25.0, ("23.976", "25")),
                (25.0, 24.0, ("25", "24")),
                (24.0, 25.0, ("24", "25")),
            ] {
                for offset in [-4_000, 0, 12_500] {
                    let scale = from / to;
                    let target = spoil(&translation(&reference, seed + 200), scale, offset);
                    let found = align(&reference, &target).unwrap();
                    assert_eq!(
                        (found.from_fps.unwrap(), found.to_fps.unwrap()),
                        names,
                        "{minutes} min, {offset} {found:?}"
                    );
                    assert!(error(&found, scale, offset, minutes) < 100, "{found:?}");
                }
            }
        }
    }

    #[test]
    fn the_small_change_between_24_and_23_976_is_found_in_a_film() {
        let reference = film(7, 120);
        let target = spoil(&translation(&reference, 8), 24.0 / NTSC, 1_000);
        let found = align(&reference, &target).unwrap();
        assert_eq!((found.from_fps, found.to_fps), (Some("24"), Some("23.976")));
        assert!(error(&found, 24.0 / NTSC, 1_000, 120) < 100, "{found:?}");
    }

    #[test]
    fn extra_lines_for_sounds_and_signs() {
        let speech = film(9, 45);
        let mut random = Random(10);
        // Sound descriptions between the lines, and signs redrawn on every frame.
        let mut busy = speech.clone();
        for _ in 0..speech.len() * 2 / 5 {
            let at = random.between(0.0, 45.0 * 60_000.0);
            busy.push(Interval::new(at, at + random.between(800.0, 3000.0)));
        }
        for sign in 0..6 {
            for frame in 0..60 {
                let at = sign * 400_000 + frame * 42;
                busy.push(Interval::new(at, at + 42));
            }
        }
        busy.sort_unstable();
        let plain = translation(&speech, 11);
        for offset in [-7_300, 5_150] {
            let found = align(&busy, &spoil(&plain, 1.0, offset)).unwrap();
            assert!(error(&found, 1.0, offset, 45) < 120, "{found:?}");
            let found = align(&plain, &spoil(&busy, 1.0, offset)).unwrap();
            assert!(error(&found, 1.0, offset, 45) < 120, "{found:?}");
        }
    }

    #[test]
    fn a_partial_file_still_lines_up() {
        let reference = film(12, 90);
        let target = translation(&reference, 13);
        let half = &target[..target.len() * 6 / 10];
        let found = align(&reference, &spoil(half, 1.0, 9_000)).unwrap();
        assert!(error(&found, 1.0, 9_000, 90) < 80, "{found:?}");
    }

    #[test]
    fn a_cut_scene_is_reported_instead_of_hidden() {
        let reference = film(14, 60);
        let mut target = translation(&reference, 15);
        let from = target.len() * 7 / 10;
        for cue in &mut target[from..] {
            *cue = Interval::new(cue.start - 40_000, cue.end - 40_000);
        }
        target.sort_unstable();
        let found = align(&reference, &spoil(&target, 1.0, 3_000)).unwrap();
        assert!((found.offset_ms - 3_000).abs() < 80, "{found:?}");
        assert!(found.uneven && !found.confident, "{found:?}");
    }

    /// Forty pairs of unrelated films of the given lengths in minutes.
    fn refused(first: i64, second: i64) {
        for seed in 0..40 {
            let found = align(&film(1000 + seed, first), &film(5000 + seed, second));
            assert!(found.is_err(), "{seed} {first} {second}: {found:?}");
        }
    }

    #[test]
    fn different_clips_are_refused() {
        refused(3, 3);
    }

    #[test]
    fn different_episodes_are_refused() {
        refused(24, 24);
        refused(45, 45);
    }

    #[test]
    fn different_films_are_refused() {
        refused(110, 95);
    }

    #[test]
    fn an_episode_is_not_found_inside_another_film() {
        refused(24, 100);
    }

    #[test]
    fn too_little_to_compare() {
        let film = film(16, 30);
        assert_eq!(align(&film, &film[..5]).unwrap_err(), Refusal::TooShort);
        assert_eq!(align(&[], &film).unwrap_err(), Refusal::TooShort);
        assert_eq!(align(&film, &[]).unwrap_err(), Refusal::TooShort);
    }

    #[test]
    fn shared_time_matches_a_direct_count() {
        let a = Shown {
            spans: vec![(0, 5), (9, 12)],
            before: vec![0, 5],
        };
        let b = Shown {
            spans: vec![(3, 4), (6, 14)],
            before: vec![0, 1],
        };
        let shared = shared_time(&a, &b);
        let on = |s: &Shown, t: i64| s.spans.iter().any(|(x, y)| (*x..*y).contains(&t));
        for shift in -20..=20 {
            let direct = (-40..40)
                .filter(|t| on(&a, *t) && on(&b, t - shift))
                .count() as i64;
            assert_eq!(shared[(shift + RANGE) as usize], direct, "{shift}");
        }
        assert_eq!(
            (b.until(3), b.until(4), b.until(10), b.until(99)),
            (0, 1, 5, 9)
        );
    }

    #[test]
    fn shifts_beyond_the_range_do_not_disturb_the_rest() {
        let far = RANGE + 5;
        let a = Shown {
            spans: vec![(0, 10)],
            before: vec![0],
        };
        let b = Shown {
            spans: vec![(far, far + 10)],
            before: vec![0],
        };
        let shared = shared_time(&a, &b);
        assert_eq!(shared[0], 5);
        assert_eq!(shared[1], 4);
        assert_eq!(shared[5], 0);
        assert_eq!(shared_time(&b, &a)[(2 * RANGE) as usize], 5);
    }

    #[test]
    fn parallel_work_keeps_its_order() {
        assert_eq!(in_parallel(vec![3, 1, 2], |n| n * 10), [30, 10, 20]);
    }

    #[test]
    #[should_panic(expected = "one search crashed")]
    fn a_crash_in_one_search_is_not_hidden() {
        in_parallel(vec![1, 2, 3], |n| {
            assert!(n != 2, "one search crashed");
            n
        });
    }
}
