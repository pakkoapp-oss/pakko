<p align="center">
  <img src="docs/assets/pakko-mark.svg" alt="Pakko logo" width="88" height="88" />
</p>

<h1 align="center">Pakko — Windows Archiver</h1>

<p align="center">ZIP through .NET's own <code>System.IO.Compression</code>, tar, tar.gz and tar.zst through .NET's <code>System.Formats.Tar</code>; 7z, RAR and the rest through Windows' own <code>archiveint.dll</code>, in a sandbox.</p>

<p align="center"><strong>No 7-Zip. No WinRAR. No third-party compression code.</strong></p>

<p align="center">
  <a href="https://sonarcloud.io/summary/new_code?id=pakkoapp-oss-1_pakko"><img src="https://sonarcloud.io/api/project_badges/measure?project=pakkoapp-oss-1_pakko&metric=alert_status" alt="Quality Gate Status" /></a>
  <a href="https://github.com/pakkoapp-oss/pakko/actions/workflows/build.yml"><img src="https://github.com/pakkoapp-oss/pakko/actions/workflows/build.yml/badge.svg" alt="Build Status" /></a>
  <a href="https://github.com/pakkoapp-oss/pakko/releases/latest"><img src="https://img.shields.io/github/v/release/pakkoapp-oss/pakko" alt="Latest Release" /></a>
  <a href="https://github.com/pakkoapp-oss/pakko/releases"><img src="https://img.shields.io/github/downloads/pakkoapp-oss/pakko/total" alt="GitHub Release Downloads" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-Apache%202.0-blue.svg" alt="License: Apache 2.0" /></a>
</p>

<p align="center">
  <a href="https://pakkoapp-oss.github.io/pakko/">🌐 Project website</a> ·
  <a href="https://apps.microsoft.com/detail/9p5mw010d8pr">🛒 Get it from Microsoft Store</a> ·
  <a href="https://github.com/microsoft/winget-pkgs/pull/449503">⌨️ <code>pakko</code> command line on winget</a> ·
  <a href="https://ko-fi.com/pakko_app">☕ Support the project on Ko-fi</a> ·
  <a href="README.uk.md">🇺🇦 Українською</a>
</p>

![Pakko in Explorer's context menu](docs/assets/store/01-explorer-menu-archive.png)
![Pakko — main window, light theme](docs/assets/screenshot-en-light.png)
![Pakko — main window, dark theme](docs/assets/screenshot-en.png)
![Pakko — browsing inside an archive](docs/assets/screenshot-en-browser.png)

---

## Install

The app needs Windows 10 version 2004 (build 19041) or later, or Windows 11, x64 or ARM64; on x64 a
processor with SSE4.2 and POPCNT (x86-64-v2, which .NET 11 requires; every processor Windows 11
supports has them). The standalone `pakko` zip has been tested on Windows 10 22H2, Windows 11 and Windows Server 2022.
.NET 11's own support list names Windows 10 only in its LTSC and IoT editions; Pakko keeps
running on Windows 10 22H2 and is tested there, but a runtime problem specific to it may not be
fixed upstream.

- **Microsoft Store** (recommended): https://apps.microsoft.com/detail/9p5mw010d8pr, or
  `winget install 9P5MW010D8PR --source msstore`. Updates come through the Store, and the install
  also gives the `pakko` command in any terminal.
- **GitHub Releases**: every version tag publishes the MSIX and a standalone `pakko` command-line
  zip per architecture, with a `SHA256SUMS` file, a component list (SBOM) and build attestations:
  [releases](https://github.com/pakkoapp-oss/pakko/releases). The MSIX is signed with the
  project's own development certificate, which you add to Windows' trusted certificates before
  installing; the newest bundle and that certificate are always at the same links, with the steps,
  on the [project site](https://pakkoapp-oss.github.io/pakko/#without-store) ([`scripts/README.md`](scripts/README.md); a publicly trusted certificate is planned,
  see [`docs/SIGNING.md`](docs/SIGNING.md)).
- **winget (command line only)**: `winget install PavloRybchenko.PakkoCLI`. The catalog can be some versions behind
  (1.7.2 on 2026-12-22); the newest zip is on GitHub Releases. See [`docs/CLI.md`](docs/CLI.md),
  "Distribution".

---

## What It Does

### Formats

| Format | Status | Through |
|--------|--------|---------|
| ZIP | ✅ read and create | `System.IO.Compression` (.NET) |
| Password-protected ZIP | ✅ read (ZipCrypto, WinZip AES) and create (AES-256 only; file names inside stay visible) | `System.IO.Compression` + .NET cryptography |
| tar, tar.gz, tar.bz2, tar.xz, tar.zst, tar.lzma | ✅ read and create; a single `.gz`, `.bz2`, `.xz` or `.zst` file too | `System.Formats.Tar` (.NET): tar, tar.gz, tar.zst, a single `.gz` or `.zst`, and the tar inside the others once `archiveint.dll` has decompressed it; `archiveint.dll`: the rest |
| 7z | ✅ read; create without a password | `archiveint.dll` |
| RAR | ✅ read only — libarchive has no RAR writer | `archiveint.dll` |
| Encrypted 7z/RAR | ❌ recognized and refused with a clear message | — |
| ISO 9660, CAB, cpio, ar (`.deb`, `.a`), `.Z`, lzip | ✅ read only, where this Windows reads each; a UDF image (most Windows install ISOs) refused with the reason; a single file in `.Z` or `.lzma` refused, as neither format has a checksum | `archiveint.dll` |

ZIP, tar, tar.gz and tar.zst are read and created in Pakko's own process by .NET, the same on every
Windows. Everything else goes through a small helper over `archiveint.dll`, the libarchive build that
is part of Windows (checked for Microsoft's signature), inside an AppContainer sandbox with no network
access; names go in and come out exactly as stored, in any language. Which of those formats work
depends on the Windows build: a current Windows 11 handles everything in the table. Windows 10's
build has zlib only: it reads RAR, a 7z without LZMA and the read-only formats except lzip, and
creates a 7z with Deflate or no compression. Where the helper cannot run (an x64 Pakko emulated on
ARM64, Group Policy, a failed startup check) Windows' `tar.exe` does its work, and takes only names the
system's code page can write. `pakko i` lists what this Windows can do and names the reader.

### Compression levels

Pakko has four levels. Each one means, for every codec, the level that codec's own tool is known for:
Normal is what `gzip`, `bzip2`, `xz` and `zstd` do when given no level. `pakko`
takes 7-Zip's `-mx` scale: `-mx=0` is No compression, 1-2 Fast, 3-6 Normal, 7-9 Best (7-Zip's Maximum
and Ultra are one step here). The same level is used whichever writer makes the archive (.NET, the
archive helper or `tar.exe`).

| Format | No compression (`-mx=0`) | Fast (1-2) | Normal (3-6) | Best (7-9) |
|---|---|---|---|---|
| ZIP (Deflate) | stored | 1 | 6 | 9 |
| tar | - | - | - | - |
| tar.gz, .gz | 0 (stored blocks) | 1 | 6 | 9 |
| tar.bz2, .bz2 | 1\* | 1 | 9 | 9 |
| tar.xz, .xz | 0\* | 1 | 6 | 9 |
| tar.lzma | 0\* | 1 | 6 | 9 |
| tar.zst, .zst | 1\* | 1 | 3 | 19 |
| 7z (LZMA2, LZMA, Deflate) | Copy | 1 | 6 | 9 |
| 7z (BZip2) | Copy | 1 | 9 | 9 |

\* bzip2, xz, lzma and Zstandard have no stored mode: No compression is their cheapest level (bzip2 and
Zstandard have none below 1). bzip2's
level only sets its block size (100 to 900 KB) at about the same speed, and `bzip2`'s own default is
its top, so Normal and Best are the same for it. Reasons and measurements: `docs/DECISIONS.md`, "T-F627".

**Data that does not compress is copied, not compressed** at Fast and Normal, in the
formats .NET writes. Best always compresses everything, so it can still find repeats the
samples cannot see, at the codec's full cost on photos and video; a ZIP file over 1 MiB that does not
compress is then a few bytes per 64 KiB larger than a copy:
- **ZIP:** a file over 1 MiB is sampled first (8 to 256 pieces of 16 KiB from inside it, deflated at the
  archive's level); when every piece keeps at least 98 % of its size, the file is stored without
  compressing it. A smaller file is deflated whole and stored if that did not make it smaller.
- **tar.gz and .gz:** each 4 MiB piece of the stream is sampled the same way and written as stored
  blocks (zlib level 0) when it does not compress.
- **tar.zst and .zst:** each 16 MiB piece that does not compress is written at Zstandard's level 1,
  which keeps such bytes as raw blocks; at Fast it is level 1 anyway.

Photos, video, other archives and encrypted files then cost little more than a copy. The formats the
archive helper or `tar.exe` writes (7z, tar.xz, tar.bz2, tar.lzma) have no such step: their codec
compresses everything, and LZMA2 only keeps a block that did not shrink as it was.

**Where Windows' archive library writes bzip2 (Windows 11), a tar.bz2 or .bz2 is several bzip2 streams
one after another**, one per 16 MiB piece, so that every core compresses one, as `pbzip2` writes them; `bzip2 -d`, 7-Zip, tar.exe and
Python's `bz2` read them whole. A program that stops after the first stream sees only 16 MiB.

### Speed beside 7-Zip

How long Pakko takes when 7-Zip takes 1.0: 0.5 is twice as fast, 2.0 takes twice as long.

| Format | Extract: programs | Extract: source code | Create: programs | Create: source code |
|---|---|---|---|---|
| ZIP | 1.0 | 0.6 | 1.8 | 0.4 |
| tar | 0.9 | 0.6 | - | - |
| tar.gz | 1.2 | 0.6 | 0.2 | 0.05 |
| tar.zst | 1.1 | 0.6 | - | - |
| 7z | 1.2 | 0.5 | 3.0 - 1.5 | 1.7 - 1.0 |
| tar.xz | 1.5 | 0.7 | 3.2 - 1.6 | 1.9 - 1.0 |
| tar.bz2 | 1.9 | 1.0 | 1.3 | 0.7 |

- **Extracting:** source code is up to twice as fast as with 7-Zip, tar.bz2 the same. Programs take about the same time from ZIP and tar and
  longer from the rest, from tar.bz2 almost twice.
- **Creating:** tar.gz is many times faster, as Pakko uses every core for it and 7-Zip one. ZIP is faster for source code and
  slower for programs. 7z and tar.xz take longer, or the same time for source code with more memory: Windows' own library writes them, and 7-Zip's compressor is faster.
- **Two numbers, as in "3.0 - 1.5":** Pakko holds the creation of one archive to 1 GB of memory, which leaves 7z and tar.xz fewer cores. The first number is
  with that limit, the second with "Use more memory" in the app or `-mmemuse=4g` in `pakko` (at most half of the computer's memory and never more than
  4 GB). The archive is the same size. tar.bz2 gains almost nothing from it; ZIP and tar.gz need far less memory anyway.
- **Memory:** creating took Pakko up to 0.5 GB, up to 1.8 GB with more memory allowed, and 7-Zip up to 1 GB; extracting, up to 36 MB and 410 MB.

Speeds are compared only at the same archive size. Pakko ran at Normal, and 7-Zip at the setting whose archive came out
within 2 % of Pakko's, which is not always the same `-mx`. tar has no compression to compare, and 7-Zip does not
create tar.zst.

Measured on 2026-12-27: `pakko` 1.14.4 and `7za` 26.02, x64, Windows 11, Ryzen 5 PRO 4650U (6 cores), 30 GB of memory, an SSD, Microsoft
Defender on. Programs: 2,070 files of the .NET SDK, 200 MB. Source code: 6,351 files of the Windows SDK's headers and Python's
library, 371 MB. The median of three to nine runs in turn. Another computer gives other numbers. The settings and the
seconds: `docs/DECISIONS.md`, "T-F662".

### In Explorer

- **Context menu** — Open, Extract here, Extract to folder, Add to `X.zip` / `X.7z` / `X.tar.gz`,
  Compress…, Test archive, Scan for threats, Hash (CRC-32, SHA-256); in the Windows 11 menu and
  under "Show more options". Each command runs in a Pakko window with progress, Pause and Cancel,
  a password prompt and a conflict dialog; its taskbar button shows the progress too. A cancelled
  command leaves nothing behind.
- **File types** — double-clicking any archive Pakko reads opens it in the Archive Browser.
- **Mark of the Web** — files extracted from a downloaded archive keep its `Zone.Identifier` by
  default, so Office opens an extracted document in Protected View instead of running its macros,
  and SmartScreen still warns before an extracted program runs (7-Zip does not do this by
  default). You may leave it off for one trusted archive, unless Group Policy decides.

### In the app

- **Archive** — one archive or one per item, ZIP, 7z or any tar format, with a compression level.
- **Extract** — smart folder logic, Ask / Overwrite / Rename / Skip per conflict; the dates stored
  in the archive are kept. A file that appears in the folder while Pakko extracts is never replaced
  unasked: the archive's copy takes a free name beside it.
- **Archive Browser** — browse an archive's folders, extract a selection or everything, preview an
  image or text file without extracting by hand, climb past the archive root into the real
  filesystem.
- **Test** — for every format: 7z, tar.bz2, tar.xz and tar.zst written with a check have their
  contents verified; tar, tar.gz, tar.lzma and RAR get a structure check that says so.
- **Scan for threats** — the archive's contents go to the installed antivirus through Windows' AMSI,
  password-protected ZIP entries included.
- **Recovery data (PAR2)** — standard PAR 2.0 files next to a new archive (5, 10 or 20 %); verify and
  repair into a new file. par2cmdline and MultiPar read Pakko's sets, and Pakko reads theirs.
- System tray icon, 37 languages (follows the Windows language, English otherwise), a file log at
  `%LocalAppData%\Pakko\logs\pakko.log`.

### On the command line

`pakko` has 7-Zip-familiar commands: `a`, `x`, `l`, `t`, `i`, `h` (hashes) and `r` (repair from
PAR2), with switches such as `-p`, `-ao`, `-sdel`, `-rr`. It comes with the Store install, or as a
standalone zip that runs without the app. Full reference: [`docs/CLI.md`](docs/CLI.md).

### For administrators

Group Policy (ADMX) can turn off tar-family reading, block formats, keep Mark of the Web on, and
more, fleet-wide: [`docs/POLICIES.md`](docs/POLICIES.md).

---

## What Pakko Does Not Do

- Create RAR archives (no free RAR writer exists) or password-protected 7z archives.
- Split or multi-volume archives (`.001`, `.z01`).
- Change an archive in place (7-Zip's `u`, `d`, `rn`): Pakko writes a new archive.
- Extract flat, without folders (7-Zip's `e`).
- Mount disk images: Windows itself opens ISO and VHD/VHDX files.

The full list, with the reason for each format left out: [`docs/SPEC.md`](docs/SPEC.md).

---

## Trust and Security

Pakko's compression code is the .NET runtime's and Windows' own: no 7-Zip, WinRAR or other
third-party compression code, no telemetry, and no network requests of its own. Why that matters,
the CVE history behind it, the sandbox, Mark of the Web and every residual risk:
[`SECURITY.md`](SECURITY.md).

Extraction guards against path traversal (zip slip), compression bombs (over 1000:1, extracted only
after you confirm and the disk has room), reserved names, alternate data streams and reparse
points, and leaves no partial files behind on cancel. No URI scheme is registered, so a web page
cannot start Pakko through a link.

Every release carries `SHA256SUMS`, a CycloneDX SBOM and a build-provenance attestation you can check
with `gh attestation verify` (see `SECURITY.md`, "Component List"). Production code signing:
[`docs/SIGNING.md`](docs/SIGNING.md).

---

## Status

Latest release: v1.14.4. Per-release history: [`CHANGELOG.md`](CHANGELOG.md). Roadmap:
[`docs/SPEC.md`](docs/SPEC.md), "Future Roadmap". Open work: [`docs/TASKS.md`](docs/TASKS.md).

**Known issue:** the context menu may flicker on the first right-click in a newly opened Explorer
window. That is Explorer's own verb cache, not a Pakko bug.

---

## Contributing

Build, deploy and test steps: [`CONTRIBUTING.md`](CONTRIBUTING.md) and
[`scripts/README.md`](scripts/README.md). Tech stack: C# 15 on .NET 11, WinUI 3 and the Windows
App SDK, Native AOT; the Explorer menu is a C++ `IExplorerCommand` DLL.

---

## Documents

- [Developer / API Docs](https://pakkoapp-oss.github.io/pakko/dev/) — generated site: architecture,
  conventions, CLI reference, and an API reference built from `Archiver.Core`'s own XML doc comments
- [Changelog](CHANGELOG.md) — per-release history
- [Security Policy](SECURITY.md) — threat model, CVE tables, mitigations
- [Privacy Policy](docs/privacy.html)
- [Code Signing Policy](docs/SIGNING.md)
- [Group Policy / ADMX Reference](docs/POLICIES.md)
- [CLI Command Reference](docs/CLI.md)
- [Contributing Guide](CONTRIBUTING.md)
- [Code of Conduct](CODE_OF_CONDUCT.md)
- [License (Apache 2.0)](LICENSE)
