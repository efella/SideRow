# SideRow architecture

SideRow `1.1.0` is a desktop application for Windows x64 (`SideRow.Desktop.exe`), Apple Silicon macOS (`SideRow.app`, bundle ID `com.efella.siderow`), and Linux x64 (AppImage).

## Repository layout

    SideRow.slnx                  Solution file
    src/SideRow.Desktop/          Avalonia UI, LibVLC playback, library, room sync, Discord IPC
    native/peer-core/             Rust room engine: Iroh networking, room codes and transfers
    subbs-core/                   Rust helper for media inspection, muxing and subtitle timing
    packaging/                    Platform build scripts, Inno Setup installer, licenses
    docs/docs-anchors.json        Help topics shared by the app and the docs site
    tests/                        Unit, mux, playback, room and cross-machine tests
    .github/workflows/            CI and release workflows

## Process boundaries and runtime paths

- **Desktop process (`src/SideRow.Desktop`):** .NET 10, Avalonia UI, LibVLCSharp.Avalonia 3.10.2, and dynamically loaded LibVLC (3.0.24 is bundled on Windows and macOS; Linux uses the system `libvlc`). Owns UI state, local playback, media fingerprinting, library indexing, room coordination, and Discord IPC.
- **Room engine (`native/peer-core`):** A Rust library loaded into the desktop process (`siderow_peer.dll`, `libsiderow_peer.dylib` or `libsiderow_peer.so`), built on the `iroh` 1.2.0 and `mainline` 8.0.1 crates. Up to version 1.0 this was a separate Node.js process. Rooms run inside the app, so SideRow has no helper process while you watch together. See [The room engine](#the-room-engine).
- **Media helper (`subbs-core`):** Bundled Rust binary (`subbs-core.exe` on Windows, `subbs-core` on macOS and Linux) derived from `efella/Subbs`, invoked for stream inspection, subtitle encoding detection, subtitle timing, and mux planning. It runs for one request and exits. On **Cancel** the helper ends the FFmpeg it started and then itself. SideRow ends it by force when that takes more than two seconds. FFmpeg and ffprobe are external, optional CLI tools configured or downloaded explicitly under **Preferences → Tools**.

Local state paths:

- Windows preferences: `%APPDATA%\SideRow`
- Windows data, playback history, logs, and caches: `%LOCALAPPDATA%\SideRow`
- macOS preferences and app data: `~/Library/Application Support/SideRow`
- macOS caches: `~/Library/Caches/SideRow`
- Linux preferences: `$XDG_CONFIG_HOME/SideRow` or `~/.config/SideRow`
- Linux data: `$XDG_DATA_HOME/SideRow` or `~/.local/share/SideRow`
- Linux caches: `$XDG_CACHE_HOME/SideRow` or `~/.cache/SideRow`
- Snapshots: `Pictures/SideRow`
- Managed downloads: `SideRow/` subfolder indexed by `.siderow-library.json`

## The room engine

`PeerEngine.cs` loads the library through four C functions:

| Function | What it does |
| --- | --- |
| `siderow_peer_abi_version` | Returns the interface version. The app checks it before anything else and refuses a library that does not match. |
| `siderow_peer_create` | Starts an engine and returns a handle. Takes a callback and a context pointer. |
| `siderow_peer_send` | Queues one command as UTF-8 JSON. The bytes are copied before it returns. |
| `siderow_peer_destroy` | Leaves the room, closes connections and frees the handle. |

- Commands and events are the JSON messages the 1.0 process exchanged over its pipes. Media bytes never cross this interface.
- Events arrive one at a time on an engine thread, and the app moves them to the UI thread. The event bytes belong to the engine and are only valid during the callback. No event arrives after `siderow_peer_destroy` returns, so the app frees the callback context after that.
- The handle is a .NET `SafeHandle`, so it is released once even if the room closes while a command is being sent.
- Every entry point catches Rust panics. A panic ends the room with an error the user can see, and playback continues.
- One room has one engine thread that owns its state. Hashing and file access run on blocking threads.
- The `test-hooks` Cargo feature adds commands that cut or silence connections. It builds into `bin/test-hooks/`, separate from the library that ships.
- The wire formats of `siderow/1` and `siderow/files/1` are the ones from 1.0. `tests/golden.rs` compares codes, keys, invites and manifests with values recorded from the 1.0 engine.

## Pairing and authorization (`siderow/1`)

- Control traffic uses the ALPN protocol identifier `siderow/1` over encrypted, authenticated Iroh QUIC streams with a 4-byte big-endian length prefix (up to 8192 UTF-8 bytes per frame).
- **Room codes:** Online rooms use a 12-character code (`XXXX-XXXX-XXXX`). The host derives hourly keys from it with scrypt and publishes its encrypted endpoint record as a signed BEP 44 item on Mainline DHT (`code.rs` and `discovery.rs`). See [SECURITY.md](SECURITY.md) for the parameters. `SR1-` invites are the direct fallback and are also used for Discord.
- Creating a room generates an ephemeral Iroh endpoint key, a room ID, and a random invite secret. `SR1-` invites expire after 10 minutes (hosts can call `renewInvite` before expiry without disconnecting existing guests).
- **Invite formats:** Both formats use the `SR1-` prefix.
  - Full JSON invite (up to 2048 chars): base64url-encoded JSON containing room ID, host endpoint ID, expiry, invite secret, and optional relay hint.
  - Compact binary invite (up to 128 chars): compact binary encoding designed to fit Discord `secrets.join` limits (default relays or a short custom relay URL).
- Guests pin the invited host key in QUIC/TLS and prove possession of the invite secret with an HMAC challenge. Guests with a valid secret join directly by default. When **Approve before joining** is on, they wait in a queue until the host accepts them, optionally after comparing joining IDs out of band. The host can also lock the room, rotate the code, or kick a peer to block its endpoint for the session.
- Control uses the managed n0 relay preset by default, or an explicit HTTPS custom relay URL configured identically on all devices (plus optional fixed Host UDP port and UPnP/NAT-PMP).

## Finding a direct path

- `router.rs` maps a port on the router with UPnP, PCP, or NAT-PMP only if the router has a public address. It maps a spare port first to find out. Behind a second NAT, which many internet providers run, a mapped port cannot be reached. It also changes the port the router sends from, so the address the other side was given stops working and the connection stays on the relay. This runs only when the host turned the setting on. iroh's own port mapping, which is on by default, is turned off for rooms and transfers.
- `paths::transport` keeps QUIC packets at 1200 bytes. iroh tries larger ones by default. On an iPhone hotspot in our tests, most of the larger packets were lost and iroh took 15 to 40 seconds to go back to 1200.

## Direct and relay status

- `paths.rs` subscribes to Iroh's path events for each connection and reports a change to the app as soon as it happens. iroh keeps its relay connection open as a backup after it finds a direct path, so the question is only whether a direct path is open. If one is, the connection counts as `Direct`.
- A host sees one status for the room: **Direct**, **Relay**, or **Direct and relay** when guests differ.

## Multi-peer room sync

- Each accepted guest has an independent transport epoch, control stream, and sequence gate tracked by `RoomRoster.cs`.
- Guests send explicit user intents (`play`, `pause`, `seek`, `setRate`, `syncNow`) to the host. The host sequences intents, increments the monotonic revision, and broadcasts authoritative state frames.
- Clocks are sampled using ping/pong RTT measurements. Playback estimates extrapolate at most 400 ms from observed LibVLC samples.
- **Drift correction:** Ignore initial decoder settling and small jitter. For moderate drift, apply a soft `±3%` rate nudge (1.03× if behind, 0.97× if ahead) and restore base speed once converged. For larger drift, Sync Now, or failed rate convergence, issue a direct seek.
- **Short drops:** `ReconnectGrace.cs` gives a lost connection 5 seconds, counted from the last message that arrived. Playback continues and only the room status changes. A silent connection counts as dropped after 2 seconds. If the guest is back in time and the room state is unchanged, both players continue without a pause. After 5 seconds both sides pause and show a warning.
- **Resuming together:** When the host opens a file with a saved position, `MainWindow.RoomResume.cs` offers it on the host's screen. The choice goes out as a normal seek, so guests follow it like any other. A guest's own saved position is not used in a room.
- **Next episode for guests:** `NearbyEpisodes.cs` looks in the folder of the file the guest has open and in the season folders next to it, in addition to the library and downloads. It compares fingerprints first, then the show name and episode number.
- **File matching:** Exact Match checks the transfer manifest or a SHA-256 fingerprint (file size plus first and last 64 KiB; transfers still verify full SHA-256 and every chunk). Compatible allows sync within 1.5 s duration and 0.05 fps. Viewers can exchange a 160 px JPEG via **Compare frame** and adjust manual per-user offset (`±30 s` clamp in 0.1 s steps).
- **Additive room frames:** `chat` (sanitized 240-char messages and quick pings, rate-limited at 5 per 4 s per peer) and `ready_check` / `ready_reply` / `ready_state` (host-initiated, 35 s timeout, cleared on play or guest departure) share the `siderow/1` control channel.

## File and subtitle transfer (`siderow/files/1`)

- Bulk transfers run in `bulk.rs` on separate Iroh endpoints using protocol identifier `siderow/files/1`, with ephemeral peer IDs pinned over `siderow/1`.
- Direct dialing runs immediately and continues after the 2.75 s relay prompt threshold; a direct connection dismisses the prompt automatically. A relay-enabled data endpoint is only created when both peers allow relay fallback for the session. Reconnecting clears per-transfer relay consent.
- Offers commit to the SHA-256 of exact UTF-8 manifest bytes, file size, title, and subtitle count. After acceptance, the receiver validates paths and sizes, then requests 4 MiB chunks in 64 KiB network slices.
- `storage.rs` maintains a durable one-byte-per-chunk map beside each offset-addressed partial file, flushing data before map writes. Restarts rehash marked chunks. Attachments download first, then the movie from start to end.
- With Early Start, `index.rs` picks chunks to fetch ahead: chunk 0, then the ones that hold `moov` (found by walking the MP4 boxes) or `Cues` (found through the MKV `SeekHead`), plus 1 MiB behind it, because LibVLC reads that far before it opens the file. It fetches at most 16 chunks (64 MiB) this way. Without a readable index it fetches the last chunk. Everything it parses comes from the other person, so sizes and offsets are checked against the file and the search ends after 64 steps.
- On Windows a partial file is marked sparse, so writing a chunk near the end doesn't make NTFS fill the gap with zeros. The mark is removed before the file is published. Before a file is created, `disk.rs` asks the drive for its file system and refuses 4 GiB or more on FAT. If the file system is unknown, the download goes on.
- The sender opens, reads and closes the source for every chunk and keeps no handle, so **Replace original** and ejecting a drive work while a transfer is paused. A failed read is tried once more after 500 ms. Then the `cancel` packet carries `reason` (`missing`, `disconnected`, `changed` or `unreadable`) and `file`. SideRow 1.1 ignores both fields and shows its usual text.
- With Early Start on, the receiver sends `have` packets with the byte ranges it has, at most once a second and with at most 24 ranges, which stays under 1 KiB. The host combines them in `SafeSeek.cs`. A 1.1 sender ignores the packet.
- Each receiver gets an independent bulk link, and `limits.rs` meters a shared upload budget across up to 3 active upload slots by default. A shared season offer prepares one manifest per episode; all active consumers must finish or decline before the next episode is prepared.
- Downloads are confined to a managed `SideRow/` subfolder (with `.siderow-library.json`), validated basenames, exclusive creation, and a process lock. Cancelling leaves partial files for resume.
- `partials.rs` lists and deletes partial files. It only accepts a file with SideRow's own name pattern and a valid chunk map next to it, inside a folder with the `.siderow-library.json` marker. Links and files with a second name are refused. It takes the folder lock first, so a download that is running can't be deleted. If one file in a request fails the checks, none is deleted.
- **Direct subtitle sharing (`subOnly`):** Accepts `.srt`, `.ass`, `.ssa`, and `.vtt` files up to 25 MiB. Filenames are stripped of traversal segments, control characters, and bidi overrides, and files are written inside the managed subtitle directory. In group rooms, the host relays received subtitles to other guests.

## Early Start preview server

- `preview.rs` binds a read-only HTTP server to `127.0.0.1` on an ephemeral port and stays alive across final file publication.
- Restricts requests to `GET` and `HEAD`, validates an exact `Host` header, and requires a per-movie random token in the path.
- Serves only verified contiguous or requested byte ranges (rehashing chunks on read), waits on gaps, and promotes missing reads ahead of background downloads.
- Estimates buffered playback time from verified byte ranges, duration, and playback rate. When buffer drops below 10 seconds or a read stalls, the receiver requests a room hold; the host tracks intended play state separately from the hold, and a manual pause cancels auto-resume. Playback resumes once 12–30 seconds (or verified EOF) is available.

## Local player systems

- **Subtitle appearance:** Saved in local preferences JSON; changing style recreates LibVLC on the next media open. Delay, equalizer, crop, aspect ratio, and zoom never emit room intents.
- **Series memory & auto-crop:** `SeriesTrackStore.cs` stores per-series audio, subtitle, and crop choices in `series-tracks.json` (separate from `playback/<hash>.json`). `VideoCropDetector.cs` samples keyframes via FFmpeg `cropdetect` and takes the bounding-box union so dark scenes do not over-crop.
- **Library filters and ratings (`Library/`):** `LibraryQuery.cs` filters and sorts. `ImdbIndex.cs` turns IMDb's `title.basics`, `title.ratings` and, if chosen, `title.episode` files into one compact index (`imdb.index`), and `MediaTitle.cs` reads the title and year from file and folder names. A title without a year only matches when it has at least 1,000 votes and five times as many as the next one with that name. `LetterboxdExport.cs` reads three CSV files from the user's export ZIP. Nothing about the library is sent anywhere. `LibraryRatings.cs` holds a download back while a movie plays or a file is being sent, also in the middle, and resumes it where it stopped. The old index stays in use until the new one is complete. The optional weekly check sends `HEAD` requests only and keeps its state in `imdb-check.json`.
- **Subtitle timing (`subbs-core/src/timing`):** `align.rs` compares the start times of two subtitles, tries the ratios between 23.976, 24 and 25 fps and shifts of up to 20 minutes, and returns the shift, the ratio and the share of matching lines. `matroska.rs` reads text tracks from MKV without FFmpeg. `Aligner.cs` calls it, and `SubtitleTiming.cs` stores the result in `subtitle-timing.json`. The subtitle file is not changed.
- **Timing by sound (`subbs-core/src/timing/sound.rs`):** Used when no other subtitle can be compared, or when the person chooses it. FFmpeg decodes five parts of the active audio track to mono 16 kHz, around 15, 35, 55, 75 and 88% of the film. From surround sound it takes mostly the center channel. `sound.rs` marks where somebody speaks, and compares that with the times of the subtitle for each frame rate ratio and shifts of up to 5 minutes. At least three parts have to agree within 1.5 seconds. `TimingRun.cs` decides whether a result may still be used: not after **Cancel**, for another movie, or for a subtitle file that has changed.
- **Video links:** `YtDlpManager.cs` runs yt-dlp on each viewer's computer, and `JsRuntime.cs` finds or installs the JavaScript runtime it needs for YouTube. A room exchanges the page address, never the media address. `LinkStream.cs` serves the separate video and audio streams to LibVLC. When the site stops serving a stream, the app resolves the page again and continues from the same time. An address that someone else chose goes through `WithSite` in `MainWindow.RoomSites.cs`, which asks once per site (`WebSite.cs`) before anything connects. This covers the host's address on a guest's computer, an address from a guest with control on the host's computer, and playlist items. A guest who says no sends `declined:` and the hash of the host's video in the `Action` field of its media messages, and the host doesn't wait for that guest (`StayOut` in `RoomPolicies.cs`). The answer belongs to that one video, so it ends when the host opens another. SideRow 1.1 ignores the field and keeps waiting.
- **Switching videos on macOS:** VLC's picture setup waits for the main thread, so waiting there for the player to stop can hang the app. `StopVideoOnMac` lets the old player stop in the background and continues with a new one.
- **Questions before connecting:** `Confirmations.cs` holds one question at a time, and a newer one takes its place. `ConfirmWindow.axaml` shows it without taking the keyboard or blocking the player. Anything that starts outside SideRow asks through it.
- **Discord IPC:** `DiscordIpcClient.cs` and `DiscordIpcFrame.cs` speak Discord's local IPC socket/named-pipe protocol (opcode + u32 LE length, 1 MiB cap). An accepted invite goes to `DiscordJoin.cs`, which asks before it joins. Connection problems go to `logs/siderow.log` through `AppLog.cs`. `DiscordMediaFormatter.cs` defaults to `ActivityOnly` (hiding titles, filenames, and season and episode numbers) and switches to `type: 0` with `instance: true` only when the host attaches an active compact `SR1-` invite secret.
- **Safe local file replacement:** After validating a muxed temporary file, SideRow saves player state, stops playback, disposes the media handle, probes file locks, preserves file attributes (temporarily clearing `ReadOnly` if needed), swaps with a recoverable backup, invalidates cached media identities, and rehashes before resuming. When connected in a room, replacement waits up to 1.5 s for aggregate pause acknowledgment (ending early on disconnect).

## Help links

`docs/docs-anchors.json` lists each help topic with its anchor on the docs page and the keys of its label and tooltip. The app embeds the file and `DocsLinks.cs` turns a topic and a language into a link. The docs site can read the same file. To translate a topic, add the language to `locales` and the topic's title and slug to its `translations`. A topic without a translation opens in English.

## Distribution and updates

- **GitHub Releases:** Windows x64 Inno Setup installer (`SideRow-1.1.0-win-x64-Setup.exe`), Windows x64 portable ZIP (`SideRow-1.1.0-win-x64.zip`), macOS arm64 DMG (`SideRow-1.1.0-macos-arm64.dmg`), macOS arm64 ZIP (`SideRow-1.1.0-macos-arm64.zip`), and Linux x64 AppImage (`SideRow-1.1.0-linux-x64.AppImage`), plus `SHA256SUMS`. Non-Store builds check GitHub Releases at most once every 12 hours unless disabled.
- **Homebrew:** `brew install --cask efella/tap/siderow` installs the macOS DMG.
- **Microsoft Store:** [SideRow for Windows x64](https://apps.microsoft.com/detail/9NJG9SM37NQ9). The package is an MSIX. Store builds skip GitHub update checks and display that updates are managed by Microsoft Store.
- **winget:** In review, not available yet.
- **Licensing:** SideRow's own code is MIT licensed. LibVLC and LibVLCSharp are dynamically loaded under LGPL 2.1+. See [THIRD_PARTY_LICENSES.md](THIRD_PARTY_LICENSES.md) for component notices and replacement details.

## Primary references

- [VideoLAN Avalonia integration](https://github.com/videolan/libvlcsharp/blob/3.x/src/LibVLCSharp.Avalonia/README.md) and [external subtitles](https://docs.videolan.me/libvlcsharp/docs/how_do_I_do_X.html)
- [Iroh relay modes](https://docs.rs/iroh/latest/iroh/endpoint/enum.RelayMode.html) and [connection paths](https://docs.rs/iroh/latest/iroh/endpoint/struct.Connection.html)
- [HTTP range semantics](https://www.rfc-editor.org/rfc/rfc9110.html#section-14) and [canonical JSON](https://www.rfc-editor.org/rfc/rfc8785)
- [GNU LGPL 2.1](https://www.gnu.org/licenses/old-licenses/lgpl-2.1.en.html) and [VideoLAN legal information](https://www.videolan.org/legal.html)
