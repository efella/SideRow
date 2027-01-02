# SideRow user guide

See [README.md](README.md) for downloads, first-launch notes, and build instructions.

## Local muxing tools

Open **Tools → Track & Mux Editor** (`Ctrl+M` on Windows and Linux, `⇧⌘M` on macOS) to pick streams, add audio or subtitle tracks, edit metadata and chapters, and save a new copy or replace the original file. Drop subtitle or audio files anywhere in the editor, click a row to edit its properties, and click **?** for the compatibility preview. **Keep original** keeps MKV, MP4, M4V, or MOV containers as they are, while other input formats default to MKV. Use MKV to keep ASS styling or bitmap subtitles.

**Batch Embed Season Subtitles** matches sidecar files by episode number or filename and writes separate MKV copies. Check the matched list before saving; if you cancel partway through, files that already finished stay on disk.

Under **Preferences → Tools**, point SideRow to an existing FFmpeg and ffprobe folder or download a verified build for your platform. SideRow checks that configured folder first, then its managed local install, the app `bin` directory, and finally `PATH`. Nothing is downloaded at startup. Soft subtitles and stream copy are the defaults; burning subtitles into the video requires an FFmpeg build with `libx264` and the `subtitles` filter.

### Replacing a video or embedding before sending

**Replace original...** in the editor checks the merged file before swapping it into place. If that video is open in SideRow, playback pauses so the decoder releases the file lock. If prompted, close any other program holding the file, or use **Save As** to keep the original untouched. SideRow keeps a backup until the new file has opened and then deletes it, so make a copy first if you might want the old file. If a swap is interrupted, restart SideRow so it can recover from its journal. Leave any unresolved backup alone until recovery finishes.

**Preferences → Transfers** has two separate opt-in settings, both off by default. Turn on **Embed subtitles into 1 file before sending** to merge selected subtitles into the video for upload, and turn on **Replace my local file with the merged copy** as well to keep that merged version in place. With local replacement off, uploads use a temporary copy. If there are no eligible subtitles to embed and the file is already in the chosen container, the app sends your existing video directly.

- Container mode can be **Keep original**, **Always MKV**, or **Always MP4 faststart**. **Keep original** switches to MKV when embedding into AVI, TS, or WebM. MP4 can drop ASS formatting, so stick to MKV for styled text or image-based subtitles.
- After a successful local replacement, **Keep** leaves sidecar files where they are and hides matching embedded duplicates during playback. The other cleanup choices send newly embedded sidecars to the Recycle Bin or Trash, or move them into `_original_subs/`. Shared sidecar files are left untouched.
- Run SideRow `1.0.0` or later on every device for season transfers. The sender prepares one video at a time, starting with the selected episode, so the total byte count is an estimate until each merged file is ready. Cancelling leaves already-completed local replacements and verified downloads in place.

## Watching together

Click **Create or join room** on the landing screen or **Watch Together** in the title bar. Under **Preferences → Rooms**, you can change your display name (it defaults to your OS account name, so check it before joining), the room size (8 people including the host by default, up to 16), playback permissions, room chat overlay visibility, and Discord Rich Presence settings. The number of simultaneous uploads (default 3) is under **Preferences → Transfers**.

Everyone joins with the same 12-character room code. Anyone who has it can join by default. To accept each guest yourself, turn on **Approve before joining**. **Lock room** stops new people from joining, and **Rotate code** replaces the code without disconnecting anyone. Someone already in the room can reconnect after a rotation without the new code. A guest who drops out while the room is locked cannot return until you unlock it. Expand **Participants** to see display names, file match status, and transfer progress, switch playback control to **Host only**, or kick a guest (kicking blocks that peer for the rest of the session). New guests catch up to the host automatically. In multi-person rooms, the host sends files directly to guests, and **Send to missing** in the Episodes list sends an episode only to guests who do not have it yet. Upload slots are shared across guests. Each guest needs to accept or decline a season offer so the queue can move on; if a grouped or temporary upload disconnects, send it again to resume from verified chunks.

1. Open a movie on one computer and optionally select or drop external subtitles alongside it (you can also add subtitles later). For a quick local test, launch SideRow twice and mute one window.
2. Click **Watch Together**, then **Create room**, then **Copy code**, and share the code privately. If SideRow reports that DHT is unavailable, open **Direct code (fallback)** and share the longer `SR1-` code instead. Direct codes expire after 10 minutes. Do not paste either kind of code into issues or screenshots.
3. On the other computer, click **Watch Together**, paste the code, and click **Join room**. If the host turned on **Approve before joining**, compare the joining ID over your private chat before the host clicks **Accept**.
4. Open your own copy of the video, or transfer it as described below. **Exact Match** checks the transfer manifest or a SHA-256 hash of the file size plus the first and last 64 KiB as a quick check (file transfers still verify every chunk and the full file). **Compatible** allows sync within 1.5 s duration and 0.05 fps. Because different cuts can share a duration, viewers can click **Compare frame** to exchange a 160 px JPEG, and a guest can adjust **Offset** in 0.1 s steps relative to the host (on 1-on-1 Exact Match, click **Manual sync offset…** to reveal it). **Mismatch** blocks sync until you switch files or agree to **Play anyway**. By default, anyone can play, pause, seek, or change speed while volume, subtitles, and track selection stay local. Click **Sync now** to realign players to the host.
5. If a connection drops, playback continues for up to 5 seconds while SideRow reconnects, and the room status reads **Reconnecting…**. If it takes longer, playback pauses and a warning appears. Keep the windows open to reconnect, then press `Space` once verification finishes. Open the room panel and select **Leave** to return to solo playback. Closing the host window ends the room, so create a new room after restarting.

In **Preferences → Network**, leave **Custom relay** empty to use the default public n0 relays. For a custom Iroh relay, enter the same HTTPS URL (or `http://localhost:…` for local testing) on all devices before pairing. You can also set a fixed **Host UDP port** (for router or VPN port forwarding) and toggle **Automatic router port mapping (UPnP / NAT-PMP)**. Room status shows the control path (`siderow/1`), round-trip time, and readiness, while file transfers use a separate connection (`siderow/files/1`).

### Continuing a movie together

If the host opens a video they had already started, SideRow shows two buttons over the picture: **Resume from** with the saved time **for everyone**, and **Start from 00:00**. Everyone in the room follows the host's choice. Pressing play without choosing starts from the beginning. A guest's own saved position is not used in a room.

### The next episode opens on its own

When the host moves to the next episode, SideRow looks for it on each guest's computer: in their library and downloads, in the folder of the file they have open, and in the season folders next to it. A guest who opened Episode 1 with **Open File** doesn't need to add a library folder.

SideRow first looks for the same file by its size and a hash of its beginning and end. If there isn't one, it goes by the show name and episode number, so a copy in another format or quality works too.

### Direct and relay connections

The badge in the title bar shows how you are connected:

- **Direct:** you are connected without a relay in between.
- **Relay:** the connection goes through a relay server. It stays encrypted, but it can be slower.
- **Direct and relay:** the host sees this when some guests are direct and others are not.

A connection often starts on a relay and changes to direct within a few seconds. If it stays on **Relay**, turn on **Automatic router port mapping (UPnP / NAT-PMP)** in **Preferences → Network**, or set a fixed **Host UDP port** and forward it in your router. Some networks, such as mobile data or a company VPN, may only allow a relay.

**How rooms and codes work** and **Direct or relay?** in the room panel open the matching section of the docs in your browser.

### Room chat, ready check, subtitle sharing, and Discord

- **Room chat and quick pings:** Press `Enter` during playback to open the chat input bar above the controls, or use **Room chat** inside **Room & Transfer**. Quick pings (`Wait`, `Ready`, `Haha`, `Nice`) send a one-click note to the room. Turn the overlay feed on or off in **Preferences → Rooms** or from the command palette.
- **Ready check:** In a room with at least one guest, the host can click **Ready check** in **Room & Transfer** (or the command palette). Guests get a **Ready / Not yet** prompt. The check times out after 35 seconds and cancels automatically if the host starts playback.
- **Direct subtitle sharing:** Any viewer in a room can click **Share subtitle** (or use **Subtitles → Share subtitle to room** / **Share subtitle file…**) to send an `.srt`, `.ass`, `.ssa`, or `.vtt` file up to 25 MiB over `siderow/files/1`. Guests validate and auto-load the received subtitle; in group rooms, the host relays it to the rest of the room.
- **Discord Rich Presence:** Under **Preferences → Rooms → Discord**, choose **Off**, **Activity only (hide title)** (default), or **Full (show title and episode)**. With **Allow Discord room invites** enabled, hosts publish compact binary `SR1-` invites (up to 128 characters) via Discord `secrets.join` and auto-renew them before expiry. When you accept an invite in Discord, SideRow asks before it joins, and says so if you'd leave a room. Direct P2P reveals your IP address to accepted peers, so avoid posting invites in public servers.

## Sending and receiving files

1. After pairing, open **Room & Transfer → Transfer options** on the sender. Check **Include subtitles** if desired, set an upload speed limit in MiB/s (`0` means unlimited), and click **Send movie**. Only the currently open video and explicitly included external files are sent (embedded subtitles are already part of the video).
2. On the receiver, opt into or skip the included external subtitles, click **Save to...**, and pick a parent folder. SideRow creates a managed `SideRow/` subfolder (indexed with `.siderow-library.json`) to keep this transfer separate. Pick a trusted local folder with enough free space (NTFS is recommended on Windows). A drive formatted as FAT32, like many USB sticks, can't hold a file of 4 GiB or more. SideRow checks this before the download starts and tells you.
3. Keep the sender open and do not change the source files while the transfer runs. Either side can pause or resume. During a network outage, leave both windows open so the app can reconnect and recheck saved chunks on its own. If you quit or cancel, pair again and send the same package with the same subtitle option and destination folder to reuse verified data. Cancelling keeps the part that arrived. To remove it, click **Delete partial download** in the transfer panel. This works while the download runs, while it's paused and after you cancel it, and SideRow asks before it deletes anything.
4. SideRow tries a direct connection for 2.75 seconds and keeps trying while the relay prompt is open; if a direct path opens, the prompt closes automatically. Otherwise, choose **Use relay** for this transfer, **Always allow** for this device, or **Cancel** to stop. Both peers have to allow relay use for it to engage, and you can change **Automatically allow relay fallback for file transfers** in **Preferences → Transfers** at any time. A file has its own connection, so SideRow can ask about a relay even when the room itself is direct. The badge next to progress shows the transfer path. Public relays can be slow or rate-limited, and reconnecting to a room resets relay approvals. Video and subtitle bytes never travel on the `siderow/1` control connection.
5. If the sender's file is moved, deleted or changed, or its drive is disconnected, the transfer stops and both people see the name of the file and the reason. Put the file back and send it again to continue from the part that arrived. A changed file has to start again.
6. For a full download, click **Open movie** on the receiver after verification completes. You can then choose embedded tracks, use **Subtitles → Add subtitle file** for another language, or turn subtitles off.

## Series and shared queues

Open a folder with `Ctrl+Shift+O` (Windows and Linux) or `⇧⌘O` (macOS). If a standalone movie is already open, loading an episode reveals the season selector and the episode drawer. Episode numbers such as `S01E02`, `1x02`, and `E02` sort naturally. The library remembers playback progress on your computer for Continue Watching, while in a room both players start paused on the shared timeline.

- Place external captions alongside the video as `Dark.S01E02.tr.srt`, under `Subs/S01E02.en.forced.ass`, or inside `Subtitles/Severance.S01E02/2_English.srt`. SSA and VTT files also work.
- In **Preferences → Playback** and **Preferences → Subtitles**, set language priorities such as `tr, en, off`. Track choices saved for a specific file take precedence when you reopen it, and series episodes also share saved audio, subtitle, and crop choices across the show via `series-tracks.json`. Automatic detection for legacy Turkish and Western text encodings is approximate, so if text looks wrong, pick an encoding override and reopen the file; SideRow converts a temporary copy and leaves the original file intact.
- Expand **Send season or episode range**, pick the group, range, and starting episode, then click **Send selection**. Preferred-languages mode uses the sender's subtitle priority list up to `Off` (an empty list sends no external captions in that mode).
- On the receiver, choose a trusted destination folder. SideRow scans subfolders there for reusable local media by size and SHA-256. Transfers send selected external subtitles first, followed by the starting episode, later episodes, and finally any earlier episodes. A transfer package supports up to 128 episodes, 32 external tracks per video, 1,024 files, and 512 GiB total.
- Up Next detects `Credits`, `Ending`, and `Outro` chapters in the final 15% of the video, or uses the configured remaining time (90 seconds for videos over 20 minutes, 45 seconds otherwise). You can change both times in **Preferences → Playback**. The countdown requires Up Next enabled and everyone in the room ready; for videos shorter than the threshold, it waits until the end. Clicking Cancel dismisses it for the room.
- Hosts can choose **Next episode** before a transfer finishes; the episode opens paused and shows transfer progress. For an unsent episode, pick **Send this episode** or **Choose episodes...**. The receiver opens the host's matching episode once it is playable. Background downloads never advance playback on their own; if you are still watching an episode, finish it or press `Space` to join the host.
- **Preferences → Storage** previews matching app-created files before permanent removal. Files count as watched at 90% or the end, and cleanup skips reused local files, changed files, active playback, and partial downloads kept for resume.
- **Unfinished downloads** on the same page lists downloads that stopped and haven't been used for a week, in the download folders SideRow knows. You can delete each one. SideRow only lists files it made itself and leaves out a download that is running.

## Finding something in the Library

The search box looks through titles and file names. **Filters** narrows the list by watch status, year and genre, and you can sort by recently watched, recently added, title, year or rating. After you finish an episode, the next one appears in **Continue Watching** as **Up next**, also when it is in the next season.

### IMDb ratings and genres

Under **Preferences → Library**, choose **Movies and series** (a download of about 230 MiB) or **Movies, series and episodes** (about 285 MiB) and click **Download**. SideRow builds an index of about 50 MiB from IMDb's public datasets and deletes the downloaded files. It only downloads when you click **Download** or **Update**, and **Delete** removes the index. While a movie plays or a file is being sent, the download waits. It continues on its own about 10 seconds after both have stopped. IMDb allows these files for personal and non-commercial use.

After the first download you can turn on **Check for newer data once a week**. When SideRow starts, and at most once in seven days, it asks IMDb's server whether the files have changed and then shows a message on that page. It is off by default and never downloads the data itself.

Titles are matched on your computer by the title and year in the file or folder name. Without a year, SideRow shows a rating only when one title is far better known than the others with the same name. Once a movie is matched, its menu has **Open on IMDb** and **Open on Letterboxd**. Series have the IMDb link only.

### Letterboxd

Export your data on the Letterboxd website under **Settings → Data**, then choose the ZIP with **Import ZIP…** in **Preferences → Library**. SideRow reads `watched.csv`, `ratings.csv` and `watchlist.csv`. You can then filter by your watchlist or by what you haven't logged, and sort by your own rating. The import does not update by itself, so import a new export when your account has changed.

## Watching from a link

`Ctrl+U` (`⌘U` on macOS) opens a direct video link or a public video page. Pages need yt-dlp, which SideRow offers to download the first time. Many YouTube videos also need a JavaScript runtime: SideRow uses Deno, Node.js 22 or newer, or QuickJS if you have one, and can download QuickJS. **Preferences → Tools** installs and updates both and sets the highest quality, 1080p at first. Videos behind a login, payment or copy protection do not open.

In a room, everyone's computer opens the same page address, so each person needs yt-dlp. The first time someone else opens an address from a site, SideRow shows you the site and the address and waits for you to click **Play**. It remembers the answer for that site until you leave the room. If you click **Cancel**, you stay in the room without the video, and **Room & Transfer** has a button to open it later. The others can play without you, and the participants list shows **Without this video** next to your name. If you open it later, you join at the current time. A host on SideRow 1.1 keeps waiting until you open it. While the question is still open, the room waits for your answer. When someone's video has to load, the room waits and goes on by itself. If the site stops serving the video in the middle, SideRow asks it for a new address and continues from the same time.

## Early Start

On the receiver, expand **Transfer options** and check **Early Start** before clicking **Save to...**. Leave the threshold at 25% or adjust it, or leave Early Start unchecked (or set it to 100%) to wait for the complete download. If you left it unchecked at first, you can still click **Enable Early Start (25%)** while downloading, and playback starts reading from the next available movie chunk.

The partial video opens paused. When everyone in the room is ready, any permitted viewer can click **Start movie** in the transfer panel or press `Space`, while the download continues in the background.

A player needs the video's index to open it and to jump around, and many files have it at the end. SideRow finds the index in the first part of an MP4, MOV, MKV or WebM file and fetches it next. If it can't find one, it fetches the end of the file instead.

While guests are downloading, the host sees a thin green line under the timeline. It marks the parts everyone already has. Point at the timeline to see whether everyone has that part. If you jump somewhere else, the room waits until it has arrived. The line doesn't appear while someone downloads without Early Start or with SideRow 1.1, because the host can't tell what they have.

The threshold counts contiguous verified movie bytes from the start of the file, while total transfer progress also includes subtitles and the index of the video. Verification rounds up to 4 MiB chunk boundaries, so very short files can finish before Early Start triggers; in that case, click **Open movie** after verification.

The receiver verifies the authenticated manifest and each downloaded chunk before playback, then checks the entire movie once the download finishes. Buffer time is an estimate based on duration and verified byte ranges, so variable bitrate, slow links, and unusual container indexes can cause extra pauses. Seeking into an undownloaded area fetches that section next. Both players pause on a low buffer and resume together after refill (press `Space` during a hold to cancel automatic resume). If a partial file cannot open, wait for the download to finish and open the verified file.

## Fixing subtitle timing

**Subtitles → Fix timing automatically** compares the subtitle with another one for the same video and corrects a constant shift or a different frame rate (23.976, 24 or 25). It compares when lines appear, not the words, so the two can be in different languages. The other subtitle can be a track inside the video or a file you have open. FFmpeg is needed to read tracks inside MP4 files, but not for MKV.

When there is no other subtitle, SideRow compares the lines with the speech in the video. You can also choose this yourself with **Compare with → Sound of the video**. It uses the audio track that is playing, and it needs FFmpeg. If FFmpeg is missing, **Set up FFmpeg…** adds it and then starts again. SideRow listens to five parts of the video and looks for a shift of up to 5 minutes. At least three parts have to agree, otherwise the timing stays as it is. The video has to be at least 6 minutes long, and a film with little speech often can't be matched.

**Cancel** stops the comparison. It also stops when you open another movie or leave the room, and after three minutes. A stopped comparison never changes the timing. When something goes wrong, the message says which file or program was the problem, and `logs/siderow.log` in SideRow's data folder has the details. You can always move a subtitle by hand under **Track timing**.

With another subtitle, SideRow shows how many lines start together. Below 75% it asks you to check a few lines, and when too few fit it changes nothing. It cannot fix a subtitle made for a different cut. The subtitle file stays as it is: SideRow remembers the correction, **Undo** removes it, and a subtitle you share with the room is sent with the corrected times. To do this after each OpenSubtitles download, turn on **Fix the timing of downloaded subtitles** in **Preferences → Subtitles**.

## Local player settings

- Under **Subtitles → Subtitle appearance**, you can save font family, size, color, bold, outline, background opacity, and bottom margin on this computer. Drag the CC size readout or use `Ctrl+wheel` for 5% steps. Changing size reloads the local video, and incoming room commands wait until the decoder finishes reloading. External ASS/SSA is scaled via a temporary copy, while embedded ASS keeps its original size. Bitmap and burned-in subtitles cannot be restyled like text.
- **Audio → Equalizer** selects **Dialogue Boost**, a VLC preset, **Custom**, or **Off**. Your preset and custom 10-band slider levels persist across restarts. Use the timing controls in **Audio** or **Subtitles** for local track delay, and **View** for aspect ratio, crop presets, **Auto-crop black bars** (requires FFmpeg), zoom, and **Mini-player** (`Shift+T`).
- When a file contains chapters, **Playback → Chapters** lists them and `[` / `]` jump to the previous or next chapter. If an opening chapter is detected near the start, a **Skip intro →** button appears in the bottom-right corner. Press `Ctrl+Z` (`⌘Z`) to undo recent seeks.
- **Mini-player** (`Shift+T`) shrinks the window to a draggable always-on-top corner player with hover controls; press `Shift+T` or `Esc` (or click **Exit mini**) to restore the main window.

## Playback interface and local state

Videos open paused. In fullscreen, move the mouse to show the floating playback bar; it stays visible while paused or while the pointer is over it, then hides after 3 seconds of inactivity during playback. Click the timecode to switch between total and remaining time. Drag the speed or volume number horizontally to adjust it, or double-click either number to reset it. **AUD** and **CC** change local tracks. Hover over the seek bar for timestamps and chapter names; the second line shows transfer progress, which can run ahead of contiguous playable data.

The inspector button opens **Room & Transfer**, **Sync & Filters**, and **Media Info**. Use **Sync now** inside **Room & Transfer**. Night Mode enables the VLC compressor on the next video load. Picture adjustments and equalization stay local, while seeking and speed changes affect both viewers when a room is active.

Opening a folder scans recursively for supported video files and skips inaccessible entries and links. A folder with a single video opens it paused; in a multi-video folder, click a row to open it paused or click **Play** to start solo playback. **Send** starts a transfer of the selected video to a connected peer, or opens the room controls if you are not connected. The CC badge checks embedded tracks and matching sidecar filenames, and matching external subtitles attach automatically.

SideRow stores local settings and state in these directories:

- **Windows preferences:** `%APPDATA%\SideRow` (`preferences.json`)
- **Windows data, playback history, logs, and caches:** `%LOCALAPPDATA%\SideRow` (`playback`, `series-tracks.json`, `library-index.json`, `subtitle-timing.json`, `imdb.index`, `letterboxd.json`, `tools`)
- **macOS preferences and app data:** `~/Library/Application Support/SideRow`, with the same file names
- **macOS caches:** `~/Library/Caches/SideRow`
- **Linux preferences:** `~/.config/SideRow` (or `$XDG_CONFIG_HOME/SideRow`)
- **Linux data and playback history:** `~/.local/share/SideRow` (or `$XDG_DATA_HOME/SideRow`)
- **Linux caches:** `~/.cache/SideRow` (or `$XDG_CACHE_HOME/SideRow`)
- **Snapshots:** `Pictures/SideRow`
- **Managed downloads:** `SideRow/` with `.siderow-library.json`

Managed download folders registered for cleanup are scanned automatically by the library and auto-matching lookup, even if not added manually as library folders. Room peers exchange display titles, episode tokens, media timing, fingerprints, and queue readiness. An idle or waiting receiver can automatically open an exact local match for the episode requested by the host, and enabling auto-follow in Preferences also lets it replace a paused compatible copy with an exact local match. No file is sent in response to a request until you click **Send**.

Per-file positions, track IDs, and delays are stored locally under `playback`, identified by file path, size, and modification time. Positions near the beginning and end are discarded, position restore only runs in solo playback, and partial downloads are excluded.

GitHub Releases builds check for updates at most once every 12 hours unless turned off in **Preferences → General**.

Play, pause, and seek briefly show an icon over the video. Each player shows who paused using the local subtitle font, color, and scaled text size, even when subtitles are turned off. Buffering, stalled playback, and reconnecting each have their own status message; after reconnecting, wait for both players to be ready and press `Space`.

## Shortcuts

On macOS, use `⌘` for `Ctrl` and `⌥` for `Alt`. Use `⇧⌘H` for the minimal interface and `⇧⌘M` for the editor. `F` and `⌃⌘F` toggle fullscreen. `⌘W` closes the editor, batch, preferences, and command palette windows.

| Shortcut | Action |
|---|---|
| `Ctrl+,` | Open Preferences |
| `Shift+N` / `Shift+P` | Switch to next / previous episode |
| `Shift+E` | Toggle the episode drawer |
| `Ctrl+wheel` or `Ctrl+plus` / `minus` | Adjust subtitle size |
| `Ctrl+O` | Open a movie and optional subtitles |
| `Ctrl+Shift+O` | Open a folder |
| `Ctrl+F` | Search the current library, or choose a folder if the library is closed |
| `Ctrl+K` | Search commands and shortcuts |
| `I` or `Tab` | Show playback stats, peer RTT, drift, and estimated buffer |
| `E` | Advance a frame. Shared steps pause both players and seek by the nominal frame interval, which can be approximate on variable-frame-rate media. |
| `Shift+H`, `Shift+J`, `Shift+K` | Mark the sound, mark its subtitle, then align subtitle timing |
| `A` / `C` | Cycle aspect ratio or crop |
| `L` | Set loop start, set end, clear loop. In a room, the initiating player sends the repeated seeks. |
| `Shift+S` | Save a full-resolution PNG under `Pictures/SideRow` |
| `T` | Toggle always on top |
| `Ctrl+L` | Add subtitles during playback |
| `Space` / `K` | Play or pause |
| `Left` / `Right` | Jump 10 seconds, 3 with `Shift`, or 60 with `Ctrl` |
| `M` | Mute or restore volume |
| `Up` / `Down` | Adjust local volume by 5 percentage points up to 200%. Drag the fader up to 125% or scrub the percentage up to 200%. The mark shows 100%; boosting may distort loud audio. |
| `G` / `H` | Subtitles 50 ms earlier / later |
| `J` / `U` | Audio 50 ms earlier / later |
| `Ctrl+Z` | Undo last seek (up to 10 entries) |
| `[` / `]` | Jump to previous / next chapter |
| `Enter` | Open room chat input (while connected in a room) |
| `Shift+T` | Toggle always-on-top mini-player |
| `Ctrl+H` | Hide or restore controls while staying in a window |
| `F` or `F11` | Toggle fullscreen |
| `Escape` | Return to the regular player |
