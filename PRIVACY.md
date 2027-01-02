# SideRow Privacy Policy

Last updated: 2027-01-02

SideRow is a desktop video player that synchronizes local playback and transfers files directly between peers. There are no user accounts, no developer servers, no ads, no analytics, and no crash-reporting telemetry.

## What leaves your device

- **Peer-to-peer rooms and file transfers (Iroh):** When you create or join a room, SideRow connects directly to other accepted peers over encrypted QUIC (`siderow/1` for control, `siderow/files/1` for transfers). Direct connections expose your IP address to accepted peers in that room. If a direct connection cannot be established and both sides allow relay fallback, encrypted traffic passes through an Iroh relay server (the default public n0 relays, or a custom HTTPS relay URL you configure). Relay and discovery operators can see endpoint metadata and IP addresses, not decrypted file contents or chat messages.
- **Discord Rich Presence (optional):** When enabled in Preferences and Discord is running on the same computer, SideRow communicates with Discord over local IPC only. The default mode hides media titles, filenames, and season and episode numbers. If you also enable Discord room invites, SideRow attaches a compact `SR1-` join secret while hosting so friends can request to join. When you accept an invite in Discord, SideRow asks before it joins the room. When you leave or close a room, SideRow removes the room from your Discord status. Discord's own privacy policy governs data handled by Discord.
- **Update checks (GitHub Releases builds only):** Non-Store builds check `https://github.com/efella/SideRow` for new releases at most once every 12 hours. You can turn this off in **Preferences → General**. Microsoft Store installs disable GitHub update checks completely; updates are managed by Microsoft Store.
- **Optional FFmpeg download:** SideRow only contacts external download hosts for FFmpeg and ffprobe if you explicitly click download in **Preferences → Tools**. Nothing is downloaded at startup.
- **Videos from a link:** When you open a web address, SideRow connects to that site from your computer, as a browser does, and the site can see your IP address. Pages such as YouTube are read with `yt-dlp`. In a room, SideRow sends the page address and title to the other people. If someone else in the room opens a web address, SideRow shows you the site and the full address, and your computer connects only after you click **Play**. It asks once per site and remembers your answer until you leave the room. YouTube's addresses count as one site. If you say no, you stay in the room without that video, and the others in the room can see that you stay without it. A page can load its video from other servers, which SideRow doesn't list. SideRow does not use your browser's cookies or accounts.
- **Optional yt-dlp and QuickJS download:** SideRow downloads `yt-dlp` or QuickJS from their GitHub releases only when you click **Download** or **Update**.
- **Optional IMDb data:** When you click **Download** or **Update** in **Preferences → Library**, SideRow downloads IMDb's public data files from `datasets.imdbws.com`. Titles are matched on your computer. SideRow does not send the names of your files or movies to IMDb. If you turn on **Check for newer data once a week**, SideRow also asks that server, at most once every seven days when it starts, whether the files have changed. This is off by default. It sends nothing about your library and downloads no data. **Open on IMDb** and **Open on Letterboxd** open that movie's page in your browser.
- **Help buttons:** A **?** button opens a page on `siderow.efella.dev` in your browser. The address includes the language SideRow is set to, unless that is English.
- **Optional OpenSubtitles REST API v1 search (user key):** SideRow includes zero developer API keys and never searches in the background. Only when you paste your own OpenSubtitles API key in **Preferences → Subtitles** and click **Search** does SideRow send your query/file `moviehash` (plus optional username/password login if you configured one) to `api.opensubtitles.com`. Downloaded subtitles are fetched without forwarding your API key or token.
- **Optional BYOK subtitle translation (user key/endpoint):** SideRow includes zero developer keys and never sends subtitle text in the background. Only when you configure DeepL or an OpenAI-compatible endpoint (such as local Ollama at `http://localhost:11434/v1`) in **Preferences → Subtitles** and click **Translate** does SideRow send the subtitle text lines directly to that endpoint.

## What is stored locally

SideRow does not upload your library, watch history, preferences, or logs to the developer. Local files live in these locations:

- **Windows data, playback history, library index, logs, and caches:** `%LOCALAPPDATA%\SideRow` (IMDb index and imported Letterboxd lists, if you added them; downloaded/translated subtitles in `subtitles\`; proxy MP4 copies in `Cache\proxies\`)
- **Windows preferences:** `%APPDATA%\SideRow`
- **macOS preferences and app data:** `~/Library/Application Support/SideRow`
- **macOS caches:** `~/Library/Caches/SideRow` (`proxies/` stores proxy MP4 copies)
- **Error log:** `logs/siderow.log` in the data folder above, with one older file next to it, up to about 256 KB each. SideRow writes problems with the Discord connection there, without room invites.
- **Snapshots:** `Pictures/SideRow`
- **Managed downloads:** a `SideRow/` subfolder inside the destination folder you choose, containing `.siderow-library.json`

Deleting those folders removes SideRow's local state. Files you send or receive during transfers are stored only on the sender's and receiver's computers.

## Third-party services

SideRow has no backend service operated by the maintainer. External connections occur only when you use peer-to-peer rooms (Iroh relays and discovery), enable Discord Rich Presence (local Discord client), allow GitHub update checks (GitHub Releases), open a video from a link, manually request an FFmpeg, `yt-dlp`, QuickJS or IMDb data download, turn on the weekly check for newer IMDb data, or explicitly invoke OpenSubtitles search or BYOK subtitle translation with your own API key/endpoint.

## Contact

For privacy or support questions, email [siderow@efella.dev](mailto:siderow@efella.dev) or open an issue at [https://github.com/efella/SideRow/issues](https://github.com/efella/SideRow/issues). For security issues, use [GitHub Private Vulnerability Reporting](https://github.com/efella/SideRow/security/advisories/new).
