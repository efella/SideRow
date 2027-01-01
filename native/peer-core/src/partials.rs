//! Downloads that were started and never finished. They stay until the person deletes them.
//!
//! Deleting is for good, so a file only counts as a partial download when everything about it is
//! as `storage.rs` writes it: the folder, the name, and the map of chunks next to it.

use std::{
    collections::BTreeMap,
    fs,
    path::{Path, PathBuf},
    time::{Duration, Instant, SystemTime, UNIX_EPOCH},
};

use serde::{Deserialize, Serialize};
use serde_json::{json, Value};

use crate::{
    disk::{self, FolderLock, Info},
    error::{check, Fail, Res},
    storage::{self, CHUNK},
};

/// The chunk map of the largest video is this long.
const MAX_MAP: u64 = 64 * 1024 * 1024 * 1024 / CHUNK;
/// `Series/Name/Name_Season_1/Audio` is the deepest folder a download uses.
const MAX_DEPTH: usize = 4;
const AUDIO: &str = "Audio";

/// The unfinished files of one download folder.
#[derive(Debug, Clone, Serialize)]
pub struct Partial {
    pub folder: PathBuf,
    pub files: Vec<PathBuf>,
    /// What deleting them frees.
    pub size: u64,
    /// When the last chunk arrived, in milliseconds since 1970.
    pub modified: u64,
}

/// `.0123456789ab.0.part`: the start of the file's hash, then its number in the transfer.
fn is_part_name(name: &str) -> bool {
    let parts: Vec<&str> = name.split('.').collect();
    let ["", hash, tag, "part"] = parts.as_slice() else {
        return false;
    };
    let lower = |b: u8| b.is_ascii_digit() || (b'a'..=b'f').contains(&b);
    hash.len() == 12
        && hash.bytes().all(lower)
        && (1..=2).contains(&tag.len())
        && tag.bytes().all(|b| b.is_ascii_digit())
}

fn map_of(part: &Path) -> PathBuf {
    let mut path = part.to_owned().into_os_string();
    path.push(".map");
    path.into()
}

/// Checks the file and its map. The folder is checked by the caller.
fn inspect(part: &Path) -> Option<(Info, PathBuf)> {
    is_part_name(part.file_name()?.to_str()?).then_some(())?;
    let plain = |path: &Path| disk::info(path).ok()?.filter(|i| i.is_file && i.links == 1);
    let map = map_of(part);
    let (found, marks) = (plain(part)?, plain(&map)?);
    (marks.size <= MAX_MAP).then_some(())?;
    let marks = fs::read(&map).ok()?;
    marks.iter().all(|m| *m <= 1).then_some(())?;
    // A chunk is marked only after it has been written.
    let last = marks.iter().rposition(|m| *m == 1);
    last.is_none_or(|i| found.size > i as u64 * CHUNK).then_some((found, map))
}

/// The SideRow folder that `folder` belongs to, if nothing on the way is a link.
fn root_of(folder: &Path) -> Option<PathBuf> {
    disk::is_real(folder).ok().filter(|real| *real)?;
    folder.ancestors().take(MAX_DEPTH + 1).find(|f| storage::is_marked(f)).map(Path::to_owned)
}

/// A video and its `Audio` folder share the lock of the video's folder.
fn locked_folders(folder: &Path) -> Vec<PathBuf> {
    let parent = folder.parent().filter(|_| folder.file_name().is_some_and(|n| n == AUDIO));
    [Some(folder), parent].into_iter().flatten().map(Path::to_owned).collect()
}

fn in_use(folder: &Path) -> bool {
    locked_folders(folder).iter().any(|f| disk::is_owned(f))
}

fn touched(path: &Path) -> Option<SystemTime> {
    fs::metadata(path).ok()?.modified().ok()
}

fn walk(folder: &Path, depth: usize, found: &mut BTreeMap<PathBuf, Vec<PathBuf>>) {
    let Ok(entries) = fs::read_dir(folder) else {
        return;
    };
    for entry in entries.flatten() {
        let Ok(kind) = entry.file_type() else { continue };
        let path = entry.path();
        if kind.is_dir() && depth < MAX_DEPTH {
            walk(&path, depth + 1, found);
        } else if kind.is_file() && inspect(&path).is_some() {
            let owner = locked_folders(folder).pop().unwrap_or_default();
            found.entry(owner).or_default().push(path);
        }
    }
}

/// Partial downloads under these SideRow folders that nothing has touched for `age`.
pub fn list(roots: &[PathBuf], age: Duration) -> Vec<Partial> {
    let mut found = BTreeMap::new();
    for root in roots {
        let Ok(root) = disk::real_path(root) else { continue };
        if storage::is_marked(&root) {
            walk(&root, 0, &mut found);
        }
    }
    let now = SystemTime::now();
    let mut partials = Vec::new();
    for (folder, mut files) in found {
        files.sort();
        files.dedup();
        let times = files.iter().flat_map(|f| [touched(f), touched(&map_of(f))]).flatten();
        let Some(last) = times.max() else { continue };
        let unused = now.duration_since(last).unwrap_or_default() >= age;
        let real = files.iter().all(|f| f.parent().is_some_and(|p| root_of(p).is_some()));
        if !unused || !real || files.iter().any(|f| f.parent().is_some_and(in_use)) {
            continue;
        }
        let modified = last.duration_since(UNIX_EPOCH).unwrap_or_default().as_millis() as u64;
        let size = files.iter().map(|f| disk::used_space(f)).sum();
        partials.push(Partial { folder, files, size, modified });
    }
    partials
}

/// Deletes partial downloads and returns how much space that freed. Refuses all of them if one
/// isn't a partial download or is being written.
pub fn delete(files: &[PathBuf]) -> Res<u64> {
    const NOT_OURS: Fail = Fail::Message("This is not a partial download");
    let mut folders: BTreeMap<PathBuf, PathBuf> = BTreeMap::new();
    let mut parts = Vec::new();
    for file in files {
        // A file that is already gone is what the person asked for.
        if disk::info(file)?.is_none() {
            continue;
        }
        let (folder, name) = file.parent().zip(file.file_name()).ok_or(NOT_OURS)?;
        let folder = disk::real_path(folder)?;
        let root = root_of(&folder).ok_or(NOT_OURS)?;
        parts.push(folder.join(name));
        folders.insert(folder, root);
    }
    let mut owners: Vec<PathBuf> = folders.keys().flat_map(|f| locked_folders(f)).collect();
    owners.sort();
    owners.dedup();
    check(!owners.iter().any(|f| disk::is_owned(f)), disk::BUSY)?;
    let locks: Vec<FolderLock> =
        owners.iter().map(|f| FolderLock::acquire(f)).collect::<Res<_>>()?;
    let maps: Vec<PathBuf> = parts
        .iter()
        .map(|p| inspect(p).map(|(_, map)| map))
        .collect::<Option<_>>()
        .ok_or(NOT_OURS)?;
    let mut freed = 0;
    for (part, map) in parts.iter().zip(&maps) {
        let size = disk::used_space(part);
        fs::remove_file(part)?;
        // Without its file the map means nothing, and the next download starts it over.
        let _ = fs::remove_file(map);
        freed += size;
    }
    drop(locks);
    // `remove_dir` only takes empty folders. `Movies` and `Series` stay.
    for (folder, root) in folders {
        let own = |f: &&Path| f.parent().is_some_and(|p| p != root) && f.starts_with(&root);
        for folder in folder.ancestors().take_while(own) {
            if fs::remove_dir(folder).is_err() {
                break;
            }
        }
    }
    Ok(freed)
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", tag = "action")]
enum Command {
    List {
        roots: Vec<PathBuf>,
        #[serde(rename = "unusedDays")]
        unused_days: u32,
    },
    Delete {
        files: Vec<PathBuf>,
    },
}

/// Handles `partials` from the app. It works with no room open.
pub fn answer(command: &Value) -> Value {
    /// A transfer that was just stopped still has to close its files.
    const CLOSING: Duration = Duration::from_secs(6);
    let result = match serde_json::from_value(command.clone()) {
        Ok(Command::List { roots, unused_days }) => {
            let age = Duration::from_secs(u64::from(unused_days) * 24 * 60 * 60);
            return json!({"found": list(&roots, age)});
        }
        Ok(Command::Delete { files }) => {
            let until = Instant::now() + CLOSING;
            loop {
                match delete(&files) {
                    Err(Fail::Message(disk::BUSY)) if Instant::now() < until => {
                        std::thread::sleep(Duration::from_millis(100));
                    }
                    result => break result,
                }
            }
        }
        Err(_) => Err(Fail::Message("Invalid command")),
    };
    match result {
        Ok(freed) => json!({"freed": freed}),
        Err(Fail::Message(disk::BUSY)) => json!({"error": "busy"}),
        Err(error) => json!({"error": error.user_text()}),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_our_own_names_count() {
        assert!(is_part_name(".0123456789ab.0.part"));
        assert!(is_part_name(".0123456789ab.32.part"));
        for name in [
            "0123456789ab.0.part",
            ".0123456789ab.part",
            ".0123456789AB.0.part",
            ".0123456789abc.0.part",
            ".0123456789ab.x.part",
            ".0123456789ab.100.part",
            ".0123456789ab.0.part.map",
            ".0123456789ab.sub.part",
            "movie.mkv.part",
            "movie.mkv",
        ] {
            assert!(!is_part_name(name), "{name}");
        }
    }
}
