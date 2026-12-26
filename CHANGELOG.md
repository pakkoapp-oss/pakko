# CHANGELOG.md — Release History

Human-readable summary of what shipped in each tagged release. One section per version tag,
newest first. This file starts at `v1.4.1` — earlier releases (`v1.0.0`, `v1.1.0`, `v1.4.0`) are
not backfilled; see `docs/TASKS_DONE.md` and `git log` if you need that history.

Each entry lists the `T-Fxx` tasks completed since the previous release tag, in plain language —
not a re-statement of `docs/TASKS_DONE.md`'s full acceptance-criteria detail. See `docs/TASKS_DONE.md` for
the technical account of any task named here.

---

## v1.14.4 — 2026-12-26

Pakko's temporary folders are closed to other accounts of the computer, a file extracted from an archive inside
another archive is no longer lost, and extracting 7z, RAR and compressed tar archives is faster.

### Security

- **T-F659** - files opened from inside an archive, and what `pakko -si` and `-so` keep in the temporary folder while
  they run, are closed to other ordinary accounts, also when the temporary folder is on a drive they can open.
- **T-F659** - Pakko no longer deletes files behind a link that another account put in place of one of its temporary
  folders. A network folder that tells no file numbers is the exception (`SECURITY.md`).

### Changed

- **T-F658** - extracting a 7z, RAR, CAB, ISO, cpio or ar of many files takes a quarter to two fifths less time. One
  large file takes as long as before. Pause now works while these archives are extracted.
- **T-F656** - extracting a tar.bz2, tar.xz, tar.lzma, tar.lz or tar.Z takes a third to almost a half less time: it is
  decompressed once instead of twice. Meanwhile Pakko keeps the decompressed tar beside the destination, never in
  more than half of the free space.

### Fixed

- **T-F660** - a file extracted from an archive inside another archive, after the warning that its type cannot be
  opened safely, is no longer deleted when you go up or close the window: it goes next to the outer archive.
- **T-F660** - such a file goes into one folder named after the archive, not into two, one inside the other.
- **T-F656** - the free space Pakko counts with is that of the drive the files go to, also below a mounted folder.

---

## v1.14.3 — 2026-12-25

Extracting tar archives is faster, and two cases where an extracted file could be lost without a word are fixed.

### Changed

- **T-F655** - extracting a tar of many small files takes a third less time, a tar.gz 18 % and a tar.bz2 or tar.xz
  about 10 % (1,000 files of 64 KB). Each file is written once instead of being
  written and moved, after every name in the archive has been checked. ZIP already worked this way; 7z, RAR and the other formats read in the sandbox
  are unchanged.

### Fixed

- **T-F655** - when a damaged archive and a good one hold a file of the same name and are extracted into one folder
  with Skip, the good one's file is no longer left out.
- **T-F655** - a file that an antivirus removes during the extraction is reported. Before, Pakko said nothing, and
  "delete archive after operation" could delete the archive it came from. ZIP and tar alike.
- **T-F654** - `pakko` started through a symbolic link finds its archive helper. It used Windows' `tar.exe` instead,
  without a word, and a program of the helper's name lying beside the link could have been started.

---

## v1.14.2 — 2026-12-21

Progress, Pause and Cancel behave the same in every long operation, every Explorer command shows in one
window, and a file that appears in the folder during an extraction is no longer replaced.

### Changed

- **T-F642** - every operation started from Explorer is a row of one window, as Explorer's own copy
  window: progress, Pause and Cancel per row, a question or a result in its own row, one taskbar bar for
  all, a scroll bar past what fits. X asks whether to cancel the ones still running. A row that ends
  while the pointer is over the window stays put for up to 3 s, so a click never lands on the row that
  moved up. If the window is killed, each operation goes on in its own Windows dialog, as before.

- **T-F636** - every long read reports its progress, waits while paused and sees Cancel through one
  owner, once in 100 ms and never backwards: ZIP's Test, extraction and creation, the bare .gz and .zst,
  the checksums and the tar paths each had their own clock, and each failed in its own way (T-F632 to
  T-F634). The time of twelve paths is the same as before.
- **T-F646** - `Pakko-x64.appinstaller` and `Pakko-arm64.appinstaller`: the self-signed package, installed
  through one of them, is updated by Windows from the newest release. Windows may do so without asking:
  `SECURITY.md`, "Self-Updating Installs". The packages now carry a timestamp, so they can still be installed
  after their certificate has ended, and Windows older than Windows 10 2004, the oldest one Pakko supports,
  refuses them; they still named 1809.
- **T-F650** - the self-signed packages are signed with a new certificate, valid until December 2031; the one
  before it ends in March 2027. Whoever installed Pakko from the site or from GitHub trusts the new one once;
  the Store's Pakko is not affected. The new key is used only for a release the owner has approved.
- **T-F647** - the progress of a 7z, tar.xz, tar.zst, tar.gz and tar.bz2 follows what is compressed, not
  what was read: xz and Zstandard take their blocks in at once, so a small folder stood at one percent for
  its whole run, and a large one promised 74 MB/s for two seconds and 6 MB/s after them.
- **T-F632** - a ZIP's Test shows its progress from the start to the end: a 397 GB ZIP of 83,806 files
  showed an empty window for two minutes and stood at 99 % for half a minute.
- **T-F633** - the Test and extraction of a single .gz or .zst file show a percent and the bytes read,
  and can be paused.
- **T-F634** - Cancel stops a long read at once: the CRC-32 of a 100 GB file in 0.4 s (it waited for the
  whole file), an AES entry's first pass, a large .zst, one file copied to another drive. Several files'
  checksums climb once over all their bytes. The App's SHA-256 button shows a dialog with a bar and Cancel
  when the hash takes over half a second.
- **T-F639** - a test runs five Explorer commands at once and presses Pause, Resume and Cancel in a random
  order, and a release smoke row does it with five real windows. It found T-F641.

### Fixed

- **T-F641** - a file that came to the destination while an extraction ran (saved by the user, by
  another program or by a second extraction into the same folder) was replaced at the end without a
  question. It now stays, unless that name was decided as an overwrite, and the archive's file takes a
  free name beside it, as a new archive does.
- **T-F645** - Cancel while Pakko looked through a large folder before compressing or hashing it (the
  count of its files and bytes) waited for that look to end; the look now stops on Cancel. A Cancel that comes once the archive is
  written no longer calls the run cancelled while the archive stays there, unless Pakko is then reading
  the recovery data of an earlier archive of that name.
- **T-F644** - Cancel during the creation of a large tar.gz, tar.zst or ZIP at the Best level waited for
  every piece being compressed (4 MiB, or 16 MiB for tar.zst), seconds each at that level; each piece now
  looks at Cancel every 256 KiB. The archives' bytes are the same.
- **T-F638** - Cancel while paused: Explorer's window closed, and the operation went on 3 s more to
  clean up; a cancel at an open question could still write the files after it.
- **T-F637** - an operation that ended while another dialog (About) was open left the App busy with
  every button off until a restart; the App's dialogs now open one after another.
- **T-F635** - the speed right after Resume counted the bytes read before the pause (1.1 GB/s for a
  moment on a 90 MB/s Test).

---

## v1.14.1 — 2026-12-19

7-Zip archives are created on several cores, one archive's creation takes at most 1 GB of memory
unless the user lifts it, and the release smoke runs on the Store's own bundle. v1.14.0 was never
sent to the Store: its Store update is this one.

### Changed

- **T-F616** - a 7z in LZMA2 is compressed on several cores where two or more fit the memory bound
  (T-F618: `-mx=1` to `-mx=6`; `-mx=7` to `-mx=9` only with the bound lifted): Windows' archive
  library writes a multithreaded xz in the sandbox and Pakko writes the 7z around its LZMA2 blocks,
  checking the xz as it copies it. 1.46 GB of documents, photos and code at `-mx=5`: 1002 s to
  334 s within the memory bound (three threads), 136 s with it lifted; archives 0.4 % larger than one thread's.
  Single-threaded, other methods and Windows 10's tar.exe write as before.
- **T-F618** - one archive's creation takes at most 1 GB of memory, Pakko and its writer together:
  threads and chunks are counted before the start from each level's measured cost, and the
  writer's limit is the same bound. "Use more memory" in advanced creation and `pakko a
  -mmemuse=<size>` (7-Zip's syntax: `2g`, `1536m`, `p80`) lift it up to half the computer's memory,
  at most 4 GB, with a warning. tar.zst at `-mx=9` through the helper (before T-F625 moved it to
  .NET): 1.9 GB on twelve threads before, 641 MB on three (290 s); lifted, 2.0 GB and 138 s.
- **T-F623** - every way of creating an archive keeps to the memory bound by one rule: tar.gz,
  tar.zst and single .gz/.zst files .NET compresses, ZIP and tar.exe's formats too (tar.exe now runs in a
  job that holds it). A single .zst at `-mx=9` took 960 MB in 56 s, now 636 MB in 61 s; .NET's
  gzip took about 300 MB on twelve cores, now 121 MB.
- **T-F625** - tar.zst is created by .NET on every Windows, as tar and tar.gz are: 353 MB of mixed
  files at `-mx=9` in 64 s instead of 115 s, 0.3 % larger.
- **T-F627** - each compression level means the same for every format: the level that format's own
  tool is known for (Normal is what `gzip`, `bzip2`, `xz` and `zstd` do given no level, Fast is 1, Best
  the top; the table is in README's "Compression levels"). Normal was 4 for tar.xz, tar.lzma, tar.bz2
  and tar.gz; tar.xz at `-mx=5` is now 0.9 % smaller and 16 % slower, tar.gz at `-mx=1` 7 % larger.
  Best always compresses, in ZIP, tar.gz, .gz, tar.zst and .zst: data that does not compress is no
  longer copied there, only at Fast and Normal (zstd 19 then finds repeats inside a 16 MiB piece, about
  half the size on such data, at the codec's full CPU cost).
- **T-F624** - tar.bz2 and a single .bz2 are compressed on every core where Windows' archive library
  writes bzip2: .NET writes the tar and each 16 MB piece is one sandboxed run of the archive helper,
  written as one bzip2 stream after another, which `bzip2`, 7-Zip and tar.exe read whole. 374 MB of
  mixed files at `-mx=1` in 18.8 s instead of 81.6 s (7-Zip 9.8 s), at `-mx=9` 18.4 s instead of 85.0 s
  (7-Zip 120 s), 0.1 % larger, at most 526 MB of memory. Where Windows' archive library has no bzip2
  (Windows 10), a tar.bz2 is refused as before.
- **T-F629** - a 7z compressed on several cores keeps its list of files compressed, as 7-Zip and Windows'
  own writer do: 300,000 small files made a 36.3 MB archive, now 535 KB in 73 s (7-Zip: 558 KB in 101 s).
- **T-F628** - with the temporary folder moved to a drive that gives users only Modify (a second drive's
  root does), 7z, RAR and the other formats Windows' archive library extracts failed every file
  ("SetNamedSecurityInfoW ... error 5"); their quarantine there, and the folder that holds it, is now
  private to the user, as one next to the destination already was.
- **T-F631** - Explorer's one-click "Add to X.tar" is now "Add to X.tar.gz", at the Normal level, hidden
  where policy blocks `gzip`. Plain tar stays in "Compress..." and in `pakko`.
- **T-F619** - why tar.zst at `-mx=9` took 1.9 GB: zstd 19 costs about 150 MB a thread, and every
  core ran one; no leak.
- **T-F617** - the release smoke and `scripts/Measure-Comparison.ps1` run on the Store's own bundle
  (`Invoke-Smoke.ps1 -StoreBundle`), with CPU time and peak memory, the sandboxed helper's included.

### Fixed

- **T-F630** - a finished operation gives its memory back at once. Several archives made in one window
  each left their buffers for later, so a tar.zst within the 1 GB bound could peak at 1.4 GB after another
  one, a ZIP of large files added about 120 MB each time, and three virus scans of an archive with four
  150 MB files held 1.8 GB; now each ends at 10 to 40 MB, and the scan peaks at about 170 MB.
- **T-F620** - two files whose names differ only in Unicode form (`e` + U+0301 and `é`) in a 7z,
  RAR or tar.xz both come out, the second numbered: Windows' archive library reads both names as one,
  and with Overwrite one file replaced the other without a word. tar.exe, on Windows 10, keeps both
  too (T-F622) where the system's code page holds the name, and refuses the archive where it does not.
- **T-F622** - a name given to `-i!` or `-x!` finds the same name in the other Unicode form (`e` +
  U+0301 written on macOS, `é` on Windows).
- **T-F622** - tar.xz, tar.bz2, tar.lzma, tar.lz and tar.Z keep a name in the form the archive stores
  it (a decomposed `e` + U+0301 from macOS stays decomposed): Windows' archive library now only
  decompresses them, in its sandbox, and .NET reads the tar inside, as it reads a .tar. 7z and RAR names
  are still read through that library, which composes them.

---

## v1.14.0 — 2026-12-16

Large archives are created and tested several times faster, a new archive can be tested before it
is kept, and the time left reads in hours and minutes.

### Added

- **T-F603** - "Test the archive before keeping it" in advanced creation, `-stest` in `pakko` and the
  `TestCreatedArchives` policy: the new archive is read back before it is kept or replaces anything,
  and one that fails its test is not kept. With `-so` the archive is tested before it is sent.
- **T-F608** - `pakko a` creates a single `.zst` file, as it creates a single `.gz`.
- **T-F604** - `pakko a` without `-t` takes the type from the archive's name, as 7-Zip does; a name
  of a format Pakko only reads is refused (exit 7).
- **T-F594** - the site links the newest bundle for an install without the Store, beside the Store
  badge.

### Changed

- **T-F597, T-F598, T-F599** - a large file going into a ZIP is read once, in 4 MiB chunks
  compressed on every core: a 3.6 GB folder of books at Optimal 111 s to 45 s (7-Zip 71 s at the
  same size), 40 GiB stored 290 s to 129-230 s, 2 GiB of text with a password 119 s to 13 s.
- **T-F595, T-F600, T-F602** - every archive Pakko writes through .NET (ZIP, tar, tar.gz, tar.zst,
  a single .gz) copies its files in 4 MiB blocks with no temporary copy of a file on the way;
  in tar.gz and tar.zst a block that does not compress is stored (photos as tar.gz 11.6 s to 4.6 s).
- **T-F605** - tar.zst at Optimal is zstd level 3: 2 GiB of text 42 s to 17-19 s.
- **T-F606** - `pakko a -so` of ZIP, tar, tar.gz and tar.zst goes straight to stdout instead of
  into a temporary file first.
- **T-F609, T-F610, T-F614** - Test of a ZIP decompresses on every core (the 3.6 GB of books
  13-14 s to under 5 s); Test of a tar, tar.gz or tar.zst reads it once (a 3.45 GB tar.gz 121 s
  to 27 s), and so does listing one of up to 65,536 entries (45 s to 23 s).
- **T-F607** - recovery data (PAR2) is computed on three threads with reads ahead: 40 GB with
  `-rr5` about 1,267 s to 1,007 s, the same `.par2` files.
- **T-F601** - the time left is rounded and written in words, "~5 h 15 min remaining", and the
  result line says "Compressed in 1 h 2 min", instead of "~315:21" and "18921 s".
- **T-F596** - an archive is written without NTFS compression even into a compressed folder (2.1 GB
  at Fastest into a compressed folder on a USB SSD: 80.6 s to 13.3 s); extraction keeps the folder's
  choice.

### Fixed

- **T-F611** - the archive browser keeps Test, Extract, Repair, Scan and Close off while it lists,
  so a listing that ends no longer sets "Ready" over a running Test.
- **T-F590** - a long stretch with no progress (recovery data, the Test of a large tar.gz) shows its
  own status from its start instead of the one before it.
- **T-F581, T-F582** - a tar.exe left behind by a Pakko process that ended is ended with it.

### Known issues

- **T-F576** - on ARM64 creation through the helper is enabled but not yet measured on a device;
  **T-F607** - ARM64 computes recovery data without the new vector kernel.

---

## v1.13.1 — 2026-12-12

Cancel shows itself while a large run stops, ZIP no longer spends time deflating what does not
compress, and Test no longer calls a tar.gz checked when its end was never read.

### Changed

- **T-F592** - a ZIP stores a file over 1 MiB as it is when a few samples from inside it do not
  compress (video, photos, archives, installers), instead of deflating all of it first: 1 GiB of random
  data with 0.9 GB of text archived 7 times faster at Fastest and 13 times at Optimal, the archive the
  same size. At Optimal a file over 1 MiB that does not compress is no longer written larger than it is.
  The archives are ordinary ZIPs: every reader opens Stored entries.
  While such a file (or any file at "No compression") is read for its checksum, the window now
  shows its name and the speed instead of standing still.
- **T-F591** - pressing Cancel shows "Cancelling..." at once while the run waits for its workers and
  removes what it wrote: the App's bar turns indeterminate and Cancel and Pause go off, Explorer's
  operation window stays up until the run has stopped (Esc or the X again closes it at once), and
  `pakko` prints `Stopping...` on Ctrl+C. Cancel is also off once the work is done and only the
  summary or Delete after is left.

### Fixed

- **T-F593** - Explorer's operation window keeps the size it was dragged to; each progress update
  set it back to its own size.
- **T-F587** - Test of a tar.gz whose gzip trailer is cut or followed by other bytes, or of a tar.zst
  with bytes after its last frame, says "Only the archive's structure was checked" instead of calling
  the contents checked (v1.13.0's known issue).

### Known issues

- **T-F576** - on ARM64 creation through the helper is enabled but not yet measured on a device.

---

## v1.13.0 — 2026-12-08

A running compression, extraction or Test can be paused and resumed, in the App and in Explorer's
operation window, and ZIP's bar follows the bytes instead of jumping at the end of each file. tar,
tar.gz and tar.zst are read and created by .NET in Pakko's own process, as ZIP is; the other
tar-family formats and 7z are created by Windows' `archiveint.dll` in the archive helper, so they take
every name ZIP takes. ISO, ar and a single `.bz2`, `.xz` or `.lz` file are read by the helper too.

### Added

- **T-F578, T-F583** - Pause and Resume: the App's busy button, Explorer's operation window, Test
  (ZIP and the archives .NET reads) and the archive browser's Extract and Test buttons. Cancel works
  while paused; the time left leaves the paused time out.
- **T-F576** - the archive helper creates tar and its compressed forms and 7z wherever it reads them
  and its round trip passes (Windows 11 and Windows 10; a zlib-only libarchive writes a 7z with
  Deflate or Copy), so names outside the ANSI code page come back exact; tar.exe stays the last
  resort. ISO 9660 and ar are read through the helper (names as UTF-8, then the ANSI page), and one
  file compressed with bzip2, xz or lzip is read as that file. A single `.Z` or `.lzma` is refused,
  saying it carries no checksum to check.
- **T-F589** - `.tbz`, `.lzip` and `.a` are recognized (`.a` in the Explorer menu only, as `.iso`).

### Changed

- **T-F579** - tar, tar.gz and tar.zst are read in-process by .NET 11, and tar, tar.gz, a bare `.gz`
  and (where neither the helper nor tar.exe writes zstd) tar.zst are created by it; the same files
  make the same tar in every run.
- **T-F577** - ZIP reports its bytes about every 100 ms while a file is copied, and create, extract,
  Test, list and scan start on the thread pool instead of the App's UI thread, which a large folder
  walk froze for 10-15 s.
- **T-F580** - every process Pakko starts in its sandbox, the archive helper and tar.exe, loads only
  Microsoft-signed images.

### Fixed

- **T-F584** - a name holding half a surrogate pair is refused by every writer, naming the file,
  instead of being archived as U+FFFD under another name.
- **T-F586** - ZIP creation's progress no longer steps back when two workers report at once.

### Known issues

- **T-F587** - Test of a tar.gz whose gzip trailer is cut says the contents were checked, though no
  CRC was compared.
- **T-F576** - on ARM64 creation through the helper is enabled but not yet measured on a device.

---

## v1.12.0 — 2026-11-23

Extracting through the sandbox is faster: a new folder reaches its destination in one move, so a
tar of 3,619 files takes about 10 s where it took 15 s. tar.xz and tar.zst are written on several
threads. On request, a ZIP extraction keeps what a damaged file holds instead of dropping it. Each
extracted name is placed by one owner for every engine, and a ZIP entry whose two headers disagree is
refused. On ARM64 the archive helper reads tar-family archives, as on x64.

### Added

- **T-F496** - "Keep what a damaged file holds (ZIP)": a file that fails its check is saved as
  `name.ext.damaged` with the bytes that could be read, for that extraction only; `pakko x -kb` does
  the same. Group Policy `DisableKeepDamagedFiles` forbids it; Explorer's extraction never keeps.

### Changed

- **T-F565** - an extraction moves each new folder into its destination in one rename instead of
  file by file (3,619 files on C:, medians: tar 15.4 s to 9.9 s, 7z 22.6 s to 16.4 s, ZIP 11.4 s to
  7.1 s). tar.xz and tar.zst are compressed on libarchive's threads, bounded by memory (tar.xz at the
  default level 115 s to 18 s on 12 cores); `-mmt=off` keeps one thread.
- **T-F562** - on ARM64 the archive helper reads tar-family archives with Windows' own
  `archiveint.dll`, as on x64.
- **T-F570, T-F572, T-F573, T-F574** - one owner each for where an extracted name lands, for what a
  folder walk meets, for numbered names and for what kind of failure an error is.

### Fixed

- **T-F561** - tar.exe could write far more than an archive declared: a 7 KB gzip holding a ZIP
  written as a stream filled 4 GiB. A tar.exe extraction is now stopped past the declared size, with
  a message, and nothing is written.
- **T-F571** - a ZIP entry whose local header and central record disagree on encryption or method is
  refused by Extract and Test, as 7-Zip does, and a scan reports it as not scanned.
- **T-F575, T-F453, T-F461** - through the sandbox readers: a numbered file no longer lands on a
  folder entry made after it; two root folders that tar.exe lists by one name keep their root; a file
  under a folder written as `d.` no longer replaces `d\x.txt`.
- **T-F573** - a numbered name ("name (1)") never grows past what one name may hold.
- **T-F556, T-F563** - from Explorer, the App and a drop, a name Windows trims (`b.txt `) is
  archived as spelled, not as Explorer lists it.
- **T-F559** - on Windows 10, a device-named file inside a source folder (`nul`, `CON.txt`) is refused
  instead of read as the device, and is never deleted with its folder; `CON.txt` hung before.
- **T-F564** - at 0 % the taskbar button and tray icon still show yellow while a question waits and
  red after a failure.
- **T-F566** - each row of the file list has its own cross to remove it, named for Narrator.
- **T-F328** - Spanish and Greek: the second archive-mode button wraps instead of being cut.

### Known issues

- **T-F565** - extracting through the sandbox still moves each file out of its quarantine one by
  one; that move is most of what remains between Pakko and 7-Zip.
- **T-F562** - the ARM64 helper is tested on GitHub's ARM64 runner, not yet on an ARM64 device.

---

## v1.11.0 — 2026-11-20

Pakko runs on .NET 11. Large archives cost far less memory: a ZIP's directory and a tar's listing
are read in batches, the App's archive view keeps one compact row an entry, and the ZIP writer
releases each small file's bytes once written. Many small files are archived and extracted faster.
A file or folder whose name Windows trims (a trailing space or dot, such as `a.txt ` or `abc.`) is
no longer archived with its twin's bytes or deleted in its twin's place. Every operation's sandbox
is its own, and its work folders sit next to the destination.

### Changed

- **T-F492** - Pakko is built on .NET 11 (SDK 11.0.100) and C# 15; the shipped exes
  are Native AOT as before.
- **T-F529, T-F538, T-F513, T-F473** - a ZIP's central directory is read as a stream and handed to
  .NET's reader a batch at a time; a tar-family listing keeps one compact entry each. An archive may
  hold up to 4,000,000 entries and 134,217,728 characters of names in all, each limit with its own
  message; a listing near the limit no longer takes over 2 GiB.
- **T-F540, T-F535, T-F536, T-F544, T-F539, T-F541, T-F542** - `pakko l` prints its rows as they
  are read, the App's archive view keeps one row an entry instead of a tree, and a scan keeps only
  what was not clean.
- **T-F318, T-F497, T-F501, T-F502, T-F503** - the parallel ZIP writer keeps one compressor per
  worker and releases each small file's compressed bytes once written (2,000 files of 900 KB peaked
  at 2.5 GB before, 165 MiB now); "one archive per item" makes 2,000 archives in about 4 s.
- **T-F505, T-F507, T-F481** - extracting many small files takes about half the time it did in
  v1.10.0; tar.exe and the archive helper start without a console.
- **T-F523, T-F524, T-F474, T-F528** - each operation runs in an AppContainer of its own, deleted
  with it; an extraction's quarantine goes next to its destination when that is another fixed
  volume, sealed after each run, and each file is checked and moved through one handle; every
  folder an operation works in has one owner and is swept after a crash.
- **T-F526, T-F527, T-F532, T-F534** - the helper blocked by Controlled Folder Access next to the
  destination runs once more from `%TEMP%`; a work folder's permissions are inherited as its
  destination's.
- **T-F506** - the antivirus scan clears its buffer after each entry and no longer keeps large ones.
- **T-F504, T-F505** - a password-protected ZIP takes about a sixth of the memory to create and a
  third to extract; extracting 20,000 small files allocates 207 MiB instead of 1.76 GB.

### Fixed

- **T-F509, T-F510, T-F512, T-F519, T-F531** - a source whose name Windows trims (`a.txt ` next to
  `a.txt`, a folder `abc.`) was archived with its twin's bytes, and "Delete after" or `-sdel` could
  delete the twin. ZIP now archives such a name as spelled, through `\\?\`, and the source is never
  deleted; tar refuses it with its reason.
- **T-F515, T-F517** - in a case-sensitive folder `-sdel` no longer deletes `A.TXT` for `a.txt`,
  and `a cs\*` keeps both.
- **T-F475, T-F558** - an archive or destination named as a device (`CON.zip`, `NUL`) is refused as
  not found, on Windows 10 too, instead of "Unexpected error" or a hang.
- **T-F521, T-F518** - a damaged encrypted ZIP, or a damaged 7z with "encrypt" in an entry's name,
  reads as damaged, not as password-protected.
- **T-F548** - the Explorer commands show Pakko's messages in the user's language again.
- **T-F477** - a name typed in the App gets the format's extension once (`case4.zip`, not
  `case4.zip.zip`).
- **T-F478** - Test's "structure only" warning no longer names tar.exe when the archive helper read
  the archive.
- **T-F484** - Ukrainian: the PAR2 messages use the right plural form for every count.
- **T-F520** - a few of Core's own messages reached the user in English; they are translated.
- **T-F482** - Enter on a row of the main list opens it, as a double click does.
- **T-F485** - high contrast: the accent button's text no longer sits on a dark box.
- **T-F550, T-F551, T-F554, T-F545** - a tar selection is checked against the first listing's lines
  instead of a second pass over the archive; a crafted owner or a size that does not parse refuses
  the listing.
- **T-F522** - a folder whose attributes cannot be read is refused at the commit, not taken as a
  plain folder.
- **T-F546** - on ARM64 an extraction's quarantine was left on disk.
- **T-F457** - the Explorer menu shows a `.tlz` while lzma or lzip is allowed.

### Known issues

- **T-F562** - on ARM64 Pakko still reads tar-family archives with tar.exe: Windows on ARM64 has
  its own `archiveint.dll` (measured for this release), and the helper on it comes in a later
  release.
- **T-F556** - from Explorer or the App, a name Windows trims is archived as Explorer lists it.
- **T-F559** - on Windows 10, a device-named file inside a source folder.
- **T-F561** - tar.exe's output has no cap tied to the archive's declared size.
- **T-F563** - a file whose name ends in a space, given to the App as a drop hands it, is left out
  of the list with only a log line.
- **T-F564** - an operation that waits for an answer or fails at 0 % shows no yellow or red on
  the taskbar button, only its grey track.

---

## v1.10.0 — 2026-11-11

Pakko reads tar, 7z and the other tar-family archives through Windows' own `archiveint.dll` in a
small sandboxed helper, so every file name arrives exactly as stored, whatever the code page; where
the helper cannot run, tar.exe reads them as before. Six more formats open read-only: ISO, CAB,
cpio, ar (.deb), tar.Z and lzip. The taskbar button and the tray icon show an operation's progress.
"Scan for threats" no longer reports "nothing found" where it could not look at everything: with
some antivirus products, for tar folders ending in a space or a dot, and for same-named copies in a
tar. Plus the fixes found by the on-device checks of v1.9.0.

### Added

- **T-F470** - tar, 7z, RAR and the other tar-family archives are listed, extracted, tested and
  scanned by `Archiver.ArchiveHelper.exe`, a small program that uses only Windows' own
  `C:\Windows\System32\archiveint.dll` (checked for Microsoft's signature, as tar.exe is) and runs
  in the same sandbox as tar.exe. Names are read exactly: Japanese, Greek, Hebrew or emoji names
  in a tar arrive under their own names on any system language. A trailing dot or space is trimmed
  as for ZIP, every same-named copy meets the conflict setting, a damaged 7z fails "Test", and a
  file and a folder of one name fail only the second of the two, as in ZIP. Where the helper is
  missing, the process is not native x64 (ARM64's `archiveint.dll` is not measured yet), Group
  Policy disables tar-family archives or the probe fails, Pakko uses tar.exe quietly. `pakko i`
  and the App's log name the reader in use.
- **T-F442** - ISO 9660 images, CAB, cpio, ar (`.deb`), tar.Z and lzip open, list, extract and test
  read-only, through the App, the Explorer menu and `pakko`, each where this system's tar.exe reads
  it (lzip not on Windows 10's tar.exe). A UDF image, as most Windows install ISOs are, is refused
  with its reason. `.iso` and `.cab` get Pakko's menu but are not registered as Pakko files, so a
  double-click still opens them as before. New Group Policy format names: `iso`, `cab`, `cpio`,
  `ar`, `compress`, `lzip`. **A `BlockedFormats` list written for 1.9 does not block these six:**
  add them, or use `AllowedFormats` (`docs/POLICIES.md`).
- **T-F457** - a tar.lzma named `.tlz` (Slackware) extracts; `pakko -stxudf` skips UDF images; an
  ISO inside gzip (`win.iso.gz`) gives the `.iso` file.
- **T-F432** - the App's taskbar button and tray icon, and the taskbar button of the operation
  window started from Explorer, show the progress of the whole batch: yellow while a question
  waits, red while a failed run's summary shows.

### Fixed

- **T-F448** - with Trend Micro as the only antivirus, "Scan for threats" reported "nothing found"
  for an archive holding a known test threat: its AMSI provider answers "clean" for everything.
  Such a scan is now inconclusive and says the registered antivirus did not report known test
  threats.
- **T-F444, T-F446** - with Avira's real-time protection switched off, or an answer blocked by
  administrator policy, a scan reported "nothing found"; both are inconclusive now.
- **T-F449** - a scan given no archive at all is inconclusive, not "nothing found".
- **T-F460, T-F454** - files inside a tar folder whose name ends in a space or a dot were skipped by
  "Scan for threats" (reported clean) and left out of the extraction without an error; they are
  scanned and extracted now. Such a folder without an entry of its own extracts too.
- **T-F462** - a scan says "clean" only when every file of the archive was scanned: a tar holding
  three copies of one name with a threat in the middle one scanned clean.
- **T-F455** - a tar folder entry stored without a trailing `/` arrives as a folder; it arrived as
  nothing.
- **T-F441, T-F424, T-F443, T-F465, T-F466, T-F467** - on tar.exe, names outside the system code
  page: a name tar.exe lists by best fit (`café.txt` as `cafe.txt`) is no longer extracted under
  the wrong name, and a selection or filter that cannot be trusted is refused, naming tar.exe
  (T-F452), instead of writing the wrong file; a folder listed by best fit no longer leaves an empty
  twin; listings are read in the code page tar.exe writes, where the regional format and the system
  language differ; a tar from macOS (decomposed names) is no longer refused under a filter.
- **T-F434** - "Move the sources to the Recycle Bin" recycles every clean source when another source
  of the run is skipped; before, it kept them all.
- **T-F435** - "Some items were not deleted" gives each kept item its own reason (not processed in
  full, holds the new archive, changed since the start, and so on), not "they may be in use or
  protected" for all.
- **T-F437** - a path list from Explorer that cannot be read says the selection was not received,
  and why.
- **T-F439** - the App window fits again when moved to a monitor of the same scaling with a smaller
  work area.
- **T-F450** - a slow `tar.exe --version` on a loaded system no longer reads as an old tar.exe that
  cannot write 7z.
- **T-F428** - cancelling a tar.exe operation ends tar.exe at once, even while Pakko is busy reading
  its output.
- **T-F487** - in Arabic, Hebrew and Urdu, "Pakko" in the title bar of the operation window from
  Explorer no longer sits under the window buttons.
- **T-F488** - in Hindi, "No errors detected in the archive(s)" no longer shows a dotted circle.
- **T-F489** - the archive view's "Packed" header is no longer cut off in eight languages.

### Known issues

- **T-F473** - a tar-family archive near the 4,000,000-entry limit takes about 2 GiB of memory in
  Pakko's own process while it is listed or tested.
- **T-F475** - on Windows 10 and Server 2022, `pakko a CON.zip ...` (a device name as the
  destination) stops with "Unexpected error" instead of a clear refusal (exit 2).
- **T-F453, T-F461, T-F464, T-F469** - with the tar.exe fallback only (no helper), some names and
  folder shapes outside the code page are still refused; none is extracted under a wrong name.

---

## v1.9.0 — 2026-10-29

The `pakko` command takes most of 7-Zip's command line: name filters, list files, the output
switches and the small switches scripts use, so the lines patool, Scoop and Chocolatey run work as
they are. An archive is never written over one of the files it is made from, and a tar is no longer
made from two names of one file, which Pakko then could not extract. Plus the fixes found by an
adversarial test pass over every switch and by the on-device checks of v1.8.1.

### Added

- **T-F410** - 7-Zip's name filters on `x`, `l`, `t` and `a`: `-i`, `-x`, `-r`, names after the
  archive, `@listfile`, wildcards over several archives (`-an -ai`, `-ax`), and `-stx` to leave out
  an archive type.
- **T-F414** - `pakko a` names what it stores as 7-Zip does (see "Changed").
- **T-F407, T-F408, T-F409, T-F411** - `--` ends the switches; the output switches `-ba`, `-bb`,
  `-bd`, `-bt`, `-bso`/`-bse`/`-bsp` (`x -bb1` lists each file that arrived); `-y`, `-p` and `-p-`
  on `l` and `t`; `-aot`, `-sdel`, `-spe`, `-mmt`, `-sse`, `-ssw`, `-stl`, `-w`, `-sae`, `-sas`,
  `-saa`; 7-Zip's spellings (`X`, `-Y`, `-MX=9`, `-mx9`, `-tZIP`, a switch before the command).
- **T-F412** - `pakko l -slt`, 7-Zip's technical listing.
- **T-F413** - `pakko a -tgzip`, `-tbzip2` and `-txz` compress one file without tar; a `.gz` of one
  file opens, tests and extracts in the App, the Explorer menu and `pakko`.
- **T-F431** - the operation window started from Explorer shows the time left next to the speed;
  over several archives, for the one being processed.

### Changed

- **T-F414** - `pakko a out.zip dir\sub` stores `dir\sub\...` as 7-Zip does, not `sub\...`;
  `pakko a out.zip .` stores the folder's contents, not the folder; a missing source is a warning
  (exit 1) and the rest is archived.
- **T-F410** - a name after the archive is a filter, no longer a second archive.
- **T-F411** - a switch given twice is a command-line error (exit 7), except `-i`, `-x`, `-ai`,
  `-ax`, `-m` and `-stx`; 1.8.1 took the last one.
- **T-F415** - `x -aos` over existing files exits 0, as 7-Zip does; the kept files are still named.
- **T-F361** - the winget package links `pakko.exe` into winget's own folder instead of putting the
  install folder on `PATH`.

### Fixed

- **T-F433** - at a display scale of 175 % or more the App window could be made so small
  that its Compress and Extract buttons were outside it; its smallest size now grows with the scale.
- **T-F421** - an archive named like one of its own sources (`a.txt` and `a.zip` made into separate
  archives, or one archive named after a source) no longer replaces that source; the archive gets
  a numbered name.
- **T-F392** - a tar, tar.gz or other tar-family archive is no longer created over two names of one
  file (a hard link), which tar.exe stores as a link Pakko then refused to extract; Pakko names both
  files and suggests ZIP or 7z, which store both.
- **T-F406** - `pakko x a.zip -o<file>` and other operations whose folder cannot be made ended in an
  unhandled error; every Core operation now reports it.
- **T-F417** - `t` or `x` with names on a ZIP asks for the password only when an encrypted file is
  selected.
- **T-F418, T-F416** - a tar name with `\` is shown, filtered and selected as stored; a tar with a
  control character in a name is refused, as a ZIP is; on Windows 10, a filter over a tar whose
  listing shows `?` for a name tar.exe cannot show stops with a clear message.
- **T-F410** - a selection in a tar that names no entry no longer extracts the whole archive; a tar
  entry whose name holds `$` no longer picks another file or fails with "Not found".
- **T-F419, T-F420** - the fixes from an adversarial test pass over every switch: where an entry
  name lands on disk and where a source path leads are decided in one place for ZIP and tar.
- **T-F395** - extracting a tar archive of many small files, the bar no longer stands near its end
  for half the time.
- **T-F396** - when a folder being archived to a tar-family format was removed just before tar.exe
  started, Pakko sometimes did not name it and showed a garbled tar.exe line instead.
- **T-F429** - while creating a tar-family archive, the progress could show one of tar.exe's error
  lines as the file being added.
- **T-F399** - under a policy that blocks ZIP, the New archive card starts on 7Z, the first format
  it offers, not on TAR.
- **T-F400** - the footer line ends with an ellipsis in a narrow window instead of being cut off.
- **T-F405** - the options panel shows a shade and a divider while more cards are below it.

---

## v1.8.1 — 2026-10-16

Pakko creates 7z archives, and "Test" works for every archive it reads. Plus the fixes found by
walking every on-device check of v1.8.0 by hand. The two that matter most: on Windows 10, Windows
11 up to 23H2 and Windows Server 2022 Pakko refused Windows' own tar.exe, so no tar, 7z or RAR
archive could be opened, extracted or made there; and keys on a list row selected from the
keyboard have done nothing since v1.7.2, the first Native AOT build.

### Added

- **T-F342** - 7z archives can be created: 7Z in the App's Format list (second, after ZIP), Add to
  "name.7z" in the Explorer menu, `pakko a -t7z` (also `-m0=lzma2|lzma|bzip2|deflate|copy`),
  `Archiver.Shell.exe --archive --format 7z`. They are written by Windows' own tar.exe, which has
  the 7z writer in recent Windows releases: Pakko asks it once, and where it cannot write 7z the
  format is not offered. No password: the writer has no encryption, so a password for 7z is
  refused before anything is written. The writer's temporary file is kept next to the archive,
  not in `%TEMP%`. Group Policy's `sevenzip` format name covers creation too.
- **T-F397** - "Test" for 7z, RAR and the tar family (tar, gz, bz2, xz, zst, lzma) in `pakko t`,
  the Explorer menu and the App. tar.exe reads every entry inside the sandbox and writes nothing.
  Where it compares the contents' checksums (7z, bz2, and xz or zst written with a check) a pass
  is "no errors"; for tar, gz, lzma and RAR a pass says that only the structure was checked.
  Recovery data (PAR2) works on a 7z end to end.

### Fixed

- **T-F389** - a file extracted from a tar, gz, bz2, xz, zst, lzma, 7z or rar archive has the
  permissions of the folder it is extracted into. Before, it kept an entry for Pakko's sandbox
  and a Low integrity label and did not inherit from that folder, so on a shared folder other
  people could be left without access to it. Files extracted by earlier versions are not changed:
  `SECURITY.md` ("Permissions of Files Extracted by Earlier Versions") says how to find and repair them.
- **T-F380** - in the App, Delete removes the focused row of the list, Shift+F10 and the menu key
  open its menu, and Enter opens the focused row of the archive view. Under Native AOT the three
  did nothing; the mouse worked.
- **T-F381** - with "Encrypt with password" on, the "Add recovery data (PAR2)" row stays in view:
  it is above the encryption rows now, and the card scrolls the password boxes into view.
- **T-F382** - testing or extracting a ZIP entry whose compressed data is damaged says "The
  compressed data is damaged." where it showed .NET's "unsupported compression method".
- **T-F383** - after "Skip" for every conflict the App says "Nothing was done - skipped: N", not
  "Extracted - archives: 0".
- **T-F379** - a killed `pakko a` no longer leaves its hidden chunk folder behind until a later
  large run: any archive creation in that folder removes it.
- **T-F385** - the Explorer operation window's password page no longer cuts its buttons.
- **T-F387** - a long label (German) no longer pushes the PAR2 percentage box past the card's edge.
- **T-F390** - when a selected file or folder is deleted while a tar or 7z archive is being
  created, Pakko names it; tar.exe's own message named a wrong path.
- **T-F391** - a junction or symbolic link inside a folder being archived as tar or 7z is left out
  and reported, as ZIP always did. Before, tar.exe followed a junction (packing files from outside
  the selection) and stored a symbolic link with its absolute target.
- **T-F398** - `pakko l`, `x` and `t`, the App and Explorer read a tar.lzma archive. Pakko
  writes tar.lzma but answered "not a recognized archive format" for one: an .lzma stream has no
  signature, so the name now decides when the bytes name no other format.
- **T-F401** - Pakko runs Windows' tar.exe on Windows 10, Windows 11 up to 23H2 and Windows
  Server 2022 again. There tar.exe is signed through a Windows catalog, not with a signature of
  its own, and Pakko's check accepted only the latter: it refused tar.exe with "failed
  Authenticode signature verification", so every tar, gz, bz2, xz, zst, lzma, 7z and RAR
  action failed. The check accepts both kinds now and still requires Microsoft as the signer.
  What each system can then do depends on its tar.exe (T-F403): Windows 10's has zlib only, so
  it gets tar and tar.gz back; Server 2022's, with its updates, adds RAR.
- **T-F402** - Pakko no longer offers 7z or tar.zst where tar.exe cannot do them. The tar.exe
  of Windows 10 and of Windows Server 2022 is built without LZMA, bzip2 and zstd: 7z, which
  nearly always uses LZMA, failed with tar.exe's own error. 7z now also needs LZMA in tar.exe,
  and tar.zst needs zstd.
- **T-F403** - what Pakko offers follows what this system's tar.exe can do, everywhere. The
  App's Format and 7z method lists, `pakko a`, `pakko i` and the Explorer menu all take it from
  one rule over the libraries built into tar.exe. Before, creating tar.bz2, tar.xz, tar.zst or
  tar.lzma was offered on every system, and on a tar.exe without that library it either failed
  with tar.exe's own text or, for tar.zst and tar.bz2, made tar.exe run a program named
  `zstd.exe` or `bzip2.exe` from the current folder or PATH, outside the sandbox. Such a
  creation is now refused before tar.exe starts, naming the missing codec. Once Pakko has run
  once (the App, any item of the Explorer menu, or `pakko` from the installed package), the
  Explorer menu no longer offers Extract or Test for an archive this tar.exe cannot read; before
  that, Pakko refuses it when the item is used.

### Changed

- **`pakko a x.7z src` with no `-t`** is now exit 7 and writes nothing: a `.7z` name needs `-t7z`.
  Before, it wrote a ZIP named `x.7z`.
- **`pakko t` on a tar-family, 7z or RAR archive** tests it: exit 0 for 7z, tar.bz2, and tar.xz
  or tar.zst written with a check (as tar.exe writes them); exit 1 with the warning "Only the
  archive's structure was checked" for tar, tar.gz, tar.lzma, RAR and an xz or zst stream without
  a check; exit 2 for a damaged one. Before, all of them were exit 1 with "no test
  capability". Scripts that read the exit code of `t` should expect this.
- The Explorer submenu lists the formats as zip, 7z, tar, as the App does.
- **T-F386** - with Arabic, Hebrew or Urdu the App's window and dialogs are laid out right to
  left, as the Explorer operation window already was.
- **T-F388** - under the `AllowedFormats`, `BlockedFormats` or `DisableTarExtraction` policy the New
  archive card lists only the formats that may be created.
- **T-F384** - the App's two lists have names for screen readers.
- **T-F377** - `pakko.exe` declares per-monitor DPI awareness, the one finding of the Windows App
  Certification Kit for v1.8.0.
- Built with the .NET 10.0.13 runtime (SDK 10.0.402).

### Known issues

- Those of v1.8.0 still apply.

---

## v1.8.0 — 2026-10-10

Pakko can write PAR2 recovery data next to an archive it creates, and check or repair an archive
from such data. It is for archives kept on flash drives or optical media or carried offline, where
bad sectors or a copy cut short are the usual damage.

### Added

- **T-F275** - recovery data (PAR2), in three parts:
  - **Create.** The App's New archive card has "Add recovery data (PAR2)" with 5, 10 or 20 %
    (default 5); `pakko a -rr[N]` takes 1 to 100. Standard PAR 2.0 files (`name.zip.par2` and one
    volume file) are written next to the archive, for every format Pakko creates. They are
    computed over the finished archive's bytes; for an encrypted ZIP that is the ciphertext, so a
    repair needs no password.
  - **Verify.** `pakko t` reports the set's state with the archive's own test. Explorer has
    "Verify with PAR2" on a `.par2` file and on an archive with PAR2 files next to it. The App's
    Archive Browser says when PAR2 files are found and shows the set's verdict after Test; a
    tar-family archive with a set is tested by it, an archive that does not list stays open when
    it has PAR2 files, and opening a `.par2` file opens the archive it protects.
  - **Repair.** `pakko r <archive|.par2> [-o<dir>]`, Explorer's "Repair with PAR2" and the App's
    Repair button write a repaired copy, `name.repaired.zip`, next to the archive, or in another
    folder when that one cannot be written to. The original is only read, and the copy is kept
    only after its hashes match the set.
  - par2cmdline, par2cmdline-turbo and MultiPar verify and repair with Pakko's sets, and Pakko
    reads any standard PAR 2.0 set that protects one file. The Reed-Solomon code is Pakko's own;
    no dependency was added.
  - Group Policy `DisableRecoveryData` turns creating, verifying and repairing off
    (`docs/POLICIES.md`).

### Changed

- **T-F275** - an archive rewritten without recovery data loses the PAR2 set an earlier run wrote
  for it, so that a good archive is not reported as damaged against an old set.

### Known issues

- A tar-family archive or an encrypted ZIP that another program rewrote next to an older PAR2 set
  reads as damaged, and Repair writes the older version as the `.repaired` copy. The rewritten
  archive is not touched. Delete the old PAR2 files after rewriting an archive with another tool.
- A PAR2 set that covers several files is not read, and data shifted by inserted or deleted bytes
  is not found: the check is by position.
- The ARM64 build was checked by CI on an ARM64 runner, not on an ARM64 device.

---

## v1.7.2 — 2026-10-09

Every Pakko program is now compiled ahead of time to native code: faster to start, a much smaller
download, and no .NET runtime inside the package. Archives made from a drive root are fixed, large
files are compressed on several cores, and Extract can leave the download mark off for one archive.

### Changed

- **T-F355** - the App, the Explorer commands, the operation window and `pakko` are Native AOT
  builds. Measured on x64: `pakko x` of a ZIP 133 -> 34 ms, Explorer "Extract here" ~170 -> 32 ms,
  App window ~590 -> ~430 ms; the MSIX shrinks from 63 to 15 MB and the CLI zip from 38 to 3 MB.
- **T-F363** - Windows App SDK 2.5.1 and the Windows SDK build tools 10.0.28000 in both WinUI
  programs.
- **T-F352, T-F357, T-F359** - creating a ZIP of a few large files uses several cores; a file that
  does not compress is copied once, not three times; on a hard disk the large files take turns
  instead of seeking against each other.
- **T-F358** - extracting many small files from a ZIP opens each file once instead of three times.
- **T-F347, T-F348, T-F350, T-F351, T-F356** - shorter start-up: the tar.exe check runs off the UI
  thread and only for a tar-family archive, and an Explorer command opens the operation window
  only when the operation is not over at once.

### Added

- **T-F360** - Extract has an "apply the download mark" checkbox for an archive that carries the
  mark, on by default; `pakko x -snz0` does the same. A Group Policy setting still wins.
- **T-F365** - each MSIX and CLI zip on the GitHub release comes with a CycloneDX SBOM and a build
  provenance attestation (`SECURITY.md` says how to verify them).

### Fixed

- **T-F344, T-F345** - a ZIP created from a drive root (`pakko a out.zip D:\`) has entry names
  Pakko and other tools can extract, and leaves out the drive's own system entries.
- **T-F285** - creating a tar archive from a `subst` drive root works.
- **T-F362** - a renamed archive of a compound extension is numbered before `.tar.gz`
  (`a (1).tar.gz`), not between `.tar` and `.gz`.
- **T-F314, T-F319, T-F324, T-F327, T-F341** - App: focus stays on the list after Enter opens a
  nested archive; an archive that fails to list keeps the folder you browsed from and says why in
  your language; hidden system folders at a drive root are not listed; the window background
  follows a theme change.
- **T-F339, T-F340** - operation window: the result text is read once by screen readers, and its
  colors follow a theme change.
- **T-F329** - byte sizes use the right plural form in languages where the unit changes with the
  number.

### Known issues

- The ARM64 build was checked by CI on an ARM64 runner, not on an ARM64 device.

---

## v1.7.1 — 2026-10-06

A data-integrity fix for password-protected ZIPs, and the command line says what it did: files it
kept, an archive that landed under another name, an encrypted 7z or RAR it cannot open.

### Fixed

- **T-F333** — a password-protected ZIP entry that decrypts to fewer bytes than its declared size
  is an error in Test and Extract. In v1.7.0 such a tampered or truncated entry tested as intact.
  The size and truncated-entry errors show in Ukrainian in Explorer and the App.
- **T-F316** — creating an archive inside the folder being archived (`pakko a out.zip .`) no
  longer reports an error about Pakko's own temporary file (ZIP) or packs it as an entry (tar).
- **T-F338** — `pakko a out.zip .` stores the folder under its own name (`proj/a.txt`), as 7-Zip
  does, not as `./a.txt`.
- **T-F322** — an encrypted 7z or RAR says that passwords are supported for ZIP archives only, in
  every language; `pakko` no longer suggests `-p` for it.
- **T-F335** — `pakko l` and the App's Modified column show an older entry of a tar, 7z or RAR
  archive as a date alone (`2020-02-03`): tar.exe gives no time for it, and midnight was shown.
- **T-F326** — a Group Policy or password refusal to create an archive names the archive, not the
  output folder.

### Changed behavior

- **T-F280** — extracting a ZIP whose local file headers disagree with its central directory
  warns: the files are extracted by the central directory, Explorer and the App show the warning,
  and `pakko x` prints `pakko: warning:` and exits **1** (was 0). Test already reported such an
  archive as an error.
- **T-F313** — `pakko x` of a ZIP over files that already exist names each file it kept, offers
  `-aoa`/`-aou` and exits **1**, as it already did for tar archives (was exit 0 and no output).
- **T-F325** — `pakko a` whose archive name was taken by another run during the write says where
  the archive landed (`pakko: warning: created 'name (1).zip': ...`) and exits **1** (was exit 0
  and no output).

### Tests

- **T-F337** — the encrypted ZIPs Pakko writes are checked byte by byte by a reader that shares no
  code with Pakko's own.

### Known issues

- **T-F326** — the corrected Group Policy refusal text was checked by tests only, not on a device
  with the policy set.

---

## v1.7.0 — 2026-10-05

`pakko` in the terminal right after a Store install (and through winget), extracted files keep
their dates, and a long list of fixes from the v1.6.0 device campaign: keyboard use of the App,
the command line's error messages, tar archives with Cyrillic names, and temporary files that a
sync client or a crash used to leave in the way. The translations were read through in all 36
non-English languages.

### New

- **T-F317** — `pakko` works in any terminal (cmd, PowerShell, Windows Terminal) as soon as Pakko
  is installed from the Microsoft Store: the package now carries the command-line program and a
  `pakko` command alias, sharing the app's .NET runtime (about 300 KB more). `pakko -v` names the
  installed package. The standalone command-line zip can also be installed with
  `winget install pakko-cli` (once the winget catalog accepts the package) — no manual PATH edit.
- **T-F298** — extracting a ZIP or tar-family archive restores every file's and folder's
  modified date from the archive, as 7-Zip does (NTFS or Unix time when the ZIP has one, else the
  DOS time). Earlier versions set the time of extraction.
- **T-F280** — Test reports a ZIP whose local headers disagree with its central directory (other
  programs may extract different names or data from such a file), as `7z t` does.
- **T-F307** — a tar, 7z or RAR extraction shows "Checking the archive's contents..." while Pakko lists it
  before extracting, instead of a progress bar that seems stuck at 0%.
- **T-F291** — Explorer's folder hash lists the entries it could not read.

### Changed behavior

- **T-F281** — compressing a whole drive names the archive after its letter (`D.zip`), not
  `archive.zip`.
- **T-F296 / T-F294 / T-F293** — `pakko` checks the meaning of its switches before it starts:
  `-ttar` with a `.zip` name, or a switch PowerShell split in two (`-ttar.gz` unquoted becomes
  `-ttar` `.gz`), is refused with the fix spelled out (exit 7); dot-free aliases such as `-ttgz`
  avoid the quoting. Hints are keyed on the cause, so a CRC failure no longer suggests `-aoa`.
- **T-F297** — an error that comes from Windows keeps its English text and code
  (`... (0x80070005)`) in every language, so it can be searched for; the Ukrainian interface adds
  a translation in front of it.
- **T-F301** — a password applied to the remaining archives that does not fit the next one says
  so, instead of reading as "no password given".

- **T-F330** — Explorer's menu and the operation window take the first language of your Windows
  language list that Pakko has, as the main window already did. Before, they followed the
  Windows display language, so a machine with an English display language and Ukrainian first
  in the list showed a Ukrainian app and an English menu. `pakko` stays English.
- **T-F323** — two messages give the count after a colon instead of before a noun ("Entries
  whose local header does not match the central directory: 1 (first: ...)", "More copies with
  this name were not extracted (2): ..."), so that every language can say them correctly. This
  changes `pakko`'s output in these two cases; a script that matches the old text needs
  updating.

### Fixed

- **T-F328 / T-F329** — about 600 translated strings corrected across the 36 non-English
  languages: ten that meant something else (Spanish and Greek said "one file" for "one
  archive"), and one word per action (extract, compress, test, scan) in the main window,
  Explorer's menu and the messages, where the three used to differ.
- **T-F299** — "Fastest" compression (the App's default, `pakko a -mx=1`) no longer makes
  already-compressed files about 5% larger: an entry that compression would grow is stored as is.
  This was a known issue of v1.6.0.
- **T-F310** — a gzip-compressed GNU tar with Cyrillic names in code page 866 lists and extracts
  with the right names.
- **T-F284** — extracting selected entries of a tar archive no longer treats names with `[`, `*`
  or `?` as patterns (`a[1].txt` used to extract `a1.txt`).
- **T-F312 / T-F263** — a temporary file left by a killed run, or held by Google Drive or a
  backup program, no longer makes the next archive creation fail; each run writes its own
  temporary file, and leftovers of dead runs are swept. Overwrite keeps the old archive until the
  new one is complete.
- **T-F286 / T-F309** — a crashed tar creation no longer leaves a link to your folder in `%TEMP%`;
  a refused or cancelled extraction leaves no empty destination folder behind.
- **T-F306** — extracting a mix of ZIP and tar-family archives in the App shows one progress bar
  across both.
- **T-F236** — removing a large folder from the App's list stops measuring its size at once.
- **T-F308 / T-F304** — the App works from the keyboard: Enter and Backspace in the archive view,
  Delete and Shift+F10 in the list, Tab through the footer in screen order, focus back on "About"
  after its dialog; two controls gained screen-reader names.
- **T-F220 / T-F303 / T-F302 / T-F282** — smaller App fixes: the conflict dialog shows both
  files' size and date and can cancel the whole operation; the sorted column shows its direction;
  speed and time left follow the interface language; files moved to the Recycle Bin leave the
  list; the option cards scroll instead of being cut off in a low window.
- **T-F295** — console polish: Ctrl+C prints its message on a clean line, the password prompt
  says the input is masked, the overwrite prompt shows both files' size and date.

### Known issues

- **T-F320** — a command run from the Store alias that creates a *new folder directly under*
  `%LOCALAPPDATA%` or `%APPDATA%` (e.g. `pakko x a.zip -o%LOCALAPPDATA%\New`) writes into the
  package's private copy of that folder, which other programs do not see. Existing folders,
  their subfolders, `%TEMP%` and every other location are not affected; the standalone zip is not
  affected.
- **T-F322** — for a password-protected 7z or RAR archive, `pakko` suggests `-p`, but Pakko cannot
  decrypt 7z or RAR archives at all (only ZIP).
- **T-F315** — Explorer's operation window sometimes shows all black until it is clicked.
- **T-F254** — the Explorer menu and Explorer's dialogs for a regional Windows language
  (e.g. German (Austria), Chinese (China)) are fixed in code and covered by tests, but were not
  checked on such a Windows; the main window was checked.
- **T-F330** — the language a user sets for Pakko alone in Windows 11 Settings is followed by the
  main window, but not by Explorer's menu or the operation window.

### Under the hood

- **T-F329** — a glossary of ten terms per language, checked by tests against every translated
  string.
- **T-F331 / T-F332** — the Microsoft Store listing text is kept in the repository
  (`docs/store-listing`, 37 languages) and checked by tests; the listing gains Croatian, Serbian
  (Latin), Slovenian, Urdu and Vietnamese.
- **T-F288** — the last two COM interfaces moved to source-generated COM (`GeneratedComInterface`).
- **T-F292 / T-F111 / T-F112** — the main window's mode diagram is redrawn and checked by tests,
  and the Archive Browser's "Up" decision moved into a tested class.

---

## v1.6.0 — 2026-09-30

A redesigned main window, a Pakko window for Explorer's commands, messages in all 37 languages, a
security fix for tar archive creation, and a move to .NET 10. Please update: the security issue
below affects every earlier version.

### Security — please read

- **T-F283** — creating a `.tar` archive (Explorer "Add to X.tar", the App's TAR format,
  `pakko a -ttar`) passed every selected name to tar.exe on its command line, and tar.exe runs
  outside the sandbox when it creates an archive. A file or folder whose name looked like a
  tar.exe option was read as one: a crafted name could change what tar.exe did, up to running
  another program as you. tar.exe now receives the names as a list on its standard input, where
  a name is only ever a name; extracting selected entries of a tar-family archive puts `--`
  before the entry names for the same reason. The fix also removes the limit on how many files
  one tar archive can be created from (**T-F273**: a large selection used to fail).
- **T-F237** — an archive entry nested deeper than 256 folders is now refused as an unsafe path
  (for ZIP that entry, for tar-family the whole archive, before tar.exe runs). A crafted archive
  with thousands of levels used to keep Pakko busy for minutes in a step that could not be
  cancelled, and deep names cost gigabytes of memory in the App's archive view (now linear in
  the name's length).

### New

- **T-F199** — the main window is redesigned: its own title bar, option cards, and a footer that
  holds the main action (**"Compress to ZIP"** / "Compress to TAR" — the button used to say
  "Archive"), the encryption password (the separate Encrypt dialog is gone), and the result of
  the last operation with "Show in folder" and "Details" (**T-F211**). Browsing an archive gets
  Test, Close archive (Esc), an encryption badge and lock icons on encrypted entries. The window
  fits smaller screens (**T-F224**); Extract is offered only when the list holds archives
  (**T-F212**).
- **T-F268 / T-F269** — Explorer's commands (extract, compress, test, scan, hash) show a Pakko
  window with progress, the conflict and password questions, and the result, instead of the old
  Windows progress dialog and message boxes; the old dialogs remain as a fallback. Cancel stops
  the whole selection, not only the current archive.
- **T-F209 / T-F254** — error and skip messages from the archive engine are shown in the App's
  and Explorer's language (37 languages; the command line stays English). Explorer's menu now
  follows Chinese (zh-CN) and regional variants of Windows' language instead of falling back to
  English.
- **T-F217** — Explorer's extract commands ask before extracting a suspected compression bomb
  (No is the default) instead of refusing with no way forward.
- **T-F214** — tar, 7z and RAR archives show each entry's modified date in the App and in
  `pakko l`.
- **T-F219** — the App's Hash button hashes the files in the list and can copy the result
  (SHA-256).
- **T-F200** — browsing a password-protected ZIP asks for the password once per archive, not
  for every previewed file.
- **T-F238** — `pakko -scc{UTF-8|WIN|DOS}` sets the character set of its output, so redirected
  output can keep every file name exactly (7-Zip's switch).
- **T-F221** — `pakko l` has an `Encrypted` column; `pakko` shows progress on a console and
  says what went wrong and how to go on (missing file, wrong password, existing files, empty
  input).

### Changed behavior

- **T-F206** — `pakko x` without `-o` extracts into the current directory, like `7z x` (it
  used to extract next to the archive).
- **T-F221** — `pakko a -t<type> name.ext` writes exactly the name given (7-Zip's rule); only a
  name with no extension gets one added. `pakko l`'s `Path` column moves from column 6 to 7,
  after the new `Encrypted` column, and **T-F214** prints `-` instead of `0` in the Compressed
  column for tar, 7z and RAR. Scripts that parse `pakko l` need updating.
- **T-F276** — Explorer's window title and two command-line messages say "compress" instead of
  "archiving" ("...are not followed during compression.", "Unknown error while compressing.").
- **T-F171** — a tar, 7z or RAR archive holding two entries with the same name used to extract
  only the last one, silently. Now the "if file exists" setting decides, as for ZIP: Rename keeps
  both (`f.txt` is the first, `f (1).txt` the last), Skip keeps the first, Overwrite the last, Ask
  asks; a third copy or later is reported, not extracted. Creating a tar from two folders with
  the same name stores the second as `x (1)`.
- **T-F250 / T-F261 / T-F262** — Group Policy now also applies to listing and browsing an
  archive and to Test and Scan, and Explorer's menu hides the commands a policy blocks.
- **T-F222** — a `pakko` build that is not a release reports `0.0.0-dev+<commit>` as its
  version.

### Fixed

- **T-F235** — a very large Explorer selection no longer makes Pakko's commands silently do
  nothing (the known limit in v1.5.0's notes).
- **T-F305** — a GNU-format tar with Cyrillic names in code page 866 was refused as a whole
  since v1.5.0; it lists and extracts again.
- **T-F279** — a cancelled ZIP Test no longer reports "no errors found"; **T-F274** — Explorer's
  Test no longer says "no errors detected" when nothing was tested.
- **T-F236** — one unreadable subfolder no longer aborts creating the whole archive.
- **T-F251 / T-F225** — folder hashes survive unreadable subfolders and junction loops, and the
  "data and names" checksum now matches 7-Zip's.
- **T-F247** — "Scan for threats" no longer fails on an archive that contains an empty file.
- **T-F201 / T-F252** — a second Pakko window opens offset from the first, and closing one window
  no longer deletes another window's preview files.
- **T-F253 / T-F255** — Explorer's conflict dialog opens in front and names the file in full;
  its password dialog no longer cuts passwords at 255 characters.
- **T-F216** — no "every entry was skipped" warning after you chose Skip yourself.
- **T-F244** — `pakko -si`/`-so` clean up their temporary files on Ctrl+C and after a crashed
  run.
- **T-F218** — the title bar's build time is the time the app was built (not installed); a Store
  build shows none.
- **T-F277 / T-F278 / T-F198** — smaller App fixes: a cancelled browse-mode Test says
  "Cancelled", adding a file already in the list says so, no English words left in Ukrainian and
  other localized lists and buttons.

### Known issues

- **T-F299** — at the "Fastest" level (the App's default, `pakko a -mx=1`), already-compressed
  files (photos, video, ZIPs) come out about 5% larger than the originals — a change in .NET 10's
  fastest compression. No data or compatibility risk; other levels are not affected. Choose
  another level for such files until this is fixed.
- **T-F298** — ZIP extraction sets each file's date to the time of extraction, not the date
  stored in the archive (every earlier version does the same).

### Under the hood

- **T-F270 / T-F271** — every project moved to .NET 10 LTS (.NET 8 support ends 2026-11-10);
  most of the slowdown it caused when compressing many small files is recovered, the rest is in
  the runtime and reported upstream (dotnet/runtime#134700).
- **T-F148 / T-F287** — every Windows API call uses source-generated marshalling
  (`LibraryImport`).
- **T-F240** — a dependency-free ZIP fuzzer, nightly Slow, ARM64 and AddressSanitizer runs,
  NuGet vulnerability audit and Dependabot.
- **T-F257 / T-F258 / T-F223** — security, convention and diagram documents re-checked against
  the code.

---

## v1.5.0 — 2026-09-26

Password-protected ZIP support (open, test, scan and create), three security fixes, and a large
correctness pass over extraction found by a full UI smoke test and an architecture review. Please
update: two of the security issues below affect every earlier version.

### Security — please read

- **T-F232** — the `pakko://` link scheme is removed. In earlier versions a web page, e-mail or
  document could use a crafted `pakko://` link to make Pakko open an arbitrary path, including a
  network (UNC) path on a remote host — which makes Windows send your NTLM credentials to that
  host. Browsers ask before opening such a link, but offer "always allow". Explorer's commands
  that open the Pakko window (Open, Extract…, Compress…) work exactly as before; they now reach
  the app through a hand-off only a program already on your computer can start. Updating removes
  the registration; nothing needs cleaning up. Known limit, still open (T-F235): a very large
  Explorer selection (tens of thousands of characters of paths) can still make a Pakko command
  do nothing.
- **T-F233 / T-F248** — opening a tar-family archive (.tar, .gz, .7z, .rar, ...) in earlier
  versions changed that file's permissions: it added an entry for Pakko's sandbox and replaced the
  permissions the file inherited from its folder — on a shared folder, other people could lose
  access to it. tar.exe now reads the archive only through a handle Pakko opens itself; your file
  is never touched. Nothing is repaired automatically:
  [Find-PakkoSandboxAce.ps1](https://github.com/pakkoapp-oss/pakko/blob/v1.5.0/scripts/Find-PakkoSandboxAce.ps1)
  lists affected files and
  [Repair-PakkoSandboxAce.ps1](https://github.com/pakkoapp-oss/pakko/blob/v1.5.0/scripts/Repair-PakkoSandboxAce.ps1)
  restores them (see
  [SECURITY.md](https://github.com/pakkoapp-oss/pakko/blob/v1.5.0/SECURITY.md#advisory-permissions-changed-by-earlier-versions-t-f233),
  "Advisory: Permissions Changed by Earlier Versions").
- **T-F266** — a file name with certain look-alike Unicode characters (for example U+FF02, a
  full-width quote) could be turned into real tar.exe options when creating a `.tar` archive.
  Every name passed to tar.exe must now convert exactly to the system's ANSI code page; any other
  name is refused before tar.exe runs, with a message pointing to ZIP (see "Changed behavior").
- **T-F185** — an archive name like `..\..\name` could write the new archive outside the chosen
  folder. The name is now used as a plain file name; as a side effect, the App's Archive Name box
  no longer creates a subfolder from `sub\name`.
- **T-F228 / T-F246 / T-F231** — a crafted ZIP entry could overwrite an existing file despite the
  chosen conflict option; corrupted ZIP entries (bad CRC-32 or size) were written and reported as
  success; decrypted entries were not capped at their declared size. All three now fail per entry,
  and the rest of the archive still extracts.

### New

- **T-F188 – T-F192** — password-protected ZIP archives (ZipCrypto and WinZip AES) now open,
  extract, test and list in the App, in Explorer and in `pakko` (`-p{password}`, or a masked
  prompt). **CLI change:** a bare `-p` on `x`/`t` used to be an error (exit code 7); it now asks
  for the password interactively.
- **T-F193** — create password-protected ZIP archives, WinZip AES-256 only: an "Encrypt" option in
  the App, `pakko a -p` / `-mem` on the command line.
- **T-F194** — "Scan for threats" now looks inside password-protected ZIP entries (it asks for the
  password); without one the result is "Inconclusive", never "Clean".
- **T-F160** — `pakko x` on an interactive console asks what to do when a file already exists,
  with 7-Zip's own prompt (`(Y)es / (N)o / (A)lways / (S)kip all / A(u)to rename all / (Q)uit?`).
  Scripted and redirected runs keep the silent Skip.
- **T-F207** — "Delete after operation" now moves sources to the Recycle Bin, and asks before
  deleting permanently anything the Recycle Bin can't take (network drives and similar).

### Changed behavior

- **T-F205** — Explorer's "Extract here" and `pakko x` keep an archive's single root folder
  instead of flattening it; "Extract to name\" removes the root folder only when it has the
  archive's own name (like NanaZip). The App's own Extract is unchanged.
- **T-F197** — empty folders inside ZIP and tar archives are now extracted.
- **T-F234** — ZIP archives made by older tools with non-UTF-8 names (for example Cyrillic in
  code page 866) now show correct names instead of garbled ones, using 7-Zip's rules; before,
  two such entries could silently overwrite each other.
- **T-F204 / T-F215** — tar-family names are decoded correctly, and a name the system code page
  can't represent gives a clear error instead of garbled text.
- **T-F266** — creating a tar-family archive now refuses files whose names the system's ANSI code
  page can't represent exactly (for example Chinese names or emoji when Windows' language for
  non-Unicode programs is Ukrainian). Use ZIP for such files; ZIP stores any name.
- tar.exe's sandbox now allows half of the computer's memory (1 – 4 GB) and at least 60 minutes of
  CPU time plus one minute per 10 MB of archive, so large modern archives (big 7z/xz/zstd
  dictionaries) no longer fail; when a limit does stop it, the message says which (**T-F239**).
- A tar-family archive that another program has open for writing is refused as "in use".

### Fixed

- **T-F229 / T-F265 / T-F245** — "Delete after operation" could delete an archive whose entries were
  partly skipped, the whole archive after "Extract Selected", or an archive whose tar extraction
  was cancelled. Now only fully processed sources are deleted, after the summary is shown.
- **T-F227** — ZIP extraction reused and then deleted an existing `<destination>_tmp` folder.
- **T-F230** — one unwritable ZIP entry no longer aborts the whole extraction with a misleading
  message.
- **T-F243 / T-F244** — ZIP reader hardening: a wrong ZipCrypto password that passed the quick
  check is now asked again; Cyrillic ZipCrypto passwords from other Windows tools work; reserved
  device names
  (`CON.a.b`, `NUL`, `CONIN$`) are refused in every part of a path; over-long names fail only
  their own entry.
- **T-F263** — tar extraction no longer leaves partial files behind when cancelled or when it
  fails.
- **T-F249** — RAR encryption checks read only a small header window, and a crafted archive can no
  longer make them loop forever.
- **T-F195 / T-F196** — tar archives made with `tar -C dir .` failed to extract and browse;
  concurrent tar operations could fail to set up the sandbox.
- **T-F170** — a destination file locked by another program no longer aborts the whole
  extraction.
- **T-F168** — creating a tar archive from two sources with the same file name now stores the
  second one under a new name, as ZIP creation already did, instead of two entries with one name.
- **T-F164** — the App's Hash dialog now uses the same hashing code as Explorer and the CLI.

### Under the hood

- **T-F166 – T-F170, T-F174 – T-F186** — a QA/AppSec test-coverage audit: real junctions, AES-256 fixtures, tar
  cancellation, COM entry points, sandbox concurrency, Group Policy fuzzing, an end-to-end EICAR
  test, MAX_PATH, format spoofing, Unicode-trick file names.
- **T-F172 / T-F173** — a developer/API documentation site
  (https://pakkoapp-oss.github.io/pakko/dev/) with complete XML documentation.
- **T-F187** — a daily "canary" CI build that warns about toolchain changes before they break a
  release.

---

## v1.4.12 — 2026-08-11

Localization follow-up to v1.4.11's new conflict dialog, plus a CI stability fix.

- **T-F163** — Explorer's "Extract Here"/"Extract to"/"Extract" summary dialogs (shown after a
  Skip, or after any error) were hardcoded English regardless of the active Windows UI language —
  found by a user running under Ukrainian right after using v1.4.11's new conflict dialog. Now
  localized across all 37 supported languages, matching every other native dialog in this app.
- **T-F162** — Fixed intermittent CI test failures in two archive-extraction progress-reporting
  tests, caused by a background-thread timing race under heavy CI load (not a real product bug).

---

## v1.4.11 — 2026-08-11

Extraction-conflict release — a new interactive conflict dialog for the Explorer extraction
commands, two wrapping-behavior corrections, a shared decision-table refactor, and a crash fix
found via real use of the new dialog on the same day it shipped.

- **T-F154** — extracting an archive created from a single file used to land it inside a
  same-named wrapper folder (`<Destination>\photo\photo.png`) instead of directly
  (`<Destination>\photo.png`) when using the App's default Extract button or Explorer's "Extract
  Here." Now matches a real archiver's behavior.
- **T-F156** — "extract to one flat folder" mode still wrapped a genuinely multi-root archive
  (several files, no common folder) in a subfolder, contradicting its own "no wrapper, ever"
  contract. Fixed to never wrap in this mode; the per-archive Explorer "Extract Here" mode still
  wraps, unchanged.
- **T-F157 / T-F158** — the destination-conflict and smart-foldering decisions that
  `ZipArchiveService` and `TarSandboxedService` used to hand-duplicate (and had to keep manually
  in sync across T-F154/T-F156 in a single day) are now two shared, tested decision tables
  (`ExtractionDestinationPlanner`, `DestinationConflictResolver`) — a pure refactor, no behavior
  change.
- **T-F155** — `Archiver.Shell`'s three Explorer extract commands now show a real interactive
  Overwrite/Rename/Skip + "apply to all" conflict dialog, matching the WinUI app's own dialog.
  Previously these commands resolved conflicts silently with no prompt at all.
- **T-F161** — found via real use of T-F155 the same day it shipped: extracting an archive with
  files plus a folder, choosing Rename + "apply to all" on a conflict, could crash with an
  "Access is denied" error on a temporary staging folder — files extracted, but the archive's own
  folder and the operation as a whole did not complete. Caused by a Windows filesystem behavior
  where a whole-folder move fails outright if any single file inside is briefly locked by another
  process (antivirus, cloud sync, Search Indexer); now falls back to moving files individually
  when that happens, and no longer leaves a stray temp folder behind on any other failure either.

---

## v1.4.10 — 2026-08-11

Bug-fix release — a real archive-creation defect found during a broad pre-Store-submission
smoke test.

- **T-F153** — a source path ending in a trailing directory separator (typed or tab-completed in
  a terminal — never produced by the GUI's own folder picker or drag-and-drop) silently corrupted
  archive creation two ways: entries were written without their real parent folder name, and the
  Explorer "Add to X.zip" one-click command (and the equivalent CLI switch) placed the new archive
  **inside the folder being archived** instead of next to it, naming it generically instead of
  after the real source. Both are now fixed at the source.

---

## v1.4.9 — 2026-08-10

Small follow-up to v1.4.8's antivirus scanning — raises the per-entry size limit and improves
progress feedback for large scans.

- **T-F151** — the "Scan for threats" size cap was raised from 64 MiB to 256 MiB per entry. An
  empirical spike compared AMSI's real disk-streaming mechanism (`IAmsiStream`) against the
  simpler, already-shipped buffer-based call against the actual registered antivirus provider —
  the streaming approach turned out to fail above ~16-20 MiB in practice, while the existing
  method scanned real content up to 256 MiB with no error, so the existing mechanism was kept and
  its limit raised instead. Scan progress now also shows the name of the specific file being
  scanned (not just the containing archive), since a single large entry's scan can now take
  several seconds.

---

## v1.4.8 — 2026-08-10

Security feature + code-quality release — AMSI-based threat scanning for archives, a large
SonarCloud triage/refactor pass, and mandatory static-analysis gating for every language in the
repo.

- **T-F146** — new "Scan for threats" action for archives (Explorer context menu + Archive
  Browser), via AMSI (`amsi.dll`) — works with whatever antivirus/EDR is registered on the
  machine, no elevation required. ZIP entries scan entirely in memory; tar-family archives reuse
  the existing AppContainer sandbox up through the quarantine stage only (no extraction to
  destination). Reports `Inconclusive` rather than a false "clean" when no AMSI provider is
  registered. Localized across all 37 locales. Two same-day follow-up fixes: the Scan button's
  enabled state wasn't being re-evaluated (stayed permanently disabled), and the button was moved
  next to About instead of crowding the Extract Selected/Extract All pair — it's a diagnostic
  action, not a primary one.
- **T-F147** — triaged the SonarCloud findings backlog (134 issues) down to 44 (42 deferred as
  their own task, 2 accepted TODOs) — every real cognitive-complexity hotspot was refactored,
  including `ZipArchiveService.ArchiveAsync` (was the single highest-complexity method in the
  whole report). Also fixed a temp-folder cleanup bug found the same week: a hidden per-operation
  chunk folder was regularly left behind, empty, after archiving, due to an unretried delete
  losing a transient file-lock race (antivirus/cloud-sync/Search Indexer) — now retries.
- **T-F149** — raised automated test coverage on new code to clear SonarCloud's Quality Gate
  (86.3%, comfortably above the 80% threshold) by excluding a handful of files that are
  structurally unreachable by the test runner (real Explorer-launching side effects, a spawned
  child process's own entry point) rather than writing tests that could only exercise a mock.
- **T-F150** — static analyzers and linters now run on every build, for every language in the
  repo (C#, C++, PowerShell), each gated to fail the build/CI on any new, undocumented finding.
  Found and fixed 2 real bugs along the way: two COM entry points in the shell extension were
  missing SAL annotations the Windows SDK declares for them, and a test helper was silently
  ignoring a COM initialization failure. Also fixed 4 PowerShell deploy/build scripts that were
  missing a UTF-8 byte-order mark, the same encoding-corruption risk class an earlier release
  (T-F84) had already been bitten by once.

---

## v1.4.7 — 2026-08-04

Feature + bug-fix release — real progress reporting for archive creation and extraction, plus a
live speed readout.

- **T-F129** — Pakko's Microsoft Store listing is now live
  (https://apps.microsoft.com/detail/9p5mw010d8pr) — certification passed and the listing was
  confirmed genuinely public via a real `winget install --source msstore`, followed by a
  functional smoke test (test/extract/archive, including `.7z`/`.rar` through the AppContainer
  sandbox) against that exact Store-installed package.
- **T-F140** — fixed archive-creation progress reporting for both ZIP and TAR, found from a real
  user report of a frozen-looking dialog on a large multi-folder source. ZIP's parallel
  compression pipeline was passing no progress at all into its temp-file path; TAR's percent was
  computed from the wrong (too-small) denominator. Both now report real, live bytes and the
  current filename during compression.
- **T-F141** — hardened `ParallelSingleArchiveWriter`'s chunk-temp-file handling: the writer
  thread's read-back of a finished chunk requested needless exclusive access, so a transient
  external file lock (antivirus, cloud-sync client, Search Indexer) could abort an entire archive
  operation instead of just one file. Narrowed to a shared read.
- **T-F142** — TAR extraction now reports real byte progress instead of always showing 0 bytes
  (`ITarService.ExtractAsync` gained the same `IProgress<ProgressReport>` contract ZIP already
  had), and both the app's status line and the Explorer right-click progress dialog now show a
  live compression/decompression speed readout, backed by a new shared, tested speed-sampling
  helper.

---

## v1.4.6 — 2026-08-01

Bug-fix release — restores full localization to the shipped MSIX. Affects `v1.4.5` (and likely
earlier CI-built releases) too: only English shipped despite 37 supported locales.

- **T-F139** — the MSIX packaging pipeline's default auto-resource-package split
  (`AppxBundleAutoResourcePackageQualifiers=Language|Scale|DXFeatureLevel`) tried to carve each
  locale's resources into its own resource-only package, then silently failed to actually produce
  them — the shipped package ended up with only `en-US`, even though every locale was correctly
  detected during the build. Confirmed on a truly clean build (not just CI) via
  `docs/DECISIONS.md`'s T-F139 entry. Fixed by dropping `Language` from the auto-split qualifier
  list, so all 37 locales are embedded directly in the single package again, matching the
  pre-regression shape. If you installed `v1.4.5` (or possibly earlier), update to this release to
  restore non-English UI.

---

## v1.4.5 — 2026-08-01

CI/tooling release — no user-facing app changes. Builds Pakko's first Microsoft Store submission
pipeline (T-F129).

- **T-F129** — added `build-store-msix` and `bundle-store-msix`, two new `workflow_dispatch`-only
  CI jobs that produce a single, correctly-identified multi-architecture (`x64`+`arm64`) MSIX
  bundle signed with Pakko's reserved Partner Center Publisher identity — distinct from the
  tester-facing `CN=Pakko Dev` cert used everywhere else. Fixed four real, previously-undiscovered
  MSIX/Partner Center packaging quirks along the way (Publisher gets silently rewritten to match
  the signing cert at build time; a `.msixbundle`'s own identity carries no architecture, so
  separate single-arch bundles collide; a re-signed bundle needs its cert trusted, not just
  present, for signature verification to read `Valid`; Partner Center's package-identity
  uniqueness check is scoped to the developer account and survives submission deletion). First
  real Partner Center upload of the resulting package succeeded 2026-08-01. See
  `docs/TASKS.md`'s T-F129 entry for the full trail.

---

## v1.4.4 — 2026-08-01

Security-hardening and CI/tooling release — no user-facing feature changes.

- **T-F135** — SonarCloud static analysis wired into CI (`build.yml`'s `test` job), with code
  coverage fed into the quality gate. Real analysis confirmed against the live SonarCloud
  dashboard, not just a green Actions run.
- **T-F136** — All 269 findings from SonarCloud's first scan individually triaged: real bugs
  fixed, false positives suppressed with a documented reason, genuine refactor-scale debt tracked
  as new follow-up tasks rather than silently dropped.
- **T-F137** — Local static-analysis tooling (SonarLint-equivalent analyzer config) added so the
  same rule set SonarCloud enforces in CI is visible during local development too.
- **T-F138** — Fixed the real defect behind SonarCloud's `S3869` findings: several
  `SafeHandle.DangerousGetHandle()` calls in the AppContainer sandbox's P/Invoke layer
  (`QuarantineAcl`, `SecurityCapabilitiesAttributeList`, `SandboxedProcessLauncher`) are now
  `SafeHandle`-typed parameters instead of raw handle extraction, closing a handle-recycling race
  window during sandboxed `tar.exe` launches. Confirmed via SonarCloud: `bugs: 0`,
  `reliability_rating: A`.
- Dependency hygiene: `CommunityToolkit.Mvvm` version synced between `Archiver.App` and
  `Archiver.App.Core`; `System.Net.Http`/`System.Text.RegularExpressions` pinned to patched
  versions in test projects.
- CI fixes: explicit workflow-level permissions on `build.yml`, cross-platform NuGet restore
  enabled, `global.json` SDK version corrected for `setup-dotnet`, Dependabot reverted to
  security-only updates.

---

## v1.4.3 — 2026-07-26

Point release adding a version flag to the CLI.

- **T-F134** — `pakko -v`/`--version` prints the CLI's own version and exits 0. A released
  `pakko.exe` now always reports the exact release tag it shipped under.

---

## v1.4.2 — 2026-07-25

Point release widening ZIP-format recognition to two more container-file families, plus
Microsoft Store submission preparation.

- **T-F131** — Explorer/file-association recognition of `.jar`/`.war`/`.ear` (Java) and `.apk`
  (Android) as ZIP-format archives, so the full Pakko context menu (Extract/Test/etc.) works on
  them directly.
- **T-F133** — Same recognition extended to `.asice`/`.asics` (ASiC-E/ASiC-S signed containers)
  and `.bdoc` (Estonia's ASiC-E profile), at a user's request.
- **T-F129** — Microsoft Store submission preparation: WACK (Windows App Certification Kit)
  fixes, vector-accurate brand assets regenerated from the canonical SVG source, and an
  `Package.appxmanifest` revision-segment fix required for submission. The Store listing itself
  is not live yet.
- **T-F130** — Fixed intermittent CI test failures in `Archiver.Core.IntegrationTests` caused by
  sandboxed tests racing each other under parallel execution.

---

## v1.4.1 — 2026-07-20

Point release covering Explorer hash commands and a `pakko.exe` CLI addition.

- **T-F128** — Explorer context-menu hash commands: CRC-32/SHA-256 submenu for files, folder
  DataSum/NamesSum, a progress-bar fix, a Size line, full 37-locale localization, and CRC-32
  performance work (intra-file parallel hashing).
- **T-F128/T-F09 follow-up** — `pakko.exe` gained an `h` (hash) command and `-si` zero-copy
  streaming support.

---
