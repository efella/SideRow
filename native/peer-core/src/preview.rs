//! Early Start: a read-only HTTP server on this computer that lets the player open a video while
//! it is still downloading. It serves one file, only to a caller that knows the random path, and
//! only bytes whose chunk has been verified.

use std::{
    cell::{Cell, RefCell},
    collections::{BTreeMap, VecDeque},
    rc::{Rc, Weak},
    sync::Arc,
    time::Duration,
};

use serde_json::{json, Value};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    net::{TcpListener, TcpStream},
    sync::{Notify, Semaphore},
    task::{spawn_blocking, spawn_local, AbortHandle, JoinSet},
    time::timeout,
};

use crate::{
    disk,
    error::{Fail, Res},
    names,
    storage::{FileEntry, Store, CHUNK},
};

const MAX_HEADER: usize = 16 * 1024;
const MAX_CONNECTIONS: usize = 8;
const CHUNK_WAIT: Duration = Duration::from_secs(120);
const CHUNK_CACHE_LIMIT: usize = 4;

#[derive(Default)]
struct ChunkCache {
    entries: VecDeque<(usize, Arc<[u8]>)>,
}

impl ChunkCache {
    fn get(&mut self, index: usize) -> Option<Arc<[u8]>> {
        let pos = self.entries.iter().position(|(i, _)| *i == index)?;
        let entry = self.entries.remove(pos)?;
        let data = Arc::clone(&entry.1);
        self.entries.push_back(entry);
        Some(data)
    }

    fn insert(&mut self, index: usize, data: Arc<[u8]>) {
        if let Some(pos) = self.entries.iter().position(|(i, _)| *i == index) {
            self.entries.remove(pos);
        } else if self.entries.len() >= CHUNK_CACHE_LIMIT {
            self.entries.pop_front();
        }
        self.entries.push_back((index, data));
    }

    fn clear(&mut self) {
        self.entries.clear();
    }
}

pub struct Preview {
    file: FileEntry,
    threshold: u64,
    host: String,
    path: String,
    mime: &'static str,
    store: RefCell<Option<Arc<Store>>>,
    cache: RefCell<ChunkCache>,
    /// The parts that a player reads before it starts are here.
    indexed: Cell<bool>,
    unlocked: Cell<bool>,
    closed: Cell<bool>,
    hint: Cell<Option<usize>>,
    /// Chunks that requests are waiting for, oldest first.
    waiting: RefCell<BTreeMap<u64, usize>>,
    next_waiter: Cell<u64>,
    changed: Notify,
    notify: Box<dyn Fn(Value)>,
    server: RefCell<Option<AbortHandle>>,
}

struct Request {
    head: bool,
    range: Range,
}

#[derive(Debug, PartialEq, Eq)]
enum Range {
    Full,
    Part(u64, u64),
    Invalid,
}

fn parse_range(value: Option<&str>, size: u64) -> Range {
    let Some(value) = value.filter(|v| !v.contains(',')) else {
        return Range::Full;
    };
    let parsed = (|| {
        let (unit, spec) = value.trim().split_once('=')?;
        let (from, to) = spec.split_once('-')?;
        let digits = |s: &str| s.bytes().all(|b| b.is_ascii_digit());
        if !unit.eq_ignore_ascii_case("bytes") || !digits(from) || !digits(to) {
            return None;
        }
        // A number too large for u64 is simply past the end.
        let number = |s: &str| s.parse::<u64>().unwrap_or(u64::MAX);
        let last = size - 1;
        let (start, end) = match (from, to) {
            ("", "") => return None,
            ("", suffix) => (size.saturating_sub(number(suffix)), last),
            (start, "") => (number(start), last),
            (start, end) => (number(start), number(end).min(last)),
        };
        (start <= end && start < size).then_some(Range::Part(start, end))
    })();
    parsed.unwrap_or(Range::Invalid)
}

impl Preview {
    pub async fn open(
        file: FileEntry,
        threshold: u64,
        notify: Box<dyn Fn(Value)>,
    ) -> Res<Rc<Self>> {
        let mime =
            names::video_type(&file.name).ok_or(Fail::Message("Unsupported preview format"))?;
        let listener = TcpListener::bind(("127.0.0.1", 0)).await?;
        let ext = names::split_ext(&file.name).1.to_lowercase();
        let preview = Rc::new(Self {
            threshold,
            host: listener.local_addr()?.to_string(),
            path: format!("/{}/movie{ext}", hex::encode(rand::random::<[u8; 32]>())),
            mime,
            file,
            store: RefCell::default(),
            cache: RefCell::default(),
            indexed: Cell::default(),
            unlocked: Cell::default(),
            closed: Cell::default(),
            hint: Cell::default(),
            waiting: RefCell::default(),
            next_waiter: Cell::default(),
            changed: Notify::new(),
            notify,
            server: RefCell::default(),
        });
        let server = spawn_local(Self::listen(Rc::downgrade(&preview), listener));
        preview.server.replace(Some(server.abort_handle()));
        Ok(preview)
    }

    async fn listen(this: Weak<Self>, listener: TcpListener) {
        let slots = Arc::new(Semaphore::new(MAX_CONNECTIONS));
        // Dropping the set on abort closes every open connection.
        let mut connections = JoinSet::new();
        loop {
            while connections.try_join_next().is_some() {}
            let Ok((stream, _)) = listener.accept().await else {
                tokio::time::sleep(Duration::from_millis(50)).await;
                continue;
            };
            let Some(this) = this.upgrade() else { return };
            let Ok(slot) = slots.clone().try_acquire_owned() else {
                continue;
            };
            connections.spawn_local(async move {
                let _slot = slot;
                let _ = this.serve(stream).await;
            });
        }
    }

    fn has(&self, i: usize) -> bool {
        self.store.borrow().as_ref().is_some_and(|s| s.has(0, i))
    }

    fn last(&self) -> usize {
        self.file.chunks().len() - 1
    }

    pub fn attach(&self, store: Arc<Store>) {
        self.store.replace(Some(store));
        self.refresh();
    }

    /// Call before `attach` or `refresh`, which tell the player.
    pub fn set_indexed(&self) {
        self.indexed.set(true);
    }

    /// Tells the player what it can use now, and wakes requests waiting for a chunk.
    pub fn refresh(&self) {
        if self.store.borrow().is_none() || self.closed.get() {
            return;
        }
        self.changed.notify_waiters();
        let size = self.file.size;
        let mut ranges: Vec<(u64, u64)> = Vec::new();
        for i in (0..=self.last()).filter(|i| self.has(*i)) {
            let start = i as u64 * CHUNK;
            let end = size.min(start + CHUNK);
            match ranges.last_mut() {
                Some(range) if range.1 == start => range.1 = end,
                _ => ranges.push((start, end)),
            }
        }
        let prefix = ranges.first().filter(|r| r.0 == 0).map_or(0, |r| r.1);
        let enough = prefix as u128 * 100 >= size as u128 * self.threshold as u128;
        if enough && (self.indexed.get() || prefix == size) {
            self.unlocked.set(true);
        }
        if self.unlocked.get() {
            (self.notify)(json!({
                "url": self.url(), "prefix": prefix, "size": size, "ranges": ranges,
                "blocked": !self.waiting.borrow().is_empty(),
                "hash": self.file.hash().to_uppercase(),
            }));
        }
    }

    pub fn url(&self) -> String {
        format!("http://{}{}", self.host, self.path)
    }

    /// The chunk to fetch next, if playback needs one out of order.
    pub fn priority(&self) -> Option<usize> {
        // A new seek beats what the previous request was still reading ahead.
        if let Some(hint) = self.hint.get().filter(|h| !self.has(*h)) {
            return Some(hint);
        }
        let waiting = self.waiting.borrow();
        if let Some(i) = waiting.values().rev().find(|i| !self.has(**i)) {
            return Some(*i);
        }
        let next = self.hint.get().and_then(|h| (h..=self.last()).find(|i| !self.has(*i)));
        self.hint.set(next);
        next
    }

    pub fn seek(&self, fraction: f64) {
        let at = (fraction * self.file.size as f64 / CHUNK as f64).floor();
        let index = (at.max(0.0) as usize).min(self.last());
        self.hint.set((!self.has(index)).then_some(index));
    }

    pub fn close(&self) {
        self.closed.set(true);
        self.cache.borrow_mut().clear();
        if let Some(server) = self.server.take() {
            server.abort();
        }
    }

    async fn wait_for(&self, i: usize) -> Res<()> {
        if self.has(i) {
            return Ok(());
        }
        let id = self.next_waiter.replace(self.next_waiter.get() + 1);
        let _waiter = Waiter::new(self, id, i);
        let ready = async {
            loop {
                // `notify_waiters` only reaches futures created before it, so create first, check after.
                let changed = self.changed.notified();
                if self.has(i) {
                    return;
                }
                changed.await;
            }
        };
        timeout(CHUNK_WAIT, ready).await.map_err(|_| Fail::Network)
    }

    async fn read_request(&self, stream: &mut TcpStream) -> Result<Request, &'static str> {
        const NOT_FOUND: &str = "404 Not Found";
        let mut head = Vec::with_capacity(1024);
        let read_all = timeout(Duration::from_secs(10), async {
            let mut buf = [0u8; 2048];
            loop {
                let remaining = MAX_HEADER.saturating_sub(head.len());
                if remaining == 0 {
                    return Err("400 Bad Request");
                }
                let max_read = remaining.min(buf.len());
                let n = stream.read(&mut buf[..max_read]).await.map_err(|_| "400 Bad Request")?;
                if n == 0 {
                    return Err("400 Bad Request");
                }
                let prev = head.len().saturating_sub(3);
                head.extend_from_slice(&buf[..n]);
                if let Some(pos) = head[prev..].windows(4).position(|w| w == b"\r\n\r\n") {
                    head.truncate(prev + pos + 4);
                    return Ok(());
                }
            }
        })
        .await;
        match read_all {
            Ok(Ok(())) => {}
            Ok(Err(status)) => return Err(status),
            Err(_) => return Err("400 Bad Request"),
        }
        let text = std::str::from_utf8(&head).map_err(|_| "400 Bad Request")?;
        let mut lines = text.split("\r\n");
        let mut first = lines.next().unwrap_or_default().split(' ');
        let (method, path) = (first.next().unwrap_or_default(), first.next().unwrap_or_default());
        let headers: Vec<(&str, &str)> =
            lines.filter_map(|l| l.split_once(':')).map(|(k, v)| (k.trim(), v.trim())).collect();
        let header = |name: &str| {
            let mut found = headers.iter().filter(|(k, _)| k.eq_ignore_ascii_case(name));
            found.next().map(|(_, v)| *v)
        };
        // The exact Host and the absence of an Origin keep web pages out, even with DNS tricks.
        let ours = header("host") == Some(self.host.as_str())
            && header("origin").is_none()
            && path == self.path;
        if !ours || !self.unlocked.get() || self.closed.get() {
            return Err(NOT_FOUND);
        }
        if !matches!(method, "GET" | "HEAD") {
            return Err("405 Method Not Allowed");
        }
        Ok(Request { head: method == "HEAD", range: parse_range(header("range"), self.file.size) })
    }

    async fn serve(&self, mut stream: TcpStream) -> std::io::Result<()> {
        let _ = stream.set_nodelay(true);
        let size = self.file.size;
        let request = match self.read_request(&mut stream).await {
            Ok(request) => request,
            Err(status) => return respond(&mut stream, status, "Content-Length: 0\r\n").await,
        };
        let (start, end, status, content_range) = match request.range {
            Range::Full => (0, size - 1, "200 OK", String::new()),
            Range::Part(start, end) => (
                start,
                end,
                "206 Partial Content",
                format!("Content-Range: bytes {start}-{end}/{size}\r\n"),
            ),
            Range::Invalid => {
                let headers = format!("Content-Range: bytes */{size}\r\nContent-Length: 0\r\n");
                return respond(&mut stream, "416 Range Not Satisfiable", &headers).await;
            }
        };
        let headers = format!(
            "Accept-Ranges: bytes\r\nContent-Length: {}\r\nCache-Control: no-store\r\nContent-Type: {}\r\n{content_range}",
            end - start + 1, self.mime,
        );
        if request.head {
            return respond(&mut stream, status, &headers).await;
        }
        let mut position = start;
        while position <= end {
            let i = (position / CHUNK) as usize;
            let chunk = {
                // Stop waiting for a chunk as soon as the player gives up on this request.
                let (mut reader, _) = stream.split();
                let mut byte = [0u8; 1];
                tokio::select! {
                    chunk = self.verified_chunk(i) => chunk,
                    _ = reader.read(&mut byte) => return Ok(()),
                }
            };
            let Ok(chunk) = chunk else {
                if position == start {
                    let headers = "Content-Length: 0\r\n";
                    return respond(&mut stream, "503 Service Unavailable", headers).await;
                }
                return Ok(());
            };
            if position == start {
                respond(&mut stream, status, &headers).await?;
            }
            let base = i as u64 * CHUNK;
            let next = (end + 1).min(base + CHUNK);
            stream.write_all(&chunk[(position - base) as usize..(next - base) as usize]).await?;
            position = next;
        }
        stream.shutdown().await
    }

    async fn verified_chunk(&self, i: usize) -> Res<Arc<[u8]>> {
        self.wait_for(i).await?;
        if let Some(cached) = self.cache.borrow_mut().get(i) {
            return Ok(cached);
        }
        let store = self.store.borrow().clone().ok_or(Fail::Network)?;
        let expected = self.file.chunks()[i].clone();
        let data: Arc<[u8]> = spawn_blocking(move || {
            let data = store.read_video(i)?;
            crate::error::check(disk::sha_hex(&data) == expected, "Changed movie chunk")?;
            Ok::<_, Fail>(Arc::from(data))
        })
        .await
        .map_err(|_| Fail::Network)??;
        self.cache.borrow_mut().insert(i, Arc::clone(&data));
        Ok(data)
    }
}

impl Drop for Preview {
    fn drop(&mut self) {
        self.close();
    }
}

async fn respond(stream: &mut TcpStream, status: &str, headers: &str) -> std::io::Result<()> {
    stream
        .write_all(format!("HTTP/1.1 {status}\r\n{headers}Connection: close\r\n\r\n").as_bytes())
        .await
}

/// Registers a waiting request, and takes it off the list however the wait ends.
struct Waiter<'a> {
    preview: &'a Preview,
    id: u64,
}

impl<'a> Waiter<'a> {
    fn new(preview: &'a Preview, id: u64, chunk: usize) -> Self {
        preview.waiting.borrow_mut().insert(id, chunk);
        preview.refresh();
        Self { preview, id }
    }
}

impl Drop for Waiter<'_> {
    fn drop(&mut self) {
        self.preview.waiting.borrow_mut().remove(&self.id);
        self.preview.refresh();
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ranges_follow_the_http_rules() {
        assert_eq!(parse_range(None, 100), Range::Full);
        assert_eq!(parse_range(Some("bytes=0-9,20-29"), 100), Range::Full);
        assert_eq!(parse_range(Some("bytes=0-9"), 100), Range::Part(0, 9));
        assert_eq!(parse_range(Some("BYTES=90-"), 100), Range::Part(90, 99));
        assert_eq!(parse_range(Some("bytes=-3"), 100), Range::Part(97, 99));
        assert_eq!(parse_range(Some("bytes=-300"), 100), Range::Part(0, 99));
        assert_eq!(parse_range(Some("bytes=5-500"), 100), Range::Part(5, 99));
        for bad in ["bytes=100-", "bytes=9-5", "bytes=-", "bytes=a-b", "items=0-1", "bytes=-0"] {
            assert_eq!(parse_range(Some(bad), 100), Range::Invalid, "{bad}");
        }
    }

    #[test]
    fn chunk_cache_evicts_least_recently_used_and_clears() {
        let mut cache = ChunkCache::default();
        for i in 0..CHUNK_CACHE_LIMIT {
            cache.insert(i, Arc::from(vec![i as u8]));
        }
        // Touch chunk 0 so chunk 1 becomes the least recently used.
        assert_eq!(cache.get(0).as_deref(), Some([0u8].as_slice()));
        cache.insert(CHUNK_CACHE_LIMIT, Arc::from(vec![99u8]));
        assert!(cache.get(0).is_some());
        assert!(cache.get(1).is_none());
        assert_eq!(cache.get(CHUNK_CACHE_LIMIT).as_deref(), Some([99u8].as_slice()));
        cache.clear();
        assert!(cache.get(0).is_none());
    }
}
