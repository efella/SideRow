# SideRow Localization Glossary & Translator Guide

This file is a developer/translator reference and is **excluded** from embedded resources in `SideRow.Desktop.csproj`.

## Product Voice & Register
- **Tone:** Modern, clear, concise desktop media-app UI (think VLC, Discord, Spotify, native Windows/macOS apps).
- **No literal translationese:** Adapt English idioms into what a native speaker would actually expect to read in a desktop app.
- **No bloat or marketing fluff:** Keep buttons, tabs, menus, and status badges short so they fit compact layouts (especially in `de`, `ru`, `fr`, `es`, `hi`, `te`, `tr`).

## Domain Terms
- **Early Start:** Starting video playback immediately while a P2P file transfer is still downloading in the background (once enough verified data is buffered).
- **Soft catch-up / Drift correction:** Subtle ±3% playback speed adjustment (`0.97x` / `1.00x` / `1.03x`) used to keep peers synchronized without jarring seeks.
- **Manual offset:** A per-viewer timing shift in milliseconds (`±ms`) to compensate for different video cuts, intros, or studio logos.
- **Frame compare:** Exchanging a still JPEG snapshot of the current video frame between peers so they can visually confirm cut alignment.
- **Host-only controls:** Room permission restricting play/pause/seek/playlist controls to the room host (guests can still watch, chat, and send emoji reactions).
- **Ready check:** A quick group poll started by the host to verify everyone in the room is ready before pressing play.
- **Mux / Embed subtitles:** Packing external subtitle files into a video container via `subbs-core` (lossless stream copy where possible).
- **Direct P2P / Relay:** Connection path between peers—direct UDP peer-to-peer vs encrypted relay fallback when NAT/VPN/hotspot blocks direct traffic.
- **Up Next:** Auto-advance card shown near the end of an episode or playlist item with a short countdown.
- **Room Playlist:** Ordered shared queue supporting both series episodes and arbitrary movies/videos from different folders.
- **Night Mode:** Dynamic audio compression filter that lowers loud explosions and boosts quiet dialogue.
- **A–B loop:** Repeating playback between a marked start point (`A`) and end point (`B`).
- **Sync & Playback Stats (`Shift+I`):** Live technical telemetry overlay showing path, RTT, drift, catch-up rate, offset, buffer, codecs, and auto-crop state.

## Placeholder & Token Rules
1. **Preserve every `{placeholder}` token verbatim** (e.g., `{version}`, `{count}`, `{name}`, `{ms}`, `{percent}`, `{done}`, `{total}`, `{eta}`, `{speed}`, `{port}`, `{path}`, `{id}`, `{time}`, `{ready}`). Reorder placeholders naturally to match each language's grammar (SOV, RTL, etc.).
2. **Preserve brand and technical tokens:** `SideRow`, `Discord`, `SR1-`, `LibVLC`, `Iroh`, `P2P`, `RTT`, `FPS`, `MSIX`, `SHA-256`, `EQ`, `UDP`, `UPnP`, `NAT-PMP`, `MKV`, `MP4`, `AVI`, `TS`, `WebM`, `SRT`, `ASS`, `SSA`, `VTT`, `SDH`, `FFmpeg`, `ffprobe`, `libx264`, `ms`, `MiB/s`, `GiB`, `MiB`, `KiB`, `MB`, `Microsoft Store`, `Finder`, `Apple Silicon`, `n0`.
3. **Access keys (`_`):** Omit `_` mnemonics in non-Latin scripts where appropriate, or keep clean menu names without stray underscores.
4. **Short UI length targets:**
   - Buttons / pills: 1–3 short words (avoid wrapping).
   - Menu items: 1–4 short words.
   - Tooltips & hints: clear, concise 1–2 sentences max.
5. **RTL locales (`ar`, `ur`):** Write natural Modern Standard Arabic / natural standard Urdu. Keep technical acronyms (`P2P`, `RTT`, `SHA-256`, `SR1-`, `ms`, `SideRow`) intact; the UI explicitly locks numeric columns, invite codes, timelines, and sliders to LTR.
6. **100% completion:** Every key in `en.json` must be translated—zero missing keys, zero extra keys, zero empty strings, zero `TODO`s.
