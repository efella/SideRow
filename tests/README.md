# Tests

| What | Command | Needs |
| --- | --- | --- |
| Translations, sync rules, episode matching, help links, waiting IMDb downloads | `dotnet test tests/unit` | `cargo build` in `subbs-core` for two timing tests, which are skipped without it |
| Rooms, room codes, transfers, relay | `cargo test --locked --features test-hooks` in `native/peer-core` | |
| Media helper | `cargo test --locked --manifest-path subbs-core/Cargo.toml` | |
| Playback and rooms with real windows | The smoke tests below | FFmpeg, a desktop |
| A finished Mac app or AppImage without build tools | `tests/test-package.sh PACKAGE` | macOS, or Linux with VLC |
| Two windows, or a Windows PC and a Mac | [`cross-machine`](cross-machine) | FFmpeg, a desktop |

## Desktop smoke tests

Run the [Windows build](../README.md#building-from-source) first, and run all commands below from the repository root.

For the synthetic playback test, install FFmpeg with `libx264` support. The test build opens a window briefly and closes automatically; normal builds exclude the test entry point.

```powershell
./tests/New-PlaybackFixtures.ps1
./tests/Make-FormatFixtures.ps1  # once, with FFmpeg on PATH
dotnet publish src/SideRow.Desktop -c Release -r win-x64 --self-contained true --no-restore -p:SmokeTest=true -o artifacts/test
Start-Process ./artifacts/test/SideRow.Desktop.exe -Wait
Get-Content artifacts/smoke.log
```

Expect `PASS` after all seven containers. The suite checks video output, time progression, track counts, pause, seek, rate, and fullscreen switching, but does not measure speaker output or inspect subtitle pixels.

It also makes a 10 minute film with a buzzing voice, fixes a late subtitle by its sound, and checks Cancel, the failure messages and that no FFmpeg process is left.

The playback smoke suite also runs offline update, selection, and Up Next checks with a fake HTTP handler. To exercise transfers with two players, publish `SeasonTest` the same way as `RoomTest`. Run `./tests/Run-RoomSmoke.ps1 -Season` normally for a whole season, then set `WT_SEASON_SCENARIO` to `subset` for episodes 1 and 3, `next` for a single offer during playback, `next-early` for a partial transfer using the Early Start fixtures, `next-wait` for advancing mid-transfer, `next-needed` for advancing before sending, or `next-eof` for a batch download while the receiver finishes an active episode until EOF. Clear that variable before repeating the whole-season test.

After generating the fixtures, run the two-player checks. They need the room library, which `./packaging/Build-PeerCore.ps1` builds:

```powershell
dotnet publish src/SideRow.Desktop -c Release -r win-x64 --self-contained true --no-restore -p:RoomTest=true -o artifacts/RoomTest
./tests/Run-RoomSmoke.ps1
```

For a local host and three guests:

```powershell
dotnet publish src/SideRow.Desktop -c Release -r win-x64 --self-contained true --no-restore -p:GroupTest=true -o artifacts/GroupTest
./tests/Run-GroupSmoke.ps1
```

For partial playback tests, use the longer fixtures and a separate test build:

```powershell
./tests/New-EarlyFixtures.ps1
dotnet publish src/SideRow.Desktop -c Release -r win-x64 --self-contained true --no-restore -p:EarlyTest=true -o artifacts/EarlyTest
./tests/Run-RoomSmoke.ps1 -Fixture early.mp4
./tests/Run-RoomSmoke.ps1 -Fixture early.mov
./tests/Run-RoomSmoke.ps1 -Fixture early-tail.mp4
./tests/Run-RoomSmoke.ps1 -Fixture early.mkv
./tests/Run-RoomSmoke.ps1 -Fixture early-mid.mkv
```

The room test uses two muted local processes with public discovery and relays disabled; logs go to a unique folder under `artifacts/`.

## Manual acceptance on Windows and M4

1. Open a movie with audio and verify picture, sound, aspect ratio, and normal shutdown, then reopen a second file in the same window.
2. Select the generated MKV, SRT, and ASS together. Switch between the two tones, embedded subtitles, plain SRT, styled ASS, and disabled subtitles; check for yellow ASS text at 1–4 seconds and italic text at 6–9 seconds.
3. Repeat with the MP4 and check seeking during pause, speed selection, volume, fullscreen, and `Escape`.
4. Try a long 1080p movie with non-ASCII filenames and several subtitle tracks. Record OS, codec, failing action, and observed result without including personal media.
5. Repeat with Windows hosting and macOS arm64 (`SideRow.app`) joining, then reverse roles. Test an interrupted transfer, relay refusal, a seek from each machine, and recovery after Wi-Fi loss.
