//! Drives the engine over stdin and stdout, one JSON object per line. The network tests use it to
//! run a room in a process of its own. The app does not ship it.

use std::{
    io::{BufRead, Write},
    sync::Arc,
    time::Duration,
};

use siderow_peer::engine::Engine;

fn main() {
    let sink = Arc::new(|event: &str| {
        let mut out = std::io::stdout().lock();
        if writeln!(out, "{event}").and_then(|_| out.flush()).is_err() {
            std::process::exit(0);
        }
    });
    let engine = Engine::start(sink).expect("the engine starts");
    for line in std::io::stdin().lock().lines() {
        let Ok(line) = line else { break };
        engine.send(line);
    }
    engine.stop(Duration::from_secs(4));
}
