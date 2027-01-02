//! Runs ffmpeg and ffprobe so that they stop when the request is cancelled.

use super::{Failure, Problem};
use crate::muxer_core::configure_no_window_std;
use std::{
    io::Read,
    path::Path,
    process::{Command, Stdio},
    sync::atomic::{AtomicBool, Ordering},
    thread,
    time::Duration,
};

pub struct Tools<'a> {
    pub ffmpeg: Option<&'a Path>,
    pub ffprobe: Option<&'a Path>,
    /// Set when the answer is no longer wanted.
    pub stop: &'a AtomicBool,
}

impl Tools<'_> {
    pub fn check(&self) -> Result<(), Failure> {
        if self.stop.load(Ordering::SeqCst) {
            return Err(Failure::new(Problem::Cancelled, "Cancelled"));
        }
        Ok(())
    }

    /// What the program writes. It has ended when this returns, whatever the result.
    pub fn output(&self, mut command: Command) -> Result<Vec<u8>, Failure> {
        self.check()?;
        let name = Path::new(command.get_program())
            .file_stem()
            .unwrap_or_default()
            .to_string_lossy()
            .into_owned();
        configure_no_window_std(&mut command);
        let broken = |e: std::io::Error| Failure::new(Problem::Tools, format!("{name}: {e}"));
        let mut child = command
            .stdin(Stdio::null())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .spawn()
            .map_err(broken)?;
        let (mut out, mut err) = (child.stdout.take().unwrap(), child.stderr.take().unwrap());
        // Both pipes are emptied all the time, or the program would wait for room in them.
        let out = thread::spawn(move || {
            let mut bytes = Vec::new();
            out.read_to_end(&mut bytes).map(|_| bytes)
        });
        let err = thread::spawn(move || {
            let mut bytes = Vec::new();
            let _ = err.read_to_end(&mut bytes);
            bytes
        });
        let status = loop {
            if self.check().is_err() {
                let _ = child.kill();
                let _ = child.wait();
                self.check()?;
            }
            match child.try_wait().map_err(broken)? {
                Some(status) => break status,
                None => thread::sleep(Duration::from_millis(15)),
            }
        };
        let (out, err) = (out.join().unwrap(), err.join().unwrap());
        if status.success() {
            return out.map_err(broken);
        }
        let said = String::from_utf8_lossy(&err);
        let last = said.trim().lines().last().unwrap_or_default();
        Err(Failure::new(
            Problem::Video,
            format!("{name} ended with {status}. {last}"),
        ))
    }
}
