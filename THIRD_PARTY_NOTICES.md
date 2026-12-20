# Watch Together · local playback preview

The player uses replaceable, dynamically loaded LibVLC and LibVLCcore from VideoLAN VLC 3.0.24, plus LibVLCSharp and LibVLCSharp.Avalonia 3.10.2. Copyright VideoLAN and contributors. The engine and bindings are distributed under LGPL 2.1 or later. See licenses/LGPL-2.1.txt. Modification and reverse engineering for debugging such changes are permitted. With the app closed you may replace the native libraries and matching plugin directory with ABI-compatible versions in libvlc/win-x64 or Contents/MacOS/vlc. Local changes may require re-signing a Mac bundle.

* [VLC source](https://download.videolan.org/pub/videolan/vlc/3.0.24/) and [binding source](https://github.com/videolan/libvlcsharp)
* [Avalonia](https://github.com/AvaloniaUI/Avalonia) 11.3.13, copyright Avalonia contributors, MIT.
* [.NET runtime](https://github.com/dotnet/runtime), copyright .NET Foundation and contributors, MIT. See the accompanying runtime notices.
* [Node.js 24 license and bundled dependency notices](https://github.com/nodejs/node/blob/v24.x/LICENSE). Node.js is distributed under the MIT license.
* [Iroh FFI](https://github.com/n0-computer/iroh-ffi) 1.2.0, copyright number0 and contributors. The `@number0/iroh` package is MIT or Apache 2.0. The platform-specific native packages are marked MIT in their package metadata.
* Other dependencies include SkiaSharp, HarfBuzzSharp and Tmds.DBus.Protocol. The package lock lists resolved NuGet dependencies.

Private evaluation build. This inventory is preliminary. Native codecs and plugins may have additional licensing conditions, including GPL terms. See licenses/GPL-2.0.txt. Before public redistribution verify the complete component inventory, notices, build provenance and corresponding source availability for each shipped binary.

* Subbs core, copyright 2026 Subbs Contributors, MIT. See licenses/Subbs-LICENSE.txt and licenses/Subbs-UPSTREAM.md. FFmpeg is an optional separate installation. The automatic installer uses the [Windows x64 LGPL release](https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/latest).
