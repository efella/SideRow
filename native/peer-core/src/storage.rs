//! Manifests, hashing and the resumable, verified file store behind every download.

use std::{
    collections::{HashMap, HashSet},
    fs::{self, File},
    path::{Path, PathBuf},
    sync::{
        atomic::{AtomicBool, AtomicU8, Ordering::SeqCst},
        Arc, Mutex, MutexGuard, PoisonError,
    },
    time::UNIX_EPOCH,
};

use serde::{Deserialize, Serialize};
use serde_json::Value;
use sha2::{Digest, Sha256};
use unicode_normalization::UnicodeNormalization;

use crate::{
    code::is_hex,
    disk::{self, FolderLock, Info},
    error::{check, valid, Fail, Problem, Res, BAD_METADATA},
    index::Gap,
    names::{self, Kind, PlanOptions},
};

pub const CHUNK: u64 = 4 * 1024 * 1024;
pub const MAX_SUBTITLE_SHARE: u64 = 25 * 1024 * 1024;
pub const MARKER_FILE: &str = ".siderow-library.json";
const MARKER_CONTENT: &[u8] = b"{\"app\":\"SideRow\",\"version\":1}\n";
const GIB: u64 = 1024 * 1024 * 1024;
/// A file on a FAT drive has to be smaller than this.
const FAT_LIMIT: u64 = 4 * GIB;
const MIB: u64 = 1024 * 1024;

/// Set when the transfer that a long file operation belongs to has been stopped.
#[derive(Debug, Clone, Default)]
pub struct Stop(Arc<AtomicBool>);

impl Stop {
    pub fn set(&self) {
        self.0.store(true, SeqCst);
    }
    pub fn is_set(&self) -> bool {
        self.0.load(SeqCst)
    }
    pub fn check(&self) -> Res<()> {
        crate::error::ensure(!self.is_set(), Fail::Network)
    }
}

/// Field order is part of the format: a transfer's ID is the hash of these exact bytes.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct FileEntry {
    pub name: String,
    pub size: u64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub hash: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub chunks: Option<Vec<String>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub modified: Option<Value>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct Manifest {
    #[serde(rename = "subOnly", default, skip_serializing_if = "std::ops::Not::not")]
    pub sub_only: bool,
    pub files: Vec<FileEntry>,
}

impl FileEntry {
    pub fn hash(&self) -> &str {
        self.hash.as_deref().unwrap_or_default()
    }
    pub fn chunks(&self) -> &[String] {
        self.chunks.as_deref().unwrap_or_default()
    }
    pub fn chunk_size(&self, i: usize) -> u64 {
        CHUNK.min(self.size.saturating_sub(i as u64 * CHUNK))
    }
    fn is_complete(&self, max: u64) -> bool {
        let digest = |s: &String| is_hex(s, 64);
        self.size > 0
            && self.size <= max
            && self.hash.as_ref().is_some_and(digest)
            && self.chunks().len() as u64 == self.size.div_ceil(CHUNK)
            && self.chunks().iter().all(digest)
    }
}

impl Manifest {
    pub fn total(&self) -> u64 {
        self.files.iter().map(|f| f.size).sum()
    }
    pub fn bytes(&self) -> Vec<u8> {
        serde_json::to_vec(self).expect("a manifest always serializes")
    }
}

fn max_size(name: &str, companion: bool) -> u64 {
    if !companion {
        64 * GIB
    } else if names::is_audio(name) {
        2 * GIB
    } else {
        16 * MIB
    }
}

/// `listing` marks a season entry whose video is only named so far, not hashed.
pub fn validate(m: &Manifest, listing: bool) -> Res<()> {
    if m.sub_only {
        let [file] = m.files.as_slice() else {
            return Err(BAD_METADATA);
        };
        names::check_subtitle_name(&file.name)?;
        return valid(file.is_complete(MAX_SUBTITLE_SHARE));
    }
    valid((1..=33).contains(&m.files.len()))?;
    let mut seen = HashSet::new();
    for (i, file) in m.files.iter().enumerate() {
        names::check_name(&file.name, i > 0)?;
        check(seen.insert(file.name.to_uppercase()), "Duplicate filenames")?;
        valid(if listing && i == 0 {
            file.size > 0 && file.size <= 64 * GIB
        } else {
            file.is_complete(max_size(&file.name, i > 0))
        })?;
    }
    Ok(())
}

/// Subtitles first, then the video from start to end. `index.rs` picks what has to come earlier.
pub fn order(m: &Manifest) -> Vec<(usize, usize)> {
    let mut result = Vec::new();
    for (f, file) in m.files.iter().enumerate().skip(1) {
        result.extend((0..file.chunks().len()).map(|i| (f, i)));
    }
    result.extend((0..m.files[0].chunks().len()).map(|i| (0, i)));
    result
}

const CHANGED: &str = "Source changed";

/// Says which file could not be read and why. Other errors stay as they are.
fn name_source(path: &Path, name: &str, error: Fail) -> Fail {
    let folder_there = || path.parent().is_some_and(Path::is_dir);
    let problem = match error {
        Fail::Message(CHANGED | disk::TRUNCATED) => Problem::Changed,
        Fail::Io(_) if !folder_there() => Problem::Disconnected,
        Fail::Io("ENOENT") => Problem::Missing,
        Fail::Io(_) => Problem::Unreadable,
        other => return other,
    };
    Fail::Source { problem, file: name.to_owned() }
}

pub type Progress<'a> = &'a dyn Fn(u64, u64) -> Res<()>;

/// Hashes a source file and fails if it changes meanwhile.
fn hash_source(path: &Path, name: String, max: u64, progress: Progress) -> Res<FileEntry> {
    hash_whole(path, &name, max, progress).map_err(|e| name_source(path, &name, e))
}

fn hash_whole(path: &Path, name: &str, max: u64, progress: Progress) -> Res<FileEntry> {
    let same_ext = names::split_ext(&path.to_string_lossy()).1.to_lowercase()
        == names::split_ext(name).1.to_lowercase();
    check(same_ext, "Unsupported file extension")?;
    let file = File::open(path)?;
    let before = file.metadata()?;
    let size = before.len();
    check(size > 0 && size <= max, "Unsupported file size")?;
    let mut whole = Sha256::new();
    let mut chunks = Vec::with_capacity(size.div_ceil(CHUNK) as usize);
    let mut at = 0;
    while at < size {
        progress(at, size)?;
        let data = disk::read_at(&file, at, CHUNK.min(size - at) as usize)?;
        whole.update(&data);
        chunks.push(disk::sha_hex(&data));
        at += CHUNK;
    }
    let after = file.metadata()?;
    let unchanged = after.len() == size && after.modified().ok() == before.modified().ok();
    check(unchanged, CHANGED)?;
    Ok(FileEntry {
        name: name.to_owned(),
        size,
        hash: Some(hex::encode(whole.finalize())),
        chunks: Some(chunks),
        modified: None,
    })
}

fn share_name(path: &Path, given: Option<&String>) -> String {
    match given {
        Some(name) => name.nfc().collect(),
        None => path.file_name().unwrap_or_default().to_string_lossy().nfc().collect(),
    }
}

pub fn prepare(
    paths: &[PathBuf],
    names: &[String],
    listing: bool,
    progress: Progress,
) -> Res<Manifest> {
    valid((1..=33).contains(&paths.len()))?;
    let mut files = Vec::with_capacity(paths.len());
    for (i, path) in paths.iter().enumerate() {
        let name = share_name(path, names.get(i));
        names::check_name(&name, i > 0)?;
        if listing && i == 0 {
            let meta = fs::metadata(path).map_err(|e| name_source(path, &name, e.into()))?;
            valid(meta.is_file() && names::video_type(&path.to_string_lossy()).is_some())?;
            let modified = meta
                .modified()
                .ok()
                .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
                .map(|t| Value::from(t.as_millis() as u64));
            files.push(FileEntry { name, size: meta.len(), hash: None, chunks: None, modified });
        } else {
            let max = max_size(&name, i > 0);
            files.push(hash_source(path, name, max, progress)?);
        }
    }
    let manifest = Manifest { sub_only: false, files };
    validate(&manifest, listing)?;
    Ok(manifest)
}

pub fn prepare_subtitle(path: &Path, name: Option<&String>, progress: Progress) -> Res<Manifest> {
    let name = share_name(path, name);
    names::check_subtitle_name(&name)?;
    let manifest = Manifest {
        sub_only: true,
        files: vec![hash_source(path, name, MAX_SUBTITLE_SHARE, progress)?],
    };
    validate(&manifest, false)?;
    Ok(manifest)
}

/// Reads one chunk of a file being uploaded, refusing it if the source no longer matches.
pub fn read_source_chunk(path: &Path, file: &FileEntry, i: usize) -> Res<Vec<u8>> {
    let read = || {
        let handle = File::open(path)?;
        check(handle.metadata()?.len() == file.size, CHANGED)?;
        let data = disk::read_at(&handle, i as u64 * CHUNK, file.chunk_size(i) as usize)?;
        check(disk::sha_hex(&data) == file.chunks()[i], CHANGED)?;
        Ok(data)
    };
    read().map_err(|e| name_source(path, &file.name, e))
}

pub fn hash_file(file: &File, size: u64, stop: &Stop) -> Res<String> {
    let mut hash = Sha256::new();
    let mut at = 0;
    while at < size {
        stop.check()?;
        hash.update(disk::read_at(file, at, CHUNK.min(size - at) as usize)?);
        at += CHUNK;
    }
    Ok(hex::encode(hash.finalize()))
}

fn has_content(path: &Path, file: &FileEntry, stop: &Stop) -> Res<bool> {
    match disk::info(path)? {
        Some(found) if found.is_file && found.size == file.size => {}
        _ => return Ok(false),
    }
    let Ok(handle) = File::open(path) else {
        return Ok(false);
    };
    match hash_file(&handle, file.size, stop) {
        Ok(hash) => Ok(hash == file.hash()),
        Err(Fail::Network) => Err(Fail::Network),
        Err(_) => Ok(false),
    }
}

pub fn is_marked(dir: &Path) -> bool {
    let path = dir.join(MARKER_FILE);
    matches!(disk::info(&path), Ok(Some(found)) if found.is_file && found.size <= 4096)
        && fs::read(&path)
            .ok()
            .and_then(|raw| serde_json::from_slice::<Value>(&raw).ok())
            .is_some_and(|v| v["app"] == "SideRow")
}

/// Finds or creates the SideRow folder inside the one the user chose, never adopting a folder
/// that merely has the same name.
pub fn managed_root(chosen: &Path) -> Res<PathBuf> {
    const UNSAFE: &str = "Unsafe destination folder";
    let base = disk::real_path(chosen)?;
    if is_marked(&base) {
        return Ok(base);
    }
    let names = ["SideRow".to_owned(), "SideRow-Downloads".to_owned()]
        .into_iter()
        .chain((2..=99).map(|n| format!("SideRow-{n}")));
    for name in names {
        let candidate = base.join(name);
        if disk::info(&candidate)?.is_none() && disk::create_dir(&candidate)? {
            check(disk::is_real(&candidate)?, UNSAFE)?;
            if let Err(error) = disk::create_exclusive(&candidate.join(MARKER_FILE), MARKER_CONTENT)
            {
                check(is_marked(&candidate), "Destination folder already exists").map_err(|e| {
                    if error.kind() == std::io::ErrorKind::AlreadyExists {
                        e
                    } else {
                        error.into()
                    }
                })?;
            }
            return Ok(candidate);
        }
        if disk::info(&candidate)?.is_some_and(|i| i.is_dir) && is_marked(&candidate) {
            check(disk::is_real(&candidate)?, UNSAFE)?;
            return Ok(candidate);
        }
    }
    Err(Fail::Message("Could not create a SideRow download folder"))
}

fn ensure_folder(base: &Path, segments: &[String]) -> Res<PathBuf> {
    let mut current = base.to_owned();
    for segment in segments {
        current.push(segment);
        disk::create_dir(&current)?;
        let is_dir = disk::info(&current)?.is_some_and(|i| i.is_dir);
        check(is_dir && disk::is_real(&current)?, "Unsafe destination folder")?;
    }
    Ok(current)
}

fn require_space(folder: &Path, bytes: u64) -> Res<()> {
    check(fs4::available_space(folder)? >= bytes, "Insufficient disk space")
}

fn fits(size: u64, is_fat: Option<bool>) -> Res<()> {
    check(
        size < FAT_LIMIT || is_fat != Some(true),
        "This drive is formatted as FAT32, which can't hold files of 4 GiB or more",
    )
}

/// Fails when a file is too large for the drive. A drive that can't be identified passes.
pub fn require_fit(folder: &Path, size: u64) -> Res<()> {
    fits(size, if size < FAT_LIMIT { None } else { disk::is_fat(folder) })
}

/// Local copies found before a download, by kind and hash, so they are not fetched again.
pub type Reuse = HashMap<(Kind, String), PathBuf>;

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct Created {
    pub path: PathBuf,
    pub hash: String,
    pub size: u64,
}

struct Handles {
    data: Option<File>,
    journal: Option<File>,
    verified: bool,
}

/// One file of a download. Chunks land in a hidden `.part` file and are marked in a journal only
/// after the data is on disk, so a crash loses at most the chunk being written.
struct Entry {
    file: FileEntry,
    dest: PathBuf,
    dir: PathBuf,
    part: PathBuf,
    journal: PathBuf,
    present: Vec<AtomicU8>,
    done: AtomicBool,
    owned: AtomicBool,
    handles: Mutex<Handles>,
}

impl Entry {
    fn open(
        file: &FileEntry,
        dest: PathBuf,
        dir: PathBuf,
        part: PathBuf,
        existing: Option<Info>,
        stop: &Stop,
    ) -> Res<(Self, u64)> {
        check(
            existing.is_none_or(|e| e.is_file && e.size == file.size && e.links == 1),
            "Destination already exists",
        )?;
        let done = existing.is_some();
        let count = file.chunks().len();
        let mut present = vec![done as u8; count];
        let mut journal_path = part.clone().into_os_string();
        journal_path.push(".map");
        let journal_path = PathBuf::from(journal_path);
        let data = if done { File::open(&dest)? } else { disk::open_private(&part)? };
        let size = data.metadata()?.len();
        check(size <= file.size, "Unexpected partial file size")?;
        let mut journal = None;
        if !done {
            disk::set_sparse(&data, true);
            let handle = disk::open_private(&journal_path)?;
            let known = handle.metadata()?.len().min(count as u64) as usize;
            present[..known].copy_from_slice(&disk::read_at(&handle, 0, known)?);
            journal = Some(handle);
        }
        let mut missing = 0;
        for (i, mark) in present.iter_mut().enumerate() {
            stop.check()?;
            let (at, length) = (i as u64 * CHUNK, file.chunk_size(i));
            let good = *mark == 1
                && size >= at + length
                && disk::sha_hex(&disk::read_at(&data, at, length as usize)?) == file.chunks()[i];
            if !good {
                check(!done, "Existing completed file differs")?;
                *mark = 0;
                missing += length;
            }
        }
        Ok((
            Self {
                file: file.clone(),
                dest,
                dir,
                part,
                journal: journal_path,
                present: present.into_iter().map(AtomicU8::new).collect(),
                done: AtomicBool::new(done),
                owned: AtomicBool::new(false),
                handles: Mutex::new(Handles { data: Some(data), journal, verified: false }),
            },
            missing,
        ))
    }

    fn handles(&self) -> MutexGuard<'_, Handles> {
        self.handles.lock().unwrap_or_else(PoisonError::into_inner)
    }

    fn has(&self, i: usize) -> bool {
        self.present.get(i).is_some_and(|p| p.load(SeqCst) == 1)
    }

    fn put(&self, i: usize, data: &[u8]) -> Res<()> {
        const BAD: &str = "Chunk verification failed";
        let expected = self.file.chunks().get(i).ok_or(Fail::Message(BAD))?;
        check(
            !self.done.load(SeqCst)
                && data.len() as u64 == self.file.chunk_size(i)
                && disk::sha_hex(data) == *expected,
            BAD,
        )?;
        if self.has(i) {
            return Ok(());
        }
        let handles = self.handles();
        let (Some(file), Some(journal)) = (&handles.data, &handles.journal) else {
            return Err(Fail::Network);
        };
        disk::write_at(file, i as u64 * CHUNK, data)?;
        file.sync_data()?;
        disk::write_at(journal, i as u64, &[1])?;
        journal.sync_data()?;
        self.present[i].store(1, SeqCst);
        Ok(())
    }

    fn verify(&self, stop: &Stop) -> Res<()> {
        check((0..self.present.len()).all(|i| self.has(i)), "Missing chunks")?;
        let mut handles = self.handles();
        if !handles.verified {
            let file = handles.data.as_ref().ok_or(Fail::Network)?;
            let actual = hash_file(file, self.file.size, stop)?;
            check(actual == self.file.hash(), "Final file verification failed")?;
            handles.verified = true;
        }
        Ok(())
    }

    fn publish(&self, stop: &Stop) -> Res<()> {
        if self.done.load(SeqCst) {
            return Ok(());
        }
        // Every chunk is there, so the finished file is an ordinary one again.
        if let Some(data) = &self.handles().data {
            disk::set_sparse(data, false);
        }
        self.close();
        stop.check()?;
        let still_ours = disk::info(&self.part)?.is_some_and(|i| i.is_file);
        check(still_ours && disk::is_real(&self.dir)?, "Unsafe destination folder")?;
        disk::publish(&self.part, &self.dest)?;
        self.done.store(true, SeqCst);
        self.owned.store(true, SeqCst);
        let _ = fs::remove_file(&self.journal);
        Ok(())
    }

    fn close(&self) {
        let mut handles = self.handles();
        handles.data = None;
        handles.journal = None;
    }

    fn created(&self) -> Option<Created> {
        self.owned.load(SeqCst).then(|| Created {
            path: self.dest.clone(),
            hash: self.file.hash().to_owned(),
            size: self.file.size,
        })
    }
}

/// An open download. Shared with the Early Start server, which only reads verified chunks.
pub struct Store {
    /// `None` stands for a season video that is listed but has no hash yet.
    entries: Vec<Option<Entry>>,
    folder: PathBuf,
    lock: Mutex<Option<FolderLock>>,
}

pub struct StoreOptions<'a> {
    pub reuse: &'a Reuse,
    pub listing: bool,
    pub plan: PlanOptions,
}

/// Picks `Name.mkv`, or `Name_2.mkv` and so on when a different file already has the name.
fn choose_plan(
    root: &Path,
    m: &Manifest,
    options: &StoreOptions,
    stop: &Stop,
) -> Res<names::TargetPlan> {
    let video = &m.files[0];
    let name = options.plan.video_name.as_deref().unwrap_or(&video.name);
    let companions: Vec<&str> = m.files[1..].iter().map(|f| f.name.as_str()).collect();
    let plan = |copy| names::plan_targets(root, name, &companions, &options.plan, copy);
    let first = plan(None);
    let reused = (Kind::Video, video.hash().to_owned());
    if options.listing || options.reuse.contains_key(&reused) {
        return Ok(first);
    }
    for attempt in 1..=99u32 {
        let candidate = plan((attempt > 1).then_some(attempt));
        let Some(found) = disk::info(&candidate.video_dest)? else {
            return Ok(candidate);
        };
        if found.is_file && found.links == 1 && has_content(&candidate.video_dest, video, stop)? {
            return Ok(candidate);
        }
        // A crash can leave the finished file still linked to its working name.
        if found.is_file && found.links == 2 {
            let part = part_path(&candidate.folder, video, "0");
            if disk::info(&part)?.is_some_and(|p| p.id == found.id) {
                return Ok(candidate);
            }
        }
    }
    Ok(first)
}

fn part_path(dir: &Path, file: &FileEntry, tag: &str) -> PathBuf {
    dir.join(format!(".{}.{tag}.part", &file.hash()[..12]))
}

fn choose_companion(dest: &Path, file: &FileEntry, stop: &Stop) -> Res<PathBuf> {
    if disk::info(dest)?.is_none() || has_content(dest, file, stop)? {
        return Ok(dest.to_owned());
    }
    let name = dest.file_name().unwrap_or_default().to_string_lossy();
    let (stem, ext) = names::split_ext(&name);
    for n in 2..=99 {
        let other = dest.with_file_name(format!("{stem}.{n}{ext}"));
        if disk::info(&other)?.is_none() || has_content(&other, file, stop)? {
            return Ok(other);
        }
    }
    Ok(dest.to_owned())
}

/// Finishes the last step of a publish that a crash interrupted.
fn recover_link(dest: &Path, part: &Path) -> Res<Option<Info>> {
    let mut found = disk::info(dest)?;
    if let Some(done) = found.as_mut().filter(|d| d.is_file && d.links == 2) {
        if disk::info(part)?.is_some_and(|p| p.id == done.id) {
            fs::remove_file(part)?;
            done.links = 1;
        }
    }
    Ok(found)
}

impl Store {
    pub fn open(directory: &Path, m: &Manifest, options: &StoreOptions, stop: &Stop) -> Res<Self> {
        validate(m, options.listing)?;
        let root = managed_root(directory)?;
        let plan = choose_plan(&root, m, options, stop)?;
        let folder = ensure_folder(&root, &plan.segments)?;
        if plan.companions.iter().any(|c| c.audio) {
            ensure_folder(&folder, &["Audio".to_owned()])?;
        }
        let lock = FolderLock::acquire(&folder)?;
        let mut entries = Vec::with_capacity(m.files.len());
        let mut remaining = 0;
        for (f, file) in m.files.iter().enumerate() {
            if options.listing && f == 0 {
                entries.push(None);
                continue;
            }
            let (planned, dir, kind) = match f {
                0 => (plan.video_dest.clone(), folder.clone(), Kind::Video),
                _ => {
                    let c = &plan.companions[f - 1];
                    let kind = if c.audio { Kind::Audio } else { Kind::Subtitle };
                    (c.dest.clone(), c.dir.clone(), kind)
                }
            };
            let reused = options.reuse.get(&(kind, file.hash().to_owned()));
            let local = if f > 0 && reused.is_none() {
                choose_companion(&planned, file, stop)?
            } else {
                planned
            };
            let part = part_path(&dir, file, &f.to_string());
            let dest = match reused {
                Some(path) if disk::info(&local)?.is_none() => path.clone(),
                _ => local.clone(),
            };
            let existing = recover_link(&dest, &part)?;
            if dest != local {
                let safe = existing.is_some_and(|e| e.is_file && e.links == 1);
                check(safe && disk::is_real(&dest)?, "Unsafe reused file")?;
            }
            if existing.is_none() {
                require_fit(&folder, file.size)?;
            }
            let (entry, missing) = Entry::open(file, dest, dir, part, existing, stop)?;
            remaining += missing;
            entries.push(Some(entry));
        }
        require_space(&folder, remaining + 16 * MIB)?;
        Ok(Self { entries, folder, lock: Mutex::new(Some(lock)) })
    }

    /// Opens a store for one shared subtitle, saved directly in `directory`.
    pub fn open_subtitle(directory: &Path, m: &Manifest, stop: &Stop) -> Res<Self> {
        valid(m.sub_only)?;
        validate(m, false)?;
        let file = &m.files[0];
        fs::create_dir_all(directory)?;
        let is_dir = disk::info(directory)?.is_some_and(|i| i.is_dir);
        check(is_dir, "Unsafe destination folder")?;
        let base = disk::real_path(directory)?;
        let (stem, ext) = names::split_ext(&file.name);
        let mut dest = base.join(format!("{stem}.{}{ext}", &file.hash()[..8]));
        for n in 1..99 {
            let candidate = match n {
                1 => base.join(&file.name),
                n => base.join(format!("{stem}.{n}{ext}")),
            };
            let reusable = match disk::info(&candidate)? {
                None => true,
                Some(e) => e.is_file && e.links == 1 && has_content(&candidate, file, stop)?,
            };
            if reusable {
                dest = candidate;
                break;
            }
        }
        let existing = disk::info(&dest)?;
        let part = part_path(&base, file, "sub");
        let (entry, missing) = Entry::open(file, dest, base.clone(), part, existing, stop)?;
        require_space(&base, missing + MIB)?;
        Ok(Self { entries: vec![Some(entry)], folder: base, lock: Mutex::new(None) })
    }

    fn entry(&self, f: usize) -> Res<&Entry> {
        self.entries
            .get(f)
            .and_then(Option::as_ref)
            .ok_or(Fail::Message("Chunk verification failed"))
    }

    pub fn folder(&self) -> &Path {
        &self.folder
    }

    pub fn has(&self, f: usize, i: usize) -> bool {
        self.entry(f).is_ok_and(|e| e.has(i))
    }

    /// The unfinished files of this download.
    pub fn parts(&self) -> Vec<PathBuf> {
        let open = self.entries.iter().flatten().filter(|e| !e.done.load(SeqCst));
        open.map(|e| e.part.clone()).collect()
    }

    /// Reads bytes of the video whose chunks are here.
    pub fn peek(&self, at: u64, length: usize) -> Result<Vec<u8>, Gap> {
        let entry = self.entry(0).map_err(|_| Gap::Unreadable)?;
        let end = at.checked_add(length as u64).filter(|end| length > 0 && *end <= entry.file.size);
        let end = end.ok_or(Gap::Unreadable)?;
        let mut chunks = (at / CHUNK) as usize..=((end - 1) / CHUNK) as usize;
        if let Some(missing) = chunks.find(|i| !entry.has(*i)) {
            return Err(Gap::Chunk(missing));
        }
        let handles = entry.handles();
        let file = handles.data.as_ref().ok_or(Gap::Unreadable)?;
        disk::read_at(file, at, length).map_err(|_| Gap::Unreadable)
    }

    pub fn put(&self, f: usize, i: usize, data: &[u8]) -> Res<()> {
        self.entry(f)?.put(i, data)
    }

    /// Verifies whole files and gives them their final names. With `companions_only`, publishes
    /// just the subtitles and audio so Early Start can use them.
    pub fn finish(&self, companions_only: bool, stop: &Stop) -> Res<Vec<PathBuf>> {
        let selected: Vec<&Entry> =
            self.entries[companions_only as usize..].iter().flatten().collect();
        for entry in &selected {
            entry.verify(stop)?;
        }
        for entry in &selected {
            entry.publish(stop)?;
        }
        Ok(selected.iter().map(|e| e.dest.clone()).collect())
    }

    /// Files this download wrote, as opposed to copies that were already there.
    pub fn created(&self) -> Vec<Created> {
        self.entries.iter().flatten().filter_map(Entry::created).collect()
    }

    /// Reads a verified video chunk through its own handle, so it keeps working while the
    /// download finishes and after the store is closed.
    pub fn read_video(&self, i: usize) -> Res<Vec<u8>> {
        let entry = self.entry(0)?;
        check(entry.has(i), "Missing movie data")?;
        let file = if entry.done.load(SeqCst) {
            File::open(&entry.dest)?
        } else {
            File::open(&entry.part).or_else(|_| File::open(&entry.dest))?
        };
        disk::read_at(&file, i as u64 * CHUNK, entry.file.chunk_size(i) as usize)
    }

    pub fn close(&self) {
        for entry in self.entries.iter().flatten() {
            entry.close();
        }
        drop(self.lock.lock().unwrap_or_else(PoisonError::into_inner).take());
    }
}

impl Drop for Store {
    fn drop(&mut self) {
        self.close();
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_a_known_fat_drive_refuses_a_large_file() {
        assert!(fits(4 * GIB, Some(true)).is_err());
        assert!(fits(4 * GIB - 1, Some(true)).is_ok());
        assert!(fits(60 * GIB, Some(false)).is_ok());
        assert!(fits(60 * GIB, None).is_ok(), "an unknown drive gets the benefit of the doubt");
    }
}
