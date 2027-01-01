//! Small, link-aware file helpers. Downloads must never follow a link out of the chosen folder
//! or replace a file SideRow did not create.

use std::{
    collections::HashSet,
    fs::{self, File, OpenOptions},
    io,
    path::{Path, PathBuf},
    sync::{LazyLock, Mutex, PoisonError},
};

use sha2::{Digest, Sha256};

use crate::error::{check, Fail, Res};

pub fn sha_hex(bytes: &[u8]) -> String {
    hex::encode(Sha256::digest(bytes))
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct FileId {
    volume: u64,
    index: u64,
}

#[derive(Debug, Clone, Copy)]
pub struct Info {
    pub is_file: bool,
    pub is_dir: bool,
    pub size: u64,
    pub links: u64,
    pub id: FileId,
}

#[cfg(windows)]
pub fn info_of(file: &File) -> io::Result<Info> {
    let meta = file.metadata()?;
    let details = winapi_util::file::information(file)?;
    Ok(Info {
        is_file: meta.is_file(),
        is_dir: meta.is_dir(),
        size: meta.len(),
        links: details.number_of_links(),
        id: FileId { volume: details.volume_serial_number(), index: details.file_index() },
    })
}

#[cfg(unix)]
fn unix_info(meta: &fs::Metadata) -> Info {
    use std::os::unix::fs::MetadataExt;
    Info {
        is_file: meta.is_file(),
        is_dir: meta.is_dir(),
        size: meta.len(),
        links: meta.nlink(),
        id: FileId { volume: meta.dev(), index: meta.ino() },
    }
}

#[cfg(unix)]
pub fn info_of(file: &File) -> io::Result<Info> {
    file.metadata().map(|m| unix_info(&m))
}

/// `Ok(None)` when nothing is there. Links (including Windows junctions) are refused.
pub fn info(path: &Path) -> Res<Option<Info>> {
    let meta = match fs::symlink_metadata(path) {
        Ok(meta) => meta,
        Err(e) if e.kind() == io::ErrorKind::NotFound => return Ok(None),
        Err(e) => return Err(e.into()),
    };
    check(!meta.file_type().is_symlink(), "Unsafe link in destination")?;
    #[cfg(unix)]
    return Ok(Some(unix_info(&meta)));
    #[cfg(windows)]
    {
        if meta.is_dir() {
            return Ok(Some(Info {
                is_file: false,
                is_dir: true,
                size: 0,
                links: 1,
                id: FileId { volume: 0, index: 0 },
            }));
        }
        Ok(Some(info_of(&File::open(path)?)?))
    }
}

pub fn real_path(path: &Path) -> Res<PathBuf> {
    Ok(dunce::canonicalize(path)?)
}

/// True when `path` resolves to itself, so no parent folder redirects elsewhere. Windows and macOS
/// volumes ignore case, so an existing folder spelled differently is still the same folder.
pub fn is_real(path: &Path) -> Res<bool> {
    let real = real_path(path)?;
    Ok(real == path
        || (cfg!(any(windows, target_os = "macos"))
            && real.to_string_lossy().to_lowercase() == path.to_string_lossy().to_lowercase()))
}

pub const TRUNCATED: &str = "File changed or truncated";

pub fn read_at(file: &File, position: u64, size: usize) -> Res<Vec<u8>> {
    let mut buf = vec![0u8; size];
    let mut done = 0;
    while done < size {
        let at = position + done as u64;
        #[cfg(windows)]
        let read = std::os::windows::fs::FileExt::seek_read(file, &mut buf[done..], at)?;
        #[cfg(unix)]
        let read = std::os::unix::fs::FileExt::read_at(file, &mut buf[done..], at)?;
        check(read > 0, TRUNCATED)?;
        done += read;
    }
    Ok(buf)
}

pub fn write_at(file: &File, position: u64, data: &[u8]) -> Res<()> {
    let mut done = 0;
    while done < data.len() {
        let at = position + done as u64;
        #[cfg(windows)]
        let wrote = std::os::windows::fs::FileExt::seek_write(file, &data[done..], at)?;
        #[cfg(unix)]
        let wrote = std::os::unix::fs::FileExt::write_at(file, &data[done..], at)?;
        check(wrote > 0, "Disk write failed")?;
        done += wrote;
    }
    Ok(())
}

fn new_options() -> OpenOptions {
    let mut options = OpenOptions::new();
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        options.mode(0o600).custom_flags(libc::O_NOFOLLOW);
    }
    options.write(true);
    options
}

/// Creates a file that must not exist yet.
pub fn create_exclusive(path: &Path, content: &[u8]) -> io::Result<()> {
    use io::Write;
    new_options().create_new(true).open(path)?.write_all(content)
}

/// Opens a working file for reading and writing, checking it is ours alone.
pub fn open_private(path: &Path) -> Res<File> {
    let previous = info(path)?;
    check(previous.is_none_or(|p| p.is_file && p.links == 1), "Unsafe destination file")?;
    let file = new_options().read(true).create_new(previous.is_none()).open(path)?;
    let actual = info_of(&file)?;
    check(actual.links == 1 && previous.is_none_or(|p| p.id == actual.id), "Destination changed")?;
    Ok(file)
}

pub fn create_dir(path: &Path) -> Res<bool> {
    #[cfg(unix)]
    let created =
        std::os::unix::fs::DirBuilderExt::mode(&mut fs::DirBuilder::new(), 0o700).create(path);
    #[cfg(not(unix))]
    let created = fs::create_dir(path);
    match created {
        Ok(()) => Ok(true),
        Err(e) if e.kind() == io::ErrorKind::AlreadyExists => Ok(false),
        Err(e) => Err(e.into()),
    }
}

/// Gives a finished file its real name without ever replacing an existing one.
pub fn publish(part: &Path, dest: &Path) -> Res<()> {
    if let Err(error) = fs::hard_link(part, dest) {
        if error.kind() == io::ErrorKind::AlreadyExists {
            return Err(error.into());
        }
        // Some file systems (exFAT, many network shares) have no hard links.
        let mut source = File::open(part)?;
        let mut target = new_options().create_new(true).open(dest)?;
        let copied = io::copy(&mut source, &mut target).and_then(|_| target.sync_all());
        if let Err(error) = copied {
            drop(target);
            let _ = fs::remove_file(dest);
            return Err(error.into());
        }
    }
    fs::remove_file(part)?;
    Ok(())
}

#[cfg(windows)]
fn wide(path: &Path) -> Vec<u16> {
    std::os::windows::ffi::OsStrExt::encode_wide(path.as_os_str()).chain([0]).collect()
}

/// Lets a file have gaps that take no space. Without this, Windows fills everything before a
/// chunk near the end of a new file with zeros, which can take minutes on a hard disk.
///
/// Only Windows needs it. FAT32 and exFAT drives and some network shares can't do it, and the
/// download works there without it, so a failure is not an error.
pub fn set_sparse(file: &File, sparse: bool) {
    #[cfg(windows)]
    {
        use std::os::windows::io::AsRawHandle;
        use windows_sys::Win32::System::{Ioctl::FSCTL_SET_SPARSE, IO::DeviceIoControl};
        let (flag, mut returned) = (sparse as u8, 0);
        // SAFETY: the handle is open for the whole call, and both pointers are to live locals.
        unsafe {
            DeviceIoControl(
                file.as_raw_handle(),
                FSCTL_SET_SPARSE,
                std::ptr::from_ref(&flag).cast(),
                1,
                std::ptr::null_mut(),
                0,
                &mut returned,
                std::ptr::null_mut(),
            );
        }
    }
    #[cfg(unix)]
    let _ = (file, sparse);
}

/// The space a file takes on its drive, which is less than its size when it has gaps.
pub fn used_space(path: &Path) -> u64 {
    #[cfg(windows)]
    {
        use windows_sys::Win32::Storage::FileSystem::{GetCompressedFileSizeW, INVALID_FILE_SIZE};
        let mut high = 0;
        // SAFETY: the path ends with a zero and outlives the call, like `high`.
        let low = unsafe { GetCompressedFileSizeW(wide(path).as_ptr(), &mut high) };
        if low != INVALID_FILE_SIZE {
            return u64::from(high) << 32 | u64::from(low);
        }
        fs::metadata(path).map_or(0, |m| m.len())
    }
    #[cfg(unix)]
    fs::metadata(path).map_or(0, |m| std::os::unix::fs::MetadataExt::blocks(&m) * 512)
}

/// Whether a folder is on a FAT drive, which can't hold files of 4 GiB. `None` if unknown.
#[cfg(windows)]
pub fn is_fat(folder: &Path) -> Option<bool> {
    use windows_sys::Win32::Storage::FileSystem::{GetVolumeInformationW, GetVolumePathNameW};
    let mut volume = vec![0u16; 32_768];
    let mut name = [0u16; 64];
    // SAFETY: each buffer is passed with its own length, and Windows allows null for the rest.
    let known = unsafe {
        GetVolumePathNameW(wide(folder).as_ptr(), volume.as_mut_ptr(), volume.len() as u32) != 0
            && GetVolumeInformationW(
                volume.as_ptr(),
                std::ptr::null_mut(),
                0,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                name.as_mut_ptr(),
                name.len() as u32,
            ) != 0
    };
    let end = name.iter().position(|c| *c == 0)?;
    let name = String::from_utf16_lossy(&name[..end]).to_uppercase();
    (known && !name.is_empty())
        .then(|| matches!(name.as_str(), "FAT" | "FAT12" | "FAT16" | "FAT32"))
}

#[cfg(any(target_os = "linux", target_os = "macos"))]
pub fn is_fat(folder: &Path) -> Option<bool> {
    let path = std::ffi::CString::new(folder.as_os_str().as_encoded_bytes()).ok()?;
    // SAFETY: all zeros is a valid `statfs`.
    let mut found: libc::statfs = unsafe { std::mem::zeroed() };
    // SAFETY: the path ends with a zero, and both pointers outlive the call.
    if unsafe { libc::statfs(path.as_ptr(), &mut found) } != 0 {
        return None;
    }
    #[cfg(target_os = "linux")]
    return Some(found.f_type as u64 == 0x4d44);
    #[cfg(target_os = "macos")]
    {
        let name: Vec<u8> =
            found.f_fstypename.iter().take_while(|c| **c != 0).map(|c| *c as u8).collect();
        Some(name == b"msdos")
    }
}

#[cfg(not(any(windows, target_os = "linux", target_os = "macos")))]
pub fn is_fat(_: &Path) -> Option<bool> {
    None
}

static OPEN_FOLDERS: LazyLock<Mutex<HashSet<PathBuf>>> = LazyLock::new(Mutex::default);

fn open_folders() -> std::sync::MutexGuard<'static, HashSet<PathBuf>> {
    OPEN_FOLDERS.lock().unwrap_or_else(PoisonError::into_inner)
}

/// One download per folder. `.owner` holds the process ID so another copy of SideRow sees it; a
/// table inside this process covers two rooms, whose process ID is the same.
#[derive(Debug)]
pub struct FolderLock {
    folder: PathBuf,
}

pub const BUSY: &str = "Download already open";

/// The process that says it is using a download folder.
fn owner(folder: &Path) -> Res<Option<u32>> {
    const INVALID: &str = "Invalid download lock";
    let path = folder.join(".owner");
    let Some(found) = info(&path)? else {
        return Ok(None);
    };
    check(found.is_file && found.size <= 12 && found.links == 1, INVALID)?;
    let pid = fs::read_to_string(&path)?.trim().parse().ok().filter(|p| *p > 0);
    pid.map(Some).ok_or(Fail::Message(INVALID))
}

/// True while a download writes to this folder, or when that can't be ruled out.
pub fn is_owned(folder: &Path) -> bool {
    open_folders().contains(folder)
        || owner(folder).map_or(true, |pid| {
            pid.is_some_and(|pid| pid != std::process::id() && process_alive(pid))
        })
}

impl FolderLock {
    pub fn acquire(folder: &Path) -> Res<Self> {
        check(open_folders().insert(folder.to_owned()), BUSY)?;
        // From here on, dropping `lock` undoes the reservation.
        let mut lock = Self { folder: folder.to_owned() };
        if let Err(error) = lock.write_owner() {
            open_folders().remove(&lock.folder);
            lock.folder = PathBuf::new();
            return Err(error);
        }
        Ok(lock)
    }

    fn write_owner(&self) -> Res<()> {
        let path = self.folder.join(".owner");
        if let Some(pid) = owner(&self.folder)? {
            // Our own ID here means an earlier room in this process did not clean up.
            check(pid == std::process::id() || !process_alive(pid), BUSY)?;
            fs::remove_file(&path)?;
        }
        create_exclusive(&path, std::process::id().to_string().as_bytes())?;
        Ok(())
    }
}

impl Drop for FolderLock {
    fn drop(&mut self) {
        if !self.folder.as_os_str().is_empty() {
            let _ = fs::remove_file(self.folder.join(".owner"));
            open_folders().remove(&self.folder);
        }
    }
}

#[cfg(windows)]
pub fn process_alive(pid: u32) -> bool {
    use windows_sys::Win32::{
        Foundation::{CloseHandle, GetLastError, ERROR_ACCESS_DENIED, STILL_ACTIVE},
        System::Threading::{GetExitCodeProcess, OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION},
    };
    // SAFETY: plain Win32 calls. The handle is checked before use and closed exactly once, and
    // `code` outlives the call that writes it.
    unsafe {
        let handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
        if handle.is_null() {
            return GetLastError() == ERROR_ACCESS_DENIED;
        }
        let mut code = 0u32;
        let ok = GetExitCodeProcess(handle, &mut code);
        CloseHandle(handle);
        ok != 0 && code == STILL_ACTIVE as u32
    }
}

#[cfg(unix)]
pub fn process_alive(pid: u32) -> bool {
    let Ok(pid) = libc::pid_t::try_from(pid) else {
        return false;
    };
    // SAFETY: signal 0 only checks that the process exists; nothing is delivered.
    let result = unsafe { libc::kill(pid, 0) };
    result == 0 || io::Error::last_os_error().raw_os_error() == Some(libc::EPERM)
}
