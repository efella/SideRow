# Desktop smoke tests

Run the [Windows build](../README.md#building-from-source) first. Run commands from the repository root.

For the synthetic test install FFmpeg with libx264 support and run the following from the repository root. This build opens a test window briefly and closes automatically. The normal player excludes the test entry point.

    ./tests/New-PlaybackFixtures.ps1
    ./tests/Make-FormatFixtures.ps1  # once, with FFmpeg on PATH
    dotnet publish src/WatchTogether.Desktop -c Release -r win-x64 --self-contained true --no-restore -p:SmokeTest=true -o artifacts/test
    Start-Process ./artifacts/test/WatchTogether.Desktop.exe -Wait
    Get-Content artifacts/smoke.log

Expect PASS after all seven containers. Tests check video output, time progression, track counts, pause, seek and rate. They exercise fullscreen switching. They do not measure speaker output or inspect subtitle pixels.

The playback smoke suite also runs offline update, selection and Up Next checks with a fake HTTP handler. To exercise transfers with two players, publish `SeasonTest` and stage the peer using the same steps as `RoomTest`. Run `./tests/Run-RoomSmoke.ps1 -Season` normally for a whole season, then set `WT_SEASON_SCENARIO` to `subset` for episodes 1 and 3, `next` for a single offer during playback, `next-early` for a partial transfer using the Early Start fixtures, `next-wait` for advancing mid-transfer, `next-needed` for advancing before sending, or `next-eof` for a batch download while the receiver finishes an active episode until EOF. Clear that variable before repeating the whole-season test.

After generating the fixtures, run the transport and two-player checks using

    node tests/peer.cjs
    node --test tests/storage.test.cjs tests/ranges.test.cjs tests/relay.test.cjs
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

The room test uses two muted local processes with public discovery and relays disabled. Logs are written to a unique folder under artifacts. The optional command `node tests/peer.cjs --managed` also checks managed relay availability and pairing with disposable keys.

## Manual acceptance on Windows and M4

1. Open a movie with audio and verify picture, sound, aspect ratio and clean shutdown. Reopen a second file in the same window.
2. Select the generated MKV, SRT and ASS together. Switch between the two tones, embedded subtitles, plain SRT, styled ASS and disabled subtitles. Check yellow ASS text at 1–4 seconds and italic text at 6–9 seconds.
3. Repeat with the MP4. Check seeking during pause, speed selection, volume, fullscreen and Escape.
4. Try a long 1080p movie with non-ASCII filenames and several subtitle tracks. Record OS, codec, failing action and observed result without including personal media.
5. After networking milestones repeat with Windows hosting and the M4 joining, then reverse roles. Test an interrupted transfer, relay refusal, a seek from each machine and recovery after Wi-Fi loss.
