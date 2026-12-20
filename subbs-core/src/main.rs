#[allow(dead_code)]
mod muxer_core;
#[path = "Platform/mod.rs"]
mod platform;
mod protocol;

#[tokio::main(worker_threads = 2)]
async fn main() {
    protocol::serve().await;
}
