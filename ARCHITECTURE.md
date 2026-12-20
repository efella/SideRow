# Watch Together · Architecture specification

## Milestone 3.5 implementation notes

The Windows preview implements opt-in Early Start on the receiving device. Use matching versions. The receiver verifies the selected subtitles first, then the first and last 4 MiB movie chunks and contiguous video up to the chosen threshold. The room compares the manifest movie SHA-256 against the sender's local digest and checks the probed duration. Full-file verification still runs on completion.

The loopback reader in native/peer/preview.cjs stays alive across final file publication. A per-movie random token and exact Host check restrict GET and HEAD. The reader rehashes chunks, waits for gaps and promotes missing reads. Buffer time uses verified byte ranges, duration and playback rate. This is an estimate, without a bandwidth forecast or container-specific timestamp index. The receiver requests a hold under ten estimated seconds or on a stalled read. The host preserves the intended playing state independently from the hold. A manual pause cancels auto-resume. Playback can resume with 12–30 seconds of data or a verified range to the end. A failed partial open can fall back to opening the finished download. The later design section describes longer-term goals.

Subtitle appearance is local JSON in the per-user WatchTogether application data folder. The next media open recreates LibVLC when style changes. Delay, equalizer, crop, aspect ratio and zoom are local player controls and never generate room intents.

## Milestone 3 implementation notes

Readiness now uses only the full movie SHA-256 and duration. External subtitles are independent, optional attachments. The sender and receiver each opt in. Each included attachment is verified for delivery. Adding a local track never sends a new readiness frame.

The bundled Node helper coordinates native Iroh endpoints in native/peer/bulk.cjs. Commands and endpoint hints use the authenticated room stream. File data uses a separate encrypted QUIC connection with ephemeral peer IDs pinned over that room stream. Only after both sides consent may a relay-enabled data endpoint be created. Direct-only peers exchange interface addresses and a best-effort public candidate using the observed control IP and the data socket's own port. This assumes port preservation for that candidate and cannot guarantee traversal on restrictive NATs. A new room epoch clears relay permission.

The current protocol offers a SHA-256 commitment to exact UTF-8 manifest bytes, size, title and subtitle count. After acceptance the receiver verifies that commitment, validates paths and sizes and requests one 4 MiB chunk at a time in 64 KiB network slices. The first implementation uses a durable one-byte-per-chunk map alongside each offset-addressed partial file in native/peer/storage.cjs. Data is flushed before map writes. Restarts rehash all marked chunks. The receiver prioritizes attachments, first and last movie chunks, then interior chunks.

Downloads are scoped to a package directory with validated basenames, exclusive publication, and a process lock. Cancel preserves partials. Public release qualification still needs sustained multi-gigabyte WAN transfers, relay-path and macOS tests. The original design sections below describe the target including future milestones.

## Milestone 2 implementation notes

The Windows preview uses the official Iroh 1.2.0 Rust library via its Node bindings in a bundled Node 24 child process. The child exchanges newline-delimited JSON over private standard pipes. QUIC streams use a four-byte big-endian size followed by up to 8192 UTF-8 bytes. See native/peer/peer.cjs and src/WatchTogether.Desktop/{RoomPeer,TimelineSync,MainWindow.Room,MediaIdentity}.cs. The later sections describe the broader target design.

The ephemeral host public key identifies the room. The host verifies a fresh HMAC challenge, asks for approval and pins one guest for the lifetime of the process. Reconnection rotates the epoch and pauses playback. The guest pins the invited host via Iroh. The guest's displayed ID is a fingerprint prefix. Persistent contacts are deferred. Authentication and invites never use a global application key.

The current wire format uses monotonic milliseconds, per-direction sequence numbers and host revisions. Ordered streams deduplicate by epoch and sequence. A media frame carries movie-only SHA-256 identity and duration. The host issues explicit state anchors and periodic beats. Both players schedule resume after a bounded latency allowance. Explicit seek acknowledgments are deferred. Pings sample both clocks and playback estimates extrapolate at most 400 ms from observed VLC samples. Tests cover two processes on Windows, including drift injection. Independent WAN devices and sustained relayed operation still require qualification.

Phase 2 design for a two-person desktop application. Windows 11 x64 is the first acceptance target. Build a native osx-arm64 preview for the M4 MacBook after the Windows playback build. Qualify Windows 10 x64, Intel macOS and Linux independently. No user-specific identifiers, server credentials or private content in the repository.

## Decisions and boundaries

Use .NET 10 LTS, Avalonia, LibVLCSharp.Avalonia 3.10.2 and dynamically loaded VideoLAN.LibVLC.Windows 3.0.24 as initial candidates. Pin a compatible Avalonia version and commit dependency locks after restore. Bundle a Rust executable using Iroh 1.x for network and file I/O. Use private inherited stdin/stdout pipes, length-prefixed UTF-8 JSON (u32 big-endian, 1 MiB maximum), request IDs and cancellation. The child exits on EOF. Diagnostics go to redacted stderr. Never pass secrets in process arguments. No movie data crosses the UI pipe.

Use fixed 4 MiB SHA-256 chunks over Iroh QUIC v1. This replaces the tentative Iroh Blobs choice. One verified bitmap now drives crash recovery, out-of-order scheduling, exact disk allocation and HTTP reads without a second export copy. The tradeoff is owning the scheduler and manifest. At 10 GiB the raw chunk digests occupy 80 KiB. No VLC fork, transcoding, video capture, cloud movie store or application account.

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

The UI owns only user intent. A single serialized coordinator owns room state. The playback adapter marshals native events onto its queue and disposes video output before native engine shutdown. Rust owns the only writer to each partial file and its SQLite WAL journal. Store settings atomically under per-user app data, secrets in OS credential storage and downloads in a user-selected private directory. Use 64-bit lengths, offsets and monotonic microseconds throughout.

## Pairing, authorization and network paths

Create Room generates an ephemeral Iroh endpoint key, random 128-bit room ID and random 256-bit invitation secret. Copy a versioned base64url invite containing the room ID, endpoint public key, expiry, secret and optional relay hint. Render a QR equivalent if useful. Never place secrets in web URLs, telemetry, crash logs or discovery records. Expire after ten minutes, invalidate on cancel, and consume atomically on acceptance. A short displayed comparison code is never the credential.

Join pins the invited host key in QUIC/TLS. Prove possession of the invitation using HMAC-SHA256 over a domain-separated, length-prefixed transcript of room, both endpoint IDs and fresh challenges from both devices. Compare in constant time, rate-limit failures and require host acceptance of the joining identity. Show a short authentication string derived from the authenticated transcript for out-of-band comparison. Reject third peers. Optional Remember Partner pins a separate persistent contact public key after mutual confirmation. Reauthorize future fresh room keys with signed challenges, revoke locally and terminate active sessions on Forget.

Every room has fresh transport identities and encrypted authenticated QUIC sessions for controls and data, including relayed traffic. Bind bulk endpoint IDs, room, direction, package and session nonce over the authenticated control channel before accepting any stream. Disable 0-RTT commands. Never accept arbitrary blob requests by hash. Peers learn each other's addresses on direct paths. Discovery and relay operators can observe endpoint and traffic metadata.

1. Control uses the managed n0 preset by default. Allow an explicit HTTPS Iroh relay URL and a self-host-only profile with public discovery disabled and endpoint hints carried by invite. Validate the configured server locally. An invite cannot silently change network policy. A custom relay is distinct from a discovery service.
2. Media uses independent endpoints with RelayMode::Disabled on both ends. Exchange local and observed public candidates over control, probe simultaneously and periodically retry. Use same-socket address discovery for the bulk port. Never assume the control port's mapping works for bulk. Prototype this under NAT before committing the networking release. Direct reachability may be lower than on the managed endpoint.
3. If blocked or disconnected, keep sync alive, suspend bulk and offer Retry direct, Wait or Allow relay for this transfer. Show remaining bytes, provider and possible cost. Both sides must authorize the same package and relay configuration for this session. Open new relay-capable bulk endpoints only then. Tear them down on revoke, room change or reconnect. Enforce at transport creation, including retransmissions. Never send movie or subtitle bytes on control.
4. Report actual media and control paths separately, RTT and last heartbeat. Public relays are rate-limited with no guaranteed bulk capacity. Respect operator terms and use a self-hosted relay for sustained traffic when needed. No paid project-wide relay credential in the app.

## Synchronization protocol v1

Room lifecycle is Disconnected → Pairing → Connected → Preparing → Ready → Scheduled → Playing ↔ Paused. Seeking and Buffering suspend Playing. Loss of peer enters Recovering and pauses locally. Reconnect requires a fresh authenticated epoch, full snapshot and readiness exchange. Host departure ends the live timeline. No election or split-brain playback. Either viewer may control playback. The room creator sequences commands even when the other viewer supplies the file.

One reliable ordered bidirectional control stream uses u32 length-prefixed JSON, max 64 KiB per frame. Reject unknown major versions, malformed numbers, out-of-bounds positions, wrong room, unexpected sender or epoch and unauthorized message types. Negotiate capabilities in hello. Examples use shortened IDs.

    {"v":1,"room":"r","epoch":"e","from":"guest","seq":42,"type":"intent","id":"g42","base":17,"op":"seek","positionMs":94000}
    {"v":1,"room":"r","epoch":"e","from":"host","seq":63,"type":"state","rev":18,"origin":"guest","ack":"g42","package":"p","mode":"playing","positionMs":94000,"atHostUs":80123000,"rate":1.0}
    {"v":1,"room":"r","epoch":"e","from":"guest","seq":43,"type":"ready","package":"p","durationMs":7315000,"coverage":"complete","bufferMs":0}
    {"v":1,"room":"r","epoch":"e","from":"guest","seq":44,"type":"ping","t0":70000000}
    {"v":1,"room":"r","epoch":"e","from":"host","seq":64,"type":"pong","t0":70000000,"t1":80020000,"t2":80021000}

Other frames include hello, snapshotRequest, heartbeat, hold(reason,targetMs), buffered, track(kind,language,title,ordinal,externalHash), error and close. Intent operations are explicit play, pause, seek, setRate, selectTrack and syncNow. Clamp rate to 0.5–2.0 for v1. Bind native track IDs locally. Match external files by hash and embedded tracks by semantic descriptors. Leave language, volume, scaling, subtitle delay and styling independent unless track sync is opted into.

* Each side sends only UI or hotkey intents. Native callbacks are observations, never commands. Debounce drag previews locally, commit one seek on release. Suppress stale completions using player generation and applied revision. Separate temporary correction rate from requested speed.
* Host serializes local and remote intents using the same queue, deduplicates by epoch, origin and ID and acknowledges duplicates without reapplying. Stale conflicting commands receive a current snapshot. Always accept safety holds and pauses for the current package. Increment revision on committed changes. Discard old revisions, request snapshots on gaps, and accept same-revision newer heartbeat samples only for measurement. Never automatically replay stale seeks after reconnect.
* Ping four times at join and every 5 s thereafter. With local receive time t3, RTT = (t3−t0)−(t2−t1), host offset = ((t1−t0)+(t2−t3))/2. Smooth low-RTT samples from the last eight. Re-estimate after sleep or network changes. At local time t, playing target in ms = positionMs + rate × (t + offset − atHostUs)/1000 after the anchor. Paused targets remain fixed. Do not add RTT again.
* Schedule play on both devices after readiness with lead max(150 ms, smoothed RTT + 2 × jitter). Hold the anchor until then. Pause immediately on local request and reconcile to host position. For seeks pause both, prime the target, require both acknowledgments and reschedule only if previously playing. Send actual player samples every second during playback. A stalled host issues a hold. After three missed one-second heartbeats pause both independently.
* Compare extrapolated native time samples on the follower. Ignore initial decoder settling for 1 s. Below 200 ms avoid new corrections. For persistent 200–1500 ms error, multiply base speed by 1.03 if behind or 0.97 if ahead. Restore within 80 ms. Above 1500 ms, on Sync Now or failed rate correction, seek to projected position and cool down for 2 s. Bound correction duration and fall back to a scheduled seek after 15 s without convergence. Validate actual progress since a rate request can fail. Paused mismatch uses a direct seek. Expose thresholds and an option to disable rate nudging.
* Full readiness requires matching video hashes, successful player open and finite durations agreeing within 500 ms. A mismatch blocks play and identifies the failing item. Early Start has a separate provisional readiness flag and never claims complete verification.

## Transfer protocol and persistence

Drag one MKV/MP4 plus zero or more SRT/ASS files. Snapshot size and modification identity before and after hashing, keep source handles stable, check each outgoing digest and abort if changed. The package ID is SHA-256 of exact canonical RFC 8785 manifest bytes excluding the ID. Manifest includes version, chunkBytes, ordered files with numeric ID, role, NFC display name, size, full SHA-256 and ordered SHA-256 list. The authenticated offer commits to package ID, file counts and total size. Require explicit acceptance before disk writes.

Use a bounded manifest stream (max 4 MiB) and up to four concurrent request streams. Control messages refer to opaque transfer IDs. All integers on binary streams are unsigned big-endian.

    OFFER  {transfer,package,bytes,files,manifestBytes}
    ACCEPT {transfer,package,mode,thresholdPct}
    WANT   {transfer,fileId,ranges:[[firstIndex,count]],priority}
    DATA   transfer[16] | fileId:u32 | index:u32 | length:u32 | bytes
    ACK    {transfer,fileId,ranges}     NACK {transfer,fileId,index,reason}
    PAUSE / RESUME / CANCEL / COMPLETE {transfer,package}

Validate expected chunk count, final short chunk, range bounds and overflow before allocation. Reject unsolicited chunks. Request only missing indices, allow idempotent repeats, retry bad data three times then suspend with diagnostics. Exponential reconnect backoff 1–60 s with jitter. Apply sender token bucket in small write slices with an optional MiB/s cap. Keep control independent. Display verified unique bytes, moving-average speed over active time, remaining ETA, connection mode and paused reason.

1. Before accepting reserve space for all content and a safety margin. Limit v1 to one video up to 64 GiB and 32 subtitle files up to 16 MiB each. Reject malformed UTF-8, separators, dot segments, absolute/UNC paths, drive prefixes, colons, device names, control characters, trailing dots/spaces, case-fold collisions and overlong names. Never interpret incoming strings as paths. Generate local names from file IDs and validated extensions in a private random package directory. Preserve sanitized display names in the UI.
2. Use exclusive creation and no-follow directory-relative opens. Refuse symlinks, junctions and reparse points, verify handle containment and never overwrite unrelated files. Do not execute received files, auto-open playlists or enable network subtitle references.
3. Verify chunk digest, write at index × chunkBytes, flush data before committing verified bits in batched SQLite transactions. Only publish committed ranges to HTTP readers. On restart match peer grant and manifest, rehash persisted ranges and clear invalid bits. Rebuild missing requests from local truth. File length alone is never coverage.
4. Verify whole files before finalization. On mismatch isolate corrupt ranges or reject an inconsistent manifest. Atomically rename within the same volume after releasing active handles. Keep the loopback session stable through playback if Windows locks the file. Load verified sidecars explicitly, preserve ASS styling and test embedded font handling.
5. Pause preserves partials. Cancel offers keep or delete. Offer cleanup of inactive partials after 30 days. Completed movies remain until explicit deletion. Cleanup only touches journal-owned files beneath the validated root, never source media. Revoke active HTTP tokens and close handles before cleanup.

## Early Start · milestone 3.5

Full download remains the default. Use the same writer and range scheduler from milestone 3. Prioritize subtitles, first and last 8 MiB (merge overlaps), additional metadata requested by the demuxer, then sequential video. Promote urgent playback reads above background work with bounded fairness. A tail probe cannot guarantee a complete MP4 moov atom or MKV cues. Fall back to full download if opening or indexing fails.

Bind a read-only HTTP server to 127.0.0.1 on an ephemeral port with a random 256-bit per-playback token. Require exact Host, path and method. No directory listing, redirects, proxying, CORS or token logging. Allow HEAD, GET and single closed, open-ended or suffix byte ranges. Advertise original size and Accept-Ranges. Return 200 for full GET, 206 with correct Content-Range and Content-Length for valid ranges, 416 for unsatisfiable ranges. Ignore unsupported multi-range requests as full GET. Never expose holes, substitute zeros or fake EOF.

Wait for the first requested verified block before sending headers. Promote missing reads and signal a room hold on starvation. Bound concurrency and timeouts. Before headers return 503 for timeout. After headers abort an incomplete response and reopen LibVLC at the last confirmed position after recovery. Cancel abandoned reads on seek. Keep the reader independent from the transfer writer.

Default threshold is 25% of contiguous verified video from byte zero, adjustable 1–100%. Tail bytes do not count toward this threshold. Also require integrity checks for any requested subtitle downloads, matching authenticated manifest, successful duration probe, both users opting in and sufficient projected buffer. Estimate required bytes using measured goodput with a safety discount and remaining runtime at requested speed. Require at least max(30 seconds of media, remaining bytes − conservative goodput × remaining wall time), capped at remaining bytes. Reevaluate after seeks and speed changes. Use demux timestamps where available and a conservative bitrate estimate otherwise. Never equate percentage with playable time.

Below 10 seconds of estimated playable buffer, or immediately on a blocked critical read, issue a high-priority hold. Both clients pause at the host anchor. Refill to at least 30 seconds or verified EOF, recheck forecast, then reschedule only if both were playing and neither has since paused. Out-of-buffer seeks reprioritize target data and metadata. Final hash failure stops playback and quarantines the package. Display estimated safe start separately from the chosen threshold.

## Packaging, releases and acceptance

* Windows x64 ships as one self-contained installer plus portable ZIP with replaceable libvlc.dll, libvlccore.dll and matching plugins. No global VLC, Rust or .NET install required. Disable trimming and native single-file extraction. Load from the app directory. Smoke-test on a clean Windows 11 VM.
* Build the M4 preview on a native GitHub Actions macOS ARM runner. Verify arm64 slices and dylib paths for the host, sidecar, engine and plugins. Package a .app ZIP, sign nested libraries before the app and notarize for public distribution when credentials exist. Label unsigned previews clearly. Linux and Intel macOS remain separate qualification targets.
* Planned release.yml runs on version tags and manual dry runs. Pin actions by commit, restore locked dependencies, run tests, publish per RID, build matching Rust binary once introduced, stage native assets and notices, inspect architectures, smoke-test, generate SBOM and SHA-256 sums, then upload artifacts. Only the tag publishing job gets contents:write. Require all advertised targets to pass before creating a draft release. Keep experimental Mac previews out of the Windows gate. No private signing secrets in PR jobs.
* Include THIRD_PARTY_NOTICES.md, actual license texts, copyright notices, exact source versions, patches and corresponding source access for distributed native components. Audit transitive codec and plugin licenses individually. Preserve replacement and debugging rights under LGPL 2.1. Dynamic linking alone is insufficient. Block public release on unresolved obligations. Project license remains the maintainer's choice.

| Gate | Required evidence before advancing |
|---|---|
| 1 · Local player | Windows build and real MKV/MP4 video and audio, pause, seek, rate, fullscreen, tracks, SRT, styled ASS, repeated open/close. M4 preview repeats locally before claiming Mac support. |
| 2 · Pair and sync | Two processes and two devices. Bad invite, third peer, replay, simultaneous seeks, lost link, rate recovery and Sync Now. Simulate asymmetric delay and jitter. Measure steady-state p95 absolute drift target under 200 ms on a healthy link and zero echo commands. |
| 3 · Complete transfers | 2–10 GB fixtures, >4 GiB offsets, drop, process kill, disk full, checksum corruption, traversal and junction attempts. Verify exact final hashes. Force relay transition and observe zero unapproved bulk payload at a controlled relay. |
| 3.5 · Early Start | MP4 front/end metadata and indexed MKV. Test suffix reads, sparse holes, seek past frontier, slow link, disconnect, manual pause during refill, full verification and fallback. |
| 4 · Release | Clean install, upgrade, uninstall preserving movies, reconnect, signed artifact checks, notices and GitHub dry run. Test Windows ↔ M4 in both sender roles on different networks. |

### Primary references

* [VideoLAN Avalonia integration](https://github.com/videolan/libvlcsharp/blob/3.x/src/LibVLCSharp.Avalonia/README.md) and [external subtitles](https://docs.videolan.me/libvlcsharp/docs/how_do_I_do_X.html)
* [Iroh public relay policy and multipath](https://www.iroh.computer/blog/v1), [relay modes](https://docs.rs/iroh/latest/iroh/endpoint/enum.RelayMode.html) and [connection paths](https://docs.rs/iroh/latest/iroh/endpoint/struct.Connection.html)
* [HTTP range semantics](https://www.rfc-editor.org/rfc/rfc9110.html#section-14) and [canonical JSON](https://www.rfc-editor.org/rfc/rfc8785)
* [GNU LGPL 2.1](https://www.gnu.org/licenses/old-licenses/lgpl-2.1.en.html) and [VideoLAN legal information](https://www.videolan.org/legal.html)

### Approved Windows x64 follow-up after 4.4.0

These are future implementation constraints. Track A ships without a muxer.

* Milestone 2 uses native Avalonia Tools and an in-repository MIT Rust core bundled as bin/subbs-core.exe. Ship from Watch Together releases only. Support -SkipSubbsBuild for C# development. Never contact the standalone Subbs repository at runtime.
* Resolve the Windows x64 LGPL FFmpeg ZIP and checksums.sha256 from the same GitHub release response over HTTPS on explicit download. Verify the exact asset name, SHA-256, license and capabilities before activation. Fail closed if assets rotate or disappear. No startup FFmpeg downloads.
* Milestone 3 bypasses FFmpeg when the container already meets the preference and no eligible sidecars remain. Process and hand off one episode at a time.
* Skip pause acknowledgement when alone. Bound a connected wait to 1.5 seconds, ending sooner on disconnect.
* After validating temp output, save player state, await Task.Run(() => player.Stop()), set player.Media = null, dispose the media handle, then probe the Windows file lock. Only detach Video.MediaPlayer and rebuild the player if still locked. Repeat handle release before rollback after a failed LoadVideo.
* Preserve original attributes, clear ReadOnly only as needed immediately before replacement, and restore attributes on success or rollback. Use a recoverable backup, invalidate media identities and rehash before offering the result.
* Preferences → Transfer offers Keep (suppress embedded duplicates) by default, Move to Recycle Bin, and Archive to _original_subs/. Apply cleanup only after successful replacement and validation.

## Milestone 4 · Windows 4.7.0

This revision supersedes the earlier one-guest assumption. Use the same invite for all guests. Each authenticated endpoint has an independent transport epoch, stream and sequence gate. Approval is FIFO and kicking blocks the endpoint for the rest of the session. The host presents one room epoch to the desktop until the last guest leaves. Guests send intents to the host, which assigns playback revisions and returns authoritative state, including to the requester. A late viewer receives a targeted snapshot. Playback from an existing group continues while that viewer locates the video.

RoomRoster.cs maintains per-guest media, clock, offsets and readiness. Host-only mode restricts playback commands. Local audio, subtitle, volume and offset changes remain available. Replacement waits at most 1.5 seconds for the aggregate pause acknowledgment. A replacement affecting an active group upload stops that transfer and drains readers before reserving the file.

Each receiver has an independent bulk link. scheduler.cjs meters a shared upload budget and admits up to three active senders by default. A shared offer prepares one manifest per episode. All remaining consumers must finish or decline before the next episode is prepared. Temporary files have a lease for startup recovery and are released when the final consumer leaves. Re-offer a disconnected group transfer to reuse verified chunks.
