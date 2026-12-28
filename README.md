<div align="center">

<img src="docs/images/banner.svg" alt="SideRow: watch movies together, miles apart. An audience seen from behind in a cinema, laughing and sharing popcorn." width="100%" />

**A free video player that keeps you and your friends on the same frame.**<br />
Windows, Mac and Linux. No account.

[Download](#download) · [How it works](#how-a-movie-night-works) · [Website](https://siderow.efella.dev) · [Wiki](https://github.com/efella/SideRow/wiki)

</div>

Open a movie, send your friends a short code, and press play. It starts for everybody. When someone pauses, it pauses for everybody.

Nobody is sharing their screen. Each computer plays the original file, so your friends get the same picture and sound you do. If someone doesn't have the movie, you can send it to them from inside the room.

<picture>
  <source media="(prefers-reduced-motion: reduce)" srcset="docs/images/in-sync-still.webp" />
  <img src="docs/images/in-sync.webp" alt="Three SideRow windows play the same scene together, each with subtitles in a different language. When Maya pauses, all three stop." width="100%" />
</picture>

## Download

| Your computer | Get SideRow 1.1.0 |
| --- | --- |
| Windows, 64-bit | [Installer](https://github.com/efella/SideRow/releases/download/v1.1.0/SideRow-1.1.0-win-x64-Setup.exe) or [portable ZIP](https://github.com/efella/SideRow/releases/download/v1.1.0/SideRow-1.1.0-win-x64.zip) |
| Mac with an Apple chip (M1 or newer) | [Disk image](https://github.com/efella/SideRow/releases/download/v1.1.0/SideRow-1.1.0-macos-arm64.dmg) or [ZIP](https://github.com/efella/SideRow/releases/download/v1.1.0/SideRow-1.1.0-macos-arm64.zip) |
| Linux, 64-bit | [AppImage](https://github.com/efella/SideRow/releases/download/v1.1.0/SideRow-1.1.0-linux-x64.AppImage) (install VLC first) |

On a Mac you can also use Homebrew:

```sh
brew install --cask efella/tap/siderow
```

winget and Microsoft Store versions are in review and not available yet.

**Your computer will probably show a warning the first time.** The downloads aren't signed with a paid certificate. On Windows, choose **More info**, then **Run anyway**. On a Mac, choose **Done**, then open **System Settings → Privacy & Security** and choose **Open Anyway**. The [installation page](https://github.com/efella/SideRow/wiki/Installation-and-Updates) covers checking your download, the Linux setup and updates.

## How a movie night works

### 1. Invite

Open your movie, click **Watch Together**, then **Create room**. Paste the 12-character code into your group chat. You can choose to approve each person, and you can lock the room once everyone is in. A room holds 8 people unless you raise the limit, which goes up to 16.

<img src="docs/images/invite.webp" alt="A SideRow window with a room code, buttons to copy, rotate or lock it, and a request from Maya to join." width="100%" />

### 2. Send the movie to anyone who needs it

Send one movie, a few episodes or a whole season. If the connection drops, the transfer picks up where it stopped. With **Early Start** on, a friend can begin watching while the rest is still arriving. You can also cap the upload speed so your voice call doesn't suffer.

<img src="docs/images/send-a-movie.webp" alt="A SideRow window sending a film, 38 percent done, with Early Start on and the upload capped for a voice call." width="100%" />

### 3. Press play once

Play, pause, skipping and speed are shared. Volume, audio language and subtitles are yours alone. If a computer falls slightly behind, SideRow adjusts its speed a little until it catches up. Chat and reactions are there when you want them.

<img src="docs/images/watch-together.webp" alt="A SideRow window with five people ready in the room and a chat beside the film." width="100%" />

### 4. Read along in two languages

Show two subtitle files at once. Good for a group that doesn't share a language, or for learning a new one.

<img src="docs/images/two-subtitles.webp" alt="A film scene with a German subtitle above the English one." width="100%" />

## Also good on your own

- **Your shows, in order.** Add a folder and SideRow sorts it into series and seasons, remembers where you stopped, and lines up the next episode.
- **Find something to watch.** Filter the library by year, genre or what you haven't seen. If you turn it on, SideRow downloads IMDb's public ratings and shows them there. You can also import your own ratings and watchlist from Letterboxd.
- **Find missing subtitles.** Search OpenSubtitles without leaving the player. You need your own free API key.
- **Fix subtitle timing.** When lines come too early or too late, SideRow can correct them by comparing the file with another subtitle for the same video.
- **Translate subtitles.** Use your DeepL key, or an AI model running on your own computer through Ollama.
- **Hear what they're saying.** Dialogue Boost lifts voices, and Night Mode keeps explosions from waking the house.
- **Play a link.** Open a direct video link or a public video page such as YouTube, which needs the free tool yt-dlp. SideRow offers to download it. In a room, everyone loads the page on their own computer.
- **Keep it in the corner.** The mini-player stays on top while you do something else.
- **Fix the file itself.** Add or remove subtitle and audio tracks, rename them, and correct their timing in the Track & Mux Editor.

The app comes in 20 languages. Every feature is explained in the [wiki](https://github.com/efella/SideRow/wiki).

## What it doesn't do

- It doesn't play Netflix, Disney+ or anything else with copy protection.
- There's no phone or tablet app, and it doesn't run on Intel Macs.
- It can't make a slow upload fast. Sending a large movie takes time, so start before movie night or make a smaller copy in the app.
- People in a room connect directly to each other, so their computers can see each other's IP addresses. Share codes with people you know.

There's no SideRow account, and the app has no ads or tracking. The [privacy policy](https://siderow.efella.dev/privacy) lists what leaves your computer and when.

## Keyboard shortcuts

On a Mac, use `⌘` where this says `Ctrl`, except where noted.

| Do this | Press |
| --- | --- |
| Play or pause | `Space` |
| Skip 10 seconds | `←` `→` |
| Skip 1 minute | `Ctrl+←` `Ctrl+→` |
| Go back to where you were before a skip | `Ctrl+Z` |
| Volume | `↑` `↓` |
| Full screen | `F` |
| Mini-player | `Shift+T` |
| Open a file, folder or link | `Ctrl+O`, `Ctrl+Shift+O`, `Ctrl+U` |
| Add subtitles | `Ctrl+L` |
| Subtitles 50 ms earlier or later | `G` `H` |
| Chat, when you're in a room | `Enter` |
| Track & Mux Editor | `Ctrl+M` (Mac: `⇧⌘M`) |
| Find any command | `Ctrl+K` |

[See every shortcut and preference](https://github.com/efella/SideRow/wiki/Keyboard-Shortcuts-and-Preferences).

## Help

Start with [troubleshooting](https://github.com/efella/SideRow/wiki/Networking-and-Troubleshooting) or the [docs](https://siderow.efella.dev/docs). If something is broken, [open an issue](https://github.com/efella/SideRow/issues). Report security problems [privately](https://github.com/efella/SideRow/security/advisories/new).

## Building from source

You need Git, the .NET 10 SDK and stable Rust. This builds the Windows app from the repository root. On a Mac use `osx-arm64` in place of `win-x64`, on Linux use `linux-x64`, and on both run `./packaging/build-peer-core.sh` first instead of the PowerShell script.

```sh
./packaging/Build-PeerCore.ps1
dotnet restore SideRow.slnx -r win-x64 -p:SelfContained=true --locked-mode
dotnet build src/SideRow.Desktop -c Release -r win-x64 -p:SelfContained=true --no-restore
```

| Folder | What's in it |
| --- | --- |
| [`src/SideRow.Desktop`](src/SideRow.Desktop) | The app: .NET and Avalonia, with LibVLC for playback |
| [`native/peer-core`](native/peer-core) | Rooms and file transfers: Rust and Iroh |
| [`subbs-core`](subbs-core) | Reading and editing media tracks, and comparing subtitle timing: Rust |
| [`packaging`](packaging) | Installers and packages for each system |
| [`tests`](tests) | Playback, room and transfer tests |

[Building from source](https://github.com/efella/SideRow/wiki/Building-from-Source) covers tests, packages and how the parts fit together. Read [CONTRIBUTING.md](CONTRIBUTING.md) before opening a pull request.

## Code signing policy

The downloads aren't signed yet. We are applying for free code signing of the Windows downloads, provided by [SignPath.io](https://signpath.io) with a certificate by [SignPath Foundation](https://signpath.org).

- Every release is built from this repository by [GitHub Actions](.github/workflows/release.yml).
- Committer, reviewer and approver: [efella](https://github.com/efella)
- [Privacy policy](https://siderow.efella.dev/privacy)

## License and credits

SideRow is [MIT licensed](LICENSE). It includes work from other projects, listed in [THIRD_PARTY_LICENSES.md](THIRD_PARTY_LICENSES.md).

The app windows above are drawn to match SideRow 1.0.0, with example names, messages and codes. The films in them, cropped and resized:

- [Tears of Steel](https://mango.blender.org/), (CC) Blender Foundation, [CC BY 3.0](https://creativecommons.org/licenses/by/3.0/)
- [Sintel](https://durian.blender.org/), © Blender Foundation, [CC BY 3.0](https://creativecommons.org/licenses/by/3.0/)
- [Cosmos Laundromat](https://studio.blender.org/projects/cosmos-laundromat/), © Blender Foundation, [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/)
- [Charge](https://studio.blender.org/projects/charge/), © Blender Foundation, [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/)
- [Spring](https://studio.blender.org/projects/spring/), © Blender Foundation, [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/)
