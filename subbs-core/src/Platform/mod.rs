/// Suppress flashing console windows when spawning subprocesses on Windows.
#[cfg(windows)]
pub fn configure_no_window_std(cmd: &mut std::process::Command) {
    use std::os::windows::process::CommandExt;
    const CREATE_NO_WINDOW: u32 = 0x0800_0000;
    cmd.creation_flags(CREATE_NO_WINDOW);
}

#[cfg(not(windows))]
pub fn configure_no_window_std(_cmd: &mut std::process::Command) {}

/// Suppress flashing console windows when spawning async subprocesses on Windows.
#[cfg(windows)]
pub fn configure_no_window_tokio(cmd: &mut tokio::process::Command) {
    const CREATE_NO_WINDOW: u32 = 0x0800_0000;
    cmd.creation_flags(CREATE_NO_WINDOW);
}

#[cfg(not(windows))]
pub fn configure_no_window_tokio(_cmd: &mut tokio::process::Command) {}

use std::{io, path::Path};
#[cfg(windows)]
pub fn publish_new(from: &Path, to: &Path) -> io::Result<()> {
    use std::os::windows::ffi::OsStrExt;
    #[link(name = "kernel32")]
    extern "system" {
        fn MoveFileW(from: *const u16, to: *const u16) -> i32;
    }
    let wide = |p: &Path| p.as_os_str().encode_wide().chain([0]).collect::<Vec<_>>();
    // Same volume, MoveFileW fails if the destination appeared during the job.
    if unsafe { MoveFileW(wide(from).as_ptr(), wide(to).as_ptr()) } == 0 {
        Err(io::Error::last_os_error())
    } else {
        Ok(())
    }
}
#[cfg(not(windows))]
pub fn publish_new(from: &Path, to: &Path) -> io::Result<()> {
    std::fs::hard_link(from, to)
}
