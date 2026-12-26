# ARCHITECTURE.md — Architecture and Layer Contracts

> **Current as of v1.4/v1.5 (last synced 2026-07-18).** All signatures reflect actual implemented
> code, verified by reading it — see `CLAUDE.md`'s Documentation Map for when to update this file.

> **Generated API reference (T-F172/T-F173, 2026-08-13):** `Archiver.Core`'s and
> `Archiver.App.Core`'s public members are also documented at
> <https://pakkoapp-oss.github.io/pakko/dev/api/>, generated straight from their own XML `///`
> doc comments — CS1591 (missing doc comment) is a real enforced build gate now, so this can't
> silently drift the way a hand-maintained signature list can. This file's own content is
> unchanged and remains the narrative/DI-wiring reference; the generated site is a complement,
> not a replacement.

---

## Layer Diagram

```
┌─────────────────────────────────────┐  ┌──────────────────────────────────────┐
│           Archiver.App              │  │         Archiver.Shell               │
│           (WinUI 3, net11.0-win)    │  │  (net11.0-windows, WinExe, no WinUI) │
│                                     │  │                                      │
│  MainWindow.xaml / .cs              │  │  Program.cs (entry point)            │
│  ViewModels/MainViewModel.cs        │  │  ShellArgumentParser.cs              │
│  Services/ (Dialog, Log)            │  │  ShellCommands → IOperationUi        │
│                                     │  │  Win32OperationUi (native dialogs)   │
│  Strings/en-US/Resources.resw       │  │  AppLauncher: ActivateApplication    │
└──────────────┬──────────────────────┘  └───────────────┬──────────────────────┘
               │  project reference                       │  project reference
               └──────────────┬──────────────────────────┘
                               ▼
┌─────────────────────────────────────┐
│           Archiver.Core             │
│         (net11.0, no UI deps)       │
│                                     │
│  Interfaces/IArchiveService.cs      │
│  Services/ZipArchiveService.cs      │
│  Models/                            │
└──────────────┬──────────────────────┘
               │
               ▼
┌─────────────────────────────────────┐
│       Windows / .NET APIs           │
│  System.IO.Compression              │
│  System.Diagnostics.Process         │
└─────────────────────────────────────┘
```

**Shell UI (T-F268)** — every window an Explorer command shows goes through one internal
interface, `IOperationUi` (`Begin` → an `IOperationSession` per operation: progress + cancel, the
conflict/password prompts asked while it runs, and one `Complete(OperationMessage?)` result;
`ShowMessage` only for a failed open-in-Pakko hand-off). `ShellCommands` holds the commands and
never calls a dialog directly; `OperationMessages` builds the result text; `ShellServices` holds
the Core factories so tests use a ZIP-only router. Two implementations: `HelperOperationUi`
(the WinUI `Archiver.OperationUi` window over a pipe) and `Win32OperationUi`, its fallback.

**Progress UI** — `HelperOperationUi` starts the code-only WinUI exe `Archiver.OperationUi` and
drives it over a named pipe (`Archiver.OperationUi.Protocol`): progress, cancel, the conflict and
password prompts, the result. When that window cannot start, is not ready in time, or its pipe
ends without the user closing it, `Win32OperationUi` takes over: the Windows Shell's
`IProgressDialog` (`NativeProgressDialog.cs`, in-process), TaskDialog and MessageBoxW. Closing the
window is a cancel, never a failover.

**One shared window (T-F642)** — since v1.14.2 every Explorer command is a row of one
`Archiver.OperationUi.exe --serve`. `SharedWindowLauncher` (Shell) joins it over a named pipe named for the protocol
version, culture, integrity level, session and user (`SharedWindowName`), or starts it under a `Local\` mutex with no
inherited handle; both ends check the program on the other side (`GetNamedPipeServerProcessId`/`ClientProcessId`, then
`QueryFullProcessImageName`). `SharedWindowServer` accepts up to 64 rows, each with its own write queue, and answers
`Refused(Full|Closing)`; `OperationListModel` (OperationUi.Core) owns the rows, the close-all question, focus, the
taskbar's one indicator and `LeavingRows` (a row that ends clean stays put under the pointer, 3 s at most);
`SharedOperationWindow` only renders it. Refused, timed out or not ours: the Shell falls back to its own window over two
anonymous pipes (`--in/--out`), then to `Win32OperationUi`. An earlier helper, `Archiver.ProgressWindow`, was removed in
T-F65 when its activation via `Process.Start` proved unreliable; T-F268 brought the design back
with the fallback (`DECISIONS.md`).

**Archiver.Package** — created and deleted during v1.2 development. The `.wapproj` approach
was abandoned due to PRI resource conflicts when packaging multiple WinUI 3 apps in one
package. Satellite EXE packaging is solved instead via `Content Include` items in
`Archiver.App.csproj` conditioned on `GenerateAppxPackageOnBuild=true`.

**Rule:** `Archiver.Core` must have **zero** references to WinUI, Microsoft.UI,
Windows.ApplicationModel.Resources, or any UI assembly.

---

## Single Owners

One class owns each job below. **Before writing a check, a walk, a temp name, a path rule or an
error rule, find its row: extend that owner, or call it. Never add the same logic at a call site.**
A new owner gets a row here and a guard test in the same change.

The "Builds on" column is the BCL or Win32 primitive the owner wraps. Reach for the primitive first;
an owner exists only for what the primitive lacks, and that is the reason the column gives. "Known
bypasses" is code that does an owner's job itself; it is listed in T-F511 and goes away there.

| Job | Owner | Builds on, and what it adds | Guard test | Known bypasses (T-F511) |
|---|---|---|---|---|
| Walk a user's folder tree | `IO/DirectoryWalker` | `DirectoryInfo.EnumerateFileSystemInfos`, one level at a time. Adds a deterministic order, an explicit stack, an unreadable folder as an entry (`EnumerationOptions` only throws or silently skips), links never entered, a drive root's OS entries left out, the filter's `LeftOut`, `TrimmedName` (T-F509), and `DeviceName` (T-F559: a plain path Windows opens as a device, never opened, in a spelled walk too; `InputPaths.EntryNamesADevice`). Every consumer handles every `WalkEntryKind`, in a switch with no default (T-F572). Public since T-F511 PR 3, for the CLI; a root `InputPaths.Problem` refuses walks nothing. T-F645: the operation's token, looked at before each entry; every walk passes it but four outside an operation, listed with why in `DirectoryWalkerOwnerTests`. T-F531: `Walk(..., spelledBelow: true)` enters such a name by its `\\?\` path (ZIP, `SourceTree`, `-stl`, folder totals, the CLI's mask search); `RelativePath` names a walk's entry (`Path.GetRelativePath` would trim it). | `DirectoryWalkerOwnerTests` (every folder listing outside it, and every other `GetRelativePath`, is listed with why); `WalkKindOwnerTests` (T-F572: a switch over the kinds names each, a kind named elsewhere is listed) | none (PR 3: the CLI's wildcard search and archive-name search walk through it; the archive being written is judged by `PathIdentity`) |
| A path given to a public Core operation | `Services/InputPaths` (`Problem`, `ArchiveProblem`, `NameTrimmed`, `OwnNameTrimmed`; `NameTrimmed` public, asked by the CLI before it makes a source's full path, T-F512; `Literal`, the `\\?\` form of a full path, the only place Core builds it, T-F547, `DirectoryWalkerOwnerTests`; T-F531: `SpelledProblem`, where a trimmed name written as `\\?\` is no problem, asked by ZIP's entry and the walks it reads; `SamePlainPath`, which drops `\\?\` only where the plain path names the same file - the CLI's `-sdel` and mask search call it, no copy of the strip outside it but `DirectoryJunction`'s UNC form, T-F557; `AnyPartTrimmedAsLast`, any part as extracting trims it, for `SourceTree`; T-F558: `NamesADevice`, a path Windows opens as a device, which `Problem` refuses as not found and `DestinationFolder.IsDevice` asks; T-F556: `Listed`, a path from a listing (Explorer's selection, a drop, a picker) as spelled, asked by the Shell's archive command and the App's `PendingPaths`, never by the CLI; `PlainParent`, the folder it lies in, plain where that names it) | `Path.GetFullPath` as the oracle: whether a path parses, and whether Windows changes a part of it (T-F406, T-F509). | `CoreNeverThrowsContractTests` (completeness, and the `Hostile` kind "a trimmed name" with its twin oracle); the path matrix (T-F512); `InputPathsOwnerTests` (a `TrimEnd` of dots or spaces outside it and `EntryDiskName` is listed with why; T-F557: every `\\?\` strip outside it) | none (T-F511's trace: `ArchiveFormatDetector.Detect` asks it; the App's delete asks `NameTrimmed` of a source's final path, T-F519) |
| Say whether Pause stops the work a report describes (T-F578) | `IO/PausableProgress` (`ProgressReport.CanPause`, set only while transferring, only by `ZipArchiveService` for a run whose options carry a `PauseGate`, and T-F579 by `DotNetTarReader`'s extraction and (T-F583) Test, T-F658 by `HelperReader`'s extraction (`InPlaceWrites`: nobody reads the pipe, so the helper waits), and by `TarSandboxedService.CompressFromFeedAsync`, the feed the helper's and .NET's writers share, and (T-F633) by `BareGzipEngine`; the relays that rebuild a report, `ExtractionRouter`'s slice and `RecoveryProgressSplit`, copy it) | `IProgress<T>`. Adds the one place a report may say Pause works, so tar.exe, the archive helper's Test and the PAR2 step never offer a Pause that stops nothing; a copy that pauses is `IO/PausableCopy` (`Stream.CopyToAsync` when there is no gate); T-F600: its `CopyBlocksAsync` is the one block-copy loop (read, `CopyHooks.Inspect`, write, `OnCopied`, the gate; never past a limit), used by `FixedLengthSource` and `ZipEntryWriter`'s Stored copies (T-F299's fallback); the helper's feed keeps its own (its pipe may refuse a write), guarded by `PausableCopyOwnerTests`. | `ZipArchiveServicePauseTests`, `ExtractionRouterTests.ExtractAsync_MixedSelection_KeepsEachEnginesCanPause`, `RecoveryProgressSplitTests`, `DotNetTarReaderTests.Test_PausedMidEntry_...` | none |
| Progress, pause and cancel inside a long read (T-F636) | `IO/WorkMeter` (`Read` in a synchronous loop: the token, the gate, the bytes; `Count` in an asynchronous one, which awaits the gate itself; `Checkpoint` for an item without data; `Report` only counts, where an exception would be lost or leave work half done: the commit into the user's folder, a process's output). `WorkStep.Of` makes a percent of the bytes; `IO/ArchiveRunMeter` is it over several archives. The relays (`RecoveryProgressSplit`, `ArchiveTestRun`, `OffsetProgress`, `IndexedCatalog`) rescale another's reports and have no clock. | `Stopwatch`, `PauseGate`. Adds one report in 100 ms and one at the end of a part (`Finish`), one at a time, never backwards within one meter, from any number of threads. | `WorkMeterOwnerTests` (every other clock in Core, with why); `WorkMeterTests`, `LongReadProgressTests`, `CancelDuringWorkTests` | Reports of their own, with no clock: `RecoveryService.Climb` (a changed percent), `tar.exe`'s list of names and the look at its output folder. One archive per item has a meter per source, so the total may step back between them |
| Create the destination folder | `Services/DestinationFolder` (`TryCreate`, `ReservedArchiveName`, `IsDevice`) | `Directory.CreateDirectory`. Adds the refusal of a device (T-F475) or a trimmed name (T-F509), and Core's own error text. | `DestinationFolderOwnerTests` (every other `CreateDirectory` in `src`, with why); `CoreNeverThrowsContractTests`; the path matrix on disk (T-F512) | - |
| The sources of a creation | `Services/SourcePathNormalizer` (the form), `TrimmedSourceNames` (refusals: a name Windows trims, T-F509, and T-F584 a name in the archive holding half a surrogate pair, `InputPaths.HoldsHalfCharacter`, also asked by `ZipEntryWriter.NameProblem` for every ZIP entry, by the helper's and .NET's feed and by tar.exe's walk), `SourceEntryNames` (entry names), `SourceKey` (public: the key App and CLI match a source by against Core's report and their snapshot; none for a name Windows trims, T-F511, unless written as `\\?\`, T-F531) | `Path.GetFullPath`, `Path.TrimEndingDirectorySeparator` | `SourcePathNormalizerTests`; the path matrix's `SourceKey_OfTheSpellingGiven_IsTheKeyOfWhatCoreReports`; `LoneSurrogateNameTests` (every engine) | - |
| What "delete the sources afterwards" works from | `IO/SourceTree` (T-F531: walks as ZIP does; `SourceListing.TrimmedNames` names the source and each name below it Windows trims, by `\\?\`, and a frontend never deletes such a source: the App's `HoldsTrimmedName`, the CLI's `CliDeleteOutcome.TrimmedNames`) | `DirectoryWalker` | `SourceTreeTrimmedNameTests` | - |
| Whether two paths are one file, and where a path leads | `IO/PathIdentity` (`Resolve`; `FinalPathOfItself`, a link opened as the link, which "Delete after" deletes, T-F511) | `GetFileInformationByHandleEx` (file ID) and `GetFinalPathNameByHandle`: the BCL has no file identity, and `ResolveLinkTarget` resolves no SUBST drive or `\\?\` spelling. A plain path Windows trims ("`a.txt `") opens nothing: it would answer for its twin (T-F510, `PathIdentityTrimmedNameTests`); its `\\?\` spelling answers for the name, and its final path keeps `\\?\` (T-F531, `InputPaths.SamePlainPath`) | `PathIdentityOwnerTests` (every other resolver in `src`, with why) | string compares in `CLI/CliArchiveSources` and `CLI/CliCreatedName`; `CLI/CliSourceDeleter.RealPath` stays, listed: it answers for a path that does not exist (T-F511 PR 4) |
| The folder of Pakko's own files (T-F654) | `IO/ProgramFolder` (`Own`) | `AppContext.BaseDirectory`, which for a symbolic link to the exe is the link's folder. Adds `PathIdentity.Resolve` for an exe that is a link, so the helper is looked for beside the real exe and nothing beside the link is run | `ProgramFolderTests` (lists the packaged programs, whose exe is never a link), `CliLinkedExeSubprocessTests` | - |
| Pakko's temp names and their sweep | `IO/TempOwner` | `Path.GetTempPath`. `Directory.CreateTempSubdirectory` does not carry the owner's PID, which the sweep of abandoned folders needs. | `TempOwnerOwnerTests` (T-F511 PR 2: every `Guid.NewGuid`, `GetTempPath`, `GetTempFileName`, `GetRandomFileName` and `CreateTempSubdirectory` outside it is listed with why). `TryRemove` and `SweepStaleInTemp` serve the CLI and the App. `NewPrivateFolder` and `CreatePrivate` (T-F659) make every folder in %TEMP% that holds the user's data, the sandbox's own aside: directly in %TEMP%, with a protected DACL (`QuarantineAcl.CreatePrivateFolder`), never under a folder of a fixed name. Every removal and sweep goes through `IO/HeldFolder` (T-F659): the folder held open, each entry opened by its name relative to that handle, never by path or through a link; on a share, where the server takes a path, only what has the file number the listing gave (`PathIdentity.FileNumberOf`). T-F527: in a quarantine an entry that refuses is given back to its owner (`QuarantineAcl.GiveBackIfOwned`, by handle) and removed again; the scope's quarantine goes through it | none (PR 2: the probe file, the verdict's temp file and the CLI's staging are named and swept by it; the App's preview and nested-archive folders go through it too, T-F659) |
| Where an operation's work folders go, and how they are made | `IO/WorkRoot` (T-F528) | `CreateDirectoryW` without a security descriptor, so a name already there fails (a link included), and `TempOwner`'s names and sweep. Adds one hidden root per operation (`.pakko-w-<tag>-<guid>`) in the nearest folder of the destination that exists, made on the first role; roles as new `<role>-<guid>` folders; removal through `TempOwner.TryRemove`; the sweep of older versions' `.pakko-x-`; `TakeParentEntries` after a rename into place (a folder: the root's DACL written to the folder alone, `TakeParentEntriesOfFolder`, T-F534). A creation's root (`ForArchiveNear`, through `ArchiveTempFile.WorkRootFor`; T-F656: and the root of an extraction's kept tar, `PrivateNear`: also private, except on a share, T-F659) turns NTFS compression off on itself (`NtfsCompression`, T-F596); an extraction's (`Near`) keeps the destination's. `PrivateInTemp` (T-F658): the root of the files the antivirus scan reads, with a protected DACL (`QuarantineAcl.CreatePrivateFolder`). The quarantine is not a role: it keeps its own protected root (`QuarantineLocation`) | `WorkRootTests`; `WorkRootOwnerTests` (every other `TempOwner.NewName`, with why: the quarantine, %TEMP% and LocalAppData files); `TempOwnerOwnerTests` and `DestinationFolderOwnerTests` list its calls | none (extraction staging, creation's temporary archive, exclusion list and 7z writer folder, and `x`/`e -si` are its roles; `TarCollisionStaging`'s junctions stay in %TEMP%, which FAT, exFAT and a share need) |
| A source's outcome (Completed, Partial, ...) | `Services/SourceOutcomeRules` | - | `SourceOutcomeTests`, `SharedArchiveSourceOutcomeTests`; `SourceOutcomeOwnerTests` (only it gives `Completed` or `Partial`) | none (T-F511 PR 5: `RecoveryDataWriter` asks `DowngradeAfterLaterError`) |
| User-visible message text | `Services/CoreMessages` (factories), `MessageTemplates` (English), `Archiver.Messages` resx | `ResourceManager` | `CoreMessageSourceGuardTests` | - |
| How much one tar.exe run may write (T-F561) | `Sandbox/TarSandboxScope.RunAsync` (`writeLimit`), `Sandbox/JobWriteLimit` | the run's Job Object (`WriteTransferCount`, `TerminateJobObject`). Adds the rule: the declared bytes of what the run extracts, less the stderr read, plus 1 MiB; past it the job is stopped and the run fails with `ContentLargerThanDeclared` | `JobWriteLimitTests`; `TarWriteLimitOwnerTests` (every `-x` run passes a limit; no `-x` outside the scope) | - |
| Testing a new archive before it is kept (T-F603) | `ArchiveTempFile.CommitAsync` runs the test it is given; `ArchiveCreationRouter` builds it (`ArchiveTestRun`, progress 0-66 % writing, 66-99 % `TestingArchive` in one-archive mode) | `ExtractionRouter.TestAsync`, the format told from the bytes, so a `.tmp` name tests as its archive | `ArchiveTestBeforeCommitTests` (a damaged archive through `AfterWrittenBeforeTest`: not kept, the old one stays, no PAR2 set); `ArchiveTestBeforeCommitIntegrationTests` (tar.gz, tar.xz, 7z damaged; tar warns) | none (every engine's commit takes `TestBeforeCommit`; bare `.gz` extraction's commit passes none) |
| What kind of error an exception is (T-F511 PR 6) | `Services/CoreMessages` (`IsDiskFull`, `IsSharingViolation`, `IsAlreadyExists`, `IsContentDamage`, `IsUncoded` (T-F574); the Windows code a message shows) | the exception's `HResult` as `HRESULT_FROM_WIN32`, asked of the exception itself | `CoreMessagesClassifierTests`; `ErrorClassificationOwnerTests` (no `.HResult` outside it, a decision on an exception's text only as listed, a catch of everything in Core says why or rethrows, every `ArgumentException` catch in Core listed with why) | none (PR 6: `ArchiveTempFile`, `RecoveryService`, `TarSandboxScope`, `ZipArchiveService` ask it) |
| What counts as a per-item failure; Windows error codes (`HResult`) | `Services/CoreMessages` for a decision by code (T-F574: `IsContentDamage`, `IsUncoded` beside `IsDiskFull`); a decision by type stays at its call site | `IOException` subtypes, the BCL's own primitive: a `catch ... when (ex is IOException or UnauthorizedAccessException)` repeats no rule. Sharing violation, disk full, "already exists" and content damage have no type, only an `HResult` or a code. | `ErrorClassificationOwnerTests` (no `Detail(ex).Code`/`FromException(ex).Code` decided outside it) | none for codes; the filters by type: `docs/DECISIONS.md`, "Batch 9 (v1.12.0)" |
| An archive entry's name on disk; one name Pakko writes (`SingleName`); the name a damaged entry is kept under (`Damaged`, T-F496) | `Services/EntryDiskName` | 7-Zip's `Correct_FsPath`/`Get_Correct_FsFile_Name`; the device list of `ArchiveEntrySecurity` (judges every part strictly: Pakko writes every part trimmed, as 7-Zip; `InputPaths` judges the user's path by what Windows opens, where a folder in the middle keeps its spaces - DECISIONS, T-F511 PR 5); T-F620: `ComposedTwins`, a composed name that repeats in a listing libarchive read, kept apart as `TrimmedTwins` by `TarSandboxedService.NameRegistry`; each reader names its own (`ReaderCatalog.ComposedTwins`, T-F622: tar.exe by its headers, `TarNames.FormTwins`). T-F622: `Composed`, the one form two names are compared in | its own tests; the path matrix (T-F512); `InputPathsOwnerTests` | - |
| Entry traversal and device names | `Services/ArchiveEntrySecurity` | - | its own tests | - |
| Default archive name, "name (1)", the folder an archive extracts into (`GetFolderName`) | `Services/ArchiveNaming` | `EntryDiskName.SingleName` for the folder. T-F573: a numbered name stays within `EntryDiskName.MaxNameLength` (255 units): the stem gives way first, then the end of the extension, never half of a surrogate pair | its own tests; the path matrix (T-F512) | - |
| Where an extracted file, folder or kept damaged file goes, for every engine (T-F570) | `Services/ExtractionNameRegistry` (`PlaceAsync`, `PlaceKept`, `ClaimFolder`, `ClaimParents`, `IsTaken`) | `ArchiveNaming.GetUniqueName`, and `ConflictResolver` for the user's answer. Adds what the run and the archive wrote, the names kept apart (T-F419, T-F420), -aot's rule (T-F411), and the kept file named after the archive's last entry. The commit replaces only a file decided as an overwrite (`ExtractionStaging.ReplaceOnCommit`); one that came since stays and the new one takes a free name, as a new archive does (T-F641). T-F655: a name claimed for a file that was never written (damage, a failed archive, a file the commit could not move) is given back when its archive ends (`NotWritten`, `EndArchive`), so the next archive of the run may use it; and right before the commit `ExtractionStaging.CommitStarts` asks that every file written is still in the staging folder, or reports it. Every engine claims its folder entries before it places a file; tar's readers only name them (`IQuarantinedEntries.FolderEntryPaths`, T-F575) | `ExtractionNameOwnerTests` (no other file picks a free name or claims a path; archive outputs and -aot's commit name listed with why; the sandbox readers create no folder) | none |
| A ZIP entry's encryption, and whether its two headers agree (T-F571) | `Zip/ZipCatalog` (`NamedZipEntry.Encrypted`, `IsPlain`, `HeadersDisagree`) over `Zip/Decryption/RawZipEntryLocator` | `ZipArchiveEntry.IsEncrypted` reads the central record only. Adds the local header's bits 0 and 6 and its method, compared as 7-Zip's `AreItemsEqual` does; an entry whose headers disagree is refused | `ZipEncryptionOwnerTests`; `ZipHeadersDisagreeTests` | none |
| Reading tar.exe's formats (list, extract, test, scan) | `Sandbox/ISandboxedArchiveReader` (`TarExeReader`, `HelperReader` over `TarSandboxScope`; T-F579: `DotNetTarReader` in process for tar, tar.gz and tar.zst, chosen first by `OpenAsync`, whose `inProcess` is a required parameter; T-F622: and for tar.xz, tar.bz2, tar.lzma, tar.lz and tar.Z over `Sandbox/HelperDecompression`, the stream the helper decompressed in its sandbox, where the gate gives a helper whose probe has raw and the codec's filter) | `SandboxedProcessLauncher` (AppContainer, Job Object); .NET's `TarReader`, `GZipStream`, `ZstandardStream`. T-F541/T-F542: each reader keeps one copy of each name (`TarCatalog`: names and sizes by index; the helper's and .NET's `CatalogEntry[]`), every step as indices, the quarantine walked, never listed. T-F579: the readers by index share their scan checks and quarantine in `Sandbox/IndexedCatalog` (`CatalogScanChecks`, `IndexedQuarantine`). T-F610: a Test passes `DotNetTarReader.TestPass` to `OpenAsync`, and .NET tests in its open's one pass (other readers ignore it); codec damage .NET finds is final. T-F614: a List passes `listing: true`, and .NET keeps its first pass's rows up to `DotNetTarReader.ListRowsKept` rows and `ListNameCharsKept` name characters (`Row` decides what a listing shows), never with a catalog or a Test . T-F655, T-F658: only tar.exe's files take the way through the quarantine (`ExtractAsync`, `QuarantineFiles.TakeOut`); .NET's reader and the helper's (`IWritesInPlace`, their shared passes in `InPlaceWrites`) give `SelectedFiles`, `TarSandboxedService` places them all, and `WriteSelectedAsync` hands over each file's data in one pass, written as a new file straight into the staging folder; their scans write by index into a `WorkRoot` folder no sandbox may open. What the helper sends comes through `Sandbox/HelperDataStream`, whose end is reached only when the run was whole | `SandboxedReaderOwnerTests`, `ExtractionPathTableTests`, `CatalogMemoryBudgetTests`, `ExtractionNameOwnerTests` (no reader creates a folder), `DotNetTarReaderTests.OnlyAListsOpen_KeepsRows` | - |
| Copy a whole file so that Cancel stops inside it (T-F634) | `IO/FileCopy.Copy` | `CopyFileExW`, the call `File.Copy` makes. Adds only the cancel flag and the `IOException`/`UnauthorizedAccessException` split | `FileCopyTests`, with a guard on `File.Copy(` in Core | none |
| What a Zstandard stream is held to (T-F579) | `Services/ZstdFrames` (`MaxWindowLog2`, `Decompressing`, `EndWithTheFile`) | `ZstandardStream` with `ZstandardDecompressionOptions`. Adds one window bound (2^27, libzstd's default) for every reader, and the check that the frames end with the file, which `ZstandardStream` does not make (bytes after the last frame pass silently, measured) | `BareZstdTests`, `DotNetTarFuzzTests` | none: `DotNetTarReader` and `BareGzip` decompress through it |
| A large buffer an operation frees itself (T-F630): chunk buffers of `ChunkedCompressionStream` and `ChunkBufferPool`, an entry over 1 MiB in the antivirus scan, `Par2SliceCombiner`'s slices | `IO/NativeBuffer` | `NativeMemory`, `MemoryManager<byte>`. Adds `ObjectDisposedException` on every use after the owner disposed it; no finalizer, so an owner must dispose, once nothing uses the memory. Guards: `NativeBufferTests`, `RepeatedOperationMemoryTests` |
| Write gzip or Zstandard in process (T-F579) | `IO/ChunkedCompressionStream` (`Create`, `ChunkBytes`, `CompleteAsync`; `CompressionThreads.ForChunks` sizes its window) | `GZipStream` with `ZLibCompressionOptions`, `ZstandardStream` with `ZstandardCompressionOptions`. Adds independent gzip members (4 MiB) and Zstandard frames (16 MiB, checksummed) cut at fixed offsets and compressed on the thread pool, written in order, at most a window in flight, into buffers the stream owns and reuses (T-F623); the bytes never depend on the thread count, the write sizes or a flush. T-F624: `CreateBzip2` takes an awaited compressor (bzip2 chunks of 16 MiB, `Sandbox/HelperBzip2Chunks`: one helper run a chunk, in one sandbox, a job of `CompressionThreads.Bzip2HelperRunBytes` each, the output read back within bzip2's bound); the stream owns the token its chunks run under and cancels it when disposed before it completes | `ChunkedCompressionOwnerTests` (no other file names a compressing codec), `ChunkedCompressionStreamTests` | none |
| Read a source at the length it had when opened (T-F357, T-F579) | `IO/FixedLengthSource` | `FileStream`. Adds the length fixed at the open, an `IOException` naming the file when it ends sooner or has a byte past that length, the pause gate and progress per 1 MiB chunk, and seekability only so that `TarWriter` takes the length from it instead of buffering the entry; its async read reads the synchronous handle synchronously and checks the cancellation before each read (T-F602) | `ChunkedCompressionOwnerTests` (no other file raises its error) | `Sandbox/HelperWriter` (the frame carries the size before the data) and `Zip/ZipEntryWriter` (a local header and its descriptor): both predate it |
| Creating tar, tar.gz, tar.zst and a bare .gz or .zst (T-F579; tar.zst everywhere since T-F625); a tar.bz2 and a bare .bz2 where the helper writes bzip2 (T-F624) | `Services/DotNetTarWriter` (`WriteAsync`, `SourceReading`); `TarSandboxedService.WriterForAsync` chooses it by `ArchiveFormatPolicy.DotNetWrites`, or for bzip2 by the trusted helper, `ChunkChoice` gives the codec and level | `TarWriter` (pax) over `ChunkedCompressionStream`. Adds Pakko's own feed (the helper's `FeedItems`), mode 0644/0755 and uid/gid 0 with no names, and `PaxHeaderNameStream`, which takes the process id out of each pax header's name | `DotNetTarCreationTests`, `PaxHeaderNameStreamTests`, `CliSubprocessTests.Archive_TheSameFilesTwice_AreTheSameBytes` | - |
| Creating tar.exe's formats through the archive helper (T-F576) | `Sandbox/HelperWriter` (`Choice`, `Writes`, `Arguments`, `CreateAsync`, the frame `Feed`, its S-frame mode for `Sandbox/SevenZipStreamWriter`, T-F616) over `TarSandboxScope.CreateForWriter`/`RunWriterAsync`/`SpoolIn`; `TarSandboxedService.WriterForAsync` decides the route, `ArchiveintGate.WriterAsync` trusts the writer once per process (`HelperWriterProbe`'s round trip); `Sandbox/HelperCapabilities.From` turns the probe into `TarCapabilities` where the helper reads (batch 4b) | `SandboxedProcessLauncher` (AppContainer, Job Object without a CPU limit, stdin streamed by `StdInWriter`, the archive as `StdErrFile`). Adds Pakko's own walk fed as frames (a drive root through `DriveRootEntries`, shared with tar.exe's path), each file opened before its header (T-F21) and failed when its length changed, the 7z spool redirected beside the destination | `SandboxedReaderOwnerTests` (only `HelperWriter` runs `RunWriterAsync`), `QuarantineFilesOwnerTests`, `TarHelperCreationTests` | - |
| Handing a listing to its caller (T-F540) | `Services/ListingCallback` (`RunAsync`, `CollectAsync`) | - | `CoreNeverThrowsContractTests` (the streamed rows), `CatalogMemoryBudgetTests` | - |
| Names tar.exe wrote in the quarantine, and the move out (T-F474: one handle checks and moves each file) | `Sandbox/QuarantineFiles` | literal `\\?\` paths | `QuarantineFilesOwnerTests` | - |
| How many entries an archive may have (T-F513), and how many characters its names together (T-F529) | `ArchiveLimits`; a ZIP is read only through `Zip/ZipCatalog` (T-F529), which counts each name it decodes | `ZipArchive` builds every entry it expects; adds a refusal before that, by the declared count and the records there, and the same limits on tar.exe's listing (`StdOutLimit`: lines, then bytes) and the helper's | `ZipReadOwnerTests`, `ArchiveLimitsTests`, `EntryLimitTests` | - |
| Where tar.exe's quarantine goes: next to the extraction's destination on another volume than `%TEMP%`, or `%TEMP%` (T-F524) | `Sandbox/QuarantineLocation` | `GetVolumeInformationByHandleW`, `GetFinalPathNameByHandleW` | `QuarantineLocationTests`, `QuarantineFilesOwnerTests` | - |
| This machine's code pages | `Text/SystemCodePages`, `MachinePages`, `TextBoundaries` | `GetACP`/`GetOEMCP`: `CultureInfo...TextInfo.ANSICodePage` is the user's locale, not the system page tar.exe uses | its own tests | - |
| Starting a system executable | `Services/ExplorerLauncher`, absolute paths (S4036) | `Process.Start` | - | - |
| Services for Shell and CLI | `Services/PakkoServices.Create` | - | `PolicyOwnershipTests` (Group Policy reaches every engine) | - |
| The memory one operation may take (T-F565, T-F618) | `Services/MemoryBudget` (`For`, `ThisMachine`; `Creation`, `CreationFor`, `Writer`, public `CreationLimit`, `PercentOfMemory`, `DefaultCreation`) | `GC.GetGCMemoryInfo().TotalAvailableMemoryBytes`. Adds the rules: reading's job limit is half of it, between 1 and 4 GiB; a creation takes `ArchiveOptions.MemoryLimitBytes`, by default 1 GiB, held to 512 MiB .. that budget, and its writer (the helper's job limit, its threads or tar.exe's) all but Pakko's 256 MiB (a 32-bit process's tar.exe at most 1 GiB, `CompressionThreads.Limit.BudgetFor`) | `CompressionThreadsTests` (the rules; nothing else reads the machine's memory, nor `ThisMachine` but reading) | - |
| How many workers a creation runs, and libarchive's option naming them (T-F565, T-F623) | `Services/CompressionThreads` (`For`, `ForChunks`, `ForZip`, `Option`, `Limit`) | libarchive's `xz:threads`/`zstd:threads`; `Environment.ProcessorCount`. Adds one equation for every writer (`Fit`): the cores, `-mmt`, and the most workers whose base, cost each and `Margin` fit the budget where they run - libarchive's threads in the helper's job (the codec's measured base, DECISIONS "T-F618"), .NET's chunks and ZIP's workers in Pakko's process (`MemoryBudget.PakkoShare` the base). PAR2's buffers are fixed (`Par2SliceCombiner.MostBufferBytes`) and come after the writer | `CompressionThreadsTests` (no `:threads=` outside it; no `ProcessorCount` in Core outside it but reading's, listed with why) | - |
| The number each level word means for a codec (T-F627) | `Services/CompressionLevels` (`Level`, `LevelCodec`) | - . Adds the rule: each word is the level the codec's own tool is known for (Fast 1; Normal gzip/ZIP 6, bzip2 9, xz/lzma/7z 6, zstd 3; Best the top, zstd 19); No compression 0, or 1 where the codec has nothing lower (bzip2, zstd). `CompressionFilter` (libarchive's filters), `SevenZipOptions`, `SevenZipStreamWriter`, `ChunkChoice` (.NET's chunks) and `DeflateEncoderPool.QualityOf` (ZIP) ask it; README's "Compression levels" is the same table | `CompressionLevelsTests` (every writer takes its level; no word mapped to a number, and no `compression-level=<digit>`, outside it) | none |
| CRC-32 | `IO/Crc32` | none: `System.IO.Hashing` is a NuGet package, not in the .NET 11 runtime, and Core takes no packages | - | - |
| Whether a ZIP file entry is stored before Deflate runs (T-F592) | `Services/Zip/ZipStorePredictor` (`ShouldStore`, `Probes`, `SampleCount`, `SampleOffset`) | `DeflateEncoder` at the archive's own level, `RandomAccess.Read` by offset. Adds samples from inside a file over `ParallelSingleArchiveWriter.InMemoryCompressByteThreshold`, each of which must keep 98 % of its size; at or under it the writers deflate the file whole and store what did not shrink (T-F299). Asked by the parallel writer's chunked deflate (T-F597) and its chunk-file path (encrypted entries), and `ZipArchive`'s `AddEntryFromFileAsync`; T-F600: `ShouldStore(ReadOnlyMemory<byte>, quality)`, the same rule over bytes in memory, by `IO/ChunkedCompressionStream.LevelFor` for each gzip or Zstandard chunk over the threshold (a chunk that does not compress is written at zlib level 0, or Zstandard level 1). Never at Best: `Probes` is false there and `LevelFor` keeps the codec's top level (the user, 2026-12-18). | `ZipStorePredictorOwnerTests` (every place in src that picks a file entry's method is listed, and the places above the threshold ask) | `ZipArchive` keeps a file at or under the threshold Deflate even when it grew (no fallback there) |

"none yet" in the guard column means the owner is held by discipline only; T-F509 showed that is
not enough. T-F511 adds them.

## Folder Structure

```
src/
├── Archiver.Core/              ← net11.0, zero UI deps, zero NuGet packages
│   ├── Interfaces/
│   │   ├── IArchiveService.cs
│   │   ├── IArchiveCreationRouter.cs   ← T-F105: routes ArchiveAsync by ArchiveContainerFormat
│   │   ├── IArchiveListingRouter.cs    ← T-F05: routes ListEntriesAsync by detected format
│   │   ├── IExtractionRouter.cs        ← T-F85: routes ExtractAsync/TestAsync by detected format
│   │   ├── IAntivirusScanService.cs    ← T-F146: AMSI-based threat scan, NOT an IArchiveService/
│   │   │                                  ITarService extension (see ARCHITECTURE.md's own section)
│   │   └── ITarService.cs
│   ├── Services/
│   │   ├── ZipArchiveService.cs
│   │   ├── TarSandboxedService.cs      ← T-F52: replaced TarProcessService outright, no fallback
│   │   ├── ArchiveCreationRouter.cs / ArchiveListingRouter.cs / ExtractionRouter.cs
│   │   ├── AntivirusScanService.cs     ← T-F146: dispatches per-archive to a ZIP in-memory scan or
│   │   │                                  a tar-family quarantine scan (see below)
│   │   ├── ArchiveFormatPolicy.cs      ← T-F146/T-F261: the one public classifier (zip/tar/refused +
│   │   │                                  Group Policy gate) for extract, test, list and scan
│   │   ├── PakkoServices.cs            ← T-F261: Core factory for Shell/CLI, one policy for everything
│   │   ├── ArchiveEntrySecurity.cs     ← ADS/reserved-name/reparse-point/bomb checks, shared
│   │   ├── EntryDiskName.cs            ← T-F420: public; how an entry name lands on disk (AsPakkoWrites,
│   │   │                                  AsTarExeWrites, SingleName, Renames, Trims, SameName, TrimmedTwins,
│   │   │                                  ShortNameAliasOfAnother, Damaged); ExtractionNameRegistry.cs (internal):
│   │   │                                  one extraction's claimed paths, twins and replaced archives
│   │   ├── DotNetTarWriter.cs / PaxHeaderNameStream.cs ← T-F579: tar, tar.gz, a bare .gz in process, no process id in a pax header
│   │   ├── ArchiveFormatDetector.cs    ← magic-byte sniffing, not extension-based (.lzma by name, T-F398)
│   │   ├── ArchiveNaming.cs            ← compound-extension-aware naming (T-F103)
│   │   ├── SourcePathNormalizer.cs     ← a creation source as entries are named from it: no trailing separator, "."/".."/relative resolved (T-F153, T-F338)
│   │   ├── SourceKey.cs                ← T-F511: public; the one key a frontend matches a source by (none for a name Windows trims)
│   │   ├── SourceEntryNames.cs         ← T-F414/T-F410: a source's name in the archive (SourceNameParts), EntryFilter's verdicts
│   │   ├── ConflictResolver.cs         ← T-F06: resolves ConflictBehavior.Ask
│   │   ├── EncryptionPasswordRule.cs   ← T-F193: public; which passwords a NEW encrypted ZIP accepts
│   │   │                                  (printable ASCII, <= 99) — shared by App/CLI prompts and
│   │   │                                  ZipArchiveService's own last-line check
│   │   ├── LaunchArguments.cs          ← T-F232: public; the one owner of the Shell -> App Launch-argument
│   │   │                                  format (--browse|--extract|--archive <base64 JSON>), both sides
│   │   ├── StickyCallback.cs           ← T-F160: public; widens an "apply to all/remaining" answer
│   │   │                                  across several Core calls for one user action (Shell's
│   │   │                                  per-archive loop, CLI's zip/tar router split) — replaced
│   │   │                                  Shell's StickyApplyToAllConflictResolver/StickyPasswordResolver
│   │   ├── ExtractionDestinationPlanner.cs ← T-F157: shared actualDest/StripRootPrefix decision,
│   │   │                                  was hand-kept-in-sync between ZipArchiveService and
│   │   │                                  TarSandboxedService (T-F118)
│   │   ├── ExtractionStaging.cs        ← T-F227/T-F263: a fresh staging folder, the "x" role of
│   │   │                                  the run's WorkRoot (T-F528), + the
│   │   │                                  T-F161/T-F170 commit (CommitInto); ZIP and tar
│   │   ├── RoughDuration.cs            ← T-F601: time left and time taken as people read them, in each window's DurationWords
│   │   ├── ArchiveTempFile.cs          ← T-F312: the temp file a new archive is written to
│   │   │                                  (a-<guid>.tmp in the run's hidden WorkRoot, T-F528) and
│   │   │                                  its commit, retried ~1.5 s while either file is held; ZIP
│   │   │                                  and tar. One archive per item makes one root per
│   │   │                                  destination folder for the run (T-F497)
│   │   ├── DestinationConflictResolver.cs ← T-F158: archive-creation-side analogue of T-F157 —
│   │   │                                  shared Skip/Overwrite/Rename decision for a candidate
│   │   │                                  archive destination path
│   │   ├── PreviewPolicy.cs            ← T-F97/T-F109: safe-preview allowlist
│   │   ├── TarVersionParser.cs
│   │   ├── FileHashService.cs          ← T-F128: single-file/multi-file/single-folder-recursive hashing
│   │   ├── Antivirus/                  ← T-F146: AMSI P/Invoke subsystem
│   │   │   ├── IAmsiScanner.cs / AmsiScanner.cs
│   │   │   └── AmsiProviderCheck.cs
│   │   ├── Sandbox/                    ← T-F52: AppContainer subsystem for tar.exe
│   │   │   ├── AppContainerProfile.cs / QuarantineAcl.cs / SandboxHandles.cs
│   │   │   ├── HelperWorkEstimate.cs ← T-F647: progress of the helper's multithreaded xz, from its processor time
│   │   │   ├── SandboxJobObject.cs / SandboxedProcessLauncher.cs / ProcessLaunchOptions.cs
│   │   │   ├── LaunchAttributeList.cs / TarCommandLineEncoding.cs
│   │   │   ├── QuarantineFiles.cs      ← T-F463: every disk call on a name tar.exe wrote (long-path prefix)
│   │   │   ├── ISandboxedArchiveReader.cs / TarExeReader.cs ← T-F470: the one reader handler, tar.exe backend
│   │   │   ├── HelperReader.cs / ArchiveHelperOutput.cs ← T-F470: the archive helper's backend, its output parser
│   │   │   ├── ArchiveintGate.cs / ArchiveintDecision.cs ← T-F470: the helper or tar.exe, decided once per process
│   │   │   ├── HelperWriter.cs / HelperWriterProbe.cs / HelperCapabilities.cs ← T-F576: creation by the helper, the gate's write round trip, capabilities from its probe
│   │   │   ├── HelperBzip2Chunks.cs ← T-F624: one helper run per bzip2 chunk of ChunkedCompressionStream; Applies: where it is used (the helper writes the format and raw bzip2)
│   │   │   ├── SevenZipStreamWriter.cs / XzLzma2Reader.cs ← T-F616: a 7z around the helper's multithreaded xz, its LZMA2 blocks checked and copied
│   │   │   └── TarSandboxScope.cs / TarSignatureVerifier.cs
│   │   └── Zip/                        ← T-F35: parallel SingleArchive compression pipeline
│   │       ├── WorkItemEnumerator.cs / FileWorkItem.cs / WorkResult.cs
│   │       ├── ParallelSingleArchiveWriter.cs
│   │       ├── ZipEntryWriter.cs / ZipEntryCompressor.cs / DeflateEncoderPool.cs / DosDateTime.cs
│   │       ├── ChunkBufferPool.cs       ← T-F597: the 4 MiB input and output buffers of chunked deflate, freed with the run (T-F630)
│   │       ├── ZipCatalog.cs            ← T-F529: the one ZIP read path (list/test/extract/scan) — the
│   │       │                                  central directory walked as a stream, .NET's ZipArchive given
│   │       │                                  one batch at a time; NamedZipEntry (T-F234's decoded name and
│   │       │                                  collision flag)
│   │       ├── CentralDirectoryOverlayStream.cs ← T-F529: the file plus one batch's records and an end record
│   │       ├── ZipEntryNameDecoder.cs   ← T-F234: 7-Zip's name rule (bit 11 / 0x7075 / host OS)
│   │       ├── ZipNameCodePages.cs      ← T-F234: OEM/ANSI pages for legacy names, from TextBoundaries
│   │       └── Decryption/              ← T-F188/T-F189: RawZipEntryLocator (central directory +
│   │                                          local headers), EncryptedZipEntryReader, ZipCrypto, WinZip AES
│   ├── Recovery/                   ← T-F275: the PAR 2.0 engine, internal — GF(2^16), packets,
│   │                                  a bounded reader, create/verify/repair; RecoveryDataWriter
│   │                                  (the router's PAR2 step), RecoveryProgressSplit, and
│   │                                  RecoveryTestStep (the test's PAR2 check, T-F275 step 3)
│   ├── Text/                       ← T-F467: the one encoding provider
│   │   ├── TextBoundaries.cs       ← public; a named handler per text boundary (tar.exe's output,
│   │   │                                  command line, messages, raw header names; ZIP legacy names;
│   │   │                                  the CLI console; PAR2 names; the launch payload)
│   │   ├── TextBoundary.cs         ← public; a handler's page, Strict and Lenient
│   │   ├── MachinePages.cs         ← ACP, OEMCP and the UCRT locale name, one snapshot
│   │   └── SystemCodePages.cs      ← T-F441: internal; the only code that asks Windows for a
│   │                                      page or the locale name, read only by the provider;
│   │                                      TextBoundaryOwnersTests keeps it so
│   ├── IO/
│   │   ├── NativeBuffer.cs          ← T-F630: a large buffer its owner frees, not the garbage collector
│   │   ├── ChunkedCompressionStream.cs ← T-F579: gzip members and zstd frames on several threads, same bytes on any count
│   │   ├── FixedLengthSource.cs        ← T-F579: a source read at the length it had when opened
│   │   ├── SevenZipHeaderWriter.cs / SevenZipEntrySpool.cs ← T-F616: a 7z's headers as libarchive stores them, its entries in a file
│   │   ├── TempOwner.cs                ← T-F263/T-F312: public; the one owner of temp names —
│   │   │                                  tag m<machine>-<pid>-<start ticks>, the sweep of entries
│   │   │                                  dead runs left (by process here, by age next to a
│   │   │                                  destination for anything not provably this machine's)
│   │   ├── HeldFolder.cs               ← T-F659: internal; TempOwner's removal and listing through an open folder's handle
│   │   ├── WorkRoot.cs                 ← T-F528: internal; one hidden root per operation next
│   │   │                                  to its destination, a new folder per role
│   │   ├── NtfsCompression.cs          ← T-F596: turns NTFS compression off on a creation's work
│   │   │                                  root, best-effort
│   │   ├── ProgramFolder.cs            ← T-F654: internal; the folder of Pakko's own files, links followed
│   │   ├── PathIdentity.cs             ← T-F419/T-F420: public; a path's final path and file identity
│   │   │                                  (volume serial + file ID) by handle - -sdel's refusal and
│   │   │                                  "Delete after"'s containment rule ask it
│   │   ├── SourceTree.cs               ← T-F420: public; SourceTree.List -> SourceListing (files with
│   │   │                                  stamps, folders, links, unreadable) over DirectoryWalker -
│   │   │                                  the CLI's -sdel snapshot and the App's SourceSnapshot
│   │   ├── FolderTotals.cs             ← T-F236: public; a folder's bytes and file count over
│   │   │                                  DirectoryWalker, cancellable — the App's pending list and
│   │   │                                  ZipArchiveService's totals both use it
│   │   ├── Crc32.cs                    ← public (T-F110); slice-by-8 (T-F128 follow-up, was
│   │   │                                  byte-at-a-time — real ~9x perf gap vs. 7-Zip found via
│   │   │                                  HashPerformanceTests), reused by pending-list CRC too.
│   │   │                                  Combine() (zlib crc32_combine reimplementation) lets
│   │   │                                  FileHashService hash one large file's chunks in
│   │   │                                  parallel then fold results back together in order
│   │   ├── VerifyingReadStream.cs      ← T-F246/T-F231: CRC-32 at end of stream + declared-size
│   │   │                                  cap for every extracted ZIP entry, plain or decrypted
│   │   ├── FileCopy.cs                 ← T-F634: File.Copy that Cancel stops inside a file
│   │   ├── PassProgress.cs             ← T-F634: the callback of a read that gives nothing out yet (AES pass 1, a bare gzip)
│   │   ├── ProgressStream.cs           ← T-F16: a stream that tells a WorkMeter each buffer
│   │   ├── AggregateProgressStream.cs  ← T-F128 follow-up: ProgressStream for many files hashed at
│   │   │                                  once, on their folder's one WorkMeter; read-only
│   │   ├── WorkDone.cs / ChunkProgress.cs ← T-F647: bytes done of input taken in before it is worked on; a chunked stream's share compressed
│   │   ├── WorkMeter.cs                ← T-F636: progress, pause and cancel inside a long read
│   │   ├── ArchiveRunMeter.cs          ← T-F636: a WorkMeter for a run over several archives
│   │   └── HashDigestAccumulator.cs    ← T-F128: NanaZip-compatible folder DataSum/NamesSum combine
│   └── Models/
│       ├── ArchiveOptions.cs / ExtractOptions.cs / ArchiveResult.cs
│       ├── ArchiveError.cs / SkippedFile.cs / ProgressReport.cs / ProgressPhase.cs / PauseGate.cs (T-F578)
│       ├── OperationPause.cs           ← T-F578: Pause offered only while the last report CanPause;
│       │                                  the App's busy buttons and Shell's Explorer window share it
│       ├── MessageCode.cs / CoreText.cs   ← T-F209: every user-visible Core message as a code + arguments
│       ├── OperationOutcome.cs             ← T-F260: what a whole operation achieved
│       ├── ArchiveFormat.cs / ArchiveContainerFormat.cs   ← detection vs. creation enums
│       ├── ArchiveEntryInfo.cs / ArchiveListResult.cs     ← T-F05: browse-mode listing
│       ├── EntryEncryption.cs                             ← T-F199: per-entry encryption marker
│       ├── ConflictInfo.cs / ConflictDecision.cs          ← T-F06; incoming size/time T-F268
│       ├── CompressionBombWarning.cs                      ← T-F94
│       ├── HashAlgorithmKind.cs                           ← T-F128: Crc32 | Sha256
│       ├── ThreatScanResult.cs / AntivirusScanOptions.cs   ← T-F146
│       └── TarCapabilities.cs
│
├── Archiver.App/               ← WinUI 3 main app; packages all satellite EXEs via MSIX
│   ├── MainWindow.xaml / .cs
│   ├── App.xaml.cs             ← ConfigureServices (DI), OnLaunched/OnActivated (T-F83/T-F100)
│   ├── TrayProgressRenderer.cs ← T-F432: the run's bar drawn on the tray icon (Win32 HICONs)
│   ├── TaskbarButton.cs        ← T-F432: linked from Archiver.OperationUi; ITaskbarList3 per window
│   ├── ViewModels/
│   │   └── MainViewModel.cs
│   ├── Services/
│   │   ├── IDialogService.cs / DialogService.cs
│   │   └── ILogService.cs / LogService.cs
│   ├── Converters/
│   │   └── BoolToVisibilityConverter.cs
│   └── Strings/                ← 37 locales (T-F91), en-US is the fallback
│       └── en-US/Resources.resw
│
├── Archiver.Messages/          ← net11.0 -> Core (T-F209): renders Core's MessageCode texts in 37
│                                  locales (MessageText, UiCulture, Resources/CoreMessages*.resx)
│
├── Archiver.App.Core/          ← net11.0, WinUI-free helpers for Archiver.App (T-F05), unit-testable
│   │                              without a WinUI test host
│   ├── ArchiveEntryViewModel.cs / ArchiveTreeIndex.cs   ← Archive Browser tree/breadcrumb building
│   ├── FileSystemBrowser.cs                             ← T-F107: real-filesystem climb past archive root
│   ├── FileActivationRouter.cs                          ← T-F100: file activation routing
│   ├── LaunchActivationRouter.cs                        ← T-F232: Launch-argument routing (browse vs. pending list)
│   ├── FileItem.cs                                      ← pending-list row; TryCreate skips unreadable paths (T-F232)
│   ├── NestedArchiveCache.cs / NestedArchivePolicy.cs   ← T-F98: nested-archive drill-down
│   ├── PreviewCache.cs                                  ← T-F97: preview extraction cache
│   ├── DeferredActionGate.cs                            ← T-F106: defers activation past first layout pass
│   ├── SourceRecycler.cs                                ← T-F207: "Delete after operation" — Recycle Bin / confirm / report;
│   │                                                       T-F302: DeleteAsync returns RecycleResult (Deleted, NotDeleted);
│   │                                                       T-F435: RecycleResult(Deleted, Kept), Kept = KeptSource(Path, KeepReason);
│   │                                                       T-F419: DeleteAsync(sources, ISourceSnapshot, confirm);
│   │                                                       T-F420: static NotFullyProcessed(candidates, fullyProcessed),
│   │                                                       MissingOutputs(outputs) - checked before anything is deleted
│   ├── SourceSnapshot.cs                                ← T-F419: the sources before the run; a changed one is kept
│   ├── Win32SourceDeleteOperations.cs                   ← T-F207: final-path + volume-type + SHFileOperationW P/Invoke
│   ├── PrimaryActionPolicy.cs                           ← T-F199: Compress/Extract availability + which one is primary
│   ├── CreateModeText.cs                                ← T-F199: create-mode resource keys (card summary, delete-after words)
│   ├── SevenZipMethodOption.cs                          ← T-F342: the 7z method list (row <-> SevenZipMethod), and which
│   │                                                       format and method leave the compression level a meaning
│   ├── InlinePasswordState.cs                           ← T-F199: inline encryption password checks (message key, AllowsCompress)
│   ├── EncryptionSummary.cs                             ← T-F199: browse badge + info-bar notes, read without a password
│   ├── BrowseLocationState.cs / BrowseWork.cs           ← T-F199: what browse mode offers where; in-flight browse work
│   ├── OutcomeLine.cs                                   ← T-F211: footer result line; FooterLine.Pick chooses the footer text
│   ├── SessionPasswordMemory.cs                         ← T-F200: browse-session password, memory only
│   ├── BrowserEntryRouting.cs                           ← T-F242: what a row double-click does
│   ├── BrowseNavigation.cs                              ← T-F112: ArchiveBrowseScope + where Up goes (BrowseUpStep)
│   ├── DisplayText.cs                                   ← T-F198: list words/size units, set by the App at startup
│   ├── ProgressText.cs / ConflictText.cs                ← T-F303: footer speed + time left; T-F220: conflict dialog size/date lines
│   ├── SortIndicator.cs / NestedDisplayPath.cs          ← T-F220: header sort arrow; nested archive shown as "outer.zip > ... > l4.zip"
│   ├── BuildStamp.cs                                    ← T-F218: title-bar build stamp from assembly metadata
│   ├── WindowCascade.cs / Win32PakkoWindows.cs          ← T-F201: cascade a new window off other Pakko windows
│   ├── OperationIndicator.cs / TrayProgressIcon.cs      ← T-F432: taskbar/tray state of a run; the tray icon's bar pixels
│   ├── WindowFloor.cs                                   ← T-F433/T-F439: the window's minimum size per DPI and work area
│   └── ProcessTempFolders.cs                            ← T-F252: this process's %TEMP% folders of one kind, stale sweep
│
├── Archiver.Shell/             ← shell-triggered operation entry point; net11.0-windows; WinExe; no WinUI
│   ├── Program.cs                      ← T-F268: parse, then dispatch to ShellCommands
│   ├── ShellArgumentParser.cs          ← T-F235: `--paths-stdin` in place of the path list
│   ├── StdinPathList.cs                ← T-F235: reads Explorer's UTF-16LE NUL-separated list from stdin
│   ├── ShellCommands.cs                ← T-F268: every Explorer command; windows only via IOperationUi
│   ├── ShellServices.cs                ← T-F268: Core factories (tests swap in a ZIP-only router);
│   │                                      T-F261: built from Core's PakkoServices
│   ├── IOperationUi.cs                 ← T-F268: IOperationUi/IOperationSession/OperationMessage
│   ├── Win32OperationUi.cs             ← T-F268: IOperationUi on IProgressDialog/TaskDialog/MessageBoxW
│   ├── DeferredOperationSession.cs     ← T-F356: the window starts after 0.5 s, or at once for a prompt or a result
│   ├── SharedWindowLauncher.cs         ← T-F642: joins or starts the one shared operation window, checks its program
│   ├── HandleListProcess.cs            ← T-F356: a child that inherits only the handles named for it (the helper)
│   ├── OperationMessages.cs            ← T-F268: pure result-text builder (errors, skips, hash, scan)
│   ├── ProgressText.cs                 ← progress status, byte and speed text
│   ├── AppLauncher.cs                  ← T-F232: opens Archiver.App via IApplicationActivationManager::
│   │                                      ActivateApplication (no URI scheme); refuses > 32000 chars
│   ├── ShellResultPresenter.cs         ← T-F68: skipped-list text (classification is ArchiveResult.Outcome, T-F260)
│   ├── ShellConfirmDialog.cs           ← T-F217: Win32 yes/no fallback (suspected compression bomb)
│   ├── NativeProgressDialog.cs         ← IProgressDialog COM interop (in-process progress UI)
│   ├── HashResultLocalizer.cs          ← T-F128 follow-up: first localized text in Archiver.Shell —
│   │                                      plain .resx/ResourceManager (not App's WinRT/.resw — needs
│   │                                      no Windows-versioned TFM, see DECISIONS.md)
│   ├── ShellConflictDialog.cs          ← T-F155: TaskDialogIndirect-based Overwrite/Rename/Skip +
│   │                                      "apply to all" dialog (needs the comctl32 v6 dependency
│   │                                      in app.manifest — see DECISIONS.md's T-F155 entry for
│   │                                      the TASKDIALOG_BUTTON packing gotcha)
│   ├── ConflictDialogLocalizer.cs      ← T-F155: mirrors ScanResultLocalizer's own pattern; the 6
│   │                                      ConflictDialog* values are copied from Archiver.App's own
│   │                                      already-translated Strings/*/Resources.resw, not re-translated
│   ├── PasswordDialogTemplateBuilder.cs ← T-F192: pure byte[]-returning DLGTEMPLATEEX builder,
│   │                                      separate from the P/Invoke body so its byte-layout is
│   │                                      unit-testable (see DECISIONS.md for the design research)
│   ├── PasswordDialog.cs               ← T-F192: DialogBoxIndirectParamW-based password prompt,
│   │                                      same ShowAsync/MapResult split as ShellConflictDialog
│   ├── PasswordDialogLocalizer.cs      ← T-F192: mirrors ConflictDialogLocalizer's own pattern
│   └── Resources/
│       ├── HashMessages.resx / HashMessages.<locale>.resx      ← 36 locales
│       ├── ScanMessages.resx / ScanMessages.<locale>.resx      ← 36 locales
│       ├── ConflictMessages.resx / ConflictMessages.<locale>.resx  ← 36 locales, matches
│       │                                                             Archiver.App/Strings/'s own set
│       └── PasswordMessages.resx / PasswordMessages.<locale>.resx  ← 36 locales, same reuse pattern
│
├── Archiver.CLI/                ← standalone console frontend (T-F09); net11.0; Exe (real console,
│   │                                not WinExe); no WinUI; built as pakko.exe; ships as its own zip
│   │                                (scripts/Publish-Cli.ps1, winget) and, since T-F317, also inside
│   │                                the MSIX behind the "pakko" execution alias
│   ├── CliPackageIdentity.cs           ← T-F317: package full name for pakko -v (GetCurrentPackageFullName)
│   ├── Program.cs
│   ├── CliArgumentParser.cs
│   ├── CliArchiveSources.cs            ← T-F414/T-F410: what 'a' archives and the name parts, 7-Zip's prefix rule and mask search
│   ├── CliStreamStaging.cs             ← T-F116: -si/-so buffer-then-proceed staging; T-F606: OpenStdout for a -so Core writes as it goes
│   ├── CliStagingFolder.cs             ← T-F244: per-run <pid>-<guid> staging folder + dead-run sweep
│   ├── CliCancellation.cs              ← T-F244: Ctrl+C -> cancel (exit 255), second press ends the process
│   ├── CliConsoleCharset.cs            ← T-F238: -scc{UTF-8|WIN|DOS} stdout/stderr writers
│   ├── CliVersionText.cs               ← T-F222: `pakko -v` text (release vs 0.0.0-dev+sha)
│   ├── CliConflictPrompt.cs            ← T-F160: 7-Zip-style (Y/N/A/S/U/Q) overwrite prompt on stderr,
│   │                                      injected line source; Q/EOF/Ctrl+C -> exit 255
│   ├── CliCompressionLevelMapper.cs / CliEntryFormatter.cs / CliHelpText.cs
│
├── Archiver.ArchiveHelper/     ← T-F470: C reader over archiveint.dll, run in the tar sandbox; main.c only
│
└── Archiver.ShellExtension/    ← IExplorerCommand COM DLL (T-F61); C++/WRL, x64+ARM64, static CRT
    ├── dllmain.cpp                     ← DllGetClassObject, DllCanUnloadNow
    ├── ExplorerCommands.cpp/.h         ← PakkoRootCommand, SubCommandEnum, and every leaf command
    │                                     (ExtractDialog/ExtractHereFlat/ExtractHere/ExtractFolder/
    │                                     CompressDialog/Archive/TarArchive/Test/Browse/Hash) —
    │                                     T-F128: HashCommand (ECF_HASSUBCOMMANDS) + its two leaves
    │                                     HashCrc32Command/HashSha256Command
    ├── ShellExtUtils.cpp/.h            ← COM-free logic, unit-tested via Archiver.ShellExtension.Tests
    └── Localization.cpp/.h             ← T-F115: 37-locale context-menu string table
```

---

## Core Models — Current Signatures

```csharp
// Models/ArchiveOptions.cs
public sealed record ArchiveOptions
{
    public IReadOnlyList<string> SourcePaths { get; init; } = [];
    // T-F414: per source, same order, how many of its last path parts name it in the archive
    // (1 = its own name, 2 keeps its parent: dir/sub/...). Null: every source after itself.
    // Out of range, or one name inside another's -> SourceNamePartsInvalid / SourceNamesOverlap,
    // nothing written (SourceEntryNames, both engines).
    public IReadOnlyList<int>? SourceNameParts { get; init; }
    // T-F410: (entry name with '/', isFolder) -> false leaves a file out, or a folder with all it
    // holds, a source itself included; nothing reported. ZIP: DirectoryWalker's LeftOut entries;
    // tar: anchored -X patterns beside T-F391's links. Null keeps every entry.
    public Func<string, bool, bool>? EntryFilter { get; init; }
    public string DestinationFolder { get; init; } = string.Empty;
    public string? ArchiveName { get; init; }
    public ArchiveMode Mode { get; init; } = ArchiveMode.SingleArchive;
    public ConflictBehavior OnConflict { get; init; } = ConflictBehavior.Skip;
    public bool OpenDestinationFolder { get; init; } = false;
    public CompressionLevel CompressionLevel { get; init; } = CompressionLevel.Optimal;
    // T-F105 (v1.4): which container format to CREATE. Default Zip preserves all pre-T-F105
    // callers/tests unchanged. Deliberately separate from the detection-only ArchiveFormat enum
    // (Models/ArchiveFormat.cs) used by extraction routing — that one includes a read-only format
    // (Rar) that can never be a creation target.
    public ArchiveContainerFormat Format { get; init; } = ArchiveContainerFormat.Zip;
    // T-F342: the method of a SevenZip archive; other formats ignore it. CompressionLevel sets its
    // level (Fastest 1, Optimal 6, SmallestSize 9); NoCompression stores, whatever the method.
    public SevenZipMethod SevenZipMethod { get; init; } = SevenZipMethod.Lzma2;

    // T-F06: invoked once per conflicting destination path when OnConflict == Ask. Null (e.g.
    // Archiver.Shell, or a test that doesn't wire it) falls back to Skip — see ConflictResolver.
    public Func<ConflictInfo, Task<ConflictDecision>>? ResolveConflictAsync { get; init; }

    // T-F193: non-null encrypts every ZIP file entry with WinZip AES-256 (AE-2); folder entries
    // stay unencrypted. Called once, before any destination-conflict step, Purpose = Encrypt,
    // maxAttempts = 1. A cancelled answer or one EncryptionPasswordRule refuses fails the call
    // with nothing created; a tar-family or 7z Format with a resolver is an error (TarSandboxedService).
    // Forces ParallelSingleArchiveWriter in both modes — ZipArchive cannot encrypt.
    public Func<PasswordPromptInfo, Task<PasswordDecision>>? ResolvePasswordAsync { get; init; }

    // T-F275: PAR2 recovery data next to each created archive, 1-100 % of its slices; 0 = none.
    // Handled by ArchiveCreationRouter, not the engines: outside 0-100 → RecoveryPercentInvalid,
    // over 0 under the DisableRecoveryData policy → RecoveryDataDisabled, both before any work.
    // Outside the policy, with or without a percent: every set left beside a rewritten archive
    // from its earlier bytes is removed first (RecoveryDataWriter.RemoveEarlierSets), so a test
    // does not call the new archive damaged, also when writing the new set is cut short.
    public int RecoveryPercent { get; init; }

    // T-F603: test each archive before ArchiveTempFile.CommitAsync puts it in place (ExtractionRouter's
    // Test); a failure is CannotCreateArchive with ArchiveFailedItsTest and nothing is kept. ORed with
    // the TestCreatedArchives policy by ArchiveCreationRouter, which refuses it with OutputStream
    // (ArchiveTestNeedsAFile) and sets the internal TestBeforeCommit hook the engines pass to the commit.
    public bool TestArchive { get; init; }

    // T-F578: ZIP creation's byte loops await it (the parallel writer's reads, copies and drain;
    // ZipArchive's file copy through PausableCopy); null: no pause. Not tar.exe, not the PAR2 step.
    public PauseGate? Pause { get; init; }

    // T-F411 wave E, 7-Zip's -mmt/-stl/-ssw/-sse. MaxThreads: at most N files compressed at once by
    // the ZIP writer (window min(N, 16); 0 or less = the core count); tar.exe is not reached.
    // SetArchiveTimeFromNewestEntry: ArchiveCreationRouter sets the archive's time to the newest of
    // its files and folders on disk (NewestSourceTime), SingleArchive only. ReadFilesOpenForWriting:
    // every ZIP source opened with FileShare.ReadWrite. StopOnUnreadableSource: an error while the
    // ZIP engine writes entries means the archive is not committed (tar already stops).
    public int MaxThreads { get; init; }
    public bool SetArchiveTimeFromNewestEntry { get; init; }
    public bool ReadFilesOpenForWriting { get; init; }
    public bool StopOnUnreadableSource { get; init; }
}

public enum ArchiveMode { SingleArchive, SeparateArchives }

// Models/ArchiveContainerFormat.cs
public enum ArchiveContainerFormat { Zip, Tar, TarGz, TarBz2, TarXz, TarZst, TarLzma, SevenZip, GZip, BZip2, Xz, Zstd }
// T-F413: GZip, BZip2, Xz (T-F608: Zstd, written by .NET) = one file compressed without tar, CLI only (the App's
// CreationFormatOption.IsOffered is false); ArchiveFormatPolicy.IsSingleFileFormat(format).
// Reading: ExtractionRouter and ArchiveListingRouter hand a gzip or (T-F579) zstd of one file (BareGzip.IsBareStream,
// internal) from the tar route to BareGzipEngine (internal, no DI). MessageCode gains
// SingleFileFormatNeedsOneFile and FileWrittenEarlierInThisRun (T-F415).

// Models/SevenZipMethod.cs (T-F342)
public enum SevenZipMethod { Lzma2, Lzma, BZip2, Deflate, Copy }

public enum ConflictBehavior { Overwrite, Skip, Rename, Ask, RenameExisting }
// T-23 (v1.0): Ask was cut from scope, default Skip. T-F06 (2026-07-14) reintroduced it as a
// real interactive per-conflict dialog — see ConflictResolver and DECISIONS.md's T-F06 entry.
// T-F411 wave E: RenameExisting (7-Zip's -aot), extraction only - the file already there is
// renamed in ExtractionStaging's commit, never overwritten; an earlier entry of the same run is
// met by renaming the new one. Archive creation treats it as Rename (DestinationConflictResolver).
```

```csharp
// Models/ExtractOptions.cs
public sealed record ExtractOptions
{
    public IReadOnlyList<string> ArchivePaths { get; init; } = [];
    public string DestinationFolder { get; init; } = string.Empty;
    public ExtractMode Mode { get; init; } = ExtractMode.SeparateFolders;

    // Overrides the per-archive subfolder name Mode.SeparateFolders would otherwise derive from
    // the archive's own file name. Only meaningful when ArchivePaths has exactly one entry — used
    // by Archiver.Shell for "always create a fresh named folder" behavior (see CLAUDE.md's hard
    // constraint on ConflictBehavior.Rename vs. this field).
    public string? SeparateFolderName { get; init; }

    // T-F205: SingleFolder mode keeps an archive's single root folder; true drops it only when it
    // is named like the archive (NanaZip's "Extract to name\" ElimDup). Set by Shell's
    // --extract-folder only.
    public bool EliminateDuplicateRootFolder { get; init; }

    // T-F411 wave E (7-Zip's -spe): drop the single root folder named so (without case), decided
    // over every entry before SelectedEntryPaths/EntryFilter - ExtractionDestinationPlanner.
    // AllEntriesUnderRoot. The CLI passes -o's last part as typed.
    public string? DuplicateRootName { get; init; }

    public ConflictBehavior OnConflict { get; init; } = ConflictBehavior.Skip;
    public bool OpenDestinationFolder { get; init; } = false;

    // T-F496: a plain ZIP entry that fails its CRC-32, size or deflate keeps its decoded bytes as
    // name.damaged. Off by default; ignored under DisableKeepDamagedFiles and for the tar.exe and
    // helper formats (the router warns KeepDamagedZipOnly once per such archive).
    public bool KeepDamagedFiles { get; init; }

    // T-F578: ZIP extraction's entry copy awaits it (PausableCopy); null: no pause.
    public PauseGate? Pause { get; init; }

    // T-F94: invoked when an archive looks like a decompression bomb (declared uncompressed
    // size vs. compressed size exceeds the ratio threshold) AND the destination has enough free
    // space to hold it. True proceeds with extraction, false declines. Null (default) auto-
    // declines — the safe behavior for callers that don't wire a callback (Archiver.Shell).
    public Func<CompressionBombWarning, Task<bool>>? ConfirmCompressionBombExtraction { get; init; }

    // T-F05: non-null/non-empty restricts extraction to just these archive-internal entry paths
    // instead of every entry — "Extract selected" from the Archive Browser. A selected directory
    // path implies its full nested contents. Only meaningful with exactly one archive path.
    public IReadOnlyList<string>? SelectedEntryPaths { get; init; }

    // T-F06: invoked once per conflicting entry when OnConflict == Ask. Same null-safe-default
    // (Skip) and delegate shape as ArchiveOptions.ResolveConflictAsync above.
    public Func<ConflictInfo, Task<ConflictDecision>>? ResolveConflictAsync { get; init; }

    // T-F189: invoked once per encrypted ZIP archive, before its entry loop runs, when the archive
    // contains at least one encrypted entry. Null (Archiver.Shell until T-F192 ships, or a test
    // that doesn't wire it) preserves the pre-T-F189 "password-protected and cannot be extracted"
    // rejection exactly. Archiver.CLI wires this via -p{pwd}/an interactive masked prompt since
    // T-F191. See DECISIONS.md's T-F189/T-F191 entries.
    public Func<PasswordPromptInfo, Task<PasswordDecision>>? ResolvePasswordAsync { get; init; }
    // T-F360: false leaves the download mark off; EnforceMOTW overrides it either way.
    public bool ApplyDownloadMark { get; init; } = true;
    // T-F408: each folder (path ending with a separator) and file that arrived in the
    // destination, full path, once; never a skipped or locked one. Called by
    // ExtractionStaging.CommitInto for both engines; its exceptions are not caught. pakko -bb1.
    public Action<string>? OnItemExtracted { get; init; }
    // T-F410: non-null keeps only the entries it accepts (entry name as the archive has it, a
    // folder's ending with '/'; is it a folder). Each entry on its own, a folder does not bring
    // its content; with SelectedEntryPaths both apply. A subset (no root collapse, never fully
    // processed); none passes: nothing created. pakko's 7-Zip name filters (CliNameFilter).
    public Func<string, bool, bool>? EntryFilter { get; init; }
}

public enum ExtractMode { SeparateFolders, SingleFolder }
```

```csharp
// Models/PasswordPromptInfo.cs — T-F189
public enum PasswordPurpose { Decrypt, Encrypt }  // Encrypt: ArchiveAsync (T-F193)

public sealed record PasswordPromptInfo
{
    public required string ArchiveName { get; init; }
    public required PasswordPurpose Purpose { get; init; }
    public int AttemptNumber { get; init; } = 1;           // 1-based
    public bool PreviousAttemptWasWrong { get; init; }
}

public sealed record PasswordDecision
{
    public string? Password { get; init; }        // null = user cancelled
    public bool ApplyToRemaining { get; init; }    // mirrors ConflictDecision.ApplyToAll
    public bool Remembered { get; init; }          // T-F301: an earlier answer reused, not asked for this archive
}
```

```csharp
// Services/PasswordResolver.cs — internal, Archiver.Core.Services (T-F189)
// Resolves an encrypted archive's password via the caller's ResolvePasswordAsync callback,
// retrying up to maxAttempts times and remembering an ApplyToRemaining choice for its own
// lifetime — same shape as ConflictResolver. One shared class for both Decrypt (ExtractAsync/
// TestAsync, maxAttempts=3) and the Encrypt direction (T-F193's ArchiveAsync, maxAttempts=1)
// — maxAttempts is a per-call-site parameter, not a constant, so there is no Purpose-branch inside
// the retry loop. verify is caller-supplied so this class stays format-agnostic (no ZIP knowledge).
internal sealed class PasswordResolver(
    Func<PasswordPromptInfo, Task<PasswordDecision>>? resolvePasswordAsync,
    int maxAttempts)
{
    public Task<string?> ResolveAsync(
        string archiveName, PasswordPurpose purpose, Func<string, bool> verify);
    // T-F301: a Remembered password that fails verify is not retried; the caller then reports
    // RememberedPasswordDoesNotFit instead of PasswordProtectedExtract/Test.
    public bool RememberedPasswordRejected { get; }
}
```

```csharp
// Services/EncryptionPasswordRule.cs — public, Archiver.Core.Services (T-F193)
// 7-Zip's own creation rule (ZipHandlerOut.cpp IsSimpleAsciiString; WzAes kPasswordSizeMax).
// Frontends call Check inside their prompt to show a localized reason; ZipArchiveService
// enforces the same rule again. Decrypt (T-F189) accepts any password.
public enum EncryptionPasswordProblem { None, Empty, UnsupportedCharacters, TooLong }

public static class EncryptionPasswordRule
{
    public const int MaxLength = 99;
    public static EncryptionPasswordProblem Check(string password);  // chars checked before length
    public static bool IsAllowed(char c);  // printable ASCII; the App filters input with it (T-F199)
}
```

```csharp
// Models/ConflictInfo.cs
public sealed record ConflictInfo
{
    public required string ExistingPath { get; init; }
    public long? IncomingSize { get; init; }               // null when not known yet (a new archive)
    public DateTimeOffset? IncomingModified { get; init; }
}

// Models/ConflictDecision.cs
public enum ConflictResolution { Skip, Overwrite, Rename }  // no Ask — a resolved decision, not a policy

public sealed record ConflictDecision
{
    public required ConflictResolution Resolution { get; init; }
    public bool ApplyToAll { get; init; }  // suppresses further ResolveConflictAsync calls this operation
}
```

```csharp
// Services/StickyCallback.cs — public, Archiver.Core.Services (T-F160)
// Core's ConflictResolver/PasswordResolver remember "apply to all/remaining" for ONE
// ExtractAsync/TestAsync call. A frontend making several calls for one user action (Archiver.Shell's
// per-archive loop, Archiver.CLI's zip/tar split through ExtractionRouter) wraps its prompt in one
// instance, created per user action, and passes ResolveAsync as the Core callback.
// whenReused marks a remembered answer each time it is handed out again (Shell: Remembered = true,
// T-F301).
public sealed class StickyCallback<TInfo, TDecision>(
    Func<TInfo, Task<TDecision>> inner, Func<TDecision, bool> isSticky,
    Func<TDecision, TDecision>? whenReused = null) where TDecision : class
{
    public Task<TDecision> ResolveAsync(TInfo info);
}

// Services/ConflictResolver.cs — internal, Archiver.Core.Services
// Resolves ConflictBehavior.Ask into a concrete Skip/Overwrite/Rename by invoking the caller's
// ResolveConflictAsync callback, remembering an ApplyToAll choice for its own lifetime. One
// instance is constructed per ArchiveAsync/ExtractAsync call, before any loop, so "apply to all"
// spans every archive/entry in that call. Wired into all four existing conflict-resolution call
// sites (ZipArchiveService.ArchiveAsync's two modes, ZipArchiveService.ExtractAsync,
// TarSandboxedService.ExtractAsync) — see DECISIONS.md's T-F06 entry and DIAGRAMS.md's diagrams 3/5.
internal sealed class ConflictResolver(
    ConflictBehavior configured,
    Func<ConflictInfo, Task<ConflictDecision>>? resolveConflictAsync)
{
    public Task<ConflictBehavior> ResolveAsync(string existingPath);
}
```

```csharp
// Services/ExtractionDestinationPlanner.cs — internal, Archiver.Core.Services
// T-F157: the actualDest/StripRootPrefix decision ZipArchiveService.
// ExtractWithSmartFolderingAsync and TarSandboxedService.ExtractSingleArchiveAsync used to
// hand-duplicate (T-F118's "kept algorithmically in sync" promise, broken twice in one day by
// T-F154/T-F156) — now one shared, pure, unit-testable function. RootShape.Classify and
// Resolve's 8 arms are spelled out explicitly (no discard) for auditability, not compiler
// exhaustiveness — Roslyn's enum-exhaustiveness check treats named members as an open set, so a
// discard-less switch still needs the `_ => throw` arm; the real "new RootShape must be handled"
// guard is ExtractionDestinationPlannerTests' enumeration theory. See DECISIONS.md's T-F157 entry.
internal enum RootShape { SingleFolder, SingleFile, MultiRoot, SelectedSubset }

internal static class ExtractionDestinationPlanner
{
    public static RootShape Classify(bool isSelectedSubset, bool isSingleRootFolder, bool isSingleRootFile);

    // T-F205: (notIsolated, SingleFolder) strips only when rootDuplicatesArchiveName.
    public static (string ActualDest, bool StripRootPrefix) Resolve(
        bool alreadyIsolated, RootShape shape, string destDir, string unisolatedDestDir,
        bool rootDuplicatesArchiveName = false);

    public static bool RootDuplicatesArchiveName(string rootName, string archivePath);
}
```

```csharp
// Services/DestinationConflictResolver.cs — internal, Archiver.Core.Services
// T-F158: the archive-creation-side analogue of ExtractionDestinationPlanner (T-F157) — the
// Skip/Overwrite/Rename decision for a candidate destination archive path, previously
// hand-duplicated in ZipArchiveService.ArchiveSingleArchiveModeAsync,
// ZipArchiveService.ResolveSeparateArchivePlansAsync (with an extra same-run-collision wrinkle,
// see DECISIONS.md's T-F158 entry), and TarSandboxedService's own private
// ResolveDestinationConflictAsync (deleted). Deliberately pure aside from awaiting
// conflictResolver — no File.Exists/File.Delete inside; on ProceedReplacingExisting the commit's
// rename replaces the old archive (T-F312), so nothing is deleted before the new one exists.
internal enum DestinationConflictOutcome { Proceed, ProceedReplacingExisting, Skip }

internal static class DestinationConflictResolver
{
    public static Task<(DestinationConflictOutcome Outcome, string ResolvedDestPath)> ResolveAsync(
        string destPath, bool onDiskConflict, bool sameRunConflict,
        ConflictResolver conflictResolver, Func<string, string> renameCandidate);
}
```

```csharp
// Archiver.Shell/ShellConflictDialog.cs — public, Archiver.Shell
// T-F155: brings Archiver.Shell's three extract commands to parity with the WinUI App's own T-F06
// ContentDialog, via TaskDialogIndirect (comctl32 v6 — see app.manifest's <dependency>). MapResult
// is the pure, unit-tested seam; ShowAsync/ShowCore do the P/Invoke and degrade to Skip on any
// failure (missing/broken activation context, etc.) — see DECISIONS.md's T-F155 entry for the
// TASKDIALOG_BUTTON packing bug this uncovered.
public static class ShellConflictDialog
{
    public static ConflictDecision MapResult(int buttonId, bool applyToAllChecked);
    public static Task<ConflictDecision> ShowAsync(ConflictInfo conflict);
}

// Archiver.Shell/ConflictDialogLocalizer.cs — public, Archiver.Shell
// T-F155: mirrors ScanResultLocalizer.cs exactly (ResourceManager over Resources/ConflictMessages).
public static class ConflictDialogLocalizer
{
    public static string Get(string key, params object[] args);
}

// Archiver.Shell/PasswordDialog.cs — public, Archiver.Shell
// T-F192: same ShowAsync/MapResult split and Skip-on-failure degradation as ShellConflictDialog,
// via an in-memory DLGTEMPLATEEX + DialogBoxIndirectParamW instead of TaskDialogIndirect (no
// text-input capability there) — see DECISIONS.md for the NanaZip research that settled this over
// CredUIPromptForCredentialsW, and the Phase 0 spike that found DialogBoxIndirectParamW's dialog
// needs an explicit SetWindowPos(HWND_TOPMOST, ...) in WM_INITDIALOG to actually become visible
// from this call site (a background thread, with Archiver.Shell's own IProgressDialog already
// showing) — plain SetForegroundWindow alone is not reliable there.
public static class PasswordDialog
{
    public static PasswordDecision MapResult(int buttonId, string editText, bool applyToRemainingChecked);
    public static Task<PasswordDecision> ShowAsync(PasswordPromptInfo info, bool canApplyToRemaining);
}

// Archiver.Shell/PasswordDialogTemplateBuilder.cs — internal, Archiver.Shell (InternalsVisibleTo
// Archiver.Shell.Tests, same convention Archiver.Core.csproj uses)
// T-F192: pure DLGTEMPLATEEX byte-buffer builder, kept separate from PasswordDialog's P/Invoke
// body so byte-layout mistakes are unit-testable instead of only surfacing on-device.
internal static class PasswordDialogTemplateBuilder
{
    public static byte[] Build(string title, string message, bool canApplyToRemaining,
        string applyToRemainingLabel, string showPasswordLabel, string okLabel, string cancelLabel);
}

// Archiver.Shell/PasswordDialogLocalizer.cs — public, Archiver.Shell
// T-F192: mirrors ConflictDialogLocalizer.cs exactly (ResourceManager over Resources/PasswordMessages).
public static class PasswordDialogLocalizer
{
    public static string Get(string key, params object[] args);
}
```

```csharp
// Models/CompressionBombWarning.cs
public sealed record CompressionBombWarning
{
    public string ArchivePath { get; init; } = string.Empty;
    public long DeclaredUncompressedSize { get; init; }
    public long CompressedSize { get; init; }
    public long Ratio => CompressedSize > 0 ? DeclaredUncompressedSize / CompressedSize : 0;
}
```

```csharp
// Models/ArchiveResult.cs
public sealed record ArchiveResult
{
    public bool Success { get; }                      // T-F260: derived — no errors
    public OperationOutcome Outcome { get; }          // Completed / CompletedWithWarnings / CompletedWithSkips / NothingDone / Failed
    public IReadOnlyList<string> CreatedFiles { get; init; } = [];
    // T-F275: the PAR2 index and volume written next to each archive in CreatedFiles — kept out
    // of CreatedFiles, so the outcome line, pakko's name check and "contains its own output" stay
    // about the archives.
    public IReadOnlyList<string> RecoveryFiles { get; init; } = [];
    // T-F275 step 3: the PAR2 check of each tested archive that has a set, filled only by
    // IExtractionRouter.TestAsync(verifyRecoveryData: true). RecoveryCheck: ArchivePath, State
    // (Intact / Repairable / NotRepairable / RepairTooLarge / DoesNotMatch / Unusable), SetFiles,
    // Blocks, DamagedBlocks, RecoveryBlocks, Text (step 3b: MessageCode.RecoveryDataIntact for
    // Intact, step 4a: RecoveryDataRepaired for Repaired, null otherwise). Damage is also an ArchiveError, DoesNotMatch and Unusable an
    // ArchiveWarning, so a frontend that ignores this list still reports every outcome but Intact.
    // Step 4a: IRecoveryService.RepairAsync fills it too, adding State Repaired with RepairedPath.
    public IReadOnlyList<RecoveryCheck> RecoveryChecks { get; init; } = [];
    public IReadOnlyList<ArchiveError> Errors { get; init; } = [];
    public IReadOnlyList<SkippedFile> SkippedFiles { get; init; } = [];
    // T-F280: what the user should know although everything asked was done. Never fails the
    // operation, never makes a source undeletable; built only by CoreMessages.Warning. Every
    // frontend shows them whatever the outcome (under the errors or skips when there are any).
    public IReadOnlyList<ArchiveWarning> Warnings { get; init; } = [];   // SourcePath, Message, Text
    // T-F313: entries the ZIP engine left alone because the file existed and the automatic
    // conflict choice was Skip (not a Skip the user answered, T-F216). Outside SkippedFiles, so
    // Outcome and the App/Explorer summaries do not change; pakko prints them and exits 1. The
    // tar engine lists the same case in SkippedFiles.
    public IReadOnlyList<SkippedFile> KeptExistingFiles { get; init; } = [];
    // T-F383: conflict prompts the user answered Skip. Named nowhere and outside Outcome (T-F216);
    // the App's footer line uses it to not call a run that wrote nothing "Extracted".
    public int UserSkippedEntryCount { get; init; }
    // T-F260: one entry per source the engine finished; no entry = not processed (fail-closed).
    public IReadOnlyList<SourceResult> Sources { get; init; } = [];
    // The only input to "Delete after operation": sources whose Outcome is Completed.
    public IEnumerable<string> FullyProcessedSources { get; }
}

// Models/SourceResult.cs (T-F260)
public enum SourceOutcome { Completed, Partial, NotProcessed }
public sealed record SourceResult
{
    public string Path { get; init; } = string.Empty;   // as the engine saw it (trailing separator trimmed)
    public SourceOutcome Outcome { get; init; }
    public PartialCause? Cause { get; init; }           // T-F435: HoldsAnOutput, DriveRoot, EntryReplaced; null otherwise
}
```

Completed = output exists, nothing from the source skipped or failed, the whole source requested
(a `SelectedEntryPaths` extraction is always Partial, T-F265), and — for creation — the source
does not contain one of the created archives. SingleArchive mode gives every source the whole
call's outcome. Rules live in `Services/SourceOutcomeRules.cs`. **Cancellation** throws
`OperationCanceledException` from `ArchiveAsync`/`ExtractAsync`/`CompressAsync` and both routers
— the one exception to "never throws" — including a cancel noticed between two sources.

```csharp
// Models/ArchiveError.cs
public sealed record ArchiveError
{
    public string SourcePath { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;   // English, for logs and the CLI
    public CoreText? Text { get; init; }                     // T-F209: code + arguments, rendered per UI language
    public Exception? Exception { get; init; }
}
```

```csharp
// Models/SkippedFile.cs
public sealed record SkippedFile
{
    public string Path { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;   // English
    public CoreText? Text { get; init; }                    // T-F209
}
```

**T-F209 — messages.** Core builds every user-visible message through the internal
`Services/CoreMessages` from a `MessageCode` (`Models/MessageCode.cs`); `Services/MessageTemplates`
is the one English table; `ArchiveListResult.ErrorText`, `ThreatFinding.ReasonText` and
`HashEntry.ErrorText` carry the same `CoreText`. `Archiver.Messages` (net11.0 -> Core) renders a
`CoreText` in a UI language (`MessageText.Render`, `UiCulture.Resolve`/`ResolveFirst`) from
`Resources/CoreMessages.resx` (37 locales); Shell and the App use it, the CLI prints English.
T-F297: an exception's text enters a message only through `CoreMessages.Detail`, which keeps the
English text and adds the Windows error code; nine codes of their own (`System*`,
`ContentCrcMismatch`, T-F333's `ContentLargerThanDeclared`, `ContentSmallerThanDeclared` and
`EntryDataTruncated`, T-F382's `ContentDamaged`) are translated in the Ukrainian table only (`MessageText.UkrainianOnlyCodes`).
`ArchiveOptions.ExactFileName` (T-F221) names a single archive exactly, no extension added.

---

## Interface — Current Signature

```csharp
// Interfaces/IArchiveService.cs
public interface IArchiveService
{
    Task<ArchiveResult> ArchiveAsync(
        ArchiveOptions options,
        IProgress<ProgressReport>? progress = null,
        CancellationToken cancellationToken = default);

    Task<ArchiveResult> ExtractAsync(
        ExtractOptions options,
        IProgress<ProgressReport>? progress = null,
        CancellationToken cancellationToken = default);

    // T-F62: verifies every entry's CRC-32 against its declared header value without
    // writing anything to disk. Never throws — mismatches surface as ArchiveResult.Errors —
    // except OperationCanceledException on cancellation, between archives too (T-F260, T-F268).
    // T-F189: resolvePasswordAsync mirrors ExtractOptions.ResolvePasswordAsync — TestAsync takes a
    // flat path list rather than an Options record, so it's a trailing parameter instead of a
    // field. Placed before cancellationToken per CA1068 (CancellationToken must be last), which is
    // why the two existing call sites (Archiver.CLI/Archiver.Shell) pass cancellationToken: named.
    // T-F410: entryFilter tests only the entries it passes, asked as ExtractOptions.EntryFilter is.
    // T-F578: pause stops the byte loop between buffers (PauseGate.Wait, the test runs on a pool
    // thread); progress reports inside each archive by bytes read, capped at 99 until it ends.
    Task<ArchiveResult> TestAsync(
        IReadOnlyList<string> archivePaths,
        IProgress<ProgressReport>? progress = null,
        Func<PasswordPromptInfo, Task<PasswordDecision>>? resolvePasswordAsync = null,
        Func<string, bool, bool>? entryFilter = null,
        PauseGate? pause = null,
        CancellationToken cancellationToken = default);

    // T-F05: lists entries without extracting — flat, not hierarchical. Never throws — a
    // failure is reported via ArchiveListResult.Success/ErrorMessage.
    Task<ArchiveListResult> ListEntriesAsync(
        string archivePath,
        CancellationToken cancellationToken = default);

    // T-F540: the same listing streamed - each entry to onEntry as it is read, in archive order,
    // never kept. Success false: discard every entry passed. Throws only what onEntry threw, as
    // it was thrown, and OperationCanceledException.
    Task<ArchiveListSummary> ListEntriesAsync(
        string archivePath,
        Action<ArchiveEntryInfo> onEntry,
        CancellationToken cancellationToken = default);
}
```

`ProgressReport` carries `Percent`, `BytesTransferred`, `TotalBytes`, and `CurrentFile` (T-F16),
plus `Phase` (`ProgressPhase`, T-F307): `CheckingArchive` while tar-family extraction runs its
whole-archive listing passes (one report before them, a `Transferring` report right after) or a ZIP's Test reads its directory (T-F632), else
`Transferring`. Frontends show a localized "checking" status instead of a standing 0%.
`CreatingRecoveryData` (T-F275) is the router's PAR2 step after the engine: the percent keeps
rising (`RecoveryProgressSplit` gives the engine 0 to 100 · (1 - p/(p+20)) and PAR2 the rest, and
sends 100 only after the last set), the byte counts are 0. The App shows its own status for it.
`VerifyingRecoveryData` (T-F275 step 3) is the PAR2 check after a test with `verifyRecoveryData`:
the test gets the part of the climb its ZIP bytes are, the check the rest, by the archives' sizes;
the byte counts are 0.

T-F275 step 4a: repair. Shell and CLI get it from `PakkoServices` (`RecoveryService` property), the
App from its DI (below); no frontend calls anything else to repair.

```csharp
public interface IRecoveryService
{
    // Rebuilds each damaged archive into <name>.repaired<extension>, next to it or in
    // OutputDirectory; a taken name gets the next number. The archive and its PAR2 files are only
    // read. An archive is rebuilt exactly when TestAsync(verifyRecoveryData: true) would call it
    // damaged and repairable (RecoveryTestStep.Describe decides for both), and the copy is kept
    // only after its hashes match the set. CreatedFiles = the copies; RecoveryChecks = each
    // archive's state (RecoveryState.Repaired with RepairedPath and Text, or what the test would
    // say). No usable set is an error. Under DisableRecoveryData every path is refused. Throws
    // only OperationCanceledException.
    Task<ArchiveResult> RepairAsync(
        RepairOptions options,                 // Paths (archives or .par2), OutputDirectory?, ApplyDownloadMark = true
        IProgress<ProgressReport>? progress = null,   // Phase: VerifyingRecoveryData, then RepairingArchive
        CancellationToken cancellationToken = default);
}
```

T-F275 steps 3c and 4c: what a frontend asks before any test runs, on the same interface. Both read
the disk, so a UI calls them off its thread. The App registers `IRecoveryService` in DI with its
policy and its `IExtractionRouter`.

```csharp
public interface IRecoveryService   // continued
{
    // PAR2 files lie next to the archive under either name the test looks for (a.zip.par2,
    // a.par2, their volumes). Not whether they are usable. False under DisableRecoveryData and
    // for an unreadable path; never throws.
    bool HasFilesFor(string archivePath);
    // The file the set protects, chosen by the set's hashes as the test chooses it. Exactly one
    // of RecoveryTarget.ArchivePath / Error is set (Archiver.Core.Models); a file that is gone is
    // still named. Throws only OperationCanceledException.
    RecoveryTarget FindArchive(string par2Path, CancellationToken cancellationToken = default);
}

// The one check that reads nothing: named like a PAR2 file.
public static class RecoveryDataLookup { public static bool IsRecoveryFile(string path); }
```

---

## App Services — Current Signatures

```csharp
// Services/IDialogService.cs
public interface IDialogService
{
    Task ShowErrorAsync(string title, string message);
    Task ShowInfoAsync(string title, string message);
    Task<bool> ShowConfirmAsync(string title, string message);
    Task<string?> PickDestinationFolderAsync();
    Task<IReadOnlyList<string>> PickFilesAsync();
    Task<IReadOnlyList<string>> PickFoldersAsync();
    Task ShowOperationSummaryAsync(string operationName, ArchiveResult result);
    Task ShowThreatScanResultAsync(ThreatScanResult result);   // T-F146
    Task ShowAboutAsync();
    Task ShowFileHashAsync(IReadOnlyList<string> listed);

    // T-F94: called from a thread-pool thread by the extractors — implementation must marshal
    // onto the window's DispatcherQueue before showing a ContentDialog. See DECISIONS.md's
    // T-F94 entry.
    Task<bool> ShowCompressionBombConfirmAsync(CompressionBombWarning warning);

    // T-F06: same DispatcherQueue-marshaling requirement as ShowCompressionBombConfirmAsync above.
    Task<ConflictDecision> ShowConflictDialogAsync(ConflictInfo conflict, Action? cancelOperation = null);

    // T-F97: opens a previewed/extracted file with the OS default handler. Process.Start
    // (UseShellExecute:true), not StorageFile/Launcher — the latter silently fails for an
    // arbitrary %TEMP% path even from this app's full-trust packaged identity (see DECISIONS.md's
    // T-F97 entry).
    Task<bool> OpenFileWithDefaultAppAsync(string filePath);

    // T-F190: same DispatcherQueue-marshaling requirement as ShowCompressionBombConfirmAsync
    // above. canApplyToRemaining is a caller-supplied bool, not a PasswordPromptInfo field —
    // Archiver.Core has no notion of a frontend's batch shape (see DECISIONS.md's T-F190 entry).
    Task<PasswordDecision> ShowPasswordPromptAsync(PasswordPromptInfo info, bool canApplyToRemaining);

    // T-F207: owner window for SHFileOperationW, the confirmation before a permanent delete
    // (drives without a Recycle Bin; default button keeps the items), and the report of sources
    // "Delete after operation" could not remove (T-F242).
    IntPtr OwnerWindowHandle { get; }
    Task<bool> ShowPermanentDeleteConfirmAsync(IReadOnlyList<string> paths);
    Task ShowNotDeletedAsync(IReadOnlyList<KeptSource> kept);   // T-F435: grouped by KeepReason
}
```

```csharp
// Services/ILogService.cs
public interface ILogService
{
    void Info(string message);
    void Warn(string message);
    void Error(string message, Exception? ex = null);
}
// Log path: %LocalAppData%\Pakko\logs\pakko.log
// Rotation: 1 MB → .log.1, max 3 rotated files
```

---

## ZipArchiveService — Key Behaviors

- **ZIP detection:** magic bytes `50 4B 03 04` — no extension check
- **Encryption detection:** bit 0 of general purpose bit flag in local file header
- **Known non-ZIP formats:** RAR, 7-Zip, GZip, BZip2, XZ, LZ4 detected by magic bytes → `SkippedFiles`
- **Smart extract (T-14):** single root folder → strips prefix; multiple roots → creates subfolder; single root file → direct
- **ZIP slip protection:** every entry path validated against destination before extraction
- **Progress:** `IProgress<ProgressReport>` (percent, phase and byte counts; see `ProgressReport` above), reported per file in both Archive and Extract
- **Threading:** `Task.Run` wraps all IO — never blocks UI thread
- **Lazy enumeration:** `Directory.EnumerateFiles` — no upfront collection for large directories
- **Commit resilience (T-F161):** `internal static ZipArchiveService.
  CommitTempDestToActualDest(string tempDest, string actualDest, Action<string,string>?
  moveOverride = null)` — the fast-path `Directory.Move(tempDest, actualDest)` (used when
  `actualDest` doesn't already exist) falls back to the existing per-file merge-and-delete path on
  `IOException`, since Windows fails the whole `Directory.Move` if any single file anywhere in the
  source tree is transiently locked by another process (confirmed empirically — see `DECISIONS.md`'s
  T-F161 entry). `ExtractWithSmartFolderingAsync`'s entry-extraction loop also now cleans up
  `tempDest` on any exception, not just `OperationCanceledException`. T-F565: in the merge, a staged
  folder not in `actualDest` yet moves whole by one rename (the same `moveOverride`) when no file to
  rename away is below it, no link is on its way, and its folder in `actualDest` passes down what its
  folder in staging did (`QuarantineAcl.InheritableEntries`); otherwise, or on `IOException`, it is
  merged file by file.

---

## `Archiver.Core/Services/Zip/` — T-F35 Parallel `SingleArchive` Pipeline

Gated inside `ZipArchiveService.ArchiveAsync`'s `SingleArchive` branch: below
`ParallelPipelineFileCountThreshold` (64 files), the original always-sequential
`ZipFile.Open`/`AddDirectoryToArchiveAsync`/`AddEntryFromFileAsync` code runs completely
unchanged - unless (`ZipArchiveService.UsesParallelWriter`) a password or Fastest is set, a file is
over 1 MiB (T-F597: deflated, or at NoCompression stored, through the chunks, T-F598), or, at a level
other than NoCompression, at least 8 MiB lie beside the largest file and the source and destination
disks report no seek penalty (T-F352; `IO/DiskSeekPenalty`, which answers false for a spinning disk,
a network share and a disk that does not answer). On a disk that reports a seek penalty the writer reads its
large files one at a time (T-F359, `CompressionSettings.OneLargeFileAtATime`; same archive
bytes), and its small ones too: the producer reads each under the same gate and a worker compresses
it from memory (T-F595; a worker never waits on the gate). Above it, archiving routes into this subsystem instead — see `DECISIONS.md`'s T-F35
entry (and its follow-up entries) for the full design rationale (why `ZipArchive` can't be
reused for the write side once gated, the Option A/B trade-off, the temp-file-compression
redesign that removed the original design's file-size ceiling, and the real bugs the test suite
caught along the way).

Every non-placeholder file is compressed in parallel now, regardless of size — small files
(≤1 MiB) fully in memory, everything else via a private per-worker temp file (bounded memory
either way: a `byte[]` capped at 1 MiB, or a fixed copy-buffer streamed to disk, never O(file
size) in RAM). There is no longer a "some files skip the parallel path" case.

```csharp
// FileWorkItem.cs — one unit of work, in the exact final ZIP entry order
internal readonly record struct FileWorkItem(
    string SourcePath, string EntryName, FileWorkKind Kind, long FileSize, DateTime LastWriteTime);
internal enum FileWorkKind { File, DirectoryPlaceholder }

// WorkItemEnumerator.cs — deterministic, lazy; reshapes AddDirectoryToArchiveAsync's recursive
// walk into a flat IEnumerable<FileWorkItem>, preserving T-F31/T-F32 order, T-F30 collision
// renaming (reuses ZipArchiveService.GetUniqueEntryName, widened to internal), T-F66 empty-dir
// placeholders, T-F23 reparse-point skip, T-F75 fixed rootDir. Uses DirectoryInfo.EnumerateFiles()/
// EnumerateDirectories() (not the plain string-path overloads) so Length/LastWriteTime/Attributes
// come from the same FindNextFile data the enumeration already read — zero extra stat calls.
internal static class WorkItemEnumerator
{
    public static IEnumerable<FileWorkItem> Enumerate(
        IReadOnlyList<string> sortedSourcePaths, SourceEntryNames names, // T-F414/T-F410: entry names, the filter
        Action<SkippedFile> reportSkipped, Action<ArchiveError> reportError);
}

// WorkResult.cs — outcome of processing one FileWorkItem, consumed strictly in enqueue order.
// Compressed: a file of at most 1 MiB, whole in memory. Chunk (T-F597): one chunk of a larger
// file, deflated or stored; its last carries the handle the file was read through (Source,
// T-F602), which the merge closes once the entry is written.
internal enum WorkResultKind { Compressed, DirectoryPlaceholder, Error, Chunk }
internal sealed record WorkResult { /* Kind + payload; static WorkResult.For*() factories */ }

// ZipEntryCompressor.cs — compresses a file's bytes fully into memory through a DeflateEncoder
// (no ZipArchiveEntry involved), for the in-memory (≤1 MiB) parallel path; the parallel run passes
// a deflater from its DeflateEncoderPool (T-F318), other callers get a fresh one.
internal readonly record struct CompressedEntryData(
    byte[] CompressedBytes, uint Crc32, long UncompressedLength, ushort Method);
internal static class ZipEntryCompressor
{
    public static CompressedEntryData Compress(Stream sourceStream, CompressionLevel compressionLevel,
        string? password = null, DeflateEncoderPool.Deflater? deflater = null);
}

// DeflateEncoderPool.cs — T-F318: the deflaters of one parallel run (Rent/Return, disposed with
// the run); at most the windows of the archives sharing it, since each archive's compute gate
// bounds concurrency.
// Each deflater scrubs its window between entries, since Reset() alone is not a fresh encoder
// (T-F499). One archive per item shares one pool across the run's archives (T-F497).
internal sealed class DeflateEncoderPool : IDisposable

// ParallelSingleArchiveWriter.cs — dispatch/drain orchestration
internal static class ParallelSingleArchiveWriter
{
    public const long InMemoryCompressByteThreshold = 1L * 1024 * 1024; // 1 MiB — a file at most
        // this size is read whole into memory (T-F602: never more, its error otherwise); a larger one
        // goes through the chunks (T-F597).
    public static int ComputeWindowCapacity(); // Clamp(ProcessorCount, 2, 16)
    public static int ComputeWindowCapacity(int maxThreads); // T-F411: min(N, 16), or the above when N <= 0

    // Returns the entries written (T-F497: the caller commits without reopening the zip).
    // settings.Deflaters (T-F497): a pool the caller owns and shares across archives of one run,
    // never disposed here, refused when its level is not settings.Level; null builds one per call.
    // settings.LargeFileGate (T-F497): likewise the run's one-large-file-at-a-time gate (T-F359).
    public static Task<int> WriteAsync(
        string tempPath, IReadOnlyList<string> sortedSourcePaths, CompressionSettings settings,
        long totalBytes, ReportCallbacks callbacks,
        IProgress<ProgressReport>? progress, CancellationToken cancellationToken);

    // Decoupled from real compression so whitebox tests can inject a controllable in-memory
    // compressor — see ParallelSingleArchiveWriterTests (including the whitebox test that caught a
    // real "bounded channel alone doesn't bound concurrency" bug). chunked: null in those tests.
    internal static Task<int> RunPipelineAsync(
        string tempPath, IEnumerable<FileWorkItem> items,
        Func<FileWorkItem, CancellationToken, Task<WorkResult>> compressInMemory,
        int windowCapacity, long totalBytes, IProgress<ProgressReport>? progress,
        Action<ArchiveError> reportError, CancellationToken cancellationToken,
        PauseGate? pause = null, // T-F578: awaited by the drain between entries and by ZipEntryWriter's copies
        ChunkedDeflate? chunked = null); // T-F597: what a file over 1 MiB needs to go through the chunks
}

// ZipEntryWriter.cs — hand-rolled ZIP container writer (local file header/central directory/
// EOCD, conditional Zip64 — never "always on", see DECISIONS.md). Owns the whole output file
// once gated; a ZipArchive and this writer never share one output stream. The write methods take
// crc/compressed/uncompressed size fully known upfront, except a streamed entry (T-F597): its
// local header is written with CRC and compressed size 0 and rewritten once the last chunk is in
// (the output is always a seekable file).
internal sealed class ZipEntryWriter : IAsyncDisposable
{
    internal const ushort StoredMethod = 0;
    internal const ushort DeflateMethod = 8;
    internal static ushort SelectMethod(CompressionLevel compressionLevel);

    public ZipEntryWriter(string path);
    public int EntryCount { get; }
    public Task WriteCompressedEntryAsync(string entryName, CompressedEntryData data, DateTime lastWriteTime, CancellationToken ct); // in-memory byte[]
    // T-F357, T-F602: T-F299's fallback for a file its chunks did not shrink, copied from the handle
    // the chunks were read through; the header comes first, so a source that changed throws.
    public Task WriteStoredEntryFromSourceAsync(string entryName, Stream source, long size, uint crc32,
        DateTime lastWriteTime, CancellationToken ct);
    public Task WriteDirectoryPlaceholderAsync(string entryName, DateTime lastWriteTime, CancellationToken ct);
    // T-F597: one entry in chunks, deflated or (T-F598) stored; T-F599: with a password one AE-2
    // stream (WinZipAesEncryptStream) from the first chunk to the last. Zip64 in the local header by
    // StreamedNeedsZip64: a stored entry's size, or a deflated one's size or Deflate bound, plus the
    // AES overhead when encrypted, reaching 4 GiB. Finish takes the compressed size from what was
    // written; Abandon drops the AES keys (Discard, no authentication code) and truncates back to
    // the header (a file that changed, T-F299).
    internal void BeginStreamedEntry(string entryName, DateTime lastWriteTime, long uncompressedSize, ushort method, string? password = null);
    internal static bool StreamedNeedsZip64(ushort method, long uncompressedSize, bool isAesEncrypted);
    internal Task AppendStreamedAsync(ReadOnlyMemory<byte> deflated, CancellationToken ct);
    // T-F299 with a password: Stored+AES from the source, header after the data; returns the error
    // of a source that changed or (T-F602) failed to read (the entry cut back), null when written;
    // a failure writing the archive throws.
    internal Task<Exception?> WriteEncryptedStoredEntryFromSourceAsync(string entryName, Stream source, long size,
        uint crc32, DateTime lastWriteTime, string password, CancellationToken ct);
    internal void FinishStreamedEntry(uint crc32);
    internal void AbandonStreamedEntry();
    public ValueTask DisposeAsync(); // writes central directory + EOCD (+ Zip64 if needed)
}

// DosDateTime.cs — MS-DOS date/time packing, byte-identical to ZipArchiveEntry's own encoding
// (verified by a dedicated test that compares against a real ZipArchiveEntry-written header).
internal static class DosDateTime
{
    public static uint Encode(DateTime dateTime);
    public static DateTime Decode(uint packed);
}
```

`Archiver.Core.IO.Crc32` gained an `Accumulator` struct (incremental CRC-32 — `Update(ReadOnlySpan<byte>)`/
`Finish()`) alongside its existing whole-stream `Compute(Stream)`, so uncompressed bytes can be
hashed in the same single read pass as compression instead of a second full file read.

**Nothing beside the archive (T-F602).** Up to T-F599 a file over the in-memory threshold was
compressed into a chunk file in a hidden `.pakko-tmp-` folder beside the temporary archive, then
copied in; T-F597..T-F599 moved every such file onto the chunks in memory, and T-F602 removed the
last users (a file that shrank to 1 MiB or less between the walk and its open now takes the
in-memory path) along with the folder, the chunk file's free-space check and its cleanup. The
`.pakko-tmp-` prefix stays in `ArchiveTempFile`'s sweep, for folders older builds left. The history
is in `DECISIONS.md`, "T-F35" and "T-F602".

---

## FileHashService — Current Signature (T-F128)

Static, stateless — mirrors `ArchiveNaming`/`ArchiveFormatRegistryNames`'s "no DI needed" shape,
not a constructor-injected service. Consumed directly by `Archiver.Shell.ShellCommands.HashAsync`
(the Explorer context-menu's "Хеш-суми" submenu — see `ExplorerCommands.cpp`'s `HashCommand`).

```csharp
// Models/HashAlgorithmKind.cs
public enum HashAlgorithmKind { Crc32, Sha256 }

// Services/FileHashService.cs
public sealed record HashEntry(string SourcePath, string? Hash, string? Error);
public sealed record FolderHashSummary(string DataSum, string NamesSum, int FileCount, long TotalBytes); // TotalBytes: T-F128 follow-up

public sealed class HashResult
{
    public IReadOnlyList<HashEntry> Entries { get; init; }
    public FolderHashSummary? Folder { get; init; } // non-null only for a single-folder input
}

public static class FileHashService
{
    public static Task<HashResult> ComputeAsync(
        IReadOnlyList<string> paths,
        HashAlgorithmKind algorithm,
        IProgress<ProgressReport>? progress,
        CancellationToken ct);
}

// IO/HashDigestAccumulator.cs (internal — NanaZip-compatible combine algorithm, see
// DECISIONS.md's T-F128 entry for the full byte-level derivation against real NanaZip source)
internal sealed class HashDigestAccumulator
{
    public HashDigestAccumulator(int digestSize);
    public void Add(ReadOnlySpan<byte> itemDigest);
    public string ToDisplayString(); // e.g. "3B4FE1AC-00000001" once 2+ items are combined
}
```

**Branching in `ComputeAsync`:** exactly one folder path → recursive whole-tree hash with a
combined `Folder` summary (DataSum always NanaZip-exact regardless of nesting; NamesSum exact per
file, but omits each subfolder object's own contribution — see `DECISIONS.md`). Anything else
(one or more files, or a folder mixed into a larger selection) → each path hashed independently
into `Entries`, `Folder` stays `null`; a folder encountered in this branch is recorded as a
skipped `HashEntry`, not summed.

---

## Dependency Injection & Startup

> Merged in from the former `BOOTSTRAP.md` (2026-07-05) — same content, one owner.

```csharp
// App.xaml.cs — ConfigureServices()
GroupPolicyOptions policy = GroupPolicyService.Load();
services.AddSingleton(policy);
services.AddSingleton<ILogService, LogService>();
services.AddSingleton<IArchiveService, ZipArchiveService>();
services.AddSingleton<OperationIndicator>();   // T-F432: DialogService and MainViewModel feed it
services.AddSingleton<IDialogService, DialogService>();
var tarService = new TarSandboxedService(policy);
Task<TarCapabilities> tarProbe = Task.Run(tarService.DetectCapabilitiesAsync);
services.AddSingleton<ITarService>(tarService);
// T-F342/T-F403: the 7z-writer answer and the readable formats go to TarCapabilitySnapshot's file,
// which the Explorer menu reads (fire and forget; TryRecord never throws).
_ = Task.Run(async () => TarCapabilitySnapshot.TryRecord(
    policy, await tarService.AskSevenZipWriterAsync().ConfigureAwait(false), await tarProbe.ConfigureAwait(false)));
services.AddSingleton<TarCapabilities>(_ => tarProbe.GetAwaiter().GetResult());
services.AddSingleton<IExtractionRouter, ExtractionRouter>();
services.AddSingleton<IArchiveListingRouter, ArchiveListingRouter>();
services.AddSingleton<IArchiveCreationRouter, ArchiveCreationRouter>();
// T-F275 step 4c: repair and the PAR2 lookups, with the router the Test button uses.
services.AddSingleton<IRecoveryService>(sp => new RecoveryService(
    policy, () => Task.FromResult(sp.GetRequiredService<IExtractionRouter>())));
services.AddSingleton<IAntivirusScanService, AntivirusScanService>();
// T-F207: the owner window is read at delete time, after DialogService.SetWindow has run.
services.AddSingleton(sp => new SourceRecycler(new Win32SourceDeleteOperations(
    () => sp.GetRequiredService<IDialogService>().OwnerWindowHandle)));
services.AddTransient<MainViewModel>();
// T-F347: the tar.exe probe starts on the thread pool here and runs beside XAML loading; the
// first consumer (MainViewModel, built in MainWindow's constructor) takes its result and waits
// only if the probe is not done. Before, it ran on the UI thread (~100 ms) before any window.
// T-F51: GroupPolicyOptions is registered first so ActivatorUtilities can inject it into every
// consumer below. T-F261: the policy is a required ctor param on every engine/router — there is
// no "allow everything" default to fall back to if a registration is missing.
```

| Type | Lifetime | Reason |
|------|----------|--------|
| `GroupPolicyOptions` | Singleton, eager (`GroupPolicyService.Load()`) | One synchronous registry read at startup (T-F51); never changes mid-session |
| `LogService` | Singleton | Holds file path, lock object |
| `ZipArchiveService` | Singleton | Stateless (besides the injected `GroupPolicyOptions`) |
| `DialogService` | Singleton | Holds window reference |
| `ArchiveintGate` | Singleton, built by hand | One decision per process, the helper or tar.exe (T-F470); the same instance goes to `TarSandboxedService` and `AntivirusScanService`; its decision is logged once at startup |
| `TarSandboxedService` | Singleton, built by hand (`new TarSandboxedService(policy, gate)`) | Stateless (per-call sandbox scope, not per-instance state); built before the container so the probe can start at once (T-F347) |
| `TarCapabilities` | Singleton, factory-resolved | Probed once at startup on the thread pool (T-F48, T-F347), never changes at runtime |
| `ExtractionRouter` / `ArchiveListingRouter` / `ArchiveCreationRouter` | Singleton | Stateless — route by detected/requested format only |
| `OperationIndicator` | Singleton | One per process: the dialogs and the view model feed it, the window shows it on the taskbar button and tray icon (T-F432) |
| `RecoveryService` | Singleton, factory | Stateless; takes the same policy and `IExtractionRouter` as the Test button (T-F275) |
| `AntivirusScanService` | Singleton, factory (`TarCapabilities`, policy, the gate) | Stateless per scan; the AMSI session is per call (T-F146) |
| `SourceRecycler` | Singleton, factory | Reads the owner window at delete time, after `DialogService.SetWindow` (T-F207) |
| `MainViewModel` | Transient | Fresh state per window |

### ViewModel Resolution

```csharp
// MainWindow.xaml.cs
public MainWindow()
{
    // Tray commands (TrayOpenCommand/TrayAboutCommand/TrayExitCommand/TrayLeftClickCommand/
    // HashFilesCommand) are constructed here, before InitializeComponent() — omitted below.
    InitializeComponent();
    ViewModel = App.Services.GetRequiredService<MainViewModel>();

    // 1100x780, floor 900x780 via OverlappedPresenter.PreferredMinimumWidth/Height — re-tuned
    // twice by T-F106; see DECISIONS.md's T-F106 entry for the full before/after account. Not
    // 800x700 — that size predates T-F105/T-F106 and could clamp the file table to zero height.
    this.AppWindow.Resize(new Windows.Graphics.SizeInt32(1100, 780));
    if (this.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
    {
        presenter.PreferredMinimumWidth = 900;
        presenter.PreferredMinimumHeight = 780;
    }

    // Title bar shows the running assembly's own file-write timestamp, not a static "Pakko" or a
    // manually-bumped version — makes every on-device screenshot self-certifying proof a fresh
    // Deploy.ps1 build is actually installed (see CLAUDE.md's "never trust build logs alone" note).
    var buildTime = System.IO.File.GetLastWriteTime(
        System.Reflection.Assembly.GetExecutingAssembly().Location);
    this.AppWindow.Title = $"Pakko — build {buildTime:yyyy-MM-dd HH:mm:ss}";

    this.AppWindow.SetIcon("Assets/Square44x44Logo.ico");
    this.Activated += OnFirstActivated;
    RootGrid.Loaded += RootGrid_Loaded;
    this.Closed += (_, _) =>
    {
        TrayIcon.Dispose();
        ActivationGate.Cancel();
        PreviewCache.DeleteAll();      // T-F97
        NestedArchiveCache.DeleteAll(); // T-F98
    };
}
```

`ActivationGate` (`DeferredActionGate`, `Archiver.App.Core`) defers File/Protocol-activation
mutations (`FileItems`, `IsBrowsingArchive`) until after `RootGrid`'s first `Loaded`/layout pass —
mutating them synchronously right after `Activate()` realizes `ListView` containers against an
incomplete layout, leaving rows permanently blank (T-F106).

### Rules

- Never call `new ZipArchiveService()` outside `ConfigureServices()`
- Never access `App.Services` from inside `Archiver.Core`
- `Archiver.Core` has zero references to any app service

---

## Layer Additions by Version (v1.2+, all shipped)

Each subsection records what a version added; later changes are noted in place or in `DECISIONS.md`.

### v1.2 — Shell Extension

`Archiver.Shell` (net11.0-windows, WinExe) is included in the MSIX package. Since T-F268 it shows
each operation in the `Archiver.OperationUi` window over a pipe, and falls back to the in-process
`IProgressDialog` COM object (`NativeProgressDialog.cs`) only when that window cannot run.

The T-F61 command list below is the v1.2 state; the current commands and every enable/visibility
condition: `DIAGRAMS.md`'s diagram 1.

**T-F61 — `Archiver.ShellExtension` (in-process COM DLL, C++/WRL):**
- One registered CLSID: `PakkoRootCommand` (`1EABC7CE-20A4-48EE-A99F-43D4E0F58D6A`), `ThreadingModel STA`
- Sub-commands (`BrowseCommand`, `ExtractDialogCommand`, `ExtractHereCommand`, `ExtractFolderCommand`,
  `CompressDialogCommand`, `ArchiveCommand`, `TestCommand`) returned at runtime via
  `IExplorerCommand::EnumSubCommands` — not separately registered in the manifest
- Selection logic in `EnumSubCommands` (order mirrors NanaZip's real `ContextMenu.cpp`: `BrowseCommand`
  ("Open") first, mirroring NanaZip's own `kOpen`-before-`kExtract` order (T-F03) — a separate,
  coexisting command, not a replacement for `ExtractDialogCommand`; dialog command before its
  one-click sibling in each group; `TestCommand` always last per Pakko's own
  primary-actions-before-diagnostic rule, `CLAUDE.md`): `BrowseCommand` shown only for a single-item
  selection that's a supported archive (`paths.size() == 1 && AllPathsAreSupportedArchive`);
  `ExtractDialogCommand`/`TestCommand` shown
  whenever selection contains ≥1 `.zip` (`AnyPathIsZip`); `ExtractHereCommand`/`ExtractFolderCommand`
  shown only when all paths are `.zip` (`AllPathsAreZip`); `CompressDialogCommand` always shown;
  `ArchiveCommand` shown unless all paths are `.zip`
- `Invoke` launches `Archiver.Shell.exe` via `CreateProcess` with the correct argument set —
  dialog commands (T-F63) use `--open-ui --extract`/`--open-ui --archive` to route through
  a Launch activation of `Archiver.App` (`AppLauncher`, T-F232) instead of running silently
- Registered via `com:SurrogateServer` in `Package.appxmanifest` — `com:Path` must be a **child
  element** of the server, not a `Path` attribute on `com:Class` (see `DECISIONS.md`); requires
  `MinVersion="10.0.18362.0"` (Windows 10 1903) or higher in `TargetDeviceFamily`
- Rejected alternative: out-of-process COM EXE server inside `Archiver.Shell.exe` — an
  in-process DLL has lower latency and needs no `LocalServer32` infrastructure; see
  `DECISIONS.md` for the full rationale and the crash-isolation risk this accepts

### v1.3 — ITarService Layer

New interface and implementation in `Archiver.Core`:

```csharp
// Models/TarCapabilities.cs
public sealed record TarCapabilities
{
    public bool SupportsRar { get; init; }
    public bool Supports7z { get; init; }
    public bool SupportsZstd { get; init; }
    public bool SupportsXz { get; init; }
    public bool SupportsLzma { get; init; }
    public bool SupportsBz2 { get; init; }
    public bool SupportsGzip { get; init; } = true;   // T-F403: zlib built in
    public bool SupportsBuiltInReaders { get; init; } // T-F442: ISO 9660, cpio, ar, .Z
    public bool SupportsCab { get; init; }            // T-F442
    public bool SupportsLzip { get; init; }           // T-F442
    public string Version { get; init; } = string.Empty;
}
```

```csharp
// Interfaces/ITarService.cs
public interface ITarService
{
    Task<TarCapabilities> DetectCapabilitiesAsync();
    // T-F450: the same probe, asked again with the 7z writer probe's patience when it gave no
    // version, and kept once it did; default: DetectCapabilitiesAsync. PakkoServices uses it.
    Task<TarCapabilities> KnownCapabilitiesAsync();
    // T-F342: runs tar.exe's 7z writer once (an empty archive to stdout) and keeps the answer;
    // false under DisableTarExtraction or when tar.exe cannot read 7z. See "Creating 7z" below.
    Task<bool> CanCreateSevenZipAsync(CancellationToken cancellationToken = default);

    // What tar.exe answered: true, false, or null for no answer (a timeout, a failed start).
    // No answer is asked once more, is not kept, and is not "no". Default: the answer above.
    Task<bool?> AskSevenZipWriterAsync(CancellationToken cancellationToken = default);

    // T-F397: tar.exe reads every entry inside the sandbox and writes nothing ("-x -O"), after
    // extraction's own pre-scan. A pass in a format whose contents tar.exe does not verify
    // carries a TestedStructureOnly warning. Never throws, except on cancellation. T-F410:
    // entryFilter has tar.exe read only the files it passes ("-T" or "-X", the shorter list);
    // nothing passing runs no tar.exe and carries no warning. T-F583: pause stops the reading where
    // .NET reads the archive (T-F579); tar.exe and the helper await no gate.
    Task<ArchiveResult> TestAsync(
        IReadOnlyList<string> archivePaths,
        IProgress<ProgressReport>? progress = null,
        Func<string, bool, bool>? entryFilter = null,
        PauseGate? pause = null,
        CancellationToken cancellationToken = default);

    Task<ArchiveResult> ExtractAsync(
        ExtractOptions options,
        IProgress<ProgressReport>? progress = null,
        CancellationToken cancellationToken = default);

    // T-F05: built on the RunTarAsync primitive (-tf + -tvf) — deliberately does NOT reuse
    // ScanForUnsafeEntriesAsync's pre-scan; listing must never be gated on a policy that only
    // matters once bytes are about to be written to disk.
    Task<ArchiveListResult> ListEntriesAsync(
        string archivePath,
        CancellationToken cancellationToken = default);

    // T-F105 (v1.4): archive CREATION, not extraction — deliberately unsandboxed (trusted local
    // input, not an untrusted archive; see SECURITY.md's tar.exe Trust Model).
    Task<ArchiveResult> CompressAsync(
        ArchiveOptions options,
        IProgress<ProgressReport>? progress = null,
        CancellationToken cancellationToken = default);
}
```

`ExtractAsync` takes the same `IProgress<ProgressReport>` as `CompressAsync` and
`IArchiveService.ExtractAsync` (T-F142; the `IProgress<int>` it had before is in `DECISIONS.md`'s
T-F142 entry), so `IExtractionRouter` passes `progress` straight through. For a single-archive
extraction `TarSandboxedService` reports real `BytesTransferred`/`TotalBytes`/`CurrentFile` from a
poll of the sandboxed quarantine directory: tar.exe runs inside the AppContainer there, with no
per-entry stderr line to hook as archiving has (T-F140). **T-F306 (2026-10-01):** with ZIP and tar-family archives in one selection,
`ExtractionRouter` wraps `progress` per engine: each gets a slice of the percent sized by the
archives' sizes on disk, and tar's bytes continue after ZIP's total; a selection of one kind
passes through untouched.

Implementation: `TarSandboxedService` in `Archiver.Core/Services/` (it replaced `TarProcessService`
outright in T-F52).

- Always invokes `C:\Windows\System32\tar.exe` (absolute path)
- Quarantine/staging: same pattern as T-F26/T-F27 (temp dir on same disk, atomic move)
- Whole-archive pre-scan (T-F49) runs before `-xf`: `tar -tf`/`-tvf` reject the archive outright
  if any entry name is unsafe or any entry is a symlink/hardlink/device — see DECISIONS.md's
  T-F49 entry for why post-extraction validation alone isn't sufficient
- Post-extraction validation: ADS, reserved names, reparse points — via `ArchiveEntrySecurity`
  (`Archiver.Core/Services/ArchiveEntrySecurity.cs`), a shared internal static class also used by
  `ZipArchiveService`, so this checklist can't drift between the two extractors
- MOTW propagation: copies `Zone.Identifier` ADS from archive to each extracted file (also via
  `ArchiveEntrySecurity`)

`DetectCapabilitiesAsync` (T-F48) runs `tar.exe --version` and delegates parsing to
`TarVersionParser.Parse(string)` in `Archiver.Core/Services/TarVersionParser.cs` — pulled into
its own class so format detection is unit-testable without launching a process, the same
rationale as `Archiver.Shell`'s `ShellArgumentParser` (T-F57). `Supports7z`/`SupportsRar` are
gated on libarchive >= 3.7.0.

DI registration:

```csharp
services.AddSingleton<ITarService>(tarService);   // TarSandboxedService, see "Dependency Injection & Startup"
services.AddSingleton<TarCapabilities>(_ => tarProbe.GetAwaiter().GetResult());
services.AddSingleton<IExtractionRouter, ExtractionRouter>();
services.AddSingleton<IArchiveListingRouter, ArchiveListingRouter>(); // T-F05
services.AddSingleton<IArchiveCreationRouter, ArchiveCreationRouter>(); // T-F105
```

### v1.3 — IExtractionRouter (T-F85)

`MainViewModel`/`Archiver.Shell` don't call `IArchiveService`/`ITarService` directly for
extraction — both go through `IExtractionRouter`, which splits a mixed selection by format and
merges the results:

```csharp
// Interfaces/IExtractionRouter.cs
public interface IExtractionRouter
{
    Task<ArchiveResult> ExtractAsync(
        ExtractOptions options,
        IProgress<ProgressReport>? progress = null,
        CancellationToken cancellationToken = default);

    // T-F261: same classifier as ExtractAsync. ZIP paths go to IArchiveService.TestAsync and
    // (T-F397) tar-family paths to ITarService.TestAsync, ZIP first, in one climb of the
    // progress; policy/capability refusals are skipped with their own reason.
    // T-F275 step 3, verifyRecoveryData (opt-in; pakko t sets it): each archive is also checked
    // against a PAR2 set next to it (RecoveryTestStep), a .par2 path stands for the archive its
    // set protects, and an archive that tests intact while its set disagrees gets a DoesNotMatch
    // warning (a set left from an earlier version), not damage. T-F397: that holds only for a
    // test that verified the contents (a ZIP, a 7z, tar.xz/bz2/zst); a pass that carries
    // TestedStructureOnly does not count, and that warning is dropped for an archive its set
    // could check, since the set compared every byte. Under DisableRecoveryData no set is looked for and a
    // .par2 path is an error. T-F410: entryFilter goes to both engines; a filtered test never
    // counts as the archive passing its own test for a recovery set. T-F578: pause goes to the
    // ZIP engine only; tar.exe, the helper and the recovery check await no gate.
    Task<ArchiveResult> TestAsync(
        IReadOnlyList<string> archivePaths,
        IProgress<ProgressReport>? progress = null,
        Func<PasswordPromptInfo, Task<PasswordDecision>>? resolvePasswordAsync = null,
        bool verifyRecoveryData = false,
        Func<string, bool, bool>? entryFilter = null,
        PauseGate? pause = null,
        CancellationToken cancellationToken = default);
}
```

Implementation: `ExtractionRouter` in `Archiver.Core/Services/`. Classifies every
`ArchivePaths` entry via `ArchiveFormatDetector.Detect` (magic-byte only — ZIP/gzip/bzip2/
RAR/7z/xz/zstd via header bytes, plain `.tar` via the `ustar` string at offset 257; an `.lzma`
name with a valid LZMA properties byte when the bytes name nothing, T-F398), routes
ZIP to `IArchiveService` and tar-family formats `TarCapabilities` reports supported to
`ITarService` (both sub-calls get `OpenDestinationFolder = false` — the router opens it itself,
once, after merging), and merges both `ArchiveResult`s. **T-F142 correction:** no adapter step
exists any more — `ITarService.ExtractAsync` takes `IProgress<ProgressReport>?` directly (see the
correction note above), so `progress` passes straight through. The one exception: for a MIXED
selection (both a zip and a tar-family path in the same call), `progress` is passed to tar only
when `zipPaths` is empty — otherwise each sub-service would independently believe itself "the
sole archive" (each only sees its own bucket's count) and both would run a real 0→100 climb,
visibly dipping the dialog back down when tar's climb restarts after zip's already finished. ZIP's
own pass-through stays unconditional (pre-existing, zip always runs first). A tar-family format
the installed tar.exe doesn't support becomes a `SkippedFiles` entry with a specific reason, not a
generic message.

`ZipArchiveService.GetKnownArchiveReason` is deliberately not refactored to share
`ArchiveFormatDetector` — see `DECISIONS.md`-equivalent reasoning in `TASKS_DONE.md`'s T-F85 entry
(opposite polarity, not behavior-equivalent).

### v1.4 — AppContainer Sandbox for tar.exe

**Status: implemented (T-F52 Phase 1, steps 1–11 of 13 complete 2026-07-14) — `TarSandboxedService`
is real, shipping code, not a design description.** It implements `ITarService`, replacing
`TarProcessService` (deleted outright, not kept as a fallback — fail-closed posture, see
`TASKS_DONE.md`/`DECISIONS.md`'s T-F52 entries). Mechanism is an **AppContainer**, not a Low-IL
restricted token (superseded design, see `DECISIONS.md`'s T-F52 tradeoff entry — network isolation
falls out of AppContainer's empty capability list for free, avoiding a global firewall rule). DI
swap touches three call sites, not one — `Archiver.App/App.xaml.cs`, `Archiver.Shell/Program.cs`
(no DI container there, a direct `new`), and `SkipIfFormatUnsupportedAttribute.cs` (test infra):

```csharp
services.AddSingleton<ITarService, TarSandboxedService>(); // was TarProcessService
```

`src/Archiver.Core/Services/Sandbox/` — single-concern classes, no P/Invoke god-class:
`SandboxHandles.cs` (`SafeHandle` types), `AppContainerProfile.cs`, `QuarantineAcl.cs`,
`SandboxJobObject.cs`, `SandboxedProcessLauncher.cs` + `ProcessLaunchOptions.cs`,
`LaunchAttributeList.cs`, `TarCommandLineEncoding.cs`,
`TarSignatureVerifier.cs`, and `TarSandboxScope.cs` — the disposable orchestration class every
sandboxed tar.exe run goes through (`ListAsync`/`ExtractAsync`), tying profile + ACL + the open
archive + Job Object + signature check together per archive operation.
`ISandboxedArchiveReader.cs` (T-F470) is the one handler every list, extract, Test and antivirus
scan of a tar-family archive reads through: `ListAsync` (browsing, never refuses), `ScanAsync`
(the T-F49 pre-scan), `SelectForExtractAsync`, `ExtractAsync` (files to move with the path each
lands at, folder entries, the T-F462 count), `ExtractForScanAsync` (files with the entry name a
finding names), `TestAsync`; `OpenAsync` picks the backend: the archive helper when given a
`HelperSetup` (helper path, probe results; tests) or when the process's `ArchiveintGate` chose it,
and the format is one it reads (`HelperFormats`); tar.exe otherwise. `OpenAsync` is the one place
the gate is asked (`SandboxedReaderOwnerTests`).
`ArchiveintGate` (public, one per process): `new ArchiveintGate(policy)` looks for the helper in
`AppContext.BaseDirectory`; `DecideAsync()` returns the `ArchiveintDecision` (`UsesHelper`,
`DllVersion`, `Cause`, `Describe()` - the line the App logs and `pakko i` prints), made on the first
call on the gate's own 30-second timeout, never a caller's token, and kept for the process. Wiring:
`TarSandboxedService(policy, gate)` and `AntivirusScanService(tarCapabilities, policy, gate)`;
`PakkoServices.Create` builds one gate for its services and exposes `GetTarReaderAsync()`. `TarExeReader.cs` is the tar.exe backend and the only home of what knows how
tar.exe lists, names and writes entries (`AsTarExeWrites`, `TarNames.Judge*`, the first-copy
pass). `HelperReader.cs` is the helper's backend: entries by index, their data read from a pipe and
written by Pakko under their exact names (T-F658), every run checked against the scan's listing, the
selection and the bytes that came; only it reads the helper's lines (`ArchiveHelperOutput`), and only
`TarSandboxScope` launches the helper (`RunHelperAsync`; `RunIntoPipeAsync` for a run that sends data). `SandboxedReaderOwnerTests` keeps both so. Placement, the bomb gate, staging and commit,
MOTW and the AMSI scan stay in `TarSandboxedService`/`AntivirusScanService`. Fix phase 4 (2026-09-25)
removed `QuarantineStaging.cs` (hardlink staging, T-F233) — see `DECISIONS.md`'s fix-phase-4 entry.

P/Invoke surface:
- `CreateAppContainerProfile`/`DeleteAppContainerProfile` — T-F523: one profile per scope,
  `Pakko.Tar.<24 hex>` (`TarSandboxScope.SandboxNameFor`; a packaged process takes at most 50
  characters), the owner tag as its display name, created new (an existing name throws) and deleted
  with the scope; a killed run's profile is swept once per process through the
  `AppContainer\Mappings\<SID>` and `Mappings\<package SID>\Children\<SID>` `Moniker` and
  `DisplayName` values (`AppContainerProfile.SweepStale`, the owner tag read as `TempOwner` reads it). Until v1.10 every scope shared one profile, `Pakko.TarSandbox`
  (T-F52), and processes in one AppContainer open each other with every right
- `PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES` + `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` +
  `PROC_THREAD_ATTRIBUTE_MITIGATION_POLICY` (`LaunchAttributeList`, built per launch) — the
  AppContainer SID with an empty capability list (no network), the exact handles the child may
  inherit (its stdin and its own two pipe write ends, T-F244 item 5), and on every launch
  `BLOCK_NON_MICROSOFT_BINARIES_ALWAYS_ON`: only Microsoft-signed DLLs map into the child (T-F580).
  Every tar.exe and archive helper launch — sandboxed runs, archive creation, the
  startup `--version` probe — goes through `SandboxedProcessLauncher`
- `WideCharToMultiByte(CP_ACP, WC_NO_BEST_FIT_CHARS)` round trip (`TarCommandLineEncoding`) —
  every tar.exe argument must survive the ANSI command-line conversion unchanged (T-F266)
- `SetEntriesInAclW`/`SetNamedSecurityInfoW` — grants the AppContainer SID access to Pakko's own
  quarantine folders only: `out\` = Modify (`0x1301BF`), the quarantine root = traverse/list/read
  attributes; no folder above a quarantine root gets an entry (an AppContainer token keeps "Bypass
  traverse checking", T-F524). Never an ACE on the user's archive
- `CreateDirectoryW` with a security descriptor from `ConvertStringSecurityDescriptorToSecurityDescriptorW`
  (`QuarantineAcl.CreatePrivateFolder`, T-F524): a quarantine root next to a destination is born
  with a protected DACL (the user, SYSTEM, Administrators), nothing inherited from the destination
- `GetVolumeInformationByHandleW`, `GetFinalPathNameByHandleW(VOLUME_NAME_GUID)`, `GetDriveTypeW`
  (`QuarantineLocation`, T-F524): whether the destination's nearest existing folder is on another
  fixed local volume than `%TEMP%` that keeps permissions, asked of a handle to it
- `ReOpenFile` — each tar.exe run reads the archive from its own synchronous handle to the file
  the scope holds open, inherited as stdin (`-f -`)
- `CreateJobObject`/`SetInformationJobObject`/`AssignProcessToJobObject` — `ActiveProcessLimit = 1`
  + memory/CPU limits + UI restrictions (absorbed from T-F13), plus a completion port the job
  reports an enforced limit on (T-F239)
- `WinVerifyTrust` + `CryptQueryObject`/`CryptMsgGetParam`/`CertGetNameStringW` — Authenticode
  signature + Microsoft-Organization check before every scope creation (cheap, defense-in-depth
  only, not managed `X509Certificate2` — that only extracts the embedded cert without verifying it
  against the file's actual bytes)

Flow (`TarSandboxScope.CreateAsync` + `ListAsync`/`ExtractAsync`):
1. Verify `tar.exe`'s Authenticode signature (Microsoft Organization) once per scope
2. Open the archive read-only, sharing read only, for the whole scope — nobody can write, rename
   or delete it until the scope ends, so the pre-scan and the extraction read the same bytes; a
   file another program still has open for writing is refused as "in use" (T-F233)
3. A new AppContainer profile of the scope's own, deleted with it (T-F523)
4. Create the quarantine directory, with `out\` if tar.exe extracts (the helper has no folder it may
   write in, and its scope is always in `%TEMP%`, T-F658): for an extraction whose
   destination's nearest existing folder is on another fixed local volume than `%TEMP%` that keeps
   permissions (and leaves the root short enough to be a working folder), a hidden `.pakko-sandbox-<owner>-<guid>\`
   in that folder, created with a protected DACL (T-F524, `QuarantineLocation`); otherwise
   `%TEMP%\PakkoTarSandbox\<owner>-<guid>\`. The helper's copy always runs from `%TEMP%`, from a
   folder of its own beside the quarantine, never inside it (T-F546)
5. Per tar.exe run: a fresh Job Object (`ActiveProcessLimit = 1`; memory = half the machine's
   memory within 1–4 GiB; CPU time = at least 60 minutes, plus one per 10 MB of archive;
   `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`), a fresh `ReOpenFile` handle as stdin, the quarantine
   root as current directory, `-f -` and (once decided) `--options tar:hdrcharset=UTF-8`
6. The first listing decides the tar header charset: UTF-8, or the OEM code page when tar.exe
   reports the names are not valid UTF-8 (T-F204); tar.exe's output is decoded with the system
   ANSI code page, the one its command line goes through (`TextBoundaries.TarExeOutput`, T-F465). A name
   sent back to tar.exe (`-T`, `-X`, `-q`) must go out as exactly the bytes tar.exe printed for it
   (`TarNames.FirstUnreached`), or the archive is refused; the plain listing's lines are kept for that
   (`TarPrintedNames`, T-F550) when the reader says before its scan that names will go back, else read
   by a second `-t`
   (on extraction's `-q` pass only the first copies are reported as not extracted)
7. Run tar.exe inside the AppContainer for **both** the T-F49 whole-archive pre-scan (`-t`/`-tv`)
   and the extraction (`-x -C out`). Before extraction, Pakko itself pre-creates every directory
   the archive implies (libarchive's implicit parent-directory creation fails under the
   AppContainer — see `DECISIONS.md`'s T-F52 entry)
8. After the process exits, move each file from `out\` into an `ExtractionStaging` folder on the
   destination's volume (conflicts, MOTW from the archive the user chose), then commit it with
   `CommitInto` — the same commit ZIP extraction uses (T-F263), so a cancel leaves no partial files
9. Dispose the scope: close the archive, delete the quarantine directory, release the SID handle —
   the AppContainer profile itself is **not** deleted, it persists for reuse

### v1.4 — T-F05 Archive Browser

New models in `Archiver.Core/Models/`:

```csharp
// Models/ArchiveEntryInfo.cs
public sealed record ArchiveEntryInfo
{
    public required string Path { get; init; }  // '/'-separated, no leading slash
    public long Size { get; init; }
    public long? CompressedSize { get; init; }   // null for tar-routed formats: no per-entry packed size (T-F214)
    public uint? Crc32 { get; init; }            // null for tar-routed formats — no per-entry CRC
    public DateTime? Modified { get; init; }     // tar: parsed from "-tv" by TarListingDate (T-F214), minute or date only; null if unreadable
    public bool ModifiedHasTime { get; init; } = true; // T-F335: false when tar.exe listed the year in place of the time (shown as a date alone)
    public bool IsDirectory { get; init; }
    public EntryEncryption? Encryption { get; init; } // T-F199: ZIP only, read without a password; null = format can't say
    public int? AesVersion { get; init; }            // WinZip AE-1/AE-2, null unless AES
}

// Models/EntryEncryption.cs (T-F199)
public enum EntryEncryption { None, ZipCrypto, Aes128, Aes192, Aes256, Unknown } // Unknown: bit 0 set, method unreadable

// Models/ArchiveListResult.cs
public sealed record ArchiveListResult
{
    public bool Success { get; init; }
    public IReadOnlyList<ArchiveEntryInfo> Entries { get; init; } = [];
    public string? ErrorMessage { get; init; }
}

// Models/ArchiveListSummary.cs (T-F540): how a streamed listing ended; the entries went to the callback
public sealed record ArchiveListSummary
{
    public bool Success { get; init; }
    public long Count { get; init; }
    public string? ErrorMessage { get; init; }
    public CoreText? ErrorText { get; init; }
    public static ArchiveListSummary Replay(ArchiveListResult listed, Action<ArchiveEntryInfo> onEntry);
}
```

`IArchiveService`/`ITarService` each gain:

```csharp
Task<ArchiveListResult> ListEntriesAsync(string archivePath, CancellationToken cancellationToken = default);
```

Routed by a new interface, mirroring `IExtractionRouter`'s dispatch exactly (same
`ArchiveFormatDetector`/`TarCapabilities` logic, copied rather than shared — see `DECISIONS.md`;
T-F261: now shared through `ArchiveFormatPolicy`, and T-F250: the router takes a required
`GroupPolicyOptions` — `ArchiveListingRouter(IArchiveService, ITarService, TarCapabilities,
GroupPolicyOptions)`):

```csharp
// Interfaces/IArchiveListingRouter.cs
public interface IArchiveListingRouter
{
    Task<ArchiveListResult> ListEntriesAsync(string archivePath, CancellationToken cancellationToken = default);
    Task<ArchiveListSummary> ListEntriesAsync(string archivePath, Action<ArchiveEntryInfo> onEntry, CancellationToken cancellationToken = default); // T-F540
}
```

T-F540: the streamed form is the one each engine implements; the list form collects it
(`ListingCallback.CollectAsync`). `IArchiveService` and `ITarService` have both forms too. ZIP
checks its directory (`ZipCatalog.Check`) before the first entry; tar.exe pairs each `-tv` line
with `-t`'s name at its position; the helper settles the names' code page by listings that pass
nothing on, then passes one. `ListingCallback.RunAsync` carries what the callback throws past
every reader catch and rethrows it unchanged.

Implementation: `ArchiveListingRouter` in `Archiver.Core/Services/`. `TarSandboxedService.ListEntriesAsync`
is built on the existing `RunTarAsync` primitive (`-tf` + `-tvf`), deliberately **not** reusing
`ScanForUnsafeEntriesAsync` — listing must never be gated on the security pre-scan that only
matters once bytes are about to be written to disk.

`ExtractOptions` gains one field for the archive browser's "Extract selected" command:

```csharp
public IReadOnlyList<string>? SelectedEntryPaths { get; init; }
```

Non-null/non-empty restricts extraction to just those archive-internal entry paths (a selected
folder implies its full nested contents); `null` (default) is unaffected — every existing caller
extracts everything, as before. Rides through `ExtractionRouter`'s existing
`options with { ArchivePaths = ... }` pattern for free — `ExtractionRouter.cs` itself needed zero
changes. Both `ZipArchiveService.ExtractWithSmartFolderingAsync` and
`TarSandboxedService.ExtractSingleArchiveAsync` implement the filtering; the tar side's
whole-archive pre-scan (T-F49) still runs **unconditionally** before the subset is ever computed
— see `DECISIONS.md`'s T-F05 entry for the tar.exe selective-extraction spike this was verified
against. (`TarSandboxedService` replaced `TarProcessService` outright in T-F52 — fail-closed, no
unsandboxed fallback; every reference to `TarProcessService` elsewhere in this file describes
pre-T-F52 history and is dated accordingly.)

DI registration adds:

```csharp
services.AddSingleton<IArchiveListingRouter, ArchiveListingRouter>();
```

New project `Archiver.App.Core` (plain `net10.0`, no WinUI — referenced by `Archiver.App`, tested
by `Archiver.App.Core.Tests`) holds the App-layer model and the flat-to-tree helper:

```csharp
// Archiver.App.Core/ArchiveEntryViewModel.cs
public sealed record ArchiveEntryViewModel
{
    public required string FullPath { get; init; }
    public required string Name { get; init; }
    public required bool IsFolder { get; init; }
    public long Size { get; init; }
    public long? CompressedSize { get; init; }
    public uint? Crc32 { get; init; }
    public DateTime? Modified { get; init; }
    public bool ModifiedHasTime { get; init; } = true; // T-F335: false -> ModifiedDisplay is the date alone

    // T-F98: true only for a nested-archive row where drilling in would exceed
    // NestedArchivePolicy.MaxDepth — the one case where double-clicking an archive entry does
    // NOT transparently drill in. Drives the Icon property's View-vs-Hide glyph choice (T-F110).
    public bool NestedDepthLimitReached { get; init; }

    // + ModifiedDisplay/SizeDisplay/CompressedSizeDisplay/CrcDisplay/Icon computed properties
}

// Archiver.App.Core/ArchiveTreeIndex.cs
public static class ArchiveTreeIndex
{
    public static ArchiveTree Build(IReadOnlyList<ArchiveEntryInfo> flatEntries);

    public sealed class Builder // T-F535: fed by the streamed listing
    {
        public void Add(ArchiveEntryInfo entry);
        public EncryptionSummary Encryption { get; }
        public ArchiveTree ToTree(); // sorts: N log N, off the UI thread
    }
}

public sealed class ArchiveTree
{
    public bool TryGetChildren(string folderPath, out IReadOnlyList<ArchiveEntryViewModel> children);
}
```

T-F535: the tree keeps one 48-byte row and one sorted position an entry (the entry's own path
string, no node or dictionary per folder). Positions are sorted by the path (a leading '/' left
out), then archive order, so a folder's subtree is one range found by binary search; implied
folders (ZIP archives commonly have no directory entries) are made from the first entry below
them. A folder's rows are made on its first visit only, and cached (T-F237). `MainViewModel`
streams the listing into a `Builder` and drops it if the listing fails.

`MainViewModel` (`Archiver.App`) gains an `IArchiveListingRouter` constructor dependency plus
browser state (`IsBrowsingArchive`, `BrowsedArchivePath`, `CurrentFolderPath`,
`CurrentFolderEntries`, `BreadcrumbSegments`, `SelectedBrowserEntries`) and commands
(`EnterBrowseModeAsync`, `NavigateIntoFolder`/`NavigateToBreadcrumbSegment`,
`NavigateUpOrExitBrowserCommand`,
`ExtractSelectedFromBrowserCommand`/`ExtractAllFromBrowserCommand`/`ExtractSingleBrowserEntryAsync`).
The Extract-related commands all funnel through a shared private
`RunExtractAsync(archivePaths, selectedEntryPaths)` that the pre-existing whole-archive
`ExtractCommand` was refactored to call too — the `IsBusy`/progress/stopwatch/bomb-confirm/
summary-dialog/cleanup sequence is identical for both; only `ArchivePaths` and
`SelectedEntryPaths` differ. `NavigateUpOrExitBrowserCommand` (added in a follow-up round, same
day) replaced the standalone `ExitBrowseModeCommand`/Close button entirely: it steps up one
archive folder level when not at the archive's own root, and exits browse mode (the same effect
`ExitBrowseMode` — kept as a private method, no longer its own command — always had) when already
there. A second, unrelated up-navigation command, `NavigateDestinationUpCommand`, was added the
same round for the Destination Path row (Row 2, shared by both modes): it sets
`DestinationPath = Path.GetDirectoryName(DestinationPath)`, disabled via its own `CanExecute`
when that returns `null` (a drive root or an unrooted path).

`ArchiveEntryViewModel` (`Archiver.App.Core`) exposes `SizeDisplay`/`CompressedSizeDisplay`/
`CrcDisplay` — all three render as the entry table's own columns (Row 1 browse in
`MainWindow.xaml`) rather than a separate Info dialog; `IDialogService.ShowEntryInfoAsync` was
removed the same day it shipped (design review 2026-07-13) once every field it showed had a
table-column equivalent. Note `CompressedSizeDisplay`/`CrcDisplay` are both blank for every
tar-routed format (RAR/7z/tar.*) — `TarSandboxedService`'s listing path never populates
`CompressedSize`/`Crc32` (no per-entry concept for either in a tar-family archive) — so both
columns only ever show a value for ZIP. Both guard on `null`: `0` is a real CRC-32 (an empty
file) and a real packed size (an empty ZIP entry), so neither can double as a "not available"
sentinel (T-F214 made `CompressedSize` nullable for this).

`MainWindow.xaml`'s Row 1 (file table) and Row 3 (action buttons) each gain a sibling `Grid`
toggled by `IsPendingListVisibility`/`IsBrowsingArchiveVisibility` (inline mode-swap, not a new
window or `NavigationView`). The browser `Grid` holds a `BreadcrumbBar` (first use in this
codebase) and a `ListView` (`SelectionMode="Multiple"`, explicit
`VirtualizingStackPanel VirtualizationMode="Recycling"` via `ItemsPanelTemplate`) bound to
`ArchiveEntryViewModel`. Double-clicking a recognized archive in the existing pending-selection
list (gated by `ArchiveFormatDetector.Detect`, not `FileItem.Type`) calls `EnterBrowseModeAsync`.

### v1.4 — IArchiveCreationRouter (T-F105, TAR Archive Creation)

Archive **creation** gains the same one-interface-per-operation dispatch pattern
`IExtractionRouter`/`IArchiveListingRouter` already established — but simpler, since the format
is a single explicit `ArchiveOptions.Format` choice for the whole call, not something detected
per-path from file content:

```csharp
// Interfaces/IArchiveCreationRouter.cs
public interface IArchiveCreationRouter
{
    Task<ArchiveResult> ArchiveAsync(
        ArchiveOptions options,
        IProgress<ProgressReport>? progress = null,
        CancellationToken cancellationToken = default);
}
```

Implementation: `ArchiveCreationRouter` in `Archiver.Core/Services/` — a single branch, no
per-path splitting/merging like `ExtractionRouter`:

```csharp
public sealed class ArchiveCreationRouter(IArchiveService archiveService, ITarService tarService)
    : IArchiveCreationRouter
{
    public Task<ArchiveResult> ArchiveAsync(ArchiveOptions options, IProgress<ProgressReport>? progress = null, CancellationToken cancellationToken = default) =>
        options.Format == ArchiveContainerFormat.Zip
            ? archiveService.ArchiveAsync(options, progress, cancellationToken)
            : tarService.CompressAsync(options, progress, cancellationToken);
}
// Later: the T-F51 policy checks (third ctor parameter) and, T-F275, RecoveryPercent — the engine
// runs with OpenDestinationFolder off, then RecoveryDataWriter.AddTo on the thread pool removes
// the sets of each archive's earlier bytes (RemoveEarlierSets) and writes a set per CreatedFiles
// entry, and the router opens the folder. With 0 and the policy off, the same shape runs
// RemoveEarlierSets alone.
// DIAGRAMS.md diagram 9.
```

`TarSandboxedService.CompressAsync` runs `tar.exe` **unsandboxed** — no `TarSandboxScope`/
AppContainer, and a Job Object only for the creation's memory bound (T-F623, as the helper's) and
kill-on-close (T-F581) — since creation reads trusted local files, not an untrusted archive; see
`SECURITY.md`'s "Why Archive Creation Is NOT Sandboxed" for the full reasoning. It builds one
`tar.exe -cf` invocation per output archive (`ArchiveMode.SingleArchive` = one invocation for all
sources via a repeated `-C <parent> <name>` pair per source, confirmed to preserve relative
structure correctly; `ArchiveMode.SeparateArchives` = one invocation per source), using the
temp-file-then-atomic-move pattern `ZipArchiveService.ArchiveAsync` already uses (no partial files
on cancel/failure). Compression level (the existing ZIP `System.IO.Compression.CompressionLevel`
enum, reused rather than adding a second one) maps to tar.exe's real
`--options <filter>:compression-level=N` mechanism — confirmed empirically that a bare `-9`-style
flag does not work, but `--options` does, for all five write filters (gzip/bzip2/xz/zstd/lzma);
plain `Tar` gets no filter flag and no `--options` at all (passing `--options` without an active
filter fails outright — confirmed). Progress is file-count-based (parsed from `-v`'s per-entry
`stderr` lines — confirmed empirically that verbose creation output goes to stderr, not stdout),
not byte-accurate like ZIP's `ProgressStream` — an accepted v1 trade-off, same precedent as the
tar-family listing path being coarser than ZIP's.

`ArchiveNaming` (`Archiver.Core/Services/ArchiveNaming.cs`) gains the inverse of its existing
`GetBaseName` — `GetExtension(ArchiveContainerFormat)` maps the enum to `.zip`/`.tar`/`.tar.gz`/
etc.; `ZipArchiveService.ArchiveAsync`'s two previously-hardcoded `".zip"` literals now call it
too, so both creation paths share one source of truth for extensions.

**Creating 7z (T-F342, Core).** `ArchiveContainerFormat.SevenZip`
goes to `TarSandboxedService.CompressAsync` like the tar family, with three differences. It is
refused before anything is written when `CanCreateSevenZipAsync` is false
(`SevenZipWriterUnavailable`) or a password is asked for (`SevenZipEncryptionNotSupported`). Its
arguments come from `AppendSevenZipArgs` (`--format=7zip --options 7zip:compression=...`), not
from `AppendCompressionFilterArgs`. And tar.exe runs with TMP/TEMP pointing at a folder of
Pakko's own next to the archive (`ProcessLaunchOptions.EnvironmentOverrides`,
`ProcessEnvironmentBlock`, `ArchiveTempFile.NewWriterFolder`), because libarchive's 7z writer
keeps the whole compressed stream in a temporary file. The policy name is `sevenzip`, the one
reading uses. Why, and the measurements: `docs/DECISIONS.md`'s T-F342 wave 1 entry.

**Testing a tar-family archive (T-F397).** `ITarService.TestAsync(archivePaths, progress,
cancellationToken)` has tar.exe read every entry inside the same sandbox extraction uses and
write nothing: `TarSandboxScope.TestAsync` runs `tar -x -O -f -`, and
`ProcessLaunchOptions.OnStdOutDiscarded` makes `SandboxedProcessLauncher` read stdout in a fixed
buffer and drop it, so an archive's contents are never held in memory. Before that run the test
makes extraction's own pre-scan (`ScanForUnsafeEntriesAsync`): an archive extraction would refuse
is refused with the same message, and the scan's sum of entry sizes is the total the progress
counts the dropped bytes against. `TarTestCoverage.VerifiesContents` says, by format, whether such
a pass verified what the files hold (7z, bzip2, an xz stream or a zstd frame whose header names a
check) or only
that the archive reads to its end (plain tar, tar.gz, tar.lzma, RAR; a .lzma reaches it by its name,
T-F398): the second kind returns a
`TestedStructureOnly` warning, so the outcome is `CompletedWithWarnings` and no frontend says a
plain "no errors". A reader that knows a check was not read says so in `TestOutcome.ContentsChecked`
(false), which wins over the format's answer (T-F587: .NET's tar.gz with a trailer missing or bytes
after its last member, `BareGzip.EveryTrailerHolds`; a tar.zst with bytes after its last frame). `ExtractionRouter` and `RecoveryService` use the same list for the PAR2 rule
(a pass counts against a disagreeing set only when it verified the contents).

**Who offers 7z (T-F342, the App and Explorer wave).** The App lists 7Z only after
`CanCreateSevenZipAsync` answered yes (`CreationFormatOption.IsOffered(policy, format,
sevenZipWriter)`; `MainViewModel.OfferSevenZipWhenWritableAsync` shows the item when the probe
started in `App.xaml.cs` returns), second in the list after ZIP (`CreationFormatOption.ListOrder`
is the list's row order and what `FormatIndex` counts in), with a method list (`SevenZipMethodOption`). The Explorer menu's
`SevenZipArchiveCommand` cannot run tar.exe, so it reads a snapshot file instead:
`TarCapabilitySnapshot` (Core) writes `<tar.exe size>;<tar.exe write time>;<0|1>;<formats read>` to
`%LOCALAPPDATA%\Packages\<family name>\LocalCache\tar-capabilities.txt`, from the App at startup
and from `Archiver.Shell` after a 7z creation, and only from an answer of
`ITarService.AskSevenZipWriterAsync` (never from a timeout, never under `DisableTarExtraction`).
The path is built from the folder the exe was started from (a package folder is named by the
package full name), not left to the per-package redirection of `%LOCALAPPDATA%`. The menu hides
the item only on a `0` measured on the tar.exe that is there now (`ShellExtUtils`'
`SevenZipWriterKnownAbsent`). Why: `docs/DECISIONS.md`'s T-F342 wave 3 entry.

**The capability matrix (T-F403).** What this tar.exe can do is decided in one place,
`ArchiveFormatPolicy`, from `TarCapabilities` (the libraries `tar --version` names and the
version): `GetRefusalReason` for reading, `GetTarCreationRefusalReason(format, sevenZipMethod,
capabilities)` for making, `CreatableSevenZipMethods`, `DefaultSevenZipMethod` (a 7z made without a
chosen method: the App's selection, the Shell's "Add to name.7z"; T-F576) and `TarReadableRegistryNames`.
Where the helper reads, `TarCapabilities` come from its probe (`HelperCapabilities`), else from `tar --version`.
`TarSandboxedService.CompressAsync` asks it before tar.exe starts; the App passes its
`TarCapabilities` to `CreationFormatOption.IsOffered`/`Default` and builds the 7z method list
from `CreatableSevenZipMethods`; `pakko i` prints the methods line from it; the snapshot's
fourth field is `TarReadableRegistryNames`, and the menu's `MenuPolicy` (`GetMenuPolicy`) treats
a format it does not list like a blocked one. Besides the App, `Archiver.Shell` (after any command
that does not open the App) and an installed `pakko` call `TarCapabilitySnapshot.RecordIfStaleAsync`,
which writes only a missing or stale snapshot, with `?` for an unasked 7z writer. Why:
`docs/DECISIONS.md`'s T-F403 entry.

**Sources on tar.exe's name list (T-F390, T-F391).** `AppendSourcesToNameList` builds
`ListedSource` records (the selected path, the `-C` folder, the name, the item itself and the
exclude patterns for links inside it), not text lines. A listed source that is gone is reported
by Pakko (`ReportVanished`) right before tar.exe starts and again after a failure; links inside a
source are excluded through an `-X` file of `TarExcludePattern`s and reported as skipped.

**T-F264 (2026-09-28):** `ArchiveNaming` is the only naming source. New public members:

```csharp
// Archiver.Core/Services/ArchiveNaming.cs — public static
string GetDefaultArchiveName(IReadOnlyList<string> sourcePaths); // one source: its name (compound tar
                                  // extension stripped, dotfile kept); several: the first one's folder;
                                  // UNC share root: the share name; else "archive"
string GetUniqueName(string fileName, Func<string, bool> isTaken);  // "name (N).ext"
string GetUniqueFolderName(string parentDir, string name);          // "name (N)" for a folder
```

`ResolveSingleArchiveName(null, ...)`, Shell's "Add to" and the C++ menu title
(`BuildAddToArchiveTitle`) all follow `GetDefaultArchiveName`; `GetUniqueFilePath` and both
engines' unique-entry-name helpers call `GetUniqueName`. `FormatListConsistencyTests` keeps the C++
extension arrays and the manifest in line with the C# lists.

DI registration adds:

```csharp
services.AddSingleton<IArchiveCreationRouter, ArchiveCreationRouter>();
```

**Phase B (2026-07-16):** `MainViewModel`'s constructor now takes `IArchiveCreationRouter` instead
of `IArchiveService` — that was its only `IArchiveService` call site. `ArchiveAsync` calls
`_archiveCreationRouter.ArchiveAsync(options, progress, _cts.Token)` with a new
`SelectedContainerFormat` (`ArchiveContainerFormat`, default `Zip`) plumbed into
`ArchiveOptions.Format`. `MainWindow.xaml` gained a "Формат" `ComboBox` (Row 5, right before the
existing Compression combobox) bound to a new `FormatIndex` int property, following the same
`get`/`set` switch-expression pattern as `CompressionLevelIndex`/`OnConflictIndex`. The
Compression combobox's `IsEnabled` now binds to a new `IsCompressionLevelEnabled` property
(`IsNotBusy && !IsPlainTarFormatSelected`) instead of plain `IsNotBusy`, so it greys out only when
plain `Tar` is selected (the Phase A empirical finding — every other format, ZIP included, keeps
a working compression-level control). All 37 locale `Resources.resw` files gained the
`FormatLabel`/`FormatZipItem`/.../`FormatTarLzmaItem` keys; the 7 format-name item values are
identical, untranslated Latin script in every locale (technical identifiers, not prose — same
convention Windows Explorer itself follows), only the `FormatLabel.Text` word is translated per
locale.

**Phase C (2026-07-16):** a new `TarArchiveCommand` leaf `IExplorerCommand`
(`Archiver.ShellExtension/ExplorerCommands.h`/`.cpp`, CLSID `5F440071-6288-4446-AE25-3F4EDA490DDC`)
mirrors `ArchiveCommand` exactly but always passes `L".tar.gz"`/`L"tar.gz"` (T-F631; plain tar until
then) where `ArchiveCommand` passes the ZIP defaults, and is hidden by the policy's `gzip`. Registered in `PakkoRootCommand::EnumSubCommands` right after `ArchiveCommand`
("Add to X.zip"); needs no `Package.appxmanifest` entry — only the root command's CLSID is ever
registered there, every leaf command is instantiated internally via `Make<T>()`. Two shared
`ShellExtUtils` functions gained parameters instead of new twin functions:
`BuildAddToArchiveTitle(paths, ext = L".zip")` and `BuildArchiveArgs(paths, format = L"zip")` (the
latter only emits `--format <value>` for a non-`"zip"` value, so the pre-existing zip command line
is unchanged). On the .NET side, `ShellArgumentParser.ParseArchive` consumes an optional
`--format zip|tar` pair (and `7z` since T-F342, `tar.gz` since T-F631) right after `--archive` into a new `ParsedCommand.Format`
(`ArchiveContainerFormat`, default `Zip`); `Archiver.Shell`'s archive command (`ShellCommands.ArchiveAsync`
since T-F268, via `ShellServices`) now constructs `new ArchiveCreationRouter(new ZipArchiveService(), new TarSandboxedService())` directly
(no DI container in this console entry point) instead of calling `ZipArchiveService.ArchiveAsync`,
and sets `ArchiveOptions.Format` from the parsed switch. (Superseded by T-F261: the router now
comes from Core's `PakkoServices`, built with the loaded policy.)

---

### v1.4 — GroupPolicyOptions (T-F51, Group Policy Support)

Four registry-backed policies under `HKLM\Software\Policies\Pakko\` — see `POLICIES.md` for the
sysadmin-facing spec (value vocabulary, defaults, interaction rules) and `deploy/` for the
ADMX/ADML templates. This section documents the code shape only.

```csharp
// Models/MotwMode.cs
public enum MotwMode { Disabled = 0, AllFiles = 1, UnsafeExtensionsOnly = 2 }

// Models/GroupPolicyOptions.cs
public sealed record GroupPolicyOptions
{
    public MotwMode MotwMode { get; init; } = MotwMode.AllFiles;
    public bool MotwModeSetByPolicy { get; init; }          // T-F360: EnforceMOTW was 0, 1 or 2
    public MotwMode EffectiveMotwMode(bool applyMark);      // policy's mode if set, else on/Disabled
    public IReadOnlyList<string>? AllowedFormats { get; init; }
    public IReadOnlyList<string>? BlockedFormats { get; init; }
    public bool DisableTarExtraction { get; init; }

    public bool IsFormatAllowed(string registryName); // BlockedFormats takes precedence over AllowedFormats
}

// Services/ArchiveDownloadMark.cs — T-F360, for the App's checkbox; never throws
public static class ArchiveDownloadMark { public static bool IsPresent(string archivePath); }

// Interfaces/IRegistryReader.cs — minimal seam, hand-rolled FakeRegistryReader in tests (no
// mocking library anywhere in this repo)
public interface IRegistryReader
{
    int? GetDword(string keyPath, string valueName);
    string[]? GetMultiString(string keyPath, string valueName);
}

// Services/Win32RegistryReader.cs — [SupportedOSPlatform("windows")], reads HKEY_LOCAL_MACHINE,
// swallows every failure (absent key, access denied, wrong type) and returns null
public sealed class Win32RegistryReader : IRegistryReader { /* ... */ }

// Services/GroupPolicyService.cs — static, never throws; absent/malformed values fall back to
// today's shipped (unrestricted) defaults
public static class GroupPolicyService
{
    [SupportedOSPlatform("windows")]
    public static GroupPolicyOptions Load();                 // real registry, used by App/Shell/CLI
    public static GroupPolicyOptions Load(IRegistryReader r); // testable overload
}

// Services/ArchiveFormatRegistryNames.cs — maps ArchiveFormat/ArchiveContainerFormat to the
// registry-string vocabulary (zip/tar/gzip/bz2/xz/zstd/lzma/rar/sevenzip) AllowedFormats/
// BlockedFormats use. ArchiveContainerFormat.TarGz maps to "gzip" — the same name
// ArchiveFormat.GZip detection uses — since the two enums don't line up 1:1.
public static class ArchiveFormatRegistryNames
{
    public static string ToRegistryName(ArchiveFormat format);
    public static string ToRegistryName(ArchiveContainerFormat format);
}
```

**Consumer wiring** — `GroupPolicyOptions? policy = null` was added as an optional constructor
parameter (default = "everything allowed", so every pre-T-F51 `new XService()` call site keeps
compiling) to the list below. **T-F261 correction:** the parameter is now required and non-null on
every engine and router (`ZipArchiveService`, `TarSandboxedService`, `ExtractionRouter`,
`ArchiveCreationRouter`, `AntivirusScanService`) — a forgotten policy is a compile error, not a
fail-open default. `TarSandboxedService` also refuses on its own under `DisableTarExtraction`
(Extract/List/Compress return a policy error; `DetectCapabilitiesAsync` returns all-false
defaults without running the unsandboxed `tar.exe --version` probe), so the App's DI path — which
does not use the factory below — is covered too. The original T-F51 consumers:

- `ZipArchiveService` / `TarSandboxedService` — `_policy.MotwMode` threaded down into
  `ArchiveEntrySecurity.TryPropagateMotw(archivePath, destFilePath, motwMode)`'s (T-F358, T-F655: now
  `ReadMotw` once per archive, then `MarkAndSetTime` or `TryMarkKeepingTime` per file) new third
  parameter (`Disabled` no-ops, `UnsafeExtensionsOnly` checks `destFilePath`'s extension against a
  fixed unsafe-extension list modeled on Windows Attachment Manager/SmartScreen). Both extractors'
  smart-foldering helper methods (`ExtractWithSmartFolderingAsync` / `ExtractSingleArchiveAsync`)
  are `private static`, so `motwMode` is threaded through as an explicit parameter rather than
  captured — a `static` local/private method cannot close over an instance field.
- `ExtractionRouter` — gained a 4th ctor param; `AllowedFormats`/`BlockedFormats` are checked for
  every non-`Unknown` detected format before the existing Zip/tar-family switch, and
  `DisableTarExtraction` is checked only for the tar-family branch (both produce a `SkippedFile`,
  never a thrown exception).
- `ArchiveCreationRouter` — gained a 3rd ctor param; this router had **zero** capability/whitelist
  check before T-F51, so both the format-block check and the `DisableTarExtraction` check
  (POLICIES.md documents `DisableTarExtraction` as blocking creation too, not just extraction) are
  wholly new code, returning an `ArchiveResult` with `Success = false` rather than throwing.
- `MainViewModel` — gained a 6th ctor param; exposes `TarFormatVisibility` (`Visibility.Collapsed`
  when `DisableTarExtraction`), bound from `MainWindow.xaml`'s 6 tar `ComboBoxItem`s via
  `Visibility="{x:Bind ViewModel.TarFormatVisibility}"`. `SelectedContainerFormat` is defensively
  reset to `Zip` in the constructor if policy disables tar — normally unreachable today since
  nothing else sets it away from the `Zip` default, kept in case a future caller (e.g. protocol
  activation) sets a tar format directly.

**DI (`Archiver.App`)** — `services.AddSingleton(GroupPolicyService.Load());`, registered before
every consumer above so `ActivatorUtilities` injects the real instance instead of falling back to
each optional parameter's `null` default. **No DI (`Archiver.Shell`, `Archiver.CLI`)** — T-F261: both call
`PakkoServices.Create(GroupPolicyService.Load())` once near the top of `Program.cs` and take every
service from it (this supersedes the hand-built per-command construction shown in the
T-F105/T-F09 sections above):

```csharp
// Services/PakkoServices.cs
public sealed class PakkoServices
{
    public static PakkoServices Create(GroupPolicyOptions policy); // real engines, one policy
    public GroupPolicyOptions Policy { get; }
    public IArchiveService ArchiveService { get; }
    public ITarService TarService { get; }
    public IArchiveCreationRouter CreationRouter { get; }          // needs no tar.exe probe
    public IRecoveryService RecoveryService { get; }               // PAR2 repair and lookups (T-F275)
    public Task<TarCapabilities> GetTarCapabilitiesAsync();        // probed once, cached (T-F85); patient (T-F450)
    public Task<IExtractionRouter> CreateExtractionRouterAsync();  // extract + test
    public Task<IArchiveListingRouter> CreateListingRouterAsync();
    [SupportedOSPlatform("windows")]
    public Task<IAntivirusScanService> CreateScanServiceAsync();
}
```

**The tar.exe probe is lazy (T-F350):** the three `Create*Async` methods no longer run it. They
hand `GetTarCapabilitiesAsync` to an `internal` constructor of each router, and
`ArchiveFormatPolicy.ClassifyAsync` awaits it only when a selection holds a tar-family archive
that Group Policy allows — a ZIP-only Explorer command or `pakko` call never starts tar.exe. The
public constructors with a ready `TarCapabilities` (the App's DI) are unchanged.

**Correction (T-F250, decided 2026-09-25):** listing *is* gated by Group Policy. The original
T-F51 text here said `ArchiveListingRouter` and the CLI's `i`/`l` were deliberately left without a
policy, citing `ITarService.ListEntriesAsync`'s doc comment — but that comment is about the
entry-safety pre-scan, not Group Policy, while `POLICIES.md` promises `DisableTarExtraction`
never starts tar.exe and that blocked formats are not opened. Listing parses the archive with the
same libarchive parser the policy exists to keep away, so `ArchiveListingRouter` now takes a
required `GroupPolicyOptions` and refuses through `ArchiveFormatPolicy` like every other
operation (App browse mode, file-association/Explorer "Open", nested drill-in, `pakko l`).
`ZipArchiveService` also refuses a blocked `zip` on its own in `TestAsync`/`ExtractAsync`/
`ListEntriesAsync` — a ZIP the magic-byte detector calls `Unknown` (an entry-less archive, a
self-extractor) reaches the ZIP engine through the routers' Unknown bucket, where no router check
sees it.

---

### v1.5 — Archiver.CLI (T-F09)

A fourth thin frontend over `Archiver.Core`, alongside App/Shell/ShellExtension — 7z-familiar
single-letter commands (`x`/`t`/`i`/`a`/`l`), specified in full in `CLI.md`. Ships as a separate,
standalone, self-contained downloadable artifact (see `CLI.md`'s "Distribution" section and
`scripts/README.md`) — it does not require the MSIX/GUI to be installed. Since T-F317 (v1.7.0)
the MSIX also carries the same `pakko.exe` as a hidden `<Application Id="Cli">` with the `pakko.exe`
execution alias (`Archiver.App.csproj`'s `Content Include`, built by
`Deploy.ps1`/`CI-Build-Msix.ps1`). All four exes are Native AOT (T-F355): each is one native file
with the runtime compiled in, and the package carries no .NET runtime of its own.

**No DI container** — mirrors `Archiver.Shell/Program.cs`'s pattern exactly (T-F261: every
command takes its services from Core's `PakkoServices`, built once with the loaded policy), not
`Archiver.App`'s `ServiceCollection`. `GroupPolicyService.Load()` is called once near the top
of `Program.cs` and threaded through explicitly (T-F51) — see that section below for why this
project no longer has "nothing to inject" for these two services.

`CliArgumentParser.Parse(string[])` (in `Archiver.CLI/CliArgumentParser.cs`) never throws — mirrors
`ShellArgumentParser`'s shape:

```csharp
public enum CliCommandType { Extract, Test, Info, Archive, List, Help, Invalid }

public sealed record ParsedCliCommand
{
    public CliCommandType Type { get; init; }
    public IReadOnlyList<string> ArchivePaths { get; init; } = [];   // x, t, l
    public IReadOnlyList<string> SourcePaths { get; init; } = [];    // a
    public string? ArchivePathArg { get; init; }                     // a: raw positional[0]
    public string? OutputDirectory { get; init; }                    // -o{dir}, x only
    public bool AssumeYes { get; init; }                              // -y
    public ConflictBehavior? OverwriteMode { get; init; }             // -ao{a|s|u}, x only
    public ArchiveContainerFormat ArchiveFormat { get; init; } = ArchiveContainerFormat.Zip; // a
    public CompressionLevel? CompressionLevel { get; init; }          // -mx=N, a only
    public SevenZipMethod? SevenZipMethod { get; init; }              // -m0=<method>, a -t7z only (T-F342)
    public string? ErrorMessage { get; init; }
}
```

Per-command allowed-switch enforcement lives inside the parser itself — any switch token not on a
command's own allowed list is rejected with CLI.md's three-way rule (case 1: unparseable token;
case 2: a real 7z command Pakko deliberately doesn't implement, e.g. `u`/`d`/`rn`/`b`/`e`; case 3: a
real, supported command with an unsupported switch). Never a silent no-op.

**Command → Core API mapping:**

| Command | Core API | Notes |
|---|---|---|
| `x` | `IExtractionRouter.ExtractAsync` | `ExtractMode.SingleFolder`; `OnConflict = -ao ?? (-y ? Overwrite : Skip)`; `ConfirmCompressionBombExtraction` set only when `-y` |
| `t` | `IExtractionRouter.TestAsync` (T-F261; T-F397: a tar-family archive is tested by `ITarService.TestAsync`) with `verifyRecoveryData` (T-F275), except for `-si` | a format whose contents tar.exe does not verify (tar, tar.gz, RAR) passes with the `TestedStructureOnly` warning, exit 1, unless a PAR2 set next to it checked it; Group Policy applies |
| `i` | `PakkoServices.GetTarCapabilitiesAsync` + `ArchiveFormatPolicy`; `PakkoServices.GetTarReaderAsync` (T-F470) | each line's status (supported / not supported / blocked by Group Policy) comes from the shared classifier; no probe under `DisableTarExtraction`; the last line is the gate's `ArchiveintDecision.Describe()` |
| `a` | `IArchiveCreationRouter.ArchiveAsync` | always `ArchiveMode.SingleArchive`; `ArchiveNaming.GetBaseName` derives the name |
| `l` | `IArchiveListingRouter.ListEntriesAsync` | looped once per archive path (the router itself takes one path at a time) |

`-y` wiring: `ArchiveOptions`/`ExtractOptions` already default to `Skip`/auto-decline when their
callback delegates are null — the CLI needs to do nothing special in `-y`'s *absence*. `-y` only
*overrides* those defaults (`ConfirmCompressionBombExtraction` → always-confirm,
`OnConflict` → `Overwrite`), and an explicit `-ao` always wins over `-y` when both are given.

**`-mx` bucketing** (`CliCompressionLevelMapper.TryMap(int)`), documented rather than a naive
`/9*4` approximation:

| `-mx` | `CompressionLevel` |
|---|---|
| `0` | `NoCompression` |
| `1`–`2` | `Fastest` |
| `3`–`6` | `Optimal` (7z's own default `-mx5` lands here, matching `ArchiveOptions`' own default) |
| `7`–`9` | `SmallestSize` |

**Exit codes** (7z-familiar, documented in `--help`/`CLI.md`):

| Code | Meaning |
|---|---|
| `0` | Success, nothing skipped |
| `1` | Success, but `SkippedFiles` or `KeptExistingFiles` were present (e.g. a conflict/bomb declined without `-y`, or `t` hit a tar-family archive), `a` landed under another name than asked (T-F325), or a warning was printed (`pakko: warning: <archive>: <text>` on stderr, T-F280 — 7-Zip's code for a warning) |
| `2` | Operation failed (`ArchiveResult.Success == false`, listing failed, or real Test corruption) |
| `7` | Command-line error — any of the three three-way-rule categories, distinguished by stderr text, not exit code |

Test project `Archiver.CLI.Tests` has two layers: parser/mapper/help-text/formatter unit tests
(no process spawn), and a new `Subprocess/` layer that `Process.Start`s the real built
`pakko.exe` (the `Archiver.CLI` project's `AssemblyName`) against real fixtures and asserts real
exit codes/stdout/stderr — see `TESTING.md`. Distribution (`scripts/Publish-Cli.ps1`) is
documented in `scripts/README.md`.

**`-si`/`-so` stdin/stdout streaming (T-F116):** `ParsedCliCommand` gained `ReadFromStdin`/
`WriteToStdout` bools. `-si` (valid on `x`/`t`/`l`) and `-so` (valid on `x`/`a`) are implemented
entirely inside `Archiver.CLI/CliStreamStaging.cs` — **zero `Archiver.Core` changes**. `-si` copies
`Console.OpenStandardInput()` into `stdin.bin` in a private `%TEMP%\PakkoStdin_<owner>` folder (T-F659)
before the command runs, then proceeds exactly as if that path had been typed (T-F525: `x`/`e`
stage it in the hidden work root next to `-o`, `CliStagingFolder.Near`, and in %TEMP% when none can
be made there); `-so` runs the
operation into a private `%TEMP%\PakkoStdout_<owner>` folder instead of the real
destination, then streams the single resulting file to `Console.OpenStandardOutput()`
(`CliStreamStaging.StreamSingleFileAsync` takes the destination `Stream` as a parameter
specifically so the broken-pipe path is unit-testable without a real OS pipe). Both staging
locations are owned from creation by a disposable `CliStagingFolder` (T-F244: a failed or cancelled
copy removes its folder), and every `x`/`t`/`l`/`a` run first sweeps folders left by a dead
process (PID gone, or reused by a later process).
**T-F606:** `a -so` stages only what Core cannot write as it goes. `IArchiveCreationRouter.
WritesToStreamAsync(options)` says whether it can (ZIP; tar, tar.gz and tar.zst, which .NET writes;
one archive, no recovery data); then the CLI hands `CliStreamStaging.OpenStdout()` (the T-F419
`FileStream` over the stdout handle) to Core as `ArchiveOptions.OutputStream`, and the result's
`ArchiveResult.StreamedArchive` stands where `CreatedFiles` would. Both writers go through
`Zip.SequentialOutput` (a buffer that counts what was written and drops, never flushes, what a
failed run left); `ZipEntryWriter.ToStream` writes a large entry's sizes in a descriptor and refuses
anything that would take bytes back; `StoredDeflateBlocks` stands in for Stored there.
Rejected out of scope for reading: true zero-copy streaming through Core — `ZipArchive` needs a seekable
stream to read its central directory, `TarSandboxedService`'s T-F49 pre-scan needs a real file to
scan before extraction runs, and `SandboxedProcessLauncher` has no stdin-redirection plumbing —
see `DECISIONS.md`'s T-F116 entry, which also records the empirical finding that native
PowerShell 5.1 (not just old cmd.exe) silently corrupts binary data piped between two native
executables, while `cmd /c "..."` does not, on any PowerShell version.

**`-p{pwd}` password support (T-F191):** `ParsedCliCommand` gained `Password` (valid on `x`/`t`,
and on `a` since T-F193 — `l` needs no password) and, in T-F193, `PromptForPassword` (a bare `-p`).
`Program.cs`'s `BuildPasswordResolver(ParsedCliCommand, bool assumeYes)` picks one of three
`ExtractOptions.ResolvePasswordAsync`/`IArchiveService.TestAsync`'s `resolvePasswordAsync`
shapes: `-p` given → try it once, printing a specific "incorrect password" line on a second call
(Core's `PasswordResolver` collapses never-wired/cancelled/exhausted-attempts into the same null
result, so the CLI has to add this distinction itself — see `DECISIONS.md`); no `-p` and
`Console.IsInputRedirected`/`-y` → `null` (no resolver at all), preserving the exact pre-T-F191
rejection message, which also covers `-si` since stdin is already consumed by the piped archive
bytes; no `-p` and a real interactive console → a masked prompt. The masked-input editing logic
itself lives in a separate, directly unit-tested class, `CliPasswordPrompt.Read(Func<ConsoleKeyInfo>
readKey, Action<char>? echo = null)` — `Program.cs` only supplies the real `Console.ReadKey`/
`Console.Error.Write` glue, since the `Subprocess/` test layer always redirects the built exe's
stdin and can never reach this path end-to-end.

**`a -p` (T-F193):** `RunArchiveAsync` checks a fixed `-p<pwd>` against `EncryptionPasswordRule`
before any work (exit 7). A bare `-p` calls `CliPasswordPrompt.ReadNewPassword` (enter + re-enter,
rule checked after the first entry, never re-asked); its `NewPasswordResult` — not Core's generic
English error — decides the report: cancelled → 255, refused/mismatch → 2. A bare `-p` with
redirected stdin exits 7 before dispatch (`RejectBarePasswordWithoutConsole`).

---

### v1.10 — Archive helper over `archiveint.dll` (T-F470)

**Status: the helper and its packaging are in; nothing in Core launches it yet** (the gate, listing
and extraction by index are the next step, `docs/TASKS.md` T-F470). Why and the measurements:
`docs/DECISIONS.md`, "T-F470"; trust model: `SECURITY.md`.

`src/Archiver.ArchiveHelper/` — one C file, `/MT`, imports only `kernel32.dll` (an AppContainer
child importing user32/ole32 fails with 0xC0000142 without a desktop; `ArchiveHelperBinaryTests`
pins, on the x64 and ARM64 builds, the import table, the CFG/ASLR/NX flags, CET on x64 and the
PerMonitorV2 manifest the certification kit asks of every packaged exe, T-F377). It loads
`C:\Windows\System32\archiveint.dll` by absolute path with `LOAD_LIBRARY_SEARCH_SYSTEM32` and
binds every export before the first call. Packaged next to the other satellites
(`Archiver.App.csproj`, Release build only) and zipped next to `pakko.exe` (`Publish-Cli.ps1`).

It is launched like `tar.exe`: copied into `bin\` of the quarantine (read-execute for the sandbox
SID), working directory = the quarantine root, the archive as inherited stdin, `list\` read-execute
(the selection file); no folder of Pakko's it may write in (T-F658; its AppContainer's own data folder is Windows', never read). No name from the archive ever becomes a path,
and `archive_write_disk` is never used. The copy in `bin\` is held open (read-share only) from its hash
until the helper ends.

**`extract` (T-F658).** The selected regular files' data goes, one file after another in archive order, to the
handle Pakko gives as the child's stderr, which must be a pipe (anything else is exit 2); a failed write is
exit 6. Nothing marks where a file ends: each is exactly its declared size, a sparse entry's holes sent as
zeros, the one at its end too; an offset before what was sent is `F -1`. `E`, `K`, `W` and `D` stay in stdout.
Pakko (`HelperReader` over `HelperDataStream`) cuts the bytes by the sizes of its own first listing and
writes each file itself. The stream ends only when the exit code is 0 with `D`, the run listed what the scan
listed, each selected file has a `K` of its listed size, and the bytes read are their sum; one byte more, or anything
else, throws, and nothing of the archive is committed. A write that fails in Pakko closes the pipe and stays the error the user sees.

**Command line** (any other shape, a repeated switch or an unknown name is exit 2):

| Mode | Switches |
|---|---|
| `probe` | none |
| `list` | `--format <names>` (required), `--filter <names>`, `--hdrcharset <CHARSET>` or `--locale utf8\|acp`; with `--format raw`, `--max-total <bytes>` too |
| `head` | `--format raw --filter <name>` only (T-F576 stage C) |
| `test` | as `list`, plus `--select list\<file>` |
| `extract` | as `test`, plus `--max-total <bytes>` |
| `create` | `--format pax_restricted\|7zip\|raw` (required), `--filter gzip\|bzip2\|xz\|zstd\|lzma`, `--options <string>` (1-255 of `[0-9A-Za-z:=,!_-]`); no reader switch (T-F576) |
| `decompress` | `--format raw --filter <name> --max-total <bytes>` only (T-F622) |

`--format` takes a comma list from `tar, cpio, 7zip, rar, rar5, cab, iso9660, ar`, or `raw` alone with exactly
one filter and no `--hdrcharset`; `--locale` (the C runtime's `.UTF8` or `.ACP` for `LC_CTYPE`) only when
every format is `iso9660` or `ar`, whose names have no charset of their own, never with `--hdrcharset`.
raw takes any stream as one entry, so Pakko runs it only on a stream `head` showed to hold no archive
(`docs/DECISIONS.md`, T-F576 stage C). `--filter` takes one from `gzip, bzip2,
compress, xz, lzma, lzip, zstd` (a name of the other kind, or an empty list, is exit 2); only these are enabled, never `support_*_all` (that
adds mtree and filters that start an external program). Any name whose `support_*` export is missing or does not
return `ARCHIVE_OK` stops the run with exit 7. `<CHARSET>` is 1-16 of `[0-9A-Z-]` and
becomes `hdrcharset=<CHARSET>`. The selection file holds ASCII decimal indices, one per line ending
in `\n`, strictly increasing, no leading zeros, at most 4,000,000; anything else is exit 5.

**`decompress` (T-F622).** raw's one stream, written whole and in order to the handle Pakko gives as the
child's stderr, which must be a pipe (anything else is exit 2); a failed write is exit 6. stdout carries `V`,
the stream's `E 0`, then `K 0 <bytes written>` and `D`. At most `--max-total` bytes (past it: `F -3`); a data
offset other than the bytes written is `F -1`, and a second entry after raw's one `F -2`. Pakko
(`Sandbox/HelperDecompression`) reads the pipe as a stream that ends only after `D`, exit 0 and a `K` equal
to the bytes it read; .NET's `TarReader` parses what comes through. T-F656: for an extraction or a scan the first
pass's stream is also kept in one file of the work root (`Sandbox/FirstPassCopy`, which owns when it is kept,
dropped and trusted), and the second pass reads that instead of a second run.

**`create` (T-F576).** The archive goes to the handle Pakko gives as the child's stderr: a file Pakko
opened `CreateNew` in the work root, committed as tar.exe's output is; the helper opens no path. stdin
carries frames, little-endian: a kind byte, `F` (file) or `D` (folder), then a u32 name length in
UTF-16 units (1-32767), the name (no NUL), i64 mtime seconds, u32 nanoseconds (below 10^9), and for
`F` a u64 size (at most `long.MaxValue`) and exactly that many bytes; `Z` ends the stream. A name goes
to `archive_entry_copy_pathname_w`, so pax stores it as UTF-8 and the code page never enters. Entries
are stored as tar.exe stores a Windows file (0666 or 0777, owner 0) and the last block is not padded
to 10240 bytes. A short stream or a bad frame is an `F` with the helper's own code. A 7z spools in
the profile's temporary folder, which `TarSandboxScope.SpoolIn` makes a junction to the work root's
`7z` folder (`docs/DECISIONS.md`, T-F576 batch 4).

**The S frame (T-F616).** With `--format raw` only, the first and only frame may be `S`: an `F` frame's
head without the size, then chunks of a u32 length (1-65536, the helper's buffer) and that many bytes,
a 0 length ending it; only `Z` may follow. Pakko sends it for a 7z in LZMA2 on several threads
(`Sandbox/SevenZipStreamWriter`): every file's bytes in one raw xz (`xz:threads`), each entry's name,
size, time, CRC32 and kind into `IO/SevenZipEntrySpool` (a file in the work root's `7z` folder, not
memory); then `Sandbox/XzLzma2Reader` copies the xz's LZMA2 blocks into the 7z's one folder, checking
every bound, and `IO/SevenZipHeaderWriter` writes the signature header and the header with what
libarchive's writer stores (`docs/DECISIONS.md`, "T-F616"), plain into the spool, then compressed by a
second helper run into one more LZMA2 stream that a `kEncodedHeader` points at (T-F629). Elsewhere (one thread, another method,
Copy, no `w-raw`/`w-xz`) libarchive's 7z writer runs as before.

**Output** — ASCII only, one record per line, numbers in decimal, text as hex (`-` = NULL,
`.` = empty):

| Line | Meaning |
|---|---|
| `V <hex8>` | `archive_version_details()` (`-` when that export is missing); first line of every run that loaded the DLL |
| `X <export>` | after `V`: a missing core export (then exit 4); a missing `support_*` export is not one |
| `C <name> <rc\|->` | `probe`: the return of each `support_*` call, `-` when the DLL lacks that export; then `C w-<name>` for each writer format and filter (`pax_restricted`, `7zip`, `raw`, `gzip`, `bzip2`, `xz`, `lzma`, `zstd`), set on a fresh writer (T-F576) |
| `W <index> <errno> <hex8>` | `archive_read_next_header` returned `ARCHIVE_WARN` for this entry; any status but `ARCHIVE_OK`, `ARCHIVE_WARN` and `ARCHIVE_EOF` (`ARCHIVE_RETRY` included) is an `F`. On an entry's data (`archive_read_data_block`) a warning is an `F` too: it is how libarchive reports a 7z or RAR CRC mismatch |
| `E <index> <filetype> <size\|-> <mtime\|-> <nsec> <encrypted\|-> <sparse> <name hex16> <link hex16>` | one entry; the link is the symlink target, else the hard-link target. A size is at most `long.MaxValue / 4,000,000` (about 2 TiB), so a sum over every entry fits a long; a name with an unpaired surrogate refuses the archive at the scan |
| `P <index> <bytes>` | `test` only (T-F479): the selected entry under way has been read to this logical end, written each time it grew by 1 MiB; growing, and the same entry's `K` follows, no shorter. Each `P` and `K` of a `test` is written through at once |
| `K <index> <bytes>` | a selected entry read in full (and written, in `extract`); bytes bounded as an `E` size. A raw `list` reads its one entry whole and writes its `K` too |
| `H <hex\|.> <0\|1>` | `head` only: the first 65,536 bytes the stream decompresses to, fewer when it is shorter or damaged after them, and `1` when the stream ended within them (`0`: it goes on, or stopped at damage); then `D` |
| `F <code> <hex8>` | the run failed: a libarchive status with its error string, or one of the helper's own codes below |
| `D` | the run completed; absent on any failure |

A hard link lists with `filetype` 0 and a link target; Pakko treats any entry with a link target as
special. Own failure codes: `-1` negative or overflowing data offset, `-2` data past the declared
size, `-3` past `--max-total` (counted by each entry's logical end, holes included), `-4` `hdrcharset` refused, `-5` a selected entry is not a plain file,
`-6` the selection names an index past the last entry (exit 5), `-7` `archive_read_new` returned NULL, `-12` no format
given recognizes the archive (with libarchive's text), `-13` the C runtime refused `--locale`; `F 0` is a format or filter that failed its
`support_*` call.

**Exit codes:** 0 done, 1 archive (an `F` line), 2 usage, 3 `archiveint.dll` did not load, 4 missing
export, 5 selection, 6 write (the pipe, the archive or stdout), 7 a requested format or filter is unavailable.

## FileItem Model (UI layer)

```csharp
// Archiver.App.Core/FileItem.cs (moved from Archiver.App/Models, T-F232)
// CommunityToolkit.Mvvm ObservableObject, not plain mutable auto-properties — Size/SizeBytes/
// Crc32Display/Crc32 are all [ObservableProperty] source-generated fields (real property names
// Size/SizeBytes/Crc32Display/Crc32, backing fields _size/_sizeBytes/_crc32Display/_crc32), so
// LoadFolderSizeAsync/LoadCrc32Async's writes to them raise INotifyPropertyChanged for free.
public sealed partial class FileItem : ObservableObject
{
    public string FullPath { get; }
    public string Name { get; }
    public string Type { get; }              // extension uppercase or "Folder"
    public DateTime Modified { get; }
    public string ModifiedDisplay { get; }   // "yyyy-MM-dd HH:mm"

    [ObservableProperty] private string _size = "...";       // "1.2 MB", "345 KB", "12 bytes"
    [ObservableProperty] private long _sizeBytes = -1;
    [ObservableProperty] private string _crc32Display = "";  // "..." while computing, "?" on read error, hex once done, empty for folders
    [ObservableProperty] private uint? _crc32;

    // Created only via TryCreate: null for a path that cannot be read (missing, no access,
    // invalid), so MainViewModel.AddPaths skips and logs it instead of losing the whole list.
    public static FileItem? TryCreate(string path);
    public static string FormatSize(long bytes);

    // The private constructor also starts LoadFolderSizeAsync (folders) or LoadCrc32Async
    // (files) — both async, fire-and-forget, throttled via a shared static SemaphoreSlim(4).
}
```

`Crc32`/`Crc32Display` (added alongside a pending-list "CRC-32" column, per user request) mirror the
existing `Size`/`SizeBytes` async-load pattern (`LoadFolderSizeAsync`) but in reverse: size is async
only for *folders* (walking the tree), CRC is async only for *files* (folders have no single
meaningful CRC to aggregate, so `LoadCrc32Async` is never started for one). Computation reuses
`Archiver.Core.IO.Crc32.Compute(Stream)` — made `public` (was `internal`, previously only used by
`ZipArchiveService`'s own integrity check) rather than adding a NuGet hashing package to
`Archiver.App` or reimplementing the algorithm a second time. A `static readonly SemaphoreSlim`
(capacity 4) throttles concurrent CRC reads across every `FileItem` instance — reading a whole
file's bytes is real disk I/O, and queuing many/large files at once (loose files added
individually, not one collapsed folder row) would otherwise spawn an unbounded number of
concurrent `Task.Run` reads. No cancellation if an item is removed mid-read — same tradeoff
`LoadFolderSizeAsync` already accepts.

### v1.4 — IAntivirusScanService (T-F146, AMSI-based threat scanning)

A standalone service, deliberately **not** an `IExtractionRouter`-style extension of
`IArchiveService`/`ITarService` — a scan never writes to a real destination and has no
conflict/MOTW dimension, and adding a method to those two interfaces would ripple through every
hand-rolled test fake in the repo (no mocking library is used anywhere) for a capability that
isn't a variant of extraction. See `docs/DECISIONS.md`'s T-F146 entry for the full option-space
writeup (AMSI vs. `MpCmdRun.exe`/WMI) and the empirical Phase 0 findings this design rests on.

```csharp
// Interfaces/IAntivirusScanService.cs
public interface IAntivirusScanService
{
    Task<ThreatScanResult> ScanAsync(
        AntivirusScanOptions options,
        IProgress<ProgressReport>? progress = null,
        CancellationToken cancellationToken = default);
}
```

```csharp
// Models/ThreatScanResult.cs
public enum ThreatVerdict { Clean, ThreatDetected, Inconclusive }

public sealed record ThreatFinding
{
    public required string ArchivePath { get; init; }
    public string? EntryPath { get; init; }          // null = whole-archive-level finding
    public required ThreatVerdict Verdict { get; init; }
    public string? ThreatName { get; init; }          // AMSI never actually returns one
    public string? Reason { get; init; }              // set for Inconclusive
}

public sealed record ThreatScanResult
{
    public required ThreatVerdict OverallVerdict { get; init; }
    public IReadOnlyList<ThreatFinding> Findings { get; init; } = []; // T-F544: threats and inconclusive only
    public long CleanEntries { get; init; }                           // T-F544: the clean entries, counted
}
```

Named `ThreatVerdict`/`ThreatFinding`/`ThreatScanResult` (not `Scan*`) deliberately —
`TarExeReader.ScanForUnsafeEntriesAsync` already owns "Scan" for the unrelated T-F49
traversal/symlink pre-scan; keeping the two grep-separable avoids confusing them.

**Implementation (`Archiver.Core/Services/AntivirusScanService.cs`)** dispatches each archive path
to one of two independent scan flows via `ArchiveFormatPolicy.Classify` (see below):

- **ZIP** — in-process, no disk writes at all. Opens the archive via the same
  `System.IO.Compression.ZipFile.OpenRead` `ZipArchiveService` itself uses, reads each (optionally
  `SelectedEntryPaths`-filtered) entry's bytes into a rented buffer, and calls
  `IAmsiScanner.ScanBuffer` directly — no quarantine, no temp files. **T-F194:**
  `AntivirusScanOptions.ResolvePasswordAsync` (same type as `ExtractOptions.ResolvePasswordAsync`)
  lets an encrypted entry be decrypted in memory via `EncryptedZipEntryReader` and its plaintext
  scanned; the password is resolved once per archive through `ZipArchiveService`'s own
  `ResolveArchivePasswordAsync` (now `internal`). No password → that entry is `Inconclusive`, never
  `Clean`; a decrypted entry is only reported `Clean` if its stream reaches a verified end (CRC).
- **tar-family** — reuses `TarSandboxScope`/T-F49's whole-archive pre-scan and T-F52's
  AppContainer sandbox exactly as a real Extract would (`TarSandboxedService.
  ScanForUnsafeEntriesAsync`/`ExpandSelection`/`EnumerateFilesGuarded` were bumped from `private`
  to `internal` for this reuse, zero external API change), extracting into
  `TarSandboxScope.OutputDirectory` — but **stops there**. No move-to-destination phase ever runs;
  `using (scope)` guarantees the quarantine directory is deleted in every case (clean, threat, or
  a mid-scan failure).

Before scanning anything, `Archiver.Core/Services/Antivirus/AmsiProviderCheck.
GetState()` checks `HKLM\SOFTWARE\Microsoft\AMSI\Providers` (readable non-elevated,
same `Microsoft.Win32.Registry` access `GroupPolicyService`/`Win32RegistryReader` already
established) — `AmsiScanBuffer` alone can't distinguish "no AV is listening" from "AV says clean"
(both return `AMSI_RESULT_NOT_DETECTED`), so an empty key forces every finding to `Inconclusive`
without ever calling `AmsiScanBuffer`. The same holds when every registered provider is on the
list of CLSIDs measured to answer Clean for EICAR (`AmsiProviderState.OnlyNonReporting`, T-F448);
the service takes the state through a `Func<AmsiProviderState>` seam. A 64 MiB per-entry cap (`AntivirusScanService.
MaxScannableEntryBytes`) also forces `Inconclusive` for anything too large to buffer — a
deliberately conservative first-pass constant, not AMSI's own documented limit (none is
published); see `docs/DECISIONS.md`'s "Known limitation" note on the deferred `MpCmdRun.exe`/
chunked-scan fallback for oversized entries.

`Archiver.Core/Services/Antivirus/AmsiScanner.cs` is the real P/Invoke wrapper (`amsi.dll`'s
`AmsiInitialize`/`AmsiOpenSession`/`AmsiScanBuffer`/`AmsiCloseSession`/`AmsiUninitialize`), one
instance = one AMSI session reused across every buffer in a single `ScanAsync` call (never called
concurrently — AMSI session thread-safety is undocumented). `IAmsiScanner` is an `internal` seam
(`Archiver.Core.Tests`/`Archiver.Core.IntegrationTests` both have `InternalsVisibleTo`) so
`AntivirusScanService`'s orchestration logic (subset filtering, size-cap skip, provider-empty
gate, tar per-file-failure handling) is unit-testable via a hand-rolled `FakeAmsiScanner` without
depending on the test machine's actual registered AV.

`Archiver.Core/Services/ArchiveFormatPolicy.cs` is a small shared helper extracted from
`ExtractionRouter`'s own per-path classify loop (zip/tar/unsupported split + `BlockedFormats`/
`AllowedFormats`/`DisableTarExtraction` Group Policy gating) — used by **both**
`ExtractionRouter` and `AntivirusScanService` now, so a scan can never silently drift from what
real extraction would allow or refuse (a tar-family scan spawns tar.exe in the same AppContainer a
real extraction does, so it must be gated identically). Behavior-preserving refactor —
`ExtractionRouterTests` stayed green unmodified. **T-F261:** now public and the single classifier
for every operation — `ExtractionRouter` (extract and test), `ArchiveListingRouter`,
`AntivirusScanService` and the CLI's `i` all use `Classify`/`GetRefusalReason`/`IsBlockedByPolicy`;
the listing router's private copy of the capability table is gone. Policy is checked before tar.exe
capability, so a refusal under `DisableTarExtraction` always names the policy. Scan opens
`TarSandboxScope` directly (not through `ITarService`), so for scan this classifier is the only
tar gate.

DI registration adds:

```csharp
services.AddSingleton<IAntivirusScanService, AntivirusScanService>();
```

**Frontends.** `Archiver.Shell/Program.cs` gained a `--scan` CLI switch
(`ShellArgumentParser.CommandType.Scan`) and a scan command with its own result text — a
`ThreatScanResult` is a genuine three-state result, not a success/failure `ArchiveResult`. Since
T-F268 that is `ShellCommands.ScanAsync` + `OperationMessages.ForScan`, sharing the one
`IOperationUi` session (progress, cancel poll, password prompt) with every other command. `Archiver.ShellExtension` gained a `ScanCommand`
leaf `IExplorerCommand`, gated on `AnyPathIsSupportedArchive` (the scan path supports
tar-family via the quarantine flow; `TestCommand` has the same gate since T-F397), registered in `PakkoRootCommand::
EnumSubCommands` right after `TestCommand`. `Archiver.App`'s `MainViewModel` gained
`ScanArchiveFromBrowserCommand` — one combined button (scans the current `SelectedBrowserEntries`
selection if any, else the whole `BrowsedArchivePath` archive — deliberately not two separate
Selected/All buttons, to keep the Archive Browser's command row from getting crowded for a
lower-frequency diagnostic action) — and `IDialogService` gained `ShowThreatScanResultAsync`,
grouping `ThreatDetected`/`Inconclusive` findings into two sections mirroring
`ShowOperationSummaryAsync`'s existing Errors/SkippedFiles pattern. Clean-result copy is
deliberately "No threats found in this archive" everywhere, never "safe" — Pakko doesn't recurse
into nested archives and can't make that broader claim.
