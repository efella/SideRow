//! The engine thread: takes the app's commands as JSON lines and returns events the same way.

use std::{
    rc::Rc,
    sync::{Arc, Mutex, PoisonError},
    thread,
    time::{Duration, Instant},
};

use serde_json::{json, Value};
use tokio::{
    sync::mpsc,
    task::{spawn_local, LocalSet},
};

use crate::{
    partials,
    room::{Room, StartCommand},
};

/// Receives each event as one JSON object, `{"event": ..., "value": ...}`.
pub type Sink = Arc<dyn Fn(&str) + Send + Sync>;

pub struct Engine {
    commands: Option<mpsc::UnboundedSender<String>>,
    thread: Option<thread::JoinHandle<()>>,
}

/// Engines that are still giving up their port. A new room waits for them before it binds.
static CLOSING: Mutex<Vec<thread::JoinHandle<()>>> = Mutex::new(Vec::new());

fn wait_for_closing(limit: Duration) {
    let until = Instant::now() + limit;
    loop {
        {
            let mut closing = CLOSING.lock().unwrap_or_else(PoisonError::into_inner);
            closing.retain(|t| !t.is_finished());
            if closing.is_empty() || Instant::now() >= until {
                return;
            }
        }
        thread::sleep(Duration::from_millis(10));
    }
}

impl Engine {
    pub fn start(sink: Sink) -> std::io::Result<Self> {
        let (tx, rx) = mpsc::unbounded_channel();
        let thread = thread::Builder::new().name("siderow-room".into()).spawn(move || {
            let run = std::panic::AssertUnwindSafe(|| run(rx, sink.clone()));
            if std::panic::catch_unwind(run).is_err() {
                let event = json!({"event": "stopped", "value": ""});
                sink(&event.to_string());
            }
        })?;
        Ok(Self { commands: Some(tx), thread: Some(thread) })
    }

    /// Queues one JSON command. Returns false once the engine has stopped.
    pub fn send(&self, command: String) -> bool {
        self.commands.as_ref().is_some_and(|c| c.send(command).is_ok())
    }

    /// Leaves the room and waits up to `limit` for the engine to finish. If it needs longer it
    /// finishes in the background, and the next room waits for it.
    pub fn stop(mut self, limit: Duration) {
        self.commands = None;
        let Some(thread) = self.thread.take() else {
            return;
        };
        let until = Instant::now() + limit;
        while !thread.is_finished() && Instant::now() < until {
            thread::sleep(Duration::from_millis(5));
        }
        if !thread.is_finished() {
            CLOSING.lock().unwrap_or_else(PoisonError::into_inner).push(thread);
        }
    }
}

fn run(mut commands: mpsc::UnboundedReceiver<String>, sink: Sink) {
    let runtime = tokio::runtime::Builder::new_multi_thread()
        .worker_threads(2)
        .thread_name("siderow-net")
        .enable_all()
        .build();
    let Ok(runtime) = runtime else {
        sink(&json!({"event": "stopped", "value": ""}).to_string());
        return;
    };
    let local = LocalSet::new();
    local.block_on(&runtime, async move {
        let emit = Rc::new(move |event: &str, value: Value| {
            sink(&json!({"event": event, "value": value}).to_string());
        });
        // Before `start` only the partial downloads on this computer can be asked for.
        let options = loop {
            let Some(line) = commands.recv().await else {
                return;
            };
            let command: Value = serde_json::from_str(&line).unwrap_or_default();
            if command["op"] == "start" {
                break serde_json::from_value::<StartCommand>(command);
            }
            if command["op"] == "partials" {
                let work = tokio::task::spawn_blocking(move || partials::answer(&command));
                emit("partials", work.await.unwrap_or_else(|_| json!({"error": "EIO"})));
            }
        };
        let Ok(options) = options else {
            emit("error", json!("Room unavailable. Check invite, connection and HTTPS relay."));
            return;
        };
        let _ = tokio::task::spawn_blocking(|| wait_for_closing(Duration::from_secs(4))).await;
        let room = Room::new(options, emit);
        let running = spawn_local(room.clone().run());
        let beating = spawn_local({
            let room = room.clone();
            async move { room.beat().await }
        });
        loop {
            tokio::select! {
                line = commands.recv() => {
                    let Some(line) = line else { break };
                    if let Ok(command) = serde_json::from_str::<Value>(&line) {
                        room.command(&command);
                    }
                }
                _ = room.ended.notified() => break,
            }
        }
        running.abort();
        beating.abort();
        room.shut_down().await;
    });
    // Drops every remaining task, and with it every socket and file it owned.
    drop(local);
    // Hashing jobs notice their stop flag within one chunk.
    runtime.shutdown_timeout(Duration::from_secs(2));
}
