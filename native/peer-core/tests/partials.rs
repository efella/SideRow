//! Deleting downloads that were never finished, and nothing else.

mod common;

use std::{
    fs,
    path::{Path, PathBuf},
    time::{Duration, SystemTime},
};

use common::{bytes, write};
use serde_json::{json, Value};
use siderow_peer::{
    disk::{self, FolderLock},
    partials::{answer, delete, list},
    storage::{self, Manifest, Reuse, Stop, Store, StoreOptions, CHUNK, MARKER_FILE},
};

const LEN: usize = CHUNK as usize;
const WEEK: Duration = Duration::from_secs(7 * 24 * 60 * 60);

struct Fixture {
    dir: tempfile::TempDir,
    root: PathBuf,
    movie: Vec<u8>,
    manifest: Manifest,
}

impl Fixture {
    fn new() -> Self {
        let dir = tempfile::tempdir().unwrap();
        let movie = bytes(LEN * 3);
        let source = write(dir.path().join("src/Film.mkv"), &movie);
        let manifest = storage::prepare(&[source], &[], false, &|_, _| Ok(())).unwrap();
        let into = dir.path().join("in");
        fs::create_dir(&into).unwrap();
        let root = storage::managed_root(&into).unwrap();
        Self { dir, root, movie, manifest }
    }

    fn open(&self) -> Store {
        let options =
            StoreOptions { reuse: &Reuse::new(), listing: false, plan: Default::default() };
        Store::open(&self.root, &self.manifest, &options, &Stop::default()).unwrap()
    }

    /// A download that stopped after its first chunk.
    fn stopped(&self) -> PathBuf {
        let store = self.open();
        store.put(0, 0, &self.movie[..LEN]).unwrap();
        store.parts().remove(0)
    }
}

fn map(part: &Path) -> PathBuf {
    PathBuf::from(format!("{}.map", part.display()))
}

fn age(part: &Path, by: Duration) {
    for path in [part.to_owned(), map(part)] {
        let file = fs::OpenOptions::new().write(true).open(path).unwrap();
        file.set_modified(SystemTime::now() - by).unwrap();
    }
}

#[test]
fn an_old_partial_download_is_listed_and_deleted_with_its_folder() {
    let f = Fixture::new();
    let part = f.stopped();
    let roots = [f.root.clone()];
    assert!(list(&roots, WEEK).is_empty(), "it was used a moment ago");
    age(&part, WEEK * 2);
    let found = list(&roots, WEEK);
    assert_eq!(found.len(), 1);
    assert_eq!(found[0].files, [part.clone()]);
    assert_eq!(found[0].folder, part.parent().unwrap());
    assert!(found[0].size >= CHUNK);
    // Everything also works through the command the app sends.
    let listed = answer(&json!({"action": "list", "roots": roots, "unusedDays": 7}));
    assert_eq!(listed["found"][0]["files"], json!([part]));
    let gone = answer(&json!({"action": "delete", "files": [part]}));
    assert!(gone["freed"].as_u64().unwrap() >= CHUNK, "{gone}");
    assert!(!part.parent().unwrap().exists());
    assert!(f.root.join("Movies").exists() && f.root.join(MARKER_FILE).exists());
    assert_eq!(delete(&[part]), Ok(0), "deleting it again changes nothing");
}

#[test]
fn a_running_download_is_neither_listed_nor_deleted() {
    let f = Fixture::new();
    let store = f.open();
    store.put(0, 0, &f.movie[..LEN]).unwrap();
    let part = store.parts().remove(0);
    age(&part, WEEK * 2);
    assert!(list(std::slice::from_ref(&f.root), WEEK).is_empty());
    assert_eq!(delete(std::slice::from_ref(&part)).unwrap_err().user_text(), disk::BUSY);
    // It goes on as if nothing happened.
    store.put(0, 1, &f.movie[LEN..LEN * 2]).unwrap();
    store.put(0, 2, &f.movie[LEN * 2..]).unwrap();
    let saved = store.finish(false, &Stop::default()).unwrap();
    assert_eq!(fs::read(&saved[0]).unwrap(), f.movie);
    assert!(store.parts().is_empty());
}

#[test]
fn a_download_of_another_siderow_process_is_safe() {
    let f = Fixture::new();
    let part = f.stopped();
    age(&part, WEEK * 2);
    // Any other process that is running will do.
    let (program, args): (_, &[&str]) =
        if cfg!(windows) { ("ping", &["-n", "30", "127.0.0.1"]) } else { ("sleep", &["30"]) };
    let mut other = std::process::Command::new(program)
        .args(args)
        .stdout(std::process::Stdio::null())
        .spawn()
        .unwrap();
    let owner = part.with_file_name(".owner");
    fs::write(&owner, other.id().to_string()).unwrap();
    assert!(list(std::slice::from_ref(&f.root), WEEK).is_empty());
    assert!(delete(std::slice::from_ref(&part)).is_err());
    assert!(part.exists());
    other.kill().unwrap();
    other.wait().unwrap();
    drop(other);
    assert!(delete(std::slice::from_ref(&part)).is_ok(), "that process has ended");
    assert!(!part.exists());
}

#[test]
fn files_that_only_look_like_partial_downloads_are_refused() {
    let f = Fixture::new();
    let part = f.stopped();
    let folder = part.parent().unwrap();
    let name = part.file_name().unwrap();
    let refuse = |files: &[PathBuf], why: &str| {
        assert!(delete(files).is_err(), "{why}");
        assert!(files.iter().all(|f| f.exists()), "{why}");
    };
    let film = write(folder.join("Film.mkv"), "a finished film");
    refuse(&[film.clone()], "a finished film");
    refuse(&[part.clone(), film.clone()], "one of two is not ours");
    refuse(&[map(&part)], "the map alone");
    refuse(&[folder.to_owned()], "a folder");
    let bare = write(folder.join(".0123456789ab.0.part"), "no map next to it");
    refuse(&[bare.clone()], "no map");
    write(map(&bare), "text");
    refuse(&[bare.clone()], "a map with other content");
    let short = write(folder.join(".0123456789ac.0.part"), "short");
    write(map(&short), [0, 1]);
    refuse(&[short.clone()], "shorter than its map says");
    let outside = write(f.dir.path().join("elsewhere").join(name), fs::read(&part).unwrap());
    fs::copy(map(&part), map(&outside)).unwrap();
    refuse(&[outside], "outside a SideRow folder");
    let twin = folder.join(".0123456789ad.0.part");
    fs::hard_link(&part, &twin).unwrap();
    refuse(&[part.clone()], "a second name for the same file");
    fs::remove_file(twin).unwrap();
    age(&part, WEEK * 2);
    assert_eq!(list(std::slice::from_ref(&f.root), WEEK)[0].files, [part.clone()]);
    // The finished film next to it stays, and so does the folder.
    delete(std::slice::from_ref(&part)).unwrap();
    assert!(film.exists() && !folder.join(".owner").exists());
}

#[cfg(unix)]
#[test]
fn links_are_not_followed() {
    let f = Fixture::new();
    let part = f.stopped();
    let folder = part.parent().unwrap();
    let real = f.dir.path().join("real");
    fs::rename(folder, &real).unwrap();
    std::os::unix::fs::symlink(&real, folder).unwrap();
    age(&part, WEEK * 2);
    assert!(list(std::slice::from_ref(&f.root), WEEK).is_empty());
    assert!(delete(std::slice::from_ref(&part)).is_err());
    assert!(part.exists());
}

#[test]
fn a_lock_left_by_an_earlier_room_does_not_block() {
    let f = Fixture::new();
    let part = f.stopped();
    let folder = part.parent().unwrap();
    fs::write(folder.join(".owner"), std::process::id().to_string()).unwrap();
    assert!(!disk::is_owned(folder));
    let lock = FolderLock::acquire(folder).unwrap();
    assert!(disk::is_owned(folder));
    drop(lock);
    assert!(delete(&[part]).is_ok());
}

#[test]
fn a_command_that_makes_no_sense_is_answered() {
    let answer = answer(&json!({"action": "erase"}));
    assert_ne!(answer["error"], Value::Null);
}
