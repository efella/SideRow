use crate::muxer_core::{builder, companion, models::*, probe, runner};
use crate::timing;
use serde_json::{json, Value};
use std::{
    io::{self, BufRead, Write},
    path::Path,
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc,
    },
    time::Duration,
};

fn emit(id: &str, event: &str, data: Value) {
    let mut out = io::stdout().lock();
    let _ = writeln!(
        out,
        "{}",
        json!({"version":1,"jobId":id,"event":event,"data":data})
    );
    let _ = out.flush();
}

type Failure = Box<dyn std::error::Error + Send + Sync>;

async fn execute(id: &str, r: Value, stop: Arc<AtomicBool>) -> Result<Value, Failure> {
    match r["command"].as_str().unwrap_or("") {
        "hello" => Ok(json!({"name":"subbs-core","version":1})),
        "probe" => {
            let path = Path::new(r["path"].as_str().ok_or("Missing path")?);
            if !path.is_absolute() {
                return Err("Expected absolute path".into());
            }
            if path.is_dir() {
                return Ok(json!(companion::scan_season_folder(path)));
            }
            let binaries: BinaryPaths = serde_json::from_value(r["binaries"].clone())?;
            Ok(json!(probe::probe_media(&binaries.ffprobe, path)?))
        }
        "subtitles" | "align" => {
            let path = Path::new(r["path"].as_str().ok_or("Missing path")?);
            let binary = |name: &str| r["binaries"][name].as_str().map(Path::new);
            let tools = timing::tools::Tools {
                // Only needed for the sound, and for containers other than Matroska.
                ffmpeg: binary("ffmpeg"),
                ffprobe: binary("ffprobe"),
                stop: &stop,
            };
            // The work blocks, and cancel is still read meanwhile.
            tokio::task::block_in_place(|| {
                if r["command"] == "subtitles" {
                    return Ok(json!(timing::embedded_tracks(path, &tools, false)?));
                }
                let request: timing::Request = serde_json::from_value(r["align"].clone())?;
                let mut report = |share: f64| {
                    let data = json!({"percent":share * 100.0,"speed":null});
                    emit(id, "progress", data);
                };
                let outcome = timing::align_file(path, &request, &tools, &mut report)?;
                Ok(json!(outcome))
            })
        }
        "plan" | "mux" => {
            let mut job: MuxJobSpec = serde_json::from_value(r["job"].clone())?;
            job.id = id.into();
            if job.replace_original
                || !Path::new(&job.output_path).is_absolute()
                || Path::new(&job.output_path).exists()
            {
                return Err("Save As requires an unused absolute destination.".into());
            }
            if !matches!(
                job.output_container,
                ContainerFormat::Mkv
                    | ContainerFormat::Mp4
                    | ContainerFormat::M4v
                    | ContainerFormat::Mov
            ) || ContainerFormat::from_path(Path::new(&job.output_path))
                != Some(job.output_container)
            {
                return Err("Choose MKV, MP4, M4V or MOV with the matching extension.".into());
            }
            if !job
                .tracks
                .iter()
                .any(|t| t.enabled && t.track_type == TrackType::Video)
            {
                return Err("Keep at least one video track.".into());
            }
            if job
                .tracks
                .iter()
                .any(|t| t.enabled && t.subtitle_mode == Some(SubtitleMode::BurnIn))
                && r["binaries"]["burnIn"] != true
            {
                return Err("Burn-in requires verified libx264 and libass support.".into());
            }
            let plan = builder::preview_mux_plan(&job);
            for issue in &plan.issues {
                emit(id, "warning", json!(issue));
            }
            if r["command"] == "plan" {
                return Ok(json!(plan));
            }
            let binaries: BinaryPaths = serde_json::from_value(r["binaries"].clone())?;
            let path = runner::run_mux_job(
                &binaries,
                &job,
                stop,
                |p| emit(id, "progress", json!(p)),
                |_| {},
            )
            .await?;
            Ok(json!({"path":path}))
        }
        _ => Err("Unknown command".into()),
    }
}

pub async fn serve() {
    let mut active: Option<(String, Arc<AtomicBool>, tokio::task::JoinHandle<()>)> = None;
    let mut stop_at_end = false;
    for line in io::stdin().lock().lines().map_while(Result::ok) {
        let r: Value = serde_json::from_str(&line).unwrap_or_default();
        let id = r["jobId"].as_str().unwrap_or("").to_owned();
        if id.is_empty() || r["version"] != 1 {
            emit(&id, "error", json!("Expected version 1 and jobId"));
            continue;
        }
        if r["command"] == "cancel" {
            if let Some((key, flag, _)) = &active {
                if *key == id {
                    flag.store(true, Ordering::SeqCst);
                    continue;
                }
            }
            emit(&id, "error", json!("Unknown job"));
            continue;
        }
        let flag = Arc::new(AtomicBool::new(false));
        let mux = r["command"] == "mux";
        // These can take long, so they run beside this loop, which then sees a cancel.
        let long = mux || matches!(r["command"].as_str(), Some("subtitles" | "align"));
        if long && active.as_ref().is_some_and(|(_, _, h)| !h.is_finished()) {
            emit(&id, "error", json!("Already running"));
            continue;
        }
        let key = id.clone();
        let stop = flag.clone();
        let work = async move {
            match execute(&key, r, stop).await {
                Ok(data) => emit(&key, "completed", data),
                Err(e) if cancelled(&e) => emit(&key, "cancelled", Value::Null),
                Err(e) => emit(
                    &key,
                    "error",
                    match e.downcast_ref::<timing::Failure>() {
                        Some(failure) => json!(failure),
                        None => json!(e.to_string()),
                    },
                ),
            }
        };
        if long {
            let work = tokio::spawn(work);
            stop_at_end = !mux;
            active = Some((
                id,
                flag,
                tokio::spawn(async move {
                    // The crash has been written to stderr. Going on would leave the host waiting.
                    if work.await.is_err() {
                        std::process::exit(101);
                    }
                }),
            ));
        } else {
            work.await;
        }
    }
    if let Some((_, flag, handle)) = active {
        // Nobody is left to use the result. A mux still finishes its file.
        if stop_at_end {
            flag.store(true, Ordering::SeqCst);
            let _ = tokio::time::timeout(Duration::from_secs(2), handle).await;
            std::process::exit(0);
        }
        let _ = handle.await;
    }
}

fn cancelled(e: &Failure) -> bool {
    matches!(
        e.downcast_ref::<runner::RunnerError>(),
        Some(runner::RunnerError::Cancelled)
    ) || e
        .downcast_ref::<timing::Failure>()
        .is_some_and(|f| f.code == timing::Problem::Cancelled)
}

#[test]
fn containers() {
    for ext in ["mkv", "mp4", "m4v", "mov", "webm", "avi", "ts"] {
        let c = ContainerFormat::from_path(Path::new(&format!("a.{ext}"))).unwrap();
        assert_eq!(c.is_mp4_family(), matches!(ext, "mp4" | "m4v" | "mov"));
    }
}
