//! Made-up films for the tests: when people talk, and the sound of it.

use super::cues::Interval;

/// A small repeatable random generator, so that the tests need no crate for it.
pub struct Random(pub u64);

impl Random {
    pub fn next(&mut self) -> f64 {
        self.0 = self.0.wrapping_add(0x9E37_79B9_7F4A_7C15);
        let mut z = self.0;
        z = (z ^ (z >> 30)).wrapping_mul(0xBF58_476D_1CE4_E5B9);
        z = (z ^ (z >> 27)).wrapping_mul(0x94D0_49BB_1331_11EB);
        ((z ^ (z >> 31)) >> 11) as f64 / (1u64 << 53) as f64
    }

    pub fn between(&mut self, low: f64, high: f64) -> i64 {
        (low + (high - low) * self.next()) as i64
    }
}

/// Lines with the rhythm of a film: bursts of talk with short gaps, then longer pauses.
pub fn film(seed: u64, minutes: i64) -> Vec<Interval> {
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
pub fn translation(cues: &[Interval], seed: u64) -> Vec<Interval> {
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
pub fn spoil(cues: &[Interval], scale: f64, offset: i64) -> Vec<Interval> {
    let back = |t: i64| ((t - offset) as f64 / scale).round() as i64;
    cues.iter()
        .map(|c| Interval::new(back(c.start), back(c.end)))
        .filter(|c| c.start >= 0)
        .collect()
}

/// The sound of a part of a film, 16,000 samples a second. Every line is spoken in syllables of a
/// buzzing voice, under hum that plays all the time.
pub fn sound(cues: &[Interval], start: i64, length: i64) -> Vec<i16> {
    const RATE: f64 = 16_000.0;
    let mut random = Random(start as u64 ^ 0x5EED);
    let mut samples: Vec<f64> = (0..length * 16)
        .map(|i| {
            let time = (start as f64 / 1000.0) + i as f64 / RATE;
            0.004 * (random.next() - 0.5)
                + 0.01 * (time * 330.0 * std::f64::consts::TAU).sin()
                + 0.006 * (time * 495.0 * std::f64::consts::TAU).sin()
        })
        .collect();
    for cue in cues {
        // The same line sounds the same in every part.
        let mut voice = Random(cue.start as u64);
        let mut at = cue.start;
        while at < cue.end {
            let (syllable, pitch) = (voice.between(110.0, 260.0), voice.between(90.0, 220.0));
            let loud = 0.05 + 0.1 * voice.next();
            for i in 0..syllable * 16 {
                let place = (at - start) * 16 + i;
                if place < 0 || place >= samples.len() as i64 {
                    continue;
                }
                let phase = i as f64 / RATE * pitch as f64;
                let shape = (i as f64 / (syllable * 16) as f64 * std::f64::consts::PI).sin();
                let buzz: f64 = (1..12)
                    .map(|n| (phase * n as f64 * std::f64::consts::TAU).sin())
                    .sum();
                samples[place as usize] += loud * shape * buzz / 6.0;
            }
            at += syllable + voice.between(20.0, 90.0);
        }
    }
    samples
        .iter()
        .map(|s| (s * 32767.0).clamp(-32768.0, 32767.0) as i16)
        .collect()
}
