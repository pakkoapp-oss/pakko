# POLICIES.md — Group Policy Reference for System Administrators

> **Status: shipped 2026-07-18.** Every policy below is implemented, covered by `dotnet test`, and
> confirmed on real hardware — a `gpedit.msc` import and each key's real effect against the
> installed app — matching this document exactly. See `DECISIONS.md`'s T-F51 entry and
> [`T-F51`](https://github.com/pakkoapp-oss/pakko/blob/main/docs/TASKS_DONE.md) in `TASKS_DONE.md` for the full trail.
> **2026-09-27 (T-F250/T-F261):** listing/browsing, testing and scanning now honor
> `AllowedFormats`/`BlockedFormats`/`DisableTarExtraction` too, and `DisableTarExtraction` also
> stops the tar.exe version check. Re-checked on device 2026-09-28 for `DisableTarExtraction` and
> `BlockedFormats` (App, Explorer, CLI; no tar.exe started); `AllowedFormats` is covered by unit tests only.
> **2026-09-28 (T-F262):** the Explorer menu reads `DisableTarExtraction` and `BlockedFormats` and
> hides the matching items (changes apply within about 5 s). `AllowedFormats` is enforced when the
> command runs, not by hiding menu items. Checked on device 2026-09-28.

---

## Purpose

Pakko is built for environments (government, defense, regulated enterprise) where an
administrator needs to enforce baseline behavior regardless of what an individual user configures
— e.g. guaranteeing Mark-of-the-Web propagation, or blocking specific archive formats fleet-wide.
This document is the canonical reference for that policy surface. `SECURITY.md` covers *why* each
policy matters from a threat-model perspective; this file covers *what to set and how*.

---

## Registry path

All policies live under:

```
HKLM\Software\Policies\Pakko\
```

This follows the same convention used by comparable Windows software (e.g. NanaZip's
`HKLM\Software\Policies\M2Team\NanaZip`) — machine-wide, admin-only (standard `HKLM\...\Policies`
ACLs already restrict write access to administrators), read once at Pakko startup.

**A key that is absent or not configured never changes Pakko's default behavior and never causes
an error.** Policies only take effect when explicitly set.

---

## Policy keys

| Value name | Type | Data | Effect |
|---|---|---|---|
| `EnforceMOTW` | `REG_DWORD` | `0` = disabled, `1` = all files, `2` = unsafe extensions only | Controls Mark-of-the-Web (`Zone.Identifier`) propagation to extracted files. Absent = Pakko's shipped default (`1`, all files) is unchanged. |
| `AllowedFormats` | `REG_MULTI_SZ` | one format name per line — `zip`, `tar`, `gzip`, `bz2`, `xz`, `zstd`, `lzma`, `rar`, `sevenzip`, and since 1.10 `iso`, `cab`, `cpio`, `ar`, `compress`, `lzip` | Whitelist. If set, only listed formats can be extracted, tested, listed/browsed, scanned or created. Absent = no restriction. |
| `BlockedFormats` | `REG_MULTI_SZ` | same format name vocabulary as `AllowedFormats` | Blocklist. **Takes precedence over `AllowedFormats`** — a format listed in both is blocked. The Explorer menu hides the Extract/Open/Test/Scan items of a blocked format (plus "Add to X.zip" for `zip`, "Add to X.tar.gz" for `gzip`, "Add to X.7z" for `sevenzip`), T-F262. |
| `DisableTarExtraction` | `REG_DWORD` | `0`/`1` | `1` = Pakko never spawns `tar.exe` at all — not even its startup version check (blocks RAR/7z/tar/tar.gz/tar.bz2/tar.xz/tar.zst/tar.lzma and the read-only ISO/CAB/cpio/ar/.Z/lzip extraction, listing/browsing, scanning and creation outright, and hides the corresponding format options in the app's own UI; the Explorer menu hides the tar-family items, "Add to X.tar.gz" and "Add to X.7z" too, T-F262). |
| `DisableRecoveryData` | `REG_DWORD` | `0`/`1` | `1` = Pakko's PAR2 recovery data is off (T-F275, Pakko 1.8): the app hides the option to add it, and `pakko a -rr` is refused with an error before any archive is written. Verifying and repairing from PAR2 files are part of the same feature and are turned off by the same policy: `pakko t` looks for no set, Explorer's "Verify with PAR2" and "Repair with PAR2" menu items are hidden, and the App shows no PAR2 line, checks no set in Test and answers a double-click on a `.par2` file with this refusal; `pakko r` refuses every path. |
| `DisableKeepDamagedFiles` | `REG_DWORD` | `0`/`1` | `1` = a damaged file in a ZIP archive always leaves nothing on disk (T-F496, Pakko 1.12): the App hides "Keep what a damaged file holds", and `pakko x -kb` extracts as if `-kb` were absent, with a warning naming this policy. Without it the choice is off by default, for one extraction at a time; Explorer's extraction never turns it on. |
| `TestCreatedArchives` | `REG_DWORD` | `0`/`1` | `1` = every archive Pakko creates is tested, as Test archive tests it, before it is put in place (T-F603, Pakko 1.14): from the App ("Test the archive before keeping it" is ticked and cannot be cleared), from Explorer and with `pakko a` (as if `-stest` were given). An archive that fails is not kept and the operation reports an error; an archive it would have replaced stays as it was. `pakko a -so` writes the archive to a temporary file first, tests it there and sends it only once it passes. A tar holds no checksum of its data, so only its structure is tested (a warning). Without it the test is the user's choice, off by default. |

### `EnforceMOTW` in detail

Mark-of-the-Web (the `Zone.Identifier` NTFS Alternate Data Stream) tells Windows and Office that a
file originated from the internet, gating Protected View, SmartScreen, and script execution
warnings. Pakko propagates MOTW from an archive to its extracted files by default, and the user
may leave it off for one extraction (T-F360: the App's "apply the download mark" checkbox,
`pakko x -snz0`). Once this policy is set, it decides instead: the checkbox shows the policy's
mode and is locked, and `pakko` warns that `-snz` has no effect. Not configured or Disabled
removes the value, and the user's choice applies again:

- `0` — MOTW propagation is fully disabled. Use only if a downstream tool cannot handle the
  `Zone.Identifier` stream correctly (rare) — this trades away a real security control.
- `1` — MOTW is written to **every** extracted file. This is Pakko's shipped default even with no
  policy configured.
- `2` — MOTW is written **only** to files whose extension is commonly associated with code
  execution (executables, scripts, shortcuts, registry files — the same category Windows'
  Attachment Manager / SmartScreen already treat as higher-risk), leaving ordinary data files
  (documents, images, text) unmarked. Useful if downstream MOTW-aware tooling generates excessive
  friction on plain data files in your environment.

### `AllowedFormats` / `BlockedFormats` in detail

Format names are case-insensitive and match Pakko's internal format detection, not file
extensions directly:

| Name | Matches |
|---|---|
| `zip` | `.zip` |
| `tar` | plain `.tar` |
| `gzip` | `.gz`, `.tar.gz`/`.tgz` |
| `bz2` | `.bz2`, `.tar.bz2`/`.tbz2`/`.tbz` |
| `xz` | `.xz`, `.tar.xz`/`.txz` |
| `zstd` | `.zst`, `.tar.zst` |
| `lzma` | `.lzma`, `.tar.lzma` |
| `rar` | `.rar` (read-only in Pakko — no RAR creation) |
| `sevenzip` | `.7z` (read, and created since Pakko 1.8.1 where Windows' tar.exe has the 7z writer, T-F342) |
| `iso` | `.iso`, an ISO 9660 image (read-only since 1.10, T-F442; a UDF image, as most Windows install ISOs are, is refused whatever the policy) |
| `cab` | `.cab` (read-only since 1.10) |
| `cpio` | `.cpio` (read-only since 1.10) |
| `ar` | `.deb`, `.ar`, `.a` (the outer ar archive only; read-only since 1.10; `.a` from the next release, in the Explorer menu, not as a file type) |
| `compress` | `.Z`, `.tar.Z`/`.taz` (read-only since 1.10) |
| `lzip` | `.lz`, `.lzip`, `.tar.lz`/`.tlz` (read-only since 1.10, where Windows' tar.exe reads it: not on Windows 10's 3.5.2) |

If both lists mention a format, it is blocked. Leaving both absent means every format Pakko
supports is available, same as today's shipped behavior. A typical restrictive deployment sets
only `BlockedFormats` (e.g. block `rar`,`sevenzip` to reduce third-party-parser attack surface,
since those two formats route through `tar.exe`, a more complex parser than the built-in
`System.IO.Compression` ZIP path — see `SECURITY.md`'s tar.exe trust model) rather than an
exhaustive `AllowedFormats` list that has to be kept in sync with every future format Pakko adds.

**A `BlockedFormats` list does not cover formats added after it was written.** Pakko 1.10 reads six
more formats through `tar.exe` (`iso`, `cab`, `cpio`, `ar`, `compress`, `lzip`, T-F442), and a
blocklist written for 1.9 lets them through. If the intent was "only these formats", either switch
to `AllowedFormats` (new formats stay refused until listed) or add the six names to
`BlockedFormats`. `DisableTarExtraction` covers them already.

**A format name is the outer format.** A `.tar.gz` is `gzip`, and so is an ISO, cpio or ar archive
inside a compression wrapper (`.iso.gz`, `.cpio.Z`, `.cpio.lz`). Pakko gives an ISO inside gzip as
the image file itself, which `iso` and the UDF refusal govern when it is opened. tar.exe reads any
other archive inside a wrapper directly (a `.cpio.gz`, or an ISO inside compress, lzip, bzip2, xz,
zstd or lzma): `BlockedFormats=iso`, `cpio` or `ar` does not see it, and a UDF image inside one of
those gives its ISO 9660 side. To keep those out,
block the wrapper names too, or list only the formats you allow in `AllowedFormats` (T-F457).

### `DisableTarExtraction` in detail

This is a coarser lever than `BlockedFormats`: instead of naming individual formats, it stops
Pakko from ever launching the `tar.exe` subprocess at all (the AppContainer-sandboxed process that
handles RAR/7z/tar/tar.gz/tar.bz2/tar.xz/tar.zst/tar.lzma — see `SECURITY.md`'s tar.exe trust
model for why that subprocess is sandboxed in the first place). Set this if your environment wants
to eliminate that entire subprocess-spawn surface regardless of format, not just restrict which
archive types are readable. It overlaps with setting `BlockedFormats` to every non-ZIP format, but
is the more direct and future-proof lever if Pakko ever adds another tar.exe-routed format.

**Note:** an earlier draft of this policy set also included a `StrictZipBombMode` key (a
compression-ratio-threshold override for zip-bomb detection). It was dropped before implementation
— no comparable archiver (7-Zip, WinRAR, NanaZip) exposes that threshold as an admin-configurable
value, and it didn't correspond to a documented sysadmin need, only a hypothetical one. Pakko's
existing fixed 1000:1 compression-ratio bomb detection (see `SECURITY.md`) is unaffected by Group
Policy and applies unconditionally, regardless of any of the keys above.

---

## Deployment (ADMX/ADML)

The repository ships `deploy/Pakko.admx` and `deploy/en-US/Pakko.adml` (English) with a short
`deploy/README.md` covering both usage paths:

- **Local Group Policy** (single machine, testing): `gpedit.msc` after copying the two files into
  `%SystemRoot%\PolicyDefinitions` (`.admx`) and `%SystemRoot%\PolicyDefinitions\en-US` (`.adml`).
- **Domain deployment**: copy the same two files into the domain's Central Store
  (`\\<domain>\SYSVOL\<domain>\Policies\PolicyDefinitions`) so they appear automatically in Group
  Policy Management Console on every domain controller — no per-machine copy needed.

Without the templates, the same effect can be achieved manually via
`reg add`/`New-ItemProperty` directly against `HKLM\Software\Policies\Pakko\`, or any existing GPO
"Registry" preference item pointed at the same path/value names in the table above.

---

## See also

- [`SECURITY.md`](../SECURITY.md) — threat model and rationale behind MOTW propagation, the tar.exe
  sandbox, and format-related risk classification.
- [`TASKS_DONE.md`](https://github.com/pakkoapp-oss/pakko/blob/main/docs/TASKS_DONE.md) — `T-F51` entry: full implementation design, status, and
  real-world grounding research behind this policy set.
