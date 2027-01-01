//! What the drive can and can't do.

mod common;

use siderow_peer::{disk, storage::require_fit};

const GIB: u64 = 1024 * 1024 * 1024;

#[test]
fn a_chunk_near_the_end_does_not_fill_the_drive() {
    let dir = tempfile::tempdir().unwrap();
    let path = dir.path().join("large.part");
    let file = disk::open_private(&path).unwrap();
    disk::set_sparse(&file, true);
    let started = std::time::Instant::now();
    disk::write_at(&file, 8 * GIB, &[7; 4096]).unwrap();
    file.sync_data().unwrap();
    assert_eq!(file.metadata().unwrap().len(), 8 * GIB + 4096);
    // APFS on a Mac has no such gaps in some versions, and the other tests cover what we need.
    if !cfg!(target_os = "macos") {
        let used = disk::used_space(&path);
        assert!(used < 64 * 1024 * 1024, "{used} bytes used");
        assert!(started.elapsed().as_secs() < 5, "Windows filled the gap with zeros");
    }
    assert_eq!(disk::read_at(&file, GIB, 16).unwrap(), [0; 16]);
}

#[test]
fn this_computer_can_hold_large_files() {
    let dir = tempfile::tempdir().unwrap();
    assert_eq!(disk::is_fat(dir.path()), Some(false));
    assert!(require_fit(dir.path(), 60 * GIB).is_ok());
}

/// A Mac can make a FAT32 drive without special rights, so the check meets a real one here.
#[cfg(target_os = "macos")]
#[test]
fn a_fat32_drive_is_recognized() {
    use std::process::Command;
    let dir = tempfile::tempdir().unwrap();
    let (image, mount) = (dir.path().join("fat.dmg"), dir.path().join("drive"));
    std::fs::create_dir(&mount).unwrap();
    let run = |args: &[&std::ffi::OsStr]| {
        assert!(Command::new("hdiutil").args(args).status().unwrap().success());
    };
    let os = |text: &'static str| std::ffi::OsStr::new(text);
    run(&[os("create"), os("-size"), os("64m"), os("-fs"), os("MS-DOS FAT32"), image.as_os_str()]);
    let at =
        [os("attach"), os("-nobrowse"), os("-mountpoint"), mount.as_os_str(), image.as_os_str()];
    run(&at);
    let (fat, small, large) =
        (disk::is_fat(&mount), require_fit(&mount, 4 * GIB - 1), require_fit(&mount, 4 * GIB));
    run(&[os("detach"), os("-force"), mount.as_os_str()]);
    assert_eq!(fat, Some(true));
    assert!(small.is_ok());
    assert!(large.unwrap_err().user_text().contains("FAT32"));
}
