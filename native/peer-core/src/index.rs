//! Finds a video's index, so a download can fetch it before the rest. Players need the index to
//! open the file and to seek, and many files have it at the end.
//!
//! Everything read here comes from the other person's file. Anything that makes no sense ends the
//! search, and the download goes on in its normal order.

use std::{collections::HashSet, ops::Range};

use crate::{
    names,
    storage::{FileEntry, Store, CHUNK},
};

/// At most 64 MiB is fetched ahead for an index.
const MAX_CHUNKS: usize = 16;
/// LibVLC reads 512 KiB before it goes on, also where the index is shorter than that. Without
/// these bytes it waits at the end of the index and doesn't open the file.
const READ_AHEAD: u64 = 1024 * 1024;
/// Boxes or elements to look at before giving up.
const MAX_STEPS: usize = 64;
const MAX_SEEK_HEAD: u64 = 64 * 1024;

#[derive(Debug, PartialEq, Eq)]
pub enum Gap {
    /// The search goes on once this chunk is here.
    Chunk(usize),
    Unreadable,
}

/// Reads bytes of the video that have been downloaded.
pub type Peek<'a> = &'a dyn Fn(u64, usize) -> Result<Vec<u8>, Gap>;
type Found = Result<Option<Range<u64>>, Gap>;

/// Where the index of a video is, or `None` if it has none that we can find.
pub fn find(name: &str, size: u64, peek: Peek) -> Found {
    match names::split_ext(name).1.to_lowercase().as_str() {
        ".mp4" | ".m4v" | ".mov" => find_moov(size, peek),
        ".mkv" | ".webm" => find_cues(size, peek),
        _ => Ok(None),
    }
}

fn number(bytes: &[u8]) -> u64 {
    bytes.iter().fold(0, |n, b| n << 8 | u64::from(*b))
}

fn find_moov(size: u64, peek: Peek) -> Found {
    let mut at = 0;
    for _ in 0..MAX_STEPS {
        let left = size - at;
        if left < 8 {
            break;
        }
        let head = peek(at, left.min(16) as usize)?;
        let kind = &head[4..8];
        let (least, length) = match number(&head[..4]) {
            0 => (8, left),
            1 if head.len() == 16 => (16, number(&head[8..])),
            n => (8, n),
        };
        if length < least || length > left || !kind.iter().all(|b| (0x20..0x7f).contains(b)) {
            break;
        }
        if kind == b"moov" {
            return Ok(Some(at..at + length));
        }
        at += length;
    }
    Ok(None)
}

const EBML: u64 = 0x1A45_DFA3;
const SEGMENT: u64 = 0x1853_8067;
const SEEK_HEAD: u64 = 0x114D_9B74;
const SEEK: u64 = 0x4DBB;
const SEEK_ID: u64 = 0x53AB;
const SEEK_POSITION: u64 = 0x53AC;
const CUES: u64 = 0x1C53_BB6B;
const CLUSTER: u64 = 0x1F43_B675;

struct Element {
    id: u64,
    /// Bytes before the content.
    head: u64,
    /// `None` when the file doesn't say, as in a recording that was still running.
    length: Option<u64>,
}

fn element(bytes: &[u8]) -> Option<Element> {
    let id_length = bytes.first()?.leading_zeros() as usize + 1;
    let id = bytes.get(..id_length).filter(|_| id_length <= 4)?;
    let rest = &bytes[id_length..];
    let size_length = rest.first()?.leading_zeros() as usize + 1;
    let raw = rest.get(..size_length).filter(|_| size_length <= 8)?;
    let mask = (1u64 << (7 * size_length)) - 1;
    let length = number(raw) & mask;
    Some(Element {
        id: number(id),
        head: (id_length + size_length) as u64,
        length: (length != mask).then_some(length),
    })
}

/// The positions a `SeekHead` gives for the index and for another `SeekHead`.
fn read_seek_head(mut body: &[u8]) -> (Option<u64>, Option<u64>) {
    let (mut cues, mut more) = (None, None);
    while let Some((seek, content, rest)) = split(body) {
        body = rest;
        if seek != SEEK {
            continue;
        }
        let (mut id, mut position, mut inner) = (None, None, content);
        while let Some((kind, value, rest)) = split(inner) {
            inner = rest;
            match kind {
                SEEK_ID if value.len() <= 4 => id = Some(number(value)),
                SEEK_POSITION if value.len() <= 8 => position = Some(number(value)),
                _ => {}
            }
        }
        match id {
            Some(CUES) => cues = cues.or(position),
            Some(SEEK_HEAD) => more = more.or(position),
            _ => {}
        }
    }
    (cues, more)
}

fn split(bytes: &[u8]) -> Option<(u64, &[u8], &[u8])> {
    let e = element(bytes)?;
    let start = e.head as usize;
    let end = start.checked_add(usize::try_from(e.length?).ok()?)?;
    Some((e.id, bytes.get(start..end)?, &bytes[end..]))
}

fn find_cues(size: u64, peek: Peek) -> Found {
    // An ID takes up to 4 bytes and a length up to 8.
    let read = |at: u64| -> Result<Option<Element>, Gap> {
        match size.checked_sub(at) {
            None | Some(0) => Ok(None),
            Some(left) => Ok(element(&peek(at, left.min(12) as usize)?)),
        }
    };
    let Some(Element { id: EBML, head, length: Some(length) }) = read(0)? else {
        return Ok(None);
    };
    let Some(at) = head.checked_add(length) else {
        return Ok(None);
    };
    let Some(segment) = read(at)?.filter(|e| e.id == SEGMENT) else {
        return Ok(None);
    };
    let base = at + segment.head;
    let Some(end) = segment.length.map_or(Some(size), |n| base.checked_add(n)) else {
        return Ok(None);
    };
    let end = end.min(size);
    let inside = |position: u64| base.checked_add(position).filter(|at| *at < end);
    let whole = |at: u64, e: &Element| {
        let after = at.checked_add(e.head)?.checked_add(e.length?)?;
        (after <= end).then_some(at..after)
    };
    let mut at = base;
    for _ in 0..MAX_STEPS {
        if at >= end {
            break;
        }
        let Some(e) = read(at)? else { break };
        let Some(range) = whole(at, &e) else { break };
        match e.id {
            CUES => return Ok(Some(range)),
            CLUSTER => break,
            SEEK_HEAD if range.end - at <= MAX_SEEK_HEAD => {
                let start = at + e.head;
                let (cues, more) = read_seek_head(&peek(start, (range.end - start) as usize)?);
                if let Some(target) = cues {
                    let Some(target) = inside(target) else { break };
                    let found = read(target)?.filter(|e| e.id == CUES);
                    return Ok(found.and_then(|e| whole(target, &e)));
                }
                // Some programs keep a short list here that points to the full one at the end.
                if let Some(target) = more.and_then(inside).filter(|t| *t > at) {
                    at = target;
                    continue;
                }
            }
            _ => {}
        }
        at = range.end;
    }
    Ok(None)
}

/// Decides which chunks of a video a download fetches ahead of the rest.
///
/// Without an index to go by, that is the last chunk, where most files that don't start with
/// their index have it.
pub struct Index {
    name: String,
    size: u64,
    last: usize,
    asked: HashSet<usize>,
    done: bool,
}

impl Index {
    pub fn new(file: &FileEntry) -> Self {
        let last = file.chunks().len().saturating_sub(1);
        Self { name: file.name.clone(), size: file.size, last, asked: HashSet::new(), done: false }
    }

    pub fn is_done(&self) -> bool {
        self.done
    }

    /// The next chunk to fetch ahead of the rest. `None` once a player can open the file.
    pub fn next(&mut self, store: &Store) -> Option<usize> {
        if self.done {
            return None;
        }
        if !store.has(0, 0) {
            return Some(0);
        }
        let wanted = match find(&self.name, self.size, &|at, length| store.peek(at, length)) {
            Err(Gap::Chunk(i)) => Some(i),
            Ok(Some(range)) => {
                let end = range.end.saturating_add(READ_AHEAD).min(self.size) - 1;
                let chunks = (range.start / CHUNK) as usize..=(end / CHUNK) as usize;
                if chunks.end() - chunks.start() < MAX_CHUNKS {
                    chunks.into_iter().find(|i| !store.has(0, *i))
                } else {
                    Some(self.last)
                }
            }
            Ok(None) | Err(Gap::Unreadable) => Some(self.last),
        };
        let allowed = |i: &usize| self.asked.contains(i) || self.asked.len() < MAX_CHUNKS;
        let next = wanted.map(|i| if allowed(&i) { i } else { self.last });
        let next = next.filter(|i| !store.has(0, *i));
        match next {
            Some(i) => drop(self.asked.insert(i)),
            None => self.done = true,
        }
        next
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn whole(name: &str, file: &[u8]) -> Option<Range<u64>> {
        let peek = |at: u64, n: usize| Ok(file[at as usize..at as usize + n].to_vec());
        find(name, file.len() as u64, &peek).unwrap()
    }

    fn atom(kind: &[u8; 4], content: usize) -> Vec<u8> {
        let mut out = ((content + 8) as u32).to_be_bytes().to_vec();
        out.extend(kind);
        out.resize(content + 8, 7);
        out
    }

    fn part(id: &[u8], content: &[u8]) -> Vec<u8> {
        let length = (content.len() as u64 | 1 << 56).to_be_bytes();
        [id, &length, content].concat()
    }

    fn seek(id: &[u8], position: u64) -> Vec<u8> {
        let position = part(&[0x53, 0xAC], &position.to_be_bytes());
        part(&[0x4D, 0xBB], &[part(&[0x53, 0xAB], id), position].concat())
    }

    const CUES_ID: [u8; 4] = [0x1C, 0x53, 0xBB, 0x6B];
    const HEAD_ID: [u8; 4] = [0x11, 0x4D, 0x9B, 0x74];

    fn mkv(segment: &[u8]) -> Vec<u8> {
        let header = part(&[0x1A, 0x45, 0xDF, 0xA3], &[1, 2, 3]);
        [header, part(&[0x18, 0x53, 0x80, 0x67], segment)].concat()
    }

    #[test]
    fn an_mp4_index_is_found_wherever_it_is() {
        let (ftyp, mdat, moov) = (atom(b"ftyp", 16), atom(b"mdat", 500), atom(b"moov", 90));
        assert_eq!(whole("a.mp4", &[&ftyp[..], &moov, &mdat].concat()), Some(24..122));
        let tail = [&ftyp[..], &atom(b"free", 0), &mdat, &moov, &atom(b"free", 3)].concat();
        assert_eq!(whole("a.MOV", &tail), Some(540..638));
        // A 64-bit length, and a last box that runs to the end of the file.
        let mut long = vec![0, 0, 0, 1];
        long.extend(b"mdat");
        long.extend(116u64.to_be_bytes());
        long.resize(116, 0);
        long.extend([0, 0, 0, 0]);
        long.extend(b"moov....");
        assert_eq!(whole("a.m4v", &long), Some(116..128));
    }

    #[test]
    fn an_mkv_index_is_found_through_its_seek_head_or_by_walking() {
        let cues = part(&CUES_ID, &[9; 40]);
        let cluster = part(&[0x1F, 0x43, 0xB6, 0x75], &[0; 300]);
        let void = part(&[0xEC], &[0; 70]);
        let length = part(&HEAD_ID, &seek(&CUES_ID, 0)).len() as u64;
        let base = mkv(&[]).len() as u64;
        let at = length + cluster.len() as u64;
        let head = part(&HEAD_ID, &seek(&CUES_ID, at));
        let file = mkv(&[&head[..], &cluster, &cues, &void].concat());
        let range = Some(base + at..base + at + cues.len() as u64);
        assert_eq!(whole("a.mkv", &file), range);
        assert_eq!(whole("a.webm", &file), range);
        // The first list only points to a second one behind the video.
        let first = part(&HEAD_ID, &seek(&HEAD_ID, at));
        let second = part(&HEAD_ID, &seek(&CUES_ID, at + length));
        let file = mkv(&[&first[..], &cluster, &second, &cues].concat());
        let start = base + at + length;
        assert_eq!(whole("a.mkv", &file), Some(start..start + cues.len() as u64));
        // No list, but the index comes before the video.
        let file = mkv(&[&void[..], &cues, &cluster].concat());
        let start = base + void.len() as u64;
        assert_eq!(whole("a.mkv", &file), Some(start..start + cues.len() as u64));
        assert_eq!(whole("a.mkv", &mkv(&[&cluster[..], &cues].concat())), None);
    }

    #[test]
    fn nonsense_ends_the_search() {
        let cluster = part(&[0x1F, 0x43, 0xB6, 0x75], &[0; 30]);
        for position in [0, 5, 90, 1 << 40, u64::MAX] {
            let head = part(&HEAD_ID, &seek(&CUES_ID, position));
            assert_eq!(whole("a.mkv", &mkv(&[&head[..], &cluster].concat())), None);
        }
        for bad in [vec![0; 64], vec![0xFF; 64], vec![1; 64], b"\0\0\0\x07mdat12345678".to_vec()] {
            assert_eq!(whole("a.mp4", &bad), None);
            assert_eq!(whole("a.mkv", &bad), None);
        }
        for cut in 1..40 {
            let file = mkv(&part(&HEAD_ID, &seek(&CUES_ID, 60)));
            whole("a.mkv", &file[..cut.min(file.len())]);
            whole("a.mp4", &atom(b"ftyp", 40)[..cut]);
        }
        assert_eq!(whole("a.avi", &atom(b"moov", 40)), None);
        // Endless tiny boxes.
        assert_eq!(whole("a.mp4", &atom(b"free", 0).repeat(500)), None);
    }
}
