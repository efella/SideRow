//! Decoupled lossless remuxing core for Subbs.
//!
//! Strictly free of Tauri or UI imports so it can be reused as a Rust library
//! or standalone CLI tool.

pub mod binary;
pub mod builder;
pub mod chapters;
pub mod companion;
pub mod compat;
pub mod encoding;
pub mod models;
pub mod probe;
pub mod queue;
pub mod runner;

pub use crate::platform::*;
