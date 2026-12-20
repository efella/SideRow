# Watch Together

4.8.0 for Windows x64 and Apple Silicon. Transfer MKV, MP4, MOV, M4V, WebM, AVI or MPEG-TS video in an encrypted room and play local copies in sync. Each viewer chooses subtitles independently. Use this build on all computers for buffering and on-screen playback notices.

## Local muxing tools

Open **Tools → Track & Mux Editor** (Ctrl+M on Windows, ⇧⌘M on macOS) to choose streams, add audio or subtitles, adjust metadata and chapters, then save a copy or replace the original. Drop subtitle or audio files anywhere in the editor. Select a row to edit it and use **?** for the compatibility preview. Keep original preserves MKV, MP4, M4V or MOV. Other inputs default to MKV. Use MKV to preserve ASS styling and bitmap subtitles. **Batch Embed Season Subtitles** matches sidecars by episode or name and writes separate MKV copies. Review the matches before saving. Completed files remain if you cancel a batch.

**Preferences → Tools** can locate an existing matching FFmpeg and ffprobe folder or explicitly download a verified build for your platform. The player searches that preference, the managed local installation, application bin and PATH in order. Startup never downloads FFmpeg. Soft subtitles and stream copy are the defaults. Burn-in requires a build with libx264 and the subtitles filter.

### Replacing a video or sending one file

**Replace original…** in the editor verifies the merged file before swapping it in. If the video is open, playback pauses while the decoder releases the file. Close other applications if prompted, or choose **Save As** to keep the original. A backup is retained through reload. Restart Watch Together after an interrupted swap so it can recover the journal. Keep any unresolved backup until recovery succeeds.

**Preferences → Transfer & Watch Together** has two independent opt-ins. Enable **Embed subtitles into 1 file before sending** to merge the selected subtitles for upload. Enable **Replace my local file with the merged copy** as well to keep the merged version in place. Both start off. With local replacement off, the upload uses a temporary copy. Without eligible subtitles and with the requested container already satisfied, the app sends the existing video directly.

- Choose **Keep original**, **Always MKV** or **Always MP4 faststart**. Keep original uses MKV when embedding into AVI, TS or WebM. MP4 can lose ASS formatting. Use MKV for image-based subtitles.
- **Keep** leaves sidecars in place and suppresses matching embedded duplicates. Other cleanup choices send newly embedded files to the Recycle Bin or move them to `_original_subs/` after a successful local replacement. Shared files are preserved.
- Use 4.8.0 on every device for season transfers. The sender prepares one video at a time, beginning with the selected episode. Total bytes are an estimate until each merged video is ready. Cancelling leaves completed replacements and verified downloads in place.

## Watching together

Use **Create or join room** on the landing screen or toggle **Watch Together** in the title bar. In **Preferences → Transfer & Watch Together**, choose a display name, room size (8 including the host by default, maximum 16), playback permissions and simultaneous uploads (default 3). The default display name comes from your OS account. Check it before joining.

Everyone uses the same invite. The host approves each guest separately and can expand **Participants** to see names, match and transfer status, switch to **Host only**, or kick a guest. A kick blocks that endpoint for the session. New viewers catch up to the host. In groups the host sends files directly to guests. **Send to missing** in Episodes offers that episode only to guests who need it. The upload limit is shared. Each guest should accept or decline a season so it can advance. If a grouped or temporary upload disconnects, offer it again to resume verified chunks.

1. One person opens a movie. Select or drop optional external subtitles alongside it, or add them later. For a quick local check launch the executable twice and mute one player.
2. Choose **Watch together** then **Create room** on one computer. Use **Copy invite** and share privately. The invite contains a secret and candidate network addresses. It expires in ten minutes. Do not post it in issues or screenshots.
3. On the other computer choose **Watch together**, paste the code and select **Join room**. Compare the displayed joining ID over your existing private conversation. Only the host clicks **Accept**.
4. Open your own copy of the same video or use **Transfer** as described below. **Exact Match** uses the transfer manifest or SHA-256 over the size and first and last 64 KiB. It is a quick identifier. Transfers still verify every chunk and the complete file. **Compatible** allows playback within 1.5 s and 0.05 fps. Different cuts can have the same duration. Use **Compare frame** on both machines to share a 160px JPEG each. Drag **Guest offset** to adjust guest time relative to the host in 0.1 s steps. **Mismatch** blocks sync until you switch files or both choose **Play anyway**. By default, everyone can play, pause, seek or change speed. Volume, subtitles and track selection stay local. **Sync now** realigns both players to the host.
5. If the last guest drops, playback pauses. Keep both windows open to reconnect. Press Play again after verification. Open **Watch together** and select **Leave room** to return to solo playback. Closing the host ends the room. Make a new invite after restarting.

In **Preferences → Transfer & Watch Together**, leave **Advanced → Custom relay URL** empty for managed Iroh networking. For a custom Iroh relay enter the same HTTPS URL on both sides before pairing. Service availability and direct connectivity depend on the network. Room status shows the control path, round-trip time and readiness. Transfer has its own network path.

## Send and receive

1. After pairing, open **Room & Transfer → Transfer options** on the sender. Optionally select **Include subtitles** and set the upload rate in MiB/s (0 means unlimited). Click **Send movie**. Only the open video and explicitly included external files are offered. Embedded subtitles remain part of the movie.
2. The receiver can opt into the offered external subtitles or skip them. Choose **Save to…** and select a parent folder. A dedicated Watch Together subfolder keeps this package separate. Choose a trusted local folder with enough space. NTFS is recommended on Windows.
3. Keep the sender open and leave the source files unchanged. Pause or resume on either side. During a network outage leave both windows open. The app reconnects and rechecks saved chunks automatically. If you quit or cancel, pair and offer the same package again, select the same subtitle option and destination, and the app reuses verified data. Cancel retains partials. To discard them, close the transfer and delete only its dedicated download subfolder.
4. If direct transfer is blocked, the app keeps retrying. By default both viewers must confirm relay use. Disabling the prompt in Preferences authorizes relay use for future transfers on this device. Public relays can be slow or rate-limited. Room reconnect resets relay approvals. No movie or subtitle bytes travel on the control connection.
5. For full downloads, select **Open movie** on the receiver after verification. You can independently select embedded tracks, use **Subtitles → Add subtitle file** for your own language, or turn subtitles off.

## Series and shared queues

Open a folder with Ctrl+Shift+O. If a standalone movie is already open, load an episode to reveal the season selector, episode drawer and Series preferences. Episode numbers such as S01E02, 1x02 and E02 sort naturally. The library remembers progress on this computer. Continue Watching resumes locally. In a room both players start paused and use the shared timeline.

- Place captions alongside the video as `Show.S01E02.tr.srt`, under `Subs/S01E02.en.forced.ass`, or inside `Subtitles/Show.S01E02/2_English.srt`. SSA and VTT also work.
- In **Preferences → Playback & Subtitles**, set priorities such as `tr, en, off`. Saved track choices for a particular file take precedence on reopen. Legacy Turkish and Western text detection is approximate. Use the encoding override and reopen the file if needed. The player converts a temporary copy and leaves the original intact.
- Expand **Send season or episode range**, choose the group, range and starting episode, then select **Send selection**. Preferred languages only uses the sender's subtitle priorities before Off. An empty preference list sends no external captions in that mode.
- On the receiving side choose a trusted destination. The app scans its subfolders for reusable media by size and SHA-256. It sends selected external subtitles first, followed by the starting episode, subsequent episodes and finally any earlier episodes. The transfer supports up to 128 episodes, 32 external tracks per video, 1,024 files and 512 GiB per package.
- Up Next detects Credits, Ending and Outro chapters in the final 15% or uses the configured remaining time (90 seconds over 20 minutes, otherwise 45). The countdown needs both viewers ready and Up Next enabled. For videos shorter than the threshold it waits until the end. Cancel dismisses it for both viewers.
- **Preferences → Storage** on Windows previews matching app-created files before permanent removal. Files count as watched at 95% or the end. Reused local files, changed files and active playback are excluded. Partial files are retained for resume.

## Early Start

On the receiver, expand **Transfer options** and check **Early Start** before choosing **Save to…**. Leave the threshold at 25% or adjust it. Leave Early Start unchecked or set 100% to wait for completion. If you left it unchecked, you can still choose **Enable Early Start (25%)** while downloading. The reader starts with the next available movie chunk.

The partial movie opens paused. When both players are ready, either viewer can choose **Start movie** in the transfer panel or press Space. The download continues in the background.

The threshold counts consecutive verified movie bytes from the beginning. Total transfer progress also includes subtitles and the movie tail. Verification rounds up to a 4 MiB chunk boundary. Very short files can finish first. In that case use **Open movie** after verification.

The receiver checks the authenticated manifest and each downloaded chunk before playback, then verifies the entire movie at completion. The buffer time is an estimate based on duration and verified byte ranges. Variable bitrate, slow connections and unusual indexes can cause additional pauses. Seeking into missing material prioritizes that area. Both players pause on a low buffer and resume together after refill. Press Space during a hold to cancel automatic resume. If a partial movie cannot open, let the download finish and open the verified file.

## Local player settings

* **Subtitles → Subtitle appearance** saves the font family, size, color, bold, outline, background opacity and bottom margin on this computer. Drag the CC size readout or use Ctrl+wheel for 5% steps. Size changes reload the local video. Incoming room commands wait for the decoder to finish reloading. External ASS/SSA is scaled using a temporary copy. Embedded ASS retains its authored size. Bitmap and burned-in subtitles cannot be restyled like text.
* **Audio → Equalizer** selects a VLC preset or Off. Use the timing controls in Audio or Subtitles for local track delay. **View** includes aspect ratio, crop and zoom.

## Windows x64

Movies open paused. In fullscreen, move the mouse to show the floating playback bar. It stays visible while paused or while the pointer is over the bar, then hides after three seconds of inactivity during playback. Click the timecode to switch between total and remaining time. Drag the speed or volume number horizontally. Double-click either number to reset it. **AUD** and **CC** change local tracks. Hover over the seek bar for time and chapter names. The second line shows transfer progress, which can run ahead of playable contiguous data.

The inspector button opens **Room & Transfer**, **Sync & Filters** and **Media Info**. Use **Sync now** inside Room & Transfer. Night Mode enables the VLC compressor on the next movie load. Picture adjustments and equalization are local. When a room is active, seeking and speed changes affect both viewers.

Open a folder to browse supported video files recursively. Inaccessible entries and links are skipped. A single video opens paused. In a multiple-video folder click a row to open it paused, or use **Play** to start solo playback. **Send** offers the selected video to a connected partner. Without a connection it opens the room controls. The CC badge checks embedded tracks and matching sidecar names. Matching external subtitles attach automatically.

The player keeps versioned preferences in `preferences.json` and a local fingerprint lookup in `library-index.json` under the app data directory. Room peers exchange display titles, episode tokens, media timing, fingerprints and queue readiness. Auto-follow of matching local episodes is opt-in. No file is sent in response to a request until you choose Send.

The app stores per-file positions, track IDs and delays locally in `%LOCALAPPDATA%\WatchTogether\playback` on Windows. The key uses file path, size and modification time. Positions near the beginning and end are discarded. Position restore is solo only and partial downloads are excluded. Both windows on one Windows account share the same history.

Play, pause and seek briefly display an icon over the movie. Each player shows who paused using the local subtitle font, color and scaled text size, even with subtitle tracks turned off. Buffering, stalled playback and reconnecting have separate messages. After reconnecting, wait for both players to be ready and press Play.

To package a Windows release, run `./packaging/Build-Windows.ps1` from PowerShell with the .NET 10 SDK and Node.js 24 x64, Rust x64 MSVC and the MSVC build tools available. Run `./packaging/Build-SubbsCore.ps1` once for local desktop development. Use `-SkipSubbsBuild` on subsequent packaging runs to reuse the existing helper. It produces a portable directory, a checked ZIP and a SHA-256 file in `artifacts`. Choose a fresh `-Version` for another build. Use `-SkipRestore` only with previously restored Windows x64 dependencies.

Extract the entire portable ZIP and open WatchTogether.Desktop.exe. Keep the executable beside the DLLs, peer and libvlc directories. Select or drop one video together with optional SRT and ASS files. The compact player has menus for playback speed, audio and subtitle tracks. Use **Watch together** to open the room controls.

## Shortcuts

On macOS use ⌘ for Ctrl and ⌥ for Alt. Use ⇧⌘H for minimal interface and ⇧⌘M for the editor. F and ⌃⌘F toggle fullscreen. ⌘W closes the editor, batch, preferences and command palette windows.

| Shortcut | Action |
|---|---|
| Ctrl+, | Open Preferences |
| Shift+N / Shift+P | Switch to next / previous episode |
| Shift+E | Toggle the episode drawer |
| Ctrl+wheel or Ctrl+plus / minus | Adjust subtitle size |
| Ctrl+O | Open a movie and optional subtitles |
| Ctrl+Shift+O | Open a folder |
| Ctrl+F | Search the current library, or choose a folder if the library is closed |
| Ctrl+K | Search commands and shortcuts |
| I or Tab | Show playback stats, peer RTT, drift and estimated buffer |
| E | Advance a frame. Shared steps pause both players and seek by the nominal frame interval, which can be approximate on variable-frame-rate media. |
| Shift+H, Shift+J, Shift+K | Mark the sound, mark its subtitle, then align subtitle timing |
| A / C | Cycle aspect ratio or crop |
| L | Set loop start, set end, clear loop. In a room the initiating player sends the repeated seeks. |
| Shift+S | Save a full-resolution PNG under Pictures / Watch Together |
| T | Toggle always on top |
| Ctrl+L | Add subtitles during playback |
| Space | Play or pause |
| Left / Right | Jump 10 seconds, 3 with Shift or 60 with Ctrl |
| M | Mute or restore volume |
| Up / Down | Adjust local volume by 5 percentage points up to 200%. Drag the fader up to 125% or scrub the percentage up to 200%. The mark shows 100%. Boosting may distort loud audio. |
| G / H | Subtitles 50 ms earlier / later |
| J / K | Audio 50 ms earlier / later |
| Ctrl+H | Hide or restore controls while staying in a window |
| F or F11 | Toggle fullscreen |
| Escape | Return to the regular player |

To build from source use the .NET 10 SDK and Node.js 24. From the repository root in PowerShell run

    dotnet restore WatchTogether.slnx -r win-x64 -p:SelfContained=true --locked-mode
    dotnet publish src/WatchTogether.Desktop -c Release -r win-x64 --self-contained true --no-restore -o artifacts/player
    npm ci --prefix native/peer --ignore-scripts
    node packaging/stage-peer.cjs artifacts/player
    Copy-Item THIRD_PARTY_NOTICES.md, packaging/licenses artifacts/player -Recurse

For the synthetic test install FFmpeg with libx264 support and run the following from the repository root. This build opens a test window briefly and closes automatically. The normal player excludes the test entry point.

    ./tests/New-PlaybackFixtures.ps1
    ./tests/Make-FormatFixtures.ps1  # once, with FFmpeg on PATH
    dotnet publish src/WatchTogether.Desktop -c Release -r win-x64 --self-contained true --no-restore -p:SmokeTest=true -o artifacts/test
    Start-Process ./artifacts/test/WatchTogether.Desktop.exe -Wait
    Get-Content artifacts/smoke.log

Expect PASS after all seven containers. Tests check video output, time progression, track counts, pause, seek and rate. They exercise fullscreen switching. They do not measure speaker output or inspect subtitle pixels.

After generating the fixtures, run the transport and two-player checks using

    node tests/peer.cjs
    node --test tests/storage.test.cjs tests/ranges.test.cjs
    node tests/transfer.cjs
    dotnet publish src/WatchTogether.Desktop -c Release -r win-x64 --self-contained true --no-restore -p:RoomTest=true -o artifacts/RoomTest
    node packaging/stage-peer.cjs artifacts/RoomTest
    ./tests/Run-RoomSmoke.ps1

For a local host and three guests, run the transport and desktop tests.

    node tests/group.cjs
    dotnet publish src/WatchTogether.Desktop -c Release -r win-x64 --self-contained true --no-restore -p:GroupTest=true -o artifacts/GroupTest
    node packaging/stage-peer.cjs artifacts/GroupTest
    ./tests/Run-GroupSmoke.ps1

For partial playback tests use the longer fixtures and a separate test build.

    ./tests/New-EarlyFixtures.ps1
    dotnet publish src/WatchTogether.Desktop -c Release -r win-x64 --self-contained true --no-restore -p:EarlyTest=true -o artifacts/EarlyTest
    node packaging/stage-peer.cjs artifacts/EarlyTest
    ./tests/Run-RoomSmoke.ps1 -Fixture early.mp4
    ./tests/Run-RoomSmoke.ps1 -Fixture early.mov
    ./tests/Run-RoomSmoke.ps1 -Fixture early-tail.mp4
    ./tests/Run-RoomSmoke.ps1 -Fixture early.mkv

The room test uses two muted local Windows processes with public discovery and relays disabled. Logs are written to a unique folder under artifacts. The optional command `node tests/peer.cjs --managed` also checks managed relay availability and pairing with disposable keys.

## Apple Silicon

With .NET 10 ARM64, Node.js 24 ARM64, Xcode command line tools and Rust with the aarch64-apple-darwin target, run `./packaging/Build-Mac.sh --version 4.8.0`. Open `artifacts/Watch Together.app`. The script checks VideoLAN’s ARM64 disk image, bundles the native components and creates a DMG and ZIP with SHA-256 files. Local builds use ad hoc signing by default. Public distribution requires Developer ID signing and notarization.

## Manual acceptance on Windows and M4

1. Open a movie with audio and verify picture, sound, aspect ratio and clean shutdown. Reopen a second file in the same window.
2. Select the generated MKV, SRT and ASS together. Switch between the two tones, embedded subtitles, plain SRT, styled ASS and disabled subtitles. Check yellow ASS text at 1–4 seconds and italic text at 6–9 seconds.
3. Repeat with the MP4. Check seeking during pause, speed selection, volume, fullscreen and Escape.
4. Try a long 1080p movie with non-ASCII filenames and several subtitle tracks. Record OS, codec, failing action and observed result without including personal media.
5. After networking milestones repeat with Windows hosting and the M4 joining, then reverse roles. Test an interrupted transfer, relay refusal, a seek from each machine and recovery after Wi-Fi loss.

See [third-party notices](THIRD_PARTY_NOTICES.md) before distribution. This repository does not yet grant an open-source license for the application itself.
