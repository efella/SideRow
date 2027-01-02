//! Runs the real helper with this same program in place of ffmpeg and ffprobe, so that the sound of
//! a made-up film can be used on every system, and so that a tool can hang or fail on purpose.

#[path = "../src/timing/cues.rs"]
#[allow(dead_code, unused_imports)]
mod cues;
#[path = "../src/timing/testing.rs"]
mod testing;

use cues::Interval;
use serde_json::{json, Value};
use std::{
    env, fs,
    io::{BufRead, BufReader, Write},
    net::{TcpListener, TcpStream},
    path::Path,
    process::{Child, ChildStdin, Command, Stdio},
    sync::mpsc,
    thread,
    time::{Duration, Instant},
};

const MINUTES: i64 = 42;
const LATE: i64 = 3_700;

/// Acts as ffmpeg or ffprobe. The path of the video says what should happen.
fn tool(args: &[String]) -> ! {
    let after = |name: &str| args.iter().position(|a| a == name).map(|i| &args[i + 1]);
    let all = args.join(" ");
    if all.contains("hang") && after("-f").is_some() {
        // The test sees that this program has ended when the connection closes.
        let port = env::var("SIDEROW_TEST_PORT").unwrap();
        let _open = TcpStream::connect(format!("127.0.0.1:{port}")).unwrap();
        thread::sleep(Duration::from_secs(120));
        std::process::exit(1);
    }
    if all.contains("broken") && after("-f").is_some() {
        eprintln!("first line\nDecoder not found");
        std::process::exit(1);
    }
    if after("-select_streams").is_some_and(|s| s == "s") {
        println!("{{\"streams\":[],\"packets\":[]}}");
        std::process::exit(0);
    }
    if after("-select_streams").is_some() {
        let streams = if all.contains("silent") {
            json!([])
        } else {
            json!([{"channel_layout":"stereo"},{"channel_layout":"5.1(side)"}])
        };
        let seconds = if all.contains("clip") {
            90
        } else {
            MINUTES * 60
        };
        println!(
            "{}",
            json!({"streams":streams,"format":{"duration":seconds.to_string()}})
        );
        std::process::exit(0);
    }
    // Only the second track has the speech of the film.
    let film = match after("-map").unwrap().as_str() {
        "0:a:1" if after("-af").unwrap().contains("FC") => testing::film(3, MINUTES),
        _ => Vec::new(),
    };
    let millis = |name| (after(name).unwrap().parse::<f64>().unwrap() * 1000.0) as i64;
    let bytes: Vec<u8> = testing::sound(&film, millis("-ss"), millis("-t"))
        .iter()
        .flat_map(|s| s.to_le_bytes())
        .collect();
    std::io::stdout().write_all(&bytes).unwrap();
    std::process::exit(0);
}

struct Helper {
    child: Child,
    input: Option<ChildStdin>,
    events: mpsc::Receiver<Value>,
}

impl Helper {
    fn start(port: u16) -> Self {
        let mut child = Command::new(env!("CARGO_BIN_EXE_subbs-core"))
            .env("SIDEROW_TEST_TOOL", "1")
            .env("SIDEROW_TEST_PORT", port.to_string())
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .spawn()
            .unwrap();
        let out = BufReader::new(child.stdout.take().unwrap());
        let (send, events) = mpsc::channel();
        thread::spawn(move || {
            for line in out.lines().map_while(Result::ok) {
                let _ = send.send(serde_json::from_str(&line).unwrap());
            }
        });
        Self {
            input: child.stdin.take(),
            child,
            events,
        }
    }

    fn send(&mut self, request: &Value) {
        writeln!(self.input.as_mut().unwrap(), "{request}").unwrap();
    }

    /// The last event of the request, after any progress.
    fn answer(&self) -> (String, Value) {
        loop {
            let event = self.events.recv_timeout(Duration::from_secs(60)).unwrap();
            let name = event["event"].as_str().unwrap().to_owned();
            if name != "progress" {
                return (name, event["data"].clone());
            }
        }
    }
}

impl Drop for Helper {
    fn drop(&mut self) {
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

fn request(subtitle: &Path, video: &Path, track: usize, tool: &Path) -> Value {
    json!({"version":1,"jobId":"a","command":"align","path":subtitle,
        "binaries":{"ffmpeg":tool,"ffprobe":tool},
        "align":{"video":video,"references":[],"sound":{"path":video,"index":track}}})
}

fn write_srt(path: &Path, cues: &[Interval]) {
    let time = |t: i64| {
        let (s, ms) = (t / 1000, t % 1000);
        format!("{:02}:{:02}:{:02},{ms:03}", s / 3600, s / 60 % 60, s % 60)
    };
    let text: String = cues
        .iter()
        .enumerate()
        .map(|(i, c)| format!("{i}\n{} --> {}\nLine\n\n", time(c.start), time(c.end)))
        .collect();
    fs::write(path, text).unwrap();
}

fn main() {
    let args: Vec<String> = env::args().skip(1).collect();
    if env::var_os("SIDEROW_TEST_TOOL").is_some() {
        tool(&args);
    }
    let dir = tempfile::tempdir().unwrap();
    let me = env::current_exe().unwrap();
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let port = listener.local_addr().unwrap().port();
    let subtitle = dir.path().join("late.srt");
    let film = testing::film(3, MINUTES);
    write_srt(
        &subtitle,
        &testing::spoil(&testing::translation(&film, 4), 1.0, -LATE),
    );
    let video = |name: &str| {
        let path = dir.path().join(format!("{name}.mp4"));
        fs::write(&path, "made up").unwrap();
        path
    };
    let ask = |name: &str, track: usize, tool: &Path| {
        let mut helper = Helper::start(port);
        helper.send(&request(&subtitle, &video(name), track, tool));
        helper.answer()
    };

    let (event, data) = ask("film", 1, &me);
    assert_eq!(
        (event.as_str(), &data["status"]),
        ("completed", &json!("aligned")),
        "{data}"
    );
    assert!(
        (data["offsetMs"].as_i64().unwrap() + LATE).abs() < 200,
        "{data}"
    );
    assert_eq!(data["reference"]["sound"]["parts"], 5, "{data}");
    println!("sound of the chosen track: ok");

    for (name, track, status) in [
        ("film", 0, "littleSpeech"),
        ("silent", 0, "noSound"),
        ("clip", 1, "videoTooShort"),
    ] {
        let (event, data) = ask(name, track, &me);
        assert_eq!(
            (event.as_str(), &data["status"]),
            ("completed", &json!(status)),
            "{data}"
        );
    }
    let (event, data) = ask("broken", 1, &me);
    assert_eq!(
        (event.as_str(), &data["code"]),
        ("error", &json!("video")),
        "{data}"
    );
    assert!(
        data["message"]
            .as_str()
            .unwrap()
            .contains("Decoder not found"),
        "{data}"
    );
    let (event, data) = ask("film", 1, &dir.path().join("nothing-here"));
    assert_eq!(
        (event.as_str(), &data["code"]),
        ("error", &json!("tools")),
        "{data}"
    );
    println!("each failure has its own name: ok");

    // Cancelled by a message, and by the app that ends.
    for message in [true, false] {
        let mut helper = Helper::start(port);
        helper.send(&request(&subtitle, &video("hang"), 1, &me));
        let (mut tool, _) = listener.accept().unwrap();
        let started = Instant::now();
        if message {
            helper.send(&json!({"version":1,"jobId":"a","command":"cancel"}));
            assert_eq!(helper.answer().0, "cancelled");
        } else {
            helper.input = None;
            helper.child.wait().unwrap();
        }
        tool.set_read_timeout(Some(Duration::from_secs(20)))
            .unwrap();
        // Reading ends, with or without an error, when the program is gone. A timeout is a failure.
        let ended = std::io::Read::read(&mut tool, &mut [0]);
        let waiting = ended.as_ref().is_err_and(|e| {
            use std::io::ErrorKind::{TimedOut, WouldBlock};
            matches!(e.kind(), TimedOut | WouldBlock)
        });
        assert!(!waiting, "the tool still runs");
        assert!(
            started.elapsed() < Duration::from_secs(5),
            "{:?}",
            started.elapsed()
        );
        // Nothing is answered any more that someone could use.
        while let Ok(event) = helper.events.recv_timeout(Duration::from_millis(100)) {
            assert_ne!(event["event"], "completed", "{event}");
        }
    }
    println!("nothing runs on after a cancel: ok");
}
