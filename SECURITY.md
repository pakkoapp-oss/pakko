# SECURITY.md — Threat Model and Security Rationale

---

## Why This Document Exists

Archive tools are a common attack vector. They process untrusted input (archive files received from external sources), run with user-level permissions, and are installed on virtually every workstation. The choice of which tool to trust is a security decision, not just a UX preference.

This document explains the threat model behind Windows Archiver Wrapper and why the design choices were made.

---

## Threat Model

### Assets Being Protected

- Files on the host filesystem (documents, credentials, configs)
- Integrity of the extraction destination
- User session and process context

### Threat Actors Considered

| Actor | Capability | Vector |
|-------|-----------|--------|
| Malicious archive file | Crafted ZIP sent to user | Extraction path traversal, ZIP bomb |
| Compromised tool binary | Supply chain attack | Backdoored `.exe` distributed via official channel |
| Compromised update | Supply chain attack | Automatic update delivers malicious version |
| Vulnerable parser | CVE exploitation | Malformed archive triggers memory corruption |

### Out of Scope (v1.0)

- Attacks requiring physical access to the machine
- OS-level privilege escalation
- Attacks against the Microsoft Store distribution infrastructure

---

## Supply Chain Risk: 7-Zip, WinRAR, and Windows tar.exe

This section documents the rationale for excluding these tools as a dependency or reference implementation.

### 7-Zip

| Property | Status |
|----------|--------|
| Developer | Igor Pavlov — Russian Federation |
| Source code | Published (LGPL) |
| Reproducible builds | ❌ No — distributed binary cannot be verified against source |
| Independent security audit | ❌ None publicly documented |
| Governance | Single developer, no independent review process |
| CVE history | Multiple: CVE-2016-9296, CVE-2017-17969, CVE-2018-10115, CVE-2022-29072, and others |

The absence of reproducible builds is a critical gap: anyone with access to the build infrastructure can distribute a modified binary while the published source remains clean. This is a known and documented attack pattern (see XZ Utils backdoor, 2024).

### WinRAR

| Property | Status |
|----------|--------|
| Developer | Eugene Roshal — Russian Federation |
| Source code | ❌ Closed source |
| Reproducible builds | ❌ Not applicable — source not available |
| Independent security audit | ❌ Impossible without source |
| CVE history | CVE-2018-20250 (critical, path traversal, 500M+ installations affected), and others |

Closed-source compression tools that process untrusted files are not appropriate for environments handling sensitive data. There is no technical means to verify the absence of intentional backdoors or unintentional vulnerabilities.

### Windows tar.exe

`C:\Windows\System32\tar.exe` is an acceptable dependency for extracting non-ZIP formats. It is Microsoft-signed, open source (bsdtar/libarchive on GitHub), and delivered through the Windows Update chain. See the **tar.exe Trust Model** section below for details.

### Risk Classification for Regulated Environments

For organizations operating under security requirements (government, defense, critical infrastructure, financial sector):

- Using software from developers in adversarial jurisdictions without source auditability is a supply chain risk
- Unverifiable binaries processing sensitive files fail basic security hygiene standards
- Neither 7-Zip nor WinRAR meets reproducible build requirements

---

## This Project's Security Properties

### What We Rely On

| Component | Trust Basis |
|-----------|-------------|
| `System.IO.Compression` | Part of .NET BCL — open source at `dotnet/runtime`, CVE process via Microsoft MSRC, reproducible builds available |
| Windows App SDK / WinUI 3 | Open source at `microsoft/WindowsAppSDK`, Microsoft security response process |
| CommunityToolkit.Mvvm | Open source at `CommunityToolkit/dotnet`, UI-only, no file processing |

### Architectural Decisions with Security Impact

**No shell extensions in v1.0 — added in v1.2 with a narrowed surface**
v1.0 excluded context menu integration to minimize attack surface, since it requires elevated
trust and COM registration. v1.2 adds a shell extension (`IExplorerCommand`, T-F61), registered
as a `com:SurrogateServer` — the COM DLL runs inside an isolated `dllhost.exe` process, not
in-process inside `explorer.exe`, so a crash in the extension cannot bring down Explorer itself.
`IContextMenu` (the legacy, in-process-only shell extension API) is not used, by hard constraint.

**No network access**
The application makes no network requests of its own: no telemetry, no update checks, no cloud
storage. Windows itself looks for updates of a Store install, and of one made through an
`.appinstaller` file ("Self-Updating Installs" below). Pakko registers no URI scheme; it opens only paths handed to it by Explorer (context menu,
file association) or picked by the user in Pakko. A network path (UNC) handed over this way is
accessed by Windows with the user's credentials, as for any other application. See "Advisory:
`pakko://` Links in Earlier Versions" below.

**No background services**
The app runs only when the user explicitly opens it. No persistent processes.

**No format parsers beyond ZIP**
Each supported format adds parser attack surface. RAR is read-only and 7z is read and created
(v1.8.1, T-F342), both via the Windows built-in `tar.exe` process or the archive helper — not an
in-process parser.
libarchive has no RAR writer; its 7z writer is in the tar.exe of recent Windows releases and not
in older ones, so Pakko runs it once on an empty input to find out (a probe, not a version table)
and offers 7z only where it answered. tar, tar.gz and tar.zst are the exception since T-F579: .NET's
own `System.Formats.Tar` reads and writes them in process (see "tar, tar.gz and tar.zst through .NET"
below). The other tar-family formats are compressed and decompressed by the archive helper or
`tar.exe`; since T-F622 .NET reads the tar the helper decompressed from a tar.xz, tar.bz2, tar.lzma,
tar.lz or tar.Z, and since T-F624 .NET writes a tar.bz2's tar around bzip2 the helper compresses (both
below).
**A 7z in LZMA2 on several threads (T-F616, v1.14.1)** is compressed by the archive helper, in its
sandbox, as a multithreaded xz stream; Pakko's process then parses that xz (block headers, index,
footer: every size checked against what is left of the file, every CRC32 checked, one LZMA2 filter
only) and writes the 7z container around its LZMA2 data. That parser reads only what Pakko's own
sandbox wrote from the user's own files, never an archive from outside; anything it does not expect
fails the archive (docs/DECISIONS.md, "T-F616"). 7z is still read only through the helper or `tar.exe`.
Two bounded metadata reads run in-process, neither extracting anything: the RAR5 encryption check
(see "Encrypted-Archive Diagnostics" below) and, for an uncompressed tar only, a walk of its
512-byte header blocks (T-F305) that decides whether the names are UTF-8 or the OEM code page when
tar.exe's own error text cannot tell. It reads names only, verifies every header checksum, skips
file content by offset, and on anything it cannot read keeps the refusal; it only chooses between
two sandboxed tar.exe readings, and the security pre-scan still runs on tar.exe's own listing.
For a gzip-compressed tar the same walk reads through .NET's own `GZipStream` (T-F310) — the
Deflate decoder Pakko already uses for ZIP, no new parser. The decompressed bytes are read forward
and dropped, never kept or written, so memory stays flat. The walk can be cancelled and stops
undecided at 1000 times the archive's size; Deflate itself expands at most about 1000 times, so in
practice a gzip that reaches this check is decompressed once in full, outside the sandbox's memory
and processor limits (7 GiB of zeros behind a 32 MB archive: 0.9 s). bzip2 and xz have no decoder in .NET, so this walk does
not read such a tar and keeps the refusal (where the helper decompresses one, T-F622 below, .NET
reads its tar instead and this walk is not needed).
**The same walk also reads the names themselves (T-F441, v1.10.0)**, for a plain or gzip tar, when a
selection or a filter is about to decide by name: tar.exe prints names in the system ANSI code page
with best fit, so two different names can list as one, and a selection then extracts the other
file. The walk rebuilds each name as libarchive does - a pax `path` record, a GNU long-name record,
the header's prefix and name - parsing pax records (`<length> <key>=<value>`) and long names of at
most 64 KB each, and gives up (keeps tar.exe's reading, with the verdict's refusal where names
decide) on any record it cannot parse, a sparse entry, a global header that names a path, or bytes
that do not decode. The names are a **veto only**: they are compared with tar.exe's listing and
never used as a name Pakko writes, selects or shows; extraction, the security pre-scan and every
file name on disk still come from the sandboxed tar.exe. Rejected (2026-10-31): extracting tar or
tar.gz in-process through `System.Formats.Tar`, which would end the best-fit problem for those two
but add a second extraction path outside the AppContainer; and any in-process decoder for xz,
bzip2, zstd, 7z or RAR (none in .NET; RAR's decompression is under the unRAR licence). Reversed for
tar, tar.gz and tar.zst by the user on 2026-12-05 (T-F579, below); .NET 11 added Zstandard.
**The listing is read in that same system page (T-F465, v1.10.0).** Versions from v1.5.0 read it in
the page of the user's regional format; where the two differ, a listed name could be another
entry's name, so a selection extracted the other file with success and a selection scan could
report a threat clean. Now every name Pakko sends back to tar.exe - a selection, Test's exclusions,
the first copies of a repeated name - must go out as exactly the bytes tar.exe printed for it, or
the operation is refused.

**A gzip of one file (T-F413, v1.9.0) is decompressed in-process.** tar.exe cannot read one (its raw
reader cannot be asked for), so Pakko does, with the same `DeflateStream` it uses for ZIP - no new
decoder. It is chosen only when the start of the stream, read across members, holds no tar header
and no signature of a format tar.exe opens; a tar.gz stays on the sandboxed route and its
pre-scan. Every member's header (with its FHCRC when set), its CRC-32 and size are checked, the
trailer exactly where the compressed data ends; the compression-ratio check runs on the measured
size before anything is written; the file is written to a temp file next to the target and
committed, never written past the measured size; the name comes from the archive's own name (never
from the header's FNAME), never dots or spaces only, and the target must be in the destination
itself. Like the ZIP path, this runs unsandboxed in-process (see "Known Limitations": a native
decompression bug would run with the user's rights). bzip2 and xz of one file are not read.

**ZIP extraction: staged, checked per entry, verified (v1.5.0)**
- **Integrity.** Every extracted entry's content CRC-32 is checked against its header (AE-2
  encrypted entries carry no CRC — their HMAC authenticates them instead), and no entry may produce
  more than its declared uncompressed size; a failing entry is reported and never
  reaches the destination (T-F246, T-F231). Up to .NET 10 the runtime did not check CRC-32 on read;
  .NET 11 does, and Core still checks it itself and names the failure (T-F492).
- **Unsafe names.** An entry name with a `..` segment (either separator) or a rooted/drive-relative
  path is rejected per entry and reported as an error, never normalized (T-F228) — the tar path
  rejects such archives whole.
- **Deep names.** A name deeper than 256 folder levels counts as an unsafe path too, with the same
  per-entry (ZIP) and whole-archive (tar) rejection before any file system call (T-F237, v1.6.0). Windows
  parses the whole path again for every new level inside one call that cannot be cancelled, so a
  deep chain from a small archive costs minutes of CPU (a 60 KB ZIP with 4,000 levels: 91 s).
- **Owned staging.** Extraction stages into a fresh, uniquely named folder the run creates and
  removes itself, never a fixed `<dest>_tmp` name that could be a user's own folder (T-F227).
- **Local headers that disagree with the central directory.** Pakko reads names, sizes and CRC-32
  from the central directory only, so its own result is consistent; another program may take them
  from the local headers and extract different names or data from the same archive. "Test
  archive" reports such an archive as an error, and extraction warns about it while extracting by
  the central directory (T-F280; before v1.7.1 extraction said nothing). An entry whose two
  headers disagree on encryption (general-purpose bits 0 and 6) or the compression method is
  refused outright: extraction and Test report it and write nothing of it, and a scan reports it
  as not scanned, since another program would decode other content from it (T-F571).

**Minimal MSIX capabilities**
`Package.appxmanifest` declares only `runFullTrust`. No `broadFileSystemAccess`, no `internetClient`, no device capabilities.

---

## Known Limitations and Residual Risks

| Risk | Severity | Mitigation |
|------|----------|-----------|
| ZIP path traversal (e.g., `../../etc/passwd` style entries) | High | `System.IO.Compression` with .NET 10 validates entry paths — covered in `ZipArchiveService` tests |
| ZIP bomb (highly compressed entries) | Medium | Whole-archive ratio check (T-F94, v1.3; supersedes T-F28's per-entry version) — an archive whose declared uncompressed size exceeds 1000:1 against the archive file's on-disk size is blocked unless the destination has free space for the declared size AND the user explicitly confirms extraction; see `DECISIONS.md`'s T-F94 entry. Explorer's extract commands ask the same question since T-F217 (operation window, or a Win32 dialog as fallback): declining is the default button and Esc, closing the window or a failed window all count as no, never as yes, and the question is per archive with no "apply to all" |
| tar-family decompression bomb (`.tar.gz`/`.bz2`/`.xz`/`.zst`/`.lzma`) | Medium | Mitigated (T-F94, v1.3; supersedes T-F90's auto-reject-only version) — same whole-archive ratio check and confirm-if-it-fits model as ZIP, run before `-xf` ever executes; see `DECISIONS.md`'s T-F94 entry. The check rests on the sizes tar.exe lists, and it lists 0 for an entry whose size comes after its data (a ZIP written as a stream, inside a gzip), so every tar.exe run that writes is also held to what it declares (T-F561, v1.12.0): its Job Object's write count, less the stderr Pakko read, past the declared bytes and 1 MiB stops the run and fails it; see `DECISIONS.md`'s T-F561 entry |
| An archive declaring millions of entries (memory exhaustion) | Medium | Mitigated (T-F513, T-F529, v1.11) — at most 4,000,000 entries per archive and 134,217,728 characters of names in all, each refused with its own message before the catalog is held: a ZIP by the count its end record declares (never looser than .NET's reader, which builds no more entries than that count), by the records its directory holds and by the names each walk decodes; tar.exe's listing by its lines and its bytes, killing tar.exe; the archive helper by the entries and names it reports. A ZIP is read in batches (T-F529), so a test or an extraction holds about 90 B per entry beyond its names and a list about 160; at 4,000,000 empty entries a list or a test peaks at 1.0-1.4 GB. Residual: a tar list through tar.exe holds names of the limit's size about three times while it reads them (1.1 GB at 131 million characters, T-F539). See `DECISIONS.md`'s T-F513 and T-F529 entries |
| Symlink/reparse point attacks in ZIP entries | Medium | Mitigated (T-F37, v1.2) — reparse point check after file creation; path traversal via reparse point rejected |
| Alternate Data Stream entries (`:` in filename) | Medium | Mitigated (T-F38, v1.2) — ADS entries rejected |
| Reserved Windows filenames in entries (`CON`, `NUL`, etc.) | Low-Medium | Mitigated (T-F39, v1.2) — reserved names and control characters filtered |
| MOTW not propagated to extracted files | — | Resolved (T-F45, v1.2) — MOTW propagated to every extracted file by default |
| tar.exe runs at Medium IL | Medium | Resolved (T-F52, v1.4) — extraction now runs inside an AppContainer via P/Invoke (empty capability list, ACL'd quarantine directory, Job Object process/resource limits); archive creation stays unsandboxed by design, since it only reads trusted local files — see the "Why Archive Creation Is NOT Sandboxed" note below |
| tar.exe symlink entries escape a naive quarantine (confirmed exploit, T-F49) | High | Mitigated (T-F49, v1.3) — whole-archive pre-scan via `tar -tf`/`-tvf` rejects any archive containing a symlink/hardlink/device entry or a traversal/ADS/reserved name before `-xf` ever runs; see `DECISIONS.md`'s T-F49 entry |
| Recursive decompression bomb via nested archives (an archive inside an archive inside an archive, multiplying expansion per level) | Medium | Mitigated (T-F98, v1.4) — Archive Browser drill-down into a nested archive is capped at 4 levels deep, and every level independently re-runs the same whole-archive pre-scan (T-F49) and compression-ratio + disk-space check (T-F90/T-F94) a normal extraction would — no shortcut or inherited "already checked" state from an outer level; see `DECISIONS.md`'s T-F98 entry |
| Native decompression 0-day in the ZIP path (a memory-corruption bug in the native zlib-derived code `System.IO.Compression`'s `DeflateStream` calls across its managed→native boundary, triggered by a maliciously malformed compression stream — e.g. corrupted Huffman tables) | Low (theoretical) | **Accepted risk, not sandboxed.** Unlike tar-family extraction (AppContainer, T-F52), ZIP handling runs unsandboxed in-process by design — see "No format parsers beyond ZIP" above. Successful exploitation would execute with the app's own user-level privileges; no isolation boundary catches it. The only mitigation is indirect: Microsoft's MSRC CVE process on `dotnet/runtime`, the same trust basis this project already extends to `System.IO.Compression` generally. Since T-F579 the same holds for tar, tar.gz and tar.zst read through .NET, with libzstd as a second native decoder ("tar, tar.gz and tar.zst through .NET" above), and since T-F622 for the tar the helper decompressed from a tar.xz, tar.bz2, tar.lzma, tar.lz or tar.Z, whose codec stays in the sandbox ("The tar inside tar.xz ..." above). Sandboxing the ZIP path the same way as tar.exe is a real, undone option — not pursued, since it would add real overhead (cross-process marshaling for the common case) against a threat class with no track record against this specific code path so far. Revisit if that changes. |
| Opening a tar-family archive changed that file's permissions (versions before v1.5.0) | High | Fixed in v1.5.0 (T-F233) — tar.exe now reads the archive only as a handle Pakko opens itself; the sandbox gets no permission entry on the user's file. Older versions added an entry for the sandbox and replaced the entries the file inherited from its folder, which could remove other users' access on a shared folder. See "Advisory: Permissions Changed by Earlier Versions" below. |
| Command-line option injection into tar.exe through a crafted file name ("WorstFit" best-fit mapping, e.g. U+FF02 becoming `"`) | High | Fixed in v1.5.0 (T-F266) — every string passed to tar.exe must convert to the ANSI code page exactly (`WC_NO_BEST_FIT_CHARS`, no default character, exact round trip); a name that does not is refused before tar.exe runs, with a message pointing to ZIP. Archive creation is unsandboxed, so before this fix a selected file named this way could add tar options. |
| tar.exe reading a selected name that looks like one of its options as an option (versions before v1.6.0) | High | Fixed in v1.6.0 (T-F283) — archive creation gives tar.exe every name as a line of a `-T -` list on its standard input, never as an argument; in that list only an exact `-C` line is special, and a source named exactly `-C` is written as `./-C`. Extracting selected entries puts `--` before the entry names. Before this fix a crafted file or folder name could change what the unsandboxed creation run did, up to starting another program as the user. |
| A web page, e-mail or document link launching Pakko on an arbitrary (UNC) path through the `pakko://` scheme (versions before v1.5.0) | High | Fixed in v1.5.0 (T-F232) — the scheme is removed; Explorer's commands reach the app through a Launch activation only a process already on the machine can start. See "Advisory: `pakko://` Links in Earlier Versions" below. |
| A compromised sandboxed reader of one archive reading or changing another archive's reader, or its quarantine, while both run (versions v1.4 to v1.10: one AppContainer for every operation) | Medium | Fixed in v1.11 (T-F523, T-F474): every operation runs in an AppContainer of its own, and the sandbox's entry comes off each quarantine folder once its run ends, each file checked and moved through one handle. See "The Quarantine After Each Run" below. |
| Microsoft as trust anchor | Low-Medium | Accepted tradeoff for the target audience; .NET is open source and auditable |

---

## Mark of the Web — Security Rationale

### What Zone.Identifier Is

Windows NTFS Alternate Data Stream `Zone.Identifier` records the security zone of a file's origin (e.g., `ZoneId=3` = Internet). This is the Mark of the Web (MOTW).

### Why MOTW Propagation Prevents Attacks

When a user downloads a ZIP archive from the internet, the archive receives MOTW. If extracted files **do not** inherit MOTW:

- Microsoft Office opens the extracted `.docx` or `.xlsm` in full edit mode — macros execute without Protected View
- Windows SmartScreen does not warn before running extracted `.exe` files

This is a documented exploitation technique: deliver a macro-containing document inside a ZIP, knowing the extractor will strip MOTW on extraction.

### What Other Extractors Do

- Windows Explorer's own ZIP folder **does propagate** MOTW: tested 2026-10-05 on Windows 11
  build 26300, a ZIP marked `ZoneId=3` gave `ZoneId=3` on every extracted file. Earlier versions
  of this document said it does not. Explorer's handling of 7z, RAR and tar was not tested
- 7-Zip **does not propagate** MOTW by default (added as an option in 7-Zip 23.01, off by default)
- NanaZip 6.0 (Feb 2026) propagates MOTW by default

### Pakko's Behavior (v1.2+, implemented)

Pakko propagates MOTW on all extracted files by default:

1. Read `Zone.Identifier` ADS from the source archive
2. Write identical `Zone.Identifier` ADS to each extracted file
3. Default: on. Since T-F360 (2026-10-08) the user may leave the mark off for one extraction of
   an archive they trust: an "apply the download mark" checkbox in the App's extract options
   (also what Explorer's "Extract..." opens), shown only for an archive that carries the mark and
   checked again for every new list, and `pakko x -snz0`. Unchecked means no mark at all, not
   "unsafe types only": that list has no Office, PDF or ISO types, the very files MOTW protects.
   The `EnforceMOTW` Group Policy wins either way and locks the checkbox. Archive Browser
   previews, opening a nested archive and Explorer's "Extract Here"/"Extract to folder" always
   apply the mark — their files are opened by other programs, and they have no options to show.
   The checkbox exists because the mark costs time: about 1.5 ms per file (T-F358).

Implementation: `FileStream` with ADS path `"extractedfile.txt:Zone.Identifier"`, no P/Invoke required.

**For system administrators:** the Group Policy surface (`EnforceMOTW`,
`AllowedFormats`/`BlockedFormats`, `DisableTarExtraction` under `HKLM\Software\Policies\Pakko\`,
shipped 2026-07-18, T-F51) is documented in full, with deployment instructions, in
[`POLICIES.md`](docs/POLICIES.md).

---

## Archive Browser Preview — Safe-Type Allowlist (T-F97)

Double-clicking a file inside the Archive Browser (T-F05) extracts just that entry to a
throwaway temp cache and opens it with the OS's default handler, instead of requiring a manual
Extract first. Two constraints keep this from becoming a new attack surface:

1. **Safe-type allowlist only** — `Archiver.Core.Services.PreviewPolicy.IsPreviewable` restricts
   auto-open to images (`.jpg`/`.jpeg`/`.png`/`.gif`/`.bmp`/`.webp`), plain text
   (`.txt`/`.md`/`.log`/`.ini`/`.csv`/`.json`/`.xml`/`.yaml`/`.yml`), common video containers
   (`.mp4`/`.m4v`/`.mkv`/`.avi`/`.mov`/`.wmv`/`.webm`, added T-F109), and audio
   (`.mp3`/`.wav`/`.flac`/`.ogg`/`.m4a`/`.aac`, added T-F109) — no executable, script, `.lnk`,
   macro-capable document, or PDF (PDF is deliberately excluded despite looking "safe" — some
   readers execute embedded JavaScript, unlike every other allowlisted type here).
   **Limit (T-F257):** Pakko opens a preview with whatever handler Windows has for the extension.
   On a machine with Office, `.csv` opens in Excel, which evaluates formulas. The allowlist
   restricts file types, not the handlers a machine has registered for them.
   `ShellExecute`-ing an arbitrary archive entry with one click, no "Extract to..." friction first,
   would itself be an attack surface (a malicious file inside an archive, opened automatically).
   **This is deliberately stricter than 7-Zip/NanaZip**, confirmed by reading NanaZip's real
   `PanelItemOpen.cpp`/`OpenItemInArchive`: neither has any type allowlist at all — a double-click
   always extracts to temp and unconditionally `ShellExecuteEx`s the result, including `.exe`
   (with special handling to extract every sibling file first, so a portable app's DLL
   dependencies resolve). The only check either performs is `IsVirus_Message` — a Unicode
   right-to-left-override filename-spoofing check, not a file-type restriction. Pakko's narrower
   allowlist is a deliberate choice for its government/defense audience, not something forced by
   archiver convention — see `DECISIONS.md`'s T-F109 entry.
2. **Anything outside the allowlist is warned, not silently extracted to the user's chosen
   Destination.** T-F109: double-clicking a non-allowlisted entry shows a confirm dialog
   (`IDialogService.ShowConfirmAsync`) explaining it can't be safely opened directly; on
   confirmation, only that one entry is extracted — into a dedicated subfolder named after the
   archive, created next to the archive itself on disk (`ArchiveNaming.GetBaseName`), never the
   general Destination field (which is for deliberate bulk Extract Selected/All operations). No
   auto-open follows extraction — the friction is the point.
3. **No shortcut around existing extraction security** — both the preview flow and the
   warn-then-extract flow reuse the real `IExtractionRouter.ExtractAsync` pipeline
   (`ExtractOptions.SelectedEntryPaths` restricted to the one entry), the same mechanism T-F05's
   "Extract Selected" already uses. This means T-F49's whole-archive pre-scan for tar-family
   formats always runs first, unconditionally, before any bytes are extracted — neither path is
   ever a "validate this one entry only" shortcut — and MOTW propagation (above) applies
   automatically, since it happens inside `ZipArchiveService`/`TarSandboxedService` as part of
   normal extraction, not something the App layer has to remember to call separately.

Each preview and each nested archive goes into a new folder of its own directly in `%TEMP%`, and so do what
`pakko -si`/`-so` stages there and the copies `tar.exe`'s creation makes of same-named files (T-F659). The folder is
created with a protected DACL of the user, SYSTEM and Administrators and takes nothing from `%TEMP%`, which, moved to
another drive, can let other accounts read and change what is in it. A window deletes only the folders it made when it
closes, best-effort; the next start removes those whose process is gone (T-F252). A sweep that is not limited to Pakko's
own names never lists through a link, so what a link put in place of one of Pakko's folders leads to is not deleted. See
`DECISIONS.md`'s T-F659 entry.

---

## tar.exe Trust Model

### Why tar.exe Is Acceptable

`C:\Windows\System32\tar.exe` is:

- **Microsoft-signed** — binary integrity verified by Windows Authenticode chain, through either
  kind of signing Windows uses for this file: an embedded signature (Windows 11 24H2 and later) or
  a Windows catalog that lists the file's hash (Windows 10, Windows 11 up to 23H2, Windows Server
  2022, whose `tar.exe` has no embedded signature at all; T-F401)
- **Open source** — based on bsdtar/libarchive, source on GitHub (`microsoft/bsdtar`)
- **Part of Windows Update** — patched through normal OS update cycle, MSRC process applies
- **No SHA-256 verification needed** — unlike third-party binaries, the Authenticode signature provides equivalent or stronger integrity guarantee
- **T-F52 (v1.4) additionally verifies the Authenticode subject is Microsoft before every launch**
  — cheap defense-in-depth, not a primary control (see "Why Sandbox tar.exe at All" below for why).
  The Organization is read from the signature that vouched for the file: its own for an
  embedded signature, the catalog's for a catalog. Hashing and verifying through one open
  handle does not close the gap between this check and the launch by path; the check stays a
  cheap extra, as above.

### Compressor Programs tar.exe Would Start (T-F403)

Measured on Windows 10 22H2 (build 19045.6456, libarchive 3.5.2) and Windows Server 2022 (builds
20348.169 and 20348.5622, libarchive 3.3.2 and 3.8.4), whose `tar.exe` is built with zlib only:
for a filter it has no library for, `tar.exe` starts a program of that name, found the way
Windows finds any program (its working folder, then PATH). Creating with `--zstd` or `-j` ran a
test `zstd.exe` or `bzip2.exe` placed there; reading an xz, lzma, zstd or bzip2 stream ran `xz`,
`lzma`, `zstd` or `bzip2`. In a development build that had T-F401 (which lets Pakko run this
`tar.exe`) but not this check, `pakko a -ttar.zst` and `-ttar.bz2` ran such a program from the
current folder and from PATH; creation is not sandboxed, so it ran with the user's rights.
Released versions did not run this `tar.exe` at all on the systems measured (T-F401).

Pakko now decides from the libraries `tar.exe --version` names (zlib, bz2lib, liblzma, libzstd)
and never relies on an outside program:

- **Creation** of a format, or a 7z method, whose library is not built in is refused before
  `tar.exe` starts (measured again with the fix: no program ran).
- **Reading** was already refused before `tar.exe` starts: the format is taken from the file's
  content, so an xz, zstd or bzip2 stream under another name is refused too (measured), and a raw
  lzma stream, which has no signature, is recognized only by the `.lzma` name and then refused
  the same way. Only the outer layer is checked: a gzip stream that holds an xz, zstd or bzip2
  one passes, and `tar.exe` then tries to start the outside program. The sandbox's Job Object
  allows one process and no children, so it cannot (measured on Windows 10: nothing ran, and the
  archive fails with `tar.exe`'s own "unable to run program").

The decision rests on `tar.exe`'s own `--version` text, read from the signature-checked
`C:\Windows\System32\tar.exe` (above).

### Why Sandbox tar.exe at All, Given It's Microsoft-Signed?

Two distinct threat vectors, only the second of which the v1.4 sandbox (T-F52) defends against —
see `DECISIONS.md`'s T-F52 entry for the full design session:

1. **The binary itself is swapped/tampered with.** Reaching `C:\Windows\System32\tar.exe`'s ACLs
   requires SYSTEM-level access — the host is already fully compromised at that point, and no
   sandbox around Pakko's own invocation of it changes that. The realistic version of this vector
   (PATH hijacking from a lower privilege level) is already covered by the existing hard
   constraint that `tar.exe` is always invoked by absolute path, never via PATH search. A
   signature check (above) adds a cheap additional check but is not the reason to sandbox.
2. **The legitimate, unmodified tar.exe is driven by a hostile archive into misbehaving.**
   libarchive is a native parser with a real CVE history, processing attacker-controlled bytes —
   this is the standard "sandbox the untrusted-input parser" pattern (the same reason browsers
   sandbox image/PDF decoders). This is what T-F52's AppContainer confinement, Job Object limits,
   and network isolation actually defend against, and why the sandbox is proportionate despite
   `tar.exe` being a trusted OS component.

### Why Archive Creation (T-F105, v1.4) Is NOT Sandboxed

`TarSandboxedService.CompressAsync` deliberately runs `tar.exe` **unsandboxed** — no
`TarSandboxScope`, no AppContainer, no quarantine — even though it shares a class name and a
process (`tar.exe`) with the extraction path above. This is not an oversight; it follows directly
from the "Why Sandbox tar.exe at All" reasoning: vector 2 above (*"the legitimate, unmodified
tar.exe is driven by a hostile archive into misbehaving"*) requires an attacker-controlled
**archive** feeding libarchive's parser. Archive creation has no such input — `tar.exe` reads
`ArchiveOptions.SourcePaths`, files the user themselves selected via Pakko's own UI/shell
integration, and writes a brand-new archive. There is no untrusted-input parser in this data flow
for the sandbox to isolate; the threat model this task exists to close simply does not apply in
the reverse direction.

This is consistent with `ZipArchiveService.ArchiveAsync`, which has never been sandboxed either,
for the identical reason — ZIP creation via `System.IO.Compression.ZipFile` also only ever reads
trusted local files. The Authenticode signature check (above) still runs before every `tar.exe`
launch regardless of direction — cheap, and not specific to the extraction threat model — but
`CompressAsync` gets no `TarSandboxScope`/quarantine/AppContainer machinery. Since v1.14.1 (T-F623)
it does run in a Job Object of its own, as a resource bound, not a sandbox: the job caps the process's
memory at the creation's share (`MemoryBudget.Writer`, 768 MiB of the default 1 GiB) and is killed
with Pakko; it adds no restriction on what `tar.exe` may read or write. A run that hits the bound
fails with a message naming memory, and no archive is kept.

The "maliciously-named source file" case this section once called hypothetical was real, but
through the command line, not libarchive's writer: tar.exe converts its command line with
best-fit mapping, and a file name with fullwidth quotes could add options (T-F266). It is closed by
validating every argument (see the risk table), not by sandboxing creation; running creation in
the sandbox stays a separate, open decision. A second case of the same class was a name that
simply starts with `-` (T-F283, fixed in v1.6.0): since then the selected names never reach
tar.exe's command line at all — they go to its standard input as a name list, where only an exact
`-C` line has a meaning of its own.

**7z creation (T-F342, v1.8.1)** runs the same way, for the same reason: its input is the files the
user selected. What differs from the tar family:

- **The writer's temporary file stays next to the archive.** libarchive's 7z writer buffers the
  compressed data in a temporary file and takes its folder from TMP/TEMP. Pakko starts tar.exe
  with both set to a folder of its own inside the operation's hidden work root beside the archive
  (`.pakko-w-<owner>-<id>z-<id>`, T-F528), the root excluded from the archive by name, removed
  when the run ends and swept by the next operation in that folder if the process was killed. Without this a full copy of the user's data would sit in `%TEMP%` on the
  system drive while the archive is written.
- **No password.** The writer has no encryption and libarchive ignores `--passphrase` without a
  word, so a 7z with a password would come out unencrypted. Pakko refuses a password for 7z
  before tar.exe starts (`pakko a -t7z -p...` is exit 7, the App and Explorer offer no password
  for it) and never passes the option.
- **Metadata:** each entry keeps its three times and the read-only attribute; Hidden and System
  are not stored (the writer has no source for them).

**Links inside a selected folder (T-F391, v1.8.1)** are skipped when a tar-family or 7z archive is
created, with the same rule and messages as ZIP (T-F23): a junction or symbolic link is not
followed, so the archive cannot pick up files from outside the selection, and is not stored as a
link either. tar.exe would otherwise store a junction as a folder holding everything its target
holds. Hard links are not reparse points, so each name of a hard-linked file is stored as a
file in ZIP and 7z. A tar-family archive that would hold two names of one file is refused before
tar.exe starts and names both (T-F392, v1.9.0): tar.exe would store the second as a link entry,
which Pakko refuses to extract.

### Test (T-F397, v1.8.1)

"Test" of a tar-family, 7z or RAR archive runs tar.exe **inside the same sandbox** as extraction:
the archive is hostile input to libarchive's parser whatever is done with its contents. The
whole-archive pre-scan (T-F49) runs first, so an archive extraction would refuse fails the test
with the same message. Then tar.exe reads every entry with `-x -O`: the contents go to standard
output, which Pakko reads and discards, and nothing is written to disk.

A pass means what tar.exe checked. It compares the checksums of 7z, bzip2, and of an xz stream or
a zstd frame that carries one; it does not compare gzip's CRC-32 or a RAR's data, and a plain tar
and an .lzma have none. For those formats a passed test carries the warning "Only the archive's
structure was checked" and no frontend says "no errors". When a PAR2 set beside the archive
disagrees with it, a passed test counts against the set (the archive is taken as newer than its
set) only where the test verified the contents; for the structure-only formats the set decides.

**An .lzma archive is recognized by its name (T-F398, v1.8.1).** The format has no signature, so
when the bytes match no other format and the name ends in `.lzma`, the file is treated as one; the
bytes always win over the name. A wrong guess reaches tar.exe inside the sandbox, which refuses
it, where before the ZIP engine refused it.

### Read-Only Formats: ISO, CAB, cpio, ar, .Z, lzip (T-F442, v1.10)

These six reach more of libarchive's parser: its ISO 9660, CAB, cpio and ar readers and its
compress and lzip filters. They run only in the same sandbox, with the same pre-scan, as the
formats above. Pakko's own process reads only fixed fields: each format's signature (near misses
refused) and, for a disc image, the identifiers of up to 16 volume descriptors and the primary one's
block count and size. Each is offered only where
the installed `tar.exe` reads it (lzip needs liblzma, absent from Windows 10's 3.5.2), never by
starting an outside program (above).

- **Hostile entries, on both builds** (3.8.9 and 3.5.2): a FIFO, a device node or a symlink in a cpio,
  and a FIFO or a symlink in an ISO, refuse the archive in the pre-scan, as in a tar; a CAB's absolute (`C:\abs.txt`) or
  `..` name is refused with nothing written. Both are in the integration tests.
- **UDF images are refused.** libarchive has no UDF reader, and most Windows install ISOs carry a UDF
  volume with a small ISO 9660 stub beside it; extracting the stub would be a silent wrong result.
- **A cut ISO is refused before `tar.exe` runs.** Cut before its root directory, `tar.exe` exits 0
  with nothing extracted; Pakko compares the size the volume declares with the file, on the handle
  the sandbox opened.
- **Test checks contents only for CAB and lzip.** ISO, cpio, ar and `.Z` carry no data checksum, so
  their test says only the structure was checked. Since T-F576 stage C the archive helper reads ISO
  and ar too, where it reads (below).
- **Group Policy:** a `BlockedFormats` list written before v1.10 does not name them; see `docs/POLICIES.md`.

### Archive Helper over `archiveint.dll` (T-F470, v1.10)

`tar.exe` prints entry names in the system's ANSI code page with best fit and takes a selection back
the same way, so a name outside that page is changed, refused or skipped (`docs/DECISIONS.md`,
T-F464-T-F469). `Archiver.ArchiveHelper.exe` reads the same archives through the same parser, Windows'
own libarchive (`C:\Windows\System32\archiveint.dll`, the library `tar.exe` is built on), and
reports names as exact UTF-16.

**The gate (`ArchiveintGate`, one per process):** the helper reads only when Group Policy allows
tar-family archives, the helper sits beside Pakko's own binaries, the process is native x64 or native
ARM64 (both ship `archiveint.dll`; an x64 process emulated on ARM64 is neither, T-F562) and the helper's
image is built for that machine, `archiveint.dll` is present and passes the signature check `tar.exe` gets, and a probe in the sandbox finishes with every
export Pakko calls and libarchive 3.5 to 3.8 (the measured versions). Anything else - a missing file,
a failed or timed-out probe - reads with `tar.exe`. The decision is made once and kept for the life of
the process, so a listing and the extraction after it never go through different parsers; it is
logged by the App and printed by `pakko i`. Once the helper is chosen, its verdict on an archive is
final: a failure there is an error, never a second read through `tar.exe`. Each sandbox still checks
the DLL's signature before the helper runs.

What does not change, and what is new:

- **The parser is the one `tar.exe` already runs**, not new code: Microsoft-signed, serviced by
  Windows Update. It is loaded by absolute path with `LOAD_LIBRARY_SEARCH_SYSTEM32`, only into the
  helper, never into a Pakko .NET process.
- **Only Microsoft-signed DLLs map into the helper or `tar.exe` (T-F580).** Every tar.exe and archive
  helper launch (all of them go through `SandboxedProcessLauncher`) gets
  `PROCESS_CREATION_MITIGATION_POLICY_BLOCK_NON_MICROSOFT_BINARIES_ALWAYS_ON` at creation, so the
  kernel checks each DLL's Microsoft chain when it is mapped. For `archiveint.dll` and every other DLL
  this closes two gaps of the signature check above: it runs in Pakko's process before the child loads
  the DLL (TOCTOU), and it matches the signer's Organization, which a root an administrator installs
  would pass. The policy never checks the main image, so both gaps stay open for `tar.exe` itself,
  whose only check is still the signature check, and the helper's own exe rests on the package
  signature. Both gaps need administrator rights. The check stays: it decides before anything runs.
- **New code that handles archive data:** the helper itself, one C file (`src/Archiver.ArchiveHelper/main.c`),
  `/MT`, `/W4 /WX /analyze /sdl`, CFG, ASLR, NX and CET, importing only `kernel32.dll` (pinned by a
  test). It is built from this repository and signed with the package; it adds no third-party code.
- **Same sandbox as `tar.exe`:** the same AppContainer (no capabilities, no network) and Job Object, in a
  private work folder; the archive arrives as an inherited read-only stdin handle.
- **No name from the archive becomes a path in the sandbox.** The helper never calls
  `archive_write_disk` and, since T-F658, writes no file when it extracts: it sends the data of each selected
  regular file into a pipe and refuses a selected
  link or device entry. Pakko writes the files by their exact names through the same checks as
  ZIP (`ArchiveEntrySecurity`, `EntryDiskName`), so traversal, absolute, ADS and reserved names, links
  and case or Unicode collisions are judged in one place.
- **Only the formats and filters Pakko names are enabled**, never libarchive's "all": that would add
  mtree, which reads local files by the paths it lists, and filters that start an external program.
- **The helper is treated as compromisable**, like `tar.exe`: everything it prints is parsed as
  untrusted input. **While it extracts (T-F658) Pakko gives it no folder it may write in**: not its
  work folder, the staging folder, the folder of the antivirus scan or the destination. Only a destination whose own
  permissions let every app package write lets this sandbox write there too, as they do any packaged app; and Windows gives every AppContainer a data folder of its own, which
  Pakko never reads and which goes with the sandbox. The files of the antivirus scan
  are in a private folder, whatever the permissions of `%TEMP%` (.NET's too; until T-F658 .NET's took them from `%TEMP%`). Pakko takes no file
  from the helper. It cuts the pipe's bytes by the sizes of its own first listing, and an archive's files are
  kept only when the helper exited 0 with its `D` line, listed again exactly what the scan had listed, reported each
  selected file at its listed size, and sent the sum of those sizes; no byte past them is taken; anything else
  deletes what was staged. A compromised helper can still send wrong content, as any reader could. `tar.exe` keeps the quarantine, and its file
  moves out only with one name, no named stream (a stream would move out with it unseen by the
  antivirus scan), no link and no AppContainer entry of its own, asked through the handle that
  moves it (T-F474, below). The copy
  in `bin\` is held open from its hash until the helper ends; a process of the same user could still
  replace `bin\` itself, which is outside this threat model.

**ISO, ar and one file in a stream (T-F576 stage C).** The helper also reads ISO 9660 and ar, and a
bzip2, xz or lzip stream that holds one file rather than a tar. The parsers are libarchive's own
(`iso9660`, `ar`, `raw`), in the same sandbox and through the same checks; there is still no new
parser of Pakko's own.

- **raw takes any stream as one entry**, so it never runs beside the other formats. A separate `head`
  run first decompresses at most 64 KiB, and Pakko's one rule (`BareGzip.Classify`, also used for
  gzip) decides what the stream holds. A tar or cpio, or an archive the helper reads, goes to the
  containers. Another archive, such as a zip inside, goes to `tar.exe`. Only a start that opens as
  no archive goes to raw.
- **raw declares no size, so every raw run is bounded** by the archive's length times the
  compression-bomb ratio (`MaxCompressionRatio`, 1000). A list reads the stream whole, so damage and
  the real size are known before anything is written.
- **A single `.Z` or `.lzma` is refused** with its own message. Neither format carries a checksum,
  and a cut `.Z` reads short without an error (measured), so damage could not be detected. A tar
  inside either still reads, judged by its own structure.
- **ISO and ar names have no charset field.** The helper reads them under the C runtime's locale,
  UTF-8 first, then the ANSI page `tar.exe` uses. It refuses iso9660 or ar without a locale, since
  the default one returns Latin-1 mojibake without an error.
- **Residual:** bytes after a bzip2 or lzip stream are ignored, as bzip2(1) ignores them; what is
  read is under the stream's CRC. xz refuses them. Measurements and the libarchive source lines are
  in `docs/DECISIONS.md`, "T-F576 stage C".

### tar, tar.gz and tar.zst through .NET (T-F579)

The user's decision (2026-12-05) reverses the 2026-10-31 rejection above for three formats: .NET 11's
`System.Formats.Tar` reads tar, tar.gz and tar.zst, and writes tar, tar.gz, a bare .gz and (since
v1.14.1, T-F625) tar.zst, in Pakko's
own process, as ZIP is read and written. Why: .NET carries its own decoders on every Windows, while
`archiveint.dll` and `tar.exe`'s codecs depend on the Windows build (the `tar.exe` of Windows 10 and
of Server 2022 has no Zstandard).

**What now runs on archive data outside the sandbox:** `TarReader` (managed code), `GZipStream` (the
native zlib-ng decoder ZIP already uses) and `ZstandardStream` (libzstd, new native code on untrusted
input, shipped inside .NET's own native compression library and linked into Pakko's Native AOT exes).
A memory-corruption bug in either decoder would run with the user's rights, with no AppContainer or
Job Object around it: the "Native decompression 0-day" row of "Known Limitations" now covers these
formats too. Both decoders are Microsoft's to service through the .NET runtime, the trust basis ZIP
already rests on.

**What keeps the reading bounded:**
- **A first pass before anything is written** reads every header with the content skipped. It hands
  the archive to the helper or `tar.exe` (the old, sandboxed route) on anything .NET does not read the
  way libarchive does: a name that is not UTF-8, a pax `hdrcharset` other than UTF-8, a ustar prefix
  ending in `/`, a sparse or other entry type, a global header naming a path or charset, a Zstandard
  window above 2^27, a header .NET cannot parse. The whole session then moves; a .NET listing never
  pairs with another reader's extraction. It moves only to a backend that reads the codec: where none
  does, the archive is refused with the reason the policy gave before T-F579, and nothing starts.
- **A refusal is final.** An entry .NET refuses as unsafe never falls back to another reader, and
  damage found after the tar's end (a gzip member's CRC-32, a Zstandard frame's checksum) is final too:
  libarchive compares neither CRC, so a fallback would pass the damage on.
- **The names go through the checks the helper's names go through** (`IndexedCatalog`, the scan both
  index readers share):
  traversal, absolute, ADS and reserved names, lone surrogates, short-name aliases, links and devices
  refused, case and Unicode collisions, and `ArchiveLimits` (4,000,000 entries, the characters of all
  names). After that first pass has checked every name, each file is written as a new file
  directly under the name `ArchiveEntrySecurity` and `EntryDiskName` give it, in a hidden folder next to
  the destination, behind the path and link checks a ZIP's files have (T-F655); for the antivirus scan
  the files are still written as `out\<index>`.
- **An entry's data is the declared length or an error**: each file is copied from `TarReader`'s
  sub-stream of the length its header declares, and more or fewer bytes fail the entry. Zstandard's
  window is capped at 2^27 (`MaxWindowLog2`). The compression-ratio check, MOTW and the antivirus scan
  run as on the sandboxed route.
- **Group Policy decides first:** `DisableTarExtraction` stops .NET's reading as it stops `tar.exe`'s.

**Creation** runs in process for the reason `tar.exe`'s creation is not sandboxed (T-F105, above): its
input is the user's own files, not an archive. What it writes is decided by Pakko, not by a default:
- each file is read at the length it had when it was opened (`FixedLengthSource`), and a file that
  grows or shrinks while it is read fails the archive, so no header can disagree with its data;
- owner and group are 0 with no names, modes 0644 for files and 0755 for folders, so no account name
  or local id leaves the machine; names are pax UTF-8;
- no process id: `TarWriter` names each pax extended header after it, and `PaxHeaderNameStream`
  rewrites that name to libarchive's `<dir>/PaxHeader/<name>`, so the same files make the same bytes;
  gzip members carry no time and no file name.

tar.zst was created by the helper or `tar.exe` wherever either wrote Zstandard until v1.14.1; since
T-F625 (the user, 2026-12-18: ".NET wherever it can") .NET creates it on every Windows, so neither
the helper nor `tar.exe` is started for it. The rule that offers a format and the
gate `tar.exe` passes before it starts are now two: a `tar.exe` without libzstd is still never given
`--zstd`, which would start an outside program (T-F403, above).

### The tar inside tar.xz, tar.bz2, tar.lzma, tar.lz and tar.Z through .NET (T-F622)

`archiveint.dll` composes every name it reads (NFC), so the helper could not give a name stored in its
decomposed form as it is stored. The user's decision (2026-12-17): the codec stays in the sandbox and
only the tar is parsed in Pakko. The helper's `decompress` mode runs in the same AppContainer and Job
Object as every helper run and writes the one stream it decompressed into a pipe; `DotNetTarReader` reads
that pipe (`Sandbox/HelperDecompression`) exactly as it reads a .tar from the user's disk.

**What now runs on archive data outside the sandbox:** `TarReader` alone, the managed parser that
already reads every plain .tar (T-F579, above). No decoder of xz, bzip2, LZMA, lzip or .Z runs in
Pakko; `archiveint.dll` still never loads into a Pakko process.

**Why the risk is not new:** a compromised helper controls only the bytes in the pipe, and those are
bytes a user's .tar may hold anyway: every check of the section above applies to them unchanged (the
first pass, the names, `ArchiveLimits`, the declared lengths, the bomb gate, MOTW, the scan).

**What keeps the stream honest:**
- it ends only when the helper exited 0 with its `D` line and its count of the bytes written equals the
  bytes Pakko read; a damaged or cut stream, a sandbox limit or a protocol breach is an error, never the
  tar's end; a tar that stops before its end marker .NET declines, and the helper's reader reads it as
  before T-F622 (lzma and .Z carry no check of their own, so one cut at an entry's boundary still reads
  there as whole);
- the first pass is bounded as the helper's own reading is, by the job's processor time and the entry
  limits; every later pass may decompress at most what the first read, counted by the helper and by Pakko;
- for an extraction or an antivirus scan the first pass may keep the decompressed tar in a hidden work folder
  beside the destination (T-F656), in a new file nobody else can open while Pakko works and that goes when it is
  closed. It holds at most half of the free space and 1000 times the archive's size. The second pass reads it only
  after the helper confirmed the whole stream; every name is still checked before a file is written;
- the archive is held against writes for the reader's life, and each pass must list what the first did;
- Pakko's copy of the pipe's write end closes once the helper holds its own, so a helper that stops
  cannot leave Pakko waiting; disposing or cancelling the stream ends the helper first.

7z and RAR are not read this way: their containers would be parsed in Pakko, which this project does not
do (`CLAUDE.md`). Their names stay as libarchive composes them.

### bzip2 in chunks by the helper (T-F624)

libarchive's bzip2 runs on one thread. Since v1.14.1 .NET writes a tar.bz2's tar (or a bare .bz2's
file) and cuts the stream into 16 MiB chunks; each chunk is compressed by one run of the helper
(`create --format raw --filter bzip2`), in one AppContainer for the archive, each run in a Job Object of
its own held to 24 MiB with kill-on-close, as many at once as the creation's memory budget allows
(`CompressionThreads.ForChunks`). The helper writes a chunk's bzip2 stream into a file of the
operation's hidden work root beside the archive, handed over as its stderr handle (the sandbox gets no
right on the folder), deleted on close.

**What Pakko does with the helper's bytes:** copies them into the archive, in order, without parsing
them. The file's length is checked against bzip2's own bound for the chunk (1 % and 600 bytes over it,
the bzip2 manual) before a byte is read, so a misbehaving helper cannot make Pakko allocate or read
more. A compromised helper could write wrong bzip2, as it could when it wrote the whole archive (T-F576,
above): no new data reaches Pakko's parsers. A run that fails or exceeds its job fails the archive
when its turn to be written comes, and until then later runs, up to the window, may still start;
then, as when a write to the stream is cancelled, every run still in flight is cancelled and no new one
starts. Whatever else ends the archive, the stream's disposal cancels the runs left, so none outlives it.

### The Quarantine After Each Run (T-F474, v1.11)

A compromised reader of the archive is the attacker considered here: a later run of the same
operation (the first-copies run), a process a run left behind, and, until v1.10, when every operation
ran as one AppContainer SID, a reader of another operation running at the same time.

- **The sandbox loses each folder once its run ends.** After the extraction run (`out\`) and the
  first-copies run (`first\`), Pakko takes the SID's entry off the folder, and Windows takes the
  inherited entries off everything in it. A folder or file a run created with a DACL of its own (no
  right to change a DACL is needed at creation) would keep its entry, so after that every folder and
  file in it is checked, and any entry for an AppContainer or capability SID fails the archive
  (batch 5a's review). From then on no sandboxed process can rewrite a file, give it a second name or
  a named stream, or add a file (measured with a sandboxed `cmd.exe`). The scan and the move run only
  after this.
- **Each file is checked and moved through one handle.** The handle shares reading only: it cannot
  be opened while anything else may write the file, and nothing can open the file for writing while
  it is held. On that handle the file must be no link, have one name and one stream, and carry no
  AppContainer entry of its own; then it is renamed, and the checks are asked again. To another
  volume it is copied by path while that handle stays open, and the path must lead to the same file
  (volume and file ID) right before and right after the copy; a stream copy from the handle was
  four times slower there (measured). A file that fails them fails the whole archive.
- **A sandbox of its own for every operation (T-F523, v1.11).** Processes in one AppContainer can
  open each other with every right, memory reads and writes and new threads included (measured), so
  until v1.10, when every operation shared one AppContainer, one archive's compromised reader could
  read or change another archive's reader running at the same time. Each operation now gets a new
  AppContainer profile, deleted when it ends; a killed run's is removed by the next run. A reader
  can open no process of another operation, nor reach its quarantine, nor list the quarantine parent.
- **`tar.exe`'s quarantine sits next to the destination (T-F524, v1.11; since T-F658 the helper's extraction has none).** Its quarantine is a
  hidden `.pakko-sandbox-<owner>-<random>` folder in the destination's nearest existing folder,
  when that folder is on another volume than `%TEMP%`'s and the user profile's, so the files leave it
  by a rename on one volume and nothing of the archive is written to the system drive first. On those
  volumes it stays in `%TEMP%`, as before: a rename works from there, and the profile's protected and
  synced folders (Documents, Desktop, OneDrive) never get a hidden quarantine. It is created in one call with its own protected DACL (the user, SYSTEM,
  Administrators), never with the entries the destination's folder passes down: a drive root gives
  Authenticated Users Modify, a folder may let ALL APPLICATION PACKAGES in. Only a fixed local volume
  that keeps permissions qualifies, asked of a handle to that folder (a junction is judged by where
  it leads); a network folder, FAT or exFAT, a removable drive, or a root too long to be a working
  folder keep the quarantine in `%TEMP%`. A root there is created with the same protected DACL
  (T-F628, v1.14.1): `%TEMP%` moved to another drive can give Authenticated Users Modify, which let
  them in and, lacking WRITE_OWNER, kept the sandbox's label on every file leaving it. `PakkoTarSandbox`,
  the folder above the roots and the helper's copy, is private the same way; one an older Pakko made
  with `%TEMP%`'s entries is given that DACL, and one owned by
  neither the user, Administrators (an elevated Pakko made it) nor SYSTEM is refused. The helper's copy runs from `%TEMP%` either way. With
  Controlled Folder Access in block mode Defender refused
  the unsigned helper writing into `Documents` (measured), while it let tar.exe through, so
  a 7z is then created by `tar.exe`. Block mode
  is read from the local setting, Group Policy and MDM (each measured, T-F526). No folder
  above a quarantine gets an entry for the sandbox: an AppContainer token keeps "Bypass traverse
  checking" (measured on Windows 11 and 10), and it cannot list or write those folders.
- **What is left after a crash:** a run killed before its scope ended leaves the quarantine in the
  destination (until v1.10: in `%TEMP%`), holding the part of the archive it had extracted, readable
  by the user only. The next extraction into that folder removes it, as it removes staging (T-F263).
  A destination on another volume that a cloud client syncs sees the quarantine while the run
  lasts, as it sees staging.
- **A merged file and a locked quarantine (batch 5k, v1.11).** A file merged into an existing folder
  takes that folder's entries, not the wider ones of Pakko's work folder; if that fails, the file is
  reported as access denied, never left so silently (T-F532). A quarantine entry whose DACL refuses
  the user is taken back through the owner's right to change its DACL and removed (T-F527), only in a
  quarantine and only for entries the user owns, so a planted tree in a folder others can write to
  never steers that walk. One state stays: an OWNER RIGHTS entry takes that right away, so a folder a
  compromised run fills that way stays in the hidden quarantine, holding the archive's own content,
  until an administrator removes it (measured; `docs/DECISIONS.md`, "Batch 5k").

### Trust Chain

```
Windows Update → Microsoft signing infrastructure → tar.exe
```

This is the same trust chain as `System.IO.Compression` via the .NET runtime — both are Microsoft-signed, open source, and maintained by MSRC.

### Process Isolation Levels

| Version | Isolation | Method |
|---------|-----------|--------|
| v1.3 | Medium IL | tar.exe inherits Pakko process token |
| v1.4 | AppContainer | P/Invoke `CreateAppContainerProfile` + `PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES` (empty capability list — no network) + `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` (the child inherits only its own stdin and pipes); the archive is passed as an inherited read-only handle, held open for the whole operation so it cannot change between the pre-scan and extraction; only Pakko's own quarantine folder is ACL'd to the AppContainer SID; Job Object (`ActiveProcessLimit = 1`, memory = half the machine's memory within 1–4 GiB, CPU time = at least 60 minutes plus one per 10 MB of archive). Chosen over a Low-IL restricted token because network isolation falls out of the empty capability list for free — no global firewall rule needed (see T-F52 in `TASKS_DONE.md`/`DECISIONS.md`) |
| T-F579 | None, as ZIP | tar, tar.gz and tar.zst read through .NET's `TarReader` in Pakko's process; the rest as in v1.4 |
| T-F622 | AppContainer for the codec, none for the tar | the helper decompresses a tar.xz, tar.bz2, tar.lzma, tar.lz or tar.Z in its sandbox; `TarReader` reads the tar from its pipe in Pakko's process |
| T-F624 | AppContainer, a Job Object per run | a tar.bz2's or .bz2's bzip2 compressed by helper runs, a chunk each; Pakko copies their output into the archive unparsed |

In every case: extraction goes to a staging directory, all output files are validated (ADS, reserved names, reparse points), then atomically moved to final destination. The staging-directory walk alone is **not** sufficient — a symlink entry can cause tar.exe to write outside the staging directory before any C# code inspects it, confirmed empirically in T-F49 (see `DECISIONS.md`). The primary defense is a whole-archive pre-scan (`tar -tf`/`-tvf`) that rejects any archive containing a symlink/hardlink/device entry or a traversal/rooted/ADS/reserved name before extraction ever runs. The same pre-scan also sums each entry's declared uncompressed size (from `-tvf`'s size column); if that total exceeds 1000x the compressed file's size on disk, extraction is blocked unless the destination has free space for the declared size AND the user explicitly confirms — the same shared evaluator (`ArchiveEntrySecurity.EvaluateCompressionBombAsync`) and confirm-if-it-fits model ZIP uses, computed once for the whole archive since tar-family compression wraps the entire stream rather than each entry independently (T-F94, v1.3; see `DECISIONS.md`'s T-F94 entry — supersedes T-F90's original auto-reject-only version).

### Advisory: Permissions Changed by Earlier Versions (T-F233)

Pakko versions before v1.5.0 staged a tar-family archive (.tar, .gz, .7z, .rar, ...) for the
sandbox by hardlinking it into `%TEMP%`, then granted the sandbox access to that link. A hardlink is
the same file, so each list, browse, extract, test or scan of such an archive:
- added an entry for Pakko's sandbox (an `S-1-15-2-...` AppContainer SID) to the archive itself, and
- replaced the permissions the archive inherited from its folder with those of the temporary folder —
  on a shared folder, other people could lose access to that file.

Nothing is repaired automatically. `scripts/Find-PakkoSandboxAce.ps1` lists affected files
(read-only); `scripts/Repair-PakkoSandboxAce.ps1 -Path <file>` saves the current permissions with
`icacls /save`, removes only Pakko's entries and makes the file inherit from its real folder again.
Entries set explicitly for anyone else are kept.

### Advisory: Permissions of Files Extracted by Earlier Versions (T-F389)

Pakko versions before v1.8.1 extracted a tar-family archive (.tar, .gz, .bz2, .xz, .zst, .lzma,
.7z, .rar) inside the sandbox and then moved each file to its destination. On the same drive as
`%TEMP%` the move kept the security the file got in the sandbox's folder, so each extracted file:
- has an entry for Pakko's sandbox (an `S-1-15-2-...` AppContainer SID, Modify) and a Low
  integrity label, and
- has the temporary folder's permissions, not those of the folder it was extracted into - on a
  shared folder, other people may have no access to it.

Folders created by the extraction, and files extracted from ZIP archives, are not affected. A
destination on another drive was not tested; a move there is a copy, which is expected to take the
destination's permissions. From v1.8.1 an extracted file takes the permissions of its folder and
carries neither the entry nor the label.

Nothing is repaired automatically. `scripts/Find-PakkoSandboxAce.ps1 -Path <folder> -AllFiles`
lists affected files (read-only; without `-AllFiles` it looks only at archive extensions);
`scripts/Repair-PakkoSandboxAce.ps1 -Path <file>` saves the current permissions with
`icacls /save`, makes the file inherit from its real folder again and sets a Low integrity label
back to Medium.

### Advisory: `pakko://` Links in Earlier Versions (T-F232)

Pakko versions before v1.5.0 registered a `pakko://` URI scheme. A web page, e-mail or
document could use a crafted link to make Pakko open an arbitrary path, including a network (UNC)
path on a remote host, which makes Windows send the user's NTLM credentials to that host. Browsers
ask before opening such a link but offer "always allow". The scheme is removed; update to the
current version. Nothing needs cleaning up afterwards.

### Encrypted-Archive Diagnostics (7z/RAR, T-F113)

For 7z/RAR, Pakko does not decrypt anything — this is diagnostics-only, so a password-protected
archive fails with a clear message instead of raw libarchive stderr. (Password-protected **ZIP** is
different — Pakko reads it natively since T-F188–T-F192; see the next section.) Detection is asymmetric between the
two formats, and deliberately so:

- **RAR** is checked proactively, before tar.exe ever runs, by walking RAR5's own block/extra-area
  structure directly (`ArchiveFormatDetector.IsEncryptedRar`) — RAR headers are never compressed,
  only file *data* is, so reading a block's type/flags is real, bounded metadata parsing, not
  decryption. A block of type 4 ("Archive encryption header") as the very first block means the
  whole archive, including filenames, is unreadable without a password; otherwise, the first File
  Header block's extra area is checked for an "Encryption" record (type 1) — same first-entry-only
  fidelity `ZipArchiveService.IsEncryptedZip` already accepts for ZIP, not a weaker standard.
  Legacy RAR4 (7-byte signature, no version byte) is not parsed — an accepted scope cut, since it
  falls through to the reactive check below instead.
- **7z** cannot be checked the same way: an AES-256 coder ID would appear inside the folder/coder
  metadata, which 7z itself typically stores LZMA-compressed as an "Encoded Header" — inspecting it
  would require decompressing 7z's own header stream, i.e. writing a partial 7z reader, which is
  disproportionate hand-rolled-format-parsing effort for a diagnostics-only task. Instead, 7z (and
  RAR's own rarer header-encrypted case) is classified reactively: the same `tar -tf`/`-tvf`/`-xf`
  calls that already run unconditionally are inspected for a stderr message containing "encrypt"
  (case-insensitive) — confirmed empirically to catch every encryption-related libarchive failure
  message across both formats and both encryption modes. Exact byte offsets and stderr strings are
  recorded in `DECISIONS.md`'s T-F113 entry.

### Password-Protected ZIP (T-F188–T-F194, T-F193)

Pakko reads password-protected ZIP entries — both legacy PKWARE ZipCrypto and WinZip AES
(AE-1/AE-2, 128/192/256-bit) — for Extract, Test, the Archive Browser, and "Scan for threats",
with a password prompt in every frontend (WinUI dialog, native Explorer dialog, `pakko x/t -p`).
This reverses the earlier "encrypted archives are out of scope" position, a deliberate
user-confirmed scope change. Pakko also creates encrypted ZIPs (T-F193: the app's "Encrypt with
password" option, `pakko a -p`), **AES-256 only** (WinZip AE-2) — ZipCrypto is cryptographically
broken and Pakko never writes it, nor AES-128/192. The Explorer "Add to X.zip" command stays
one-click and unencrypted.

- **No second extraction path.** Decryption plugs in exactly where `ZipArchiveEntry.Open()` was
  called; entry names are never encrypted by the ZIP format, so every existing traversal/ADS/
  reserved-name/reparse-point/bomb/MOTW check runs unchanged before any ciphertext is touched.
- **Cryptography is .NET's own**, not hand-rolled: PBKDF2-HMAC-SHA1 (`Rfc2898DeriveBytes`), AES,
  and HMAC-SHA1 from `System.Security.Cryptography` — SHA-1 and 1000 iterations are fixed by the
  WinZip AE specification, not chosen. Only the ZIP container parsing and the (spec-mandated,
  broken-by-design) ZipCrypto stream cipher are Pakko code.
- **Authenticate before release.** A WinZip AES entry is read in two passes: the first streams
  the ciphertext from disk through HMAC-SHA1 only, and decryption starts only after the tag
  matches, so no plaintext of a tampered entry is ever produced. The cost is reading the entry
  twice, not holding it in memory — entry size is not limited.
  ZipCrypto has no authentication — its one-byte password check accepts ~1 in 256 wrong
  passwords — so its content CRC-32 is always checked (as for every unencrypted entry, T-F246),
  and a mismatch fails the entry. Every decrypted entry must also be exactly its declared size:
  longer fails (T-F231), and so does shorter (T-F333; v1.7.0 and earlier accepted shorter) —
  AE-2 has no CRC, so this is its only length check.
- **What WinZip AES authenticates, and what it does not.** The HMAC covers each entry's
  ciphertext and nothing else. An entry's real compression method, its declared sizes, its name
  and date, and the list of entries are outside it. Without the password someone can therefore
  rename, reorder or remove entries, or change an entry's method and size together so that a
  file extracts as its own compressed bytes; 7-Zip accepts such an archive too. They cannot read
  a file or put chosen content into one. This is a limit of the format, not of Pakko: a
  password-protected ZIP keeps content secret and detects changed content, but "Test archive"
  passing does not prove the archive is the one its author made.
- **Hostile headers fail closed.** Sizes and extra fields read from local headers are
  attacker-controlled; the parser bounds every allocation by the archive file's real size and
  rejects malformed WinZip AES extra records as a normal per-archive error, never an unhandled
  exception. Zip64 fields (entry sizes, offsets, the Zip64 end-of-central-directory) are
  range-checked against the file the same way.
- **What encryption does not hide.** The ZIP format encrypts file *contents* only: file and folder
  names, sizes and timestamps stay readable without the password (the app's inline password panel
  says so).
  Folder entries are never encrypted. AE-2 zeroes the CRC-32 in the headers, so it does not leak
  a checksum of the plaintext.
- **Fresh key material per entry.** Every encrypted entry gets its own random salt and PBKDF2
  derivation, so no two entries share a key or an AES-CTR keystream.
- **Only passwords every reader can use.** A new archive's password must be printable ASCII and
  at most 99 characters. 7-Zip decodes ZIP passwords through the ANSI code page and rejects
  longer AES passwords, so anything else would produce an archive 7-Zip cannot open. A cancelled
  or refused password creates nothing, never an unencrypted archive; a tar-family format with a
  password is refused, since tar has no encryption. The App and `pakko a`'s masked prompt do not
  take a disallowed key at all; one typed key blocks until the field is emptied, so a password
  typed in a Cyrillic layout cannot shrink to its ASCII leftovers (T-F199).
- **Pakko never logs or persists a password.** A password lives only for the one operation that
  asked for it ("apply to remaining" spans one multi-archive selection), with one exception: the
  App's Archive Browser keeps a password that worked for the archive being browsed, in memory
  only, so previews and extracts from it do not ask again (T-F200). It is forgotten when a
  password is rejected, when another archive is opened and when the window closes. Caveat:
  `pakko x|t|a -p{pwd}` puts the password on the command line, visible in shell history and the
  process list exactly as with 7-Zip's own `-p` — use a bare `-p` (or, for `x`/`t`, omit it) to get
  the masked interactive prompt instead. The App's new-archive password is typed inline in the
  window (T-F199): it is not stored or logged, and the window drops its references after every
  operation, on unticking encryption, on a format change and on window close. A managed string
  cannot be wiped, so this means the text is no longer kept, not that its memory is erased.
- **The Explorer prompt crosses a process boundary (T-F268, T-F642).** Explorer commands ask for the
  password in one shared window process (`Archiver.OperationUi.exe --serve`, same package, same
  user), a row per command, which sends it back to the `Archiver.Shell` that asked over that
  command's own connection to a named pipe — never on a command line or in a file. The pipe's name
  carries the protocol version, the UI language, the integrity level, the session and a hash of the
  user's SID, so an elevated Explorer, another session or an older Pakko during an update never
  share a window. It is created with `PipeOptions.CurrentUserOnly`: an owner-only DACL, so other
  users cannot open it. Programs of the same user can (the .NET source, quoted in `DECISIONS.md`'s
  T-F642 step 0), so both ends check the program on the other side of every connection: the window
  admits only `Archiver.Shell.exe` from its own folder, never a client from the network, and Shell talks only to
  `Archiver.OperationUi.exe` from its own folder (`GetNamedPipeClientProcessId` /
  `GetNamedPipeServerProcessId`, `QueryFullProcessImageName`, then the pipe checked still connected
  to that same process). Anything else gets not a byte, and the command uses its own window. This
  keeps another program from showing a forged password prompt in Pakko's window or reading its
  answers; a program already running as the same user can do other harm this does not cover, as
  for any program of that user. Each row has its own write queue: a Shell that stops reading is
  let go and cannot freeze the other rows, and a malformed frame ends only its own row. When the
  shared window is not there for a command (full, refused, failed to start or to pass the check),
  the command gets a window of its own over two unnamed anonymous pipes created for that one
  operation (T-F268), and native dialogs after that. The shared window starts with no inherited
  handle, Shell closes its copies of an own window's pipe ends as soon as it starts, and every
  sandboxed `tar.exe` is started with an explicit inheritable-handle list
  (`PROC_THREAD_ATTRIBUTE_HANDLE_LIST`), so the untrusted-archive sandbox never holds a pipe end.
  The window empties its password box as soon as the text is read, and the message type prints
  the password as `***`. Shell does not trust the window with the answer's meaning: an unknown or
  malformed conflict answer is Skip, never Overwrite. If the window dies mid-prompt, the prompt is
  asked again in Shell's own native dialog.

### Absolute Path Requirement

Always invoked as `C:\Windows\System32\tar.exe` — never as `tar` via PATH search; the archive helper
loads `C:\Windows\System32\archiveint.dll` by the same absolute path (T-F470). Prevents:
- EXE hijacking via PATH manipulation
- DLL side-loading from working directory
- User-placed `tar.exe` taking precedence over system binary

---

## PAR2 Recovery Data (T-F275, v1.8)

- **What it protects against:** accidental damage — bad sectors, a truncated copy. It is not
  authentication: whoever writes a PAR2 set chooses both the recovery data and the MD5s a repair is
  checked against, so repairing from a set of unknown origin trusts its author. An encrypted ZIP's
  AES authentication still applies after a repair.
- **No secrets in it:** recovery data is computed over the finished archive's bytes — an encrypted
  ZIP's ciphertext, never plaintext — and repair needs no password.
- **New untrusted input:** a PAR2 file is parsed like an archive: bounded memory and sizes, counts
  in 64 bits with a 32768-slice cap (the class of par2cmdline's GHSA-3c2j-rccw-j2vj), every packet's
  MD5 checked.
- **No paths from the file:** the repaired copy is a new file next to the archive (or in a folder
  the user picks); a name inside the set is only compared, never used as a path (par2cmdline's
  GHSA-j5pc-g362-c5xp). The original is never written, and the copy keeps its Zone.Identifier.
- **MD5** is the format's checksum, not a security primitive (a won't-fix entry in
  `docs/CONVENTIONS.md` comes with the code).
- **Test oracles** (par2cmdline, par2cmdline-turbo, MultiPar; GPL-2.0) are downloaded with pinned
  SHA-256s for tests only, never shipped or committed (`scripts/Get-Par2Oracles.ps1`).

Design and research: `docs/DECISIONS.md` "T-F275 — PAR2 recovery data".

---

## Keeping a Damaged File (T-F496, v1.12)

By default a ZIP entry that fails its CRC-32, its declared size or its deflate stream leaves nothing
on disk (T-F230). On request (`pakko x -kb`, or the App's box for one extraction) what was decoded
before the failure is kept. The trade-off: bytes that did not pass the archive's own check reach the
disk. What bounds it:

- **Off by default, one operation at a time, never from Explorer.** The App's box is unticked for
  every new list and after each extraction and is never saved; the Shell never sets it
  (`KeepDamagedOwnerTests`). Group Policy `DisableKeepDamagedFiles` forbids it outright.
- **Never mistaken for the good file.** It is `<name>.damaged`, so its type no longer opens by
  double-click; it is never written over a file, folder or another kept file; the run is Partial,
  exit 2, with an error naming it; the archive is never deleted after it.
- **Every other guard still applies.** The name, path, reparse-point, conflict and bomb checks run
  before any byte is written; the kept file carries the archive's download mark.
- **Only decoded bytes, at most the declared size.** Nothing is padded; a stored entry whose length
  .NET itself rejects keeps nothing, since the buffer then holds bytes nothing vouches for.
- **Encrypted entries keep nothing.** ZipCrypto's 1-byte and AES's 2-byte password check let a wrong
  password through 1 in 256 and 1 in 65,536 times, and the failure then looks exactly like damage:
  keeping it would write garbage that a wrong password produced (T-F568 for AES, when another entry
  proved the password).
- **ZIP only.** tar.exe and the archive helper commit nothing from a run that found damage; keeping
  from them would be a second path out of the sandbox's quarantine.

Design: `docs/DECISIONS.md` "Batch 7 (v1.12.0) - a damaged entry kept on request".

---

## Vendored 7-Zip: Test-Only, Sandboxed, Never Shipped (T-F114)

`tests/Archiver.Core.PerformanceTests/Tools/7-Zip/{x64,arm64}/7za.exe` is a pinned,
hash-verified, LGPL-attributed copy of 7-Zip's standalone console binary, used purely as a
speed-comparison reference in automated performance-regression tests (T-F114). It exists **only**
in the test tree and is **never** referenced by, built into, or shipped inside
`Archiver.Core`/`Archiver.App`/`Archiver.Shell` or the MSIX package — this is not an exception to
this project's "no 7-Zip, no WinRAR, no third-party compression code" rule (see `SPEC.md`'s
Security Rationale), it is entirely outside the shipped product's dependency surface. See
`tests/Archiver.Core.PerformanceTests/Tools/7-Zip/NOTICE.md` for provenance (exact version,
source URL, SHA-256, vendoring date) and `CONVENTIONS.md` for the packages-allowed note.

**Why it's sandboxed anyway, even though it's test-only:** the binary is hash-verified at
vendoring time, but a third-party executable checked into the repo is still worth containing on
the assumption that a hash check only proves the file matches what was downloaded, not that it's
safe to run unconditionally forever. Every `7za.exe` launch (`SevenZipRunner.cs`) runs under a
Job Object (`SandboxJobObject`, reused directly from the tar.exe sandbox subsystem below —
`ActiveProcessLimit = 1` so it cannot spawn further processes, plus RAM/CPU caps) via the same
`SandboxedProcessLauncher` tar.exe uses. This deliberately stops short of tar.exe's full
AppContainer + ACL'd-quarantine treatment: that layer exists to contain a hostile *archive*
feeding an untrusted-input parser (see "Why Sandbox tar.exe at All" above) — `7za.exe`'s input
here is Pakko's own freshly-generated fixture data, not attacker-controlled, so that specific
threat doesn't apply, and adding AppContainer's staging/ACL overhead would risk biasing the very
timing the tests exist to measure. The Job Object alone still meaningfully bounds the damage a
compromised copy of the binary itself could do (no process spawning, capped resource use)
without touching filesystem access or measured performance. See `DECISIONS.md`'s T-F114 entry for
the full design rationale.

---

## CI Signing Secret: New Supply-Chain Surface (T-F122)

`.github/workflows/build.yml` signs the MSIX of a push to `main`, which is not published, with the same
local self-signed `CN=Pakko Dev` development certificate `Deploy.ps1` uses, exported once as a PFX and
stored as two GitHub Actions repo secrets (`PAKKO_DEV_CERT_PFX_BASE64`, `PAKKO_DEV_CERT_PASSWORD`).
From v1.14.2 on a release is signed with another certificate of the same subject (T-F650), whose key is in
the `release` environment: only a `v*` tag's build gets it, after the owner's approval. This is a
supply-chain surface worth naming explicitly: a compromised secret could be used to sign a malicious
build that carries this project's identity. Up to v1.14.1 releases were signed with the development
certificate, so a PC that still trusts it accepts what that key signs: delete it from Trusted People.

**Why the residual risk is limited today:** the cert is the same self-signed, sideload-only
certificate already described above — it carries no elevated trust of its own. It is not in the
Windows Trusted Root chain and is not recognized by SmartScreen; a package signed with it still
cannot install on a machine that hasn't separately been given `PakkoDev.cer` and had it placed in
`Cert:\LocalMachine\TrustedPeople` (see "Self-signed" in `TASKS.md`'s T-F10 cert-options table).
In practice this means a compromised secret could produce a signed-looking package, but it could
not silently install anywhere Pakko isn't already explicitly trusted — the blast radius is
bounded by the same manual-trust step that already limits this cert's legitimate use.

**This changes once T-F10 (SignPath Foundation) lands:** a SignPath-issued certificate carries
real, broadly-trusted Authenticode reputation, so the same secret-compromise scenario would then
let an attacker produce a package that installs and runs without any of the manual-trust
friction above. At that point this section should be revisited — likely tightening the workflow
to require signing approval via SignPath's own managed CI integration rather than a bare
PFX-in-secrets model, since SignPath's whole design point is to avoid handing the raw private key
to CI at all. Tracked as a T-F10 Phase 1 follow-up, not solved by this task.

---

## Self-Updating Installs (T-F646)

**`Pakko-<arch>.appinstaller`** installs the self-signed package and makes Windows look for a newer release
when Pakko starts, at most once a day. The request goes from Windows to github.com. **An update installs
without asking:** the file asks Windows for a prompt, but Microsoft documents that prompt for UWP apps only,
and on Windows 10 the update was seen to come without a word. The new version is there at the next start.

This makes the project's GitHub account matter more than it does for a file downloaded by hand:
- A release is published in two steps, both the owner's: only the repository's administrator can create a
  `v*` tag, and the job that publishes waits for the administrator's approval (`docs/SIGNING.md`).
- The key that signs a release is out of reach of a branch or a changed workflow: its environment serves `v*`
  tags only, after that approval (see "CI Signing Secret" above).
- A release's files and tag cannot be changed once it is published (GitHub's immutable releases, on since
  2026-12-22). Whoever can push could still publish another release on an existing tag that has none; without
  the key it can offer nothing but a Pakko that is signed already, such as an older one.
- A release found bad is replaced by a newer version only; PCs that took it do not go back.

An update must have the same name and publisher, and a signature the PC trusts. The certificate of v1.14.2
and later is `C017D2086430F3B498F8B4DFDC986C731EF9D1D1`, valid until 2031-12-22; its packages carry a timestamp, so
they can still be installed after that date. Those up to v1.14.1 cannot be installed after 2027-03-16, when the
certificate before it ends, though an installed Pakko goes on working. A package signed with a new
certificate needs that certificate trusted first.

Install the `.msixbundle` itself to keep every update a decision of your own, or take Pakko from the
Microsoft Store, where Microsoft signs and updates it. The file the Store installs is not offered here: put on
a PC on which the Store never installed Pakko, it did not start (`docs/DECISIONS.md`, "T-F646").

---

## Component List (SBOM) and Build Attestations (T-F125, T-F365)

Every GitHub Release carries, next to each MSIX and CLI zip, a CycloneDX 1.6 SBOM
(`pakko-msix-<arch>.cdx.json`, `pakko-win-<arch>.cdx.json`) listing the third-party components
that artifact ships or needs at run time: the .NET runtime linked into each Native AOT exe
(`runtime.win-<arch>.Microsoft.DotNet.ILCompiler`), the managed packages compiled into the exes,
WebView2, and the Windows App SDK family behind the `Microsoft.WindowsAppRuntime.2` framework the
MSIX depends on. Build-only packages and Windows ML (whose DLLs are kept out of the package) are
not listed. Both the SBOM and an SLSA build-provenance statement are attested by this repository's
CI (Sigstore-backed GitHub artifact attestations) against the artifact's own digest:

```powershell
gh attestation verify pakko-win-x64.zip -R pakkoapp-oss/pakko --predicate-type https://cyclonedx.org/bom
gh attestation verify pakko-win-x64.zip -R pakkoapp-oss/pakko   # SLSA provenance
```

The SBOM generator (the CycloneDX .NET tool, pinned) is third-party code, so CI runs it in a job
of its own with read-only repository access, no secrets, no OIDC token and no shared NuGet cache;
the jobs that hold the signing certificate only run GitHub's own attestation action on its output.
It describes the exact package graph the build used, which the committed lock files and locked
restore fix (T-F364).

**Not covered:** the MSVC runtime that `Archiver.ShellExtension.dll` (C++, no package
dependencies) links is not listed as a component; the Microsoft Store package is re-signed by
Microsoft and has no attestation from this repository.

---

## Recommended Usage Context

This tool is appropriate for:

- Government and public sector organizations on Windows
- Defense and military administrative workstations
- Businesses with supply chain security policies
- Organizations that have banned or restricted 7-Zip / WinRAR on security grounds
- Any user who prefers an auditable, dependency-minimal archive tool

This tool is **not** a replacement for:

- Full-featured archivers where RAR writing, encrypted 7z/RAR, encrypted file names, or
  encryption other than AES-256 ZIP is required
- Environments requiring FIPS 140-2 validated cryptography (password-protected ZIP is read and
  written via .NET's own AES/HMAC/PBKDF2, but the WinZip AES format itself mandates SHA-1 and Pakko makes no
  FIPS-validation claim; a password-protected 7z/RAR is detected and refused with a clear error,
  not silently mishandled — see "Encrypted-Archive Diagnostics" above)

---

## Symlink Detection — Filesystem Compatibility Notes

T-F23 added symlink and junction detection to `ZipArchiveService` using
`File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)`. This section
documents how that detection behaves on every Windows-mountable filesystem.

### How the Detection Works

`IsReparsePoint` calls `GetFileAttributesW` (via .NET's `File.GetAttributes`).
If the attribute `FILE_ATTRIBUTE_REPARSE_POINT` is set, the path is treated as
a symlink or junction and added to `SkippedFiles`. All exceptions are swallowed
and return `false` (conservative: if attributes are unreadable, let the
subsequent file-open produce an `ArchiveError` rather than silently skipping).

### Non-NTFS Filesystem Considerations

This table covers all Windows-mountable filesystems. It applies to every place
in `ZipArchiveService` that touches the filesystem: `IsReparsePoint`,
`AddDirectoryToArchiveAsync`, `ComputeDirectoryBytes`, `TryPropagateMotw`.

| Filesystem | Reparse Points | `IsReparsePoint` | Notes |
|------------|---------------|-------------------|-------|
| **NTFS** | Yes | Correctly true/false | Symlinks, junctions, cloud stubs all detected |
| **ReFS** | Yes | Correctly true/false | Behavior identical to NTFS; all reparse point types supported |
| **FAT32** | No | Always `false` | No reparse points; all files enumerated and archived normally |
| **exFAT** | No | Always `false` | Same as FAT32; `FILE_ATTRIBUTE_REPARSE_POINT` never returned |
| **SMB/UNC (Windows server, NTFS/ReFS backend)** | Possible | Usually correct | DFS junctions are followed transparently by the SMB redirector and appear as normal directories — they are **not** detected as reparse points. True NTFS symlinks may be blocked by server policy; access denial produces `ArchiveError` |
| **SMB/UNC (Linux/Samba backend)** | No NTFS equivalent | Always `false` | Linux symlinks are resolved server-side; they appear as their targets (normal files/dirs) or as inaccessible entries. Symlink cycles are handled server-side — no infinite-loop risk. No reparse-point detection applies |
| **ISO 9660 / UDF** | No | Always `false` | Read-only optical media; no reparse points; all files archived normally. UDF 2.5+ extended attributes are not exposed as `FILE_ATTRIBUTE_REPARSE_POINT` by the Windows driver |
| **MOTW (ADS, Zone.Identifier)** | NTFS/ReFS only | N/A | `TryPropagateMotw` writes `Zone.Identifier` ADS to extracted files. ADS is not supported on FAT32, exFAT, or network shares backed by non-NTFS servers — the write silently fails (best-effort, never fatal) |

### Security Assumptions That Break on Non-NTFS Volumes

| Assumption | NTFS | FAT32/exFAT | SMB/Linux | Notes |
|------------|------|-------------|-----------|-------|
| Symlinks detected and skipped | ✅ | ✅ (none exist) | ⚠️ Partial | Linux symlinks not detected; see above |
| MOTW propagated to extracted files | ✅ | ❌ | ❌ (non-NTFS) | ADS not supported; best-effort silently no-ops |
| No infinite loop on circular symlinks | ✅ | ✅ | ✅ (server-side) | Safe on all filesystems |
| All exceptions produce `ArchiveError` | ✅ | ✅ | ✅ | `IOException` propagates to caller catch blocks |

### Known Limitation: Cloud Storage Stubs

Files that are cloud-only (OneDrive, not locally downloaded) carry
`FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_OFFLINE`. `IsReparsePoint`
returns `true`, causing these files to be added to `SkippedFiles` rather than
being downloaded and archived. The user sees a skipped-file entry but no
indication that it was a cloud stub rather than a symlink.

This is safe (no data corruption or security issue) but is a usability
limitation. Distinguishing cloud stubs from true symlinks requires reading the
raw reparse tag (`IO_REPARSE_TAG_CLOUD_*` vs. `IO_REPARSE_TAG_SYMLINK` /
`IO_REPARSE_TAG_MOUNT_POINT`), which needs P/Invoke or `FileSystemInfo.LinkTarget`.

---

## AMSI-Based Threat Scanning (T-F146)

"Scan for threats" (Explorer context menu, Archive Browser) calls the Windows Antimalware Scan
Interface (`amsi.dll`), the same non-elevated API PowerShell, browsers, and Office VBA/JScript
hosts use to ask the OS's registered AV/EDR "is this content safe" before acting on it. Pakko
never calls a specific antivirus product directly — AMSI dispatches to whichever provider is
actually registered, so a third-party EDR shadowing Defender-only tooling is a non-issue here.
Pakko does, however, keep a short list of providers measured to answer "clean" for known test
threats (T-F448: Trend Micro Maximum Security 17.9). When only such providers are registered, or
every other registered provider cannot be loaded, every archive is reported Inconclusive without
being scanned, never Clean.

**Provider dependency.** If no AMSI provider is registered (AV disabled, uninstalled, or one that
never registers as a provider), a scan can't produce a real verdict. `AmsiScanBuffer` alone can't
tell this apart from "a provider is registered and says clean" — both return
`AMSI_RESULT_NOT_DETECTED`. Pakko checks `HKLM\SOFTWARE\Microsoft\AMSI\Providers` before scanning
and forces every finding to `Inconclusive` when it's empty, rather than risk rendering an
unscanned archive as `Clean`. A registered provider that answers `AmsiScanBuffer` with anything but
`S_OK` gives `Inconclusive` too (T-F444: Avira with its real-time protection off answers 0x00000426
and "not detected" for EICAR). So does an `AMSI_RESULT_BLOCKED_BY_ADMIN` answer (0x4000..0x4fff,
T-F446): an administrator policy blocked the content, which is no clean verdict and no detection
either. A tar's files are read from the quarantine by their literal names, and a quarantine folder
that cannot be read makes the archive `Inconclusive` (T-F460: before, a folder whose name ended in a
space or a dot was skipped, so its files went unscanned and the archive read Clean). A tar-family
archive is `Clean` only when every file entry of its listing was scanned; any shortfall makes it
`Inconclusive` (T-F462). `Inconclusive` is a first-class, distinctly-labeled result — never
silently collapsed into `Clean` anywhere in the UI.

**Password-protected ZIP entries (T-F194).** Password-protecting a payload is a well-known way to
slip malware past automated AV scanning, since the scanner can't see inside. Before T-F194 Pakko's
scan had the same blind spot: an encrypted ZIP entry was reported `Inconclusive` ("could not
read"), never actually scanned. Now "Scan for threats" asks for the password (same prompt as
Extract) and hands AMSI the decrypted plaintext, entirely in memory — no plaintext touches disk.
Without a password (declined, wrong, or none given) every encrypted entry stays `Inconclusive`
("password-protected, not scanned") — never `Clean`. A decrypted entry is only reported `Clean`
once its content integrity check also passes, so a wrong-but-accepted ZipCrypto password
(garbage plaintext) can never masquerade as a clean scan. Encrypted 7z/RAR remain unscannable
(they can't be decrypted at all) and stay `Inconclusive`.

**Report-only — with a caveat.** Pakko's own code never deletes, quarantines, or otherwise acts on
a detection; it reports and stops, the same "verify, don't act" posture as Test Archive. This is
*not* a guarantee that nothing on the machine reacts, though: when Defender is the registered AMSI
provider, it can and does act independently of Pakko's call — confirmed empirically during design
(a spike where Defender's own real-time on-access scanner intercepted a plain on-disk EICAR file
being read by `tar.exe`, logged as a separate detection from the AMSI call itself). Whatever
antivirus is installed governs its own behavior; Pakko's contribution is asking the question and
reporting the answer.

**Scan depth and target.** Deep/quarantine-expanded scanning only — no shallow "hash the archive
file as one opaque blob" mode, since Windows Explorer already ships a native "Scan with Microsoft
Defender" verb for any file/folder/drive that covers that case. Pakko's differentiated value is
scanning what that OS verb cannot reliably reach: an archive's *expanded* contents, especially for
tar-family formats it doesn't natively understand. ZIP entries are read and scanned entirely
in-process, straight from `System.IO.Compression` — no bytes ever touch disk. tar-family archives
reuse the exact same `TarSandboxScope` AppContainer quarantine T-F49/T-F52 already established for
extraction, extracting into the quarantine "out\" directory and stopping there — no
move-to-destination phase ever runs, and the quarantine is deleted (`using`/`Dispose()`) whether
the scan finds a threat, comes back clean, or fails partway through.

**Size limit.** Entries above 256 MiB (`AntivirusScanService.MaxScannableEntryBytes`) are reported
`Inconclusive` rather than buffered whole into memory — `AmsiScanBuffer`'s contract is an
in-memory buffer with no documented size limit. T-F151's Phase 0 spike tried the alternative,
`IAmsiStream`/`IAntimalware::Scan` (a real streaming COM interface the caller implements), and
found it actually fails above ~16-20 MiB against the real registered Defender provider on this
machine, while the simpler existing `AmsiScanBuffer` call scanned real content up to 256 MiB
without error — see `docs/DECISIONS.md`'s T-F151 entry. 256 MiB is the empirically-verified
ceiling, not a documented AMSI limit; raising it further would need re-verifying against a real
provider rather than assumed safe by extrapolation.

**Not recursive.** A scan does not look inside a nested archive found within the archive being
scanned (unlike the Archive Browser's T-F98 drill-down, which is a separate, unrelated feature).
This is why every "no threats found" message says exactly that — never "this archive is safe" —
since a nested archive's own contents were never examined.

---

## Reporting Vulnerabilities

Report security issues via GitHub Security Advisories (private disclosure).
Do not open public issues for security vulnerabilities.
