//! One error type for the whole engine.
//!
//! The distinction that matters is whether a transfer should stop or be retried: anything the
//! user must act on is `Message` or `Io`, anything the network caused is `Network`.

use std::{fmt, io};

/// Why a file that is being sent can't be read.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Problem {
    /// The folder is there and the file isn't.
    Missing,
    /// The folder isn't there either, as when a USB drive is pulled out.
    Disconnected,
    Changed,
    Unreadable,
}

impl Problem {
    pub fn as_str(self) -> &'static str {
        match self {
            Problem::Missing => "missing",
            Problem::Disconnected => "disconnected",
            Problem::Changed => "changed",
            Problem::Unreadable => "unreadable",
        }
    }

    pub fn parse(text: &str) -> Option<Self> {
        use Problem::*;
        [Missing, Disconnected, Changed, Unreadable].into_iter().find(|p| p.as_str() == text)
    }

    /// The app shows this in its own language. See `SourceProblem` there.
    pub fn text(self, file: &str) -> String {
        match self {
            Problem::Missing => format!("\"{file}\" was moved, renamed or deleted."),
            Problem::Disconnected => {
                format!("The drive or folder with \"{file}\" can't be reached.")
            }
            Problem::Changed => format!("\"{file}\" changed after the transfer started."),
            Problem::Unreadable => format!("\"{file}\" can't be read."),
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Fail {
    /// A permanent problem with a message that is safe to show.
    Message(&'static str),
    /// A file system error, reduced to its POSIX-style code so paths never leak.
    Io(&'static str),
    /// A file that is being sent can't be read. Names the file, never its folder.
    Source { problem: Problem, file: String },
    /// The connection went away or the attempt was replaced. Safe to retry.
    Network,
}

pub type Res<T> = Result<T, Fail>;

pub const BAD_METADATA: Fail = Fail::Message("Invalid transfer metadata");
pub const CANCELLED: Fail = Fail::Message("Transfer cancelled");

impl Fail {
    /// The sentence shown in the transfer panel.
    pub fn user_text(&self) -> String {
        match self {
            Fail::Message(text) => (*text).to_owned(),
            Fail::Io(code) => {
                format!("File access failed ({code}). Check disk space and permissions.")
            }
            Fail::Source { problem, file } => problem.text(file),
            Fail::Network => "Transfer failed. Check the files and try again.".to_owned(),
        }
    }

    pub fn is_permanent(&self) -> bool {
        !matches!(self, Fail::Network) && *self != CANCELLED
    }
}

impl fmt::Display for Fail {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.user_text())
    }
}

impl std::error::Error for Fail {}

impl From<io::Error> for Fail {
    fn from(error: io::Error) -> Self {
        use io::ErrorKind::*;
        Fail::Io(match error.kind() {
            NotFound => "ENOENT",
            PermissionDenied => "EACCES",
            AlreadyExists => "EEXIST",
            StorageFull => "ENOSPC",
            QuotaExceeded => "EDQUOT",
            ReadOnlyFilesystem => "EROFS",
            ResourceBusy => "EBUSY",
            NotADirectory => "ENOTDIR",
            IsADirectory => "EISDIR",
            FileTooLarge => "EFBIG",
            _ => "EIO",
        })
    }
}

/// Returns `error` unless `ok`.
pub fn ensure(ok: bool, error: Fail) -> Res<()> {
    if ok {
        Ok(())
    } else {
        Err(error)
    }
}

pub fn check(ok: bool, text: &'static str) -> Res<()> {
    ensure(ok, Fail::Message(text))
}

pub fn valid(ok: bool) -> Res<()> {
    ensure(ok, BAD_METADATA)
}
