# WatchTogether architecture specification

## Milestone 3.5 implementation notes

The Windows preview implements opt-in Early Start on the receiving device, assuming matching versions. The receiver verifies selected subtitles first, then the first and last 4 MiB movie chunks, and contiguous video up to the chosen threshold. The room compares the manifest movie SHA-256 against the sender's local digest and checks the probed duration, while full-file verification still runs on completion.

The loopback reader in `native/peer/preview.cjs` stays alive across final file publication and restricts `GET` and `HEAD` with a per-movie random token and exact `Host` check. It rehashes chunks, waits for gaps, and promotes missing reads. Buffer time is estimated from verified byte ranges, duration, and playback rate without a bandwidth forecast or container-specific timestamp index. When the estimate drops under ten seconds or a read stalls, the receiver requests a hold; the host tracks the intended playing state independently from the hold, and a manual pause cancels auto-resume. Playback can resume with 12–30 seconds of data or a verified range to the end, and a failed partial open can fall back to opening the finished download. The later design sections describe longer-term goals.

Subtitle appearance is stored as local JSON in the per-user WatchTogether application data folder, and the next media open recreates LibVLC when style changes. Delay, equalizer, crop, aspect ratio, and zoom are local player controls and never generate room intents.

## Milestone 3 implementation notes

Readiness now uses only the full movie SHA-256 and duration, while external subtitles are independent, optional attachments that the sender and receiver each opt into. Each included attachment is verified for delivery, and adding a local track never sends a new readiness frame.

The bundled Node helper coordinates native Iroh endpoints in `native/peer/bulk.cjs`. Commands and endpoint hints travel on the authenticated room stream, while file data uses a separate encrypted QUIC connection with ephemeral peer IDs pinned over that room stream. A relay-enabled data endpoint may be created only after both sides consent. Direct-only peers exchange interface addresses and a best-effort public candidate built from the observed control IP and the data socket's own port; this assumes port preservation and cannot guarantee traversal on restrictive NATs. Direct dialing continues after the 2.75-second prompt threshold, and a direct connection dismisses the gate. A new room epoch clears per-transfer consent, and each peer applies its own saved preference on fallback.

The current protocol sends a SHA-256 commitment to exact UTF-8 manifest bytes, size, title, and subtitle count. After acceptance, the receiver verifies that commitment, validates paths and sizes, and requests one 4 MiB chunk at a time in 64 KiB network slices. The first implementation keeps a durable one-byte-per-chunk map alongside each offset-addressed partial file in `native/peer/storage.cjs` and flushes data before map writes; restarts rehash all marked chunks. The receiver requests attachments first, then the first and last movie chunks, and finally interior chunks.

Downloads are scoped to a package directory with validated basenames, exclusive publication, and a process lock, and cancelling keeps partial files on disk. Public release qualification still needs sustained multi-gigabyte WAN transfers, relay-path tests, and macOS tests. The original design sections below describe the target including future milestones.

## Milestone 2 implementation notes

The Windows preview uses the official Iroh 1.2.0 Rust library via its Node bindings in a bundled Node 24 child process that exchanges newline-delimited JSON over private standard pipes. QUIC streams use a four-byte big-endian size followed by up to 8192 UTF-8 bytes; see `native/peer/peer.cjs` and `src/WatchTogether.Desktop/{RoomPeer,TimelineSync,MainWindow.Room,MediaIdentity}.cs`. Later sections describe the broader target design.

The ephemeral host public key identifies the room. The host verifies a fresh HMAC challenge, asks for approval, and pins one guest for the lifetime of the process; reconnection rotates the epoch and pauses playback. The guest pins the invited host via Iroh and sees its ID as a fingerprint prefix. Persistent contacts are deferred, and authentication and invites never use a global application key.

The current wire format uses monotonic milliseconds, per-direction sequence numbers, and host revisions, with ordered streams deduplicated by epoch and sequence. A media frame carries movie-only SHA-256 identity and duration. The host issues explicit state anchors and periodic beats, and both players schedule resume after a bounded latency allowance (explicit seek acknowledgments are deferred). Pings sample both clocks, and playback estimates extrapolate at most 400 ms from observed VLC samples. Tests cover two processes on Windows, including drift injection, while independent WAN devices and sustained relayed operation still require qualification.

This is the phase 2 design for a two-person desktop application. Windows 11 x64 is the first acceptance target, followed by a native `osx-arm64` preview for the M4 MacBook after the Windows playback build; Windows 10 x64, Intel macOS, and Linux are qualified separately. Keep user-specific identifiers, server credentials, and private content out of the repository.

## Decisions and boundaries

Initial candidates are .NET 10 LTS, Avalonia, LibVLCSharp.Avalonia 3.10.2, and dynamically loaded VideoLAN.LibVLC.Windows 3.0.24, with a compatible Avalonia version pinned and dependency locks committed after restore. Bundle a Rust executable using Iroh 1.x for network and file I/O over private inherited stdin/stdout pipes with length-prefixed UTF-8 JSON (`u32` big-endian, 1 MiB maximum), request IDs, and cancellation. The child exits on EOF, writes diagnostics to redacted stderr, never receives secrets in process arguments, and never sends movie data across the UI pipe.

Use fixed 4 MiB SHA-256 chunks over Iroh QUIC v1 instead of the tentative Iroh Blobs choice. One verified bitmap drives crash recovery, out-of-order scheduling, exact disk allocation, and HTTP reads without a second export copy, at the tradeoff of owning the scheduler and manifest. At 10 GiB, raw chunk digests occupy 80 KiB. There is no VLC fork, transcoding, video capture, cloud movie store, or application account.

### Planned repository

    WatchTogether.slnx
    src/WatchTogether.Desktop/    Avalonia views, commands, preferences, OS integration
    src/WatchTogether.Playback/   IPlayer, LibVLC adapter, track mapping, native lifetime
    src/WatchTogether.Core/       pure room reducer, monotonic clock, drift and buffer policy
    src/WatchTogether.Bridge/     sidecar supervision, versioned RPC, restart handling
    native/peer/src/              endpoint, pairing, transfer, storage, loopback HTTP
    protocol/v1/                  schemas, golden vectors, protocol compatibility tests
    tests/                        reducer, simulated links, player and two-process tests
    packaging/                    per-platform scripts, notices and source manifests
    .github/workflows/            ci.yml and release.yml

The UI owns only user intent, and a single serialized coordinator owns room state. The playback adapter marshals native events onto its queue and disposes video output before native engine shutdown. Rust owns the only writer to each partial file and its SQLite WAL journal. Settings are stored atomically under per-user app data, secrets in OS credential storage, and downloads in a user-selected private directory. Use 64-bit lengths, offsets, and monotonic microseconds throughout.

## Pairing, authorization and network paths

Create Room generates an ephemeral Iroh endpoint key, a random 128-bit room ID, and a random 256-bit invitation secret. It copies a versioned base64url invite containing the room ID, endpoint public key, expiry, secret, and optional relay hint (and may render a QR equivalent). Never place secrets in web URLs, telemetry, crash logs, or discovery records. Invites expire after ten minutes, invalidate on cancel, and are consumed atomically on acceptance; a short displayed comparison code is never the credential.

Join pins the invited host key in QUIC/TLS and proves possession of the invitation with HMAC-SHA256 over a domain-separated, length-prefixed transcript of the room, both endpoint IDs, and fresh challenges from both devices. Compare in constant time, rate-limit failures, require host acceptance of the joining identity, and show a short authentication string derived from the authenticated transcript for out-of-band comparison. Third peers are rejected. Optional Remember Partner pins a separate persistent contact public key after mutual confirmation; future fresh room keys are reauthorized with signed challenges, revoked locally, and active sessions terminate on Forget.

Every room uses fresh transport identities and encrypted, authenticated QUIC sessions for controls and data, including relayed traffic. Bind bulk endpoint IDs, room, direction, package, and session nonce over the authenticated control channel before accepting any stream. Disable 0-RTT commands and never accept arbitrary blob requests by hash. Peers learn each other's addresses on direct paths, while discovery and relay operators can observe endpoint and traffic metadata.

1. Control uses the managed n0 preset by default, with an option for an explicit HTTPS Iroh relay URL and a self-host-only profile that disables public discovery and carries endpoint hints in the invite. Validate the configured server locally so an invite cannot silently change network policy; a custom relay is distinct from a discovery service.
2. Media uses independent endpoints with `RelayMode::Disabled` on both ends. Peers exchange local and observed public candidates over control, probe simultaneously, and retry periodically. Use same-socket address discovery for the bulk port instead of assuming the control port's mapping works for bulk. Prototype this under NAT before committing the networking release, since direct reachability may be lower than on the managed endpoint.
3. While probing, keep sync alive and show Use relay, Always allow, or Cancel after the grace period, along with the remaining size and expected slowdown. Both sides must authorize the same package and relay configuration for the session before opening new relay-capable bulk endpoints, and those endpoints are torn down on revoke, room change, or reconnect. Enforce this at transport creation (including retransmissions), and never send movie or subtitle bytes on control.
4. Report actual media and control paths separately along with RTT and last heartbeat. Public relays are rate-limited with no guaranteed bulk capacity; respect operator terms and use a self-hosted relay for sustained traffic when needed. Do not ship a paid project-wide relay credential in the app.

## Synchronization protocol v1

Room lifecycle is Disconnected → Pairing → Connected → Preparing → Ready → Scheduled → Playing ↔ Paused. Seeking and Buffering suspend Playing, and losing the peer enters Recovering and pauses locally. Reconnecting requires a fresh authenticated epoch, full snapshot, and readiness exchange. Host departure ends the live timeline with no election or split-brain playback. Either viewer may control playback, while the room creator sequences commands even when the other viewer supplies the file.

One reliable, ordered, bidirectional control stream uses `u32` length-prefixed JSON with a maximum of 64 KiB per frame. Reject unknown major versions, malformed numbers, out-of-bounds positions, wrong room, unexpected sender or epoch, and unauthorized message types. Negotiate capabilities in `hello`. Examples below use shortened IDs.

    {"v":1,"room":"r","epoch":"e","from":"guest","seq":42,"type":"intent","id":"g42","base":17,"op":"seek","positionMs":94000}
    {"v":1,"room":"r","epoch":"e","from":"host","seq":63,"type":"state","rev":18,"origin":"guest","ack":"g42","package":"p","mode":"playing","positionMs":94000,"atHostUs":80123000,"rate":1.0}
    {"v":1,"room":"r","epoch":"e","from":"guest","seq":43,"type":"ready","package":"p","durationMs":7315000,"coverage":"complete","bufferMs":0}
    {"v":1,"room":"r","epoch":"e","from":"guest","seq":44,"type":"ping","t0":70000000}
    {"v":1,"room":"r","epoch":"e","from":"host","seq":64,"type":"pong","t0":70000000,"t1":80020000,"t2":80021000}

Other frames include `hello`, `snapshotRequest`, `heartbeat`, `hold(reason,targetMs)`, `buffered`, `track(kind,language,title,ordinal,externalHash)`, `error`, and `close`. Intent operations are explicit `play`, `pause`, `seek`, `setRate`, `selectTrack`, and `syncNow`, with rate clamped to 0.5–2.0 for v1. Bind native track IDs locally, match external files by hash, and match embedded tracks by semantic descriptors. Leave language, volume, scaling, subtitle delay, and styling independent unless track sync is opted into.

* Each side sends only UI or hotkey intents; native callbacks are observations, not commands. Debounce drag previews locally and commit one seek on release. Suppress stale completions using player generation and applied revision, and separate temporary correction rate from requested speed.
* The host serializes local and remote intents through the same queue, deduplicates by epoch, origin, and ID, and acknowledges duplicates without reapplying. Stale conflicting commands receive a current snapshot, while safety holds and pauses for the current package are always accepted. Increment revision on committed changes, discard old revisions, request snapshots on gaps, and accept same-revision newer heartbeat samples only for measurement. Never automatically replay stale seeks after reconnect.
* Ping four times at join and every 5 s thereafter. With local receive time `t3`, `RTT = (t3−t0)−(t2−t1)` and `host offset = ((t1−t0)+(t2−t3))/2`. Smooth low-RTT samples from the last eight and re-estimate after sleep or network changes. At local time `t`, playing target in ms is `positionMs + rate × (t + offset − atHostUs)/1000` after the anchor; paused targets remain fixed, and RTT is not added again.
* Schedule play on both devices after readiness with lead `max(150 ms, smoothed RTT + 2 × jitter)` and hold the anchor until then. Pause immediately on local request and reconcile to host position. For seeks, pause both, prime the target, require both acknowledgments, and reschedule only if previously playing. Send actual player samples every second during playback. A stalled host issues a hold, and three missed one-second heartbeats pause both independently.
* Compare extrapolated native time samples on the follower; ignore initial decoder settling for 1 s and avoid new corrections below 200 ms. For persistent 200–1500 ms error, multiply base speed by 1.03 if behind or 0.97 if ahead, and restore within 80 ms. Above 1500 ms, on Sync Now, or on failed rate correction, seek to the projected position and cool down for 2 s. Bound correction duration and fall back to a scheduled seek after 15 s without convergence, and validate actual progress since a rate request can fail. Paused mismatch uses a direct seek. Expose thresholds and an option to disable rate nudging.
* Full readiness requires matching video hashes, successful player open, and finite durations agreeing within 500 ms; any mismatch blocks play and identifies the failing item. Early Start has a separate provisional readiness flag and never claims complete verification.

## Transfer protocol and persistence

Drag one MKV/MP4 plus zero or more SRT/ASS files. Snapshot size and modification identity before and after hashing, keep source handles stable, check each outgoing digest, and abort if changed. The package ID is the SHA-256 of exact canonical RFC 8785 manifest bytes excluding the ID. The manifest includes version, `chunkBytes`, ordered files with numeric ID, role, NFC display name, size, full SHA-256, and ordered SHA-256 list. The authenticated offer commits to package ID, file counts, and total size, and explicit acceptance is required before disk writes.

Use a bounded manifest stream (max 4 MiB) and up to four concurrent request streams. Control messages refer to opaque transfer IDs, and all integers on binary streams are unsigned big-endian.

    OFFER  {transfer,package,bytes,files,manifestBytes}
    ACCEPT {transfer,package,mode,thresholdPct}
    WANT   {transfer,fileId,ranges:[[firstIndex,count]],priority}
    DATA   transfer[16] | fileId:u32 | index:u32 | length:u32 | bytes
    ACK    {transfer,fileId,ranges}     NACK {transfer,fileId,index,reason}
    PAUSE / RESUME / CANCEL / COMPLETE {transfer,package}

Validate expected chunk count, final short chunk, range bounds, and overflow before allocation. Reject unsolicited chunks, request only missing indices, allow idempotent repeats, and retry bad data three times before suspending with diagnostics. Exponential reconnect backoff runs 1–60 s with jitter. Apply a sender token bucket in small write slices with an optional MiB/s cap while keeping control independent. Display verified unique bytes, moving-average speed over active time, remaining ETA, connection mode, and paused reason.

1. Before accepting, reserve space for all content and a safety margin. Version 1 limits are one video up to 64 GiB and 32 subtitle files up to 16 MiB each. Reject malformed UTF-8, separators, dot segments, absolute/UNC paths, drive prefixes, colons, device names, control characters, trailing dots/spaces, case-fold collisions, and overlong names. Never interpret incoming strings as paths; generate local names from file IDs and validated extensions in a private random package directory, and keep sanitized display names in the UI.
2. Use exclusive creation and no-follow directory-relative opens. Refuse symlinks, junctions, and reparse points, verify handle containment, and never overwrite unrelated files. Do not execute received files, auto-open playlists, or enable network subtitle references.
3. Verify each chunk digest, write at `index × chunkBytes`, and flush data before committing verified bits in batched SQLite transactions. Publish only committed ranges to HTTP readers. On restart, match peer grant and manifest, rehash persisted ranges, clear invalid bits, and rebuild missing requests from local truth; file length alone is never coverage.
4. Verify whole files before finalization. On mismatch, isolate corrupt ranges or reject an inconsistent manifest. Atomically rename within the same volume after releasing active handles, and keep the loopback session stable through playback if Windows locks the file. Load verified sidecars explicitly, preserve ASS styling, and test embedded font handling.
5. Pause preserves partials. Cancel lets the user keep or delete partial files, and inactive partials can be cleaned up after 30 days. Completed movies remain until explicit deletion. Cleanup touches only journal-owned files beneath the validated root (never source media), and revokes active HTTP tokens and closes handles before removing files.

## Early Start · milestone 3.5

Full download remains the default and uses the same writer and range scheduler from milestone 3. Fetch subtitles first, then the first and last 8 MiB (merging overlaps), additional metadata requested by the demuxer, and finally sequential video. Promote urgent playback reads above background work with bounded fairness. A tail probe cannot guarantee a complete MP4 `moov` atom or MKV cues, so fall back to full download if opening or indexing fails.

Bind a read-only HTTP server to `127.0.0.1` on an ephemeral port with a random 256-bit per-playback token. Require exact `Host`, path, and method, with no directory listing, redirects, proxying, CORS, or token logging. Allow `HEAD`, `GET`, and single closed, open-ended, or suffix byte ranges; advertise original size and `Accept-Ranges`. Return `200` for full `GET`, `206` with correct `Content-Range` and `Content-Length` for valid ranges, and `416` for unsatisfiable ranges. Ignore unsupported multi-range requests as full `GET`, and never expose holes, substitute zeros, or fake EOF.

Wait for the first requested verified block before sending headers, promote missing reads, and signal a room hold on starvation with bounded concurrency and timeouts. Return `503` for timeout before headers; after headers, abort an incomplete response and reopen LibVLC at the last confirmed position after recovery. Cancel abandoned reads on seek, and keep the reader independent from the transfer writer.

The default threshold is 25% of contiguous verified video from byte zero, adjustable 1–100%; tail bytes do not count toward this threshold. Also require integrity checks for any requested subtitle downloads, a matching authenticated manifest, a successful duration probe, opt-in from both users, and sufficient projected buffer. Estimate required bytes using measured goodput with a safety discount and remaining runtime at requested speed; require at least `max(30 seconds of media, remaining bytes − conservative goodput × remaining wall time)`, capped at remaining bytes. Reevaluate after seeks and speed changes. Use demux timestamps where available and a conservative bitrate estimate otherwise, and never equate percentage with playable time.

Below 10 seconds of estimated playable buffer, or immediately on a blocked critical read, issue a high-priority hold so both clients pause at the host anchor. Refill to at least 30 seconds or verified EOF, recheck the forecast, and reschedule only if both were playing and neither has since paused. Out-of-buffer seeks move target data and metadata to the front of the queue. A final hash failure stops playback and quarantines the package. Display estimated safe start separately from the chosen threshold.

## Packaging, releases and acceptance

* Windows x64 ships as one self-contained installer plus portable ZIP with replaceable `libvlc.dll`, `libvlccore.dll`, and matching plugins, with no global VLC, Rust, or .NET install required. Disable trimming and native single-file extraction, load from the app directory, and smoke-test on a fresh Windows 11 VM.
* Build the M4 preview on a native GitHub Actions macOS ARM runner and verify arm64 slices and dylib paths for the host, sidecar, engine, and plugins. Package a `.app` ZIP, sign nested libraries before the app, and notarize for public distribution when credentials exist; label unsigned previews clearly. Linux and Intel macOS remain separate qualification targets.
* `release.yml` runs on version tags and manual dispatch. Independent parallel `build-windows` and `build-macos` jobs (plus `windows-runtime` after `build-windows`) must pass before the release job verifies SHA-256 sums and publishes the installers and ZIPs for the matching version. Only the publishing job gets `contents:write`, and no private signing secrets run in PR jobs.
* Include `THIRD_PARTY_LICENSES.md`, actual license texts, copyright notices, exact source versions, patches, and corresponding source access for distributed native components, auditing transitive codec and plugin licenses individually. Preserve replacement and debugging rights under LGPL 2.1 (dynamic linking alone is insufficient), and block public release on unresolved obligations. WatchTogether is MIT licensed.

| Gate | Required evidence before advancing |
|---|---|
| 1 · Local player | Windows build and real MKV/MP4 video and audio, pause, seek, rate, fullscreen, tracks, SRT, styled ASS, repeated open/close. M4 preview repeats locally before claiming Mac support. |
| 2 · Pair and sync | Two processes and two devices. Bad invite, third peer, replay, simultaneous seeks, lost link, rate recovery and Sync Now. Simulate asymmetric delay and jitter. Measure steady-state p95 absolute drift target under 200 ms on a healthy link and zero echo commands. |
| 3 · Complete transfers | 2–10 GB fixtures, >4 GiB offsets, drop, process kill, disk full, checksum corruption, path-traversal and junction tests. Verify exact final hashes. Force relay transition and observe zero unapproved bulk payload at a controlled relay. |
| 3.5 · Early Start | MP4 front/end metadata and indexed MKV. Test suffix reads, sparse holes, seek past frontier, slow link, disconnect, manual pause during refill, full verification and fallback. |
| 4 · Release | Fresh install, upgrade, uninstall while keeping movies, reconnect, signed artifact checks, notices and GitHub dry run. Test Windows ↔ M4 in both sender roles on different networks. |

### Primary references

* [VideoLAN Avalonia integration](https://github.com/videolan/libvlcsharp/blob/3.x/src/LibVLCSharp.Avalonia/README.md) and [external subtitles](https://docs.videolan.me/libvlcsharp/docs/how_do_I_do_X.html)
* [Iroh public relay policy and multipath](https://www.iroh.computer/blog/v1), [relay modes](https://docs.rs/iroh/latest/iroh/endpoint/enum.RelayMode.html) and [connection paths](https://docs.rs/iroh/latest/iroh/endpoint/struct.Connection.html)
* [HTTP range semantics](https://www.rfc-editor.org/rfc/rfc9110.html#section-14) and [canonical JSON](https://www.rfc-editor.org/rfc/rfc8785)
* [GNU LGPL 2.1](https://www.gnu.org/licenses/old-licenses/lgpl-2.1.en.html) and [VideoLAN legal information](https://www.videolan.org/legal.html)

### Approved Windows x64 follow-up after 4.4.0

These are future implementation constraints; Track A ships without a muxer.

* Milestone 2 uses native Avalonia Tools and an in-repository MIT Rust core bundled as `bin/subbs-core.exe`. Ship from WatchTogether releases only, support `-SkipSubbsBuild` for C# development, and never contact the standalone Subbs repository at runtime.
* Resolve the Windows x64 LGPL FFmpeg ZIP and `checksums.sha256` from the same GitHub release response over HTTPS on explicit download. Verify the exact asset name, SHA-256, license, and capabilities before activation, and fail closed if assets rotate or disappear (no startup FFmpeg downloads).
* Milestone 3 bypasses FFmpeg when the container already meets the preference and no eligible sidecars remain; otherwise it processes and hands off one episode at a time.
* Skip pause acknowledgement when alone. Bound a connected wait to 1.5 seconds, or end it early on disconnect.
* After validating temp output, save player state, `await Task.Run(() => player.Stop())`, set `player.Media = null`, dispose the media handle, then probe the Windows file lock. Only detach `Video.MediaPlayer` and rebuild the player if still locked, and repeat handle release before rollback after a failed `LoadVideo`.
* Preserve original attributes, clear `ReadOnly` only as needed immediately before replacement, and restore attributes on success or rollback. Use a recoverable backup, invalidate media identities, and rehash before exposing the result.
* **Preferences → Transfer** has Keep (suppress embedded duplicates) by default, Move to Recycle Bin, and Archive to `_original_subs/`. Apply cleanup only after successful replacement and validation.

## Milestone 4 · Windows 4.7.0

This revision supersedes the earlier one-guest assumption. All guests use the same invite, and each authenticated endpoint has an independent transport epoch, stream, and sequence gate. Approval is FIFO, and kicking blocks the endpoint for the rest of the session. The host presents one room epoch to the desktop until the last guest leaves. Guests send intents to the host, which assigns playback revisions and returns authoritative state (including to the requester). A late viewer receives a targeted snapshot while playback from an existing group continues as that viewer locates the video.

`RoomRoster.cs` tracks per-guest media, clock, offsets, and readiness. Host-only mode restricts playback commands, while local audio, subtitle, volume, and offset changes remain available. Replacement waits at most 1.5 seconds for the aggregate pause acknowledgment, and a replacement affecting an active group upload stops that transfer and drains readers before reserving the file.

Each receiver has an independent bulk link, and `scheduler.cjs` meters a shared upload budget while admitting up to three active senders by default. A shared offer prepares one manifest per episode, and all remaining consumers must finish or decline before the next episode is prepared. Temporary files have a lease for startup recovery and are released when the final consumer leaves. Re-offer a disconnected group transfer to reuse verified chunks.

## v5.3.0 additions (Discord IPC, WT2 invites, subtitle sharing, room overlay, series tracks)

- **Discord Rich Presence & compact `WT2-` invites:** `DiscordIpcClient.cs` and `DiscordIpcFrame.cs` speak Discord's local IPC socket/named-pipe protocol (opcode + u32 LE length, 1 MiB cap). `DiscordMediaFormatter.cs` defaults to `ActivityOnly` (hiding titles and filenames) and switches to `type: 0` with `instance: true` only when the host attaches an active invite secret. `DiscordInviteCodec.cs` and `native/peer/peer.cjs` encode compact binary `WT2-` invites (96 chars for default relays, up to 128 chars with a short custom relay URL). The host calls `renewInvite` to extend TTL before expiry without disconnecting existing guests.
- **Direct subtitle sharing (`subOnly`):** `SubtitleShare.cs` validates extensions (`.srt`, `.ass`, `.ssa`, `.vtt`), enforces a 25 MiB cap, strips path/bidi/control characters, and confines received files to the app's managed subtitle directory. Offers travel over the existing `watch-together/files/1` data plane with `subOnly: true`, bypassing video replacement and media matching; in group rooms, the host relays received subtitles to other guests.
- **Additive `Frame.V = 1` room features:** `chat` (sanitized 240-char messages and quick pings, rate-limited at 5 per 4 s per peer), `ready_check` / `ready_reply` / `ready_state` (host-initiated with 35 s timeout, cleared on play or guest departure), and 1-on-1 expandable manual sync offset (`±30 s` clamp) extend `Frame` without breaking `Frame.V = 1`.
- **Series memory & auto-crop:** `SeriesTrackStore.cs` stores per-series audio/subtitle language and crop preferences in `series-tracks.json` (keyed by normalized series name, separate from `playback/<hash>.json`). `VideoCropDetector.cs` samples keyframes via FFmpeg `cropdetect` and takes the bounding-box union so dark scenes do not over-crop.
