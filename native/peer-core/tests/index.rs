//! Which chunks a download fetches ahead, so that a player can open the video early.

mod common;

use std::fs;

use common::{bytes, mkv_with_index_at, mp4_with_index_last, write};
use siderow_peer::{
    index::Index,
    storage::{self, Reuse, Stop, Store, StoreOptions, CHUNK},
};

const LEN: usize = CHUNK as usize;
const MOOV: &[u8] = b"moov";
const CUES: &[u8] = &[0x1C, 0x53, 0xBB, 0x6B];

/// The chunks fetched until the video can be opened, with every other chunk still missing.
fn fetched_first(name: &str, movie: &[u8]) -> Vec<usize> {
    let dir = tempfile::tempdir().unwrap();
    let source = write(dir.path().join("src").join(name), movie);
    let manifest = storage::prepare(&[source], &[], false, &|_, _| Ok(())).unwrap();
    let options = StoreOptions { reuse: &Reuse::new(), listing: false, plan: Default::default() };
    let into = dir.path().join("in");
    fs::create_dir(&into).unwrap();
    let store = Store::open(&into, &manifest, &options, &Stop::default()).unwrap();
    let mut index = Index::new(&manifest.files[0]);
    let mut fetched = Vec::new();
    while let Some(i) = index.next(&store) {
        assert!(!store.has(0, i), "chunk {i} was asked for twice");
        store.put(0, i, &movie[i * LEN..movie.len().min((i + 1) * LEN)]).unwrap();
        fetched.push(i);
    }
    assert!(index.is_done());
    fetched
}

#[test]
fn an_mp4_with_its_index_at_the_end_gets_the_whole_index_first() {
    let (movie, at) = mp4_with_index_last(LEN * 6 + LEN / 2, LEN + 1000);
    assert_eq!(&movie[at + 4..at + 8], MOOV);
    assert_eq!((at / LEN, (movie.len() - 1) / LEN), (6, 7), "the index fills chunks 6 and 7");
    assert_eq!(fetched_first("movie.mp4", &movie), [0, 6, 7]);
    assert_eq!(fetched_first("movie.mov", &movie), [0, 6, 7]);
}

#[test]
fn an_mkv_with_its_index_at_the_end_gets_it_first() {
    let (movie, at) = mkv_with_index_at(LEN * 6 + 5, 0);
    assert_eq!(&movie[at..at + 4], CUES);
    assert_eq!((at / LEN, (movie.len() - 1) / LEN), (6, 6), "the index is in the last chunk");
    assert_eq!(fetched_first("movie.mkv", &movie), [0, 6]);
}

#[test]
fn an_mkv_with_its_index_before_the_last_chunk_gets_that_and_not_the_last() {
    let (movie, at) = mkv_with_index_at(LEN * 3 + 5, LEN * 4);
    assert_eq!(&movie[at..at + 4], CUES);
    assert_eq!((at / LEN, (movie.len() - 1) / LEN), (3, 7), "the index is not in the last chunk");
    assert_eq!(fetched_first("movie.mkv", &movie), [0, 3]);
    // The player reads on behind the index, so one that ends just before the next chunk needs that too.
    let (movie, at) = mkv_with_index_at(LEN * 4 - 200_000, LEN * 4);
    assert_eq!(((at + 2100) / LEN, (movie.len() - 1) / LEN), (3, 7));
    assert_eq!(fetched_first("movie.mkv", &movie), [0, 3, 4]);
    // One that lies across two chunks needs both.
    let (movie, at) = mkv_with_index_at(LEN * 3 - 1100, LEN * 2);
    assert_eq!((at / LEN, (at + 2000) / LEN), (2, 3));
    assert_eq!(fetched_first("movie.webm", &movie), [0, 2, 3]);
}

#[test]
fn a_video_without_a_readable_index_gets_its_last_chunk() {
    let noise = bytes(LEN * 4 + 9);
    for name in ["movie.mp4", "movie.mkv", "movie.avi", "movie.ts"] {
        assert_eq!(fetched_first(name, &noise), [0, 4], "{name}");
    }
    assert_eq!(fetched_first("movie.mkv", &bytes(900)), [0]);
}

#[test]
fn an_index_over_64_mib_is_left_in_its_place() {
    let (movie, at) = mp4_with_index_last(LEN * 2, LEN * 17);
    assert_eq!(&movie[at + 4..at + 8], MOOV);
    // Chunk 2 is where its size is written.
    assert_eq!(fetched_first("movie.mp4", &movie), [0, 2, 19]);
}
