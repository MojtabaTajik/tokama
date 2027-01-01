# Third-party code, fonts and pictures

## In the repository

| What | Where | License |
|---|---|---|
| [Mozilla Readability](https://github.com/mozilla/readability) 0.6.0 | `extension/vendor/` | Apache-2.0, notice beside it |
| [TinyASR](https://github.com/TelegramMessenger/TinyASR), built to WebAssembly, with parts of Rust's standard library | `extension/recognizer/` | Apache-2.0, notice beside it (Rust's library: MIT or Apache-2.0) |
| Transcript reader ported from [Implighter](https://github.com/MojtabaTajik/Implighter) | `extension/youtube.js` | MIT, notice in the file |
| [Lucide](https://lucide.dev) icons | `src/Tokama/Shared/Web/Components/Icon/` | ISC, notice beside them |
| Inter and JetBrains Mono fonts | `src/Tokama/wwwroot/shared/`, `extension/fonts/`, `src/Tokama/Features/Books/Epub/Fonts/` | SIL Open Font License 1.1, notices beside them |
| Book cover photos | `src/Tokama/Features/Books/Covers/` | CC0 1.0, source of each in `LICENSES.md` |

## Downloaded by the extension, not in the repository

The listening model of TinyASR is fetched from its authors' repository on Hugging Face when the first episode is saved:
speech recognition, language and speech detection. Its authors license the files under Apache-2.0. They were trained
primarily on [YODAS v3](https://huggingface.co/datasets/espnet/yodas3) (ESPnet,
[CC BY 3.0](https://creativecommons.org/licenses/by/3.0/)); the speech detection is
[Silero VAD](https://github.com/snakers4/silero-vad) (MIT).

## Packages the app is built with

| Package | License |
|---|---|
| ASP.NET Core and Entity Framework Core (Microsoft) | MIT |
| System.ServiceModel.Syndication | MIT |
| AngleSharp | MIT |
| MailKit and MimeKit | MIT |
| Anthropic .NET SDK | Apache-2.0 |
| NodaTime | Apache-2.0 |
| EFCore.NamingConventions | Apache-2.0 |
| SQLitePCLRaw | Apache-2.0 |
| SQLite, inside SQLitePCLRaw's `e_sqlite3` library | Public domain |
| SkiaSharp | MIT |
| Skia, inside SkiaSharp's `libSkiaSharp` library | BSD-3-Clause |
| libjpeg-turbo, libpng, zlib, FreeType and the other libraries built into `libSkiaSharp` | Their own, in the library's `THIRD-PARTY-NOTICES.txt` |

The Inter TTFs in `src/Tokama/Features/Books/Epub/Fonts/` are `InterDisplay-Bold.ttf` and `InterDisplay-Medium.ttf`,
unchanged, from `Inter-4.1.zip` of [release v4.1 of rsms/inter](https://github.com/rsms/inter/releases/tag/v4.1). SHA-256
of the archive: `9883fdd4a49d4fb66bd8177ba6625ef9a64aa45899767dde3d36aa425756b11e`.

The image holds SkiaSharp's `LICENSE.txt` and `THIRD-PARTY-NOTICES.txt` in `/app/licenses/SkiaSharp/`, both from the
package `SkiaSharp.NativeAssets.Linux.NoDependencies`.

Portions of this software are copyright © The FreeType Project (www.freetype.org). All rights reserved.

Versions are in `Directory.Packages.props`. Packages used only by the tests are listed there too.
