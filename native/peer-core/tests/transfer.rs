//! File transfers between real rooms over loopback.

mod common;

use std::{
    fs,
    io::{Read, Write},
    net::TcpStream,
    path::{Path, PathBuf},
    thread::sleep,
    time::{Duration, Instant},
};

use common::{bytes, first_file, mkv_with_index_at, pair, same, write, Peer};
use serde_json::{json, Value};
use siderow_peer::{disk::sha_hex, storage::CHUNK};

const CHUNK_LEN: usize = CHUNK as usize;

/// Asks the Early Start server for a range and returns the status line and body.
fn fetch(url: &str, range: &str) -> (String, Vec<u8>) {
    let (host, path) = url.strip_prefix("http://").unwrap().split_once('/').unwrap();
    let mut stream = TcpStream::connect(host).unwrap();
    write!(stream, "GET /{path} HTTP/1.1\r\nHost: {host}\r\nRange: bytes={range}\r\n\r\n").unwrap();
    let mut raw = Vec::new();
    stream.read_to_end(&mut raw).unwrap();
    let head = raw.windows(4).position(|w| w == b"\r\n\r\n").unwrap();
    let status = String::from_utf8_lossy(&raw[..head]).lines().next().unwrap().to_owned();
    (status, raw[head + 4..].to_vec())
}

fn files_under(dir: &Path, ext: &str) -> Vec<PathBuf> {
    let mut found = Vec::new();
    for entry in fs::read_dir(dir).unwrap().flatten() {
        let path = entry.path();
        if path.is_dir() {
            found.extend(files_under(&path, ext));
        } else if path.extension().is_some_and(|e| e == ext) {
            found.push(path);
        }
    }
    found
}

#[test]
fn a_movie_survives_a_pause_a_drop_and_a_resume() {
    let dir = tempfile::tempdir().unwrap();
    let data = bytes(CHUNK_LEN * 3 + 98_765);
    let video = write(dir.path().join("src/sample.mkv"), &data);
    let sub = write(dir.path().join("src/Français.srt"), "Subtitle test");
    let into = dir.path().join("in");
    fs::create_dir(&into).unwrap();
    let (host, guest) = pair(json!({}));

    host.transfer("offer", json!({"paths": [video, sub], "cap": 6}));
    let offer = guest.state("incoming");
    assert_eq!(offer["subs"], 1);
    guest.transfer("save", json!({"id": offer["id"], "directory": into, "include": true}));
    let moving = |t: &Value| t["state"] == "moving" && t["done"].as_u64().unwrap() >= CHUNK;
    let first = guest.wait_for("transfer", moving);
    assert_eq!(first["route"], "Direct");
    guest.transfer("pause", json!({"paused": true}));
    guest.state("paused");
    host.state("paused");
    let resumed = guest.count("transfer", |t| t["state"] == "checking");
    host.send(json!({"op": "drop"}));
    host.wait("lost");
    guest.wait("lost");
    host.wait("joined");
    guest.wait("joined");
    guest.transfer("pause", json!({"paused": false}));
    let done = guest.state("received");
    assert!(guest.count("transfer", |t| t["state"] == "checking") > resumed);
    // Nothing that was already verified may be fetched again.
    let least = first["done"].as_u64().unwrap();
    assert!(
        guest.count("transfer", |t| t["state"] == "received" && t["done"].as_u64() < Some(least))
            == 0
    );
    assert!(same(&first_file(&done), &data));
    assert_eq!(fs::read_to_string(done["files"][1].as_str().unwrap()).unwrap(), "Subtitle test");
    host.state("sent");

    // The other way round, without the subtitle.
    guest.transfer("offer", json!({"paths": [video, sub], "cap": 0}));
    let offer = host.state("incoming");
    let back = dir.path().join("back");
    fs::create_dir(&back).unwrap();
    host.transfer("save", json!({"id": offer["id"], "directory": back, "include": false}));
    let done = host.state("received");
    assert_eq!(done["files"].as_array().unwrap().len(), 1);
    assert!(same(&first_file(&done), &data));
}

/// Resume can be pressed while the room is still reconnecting. The repeated offer and its answer
/// still say "paused" then, and neither may undo it.
#[test]
fn resume_pressed_during_a_drop_is_kept() {
    for host_resumes in [false, true] {
        let dir = tempfile::tempdir().unwrap();
        let data = bytes(CHUNK_LEN * 3 + 4_321);
        let video = write(dir.path().join("src/sample.mkv"), &data);
        let into = dir.path().join("in");
        fs::create_dir(&into).unwrap();
        let (host, guest) = pair(json!({}));
        host.transfer("offer", json!({"paths": [video], "cap": 6}));
        let offer = guest.state("incoming");
        guest.transfer("save", json!({"id": offer["id"], "directory": into}));
        guest.wait_for("transfer", |t| t["state"] == "moving" && t["done"] != 0);
        guest.transfer("pause", json!({"paused": true}));
        guest.state("paused");
        host.state("paused");
        host.send(json!({"op": "drop"}));
        host.wait("lost");
        guest.wait("lost");
        let presser = if host_resumes { &host } else { &guest };
        presser.transfer("pause", json!({"paused": false}));
        host.wait("joined");
        assert!(same(&first_file(&guest.state("received")), &data));
        host.state("sent");
    }
}

/// Without a new press, a paused transfer stays paused after a drop.
#[test]
fn a_pause_outlives_a_drop() {
    let dir = tempfile::tempdir().unwrap();
    let data = bytes(CHUNK_LEN * 3 + 4_321);
    let video = write(dir.path().join("src/sample.mkv"), &data);
    let into = dir.path().join("in");
    fs::create_dir(&into).unwrap();
    let (host, guest) = pair(json!({}));
    host.transfer("offer", json!({"paths": [video], "cap": 6}));
    let offer = guest.state("incoming");
    guest.transfer("save", json!({"id": offer["id"], "directory": into}));
    guest.wait_for("transfer", |t| t["state"] == "moving" && t["done"] != 0);
    // An earlier resume must not count as an answer to a later drop.
    guest.transfer("pause", json!({"paused": true}));
    host.state("paused");
    guest.transfer("pause", json!({"paused": false}));
    guest.transfer("pause", json!({"paused": true}));
    host.state("paused");
    host.send(json!({"op": "drop"}));
    host.wait("lost");
    guest.wait("lost");
    host.wait("joined");
    guest.wait("joined");
    guest.state("paused");
    host.state("paused");
    sleep(Duration::from_millis(1500));
    assert_eq!(guest.count("transfer", |t| t["state"] == "received"), 0);
    guest.transfer("pause", json!({"paused": false}));
    assert!(same(&first_file(&guest.state("received")), &data));
}

#[test]
fn an_engine_that_dies_mid_transfer_resumes_from_disk() {
    let dir = tempfile::tempdir().unwrap();
    let data = bytes(CHUNK_LEN * 5);
    let video = write(dir.path().join("src/sample.mkv"), &data);
    let into = dir.path().join("in");
    fs::create_dir(&into).unwrap();
    let host = Peer::host(json!({}));
    let code = host.text("invite");
    let guest = Peer::guest("First run", &code);
    guest.wait("connected");
    host.transfer("offer", json!({"paths": [video], "cap": 8}));
    let offer = guest.state("incoming");
    guest.transfer("save", json!({"id": offer["id"], "directory": into}));
    guest.wait_for("transfer", |t| t["done"].as_u64().unwrap() >= CHUNK * 2);
    guest.stop();
    host.wait("lost");
    host.transfer("cancel", json!({}));

    let guest = Peer::guest("Second run", &code);
    host.wait_for("joined", |v| v["name"] == "Second run");
    host.transfer("offer", json!({"paths": [video], "cap": 0}));
    let offer = guest.state("incoming");
    guest.transfer("save", json!({"id": offer["id"], "directory": into}));
    guest.state("checking");
    let start = guest.wait_for("transfer", |t| t["state"] == "moving" && t["done"] != 0);
    assert!(start["done"].as_u64().unwrap() >= CHUNK * 2, "verified chunks were kept: {start}");
    assert!(same(&first_file(&guest.state("received")), &data));
}

#[test]
fn early_start_plays_at_a_quarter_and_jumps_the_queue_when_seeking() {
    let dir = tempfile::tempdir().unwrap();
    let data = bytes(CHUNK_LEN * 12 + 5);
    let video = write(dir.path().join("src/movie.mkv"), &data);
    let into = dir.path().join("in");
    fs::create_dir(&into).unwrap();
    let (host, guest) = pair(json!({}));
    host.transfer("offer", json!({"paths": [video], "cap": 14}));
    let offer = guest.state("incoming");
    guest.transfer("save", json!({"id": offer["id"], "directory": into, "threshold": 25}));
    let ready = guest.wait("preview");
    let (prefix, size) = (ready["prefix"].as_u64().unwrap(), ready["size"].as_u64().unwrap());
    assert!(prefix * 4 >= size && prefix < size, "opened at {prefix} of {size}");
    assert_eq!(ready["hash"], sha_hex(&data).to_uppercase());
    let url = ready["url"].as_str().unwrap();
    let (status, body) = fetch(url, "0-63");
    assert_eq!((status.as_str(), &body[..]), ("HTTP/1.1 206 Partial Content", &data[..64]));

    // Chunk 9 is far from downloaded. Asking for it must fetch it ahead of the ones in between.
    let at = CHUNK_LEN * 9 + 100;
    let (_, body) = fetch(url, &format!("{at}-{}", at + 9));
    assert_eq!(body, data[at..at + 10]);
    let done = guest.count("transfer", |t| t["state"] == "received");
    assert_eq!(done, 0, "the seek was answered before the download finished");
    assert!(same(&first_file(&guest.state("received")), &data));
    // The player may still be reading, so the server outlives the download until it is released.
    assert_eq!(fetch(url, "0-3").1, data[..4]);
    guest.transfer("release", json!({"id": offer["id"]}));
    sleep(Duration::from_millis(200));
    let host_port = url.strip_prefix("http://").unwrap().split('/').next().unwrap();
    assert!(TcpStream::connect(host_port).is_err());
}

#[test]
fn a_season_sends_subtitles_first_reuses_local_episodes_and_resumes() {
    let dir = tempfile::tempdir().unwrap();
    let into = dir.path().join("receiver");
    fs::create_dir(&into).unwrap();
    let mut episodes = Vec::new();
    for (n, ext) in ["avi", "MOV", "webm"].iter().enumerate() {
        let folder = dir.path().join(format!("sender/{n}"));
        let movie = bytes(CHUNK_LEN + 4096 + n);
        let subtitle = format!("1\n00:00:00,000 --> 00:00:01,000\nEpisode {}\n", n + 1);
        let video = write(folder.join(format!("Episode.{ext}")), &movie);
        let sub = write(folder.join("English.srt"), &subtitle);
        episodes.push((json!({"paths": [video, sub]}), movie, subtitle));
    }
    let reused = write(into.join("Already downloaded.M4V"), &episodes[2].1);
    let season: Vec<_> = episodes.iter().map(|e| e.0.clone()).collect();
    let (host, guest) = pair(json!({}));

    for resume in [false, true] {
        host.transfer("offer", json!({"season": season, "start": 1, "cap": 0}));
        let offer = guest.state("incoming");
        assert_eq!((&offer["count"], &offer["subs"]), (&json!(3), &json!(3)));
        guest.transfer(
            "save",
            json!({"id": offer["id"], "directory": into, "include": true, "threshold": 25}),
        );
        for index in [1, 2, 0] {
            let ready = guest.wait("episode");
            assert_eq!(ready["index"], index);
            let files: Vec<PathBuf> = serde_json::from_value(ready["files"].clone()).unwrap();
            assert_eq!(files.len(), 2);
            if index == 1 {
                assert_eq!(files_under(&into, "srt").len(), 3, "all subtitles come first");
            }
            if index == 2 {
                assert_eq!(files[0], dunce::canonicalize(&reused).unwrap());
            }
            assert!(same(&files[0], &episodes[index].1));
            assert!(same(&files[1], episodes[index].2.as_bytes()));
            let created: Vec<PathBuf> = ready["created"]
                .as_array()
                .unwrap()
                .iter()
                .map(|c| c["path"].as_str().unwrap().into())
                .collect();
            let expected = match (resume, index) {
                (true, _) => vec![],
                (false, 2) => files[1..].to_vec(),
                (false, _) => files,
            };
            assert_eq!(created, expected);
        }
        guest.state("received");
        host.state("sent");
    }
}

#[test]
fn three_guests_share_one_offer_one_cap_and_one_prepared_episode() {
    let dir = tempfile::tempdir().unwrap();
    let host = Peer::host(json!({}));
    let code = host.text("invite");
    let group: Vec<Peer> = ["Alex", "Derya", "Kai"].iter().map(|n| Peer::guest(n, &code)).collect();
    for _ in &group {
        host.wait("joined");
    }
    let folder = |name: &str, i: usize| {
        let path = dir.path().join(format!("{name}{i}"));
        fs::create_dir_all(&path).unwrap();
        path
    };

    let data = bytes(CHUNK_LEN * 3 + 1000);
    let video = write(dir.path().join("src/movie.mkv"), &data);
    let started = Instant::now();
    host.transfer("offer", json!({"paths": [video], "cap": 12, "temporary": true}));
    for (i, guest) in group.iter().enumerate() {
        let id = guest.state("incoming")["id"].clone();
        let save = json!({"id": id, "directory": folder("group", i), "threshold": 20});
        guest.transfer("save", save);
    }
    for guest in &group {
        assert!(same(&first_file(&guest.state("received")), &data));
        host.wait_for("releaseConsumer", |v| v == guest.id().as_str());
    }
    let least = 3.0 * data.len() as f64 / (12.0 * 1024.0 * 1024.0) * 0.8;
    assert!(started.elapsed().as_secs_f64() > least, "the cap covers all guests together");
    host.wait_for("transfer", |t| t["downloads"] == 3);
    host.state("sent");

    let season: Vec<Value> = (0..2)
        .map(|n| {
            let path = dir.path().join(format!("src/Show.S01E0{}.mkv", n + 1));
            json!({"paths": [write(path, bytes(200_000))], "lazy": n == 1})
        })
        .collect();
    let second = PathBuf::from(season[1]["paths"][0].as_str().unwrap());
    host.transfer("offer", json!({"season": season, "start": 0, "cap": 0, "temporary": true}));
    for (i, guest) in group.iter().enumerate() {
        let id = guest.state("incoming")["id"].clone();
        guest.transfer("save", json!({"id": id, "directory": folder("group", i)}));
        guest.wait_for("episode", |e| e["index"] == 0);
    }
    let request = host.wait("prepareEpisode");
    assert_eq!(request["index"], 1);
    host.transfer("prepared", json!({"id": request["id"], "index": 1, "path": second}));
    for guest in &group {
        let ready = guest.wait_for("episode", |e| e["index"] == 1);
        assert!(same(&first_file(&ready), &fs::read(&second).unwrap()));
        guest.state("received");
        host.wait_for("releaseConsumer", |v| v == guest.id().as_str());
    }
    host.state("sent");
    assert_eq!(host.count("prepareEpisode", |_| true), 1);

    host.transfer("offer", json!({"paths": [video], "temporary": true, "cap": 2}));
    for (i, guest) in group.iter().enumerate() {
        let id = guest.state("incoming")["id"].clone();
        guest.transfer("save", json!({"id": id, "directory": folder("drain", i)}));
        guest.wait_for("transfer", |t| t["state"] == "moving" && t["id"] == id);
    }
    host.send(json!({"op": "quiesce"}));
    host.wait("quiesced");
    for guest in &group {
        host.wait_for("releaseConsumer", |v| v == guest.id().as_str());
        guest.state("idle");
    }
    // Nothing holds the file any more, so it can be replaced. Windows would refuse otherwise.
    fs::rename(&video, dir.path().join("src/moved.mkv")).unwrap();
    fs::rename(dir.path().join("src/moved.mkv"), &video).unwrap();

    let targets = json!([group[0].id(), group[1].id()]);
    let offer = json!({"paths": [video], "targets": targets, "temporary": true});
    host.transfer("offer", offer);
    host.wait_for("consumers", |v| v.as_array().unwrap().len() == 2);
    group[0].state("incoming");
    host.send(json!({"op": "kick", "peerId": group[0].id()}));
    group[0].wait("kicked");
    host.wait_for("releaseConsumer", |v| v == group[0].id().as_str());
    let seen = group[2].count("transfer", |t| t["state"] == "incoming");
    group[1].stop();
    host.wait_for("releaseConsumer", |v| v == group[1].id().as_str());
    group[2].wait_for("roster", |r| r["members"].as_array().unwrap().len() == 2);
    assert_eq!(seen, 3, "a targeted offer reached someone else");
}

#[test]
fn kicking_a_dropped_guest_also_ends_their_paused_transfer() {
    let dir = tempfile::tempdir().unwrap();
    let movie = write(dir.path().join("movie.mkv"), bytes(200_000));
    let (host, guest) = pair(json!({}));
    host.transfer("offer", json!({"paths": [movie]}));
    guest.state("incoming");
    let id = guest.id();
    host.send(json!({"op": "drop", "peerId": id}));
    host.wait_for("left", |v| v == id.as_str());
    host.state("waiting");
    host.send(json!({"op": "kick", "peerId": id}));
    host.state("idle");
    guest.wait("kicked");
    assert_eq!(host.count("joined", |_| true), 1, "automatic retries stay blocked");
}

#[test]
fn subtitles_go_both_ways_and_other_files_are_refused() {
    let dir = tempfile::tempdir().unwrap();
    let (host, guest) = pair(json!({"capacity": 4}));
    for (from, to, name) in [(&host, &guest, "host.en.srt"), (&guest, &host, "guest.tr.ass")] {
        let text = format!("from {name}");
        let path = write(dir.path().join(name), &text);
        from.transfer("offer", json!({"subOnly": true, "paths": [path], "names": [name]}));
        let offer = to.wait_for("transfer", |t| t["state"] == "incoming");
        assert_eq!((&offer["title"], &offer["subOnly"]), (&json!(name), &json!(true)));
        let into = dir.path().join(format!("in-{name}"));
        to.transfer(
            "save",
            json!({"id": offer["id"], "directory": into, "peerId": offer["fromPeerId"]}),
        );
        assert!(same(&first_file(&to.state("received")), text.as_bytes()));
        from.state("sent");
    }
    let bad = write(dir.path().join("bad.exe"), "MZbad");
    host.transfer("offer", json!({"subOnly": true, "paths": [bad], "names": ["bad.exe"]}));
    let refused = host.state("idle");
    assert!(refused["detail"].as_str().unwrap().contains("Unsafe"), "{refused}");
    host.frame("state", json!({"seq": 77}));
    assert_eq!(guest.wait("message")["seq"], 77);
}

#[test]
fn an_episode_with_32_turkish_subtitles_arrives_whole() {
    let dir = tempfile::tempdir().unwrap();
    let mut paths = vec![write(dir.path().join("src/Şölen.S02E01.mkv"), bytes(4096))];
    let mut names = vec!["Şölen.S02E01.mkv".to_owned()];
    for i in 1..=32 {
        let ext = ["vtt", "srt", "ass"][i % 3];
        let name = format!("Şölen.S02E01.{i}.İngilizce.{ext}");
        paths.push(write(dir.path().join("src").join(&name), format!("Sub {i}")));
        names.push(name);
    }
    let into = dir.path().join("in");
    fs::create_dir(&into).unwrap();
    let (host, guest) = pair(json!({}));
    host.transfer("offer", json!({"paths": paths, "names": names}));
    let offer = guest.state("incoming");
    assert_eq!((&offer["subs"], &offer["title"]), (&json!(32), &json!("Şölen.S02E01.mkv")));
    guest.transfer("save", json!({"id": offer["id"], "directory": into, "include": true}));
    assert_eq!(guest.state("received")["files"].as_array().unwrap().len(), 33);
    host.state("sent");

    let season: Vec<Value> = (1..=8)
        .map(|n| {
            let video = write(dir.path().join(format!("src/Show.S02E0{n}.mkv")), bytes(1024 + n));
            let sub = write(dir.path().join(format!("src/Show.S02E0{n}.tr.srt")), "Merhaba");
            json!({"paths": [video, sub]})
        })
        .collect();
    host.transfer("offer", json!({"season": season, "start": 0}));
    let offer = guest.state("incoming");
    assert_eq!((&offer["count"], &offer["subs"]), (&json!(8), &json!(8)));
    guest.transfer("cancel", json!({"id": offer["id"]}));
    host.state("idle");
}

#[test]
fn a_changed_source_stops_the_transfer_with_a_reason() {
    let dir = tempfile::tempdir().unwrap();
    let video = write(dir.path().join("movie.mkv"), bytes(CHUNK_LEN + 10));
    let (host, guest) = pair(json!({}));
    host.transfer("offer", json!({"paths": [video]}));
    let offer = guest.state("incoming");
    write(video, bytes(CHUNK_LEN + 10));
    guest.transfer("save", json!({"id": offer["id"], "directory": dir.path()}));
    both_name_the_file(&host, &guest, "changed");
}

/// Stopping because of the source file tells both people which file and why.
fn both_name_the_file(host: &Peer, guest: &Peer, reason: &str) -> Value {
    let (sender, receiver) = (host.state("idle"), guest.state("idle"));
    for side in [&sender, &receiver] {
        assert_eq!((&side["reason"], &side["file"]), (&json!(reason), &json!("movie.mkv")));
        assert!(side["detail"].as_str().unwrap().contains("movie.mkv"), "{side}");
    }
    receiver
}

/// Starts sending `movie.mkv` and waits until the first chunk has arrived.
fn sending(data: &[u8]) -> (tempfile::TempDir, PathBuf, Peer, Peer) {
    let dir = tempfile::tempdir().unwrap();
    let video = write(dir.path().join("drive/films/movie.mkv"), data);
    let into = dir.path().join("in");
    fs::create_dir(&into).unwrap();
    let (host, guest) = pair(json!({}));
    host.transfer("offer", json!({"paths": [video], "cap": 8}));
    let offer = guest.state("incoming");
    guest.transfer("save", json!({"id": offer["id"], "directory": into}));
    guest.wait_for("transfer", |t| t["state"] == "moving" && t["done"].as_u64() >= Some(CHUNK));
    (dir, video, host, guest)
}

#[test]
fn a_source_that_disappears_stops_the_transfer_and_both_sides_say_why() {
    for (whole_folder, reason) in [(false, "missing"), (true, "disconnected")] {
        let data = bytes(CHUNK_LEN * 6);
        let (dir, video, host, guest) = sending(&data);
        if whole_folder {
            fs::remove_dir_all(dir.path().join("drive")).unwrap();
        } else {
            fs::remove_file(&video).unwrap();
        }
        let stopped = both_name_the_file(&host, &guest, reason);
        // The part that arrived is still there, and a second try goes on from it.
        let part = PathBuf::from(stopped["partials"][0].as_str().unwrap());
        assert!(part.exists());
        write(video.clone(), &data);
        host.transfer("offer", json!({"paths": [video]}));
        let offer = guest.state("incoming");
        let into = dir.path().join("in");
        guest.transfer("save", json!({"id": offer["id"], "directory": into}));
        let first = guest.wait_for("transfer", |t| t["state"] == "moving" && t["done"] != 0);
        assert!(first["done"].as_u64() >= Some(CHUNK));
        let done = guest.state("received");
        assert!(same(&first_file(&done), &data) && !part.exists());
        assert!(done["partials"].is_null());
    }
}

#[test]
fn a_source_that_is_back_in_time_does_not_stop_the_transfer() {
    let data = bytes(CHUNK_LEN * 5);
    let (_dir, video, host, guest) = sending(&data);
    let aside = video.with_extension("moved");
    fs::rename(&video, &aside).unwrap();
    sleep(Duration::from_millis(700));
    fs::rename(&aside, &video).unwrap();
    // A read may have failed in between. The one after it has to find the file again.
    let ended = guest.wait_for("transfer", |t| t["state"] == "received" || t["state"] == "idle");
    if ended["state"] == "received" {
        assert!(same(&first_file(&ended), &data));
    } else {
        assert_eq!(ended["reason"], "missing");
        assert_eq!(host.state("idle")["reason"], "missing");
    }
}

/// The subtitle editor's **Replace original** needs the file to itself. A transfer that is paused
/// must not hold it.
#[test]
fn the_original_can_be_replaced_while_its_transfer_is_paused() {
    let (_dir, video, host, guest) = sending(&bytes(CHUNK_LEN * 6));
    host.transfer("pause", json!({"paused": true}));
    guest.state("paused");
    host.state("paused");
    // A read that had already begun when the pause came is over after this.
    sleep(Duration::from_millis(300));
    let mut exclusive = fs::OpenOptions::new();
    exclusive.read(true).write(true);
    #[cfg(windows)]
    std::os::windows::fs::OpenOptionsExt::share_mode(&mut exclusive, 0);
    drop(exclusive.open(&video).expect("nobody else has the file open"));
    let replacement = write(video.with_extension("new"), bytes(CHUNK_LEN * 6));
    fs::rename(&replacement, &video).unwrap();
    // The folder can be renamed too, which an open file would prevent on Windows.
    let (folder, other) = (video.parent().unwrap(), video.parent().unwrap().with_extension("x"));
    fs::rename(folder, &other).unwrap();
    fs::rename(&other, folder).unwrap();
    host.transfer("pause", json!({"paused": false}));
    both_name_the_file(&host, &guest, "changed");
}

#[test]
fn early_start_opens_with_the_index_and_the_sender_hears_what_has_arrived() {
    let dir = tempfile::tempdir().unwrap();
    let (data, at) = mkv_with_index_at(CHUNK_LEN * 8 + 5, CHUNK_LEN * 3);
    assert_eq!((at / CHUNK_LEN, (data.len() - 1) / CHUNK_LEN), (8, 11));
    let video = write(dir.path().join("src/movie.mkv"), &data);
    let into = dir.path().join("in");
    fs::create_dir(&into).unwrap();
    let (host, guest) = pair(json!({}));
    host.transfer("offer", json!({"paths": [video], "cap": 10}));
    let offer = guest.state("incoming");
    guest.transfer("save", json!({"id": offer["id"], "directory": into, "threshold": 25}));
    let ready = guest.wait("preview");
    let index = json!([8 * CHUNK, 9 * CHUNK]);
    assert_eq!(ready["ranges"], json!([[0, 3 * CHUNK], index]));
    let heard = host.wait("ranges");
    assert_eq!(heard["peerId"], guest.id().as_str());
    assert_eq!(heard["hash"], sha_hex(&data).to_uppercase());
    assert_eq!((&heard["size"], &heard["ranges"]), (&json!(data.len()), &ready["ranges"]));
    host.wait_for("ranges", |r| r["ranges"][0][1].as_u64() >= Some(5 * CHUNK));
    assert!(same(&first_file(&guest.state("received")), &data));
    // Nothing is left to show once the guest has it all.
    host.wait_for("ranges", |r| r["ranges"].is_null());
    let heard = host.count("ranges", |_| true);
    assert!(heard <= 9, "{heard} messages for a five second download");
}

#[test]
fn a_cancelled_download_can_be_deleted_while_the_room_is_open() {
    let (_dir, _, host, guest) = sending(&bytes(CHUNK_LEN * 6));
    guest.transfer("cancel", json!({}));
    let parts = guest.state("idle")["partials"].clone();
    let part = PathBuf::from(parts[0].as_str().unwrap());
    assert!(part.exists());
    assert!(host.state("idle")["partials"].is_null(), "the sender has nothing to delete");
    let answer = siderow_peer::partials::answer(&json!({"action": "delete", "files": parts}));
    assert!(answer["freed"].as_u64() >= Some(CHUNK), "{answer}");
    assert!(!part.exists());
}
