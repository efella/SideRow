//! Reads the times of the subtitles inside an MKV or WebM file, without FFmpeg.
//!
//! Only the headers of the blocks are read. The video itself is skipped, so even a large film
//! takes a few seconds at most, and usually much less because the index at the end has the times.

use super::{cues::Interval, EmbeddedTrack};
use std::{
    fs::File,
    io::{self, BufRead, BufReader, Read, Seek, SeekFrom},
    path::Path,
};

const EBML: u32 = 0x1A45_DFA3;
const SEGMENT: u32 = 0x1853_8067;
const SEEK_HEAD: u32 = 0x114D_9B74;
const SEEK: u32 = 0x4DBB;
const SEEK_ID: u32 = 0x53AB;
const SEEK_POSITION: u32 = 0x53AC;
const INFO: u32 = 0x1549_A966;
const TIMESTAMP_SCALE: u32 = 0x2A_D7B1;
const TRACKS: u32 = 0x1654_AE6B;
const TRACK_ENTRY: u32 = 0xAE;
const TRACK_NUMBER: u32 = 0xD7;
const TRACK_TYPE: u32 = 0x83;
const TRACK_NAME: u32 = 0x536E;
const TRACK_CODEC: u32 = 0x86;
const TRACK_LANGUAGE: u32 = 0x22_B59C;
const TRACK_LANGUAGE_BCP47: u32 = 0x22_B59D;
const CUES: u32 = 0x1C53_BB6B;
const CUE_POINT: u32 = 0xBB;
const CUE_TIME: u32 = 0xB3;
const CUE_POSITIONS: u32 = 0xB7;
const CUE_TRACK: u32 = 0xF7;
const CUE_DURATION: u32 = 0xB2;
const CLUSTER: u32 = 0x1F43_B675;
const CLUSTER_TIME: u32 = 0xE7;
const SIMPLE_BLOCK: u32 = 0xA3;
const BLOCK_GROUP: u32 = 0xA0;
const BLOCK: u32 = 0xA1;
const BLOCK_DURATION: u32 = 0x9B;

const SUBTITLE: u64 = 0x11;
/// Longest text or index that is held in memory.
const MAX_ELEMENT: u64 = 64 * 1024 * 1024;
/// A picture subtitle ends with an almost empty block, which clears the screen.
const CLEARS_SCREEN: u64 = 64;
/// How long a line stays when the file does not say.
const MAX_LINE: i64 = 5000;

#[derive(Default)]
struct Track {
    number: u64,
    info: EmbeddedTrack,
    blocks: Vec<Block>,
}

#[derive(Clone, Copy)]
struct Block {
    time: i64,
    duration: Option<i64>,
    size: u64,
}

/// `None` if the file is not Matroska.
pub fn read(path: &Path, with_cues: bool) -> io::Result<Option<Vec<EmbeddedTrack>>> {
    // Headers sit between large blocks, so a large buffer would mostly read video.
    let mut input = BufReader::with_capacity(4096, File::open(path)?);
    let length = input.get_ref().metadata()?.len();
    read_from(&mut input, length, with_cues)
}

fn read_from<R: Read + Seek>(
    input: &mut BufReader<R>,
    length: u64,
    with_cues: bool,
) -> io::Result<Option<Vec<EmbeddedTrack>>> {
    if !input.fill_buf()?.starts_with(&EBML.to_be_bytes()) {
        return Ok(None);
    }
    let mut tracks = Vec::new();
    let mut scale = 1_000_000;
    match walk(input, length, with_cues, &mut tracks, &mut scale) {
        // A file that is damaged or still downloading keeps what came before the end.
        Err(e) if tracks.is_empty() => return Err(e),
        _ => {}
    }
    Ok(Some(
        tracks
            .into_iter()
            .map(|track| {
                let mut info = track.info;
                info.cues = intervals(track.blocks, scale);
                info
            })
            .collect(),
    ))
}

fn walk<R: Read + Seek>(
    input: &mut BufReader<R>,
    length: u64,
    with_cues: bool,
    tracks: &mut Vec<Track>,
    scale: &mut u64,
) -> io::Result<()> {
    let mut segment = 0;
    let mut index = None;
    let mut index_read = false;
    let mut cluster_time = 0;

    // Sizes are only used to step over things, so the segment and clusters, which may have no size
    // in a file that was still being recorded, are simply entered.
    while let Some((id, size)) = header(input)? {
        let at = input.stream_position()?;
        match id {
            SEGMENT => segment = at,
            SEEK_HEAD => {
                let data = load(input, size)?;
                index = children(&data)
                    .filter(|(id, _)| *id == SEEK)
                    .find_map(|(_, entry)| {
                        let field = |id| children(entry).find(|(i, _)| *i == id).map(|(_, d)| d);
                        (field(SEEK_ID)? == CUES.to_be_bytes())
                            .then(|| field(SEEK_POSITION).map(number))?
                    });
            }
            INFO => {
                let data = load(input, size)?;
                if let Some((_, value)) = children(&data).find(|(id, _)| *id == TIMESTAMP_SCALE) {
                    *scale = number(value).clamp(1, 1_000_000_000);
                }
            }
            TRACKS => {
                let data = load(input, size)?;
                *tracks = children(&data)
                    .filter(|(id, _)| *id == TRACK_ENTRY)
                    .filter_map(|(_, entry)| track(entry))
                    .collect();
                for (index, track) in tracks.iter_mut().enumerate() {
                    track.info.index = index;
                }
                if !with_cues || tracks.is_empty() {
                    break;
                }
            }
            CLUSTER => {
                if tracks.is_empty() {
                    // The track list always comes first in practice. Without it nothing can be read.
                    break;
                }
                if let Some(position) = index.take().filter(|_| !index_read) {
                    index_read = true;
                    let found = segment
                        .checked_add(position)
                        .filter(|position| *position < length)
                        .and_then(|position| read_index(input, position, tracks).ok());
                    if found == Some(true) {
                        break;
                    }
                    input.seek(SeekFrom::Start(at))?;
                }
            }
            CLUSTER_TIME => cluster_time = number(&load(input, size)?) as i64,
            SIMPLE_BLOCK => {
                let size = known(size)?;
                block(input, size, cluster_time, None, tracks)?;
            }
            BLOCK_GROUP => {
                let end = at.saturating_add(known(size)?);
                group(input, end, cluster_time, tracks)?;
            }
            _ => match size {
                Some(size) => skip(input, size)?,
                None => break,
            },
        }
    }
    Ok(())
}

fn track(entry: &[u8]) -> Option<Track> {
    let mut track = Track::default();
    let (mut kind, mut modern) = (0, None);
    for (id, data) in children(entry) {
        match id {
            TRACK_NUMBER => track.number = number(data),
            TRACK_TYPE => kind = number(data),
            TRACK_NAME => track.info.name = text(data),
            TRACK_CODEC => track.info.codec = text(data),
            TRACK_LANGUAGE => track.info.language = text(data),
            TRACK_LANGUAGE_BCP47 => modern = Some(text(data)),
            _ => {}
        }
    }
    if let Some(language) = modern {
        track.info.language = language;
    } else if track.info.language.is_empty() {
        // The format's own default.
        track.info.language = "eng".into();
    }
    (kind == SUBTITLE).then_some(track)
}

/// Takes the times from the index. Returns whether it had every track with a duration for each line.
fn read_index<R: Read + Seek>(
    input: &mut BufReader<R>,
    position: u64,
    tracks: &mut [Track],
) -> io::Result<bool> {
    input.seek(SeekFrom::Start(position))?;
    let Some((CUES, size)) = header(input)? else {
        return Ok(false);
    };
    let data = load(input, size)?;
    let mut found: Vec<Vec<Block>> = vec![Vec::new(); tracks.len()];
    for (_, point) in children(&data).filter(|(id, _)| *id == CUE_POINT) {
        let mut time = 0;
        for (id, value) in children(point) {
            match id {
                CUE_TIME => time = number(value) as i64,
                CUE_POSITIONS => {
                    let field = |id| {
                        children(value)
                            .find(|(i, _)| *i == id)
                            .map(|(_, d)| number(d))
                    };
                    let Some(at) = tracks
                        .iter()
                        .position(|t| Some(t.number) == field(CUE_TRACK))
                    else {
                        continue;
                    };
                    let Some(duration) = field(CUE_DURATION) else {
                        return Ok(false);
                    };
                    found[at].push(Block {
                        time,
                        duration: Some(duration as i64),
                        size: u64::MAX,
                    });
                }
                _ => {}
            }
        }
    }
    if found.iter().any(Vec::is_empty) {
        return Ok(false);
    }
    for (track, blocks) in tracks.iter_mut().zip(found) {
        track.blocks = blocks;
    }
    Ok(true)
}

fn group<R: Read + Seek>(
    input: &mut BufReader<R>,
    end: u64,
    cluster_time: i64,
    tracks: &mut [Track],
) -> io::Result<()> {
    let mut added = None;
    let mut duration = None;
    while input.stream_position()? < end {
        let Some((id, size)) = header(input)? else {
            return Ok(());
        };
        match id {
            BLOCK => added = block(input, known(size)?, cluster_time, None, tracks)?,
            BLOCK_DURATION => duration = Some(number(&load(input, size)?) as i64),
            _ => skip(input, known(size)?)?,
        }
    }
    if let Some(block) = added.and_then(|at: usize| tracks[at].blocks.last_mut()) {
        block.duration = duration;
    }
    Ok(())
}

/// Notes a block if it belongs to a subtitle track, and returns which one.
fn block<R: Read + Seek>(
    input: &mut BufReader<R>,
    size: u64,
    cluster_time: i64,
    duration: Option<i64>,
    tracks: &mut [Track],
) -> io::Result<Option<usize>> {
    let start = input.stream_position()?;
    let number = variable(input, true)?.map(|(value, _)| value);
    let mut relative = [0; 2];
    input.read_exact(&mut relative)?;
    let at = tracks.iter().position(|t| Some(t.number) == number);
    if let Some(at) = at {
        tracks[at].blocks.push(Block {
            time: cluster_time.saturating_add(i16::from_be_bytes(relative) as i64),
            duration,
            size,
        });
    }
    let read = input.stream_position()? - start;
    skip(input, size.saturating_sub(read))?;
    Ok(at)
}

fn intervals(mut blocks: Vec<Block>, scale: u64) -> Vec<Interval> {
    blocks.sort_by_key(|b| b.time);
    let millis = |units: i64| (units as i128 * scale as i128 / 1_000_000) as i64;
    let mut cues = Vec::with_capacity(blocks.len());
    for (at, block) in blocks.iter().enumerate() {
        if block.duration.is_none() && block.size <= CLEARS_SCREEN {
            continue;
        }
        let start = millis(block.time);
        let end = match block.duration {
            Some(duration) => start.saturating_add(millis(duration)),
            None => blocks[at + 1..]
                .iter()
                .find(|next| next.time > block.time)
                .map_or(start + MAX_LINE, |next| {
                    millis(next.time).min(start + MAX_LINE)
                }),
        };
        if end > start {
            cues.push(Interval::new(start, end));
        }
    }
    cues
}

/// The next element's id and size, or `None` at the end of the file.
fn header<R: Read>(input: &mut BufReader<R>) -> io::Result<Option<(u32, Option<u64>)>> {
    let Some((id, _)) = variable(input, false)? else {
        return Ok(None);
    };
    // A download that is not finished can stop anywhere.
    let Some((size, unknown)) = variable(input, true)? else {
        return Ok(None);
    };
    let id = u32::try_from(id).map_err(|_| broken())?;
    Ok(Some((id, (!unknown).then_some(size))))
}

/// A number that says in its first bits how many bytes it takes. The flag is set when all its bits
/// are ones, which means that a size is unknown.
fn variable<R: Read>(
    input: &mut BufReader<R>,
    drop_marker: bool,
) -> io::Result<Option<(u64, bool)>> {
    let Some(&first) = input.fill_buf()?.first() else {
        return Ok(None);
    };
    input.consume(1);
    let length = first.leading_zeros() as usize + 1;
    if length > 8 {
        return Err(broken());
    }
    let mut value = first as u64;
    if drop_marker {
        value &= (1u64 << (8 - length)) - 1;
    }
    for _ in 1..length {
        let mut byte = [0];
        input.read_exact(&mut byte)?;
        value = value << 8 | byte[0] as u64;
    }
    Ok(Some((value, value == (1u64 << (7 * length)) - 1)))
}

fn skip<R: Read + Seek>(input: &mut BufReader<R>, size: u64) -> io::Result<()> {
    input.seek_relative(i64::try_from(size).map_err(|_| broken())?)
}

fn load<R: Read>(input: &mut BufReader<R>, size: Option<u64>) -> io::Result<Vec<u8>> {
    let size = known(size)?;
    if size > MAX_ELEMENT {
        return Err(broken());
    }
    let mut data = Vec::new();
    // Grows with what is really there, whatever size the file claims.
    input.by_ref().take(size).read_to_end(&mut data)?;
    if data.len() as u64 != size {
        return Err(io::ErrorKind::UnexpectedEof.into());
    }
    Ok(data)
}

fn known(size: Option<u64>) -> io::Result<u64> {
    size.ok_or_else(broken)
}

fn broken() -> io::Error {
    io::Error::new(io::ErrorKind::InvalidData, "The video file is damaged.")
}

/// The elements directly inside one that is in memory. Stops at anything that does not add up.
struct Children<'a>(&'a [u8]);

fn children(data: &[u8]) -> Children<'_> {
    Children(data)
}

impl<'a> Iterator for Children<'a> {
    type Item = (u32, &'a [u8]);

    fn next(&mut self) -> Option<Self::Item> {
        let mut input = BufReader::with_capacity(16, self.0);
        let (id, size) = header(&mut input).ok()??;
        // What the reader has not handed out yet is still unread.
        let used = self.0.len() - input.get_ref().len() - input.buffer().len();
        let (content, rest) = self.0[used..].split_at_checked(usize::try_from(size?).ok()?)?;
        self.0 = rest;
        Some((id, content))
    }
}

fn number(data: &[u8]) -> u64 {
    data.iter()
        .take(8)
        .fold(0, |value, byte| value << 8 | *byte as u64)
}

fn text(data: &[u8]) -> String {
    String::from_utf8_lossy(data)
        .trim_end_matches('\0')
        .to_owned()
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Cursor;

    fn element(id: u32, content: &[u8]) -> Vec<u8> {
        let bytes = id.to_be_bytes();
        let mut data = bytes[bytes.iter().position(|b| *b != 0).unwrap()..].to_vec();
        data.extend((content.len() as u64 | 1 << 56).to_be_bytes());
        data.extend(content);
        data
    }

    fn whole(id: u32, value: u64) -> Vec<u8> {
        element(id, &value.to_be_bytes())
    }

    fn join(parts: &[Vec<u8>]) -> Vec<u8> {
        parts.concat()
    }

    fn entry(number: u64, kind: u64, codec: &str, more: Vec<u8>) -> Vec<u8> {
        element(
            TRACK_ENTRY,
            &join(&[
                whole(TRACK_NUMBER, number),
                whole(TRACK_TYPE, kind),
                element(TRACK_CODEC, codec.as_bytes()),
                more,
            ]),
        )
    }

    fn data(track: u8, time: i16, size: usize) -> Vec<u8> {
        let mut block = vec![0x80 | track];
        block.extend(time.to_be_bytes());
        block.push(0);
        block.resize(size, 7);
        block
    }

    fn timed(track: u8, time: i16, duration: u64) -> Vec<u8> {
        element(
            BLOCK_GROUP,
            &join(&[
                element(BLOCK, &data(track, time, 40)),
                whole(BLOCK_DURATION, duration),
            ]),
        )
    }

    fn tracks() -> Vec<u8> {
        element(
            TRACKS,
            &join(&[
                entry(1, 1, "V_MPEG4/ISO/AVC", vec![]),
                entry(
                    2,
                    SUBTITLE,
                    "S_TEXT/UTF8",
                    join(&[
                        element(TRACK_LANGUAGE, b"tur"),
                        element(TRACK_NAME, "Türkçe".as_bytes()),
                    ]),
                ),
                entry(3, SUBTITLE, "S_HDMV/PGS", vec![]),
            ]),
        )
    }

    fn clusters() -> Vec<u8> {
        join(&[
            element(
                CLUSTER,
                &join(&[
                    whole(CLUSTER_TIME, 1000),
                    element(SIMPLE_BLOCK, &data(1, 0, 9000)),
                    timed(2, 500, 1200),
                    element(SIMPLE_BLOCK, &data(3, 100, 900)),
                    element(SIMPLE_BLOCK, &data(3, 1600, 30)),
                ]),
            ),
            element(
                CLUSTER,
                &join(&[
                    whole(CLUSTER_TIME, 60_000),
                    element(SIMPLE_BLOCK, &data(1, 0, 20_000)),
                    timed(2, -100, 900),
                    element(SIMPLE_BLOCK, &data(3, 0, 900)),
                ]),
            ),
        ])
    }

    fn file(segment: Vec<u8>) -> Vec<u8> {
        join(&[element(EBML, b"head"), element(SEGMENT, &segment)])
    }

    fn open(file: &[u8], with_cues: bool) -> io::Result<Option<Vec<EmbeddedTrack>>> {
        let mut input = BufReader::with_capacity(64, Cursor::new(file.to_vec()));
        read_from(&mut input, file.len() as u64, with_cues)
    }

    #[test]
    fn walks_the_blocks() {
        let found = open(&file(join(&[tracks(), clusters()])), true)
            .unwrap()
            .unwrap();
        assert_eq!(found.len(), 2);
        assert_eq!(
            (found[0].language.as_str(), found[0].name.as_str()),
            ("tur", "Türkçe")
        );
        assert_eq!(
            found[0].cues,
            [Interval::new(1500, 2700), Interval::new(59_900, 60_800)]
        );
        // A picture track ends its lines with an empty block, and the last one never does.
        assert_eq!((found[1].index, found[1].language.as_str()), (1, "eng"));
        assert_eq!(
            found[1].cues,
            [Interval::new(1100, 2600), Interval::new(60_000, 65_000)]
        );
    }

    #[test]
    fn uses_the_index_when_it_is_complete() {
        let point = |time, track, duration: Option<u64>| {
            let mut place = whole(CUE_TRACK, track);
            if let Some(duration) = duration {
                place.extend(whole(CUE_DURATION, duration));
            }
            element(
                CUE_POINT,
                &join(&[whole(CUE_TIME, time), element(CUE_POSITIONS, &place)]),
            )
        };
        let build = |second: Option<u64>| {
            let index = element(
                CUES,
                &join(&[
                    point(0, 1, None),
                    point(7000, 2, Some(1000)),
                    point(8000, 3, second),
                ]),
            );
            let body = join(&[tracks(), clusters()]);
            // The entry for the index has the same length wherever the index is.
            let head = |position| {
                element(
                    SEEK_HEAD,
                    &element(
                        SEEK,
                        &join(&[
                            element(SEEK_ID, &CUES.to_be_bytes()),
                            whole(SEEK_POSITION, position),
                        ]),
                    ),
                )
            };
            let position = (head(0).len() + body.len()) as u64;
            file(join(&[head(position), body, index]))
        };
        let found = open(&build(Some(500)), true).unwrap().unwrap();
        assert_eq!(found[0].cues, [Interval::new(7000, 8000)]);
        assert_eq!(found[1].cues, [Interval::new(8000, 8500)]);
        // One line without a duration sends it to the blocks instead.
        let found = open(&build(None), true).unwrap().unwrap();
        assert_eq!(found[0].cues.len(), 2);
    }

    #[test]
    fn a_recording_without_sizes() {
        let mut data = element(EBML, b"head");
        data.extend(SEGMENT.to_be_bytes());
        data.push(0xFF);
        data.extend(tracks());
        data.extend(CLUSTER.to_be_bytes());
        data.extend([0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF]);
        data.extend(join(&[whole(CLUSTER_TIME, 10), timed(2, 5, 100)]));
        let found = open(&data, true).unwrap().unwrap();
        assert_eq!(found[0].cues, [Interval::new(15, 115)]);
    }

    #[test]
    fn other_files_are_not_matroska() {
        for data in [&b""[..], b"\0\0\0\x20ftypisom", b"RIFF", b"\x1A\x45"] {
            assert!(matches!(open(data, true), Ok(None)), "{data:?}");
        }
    }

    #[test]
    fn damaged_files_never_panic_or_hang() {
        let good = file(join(&[tracks(), clusters()]));
        for end in 0..good.len().min(1500) {
            let _ = open(&good[..end], true);
        }
        for at in 0..good.len().min(1500) {
            for value in [0, 0x01, 0x7F, 0x80, 0xFF] {
                let mut bad = good.clone();
                bad[at] = value;
                let _ = open(&bad, true);
            }
        }
    }
}
