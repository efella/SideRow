//! Downloads on disk: where they go, how they resume, and what is refused.

mod common;

use std::{
    fs,
    path::{Path, PathBuf},
};

use common::write;
use siderow_peer::{
    disk::sha_hex,
    names::{plan_targets, sanitize_segment, PlanOptions},
    season::{summarize, SeasonManifest},
    storage::{
        self, managed_root, order, validate, FileEntry, Manifest, Reuse, Stop, Store, StoreOptions,
        CHUNK, MARKER_FILE, MAX_SUBTITLE_SHARE,
    },
};

const LEN: usize = CHUNK as usize;
const SUB: &[u8] = b"1\n00:00:00,000 --> 00:00:01,000\nTest\n";

struct Fixture {
    root: tempfile::TempDir,
    directory: PathBuf,
    manifest: Manifest,
    movie: Vec<u8>,
}

fn prepare(paths: &[PathBuf], names: &[String]) -> siderow_peer::error::Res<Manifest> {
    storage::prepare(paths, names, false, &|_, _| Ok(()))
}

fn open(directory: &Path, m: &Manifest) -> siderow_peer::error::Res<Store> {
    let options =
        StoreOptions { reuse: &Reuse::new(), listing: false, plan: PlanOptions::default() };
    Store::open(directory, m, &options, &Stop::default())
}

fn fixture() -> Fixture {
    let root = tempfile::tempdir().unwrap();
    let mut movie = Vec::new();
    for value in 1..=3u8 {
        movie.extend(vec![value; LEN]);
    }
    movie.extend([4; 37]);
    let paths =
        [write(root.path().join("sample.mp4"), &movie), write(root.path().join("sample.srt"), SUB)];
    let directory = root.path().join("receive");
    fs::create_dir(&directory).unwrap();
    Fixture { directory, manifest: prepare(&paths, &[]).unwrap(), movie, root }
}

impl Fixture {
    fn chunk(&self, i: usize) -> &[u8] {
        &self.movie[i * LEN..self.movie.len().min((i + 1) * LEN)]
    }
}

fn entry(name: &str, size: u64, hash: &str) -> FileEntry {
    FileEntry {
        name: name.into(),
        size,
        hash: Some(hash.into()),
        chunks: Some(vec![hash.into(); size.div_ceil(CHUNK) as usize]),
        modified: None,
    }
}

fn single(file: FileEntry) -> Manifest {
    Manifest { sub_only: false, files: vec![file] }
}

fn relative(root: &Path, path: &Path) -> String {
    path.strip_prefix(root).unwrap().to_string_lossy().replace('\\', "/")
}

#[test]
fn subtitles_and_the_ends_of_the_movie_come_first() {
    let f = fixture();
    validate(&f.manifest, false).unwrap();
    assert_eq!(order(&f.manifest), [(1, 0), (0, 0), (0, 3), (0, 1), (0, 2)]);
}

#[test]
fn unsafe_names_and_wrong_hashes_are_refused() {
    let f = fixture();
    let with = |change: &dyn Fn(&mut FileEntry)| {
        let mut m = f.manifest.clone();
        change(&mut m.files[0]);
        validate(&m, false)
    };
    for name in [
        "../sample.mp4",
        "..\\sample.mp4",
        "/sample.mp4",
        "C:\\sample.mp4",
        "NUL.mp4",
        "Com1.mkv",
        "clip:stream.mp4",
        "a.mp4.",
        "movie.exe",
        "movie\u{202e}.mp4",
        "",
        ".mp4",
    ] {
        assert!(with(&|v| v.name = name.into()).is_err(), "{name}");
    }
    assert!(with(&|v| v.hash = Some("z".repeat(64))).is_err());
    assert!(with(&|v| v.hash = None).is_err());
    assert!(with(&|v| drop(v.chunks.as_mut().unwrap().pop())).is_err());
    assert!(with(&|v| v.chunks.as_mut().unwrap()[0] = "short".into()).is_err());
    assert!(with(&|v| v.size = 0).is_err());
}

#[test]
fn downloads_live_in_a_marked_folder_and_never_take_over_another() {
    let f = fixture();
    let managed = managed_root(&f.directory).unwrap();
    assert_eq!(managed.file_name().unwrap(), "SideRow");
    assert!(managed.join(MARKER_FILE).is_file());
    assert_eq!(managed_root(&f.directory).unwrap(), managed);
    assert_eq!(managed_root(&managed).unwrap(), managed, "no SideRow inside SideRow");
    let taken = |name: &str, folders: &[&str]| {
        let base = f.root.path().join(name);
        for folder in folders {
            fs::create_dir_all(base.join(folder)).unwrap();
        }
        let chosen = managed_root(&base).unwrap();
        assert!(!base.join("SideRow").join(MARKER_FILE).exists());
        chosen.file_name().unwrap().to_string_lossy().into_owned()
    };
    assert_eq!(taken("other", &["SideRow"]), "SideRow-Downloads");
    assert_eq!(taken("third", &["SideRow", "SideRow-Downloads"]), "SideRow-2");
}

#[test]
fn movies_and_series_get_tidy_folders() {
    assert_eq!(sanitize_segment("CON", "Media"), "Media");
    assert_eq!(sanitize_segment("Sweet Tooth: 1080p WEB-DL x265", "Media"), "Sweet_Tooth");
    let root = Path::new("root");
    let plan = |video: &str, companions: &[&str]| {
        let plan = plan_targets(root, video, companions, &PlanOptions::default(), None);
        let mut all = vec![relative(root, &plan.video_dest)];
        all.extend(plan.companions.iter().map(|c| relative(root, &c.dest)));
        (plan.is_series, all)
    };
    let (series, paths) = plan(
        "[GRP] Dune.Part.Two.2024.1080p.BluRay.mkv",
        &["Dune.en.srt", "Dune.tr.forced.srt", "Dune.ru.mka"],
    );
    let base = "Movies/Dune_Part_Two_2024";
    assert!(!series);
    assert_eq!(
        paths,
        [
            format!("{base}/Dune_Part_Two_2024.mkv"),
            format!("{base}/Dune_Part_Two_2024.en.srt"),
            format!("{base}/Dune_Part_Two_2024.tr.forced.srt"),
            format!("{base}/Audio/Dune_Part_Two_2024.ru.mka"),
        ]
    );
    let (series, paths) = plan(
        "Sweet.Tooth.S01E04.1080p.WEB-DL.mkv",
        &["Sweet.Tooth.S01E04.tr.srt", "Sweet.Tooth.S01E04.en.ac3"],
    );
    let base = "Series/Sweet_Tooth/Sweet_Tooth_Season_1";
    assert!(series);
    assert_eq!(
        paths,
        [
            format!("{base}/Sweet_Tooth_S01E04.mkv"),
            format!("{base}/Sweet_Tooth_S01E04.tr.srt"),
            format!("{base}/Audio/Sweet_Tooth_S01E04.en.ac3"),
        ]
    );
}

#[test]
fn a_download_resumes_from_verified_chunks_and_refuses_bad_ones() {
    let f = fixture();
    let first = open(&f.directory, &f.manifest).unwrap();
    first.put(0, 3, f.chunk(3)).unwrap();
    assert!(first.put(0, 0, &vec![0; LEN]).is_err());
    assert!(!first.has(0, 0));
    first.close();
    drop(first);
    let resumed = open(&f.directory, &f.manifest).unwrap();
    assert!(resumed.has(0, 3) && !resumed.has(0, 0));
    resumed.put(1, 0, SUB).unwrap();
    for i in [2, 0, 1] {
        resumed.put(0, i, f.chunk(i)).unwrap();
    }
    let done = resumed.finish(false, &Stop::default()).unwrap();
    assert_eq!(done.len(), 2);
    assert!(done[0].ends_with(Path::new("SideRow/Movies/sample/sample.mp4")));
    assert!(fs::read(&done[0]).unwrap() == f.movie);
    assert_eq!(fs::read(&done[1]).unwrap(), SUB);
}

#[test]
fn a_different_movie_with_the_same_name_is_kept_beside_the_first() {
    let f = fixture();
    let store = open(&f.directory, &f.manifest).unwrap();
    store.put(1, 0, SUB).unwrap();
    for i in 0..4 {
        store.put(0, i, f.chunk(i)).unwrap();
    }
    let first = store.finish(false, &Stop::default()).unwrap().remove(0);
    store.close();
    let other = vec![9; 1024];
    let path = write(f.root.path().join("sample.mp4"), &other);
    let store = open(&f.directory, &prepare(&[path], &[]).unwrap()).unwrap();
    store.put(0, 0, &other).unwrap();
    let second = store.finish(false, &Stop::default()).unwrap().remove(0);
    assert_ne!(first, second);
    assert!(fs::read(first).unwrap() == f.movie);
    assert_eq!(fs::read(second).unwrap(), other);
}

#[test]
fn a_damaged_checkpoint_is_not_trusted() {
    let f = fixture();
    let store = open(&f.directory, &f.manifest).unwrap();
    store.put(0, 0, f.chunk(0)).unwrap();
    let folder = store.folder().to_owned();
    store.close();
    drop(store);
    let part = fs::read_dir(&folder)
        .unwrap()
        .map(|e| e.unwrap().path())
        .find(|p| p.to_string_lossy().ends_with(".0.part"))
        .expect("a part file");
    fs::write(part, "changed").unwrap();
    assert!(!open(&f.directory, &f.manifest).unwrap().has(0, 0));
}

#[test]
fn a_link_out_of_the_download_folder_is_refused() {
    let f = fixture();
    let (target, link) = (f.root.path().join("unrelated"), f.root.path().join("linked"));
    fs::create_dir(&target).unwrap();
    let marker = link.join("SideRow").join(MARKER_FILE);
    write(marker, r#"{"app":"SideRow","version":1}"#);
    let movies = link.join("SideRow").join("Movies");
    fs::create_dir(&movies).unwrap();
    #[cfg(windows)]
    {
        // A junction, because symbolic links need extra rights on Windows.
        let made = std::process::Command::new("cmd")
            .args(["/c", "mklink", "/J"])
            .args([movies.join("sample"), target.clone()])
            .output()
            .unwrap();
        assert!(made.status.success(), "{made:?}");
    }
    #[cfg(unix)]
    std::os::unix::fs::symlink(&target, movies.join("sample")).unwrap();
    let error = open(&link, &f.manifest).err().expect("refused");
    assert!(error.user_text().contains("Unsafe"));
    assert_eq!(fs::read_dir(target).unwrap().count(), 0);
}

#[test]
fn chunks_beyond_4_gib_resume() {
    let f = fixture();
    let (at, tail) = (1025, b"tail");
    let mut file = entry("large.mkv", at as u64 * CHUNK + 4, &"0".repeat(64));
    file.chunks.as_mut().unwrap()[at] = sha_hex(tail);
    let manifest = single(file);
    let store = open(&f.directory, &manifest).unwrap();
    store.put(0, at, tail).unwrap();
    store.close();
    drop(store);
    let store = open(&f.directory, &manifest).unwrap();
    assert!(store.has(0, at) && !store.has(0, 1));
}

#[test]
fn shared_subtitles_are_checked_and_saved_as_they_are() {
    let f = fixture();
    let into = f.root.path().join("subs");
    for ext in ["srt", "ass", "ssa", "vtt"] {
        let path = write(f.root.path().join(format!("shared.{ext}")), SUB);
        let manifest = storage::prepare_subtitle(&path, None, &|_, _| Ok(())).unwrap();
        assert!(manifest.sub_only);
        let store = Store::open_subtitle(&into, &manifest, &Stop::default()).unwrap();
        store.put(0, 0, SUB).unwrap();
        let saved = store.finish(false, &Stop::default()).unwrap().remove(0);
        assert_eq!(saved.parent().unwrap(), dunce::canonicalize(&into).unwrap());
        assert_eq!(fs::read(saved).unwrap(), SUB);
    }
    let hash = "0".repeat(64);
    let shared =
        |name: &str, size| Manifest { sub_only: true, files: vec![entry(name, size, &hash)] };
    validate(&shared("ok.srt", MAX_SUBTITLE_SHARE), false).unwrap();
    for name in [
        "../evil.srt",
        "..\\evil.srt",
        "/etc/evil.srt",
        "C:\\evil.srt",
        "CON.srt",
        "evil.exe",
        "movie.mkv",
    ] {
        assert!(validate(&shared(name, 10), false).is_err(), "{name}");
    }
    assert!(validate(&shared("huge.srt", MAX_SUBTITLE_SHARE + 1), false).is_err());
}

#[test]
fn an_episode_takes_32_companions_and_not_33() {
    let f = fixture();
    let mut paths = vec![write(f.root.path().join("Şölen.S02E01.1080p.mkv"), [5; 1024])];
    for i in 1..=33 {
        let ext = ["srt", "ass", "vtt"][i % 3];
        paths.push(write(f.root.path().join(format!("Şölen.S02E01.{i}.İngilizce.{ext}")), SUB));
    }
    assert_eq!(prepare(&paths[..33], &[]).unwrap().files.len(), 33);
    assert!(prepare(&paths, &[]).is_err());
}

#[test]
fn large_files_and_whole_seasons_fit() {
    const GIB: u64 = 1 << 30;
    let zero = "0".repeat(64);
    for size in [GIB + 77, 2 * GIB + 512, 4 * GIB + CHUNK + 13] {
        validate(&single(entry("Show.S02E01.mkv", size, &zero)), false).unwrap();
    }
    let season = (1..=8)
        .map(|n| {
            let mut video = entry(&format!("Show.S02E0{n}.mkv"), GIB + n * GIB / 10, &zero);
            if n > 1 {
                (video.hash, video.chunks) = (None, None);
            }
            let sub = entry(&format!("Show.S02E0{n}.1.tr.srt"), 1024, &zero);
            Manifest { sub_only: false, files: vec![video, sub] }
        })
        .collect();
    let season = SeasonManifest { season, start: 0, incremental: 1, up_next: None };
    let info = summarize(&season).unwrap();
    assert_eq!((info.episodes.len(), info.subs, info.files.len()), (8, 8, 16));
    assert!(info.size > 8 * GIB);
}
