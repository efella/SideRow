//! The local server a player reads from while the download is still running.

mod common;

use std::{cell::RefCell, rc::Rc, sync::Arc, time::Duration};

use common::write;
use serde_json::Value;
use siderow_peer::{
    preview::Preview,
    storage::{self, Manifest, Reuse, Stop, Store, StoreOptions, CHUNK},
};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    net::TcpStream,
    task::LocalSet,
    time::sleep,
};

const LEN: usize = CHUNK as usize;

struct Fixture {
    movie: Vec<u8>,
    manifest: Manifest,
    store: Arc<Store>,
    preview: Rc<Preview>,
    events: Rc<RefCell<Vec<Value>>>,
    _dir: tempfile::TempDir,
}

struct Reply {
    status: u16,
    head: String,
    body: Vec<u8>,
}

impl Reply {
    fn header(&self, name: &str) -> &str {
        let find =
            |line: &str| line.split_once(": ").is_some_and(|(n, _)| n.eq_ignore_ascii_case(name));
        let line = self.head.lines().find(|l| find(l)).unwrap_or_else(|| panic!("{name}"));
        line.split_once(": ").unwrap().1
    }
}

async fn ask(url: &str, method: &str, range: Option<&str>) -> Reply {
    let (host, path) = url.strip_prefix("http://").unwrap().split_once('/').unwrap();
    let mut stream = TcpStream::connect(host).await.unwrap();
    let range = range.map(|r| format!("Range: {r}\r\n")).unwrap_or_default();
    let request =
        format!("{method} /{path} HTTP/1.1\r\nHost: {host}\r\n{range}Connection: close\r\n\r\n");
    stream.write_all(request.as_bytes()).await.unwrap();
    let mut raw = Vec::new();
    stream.read_to_end(&mut raw).await.unwrap();
    let at = raw.windows(4).position(|w| w == b"\r\n\r\n").unwrap();
    let head = String::from_utf8(raw[..at].to_vec()).unwrap();
    let status = head.split(' ').nth(1).unwrap().parse().unwrap();
    Reply { status, head, body: raw[at + 4..].to_vec() }
}

impl Fixture {
    async fn new(name: &str) -> Self {
        let dir = tempfile::tempdir().unwrap();
        let mut movie = Vec::new();
        for value in 1..=4u8 {
            movie.extend(vec![value; LEN]);
        }
        movie.extend([5; 23]);
        let source = write(dir.path().join("src").join(name), &movie);
        let manifest = storage::prepare(&[source], &[], false, &|_, _| Ok(())).unwrap();
        let options =
            StoreOptions { reuse: &Reuse::new(), listing: false, plan: Default::default() };
        let into = dir.path().join("in");
        std::fs::create_dir(&into).unwrap();
        let store = Arc::new(Store::open(&into, &manifest, &options, &Stop::default()).unwrap());
        let events = Rc::<RefCell<Vec<Value>>>::default();
        let notify = {
            let events = events.clone();
            Box::new(move |event| events.borrow_mut().push(event))
        };
        let preview = Preview::open(manifest.files[0].clone(), 25, notify).await.unwrap();
        preview.attach(store.clone());
        Self { movie, manifest, store, preview, events, _dir: dir }
    }

    fn add(&self, i: usize) {
        let end = self.movie.len().min((i + 1) * LEN);
        self.store.put(0, i, &self.movie[i * LEN..end]).unwrap();
        // The download loop does this once it has the index. Here that is the last chunk.
        if i == 4 {
            self.preview.set_indexed();
        }
        self.preview.refresh();
    }

    async fn check(&self, range: &str, first: usize, last: usize) {
        let reply = ask(&self.preview.url(), "GET", Some(range)).await;
        assert_eq!(reply.status, 206, "{range}");
        let expected = format!("bytes {first}-{last}/{}", self.movie.len());
        assert_eq!(reply.header("content-range"), expected);
        assert_eq!(reply.header("content-length"), (last - first + 1).to_string());
        assert!(reply.body == self.movie[first..=last], "{range}");
    }
}

fn run<F: std::future::Future<Output = ()>>(test: F) {
    let runtime =
        tokio::runtime::Builder::new_multi_thread().worker_threads(2).enable_all().build();
    LocalSet::new().block_on(&runtime.unwrap(), test);
}

#[test]
fn it_opens_with_the_index_and_a_quarter_then_serves_ranges() {
    run(async {
        let f = Fixture::new("movie.mp4").await;
        f.add(0);
        f.add(1);
        assert!(f.events.borrow().is_empty(), "the index is still missing");
        f.add(4);
        {
            let events = f.events.borrow();
            assert_eq!(events.len(), 1);
            assert_eq!(events[0]["prefix"], 2 * CHUNK);
            assert_eq!(events[0]["size"], f.movie.len());
        }
        let url = f.preview.url();
        assert!(url.starts_with("http://127.0.0.1:"));
        let head = ask(&url, "HEAD", None).await;
        assert_eq!((head.status, head.body.len()), (200, 0));
        assert_eq!(head.header("accept-ranges"), "bytes");
        assert_eq!(head.header("content-length"), f.movie.len().to_string());
        let size = f.movie.len();
        f.check(&format!("bytes={}-{}", LEN - 2, LEN + 1), LEN - 2, LEN + 1).await;
        f.check(&format!("bytes={}-", size - 4), size - 4, size - 1).await;
        f.check("bytes=-3", size - 3, size - 1).await;
        let beyond = ask(&url, "GET", Some(&format!("bytes={size}-"))).await;
        assert_eq!(beyond.status, 416);
        assert_eq!(beyond.header("content-range"), format!("bytes */{size}"));
        let host = url.strip_prefix("http://").unwrap().split('/').next().unwrap();
        let guess = ask(&format!("http://{host}/wrong/movie.mp4"), "HEAD", None).await;
        assert!((400..500).contains(&guess.status));
        let post = ask(&url, "POST", None).await;
        assert!((400..500).contains(&post.status));
    });
}

#[test]
fn a_range_with_a_missing_chunk_waits_and_goes_first() {
    run(async {
        let f = Fixture::new("movie.mp4").await;
        for i in [0, 1, 4] {
            f.add(i);
        }
        assert_eq!(f.preview.priority(), None);
        let (first, last) = (2 * LEN - 2, 2 * LEN + 1);
        let range = format!("bytes={first}-{last}");
        let feed = async {
            let mut tries = 0;
            while f.preview.priority() != Some(2) {
                tries += 1;
                assert!(tries < 300, "the missing chunk was never asked for");
                sleep(Duration::from_millis(10)).await;
            }
            f.add(2);
        };
        tokio::join!(f.check(&range, first, last), feed);
        assert_eq!(f.preview.priority(), None);
    });
}

#[test]
fn every_video_type_is_served_as_what_it_is() {
    run(async {
        for (ext, mime) in [
            ("mov", "video/quicktime"),
            ("m4v", "video/mp4"),
            ("webm", "video/webm"),
            ("avi", "video/x-msvideo"),
            ("ts", "video/mp2t"),
            ("mkv", "video/x-matroska"),
            ("mp4", "video/mp4"),
        ] {
            let f = Fixture::new(&format!("Episode.{}", ext.to_uppercase())).await;
            assert_eq!(storage::order(&f.manifest), [(0, 0), (0, 1), (0, 2), (0, 3), (0, 4)]);
            assert!(f.preview.url().ends_with(&format!(".{ext}")));
            for i in [0, 1, 4] {
                f.add(i);
            }
            assert_eq!(ask(&f.preview.url(), "HEAD", None).await.header("content-type"), mime);
            f.check("bytes=-12", f.movie.len() - 12, f.movie.len() - 1).await;
        }
    });
}
