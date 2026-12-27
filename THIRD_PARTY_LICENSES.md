# SideRow 1.1.0 third-party licenses

The [MIT license](LICENSE) covers SideRow's own code. The components below retain their respective licenses. Additional notices are in `packaging/licenses/` in the repository and `licenses/` beside this file in distributions. Only the native assets matching the target platform ship in each package.

## Playback

**LibVLC, LibVLCcore and VideoLAN.LibVLC.Windows 3.0.24**, **LibVLCSharp and LibVLCSharp.Avalonia 3.10.2** — copyright VideoLAN and contributors. These libraries are distributed under the GNU Lesser General Public License version 2.1 or later. See `licenses/LGPL-2.1.txt`.

SideRow dynamically loads the native libraries through separate .NET assemblies. You may modify the application for your own use and reverse engineer it to debug those modifications. Close the app before replacing the libraries and matching plugins with ABI-compatible builds in `libvlc/win-x64` on Windows or `SideRow.app/Contents/MacOS/vlc` on macOS. Modified Mac bundles may need to be signed again.

The VLC distribution also includes plugins and codecs with their own terms, including GPL-covered components. See `licenses/GPL-2.0.txt`, the [VideoLAN source archive and builds](https://download.videolan.org/pub/videolan/vlc/3.0.24/), the [VLC source tree](https://code.videolan.org/videolan/vlc/-/tree/3.0.24) and [LibVLCSharp source](https://github.com/videolan/libvlcsharp). Redistributors should check the corresponding source and notice requirements for the specific binaries and plugins they ship.

## Desktop and runtime

The desktop project records dependencies in `src/SideRow.Desktop/packages.lock.json`. The MIT terms below apply to the MIT packages.

| Component | License and attribution |
| --- | --- |
| [Microsoft Visual C++ runtime](https://learn.microsoft.com/en-us/cpp/windows/redistributing-visual-cpp-files) (Windows x64) | © Microsoft Corporation. Unmodified `vcruntime140.dll` from the Visual Studio redistributable files, distributed under the Microsoft Visual Studio license terms alongside subbs-core. |
| [.NET 10 runtime](https://github.com/dotnet/runtime) | MIT, .NET Foundation and Contributors. See `Dotnet-LICENSE.txt` and `Dotnet-NOTICES.txt` in the licenses directory. |
| [Avalonia UI](https://github.com/AvaloniaUI/Avalonia) 11.3.13, including Desktop, Themes.Fluent, FreeDesktop, Native, Remote.Protocol, Skia, Win32 and X11 | MIT, © 2013–2026 The AvaloniaUI Project. BuildServices 11.3.2 is a build dependency, MIT, © 2023–2025 The AvaloniaUI Project. |
| Avalonia.Angle.Windows.Natives 2.1.25547.20250602 | BSD 3-Clause, The ANGLE Project Authors. See the notice below. |
| [SkiaSharp 2.88.9 and HarfBuzzSharp 8.3.1.1](https://github.com/mono/SkiaSharp), including NativeAssets | MIT, © Microsoft Corporation. All rights reserved. See `licenses/SkiaSharp-NOTICES.txt` for additional native library terms. |
| [Tmds.DBus.Protocol](https://github.com/tmds/Tmds.DBus) 0.21.3 | MIT, © Tom Deseyn |
| MicroCom.Runtime 0.11.0 | MIT, © 2021 Nikita Tsukanov |
| [Fluent Emoji](https://github.com/microsoft/fluentui-emoji) (the six reaction icons, 3D style, resized) | MIT, © Microsoft Corporation. See `licenses/FluentEmoji-MIT.txt`. |

## Networking

The room library (`native/peer-core`) is written in Rust and links its dependencies statically. The largest are:

- [Iroh](https://github.com/n0-computer/iroh) 1.2.0 offers MIT or Apache-2.0. SideRow uses the MIT option. Copyright 2025 N0, INC. See `licenses/Iroh-MIT.txt`.
- [mainline](https://github.com/pubky/mainline) 8.0.1, MIT.
- [attohttpc](https://crates.io/crates/attohttpc/0.30.1) 0.30.1, MPL-2.0. It is used unmodified for router port mapping, and its source is available at that link.

`licenses/PeerCore-LICENSES.txt` lists every crate in the library with its version, license and notice. `packaging/peer-licenses.py` generates it from `native/peer-core/Cargo.lock`.

## Videos from a link

**[yt-dlp](https://github.com/yt-dlp/yt-dlp)** and **[QuickJS-NG](https://github.com/quickjs-ng/quickjs)** are separate command-line tools. Neither ships with SideRow. Users can supply them or request a download from their GitHub releases. yt-dlp's source code is released under the Unlicense, and its standalone programs include components under other licenses, listed in its [third-party licenses](https://github.com/yt-dlp/yt-dlp/blob/master/THIRD_PARTY_LICENSES.txt). QuickJS-NG is MIT, copyright Fabrice Bellard, Charlie Gordon and the QuickJS-NG contributors.

## IMDb data

Information courtesy of IMDb (https://www.imdb.com). Used with permission.

SideRow does not ship IMDb data. Users can request a download of the [IMDb non-commercial datasets](https://developer.imdb.com/non-commercial-datasets/), which are for personal and non-commercial use under IMDb's terms.

## Track & Mux Editor

**[Subbs](https://github.com/efella/Subbs) / subbs-core 4.5.0** — MIT, copyright 2026 Subbs Contributors. The modified Rust helper derives from Subbs 0.2.0. See [upstream provenance and changes](subbs-core/UPSTREAM.md) and [original license](subbs-core/LICENSE), packaged as `licenses/Subbs-UPSTREAM.md` and `licenses/Subbs-LICENSE.txt`.

**[FFmpeg and ffprobe](https://ffmpeg.org/)** are separate command-line tools. Neither executable ships in the installer or portable ZIP. Users can supply them or request a download from [FFmpeg-Builds on Windows](https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/latest) or [Martin Riedl on macOS](https://ffmpeg.martin-riedl.de/). FFmpeg is copyright the FFmpeg developers. The [applicable license](https://ffmpeg.org/legal.html) depends on build options, including whether GPL components were enabled. VLC's own codec libraries are covered separately above.

### Rust crates

Direct dependencies include serde, serde_json, tokio, encoding_rs, chardetng, regex, thiserror, uuid, quick-xml and tempfile. The following summary includes transitive and build dependencies resolved from `subbs-core/Cargo.lock` for Windows x64 and macOS arm64. MIT is used where offered. Additional WHATWG and Unicode terms appear below.

- **Unlicense OR MIT** — aho-corasick 1.1.5, memchr 2.8.4
- **MIT OR Apache-2.0** — bitflags 2.13.2, cfg-if 1.0.5, chardetng 0.1.17, core_detect 1.0.0, errno 0.3.15, fastrand 2.5.0, getrandom 0.4.4, itoa 1.0.19, libc 0.2.191, lock_api 0.4.14, multiversion_no_op 1.0.0, once_cell 1.21.4, parking_lot 0.12.5, parking_lot_core 0.9.12, pin-project-lite 0.2.19, proc-macro2 1.0.107, quote 1.0.47, regex 1.13.2, regex-automata 0.4.19, regex-syntax 0.8.12, rustversion 1.0.23, scopeguard 1.2.0, serde 1.0.230, serde_core 1.0.230, serde_derive 1.0.230, serde_json 1.0.157, signal-hook-registry 1.4.9, simdutf8 0.1.5, smallvec 1.16.7, socket2 0.6.7, syn 3.0.10, tempfile 3.27.0, thiserror 2.0.21, thiserror-impl 2.0.21, uuid 1.29.3, windows-link 0.2.1, windows-sys 0.61.2
- **MIT** — bytes 1.12.2, mio 1.2.6, quick-xml 0.37.5, tokio 1.54.2, tokio-macros 2.7.2, zmij 1.0.23
- **(MIT OR Apache-2.0) AND BSD-3-Clause** — encoding_rs 0.8.44
- **Apache-2.0 WITH LLVM-exception OR MIT OR Apache-2.0** — rustix 1.1.6
- **(MIT OR Apache-2.0) AND Unicode-3.0** — unicode-ident 1.0.27

### Crate copyright notices

- aho-corasick, memchr — Copyright (c) 2015 Andrew Gallant
- bitflags, regex, regex-automata, regex-syntax — Copyright (c) 2014 The Rust Project Developers
- bytes — Copyright (c) 2018 Carl Lerche
- cfg-if, socket2 — Copyright (c) 2014 Alex Crichton
- chardetng, encoding_rs, multiversion_no_op — Copyright Mozilla Foundation
- core_detect — Copyright (c) 2017-2020 The Rust Project Developers
- errno — Copyright (c) 2014 Chris Wong
- getrandom — Copyright (c) 2018-2026 The rust-random Project Developers • Copyright (c) 2014 The Rust Project Developers
- libc — Copyright (c) The Rust Project Developers
- lock_api, parking_lot, parking_lot_core — Copyright (c) 2016 The Rust Project Developers
- mio — Copyright (c) 2014 Carl Lerche and other MIO contributors
- quick-xml — Copyright (c) 2016 Johann Tuffe
- scopeguard — Copyright (c) 2016-2019 Ulrik Sverdrup "bluss" and scopeguard developers
- signal-hook-registry — Copyright (c) 2017 tokio-jsonrpc developers
- smallvec — Copyright (c) 2018 The Servo Project Developers
- tempfile — Copyright (c) 2015 Steven Allen
- tokio — Copyright (c) Tokio Contributors
- tokio-macros — Copyright (c) 2019 Yoshua Wuyts • Copyright (c) Tokio Contributors
- uuid — Copyright (c) 2014 The Rust Project Developers • Copyright (c) 2018 Ashley Mannix, Christopher Armstrong, Dylan DPC, Hunar Roop Kahlon
- windows-link, windows-sys — Copyright (c) Microsoft Corporation.

## MIT terms for the components listed above

```text
Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## ANGLE

```text
// Copyright 2018 The ANGLE Project Authors.
// All rights reserved.
//
// Redistribution and use in source and binary forms, with or without
// modification, are permitted provided that the following conditions
// are met:
//
//     Redistributions of source code must retain the above copyright
//     notice, this list of conditions and the following disclaimer.
//
//     Redistributions in binary form must reproduce the above
//     copyright notice, this list of conditions and the following
//     disclaimer in the documentation and/or other materials provided
//     with the distribution.
//
//     Neither the name of TransGaming Inc., Google Inc., 3DLabs Inc.
//     Ltd., nor the names of their contributors may be used to endorse
//     or promote products derived from this software without specific
//     prior written permission.
//
// THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS
// "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT
// LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS
// FOR A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE
// COPYRIGHT OWNER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT,
// INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING,
// BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
// LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
// CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT
// LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN
// ANY WAY OUT OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED OF THE
// POSSIBILITY OF SUCH DAMAGE.
```

## encoding_rs LICENSE-WHATWG

```text
Copyright © WHATWG (Apple, Google, Mozilla, Microsoft).

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

3. Neither the name of the copyright holder nor the names of its
   contributors may be used to endorse or promote products derived from
   this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

## unicode-ident LICENSE-UNICODE

```text
UNICODE LICENSE V3

COPYRIGHT AND PERMISSION NOTICE

Copyright © 1991-2023 Unicode, Inc.

NOTICE TO USER: Carefully read the following legal agreement. BY
DOWNLOADING, INSTALLING, COPYING OR OTHERWISE USING DATA FILES, AND/OR
SOFTWARE, YOU UNEQUIVOCALLY ACCEPT, AND AGREE TO BE BOUND BY, ALL OF THE
TERMS AND CONDITIONS OF THIS AGREEMENT. IF YOU DO NOT AGREE, DO NOT
DOWNLOAD, INSTALL, COPY, DISTRIBUTE OR USE THE DATA FILES OR SOFTWARE.

Permission is hereby granted, free of charge, to any person obtaining a
copy of data files and any associated documentation (the "Data Files") or
software and any associated documentation (the "Software") to deal in the
Data Files or Software without restriction, including without limitation
the rights to use, copy, modify, merge, publish, distribute, and/or sell
copies of the Data Files or Software, and to permit persons to whom the
Data Files or Software are furnished to do so, provided that either (a)
this copyright and permission notice appear with all copies of the Data
Files or Software, or (b) this copyright and permission notice appear in
associated Documentation.

THE DATA FILES AND SOFTWARE ARE PROVIDED "AS IS", WITHOUT WARRANTY OF ANY
KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT OF
THIRD PARTY RIGHTS.

IN NO EVENT SHALL THE COPYRIGHT HOLDER OR HOLDERS INCLUDED IN THIS NOTICE
BE LIABLE FOR ANY CLAIM, OR ANY SPECIAL INDIRECT OR CONSEQUENTIAL DAMAGES,
OR ANY DAMAGES WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS,
WHETHER IN AN ACTION OF CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION,
ARISING OUT OF OR IN CONNECTION WITH THE USE OR PERFORMANCE OF THE DATA
FILES OR SOFTWARE.

Except as contained in this notice, the name of a copyright holder shall
not be used in advertising or otherwise to promote the sale, use or other
dealings in these Data Files or Software without prior written
authorization of the copyright holder.
```
