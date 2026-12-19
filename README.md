<p align="center">
  <img src="docs/assets/pakko-mark.svg" alt="Pakko logo" width="88" height="88" />
</p>

<h1 align="center">Pakko — Windows Archiver</h1>

<p align="center">ZIP through .NET's own <code>System.IO.Compression</code>; tar, 7z, RAR and the rest through Windows' own <code>archiveint.dll</code> and <code>tar.exe</code>, in a sandbox; tar, tar.gz and tar.zst through .NET's <code>System.Formats.Tar</code> (v1.13.0).</p>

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
  <a href="https://github.com/microsoft/winget-pkgs/pull/449503">⌨️ <code>pakko</code> command line on winget (in review)</a> ·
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
- **winget (command line only)**: the `pakko` zip is submitted to the winget catalog as
  `PavloRybchenko.PakkoCLI` ([pull request](https://github.com/microsoft/winget-pkgs/pull/449503)) and waits for a moderator; once it is
  accepted, `winget install PavloRybchenko.PakkoCLI`. Until then use the zip from GitHub Releases. See [`docs/CLI.md`](docs/CLI.md),
  "Distribution".

---

## What It Does

### Formats

| Format | Status | Through |
|--------|--------|---------|
| ZIP | ✅ read and create | `System.IO.Compression` (.NET) |
| Password-protected ZIP | ✅ read (ZipCrypto, WinZip AES) and create (AES-256 only; file names inside stay visible) | `System.IO.Compression` + .NET cryptography |
| tar, tar.gz, tar.bz2, tar.xz, tar.zst, tar.lzma | ✅ read and create; a single `.gz`, `.bz2` or `.xz` file is created too (v1.9.0), a single `.zst` since v1.14.0, and a single `.gz` or `.zst` read; since v1.13.0 a single `.bz2`, `.xz` or `.lz` read where the archive helper reads | `System.Formats.Tar` (.NET, v1.13.0: read tar, tar.gz, tar.zst, create tar, tar.gz, a single `.gz` and `.zst`; v1.14.1: read the tar in tar.xz, tar.bz2, tar.lzma, tar.lz and tar.Z that `archiveint.dll` decompressed in its sandbox, names as stored), `archiveint.dll` (read the rest; create where the helper may, v1.13.0), `tar.exe` (create elsewhere) |
| 7z | ✅ read; create without a password, through the helper or where `tar.exe` has the 7z writer | `archiveint.dll` (read; create where the helper may, v1.13.0), `tar.exe` (create elsewhere) |
| RAR | ✅ read only — libarchive has no RAR writer | `archiveint.dll` |
| Encrypted 7z/RAR | ❌ recognized and refused with a clear message | — |
| ISO 9660, CAB, cpio, ar (`.deb`, `.a`), `.Z`, lzip | Since v1.10.0: read only, where this Windows reads each; a UDF image (most Windows install ISOs) refused with the reason; a single file in `.Z` or `.lzma` refused, as neither format has a checksum | `archiveint.dll` |

`tar.exe` and `archiveint.dll`, the libarchive build behind it, are part of Windows, and which
formats they handle depends on the Windows build (since v1.13.0, not for tar, tar.gz and tar.zst,
which .NET reads). A current Windows 11 reads all of the above;
Windows 10's build has zlib only. It reads tar, tar.gz and the read-only formats except lzip.
Since v1.13.0 it also reads RAR and a 7z without LZMA, and creates tar, tar.gz and a 7z
with Deflate or no compression.
Since v1.10.0 Pakko reads through a small helper over `archiveint.dll` (checked for Microsoft's
signature, as `tar.exe` is), so file names arrive exactly as stored; where the helper cannot run
(an x64 Pakko emulated on ARM64, or when its startup check fails) it reads with `tar.exe` as before. Since
v1.13.0 the same helper also creates tar, its compressed forms and 7z wherever it reads, Windows 10 too,
so a name in any language goes into the archive as it is; elsewhere archives are created with
`tar.exe`, which takes only names the system's code page can write. Pakko asks the installed `tar.exe` and offers only what it can do
(`pakko i` lists it and names the reader). Reading through the helper or `tar.exe` runs inside an
AppContainer sandbox with no network access.
Since v1.13.0 tar, tar.gz and tar.zst are read, and tar, tar.gz and a single `.gz` created, by
.NET's own `System.Formats.Tar` in Pakko's process, as ZIP is, on every Windows: no longer dependent on
the Windows build, and tar.gz is created several times faster on several cores. Since v1.14.1 tar.zst
is created by .NET too, on every Windows: faster (353 MB of mixed files at `-mx=9`, 115 s to 64 s), up
to 3 % larger on binaries at the same level, as each 16 MiB piece is compressed on its own.

### Compression levels

Pakko has four levels. Each one means, for every codec, the level that codec's own tool is known for:
Normal is what `gzip`, `bzip2`, `xz` and `zstd` do when given no level (v1.14.1, T-F627). `pakko`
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

**Data that does not compress is copied, not compressed** (T-F592, T-F600), at Fast and Normal, in the
formats .NET writes. Best always compresses everything (v1.14.1), so it can still find repeats the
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
one after another** (v1.14.1, T-F624), one per 16 MiB piece, so that every core compresses one, as `pbzip2` writes them; `bzip2 -d`, 7-Zip, tar.exe and
Python's `bz2` read them whole. A program that stops after the first stream sees only 16 MiB.

### In Explorer

- **Context menu** — Open, Extract here, Extract to folder, Add to `X.zip` / `X.7z` / `X.tar.gz`,
  Compress…, Test archive, Scan for threats, Hash (CRC-32, SHA-256); in the Windows 11 menu and
  under "Show more options". Each command runs in a Pakko window with progress, a password prompt
  and a conflict dialog; its taskbar button shows the progress too (v1.10.0).
- **File types** — double-clicking any archive Pakko reads opens it in the Archive Browser.
- **Mark of the Web** — files extracted from a downloaded archive keep its `Zone.Identifier` by
  default, so Office opens an extracted document in Protected View instead of running its macros,
  and SmartScreen still warns before an extracted program runs (7-Zip does not do this by
  default). You may leave it off for one trusted archive, unless Group Policy decides.

### In the app

- **Archive** — one archive or one per item, ZIP, 7z or any tar format, with a compression level.
- **Extract** — smart folder logic, Ask / Overwrite / Rename / Skip per conflict; the dates stored
  in the archive are kept.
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

Latest release: v1.14.1. Per-release history: [`CHANGELOG.md`](CHANGELOG.md). Roadmap:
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
