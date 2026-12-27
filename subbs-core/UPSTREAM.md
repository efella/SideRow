# Subbs core

Vendored from [efella/Subbs](https://github.com/efella/Subbs/tree/c372fd8eb310bc6a4922145431a04d57ae9b8b36/src-tauri/src/muxer_core), version 0.2.0, commit c372fd8eb310bc6a4922145431a04d57ae9b8b36. The original MIT license is included. This crate builds independently with Cargo.lock and has no Tauri or standalone Subbs runtime dependency.

Local changes add the stdio host, isolated platform functions, cancellation and staging without replacement, AVI/TS inputs, MOV family handling, chapter removal, subtitle conversions, compatibility checks and subtitle timing (`src/timing`, written for SideRow under the same MIT license). SideRow owns binary discovery and scheduling.

## Protocol v1

Send UTF-8 JSON objects, one per line, with version 1, a nonempty string jobId and command. Responses carry version, jobId, event and data. A process accepts one active mux. The desktop uses a fresh process for each operation and keeps stdin open through the terminal event.

- hello returns the protocol version.
- probe takes an absolute path and binaries {ffmpeg, ffprobe}. A directory returns season matches.
- plan and mux take job (camelCase MuxJobSpec in models.rs) and binaries. Set binaries.burnIn only after checking libx264 and libass. Use replaceOriginal=false and a fresh absolute outputPath. The host chooses the staging name and publishes it with overwrite disabled.
- subtitles takes an absolute video path and lists its embedded subtitle tracks. align takes an absolute subtitle path and align {video, references, embeddedIndex}, compares the times with each reference and returns status aligned, noMatch, tooShort or noReference. An aligned result has scale and offsetMs, to be used as time × scale + offsetMs. Matroska files are read directly. Other containers need binaries.ffprobe, which is otherwise optional here.
- cancel uses the active jobId. Events include warning, progress and terminal completed, cancelled or error. Only argv is executed. The display command is informational.
