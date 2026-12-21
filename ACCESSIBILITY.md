# Accessibility in Watch Together

We want everyone to be able to control playback, follow dialogue and join a watch party on Windows x64 and Apple Silicon Macs.

## Using the player

- Press Space to play or pause and Left or Right to seek ten seconds. Search commands with Ctrl+K on Windows or Command+K on macOS. See [all shortcuts](README.md#keyboard-shortcuts).
- Choose subtitles and audio tracks independently of other viewers. Add subtitles with Ctrl+L or Command+L. The [Track & Mux Editor](GUIDE.md) can embed subtitle and audio tracks in a copy of the media.
- Resize the Avalonia window to suit your desktop or switch to fullscreen with F. The dark interface uses high-contrast text and controls.

## Known limitations

Screen-reader announcements and keyboard focus may be incomplete on custom overlays above the LibVLC video surface and in fullscreen controls. We have not verified every control at every display scale or with every assistive technology.

## Report a barrier

[Open an accessibility issue](https://github.com/efella/WatchTogether/issues/new?template=bug_report.yml&labels=accessibility) with the `accessibility` label. If you cannot apply labels, mention accessibility in the title so a maintainer can label it. Include the app and OS versions, input method or assistive technology, window mode, and the step where you got stuck. Describe what you expected to hear, see or be able to do. Remove any `WT1-` invites from attachments.
