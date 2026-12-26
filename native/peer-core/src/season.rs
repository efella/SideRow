//! Season manifests, and finding episodes the receiver already has.

use std::{
    collections::{HashMap, HashSet},
    fs::{self, File},
    path::{Path, PathBuf},
};

use serde::{Deserialize, Serialize};
use serde_json::Value;

use crate::{
    disk,
    error::{check, valid, Fail, Res},
    names::{self, Kind},
    storage::{self, FileEntry, Manifest, Progress, Reuse, Stop},
};

pub const MAX_EPISODES: usize = 128;
const MAX_FILES: usize = 1024;
pub const MAX_TOTAL: u64 = 512 * 1024 * 1024 * 1024;
pub const MAX_MANIFEST: usize = 12 * 1024 * 1024;

/// Only the starting episode is hashed up front. The others are listed by name and size, and
/// each one's real manifest is sent when its turn comes.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SeasonManifest {
    pub season: Vec<Manifest>,
    pub start: usize,
    #[serde(default)]
    pub incremental: u32,
    #[serde(rename = "upNext", default, skip_serializing_if = "Option::is_none")]
    pub up_next: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct Episode {
    pub name: String,
    pub hash: String,
    /// Index of the episode's video in the flat list of files.
    pub offset: usize,
}

#[derive(Debug, Clone)]
pub struct Summary {
    pub files: Vec<FileEntry>,
    pub episodes: Vec<Episode>,
    pub size: u64,
    pub video_size: u64,
    pub subs: usize,
    pub name: String,
}

#[derive(Debug, Clone, Deserialize)]
pub struct SeasonItem {
    pub paths: Vec<PathBuf>,
    #[serde(default)]
    pub names: Option<Vec<String>>,
    #[serde(default)]
    pub local: Option<Value>,
    /// The video needs work first (embedding subtitles), so ask for its path when it is due.
    #[serde(default)]
    pub lazy: Option<bool>,
}

pub fn is_quick_hash(s: &str) -> bool {
    s.len() == 64 && s.bytes().all(|b| matches!(b, b'0'..=b'9' | b'A'..=b'F'))
}

pub fn summarize(m: &SeasonManifest) -> Res<Summary> {
    valid((1..=MAX_EPISODES).contains(&m.season.len()) && m.start < m.season.len())?;
    let (mut files, mut episodes) = (Vec::new(), Vec::new());
    let (mut size, mut video_size) = (0u64, 0u64);
    for (i, entry) in m.season.iter().enumerate() {
        valid(!entry.sub_only)?;
        let listing = i != m.start;
        storage::validate(entry, listing)?;
        let video = &entry.files[0];
        valid(!listing || (video.hash.is_none() && video.chunks.is_none()))?;
        episodes.push(Episode {
            name: video.name.clone(),
            hash: video.hash().to_uppercase(),
            offset: files.len(),
        });
        video_size += video.size;
        size += entry.total();
        files.extend(entry.files.iter().cloned());
    }
    valid(files.len() <= MAX_FILES && size <= MAX_TOTAL)?;
    Ok(Summary {
        subs: files.len() - m.season.len(),
        name: episodes[m.start].name.clone(),
        files,
        episodes,
        size,
        video_size,
    })
}

pub fn prepare(
    items: &[SeasonItem],
    start: usize,
    up_next: Option<String>,
    progress: Progress,
) -> Res<(SeasonManifest, Summary, Vec<PathBuf>, Vec<u8>)> {
    valid((1..=MAX_EPISODES).contains(&items.len()) && start < items.len())?;
    let up_next = up_next.filter(|s| !s.is_empty());
    valid(
        up_next
            .as_deref()
            .is_none_or(|h| items.len() == 1 && is_quick_hash(h)),
    )?;
    let (mut season, mut paths) = (Vec::with_capacity(items.len()), Vec::new());
    for (i, item) in items.iter().enumerate() {
        valid(!item.paths.is_empty())?;
        let names = item.names.as_deref().unwrap_or_default();
        season.push(storage::prepare(&item.paths, names, i != start, progress)?);
        paths.extend(item.paths.iter().cloned());
    }
    let manifest = SeasonManifest {
        season,
        start,
        incremental: 1,
        up_next,
    };
    let summary = summarize(&manifest)?;
    let bytes = serde_json::to_vec(&manifest).expect("a manifest always serializes");
    check(
        bytes.len() <= MAX_MANIFEST,
        "Invalid transfer manifest size",
    )?;
    Ok((manifest, summary, paths, bytes))
}

fn is_ignored(name: &str) -> bool {
    let lower = name.to_lowercase();
    lower.starts_with('.')
        || lower.contains(".subbs_tmp.")
        || lower.ends_with(".subbs_bak")
        || lower == "_original_subs"
}

/// Finds files under `directory` that match `wanted` exactly. Only reads: never creates, moves or
/// takes over anything, and never follows links.
pub fn index_local(directory: &Path, wanted: &[FileEntry], stop: &Stop) -> Res<Reuse> {
    let mut found = Reuse::new();
    let mut by_size: HashMap<u64, HashSet<(Kind, String)>> = HashMap::new();
    for file in wanted {
        let key = (names::kind_of(&file.name), file.hash().to_owned());
        by_size.entry(file.size).or_default().insert(key);
    }
    if wanted.is_empty() {
        return Ok(found);
    }
    let mut stack = vec![disk::real_path(directory)?];
    while let Some(dir) = stack.pop() {
        let Ok(children) = fs::read_dir(&dir) else {
            continue;
        };
        for child in children.flatten() {
            stop.check()?;
            let name = child.file_name().to_string_lossy().into_owned();
            let Ok(kind) = child.file_type() else {
                continue;
            };
            if is_ignored(&name) || kind.is_symlink() {
                continue;
            }
            let path = child.path();
            if kind.is_dir() {
                stack.push(path);
                continue;
            }
            let media = names::video_type(&name).is_some()
                || names::is_subtitle(&name)
                || names::is_audio(&name);
            if !kind.is_file() || !media {
                continue;
            }
            match match_file(&path, &name, &mut by_size, stop) {
                Ok(Some(key)) => {
                    found.insert(key, path);
                }
                Err(Fail::Network) => return Err(Fail::Network),
                // One unreadable file must not hide the rest of the folder.
                Ok(None) | Err(_) => {}
            }
        }
    }
    Ok(found)
}

fn match_file(
    path: &Path,
    name: &str,
    by_size: &mut HashMap<u64, HashSet<(Kind, String)>>,
    stop: &Stop,
) -> Res<Option<(Kind, String)>> {
    let size = fs::symlink_metadata(path)?.len();
    let Some(wanted) = by_size.get_mut(&size).filter(|w| !w.is_empty()) else {
        return Ok(None);
    };
    let file = File::open(path)?;
    if disk::info_of(&file)?.links != 1 || !disk::is_real(path)? {
        return Ok(None);
    }
    let key = (names::kind_of(name), storage::hash_file(&file, size, stop)?);
    Ok(wanted.take(&key))
}
