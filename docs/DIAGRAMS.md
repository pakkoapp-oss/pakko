# DIAGRAMS.md — Required Diagrams for Dead-End & Problem-Area Detection

Diagrams here are a reasoning aid, not an executable test — they don't replace `dotnet test`,
they catch what unit tests structurally can't: illegal/missing state transitions, COM contract
mismatches across process boundaries, and unhandled branches in multi-step validation chains.

## Ground Truth Rule — read before drawing or updating any diagram

**A diagram must reproduce what the code actually does, verified by reading it — never what
seems plausible, symmetric, or "probably how it works."** Specifically:

- Every arrow, branch, and label must trace to a specific file:line you have actually read in
  the current session. If you have not opened the file, you do not know the branch — go read it.
- Do not smooth an asymmetric or ugly code structure into a tidy diagram. If the code has two
  `if`s with an implicit fallthrough (no `else`), draw exactly that — not three clean parallel
  branches. The ugliness is often the point (see the `OnConflict` gate in diagram 3: `Overwrite`
  has no explicit branch and that's a real, load-bearing fact about the code, not an omission
  to tidy up).
- Do not infer execution order from what would be "natural" — verify it. Two operations that
  look independent (e.g. "set `IsBusy=false`" vs. "await a modal dialog") may execute in either
  order depending on where in the method they actually appear; get this from the source, not from
  intuition (see diagram 2, where this was gotten backwards in an earlier draft — the dialog
  await happens *before* `finally`, not after).
- Where the code doesn't name something the diagram needs a label for (e.g. bucketing several
  `catch` blocks into "outcomes"), the label must be immediately followed by the literal
  condition from the code it stands for. Never let an invented label stand alone as if it were
  a real enum or state in the codebase.
- If, while drawing, you find the diagram doesn't match the code you just read, that's a signal
  either the diagram was wrong or the code has a real gap — report both, don't quietly pick
  whichever is more convenient to draw.
- When updating a diagram after a code change, re-derive the affected part from the new source —
  don't edit the old diagram by pattern-matching against its previous shape.

Violating this makes the diagram actively worse than having none: a wrong diagram is trusted
documentation that lies.

---

## When to update which diagram (Definition of Done)

| Change touches... | Update this diagram | Because |
|---|---|---|
| COM interop, `IExplorerCommand`, process launch (`CreateProcess`, `Process.Start`), `IProgressDialog` | **1. Sequence** | Every real bug so far here (`S_FALSE`, missing `[PreserveSig]`, undeclared `Application`) was a contract mismatch across a process/COM boundary — invisible in unit tests, visible in a sequence diagram. |
| `IsBusy`/cancellation/operation lifecycle in `MainViewModel`, or `NativeProgressDialog` cancel polling | **2. State** | Catches stuck states (a state with no outgoing transition) and commands gated on the wrong `CanExecute`. |
| New branch in `ZipArchiveService` validation/conflict/smart-folder logic | **3. Activity** | Catches silently-dropped entries: a new `continue`/skip path that isn't reflected in `ArchiveResult` (see Finding 2 below for why this matters). |
| MSIX manifest `<Application>` entries, `com:ComServer` registration, packaging of a new satellite EXE | **4. Component** | Catches "works in VS, `ERROR_ACCESS_DENIED` when packaged" — an EXE that isn't its own declared `Application` entry. |
| New branch in `TarSandboxedService`'s pre-scan/extraction/conflict pipeline | **5. Activity (tar.exe)** | Whole-archive-reject means a single scan gap silently lets an entire class of unsafe entries through — there's no per-entry fallback the way ZIP has, so a missed branch here is higher-severity, not lower. |
| `MainWindow.xaml` element added/removed, or any `Visibility` binding changed; new `IsBrowsingArchive`-gated (or should-be-gated) UI element; `BrowseLocationState`, `BrowserEntryRouting`, `BrowseNavigation`, or `MainViewModel`'s browse methods (enter, Up, breadcrumb, drill-in, close) | **6. State (UI mode)** — its three `check:` tables are verified by `DiagramSixTests` | Exactly the category that missed Row 0 never hiding in browse mode (found 2026-07-13 by manual comparison, not by this table) — a per-row visibility table is the only thing that would have caught it before shipping. |
| `HelperOperationUi`'s failover/close handling, `OperationWindowModel`'s states, or a new protocol message | **8. Sequence (operation window helper)** | Close, clean end and crash differ only by the last frame on the pipe — a missed case either loses the result or shows it twice. |
| New branch in `AntivirusScanService`'s ZIP-vs-tar-family dispatch, or either scan path's error handling | **7. Sequence (AMSI scan)** | A scan silently returning `Clean` for a path it never actually examined (unsupported format, no provider, oversized entry, a vanished tar quarantine file) is the exact failure class this feature exists to prevent — a missed branch here is a false negative, the highest-severity outcome this diagram category can catch. |
| `ArchiveCreationRouter`, either engine's `ArchiveAsync`/`CompressAsync` branching (mode, parallel threshold, encryption, conflict pre-pass, tar argument building) | **9. Activity (archive creation)** | The two engines differ on purpose (password, parallelism, command line) — a change that treats them as mirror images breaks the one it did not look at. |
| How a .NET writer reads, compresses or writes a file's bytes: `ParallelSingleArchiveWriter`, `ZipEntryWriter`, `ZipEntryCompressor`, `AddEntryFromFileAsync`, `DotNetTarWriter`, `PaxHeaderNameStream`, `ChunkedCompressionStream`, `FixedLengthSource`, `PausableCopy`, `Par2Creator` | **10. Activity (a file's bytes)** | Each special case there was added for one measured cost or one failure; a change drawn against the whole path shows the case it makes dead or the one it breaks (T-F602). |

Update the diagram in the same commit as the code change, alongside `dotnet test` — not as a
follow-up. Re-derive the affected part from the current source per the Ground Truth Rule above;
do not edit by pattern-matching the diagram's previous shape.

---

## 1. Sequence — Shell context-menu invocation

Sources read for this diagram: `src/Archiver.ShellExtension/dllmain.cpp`,
`src/Archiver.ShellExtension/ExplorerCommands.cpp`, `src/Archiver.ShellExtension/ShellExtUtils.cpp`,
`tests/Archiver.ShellExtension.Tests/ComLoadTests.cpp` (the enumeration order),
`src/Archiver.Shell/Program.cs`, `src/Archiver.Shell/ShellCommands.cs`,
`src/Archiver.Shell/Win32OperationUi.cs`, `src/Archiver.Shell/OperationMessages.cs` (T-F268),
`src/Archiver.Shell/ShellResultPresenter.cs`,
`src/Archiver.Shell/NativeProgressDialog.cs`, `src/Archiver.App/App.xaml.cs`,
`src/Archiver.App.Core/LaunchActivationRouter.cs` (T-F03, T-F232), `src/Archiver.Shell/AppLauncher.cs`,
`src/Archiver.Core/Services/LaunchArguments.cs` (T-F232).

Per-arrow ritual 2026-10-29 (T-F226): the menu side (`SetCommands` order, every `GetState`) holds; drawn now are the window's start (immediate for the commands that end with a result, deferred for Extract and Archive, T-F356), the 7z leaf in the archive branch, and the PAR2 verify and repair calls.

**T-F99 (2026-07-13):** `Package.appxmanifest` now also registers `PakkoRootCommand`'s verb for
`desktop10:ItemType Type="Drive"`, alongside the existing `*`/`Directory` entries this diagram
already covers — `Explorer->>Root: CoCreateInstance(...)` is now also reachable for a drive-root
`IShellItemArray` selection. No new sequence step needed (`GetState`/`Invoke` already treat `paths`
generically, regardless of what kind of selection produced them), but see the new "What this
catches" bullet below for a real bug this reachability change exposed in `LaunchShellExe`'s
argument-building step (node `EH->>ShellExe`/`AC->>ShellExe` etc.).

```mermaid
sequenceDiagram
    actor User
    participant Explorer as explorer.exe
    participant Dllhost as dllhost.exe (COM surrogate)
    participant Factory as PakkoClassFactory<PakkoRootCommand>
    participant Root as PakkoRootCommand
    participant Enum as SubCommandEnum
    participant BC as BrowseCommand
    participant EDC as ExtractDialogCommand
    participant EHF as ExtractHereFlatCommand
    participant EH as ExtractHereCommand
    participant EF as ExtractFolderCommand
    participant CDC as CompressDialogCommand
    participant AC as ArchiveCommand
    participant SZC as SevenZipArchiveCommand
    participant TAC as TarArchiveCommand
    participant TC as TestCommand
    participant RVC as RecoveryVerifyCommand
    participant RRC as RecoveryRepairCommand
    participant SC as ScanCommand
    participant HX as HashCrc32Command / HashSha256Command
    participant ShellExe as Archiver.Shell.exe
    participant Core as Archiver.Core (routers, FileHashService)
    participant Dlg as IOperationUi session (Win32OperationUi drawn — diagram 8 for the helper)
    participant App as Archiver.App.exe (Launch activation, T-F232)

    User->>Explorer: right-click selection
    Explorer->>Dllhost: CoCreateInstance(CLSID_PakkoRootCommand)<br/>(com:SurrogateServer registration)
    Dllhost->>Factory: DllGetClassObject(CLSID_PakkoRootCommand)<br/>only this CLSID is registered
    Explorer->>Factory: IClassFactory::CreateInstance
    Factory->>Root: Make<PakkoRootCommand>()
    Explorer->>Root: GetFlags() → ECF_HASSUBCOMMANDS
    Explorer->>Root: EnumSubCommands()
    Root->>Enum: Make each leaf, then SetCommands([BC, EDC, EHF, EH, EF, CDC, AC, SZC, TAC, TC, RVC, RRC, SC, HashCrc32, HashSha256])<br/>ALWAYS all fifteen, unconditionally — selection does not filter EnumSubCommands.<br/>Order asserted by ComLoadTests' EnumSubCommands_ReturnsAllFifteenLeafCommandsInDocumentedOrder:<br/>BC first (T-F03, NanaZip's kOpen), then extract dialog/flat/intelligent/named-folder (T-F115),<br/>then compress dialog and the three one-click archive verbs (T-F105, 7z: T-F342), then the diagnostic<br/>group last — Test, Verify with PAR2, Repair with PAR2 (T-F275), Scan (T-F146), CRC-32, SHA-256 (T-F128: two flat leaves, no submenu)
    Root-->>Explorer: Enum (IEnumExplorerCommand)
    loop Explorer drains the enumerator
        Explorer->>Enum: Next(celt, ...)
        Enum-->>Explorer: fetched items,<br/>S_OK if fetched==celt, else S_FALSE<br/>S_FALSE is a SUCCESS code here, not failure
    end
    Note over Explorer,HX: Visibility is decided per-command by GetState(), separately from enumeration.<br/>T-F262: the archive predicates take GetMenuPolicy() — an item DisableTarExtraction or<br/>BlockedFormats blocks is not an archive for them (HKLM policy, fail-safe, re-read at most every 5 s)<br/>T-F403: nor is one whose format the tar capability snapshot (tar-capabilities.txt) does not list as read
    Explorer->>BC: GetState → ECS_ENABLED iff paths.size()==1 AND AllPathsAreSupportedArchive(paths, policy)
    Explorer->>EDC: GetState → ECS_ENABLED iff AnyPathIsSupportedArchive(paths, policy)
    Explorer->>EHF: GetState → ECS_ENABLED iff AllPathsAreSupportedArchive(paths, policy) — same for EH and EF
    Explorer->>CDC: GetState → always ECS_ENABLED (T-F63)
    Explorer->>AC: GetState → ECS_HIDDEN iff AllPathsAreZip(paths) OR NOT IsCreationFormatAllowed("zip", policy)<br/>(INVERTED vs. EH/EF, deliberately still AllPathsAreZip — T-F86)
    Explorer->>TAC: GetState → ECS_HIDDEN iff AllPathsAreZip(paths) OR NOT IsCreationFormatAllowed("tar", policy)
    Explorer->>SZC: GetState → ECS_HIDDEN iff AllPathsAreZip(paths) OR NOT IsCreationFormatAllowed("sevenzip", policy)<br/>OR NOT TarExeExists() OR SevenZipWriterKnownAbsent() (T-F342: the menu cannot run tar.exe to ask,<br/>so it reads the snapshot file the App and Archiver.Shell leave in the package LocalCache folder —<br/>hidden only on a no measured on this very tar.exe, re-read at most every 5 s)
    Explorer->>AC: GetTitle(psia) → BuildAddToArchiveTitle(paths)<br/>dynamic "Add to <name>.zip", truncated middle if >40 chars — TAC the same with .tar, SZC with .7z
    Explorer->>TC: GetState → ECS_ENABLED iff AnyPathIsSupportedArchive(paths, policy)<br/>(T-F397: any archive Pakko reads — it was ZIP only while nothing tested a tar-family archive, T-F86)
    Explorer->>SC: GetState → ECS_ENABLED iff AnyPathIsSupportedArchive(paths, policy) (T-F146)
    Explorer->>HX: GetState → ECS_ENABLED iff paths non-empty (any file or folder, T-F128)
    User->>Explorer: click one visible leaf command
    alt command is BC (Open, T-F03)
        Explorer->>BC: Invoke(psia, pbc)
        BC->>ShellExe: LaunchShellExe(BuildOpenUiBrowseArgs(), paths)<br/>i.e. "--open-ui --browse --paths-stdin", the path on stdin (T-F235) — paths.size() is always 1 here, enforced by GetState
        BC-->>Explorer: S_OK, or HRESULT_FROM_WIN32(GetLastError())
        ShellExe->>App: AppLauncher.Launch → IApplicationActivationManager::ActivateApplication(<br/>"<own PFN>!App", "--browse <base64 JSON>") — T-F232, was a pakko:// URI —<br/>then ShellExe's Main returns/exits immediately — same LaunchOpenUi helper EDC/CDC use
        App->>App: Launch kind: LaunchActivationRouter.Decide(arguments) → Mode=Browse<br/>window.ActivationGate.RunOrDefer(...) → MainViewModel.EnterBrowseModeAsync(path)<br/>— skips the pending-list/extract-options view entirely, the same destination<br/>FileActivationRouter already routes a double-clicked single archive to (T-F100)
    else command is EDC or CDC (dialog form, T-F63)
        Explorer->>EDC: Invoke(psia, pbc) — or CDC, same shape
        EDC->>ShellExe: LaunchShellExe(BuildOpenUiExtractArgs(), paths)<br/>— or BuildOpenUiArchiveArgs for CDC —<br/>i.e. "--open-ui --extract/--archive --paths-stdin", paths on stdin (T-F235)<br/>Shell refuses a list over LaunchArguments' 32,000-char cap with a message
        EDC-->>Explorer: S_OK, or HRESULT_FROM_WIN32(GetLastError())
        ShellExe->>App: ActivateApplication("<own PFN>!App", "--extract <base64 JSON>")<br/>— or --archive — then ShellExe's Main returns/exits immediately —<br/>NO operation window, NO Core call in this branch at all
        Note over App: T-F83 (fixed 2026-07-06): cold start reads the activation via<br/>OnLaunched→AppInstance.GetCurrent().GetActivatedEventArgs(), not just<br/>the OnActivated event (which only fires for redirected/warm activation).<br/>Before the fix, a cold protocol launch silently opened an EMPTY window.
        App->>App: LaunchActivationRouter.Decide(arguments) → Mode=AddToList<br/>window.ActivationGate.RunOrDefer(...) → MainViewModel.AddPaths(paths)<br/>— files pre-loaded, user drives Archive/Extract from the full UI.<br/>T-F106: wrapped in ActivationGate/DeferredActionGate so this runs AFTER<br/>the first layout pass
    else command is EHF, EH, EF, AC, TAC, TC, RVC, RRC, SC or a hash leaf (silent form, RunShellCommand)
        Explorer->>EH: Invoke(psia, pbc) — every silent leaf has this shape
        alt GetSelectionPaths(psia) empty, or an item has no filesystem path
            EH->>User: MessageBoxW(MB_TOPMOST) — T-F235: a selection is refused whole, never processed partly
            EH-->>Explorer: E_INVALIDARG
        else paths present
            EH->>ShellExe: LaunchShellExe(args, paths) — BuildExtractHereArgs / BuildExtractHereFlatArgs /<br/>BuildExtractFolderArgs / BuildArchiveArgs() / BuildArchiveArgs("tar") / BuildArchiveArgs("7z") / BuildTestArgs /<br/>BuildScanArgs / BuildHashArgs("crc32"|"sha256")<br/>CreateProcessW(command --paths-stdin) — T-F235: only the stdin read end is inherited, then<br/>the paths go to the child's stdin (UTF-16LE, NUL-separated, end marker) — does NOT wait
            ShellExe->>ShellExe: StdinPathList.Read — a list cut short is refused whole
            EH-->>Explorer: S_OK, or a MessageBoxW with the HRESULT on a launch or<br/>write failure — returned once the list is written, NOT when the operation finishes
            ShellExe->>Dlg: ui.Begin(title, Bytes, or Percent for Scan) - Test, Verify, Repair, Hash and Scan pass endsWithResult<br/>(the window starts at once), Extract and Archive start it only after 0.5 s (T-F356, diagram 8) — ONE session per Explorer command,<br/>even for a multi-archive selection (T-F268 step 3). The WinUI helper comes first<br/>(diagram 8) — Win32OperationUi, drawn here, is its fallback. Cancel is polled every 250 ms<br/>(IProgressDialog.HasUserCancelled, [PreserveSig] BOOL) and cancels the session's one token —<br/>the dialog then shows its SetCancelMsg line (Cancelling, T-F591) until it is stopped
            alt extract commands (EHF / EH / EF)
                loop each archive of the selection
                    ShellExe->>Dlg: session.BeginItem(name, i, n) — the title gains "name (i/n)" when n is greater than 1
                    ShellExe->>Core: IExtractionRouter.ExtractAsync(options with OnConflict=Ask, session.Progress, session.Cancellation)
                    opt Core raises a prompt (T-F155, T-F192, T-F217)
                        Core->>Dlg: conflict → session.AskConflictAsync / password → session.AskPasswordAsync,<br/>both through a StickyCallback — "apply to all/remaining" spans the whole selection —<br/>suspected bomb → session.ConfirmAsync, asked per archive, never "for all"
                        Dlg-->>Core: the user's answer
                    end
                    Core-->>ShellExe: IProgress<ProgressReport> per file/entry, then ArchiveResult
                end
            else AC / TAC / SZC
                ShellExe->>Core: IArchiveCreationRouter.ArchiveAsync(SingleArchive, OnConflict=Rename, Format=zip, tar or 7z)
            else TC
                ShellExe->>Core: IExtractionRouter.TestAsync(paths, progress, password via session.AskPasswordAsync)<br/>— the FULL selection, the router classifies each path, ZIP to the ZIP engine, tar-family to ITarService.TestAsync, a gzip of one file to Core's own reader (T-F261, T-F397, T-F413)
            else RVC / RRC (T-F275)
                ShellExe->>Core: RVC: the TC call with the PAR2 set check (--recovery-verify) / RRC: IRecoveryService.RepairAsync,<br/>a .repaired copy next to the archive (--recovery-repair)
            else SC
                ShellExe->>Core: IAntivirusScanService.ScanAsync — diagram 7
            else hash leaf
                ShellExe->>Core: FileHashService.ComputeAsync(paths, algorithm, session.Progress, session.Cancellation)<br/>single file / multi-file independently / single-folder recursive — an unreadable subfolder<br/>or a skipped junction is one error entry, never an exception (T-F251)
            end
            alt OperationCanceledException, or the session's token was cancelled
                ShellExe->>Dlg: session.Dispose() — no message at all<br/>T-F269: the one token stops the whole selection, later archives never start
            else completed
                Note over ShellExe: OperationMessages.ForArchiveResult / ForTestResult / ForScan / ForHash —<br/>by result.Outcome for archive results (T-F260): Failed lists errors, CompletedWithSkips and<br/>NothingDone list skips, Completed shows nothing. Test adds No errors detected only when an<br/>archive was really read (T-F274). Hash: Warning when any entry failed — for a single folder<br/>only the Files/Size/DataSum/NamesSum lines are shown, not which entry failed (T-F291)
                ShellExe->>Dlg: session.Complete(message) — closes the progress window first
                opt message is not null (Extract/Archive success has none)
                    ShellExe->>User: MessageBoxW(text, icon by severity, max 10 lines + and-N-more line)<br/>— shown even when no progress window could be created (T-F268)
                end
            end
        end
    end
```

**T-F258 (2026-09-29):** re-derived from `ExplorerCommands.cpp`, `ComLoadTests.cpp`,
`ShellCommands.cs`, `Win32OperationUi.cs` and `OperationMessages.cs`. The drawing had gone stale:
the `HashCommand` submenu parent it showed was flattened into two leaves long ago (T-F128
follow-up), and `TarArchiveCommand`/`ScanCommand` were missing. Added the extract commands'
conflict, password and compression-bomb prompts (T-F155, T-F192, T-F217) and the hash result's
error handling (T-F251). The Win32 dialog is drawn as one `IOperationUi` session; diagram 8 draws
the WinUI helper that comes before it. While drawing, found T-F291: when Explorer hashes a single
folder, a failed entry shows only as a warning icon.

**What this catches (verified against the real bugs already fixed here):**
- **`BC` (T-F03) is a third, distinct Open-UI destination — not a variant of `EDC`/`CDC`'s
  flow.** It reuses the identical `ShellCommands.OpenUi`/`ActivateApplication` mechanism, but
  `LaunchActivationRouter.Decide` returns `Browse` for `--browse` with one path, so it never
  touches the pending-list/extract-options view at all, unlike `--extract`/`--archive`.
- **T-F232 (2026-09-26): there is no `pakko://` URI scheme any more.** A registered scheme could
  be launched by any web page, e-mail or document link with an arbitrary (UNC) path, and the App
  could not tell such a URI from Archiver.Shell's. The hand-off is now a Launch activation that
  only a process already on the machine can start. `AppLauncher` refuses a selection whose
  arguments exceed `LaunchArguments.MaxLength` (32000) with a message box, because past the
  command-line limit `ActivateApplication` blocks forever instead of failing.
- `EH`/`EF`/`AC`/`EDC`/`CDC`/`TC` `Invoke()` never awaits the operation — Explorer's HRESULT comes
  back the instant `CreateProcess` returns. Anything that assumes Explorer "waits" for Pakko's
  result is wrong.
- **`EDC`/`CDC` (T-F63) take a structurally different path than the other four:** no
  `NativeProgressDialog`, no `ZipArchiveService` call from `Archiver.Shell.exe` at all — they only
  build `LaunchArguments` and hand off to `Archiver.App` via `ActivateApplication` (T-F232).
  A future change to the silent path's progress/result handling does not automatically apply here.
- **T-F83 (fixed 2026-07-06):** this dialog path is exactly what surfaced a pre-existing cold-start
  bug in `Archiver.App` — `AppInstance.Activated` only fires for *redirected* activation to an
  already-running instance, never for the process's own initial activation, so `OnLaunched` must
  pull `GetActivatedEventArgs()` itself. See `DECISIONS.md`'s "T-F83" entry.
- `HasUserCancelled()` is the one `IProgressDialog` method returning a plain `BOOL`; the
  `[PreserveSig]` boundary is exactly where "Cancel does nothing" lived (`NativeProgressDialog.cs:26`).
- `SubCommandEnum::Next()` returns `S_FALSE` on partial fetch — a *success* code, per
  `(fetched == celt) ? S_OK : S_FALSE` (`ExplorerCommands.cpp:29`). Any new
  `IEnumExplorerCommand`/`IExplorerCommand` method must not conflate `S_FALSE` with failure.
- Visibility filtering happens via `GetState()`, not `EnumSubCommands()` — a future change that
  tries to filter which commands appear by editing `EnumSubCommands` (e.g. "don't enumerate
  Archive for all-ZIP selections") would be editing the wrong method; `ArchiveCommand`'s
  `GetState` condition is the *inverse* of `ExtractHereCommand`/`ExtractFolderCommand`'s, which is
  easy to get backwards when copy-pasting.
- `TestCommand::GetState` (T-F62) used `AnyPathIsZip` until T-F397 and uses `AnyPathIsSupportedArchive`
  since, as `ExtractDialogCommand` has since T-F86, distinct from `AllPathsAreZip` (EH/EF) and its inverse (AC) — copy-pasting
  `AllPathsAreZip` here would hide Test/ExtractDialog on any mixed selection, unlike NanaZip's
  reference behavior (verified against real
  NanaZip source in `DECISIONS.md`).
- **T-F275 step 3b:** `RecoveryVerifyCommand::GetState` is the only one that reads the disk:
  `AnyPathHasRecoveryData` shows the item for a `.par2` file, or for an archive with PAR2 files next
  to it (one folder listing per archive, at most 16 archives, whatever `fOkToBeSlow` says), and
  hides it under `DisableRecoveryData`. `Invoke` sends `--recovery-verify`, which is `--test` with
  the set check (`ShellCommands.VerifyRecoveryAsync`).
- **T-F275 step 4b:** `RecoveryRepairCommand` follows it with the same `GetState` (the two items
  show together, each with its own folder listings) and sends `--recovery-repair`
  (`ShellCommands.RepairRecoveryAsync`, `IRecoveryService.RepairAsync`: a `.repaired` copy next to
  the archive, the archive only read).
- **T-F86:** `EH`/`EF`/`EDC` moved from `AllPathsAreZip`/`AnyPathIsZip` to new
  `AllPathsAreSupportedArchive`/`AnyPathIsSupportedArchive` (extension allowlist + `tar.exe`
  existence check — no magic-byte read at `GetState()` time, deliberately deviating from
  NanaZip's real exclusion-list shape; see `DECISIONS.md`). `TC` and `AC` were deliberately left
  on the old ZIP-only predicates: `TC` because `ITarService` has no Test capability (enabling it
  would produce a false "No errors detected" for an untested RAR/7z), `AC` because hiding "Add to
  archive…" for an all-RAR selection was never correct to begin with. A future change that makes
  these four commands' gates "consistent" by copy-pasting one predicate onto all of them would
  reintroduce either the false-Test-pass bug or hide a legitimate archive action.
  **Since T-F261/T-F274 (2026-09-28)** Test goes through `ExtractionRouter.TestAsync`, which skips a
  tar-family archive with its own reason and never says "No errors detected" for a run that read
  nothing — so enabling Test for tar would have shown a skip, not a false pass.
  **Since T-F397 (2026-10-13)** `ITarService.TestAsync` tests a tar-family archive (tar.exe reads
  every entry in the sandbox), and `TC` moved to `AnyPathIsSupportedArchive`. Where tar.exe
  verifies no contents (tar, tar.gz, RAR) the result is the "only the structure was
  checked" warning, never "No errors detected": the false pass T-F86 guarded against stays out.
- **T-F99 (2026-07-13), obsolete since T-F235 (2026-09-28):** paths no longer go on the command
  line, so `QuotePath`'s drive-root trailing-backslash corruption cannot recur there; see
  `DECISIONS.md`'s T-F99 and fix phase 5 entries.

---

## 2. State — Operation lifecycle (`MainViewModel`)

Source read for this diagram (re-derived 2026-09-29, T-F258): `src/Archiver.App/ViewModels/MainViewModel.cs`
— `ArchiveAsync`, `ExtractAsync` → `RunExtractAsync`, `Cancel`, `CanArchive`/`CanExtract`,
`RunCleanupAsync`. Per-arrow ritual 2026-10-29 (T-F226): the waits before the Core call (row totals, T-F419's snapshot), the conflict dialog's Cancel, and the cleanup's missing-output and snapshot rules drawn now. Both methods have the same try/catch/finally shape; the diagram applies to either,
with the differences named in the labels. (Line numbers are no longer quoted — they went stale
with every change above them.) `Test`/`Scan` from the browser follow the same cancel path (T-F277)
but are not drawn here.

**T-F05 (Archive Browser):** `ExtractAsync()`'s body was extracted into a shared
`RunExtractAsync(archivePaths, selectedEntryPaths)`, now also called by
`ExtractSelectedFromBrowserCommand`/`ExtractAllFromBrowserCommand`/
`ExtractSingleBrowserEntryWithWarningAsync` (renamed from `ExtractSingleBrowserEntryAsync` by
T-F109/T-F110). The state machine below is unchanged — same
`Idle→Busy→{AwaitingSummaryDialog|AwaitingErrorDialog|CancelledNoDialog}→Idle` shape, same
`IsBusy` sequencing — only the transition's trigger label gains three more command names that
all lead to the identical `Busy` entry point via the same shared method body.

**Fixed 2026-07-18 (T-F123):** `PreviewBrowserEntryAsync` (T-F97, `MainViewModel.cs:1080-1121`)
and `NavigateIntoNestedArchiveAsync` (T-F98, `MainViewModel.cs:765-829`) both call
`_extractionRouter.ExtractAsync(...)` directly from a raw XAML `DoubleTapped` handler
(`ArchiveBrowserList_DoubleTapped`, `MainWindow.xaml.cs:192`) — **outside this state machine
entirely**, with no `IsBusy`/`CanExecute` gate of their own, so a user could previously trigger
either mid-`Busy` and start a second, concurrent extraction against the same
`TarSandboxedService`/quarantine machinery. Fixed at the input layer, not inside `MainViewModel`:
`ArchiveBrowserListView`'s `IsEnabled` is now bound to `ViewModel.IsNotBusy` (`MainWindow.xaml`),
the same pattern every other action-triggering control in this window already uses — a disabled
`ListView` never dispatches `DoubleTapped`/`SelectionChanged` at all, so
`ArchiveBrowserList_DoubleTapped` simply cannot fire while `Busy`. This diagram still does not draw
a transition for these two methods, but now because the input that reaches them is gated shut
during `Busy`, not because the gap is unaddressed.

**T-F199 step 5 (2026-09-28, replaces the T-F193 prompt path):** the new-archive password is typed
inline under the "Encrypt with password" checkbox and checked while typing; `ArchiveCommand`'s
CanExecute stays false until it is valid, so no prompt opens during `Busy`. `ArchiveAsync` reads
the password once before the Core call and clears it in `finally`, on every exit path.

**T-F199 step 7 / T-F211 (2026-09-28):** the status line during `Busy` shows the rendered
`OutcomeLine` (it replaced `StatusDone`/`StatusArchivedIn`); `ShowOperationSummaryAsync` is always
awaited but `DialogService` returns at once for `OperationOutcome.Completed`, so the summary opens
only on problems; "delete after" runs after it (T-F229). After `IsBusy=false` the status resets to
`StatusReady` and `SetOutcome` puts the result line in the footer, where it stays until the next
action (`FooterLine.Pick`). All three exit paths end in `SetOutcome` (result, error title or
"Cancelled"), and `ArchiveAsync` and `RunExtractAsync` end the same way.

```mermaid
stateDiagram-v2
    [*] --> Idle
    Idle --> Busy: ArchiveCommand (CanArchive — !IsBusy, FileItems.Count>0, inline password usable)<br/>or ExtractCommand (CanExtract — !IsBusy, _listActions.CanExtract)<br/>or a browser Extract Selected/All (same RunExtractAsync)<br/>new CancellationTokenSource — IsBusy=true
    Busy --> Busy: before the Core call - Archive awaits every row's totals (T-F236),<br/>and with Delete after ticked, SourceSnapshot.Take of the sources or archives on the<br/>thread pool (T-F419) - both with the token, so a cancel here throws as below
    Busy --> Cancelling: CancelCommand invoked, or Cancel in a conflict dialog (the same Cancel, since T-F432)<br/>(CanExecute: IsBusy, not IsCancelling, a live cts) → the taskbar indicator cleared (T-F432),<br/>IsCancelling=true (T-F591) - StatusMessage=StatusCancelling, the bar indeterminate, Cancel and Pause off,<br/>the busy button reads Cancelling, later reports dropped (OperationProgress) - then cts.Cancel()
    Busy --> Paused: TogglePauseCommand on the busy button (T-F578; CanExecute: IsBusy and the last report's CanPause, set by<br/>the engines that pause, below 100 %, EndPause once the router returns, before the summary) - PauseGate.Pause - the ZIP byte loops park at their next chunk - the stopwatch stops,<br/>StatusMessage=StatusPaused, the taskbar indicator yellow
    Paused --> Busy: TogglePauseCommand again, or a report with CanPause false (work no gate stops) - PauseGate.Resume -<br/>the stopwatch runs again, the speed counted from the bytes of the pause (T-F635)
    Paused --> Cancelling: CancelCommand, as from Busy - the parked loops wake on the token
    Busy --> AwaitingSummaryDialog: _archiveCreationRouter.ArchiveAsync / _extractionRouter.ExtractAsync<br/>returns without throwing — EndRunFinished at once (T-F591: nothing after the engine can be cancelled,<br/>so Cancel is off for the summary and Delete after) — StatusMessage = rendered OutcomeLine
    AwaitingSummaryDialog --> AwaitingSummaryDialog: await ShowOperationSummaryAsync (no dialog when Outcome==Completed),<br/>then, only if DeleteAfterOperation (and allowDeleteAfter for Extract):<br/>RunCleanupAsync(result.FullyProcessedSources) — nothing deleted when an output is no longer<br/>on disk (T-F420), else only what the snapshot finds unchanged (T-F419) — Recycle Bin, a confirm before<br/>a permanent delete, a dialog listing what was not deleted, each item under its reason (T-F207/T-F229/T-F242/T-F435)<br/>IsBusy is STILL TRUE — finally has not run yet
    AwaitingSummaryDialog --> Idle: finally (dispose cts, Archive also clears the password) —<br/>wasCancelled==false so no delay — THEN IsBusy=false — THEN StatusMessage=StatusReady —<br/>Extract from the browser: CloseArchiveCore if the archive is gone — THEN SetOutcome
    Cancelling --> AwaitingSummaryDialog: the engine returned a result before it saw the token - EndRunFinished:<br/>EndRun, then IsCancelling=false - what follows is that of a run nobody cancelled
    Busy --> AwaitingErrorDialog: any other Exception caught (not OperationCanceledException)<br/>StatusMessage=DialogErrorTitle
    AwaitingErrorDialog --> AwaitingErrorDialog: await ShowErrorAsync(...)<br/>IsBusy is STILL TRUE while this modal is open
    AwaitingErrorDialog --> Idle: finally — no delay — THEN IsBusy=false —<br/>THEN StatusMessage=StatusReady — THEN SetOutcome (same T-F70 point as above)
    Cancelling --> CancelledNoDialog: OperationCanceledException caught once the run has stopped and cleaned up — both engines<br/>throw it on cancel, tar-family too since T-F245 — StatusMessage=StatusCancelled — NO dialog,<br/>and delete-after is never reached — finally: EndRun - the bar determinate again, the busy button reads Cancelled
    CancelledNoDialog --> Idle: await Task.Delay(2000)<br/>(IsBusy still TRUE throughout the delay — T-F70 fix) —<br/>THEN IsBusy=false (IsCancelling=false) — THEN StatusMessage=StatusReady — THEN SetOutcome
```

**What this catches:**
- Every exit path sets `IsBusy=false` exactly once, after both the dialog-await (success/issues/
  error) and the cancel-only delay have finished — no path leaves `Busy` without eventually
  re-enabling controls, and (post-T-F70) no path re-enables them early either. A future edit that
  adds an early `return` before this point, or a new `catch` that doesn't fall through to it,
  would break this.
- **T-F70 fix (2026-07-06):** `IsBusy = false` used to live in `finally`, which ran *before* the
  cancel-only `Task.Delay(2000)` — so for those 2 seconds the UI was already not-busy (new
  operations invokable) while the status text still read "Cancelled", unlike the other three
  outcomes where `IsBusy` stays `true` for exactly as long as their dialog is open. Fixed by moving
  `IsBusy = false` to immediately before the final `StatusMessage = StatusReady` line, after the
  `if (wasCancelled) await Task.Delay(2000)` — see `DECISIONS.md`'s "T-F70" entry. All four exit
  paths now release `IsBusy` at the same conceptual point: once nothing transient is left on screen.
- `Cancel`'s `CanExecute` is `IsBusy && !IsCancelling && _cts is not null` (T-F591): off from the
  first press until the next operation, and off once the engine has returned (`EndRun`), so it
  never claims to cancel the summary or Delete after. A future state inserted between "user
  clicked" and `IsBusy=true`, or a step after the engine that should stay cancellable, has to keep
  `_cts` alive for it.
- **Cancelling (T-F591):** `cts.Cancel()` only sets the token; the run notices it at whatever
  granularity it checks (`cancellationToken.IsCancellationRequested`, or inside `CopyToAsync`), and
  then waits for its workers and removes its temporary files, which on a large run takes seconds
  (0.4-2 s measured on 6 GB). `IsCancelling` shows that wait at once; the reports still arriving
  are dropped by `OperationProgress`, so none puts the run's status back. Every progress callback
  goes through it, and every `finally` ends the run through `EndRun`.

---

## 3. Activity — Extract validation/foldering chain

Source read for this diagram (redrawn 2026-09-25, fix phase 2; updated the same day for fix phase 3,
adding `Zip/ZipArchiveReader` and `ArchiveEntrySecurity.HasReservedName`): `ExtractWithSmartFolderingCoreAsync`,
`TryExtractSingleEntryAsync`, `TryCreateFolderEntry`, `WriteEntryAsync` and `CopyEntryToDestinationAsync` in
`src/Archiver.Core/Services/ZipArchiveService.cs`, plus `ExtractionStaging.CommitInto` and
`IO/VerifyingReadStream`. T-F223 (2026-09-29): nodes PW-PW2 and K's encrypted-entry failures from
`TryRejectUnsupportedOrEncryptedZipAsync`, `ResolveArchivePasswordAsync` and `OpenEntryContentStream`.

Updated 2026-10-17 for T-F406 from `DestinationFolder.TryCreate` and `InputPaths.Problem` at the entry of `ZipArchiveService.ExtractAsync`.

Per-arrow ritual 2026-10-29 (T-F226, past the password gate) from `ExtractWithSmartFolderingAsync`/`ExtractWithSmartFolderingCoreAsync`, `TryExtractSingleEntryAsync`, `TryCreateFolderEntry`, `WriteEntryAsync` and `OpenEntryContentStream`: drawn now are the bomb outcomes (A4S/A4D), a selection that matches no entry, a path outside staging (`InvalidDataException`, to E2), a folder entry that counts only when new, `-aot`'s folder in a file's place, the Rename a trimmed name or an 8.3 alias gets, the commit's link and folder outcomes, and T-F280's warning before the `SourceResult` (it is decided in `ExtractWithSmartFolderingCoreAsync`, the outer loop records the source after it).

```mermaid
flowchart TD
    ZD{"ExtractAsync, once per call: DestinationFolder.TryCreate fails?<br/>(a file by that name, a missing drive, bad characters — T-F406)"} -- yes --> ZDE["return: Errors += CannotExtractArchive with the OS text<br/>for every archive, nothing opened"]
    ZD -- no --> PM
    PM{"ExtractAsync outer loop, per archive:<br/>file missing? (T-F221)"} -- yes --> PM1["Errors += SourceNotFound<br/>(not 'not a recognized archive')"]
    PM -- no --> NZ{"IsZipFile?"}
    NZ -- "no, a format Pakko knows (GetKnownArchiveReason)" --> NZ1["SkippedFiles += that reason"]
    NZ -- "no, nothing known" --> NZ2["Errors += NotAnArchiveExtract"]
    NZ -- yes --> P0{"zip blocked by Group Policy?<br/>(T-F250 — also catches an Unknown-detected ZIP)"} -- yes --> P1["SkippedFiles += policy reason,<br/>archive not opened"]
    P0 -- no --> PW{"NeedsPassword: IsEncryptedZip (any entry, whole central directory),<br/>and with a selection or EntryFilter, an encrypted entry that passes (T-F417)"}
    PW -- yes --> PW1["ResolveArchivePasswordAsync, once per archive, before staging:<br/>options.ResolvePasswordAsync, up to 3 attempts, each checked against<br/>the smallest encrypted entry that passes (T-F189/T-F243/T-F417)"]
    PW1 -- "no password (none wired, cancelled, attempts used up)" --> PW2["Errors += PasswordProtectedExtract, or RememberedPasswordDoesNotFit<br/>when the remembered one was refused - archive not opened"]
    PW1 -- "T-F521: the entry's structure cannot be read, before any prompt" --> PW3["Errors += ZipCorrupted (damaged),<br/>or CannotReadArchive with the cause - archive not opened"]
    PW1 -- "resolved" --> A0
    PW -- no --> A0["ZipCatalog.Open, then a first walk of every entry, files AND folder entries (T-F197),<br/>each with its name decoded by 7-Zip's rule, never ZipArchiveEntry.FullName (T-F234):<br/>the whole archive's checks, the declared sizes, the root shape and which entries pass (T-F529)"] --> A1{"T-F05: options.SelectedEntryPaths<br/>set and non-empty, or T-F410:<br/>options.EntryFilter set?"}
    A1 -- no --> A2["entries = allEntries.<br/>isSingleRootFolder/isSingleRootFile computed over files AND folders<br/>(a.txt + empty/ is MultiRoot), then<br/>ExtractionDestinationPlanner.Classify → RootShape (T-F157)"]
    A1 -- yes --> A3["entries = allEntries filtered to the selected paths<br/>+ anything nested under a selected folder path,<br/>then T-F410: each entry asked of EntryFilter on its own<br/>(none passes: return (destDir, false), nothing created).<br/>No entry left (an empty archive, or a selection that matches none): create destDir, return (destDir, true)<br/>→ RootShape.SelectedSubset"]
    A2 --> A3B["ExtractionDestinationPlanner.Resolve(alreadyIsolated, shape, destDir,<br/>unisolatedDestDir, rootDuplicatesArchiveName)<br/>→ (actualDest, stripRootPrefix). T-F205: SingleFolder keeps the root<br/>unless EliminateDuplicateRootFolder is set and the root is named like the archive"]
    A3 --> A3B
    A3B --> A4["Compression-bomb check sums allFileEntries (whole archive),<br/>never the filtered subset — T-F05/T-F94"]
    A4 -- "InsufficientDiskSpace" --> A4S["SkippedFiles += free space vs declared size, return (destDir, false)"]
    A4 -- "UserDeclined (no callback: declined)" --> A4D["SkippedFiles += ZipBombDeclined with the ratio, return (destDir, false)"]
    A4 -- "NotABomb, or UserConfirmed" --> ST["using staging = ExtractionStaging.Create(DestinationFolder)<br/>the x role of a hidden WorkRoot in the nearest existing folder (T-F528),<br/>which sweeps dead runs' roots and .pakko-x-* (T-F263), never reused, disposed on every exit (T-F227)"]
    ST --> A["For each entry in entries"] --> CL{"CollidesAfterDecoding: other raw bytes,<br/>same decoded name as an earlier entry? (T-F234)"}
    CL -- yes --> E0["Errors += same name once decoded, entry not extracted"]
    CL -- no --> HD{"T-F571: NamedZipEntry.HeadersDisagree - the local header and the<br/>central record differ on encryption (bits 0, 6) or the method?"}
    HD -- yes --> EH["Errors += EntryHeadersDisagree, nothing of it written,<br/>even with KeepDamagedFiles (7-Zip: Headers Error)"]
    HD -- no --> U{"HasUnsafePath: a .. segment (either separator)<br/>or a rooted / drive-relative name? (T-F228)"}
    U -- yes --> E1["Errors += unsafe path, entry not extracted"]
    U -- no --> C{"relativePath = EntryDiskName.AsPakkoWrites(name) (T-F420: a refused character as _,<br/>trailing dots and spaces dropped, an emptied part as _) — stripRootPrefix: strip leading segment"}
    C -- "stripped to empty" --> Z["the root itself: actualDest stands in for it<br/>(counts as extracted only for a folder entry, when actualDest is not there yet,<br/>and records its time, T-F298)"]
    C -- "non-empty, or not applicable" --> D{"ADS marker, reserved device name (any segment,<br/>part before the first dot, T-F243) or control chars<br/>in the name without its trailing slash? T-F38/T-F39"}
    D -- yes --> S1["SkippedFiles += reason"]
    D -- no --> T["try (T-F230) — IOException, UnauthorizedAccessException and<br/>InvalidDataException fail only this entry, except a full disk"]
    T --> FD{"folder entry?"}
    FD -- yes --> FC{"inside staging, no reparse point?"}
    FC -- "reparse point" --> S4["SkippedFiles += reparse point"]
    FC -- "outside staging: InvalidDataException" --> E2
    FC -- ok --> FK["Directory.CreateDirectory in staging"]
    FD -- no --> G{"resolved path inside staging? then<br/>PathContainsReparsePoint? (T-F37)"}
    G -- "outside staging: InvalidDataException" --> E2
    G -- "reparse point" --> S4
    G -- ok --> J{"file exists at finalFilePath, built from the path<br/>as resolved inside staging (T-F228), or already claimed,<br/>or a folder there under -aot (T-F411)?"}
    J -- no --> K
    J -- yes --> JT{"T-F570: ExtractionNameRegistry.PlaceAsync, the one rule of every engine.<br/>T-F419/T-F420: MustKeepApart - claimed in this run and either side named differently<br/>(a.txt. and a.txt, a?b and a_b, an 8.3 alias, a kept file),<br/>or a trimmed name or an 8.3 alias over a file this run did not write? Then Rename"}
    JT -- yes --> K2
    JT -- no --> J0["T-F06: conflictResolver.ResolveAsync(finalFilePath)<br/>Ask → options.ResolveConflictAsync, else configured value"]
    J0 -- "Skip" --> S6["ConflictSkippedEntries += path, by the user or automatic (T-F260: archive Partial)<br/>the automatic ones become ArchiveResult.KeptExistingFiles (T-F313), the user's are counted in UserSkippedEntryCount (T-F383)"]
    J0 -- "Rename" --> K2["a numbered name from the registry, past files on disk<br/>and every file and folder this run claimed (T-F570)"]
    J0 -- "RenameExisting (T-F411, -aot)" --> J1{"finalFilePath already claimed in this run?"}
    J1 -- yes --> K2
    J1 -- "no: the file is on disk" --> J2["staging.RenameExistingOnCommit(finalFilePath):<br/>the commit renames the existing file (a name neither on disk nor claimed),<br/>moves the new one in without overwrite, gives the old name back on failure"]
    J2 --> K
    J0 -- "Overwrite" --> K
    K0["T-F420: the registry claims finalFilePath - a path already claimed marks the archive<br/>that claimed it not wholly on disk (Partial after the loop, also across archives).<br/>T-F570: and its parent folders, which only a new name avoids, never a conflict"]
    K0 -.- K
    K2 --> K
    K["open content: VerifyingReadStream(entry.Open, Length, Crc32),<br/>or the decrypting stream, capped the same way (T-F246/T-F231).<br/>Copy to staging, delete a half-written file on failure, then MOTW in<br/>EffectiveMotwMode, T-F360 (keeps the file time), then the entry time: NTFS 0x000A, else<br/>Unix 0x5455, else DOS (T-F298, best-effort)"]
    K -- "CRC mismatch / longer than declared / I/O error /<br/>encrypted entry: wrong password, unsupported method, authentication failed" --> E2["Errors += Cannot extract name: reason<br/>(destination path, never the staging path)"]
    K -- "T-F496: content damage of a plain entry with KeepDamagedFiles,<br/>some bytes decoded (never a cancel, I/O error or encrypted entry)" --> KD["the decoded bytes, at most the declared size,<br/>held out of staging in the WorkRoot's k role until the archive's last entry (T-F570),<br/>MOTW and time like any file"]
    T -. "ERROR_DISK_FULL" .-> X["rethrown: one archive-level error"]
    K --> L["extractedCount++"]
    FK -- "folder new at the destination" --> L
    FK -- "already there (T-F87: a re-extract with Skip is still nothing extracted)" --> M
    E0 & EH & E1 & S1 & S4 & S6 & E2 & KD & Z --> M{"More entries?"}
    L --> M
    M -- yes --> A
    M -- no --> PK["T-F570: PlaceKeptFiles - each held file named EntryDiskName.Damaged(entry name),<br/>numbered past files, folders, claimed names and staged names, claimed as named apart,<br/>moved into its staged folder. Errors += EntryKeptDamaged, or CannotExtractEntry if the move fails"] --> N["T-F655: staging.CommitStarts - a file written and no longer there<br/>(an antivirus took it) = CannotExtractEntry<br/>staging.CommitInto(actualDest): if actualDest is new and no existing file is to be renamed (T-F411), clear Hidden<br/>then Directory.Move (T-F161). An overwrite clears a read-only target first (T-F419). Otherwise, or on IOException, merge:<br/>folders first (T-F197) - a folder not there yet moves whole by one rename<br/>when no file to rename is below it, no link is on its way and its parent passes down<br/>what its staging parent did (T-F565), else it is created -<br/>then the other files: File.Move overwrites only where the conflict was decided so,<br/>else a file that came since stays and the new one takes a free name (T-F641) —<br/>a locked target becomes a per-item ArchiveError (T-F170),<br/>a file left out through a link = SkippedFiles (EntryThroughReparsePoint),<br/>or AccessDenied under a folder whose attributes cannot be read (T-F522),<br/>a folder in a file's place = ArchiveError (DestinationIsAFolder).<br/>Last, recorded folder-entry times on the folders the commit created (T-F298).<br/>T-F408: options.OnItemExtracted gets each folder and file that arrived,<br/>after the rename or after each file's own move, never a locked one"]
    N --> N2{"extractedCount == 0?"}
    N2 -- yes --> NU{"every skip in this archive was the user's own<br/>conflict answer, no other skip or error? (T-F216)"}
    NU -- yes --> N4["no warning — archive still not in CreatedFiles"]
    NU -- no --> N3["SkippedFiles += whole-archive entry (T-F87)<br/>archive not added to CreatedFiles"]
    N2 -- no --> W
    N3 --> W
    N4 --> W
    O["T-F260: one SourceResult per archive — Completed only with no error,<br/>skip or conflict-skip and no selection. ExtractAsync removes a<br/>DestinationFolder it created when nothing was produced (T-F230)"]
    W{"extractedCount > 0 and local headers<br/>disagree with the central directory? (T-F280)"}
    W -- yes --> W1["Warnings += one per archive: how many entries, the first one.<br/>Not an error, not a skip: Success and the SourceResult stay as they are"]
    W -- no --> W2["no warning"]
    W1 --> O
    W2 --> O
```

**T-F280 (2026-10-05).** Extraction reads by the central directory; when the local headers say
something else the result carries one `ArchiveWarning` per archive (W/W1). Test reports the same
finding as an error. T-F632: the headers are compared by the walk that reads the entries (Extract and
Test), each as its entry comes; W only reads what that walk counted.

**Fix phase 5 (2026-09-28).** A blocked `zip` is refused per archive before the reader opens it
(P0/P1, T-F250; `TestAsync` and `ListEntriesAsync` refuse the same way; T-F221: all three report a missing file as `SourceNotFound` first, and listing a file that is not a ZIP gives `NotAnArchiveList`). When nothing was extracted
only because the user answered Skip, no whole-archive warning is added (NU/N4, T-F216); the source
still never counts as fully processed.

**Fix phase 3 (2026-09-25).** Names come from `ZipArchiveReader` (T-F234; `ZipCatalog` since T-F529, which walks the archive twice instead of holding it), so every gate below
sees the decoded, `/`-normalized name; a post-decoding collision is a per-entry `ArchiveError`,
checked before anything else; the reserved-name gate checks every segment (T-F243).

**Fix phase 2 (2026-09-25) — what changed in this chain.** Folder entries are extracted (T-F197);
an unsafe name is a per-entry `ArchiveError`, checked first (T-F228); any I/O, CRC-32 or
declared-size failure fails only its entry (T-F230/T-F246/T-F231) — the old "WHOLE ARCHIVE fails"
node for a path escape is gone; staging is a fresh owned folder, not `<dest>_tmp` (T-F227); the
old per-entry ratio node (removed by T-F94 long ago) is dropped from the drawing. The paragraphs
below are the history that led here; where they say a gate "routes to SkippedFiles, never
ArchiveError", that now holds only for the name, reparse-point and conflict gates.

**What this catches — a live finding, not a hypothetical:**
Every validation gate in this chain (ADS, reserved name, control chars, reparse, ZIP bomb,
`OnConflict=Skip`) routes to `SkippedFiles`, never `ArchiveError`. `ArchiveResult.Success` is
computed as `errors.Count == 0` (`ZipArchiveService.cs:449`) and does not look at `SkippedFiles`
at all. So an archive where *every* entry gets skipped reports `Success=true` with no real content
extracted besides an empty folder.

**Fixed downstream as T-F87 (node N2/N3 above):** this asymmetry became a real data-loss bug once
`DeleteAfterOperation` existed — `MainViewModel.ExtractAsync` deleted the source archive on
`Success=true` regardless of whether anything was actually extracted. Rather than redefine
`Success` (broad blast radius — every caller depends on its current meaning), the fix adds a
whole-archive `SkippedFiles` entry (`Path == archivePath`) when `extractedCount == 0`, and the
caller (`ZipArchiveService.ExtractAsync`) excludes that archive from `CreatedFiles`.
`MainViewModel.GetDeletableSources` then filtered `DeleteAfterOperation`'s cleanup list against
`SkippedFiles` by full path. See `DECISIONS.md`'s "T-F87" entry.

**Superseded by T-F260 (2026-09-25).** Matching paths let an archive with one per-entry skip
(S1-S6, e.g. `CON.txt`) be deleted (T-F229), and an Extract Selected run delete the whole archive
(T-F265). The outer loop now records a `SourceResult` per archive (node O), and the App deletes
only `ArchiveResult.FullyProcessedSources`; `GetDeletableSources` is gone.

**T-F161 (2026-08-11) / T-F170 (2026-08-12): node N's commit step is resilient to a locked file,
not a bare `Directory.Move`.** The original diagram (and the original code) described the commit
as a single unconditional `Directory.Move`/per-file-merge choice with no failure handling at all.
Two real bugs were found and fixed here, both from a locked-file scenario a cloud-sync client,
real-time antivirus, or Search Indexer can trigger transiently: T-F161 found that the fast-path
`Directory.Move` fails the *whole* tree with `IOException` the instant any single file inside it
is locked — even a file Pakko itself had already finished writing — so it now falls back to a
per-file merge instead of failing the extraction outright. T-F170 then found the per-file merge
loop had the identical gap one level deeper: a single locked *destination* file's `File.Move`
threw uncaught (confirmed empirically as `UnauthorizedAccessException`, not `IOException`),
aborting every remaining file in that same loop. Both are now caught per-file, recording a
per-item `ArchiveError` for the locked file while every other entry still lands — see
`DECISIONS.md`'s T-F161 and T-F170 entries.

**Not updated for `TestAsync` (T-F62), by decision:** `TestAsync` is a separate, structurally
simpler method — a flat per-archive loop with no foldering, no conflict handling, no path-escape
check, and no writes to disk at all — not a new branch inside
`ExtractWithSmartFolderingAsync`, so it isn't this diagram's subject. It does have its own
"silently dropped" shape worth naming: a path that is neither a ZIP nor a recognized foreign
archive format (`GetKnownArchiveReason` returns `null`) is skipped with no `SkippedFiles` entry
and no `ArchiveError` — mirroring `ExtractAsync`'s identical existing gap for the same input
shape (same `if (!IsZipFile(...)) { ...; if (reason is not null) ...; continue; }` pattern).
Not a new gap `TestAsync` introduces; not fixed here as it's `ExtractAsync`'s pre-existing
behavior, out of scope for T-F62. Since T-F609 (2026-12-15) an archive's entries are read by several
readers where its disk has no seek penalty, each decided by the one walk first; still no writes, so
still not this diagram's subject.

The GUI path surfaces this correctly — `ShowOperationSummaryAsync` receives the full
`ArchiveResult` including `SkippedFiles`. **The shell path was fixed to match (T-F68, 2026-07-06):**
`Archiver.Shell` (now `OperationMessages.ForArchiveResult`, T-F268) calls `ShellResultPresenter.Classify(result)` and
shows a dedicated `MB_ICONWARNING` dialog ("N entries skipped: ...") whenever
`SkippedFiles.Count > 0` and there are no errors, instead of only checking `!result.Success ||
result.Errors.Count > 0`. `ArchiveResult.Success` itself is unchanged (still `errors.Count == 0`,
per node O above) — only the shell's dialog *trigger* was widened; see `DECISIONS.md`'s "T-F68"
entry for the two options considered and why widening the trigger (not `Success`) was chosen.
**Update (fix phase 7, T-F260):** Shell now chooses the message by `ArchiveResult.Outcome`;
`ShellResultPresenter.Classify` is gone and `Success` is derived from `Errors`.

**Corrected in this redraw:** the `OnConflict` gate is not three parallel branches for three enum
values. The code is two sequential `if`s with no `else` — `Skip` and `Rename` are handled
explicitly; `Overwrite` has no branch at all and simply falls through to extraction with the
original path, with the actual overwrite deferred to the final merge step, which replaces
only a path named by `ReplaceOnCommit` (T-F641). Drawing this as three clean branches in the previous version hid
that a new `ConflictBehavior` value added later would silently get "extract unchanged" behavior
unless a branch is added for it explicitly.

**T-F06 (2026-07-14): a 4th `ConflictBehavior` value, `Ask`, was in fact added — and does NOT hit
the silent-fallthrough gap the paragraph above warned about,** because it's resolved into a
concrete `Skip`/`Overwrite`/`Rename` by a new `ConflictResolver.ResolveAsync` call (node J0 above)
*before* reaching this gate, not by adding a third case to the two `if`s themselves — the gate's
own two-`if`-no-`else` shape is untouched. `Ask`'s resolution flows through a new Core→UI callback
(`ExtractOptions.ResolveConflictAsync`), mirroring the existing `ConfirmCompressionBombExtraction`
callback's shape (same nullable-delegate/DispatcherQueue-marshaling pattern, different call site).
`ConflictResolver` also remembers an "apply to all" decision across every entry and every archive
in the current `ExtractAsync` call (constructed once before the outer archive loop) — so this
gate can now be reached with a resolved value chosen once, dozens of entries earlier, not just a
value read fresh from `options.OnConflict` each time. See `DECISIONS.md`'s T-F06 entry.

**Not diagrammed here — `ZipArchiveService.ArchiveAsync`'s own two `OnConflict` gates** (the
single-decision `SingleArchive` case, and the sequential `SeparateArchives` pre-pass loop) also
gained the identical `ConflictResolver`-resolves-`Ask` treatment as part of T-F06, but this
diagram's declared source is `ExtractWithSmartFolderingAsync` only — `ArchiveAsync` was never in
scope here even before T-F06. Both gates are structurally simpler than this one (a single
decision per call, or one decision per source in a plain pre-pass loop — no per-entry loop, no
smart-foldering), so a full flowchart wasn't judged to add signal beyond this note. See
`DECISIONS.md`'s T-F06 entry for the full detail on both. **Update (T-F158, 2026-08-11):** the
Skip/Overwrite/Rename decision itself inside both gates now routes through the shared
`DestinationConflictResolver` (`Archiver.Core/Services/DestinationConflictResolver.cs`) —
previously "identical treatment" by convention/copy, now literally the same function, also shared
with `TarSandboxedService`'s equivalent gates. Still no flowchart here — same reasoning as above,
now with less duplication risk behind it, not more. See `DECISIONS.md`'s T-F158 entry.

---

## 4. Component/Deployment — MSIX package & process boundaries

Sources read for this diagram (re-derived 2026-09-29, T-F258): `src/Archiver.App/Package.appxmanifest`
(Identity, the three `<Application>` entries — T-F317 added `Cli` with the `pakko.exe` alias,
re-read 2026-10-03 — the two `uap:FileTypeAssociation`s, `com:SurrogateServer`,
the `desktop4/5/10` verbs), the `ProjectReference`s of `Archiver.App`, `Archiver.Shell`,
`Archiver.CLI` (`AssemblyName` `pakko`) and `Archiver.OperationUi`,
`src/Archiver.Core/Services/Sandbox/TarSandboxScope.cs` (`CreateAsync`, `RunAsync`), and
`src/Archiver.Core/Services/TarSandboxedService.cs` (`RunUnsandboxedTarAsync`, `DetectCapabilitiesAsync`).

Per-arrow ritual 2026-10-29 (T-F226): the manifest's `<Application>` entries, file associations, `com:SurrogateServer` and verbs are unchanged since 2026-10-03 (only version bumps and resource names); `TarSandboxScope` gained the `first` and `list` folders (T-F171, T-F410) and Test's `-x -O` run (T-F397), drawn now. 2026-11-05 (T-F442): `archivefile` gained the read-only formats tar.exe opens (`.cpio`, `.deb`, `.ar`, `.z`, `.taz`, `.lz`, `.tlz`; `.iso` and `.cab` are in the Explorer menu only, `docs/DECISIONS.md`); nothing else in the manifest changed. 2026-12-07 (the user): `archivefile` gained `.tbz` and `.lzip`; `.a` (mostly static libraries) is in the Explorer menu only, as `.iso` and `.cab`; nothing else changed.

```mermaid
flowchart TB
    subgraph MSIX["Pakko.msix — Identity: PavloRybchenko.Pakko"]
        subgraph AppApp["Application Id=App — EntryPoint=$targetentrypoint$ (WindowsAppSDK)<br/>FileTypeAssociation zipfile (.zip) and archivefile (.rar .7z .tar .gz ... .jar .apk .asice ... .cpio .deb .z .lz ...)"]
            App[Archiver.App.exe]
        end
        subgraph AppShell["Application Id=ShellHelper<br/>EntryPoint=Windows.FullTrustApplication<br/>AppListEntry=none"]
            Shell[Archiver.Shell.exe]
        end
        subgraph AppCliPkg["Application Id=Cli (T-F317)<br/>EntryPoint=Windows.FullTrustApplication<br/>AppListEntry=none<br/>uap3 appExecutionAlias pakko.exe"]
            CliPkg["pakko.exe (Archiver.CLI)<br/>Native AOT, one file (T-F355)"]
        end
        OpUi["Archiver.OperationUi.exe (T-F268)<br/>no Application entry of its own —<br/>a child of Shell keeps the package identity<br/>references no Archiver.Core"]
        subgraph ComReg["com:Extension windows.comServer → com:SurrogateServer<br/>verbs for ItemType * / Directory / Drive"]
            Dll["Archiver.ShellExtension.dll<br/>com:Class Id=1EABC7CE-20A4-48EE-A99F-43D4E0F58D6A<br/>ThreadingModel=STA"]
        end
    end

    Cli["pakko.exe (Archiver.CLI, T-F09)<br/>standalone self-contained zip or winget<br/>(install folder on PATH, T-F317), outside the MSIX — no package identity"]
    Core["Archiver.Core — in-process library<br/>(ZipArchiveService, TarSandboxedService,<br/>AntivirusScanService → amsi.dll in-process)"]

    subgraph Sandbox["per archive operation: TarSandboxScope"]
        TarBox["C:\Windows\System32\tar.exe<br/>AppContainer Pakko.TarSandbox + Job Object<br/>(1 process, RAM/CPU limits), archive as stdin (T-F233),<br/>writes only the quarantine's out - next to the destination (T-F524) or %TEMP%\PakkoTarSandbox\owner-guid\out,<br/>or ...\first for T-F171's first copies; reads its member<br/>list from ...\list, read-only (T-F410); Test writes nothing (-x -O, T-F397);<br/>every -x run stopped past its declared bytes (T-F561)"]
    end
    TarPlain["C:\Windows\System32\tar.exe<br/>unsandboxed: no AppContainer<br/>(its Job Object: kill-on-close, T-F581, and for creation the memory bound, T-F623)"]

    Explorer[explorer.exe] -->|CoCreateInstance| Dllhost[dllhost.exe<br/>isolated COM surrogate process]
    Explorer -.->|"double-click an associated file<br/>(File activation)"| App
    Dllhost -->|loads| Dll
    Dll -->|"CreateProcess(Archiver.Shell.exe ... --paths-stdin)<br/>paths over an inherited pipe (T-F235)<br/>⚠ ERROR_ACCESS_DENIED if not declared<br/>as its own Application entry"| Shell
    Shell -.->|"ActivateApplication(PFN!App,<br/>--browse/--extract/--archive base64)<br/>(Launch activation, Open-UI flow only, T-F232 —<br/>no URI protocol is registered)"| App
    Shell -->|"a row in the one shared window over a named pipe, each end checking the other's program (T-F642),<br/>else its own over two anonymous pipes (operation window, diagram 8)"| OpUi
    Shell --> Core
    App --> Core
    Cli --> Core
    Terminal["terminal: cmd / PowerShell / pwsh"] -->|"bare pakko: first match on PATH<br/>(WindowsApps alias, usually ahead of winget's folder)"| CliPkg
    Terminal -.->|"pakko when only the zip/winget copy is installed"| Cli
    CliPkg --> Core
    Core -->|"extract, list, test (T-F397), scan, pre-scan (T-F49/T-F52)<br/>signature checked first"| TarBox
    Core -->|"create a tar-family archive (T-F105)<br/>and the one-shot --version probe"| TarPlain
```

**T-F258 (2026-09-29):** re-derived. Added the biggest process boundary since T-F52 — tar.exe as a
child of whichever process hosts `Archiver.Core` (App, Shell or `pakko.exe`), sandboxed for every
run that reads an untrusted archive and unsandboxed for creation and the version probe (see
`SECURITY.md`); `pakko.exe` outside the package; the file associations and File activation; the
stdin path hand-off. `pakko://` is not drawn: T-F232 removed it.

**T-F317 (2026-10-03):** the package now also carries `pakko.exe` as `Application Id=Cli` with the
`pakko.exe` execution alias (shape from NanaZip's real manifest), so a terminal reaches the CLI
inside the package identity; the zip/winget copy stays outside it. Like every new `<Application>`,
it exists because an exe in the package must be declared to be launchable from outside.

**What this catches:** any satellite EXE added later that is *not* given its own `<Application>`
entry with `EntryPoint="Windows.FullTrustApplication"` will build and run fine from Visual Studio
but fail with `ERROR_ACCESS_DENIED` the moment it's launched via `CreateProcess` from inside the
installed MSIX package — invisible until on-device testing. This is exactly the bug the
`ShellHelper` entry above was added to fix.

**Finding 1 (doc drift) — fixed 2026-07-06 as T-F69:** `ARCHITECTURE.md:259` had stated
*"Registered via `com:InProcessServer` in `Package.appxmanifest`"*, but the actual manifest
(`Package.appxmanifest:70-78`) uses `com:SurrogateServer`, matching `CLAUDE.md`'s own
"Correction — SurrogateServer" note in `DECISIONS.md`. `ARCHITECTURE.md` now says
`com:SurrogateServer` and its sub-command list was updated to include T-F63's new dialog commands.

---

## 5. Activity — tar.exe whole-archive pre-scan and extraction (T-F49, sandboxed since T-F52)

Source read for this diagram: `ExtractSingleArchiveAsync`, `IsDangerousEntryName`,
`MoveOutAsync`, `PlaceEntryAsync` and `TryMoveOut` (T-F655; `TryMoveSingleEntryAsync` before) in `src/Archiver.Core/Services/TarSandboxedService.cs`, `ScanForUnsafeEntriesAsync`
and the select/extract steps in `src/Archiver.Core/Services/Sandbox/TarExeReader.cs` (T-F470: every
step that knows tar.exe's names runs behind `ISandboxedArchiveReader`; the steps and their order are unchanged. T-F470 3b-ii: `OpenAsync` asks the process's `ArchiveintGate` first; when it chose the archive helper and the format is one the helper reads, `HelperReader` reads by entry index instead - not drawn here, its checks are in `docs/ARCHITECTURE.md`; before both, `DotNetTarReader` reads tar, tar.gz and tar.zst in process (T-F579), and the tar inside tar.xz, tar.bz2, tar.lzma, tar.lz and tar.Z from the stream the helper decompressed in its sandbox (T-F622) - not drawn either; this diagram is the tar.exe path), the walk `QuarantineFiles.EnumerateFiles` (T-F463) in
`src/Archiver.Core/Services/Sandbox/QuarantineFiles.cs`, `TarSandboxScope.CreateAsync`/`ListAsync`/
`ExtractAsync` in `src/Archiver.Core/Services/Sandbox/TarSandboxScope.cs`, and
`ExtractionStaging.CommitInto` in `src/Archiver.Core/Services/ExtractionStaging.cs` (re-read for
fix phase 4, 2026-09-25).

Updated 2026-10-17 for T-F406 from `DestinationFolder.TryCreate` and `InputPaths.Problem` at the entry of `TarSandboxedService.ExtractAsync` and `ExtractOneArchiveAsync`.

Updated 2026-12-25 for T-F655: nodes O and CM. .NET's files do not take this path: `WriteInPlaceAsync` places them all, then writes each straight into the staging folder; I (its claims), CF, CM and what follows are shared. T-F656: for tar.xz, tar.bz2, tar.lzma, tar.lz and tar.Z the second pass reads the tar the first one kept (`FirstPassCopy`), or decompresses again where none was kept; no node changes.

Updated 2026-12-26 for T-F658: the archive helper's files take `WriteInPlaceAsync` too, from the pipe it sends them into; this path, the quarantine and the moves are tar.exe's alone. No node changes.

Per-arrow ritual 2026-10-29 (T-F226) from `ExtractSingleArchiveAsync`, `ScanForUnsafeEntriesAsync`, `ResolveConflictAsync` and `TryMoveSingleEntryAsync`: the selection and the filter are resolved BEFORE the bomb check (node S0; the old drawing put them after `PreDir`), gate D also refuses an entry named as another's 8.3 alias and a listing line that does not decode, the exceptions carry their real types and codes, a trimmed name is renamed apart, `-aot` meets a folder too, a failed move or a file that cannot take the destination's permissions fails only itself (T-F170/T-F389), the commit's link and folder outcomes, and Q3 follows T-F216.

```mermaid
flowchart TD
    X0{"ExtractAsync, once per call: DestinationFolder.TryCreate fails? (T-F406)"} -- yes --> X0E["return: Errors += CannotExtractArchive with the OS text for every archive"]
    X0 -- no --> X1{"ExtractOneArchiveAsync: InputPaths.Problem —<br/>empty or unparseable archive path? (T-F406)"} -- yes --> X1E["Errors += SourceNotFound, next archive"]
    X1 -- no --> A0
    A0["ExtractSingleArchiveAsync per archivePath:<br/>reader = ISandboxedArchiveReader.OpenAsync - the gate chose tar.exe, or the format is not the helper's (T-F470) → TarExeReader:<br/>scope = TarSandboxScope.CreateAsync(archivePath, needsOutputDir:true)<br/>— verifies tar.exe's Authenticode signature once,<br/>opens archivePath read-only, sharing read only, for the whole scope (T-F233),<br/>sweeps quarantines of dead runs (T-F263) and, once per process, AppContainer profiles of dead runs, creates the quarantine's out:<br/>next to the destination - a hidden .pakko-sandbox-&lt;owner-guid&gt; with a protected DACL in its nearest existing folder,<br/>on another fixed local volume than %TEMP% that keeps permissions (T-F524, QuarantineLocation) - else %TEMP%\PakkoTarSandbox\&lt;owner-guid&gt;\out<br/>and a new AppContainer profile of the scope's own, Pakko.Tar.&lt;24 hex&gt;, its owner tag as display name (T-F523), deleted with the scope<br/>with ACEs — no ACE, link or copy of the user's archive"]
    A0 -- "signature check fails, or the archive is open for writing elsewhere ('in use'),<br/>or the AppContainer setup fails (SandboxSetupException)" --> RejSig["throw TarSignatureVerificationException / IOException<br/>caught in ExtractAsync as ArchiveError — fail-closed,<br/>never a silent unsandboxed fallback"]
    A0 -- "signature OK" --> A[ExtractSingleArchiveAsync continues] --> B["scope.ListAsync(verbose:false) = tar -t -f - (archive as inherited stdin)<br/>first with --options tar:hdrcharset=UTF-8, again without it if tar.exe<br/>reports non-UTF-8 names (T-F204) — INSIDE the AppContainer + a fresh Job Object"]
    B -- "exit != 0" --> RejIO1["throw CoreTextIOException(CannotReadArchive, DescribeFailure(stdErr))<br/>→ finally still runs: scope disposed —<br/>caught in ExtractAsync as ArchiveError"]
    B -- "exit 0" --> D{"for each listed name:<br/>IsDangerousEntryName?<br/>('..' segment with either separator, rooted path,<br/>ADS ':', reserved name, control char,<br/>or T-F420: the 8.3 alias of another entry's name)<br/>(a listed line that does not decode: TarListingInconsistent, T-F418)"}
    D -- yes --> RejTar1["throw TarArchiveRejectedException<br/>WHOLE ARCHIVE rejected — finally still runs: scope disposed"]
    D -- "no, all names clean" --> E["scope.ListAsync(verbose:true) = tar -tv -f -<br/>— same scope and header charset, a fresh Job Object"]
    E -- "exit != 0" --> RejIO1
    E -- "exit 0" --> F{"-t line count ==<br/>-tv line count?"}
    F -- no --> RejTar2["throw TarArchiveRejectedException<br/>('listing is inconsistent')"]
    F -- yes --> G{"for each -tv line:<br/>char[0] == '-' or 'd'?"}
    G -- "no (l/h/b/c/p/s)" --> RejTar3["throw TarArchiveRejectedException<br/>('symlink, hardlink, device...')<br/>⚠ THIS is the gate that blocks the confirmed<br/>symlink-escape exploit — see DECISIONS.md's T-F49 entry"]
    G -- "yes, every entry '-' or 'd'" --> S0["T-F05/T-F410, BEFORE the bomb check: tarMembers =<br/>ExpandSelection(allNames, SelectedEntryPaths) when a selection is set<br/>(its exact -t name, file or dir form, plus every name it is a '/'-prefix of),<br/>built from the SAME name list gate D validated, never a second listing.<br/>With EntryFilter too: the names that pass (no ./ prefix) are what the move keeps.<br/>T-F416: a selected or filtered-over name with '?' (tar.exe could not show it):<br/>TarArgumentEncodingException. Then the root shape (ExtractionDestinationPlanner)"]
    S0 -- "a selection that names no entry<br/>(an empty list is tar.exe's every entry)" --> S0E["create destDir, return (destDir, true) - nothing extracted"]
    S0 -- "EntryFilter: no name passes" --> S0F["return (destDir, false) - no folder created,<br/>as 7-Zip's 'No files to process'"]
    S0 -- "otherwise" --> Bomb{"T-F94: ArchiveEntrySecurity.EvaluateCompressionBombAsync<br/>(declaredUncompressedSize from the scan above,<br/>compressedFileSize = archivePath's FileInfo.Length,<br/>free space at destDir, confirmCompressionBombExtraction callback)"}
    Bomb -- "InsufficientDiskSpace" --> BombSkip1["SkippedFiles += 'destination has N bytes free,<br/>archive declares M uncompressed'; return (destDir, false)<br/>— scope disposed, no extraction ever runs"]
    Bomb -- "UserDeclined<br/>(callback null → defaults to declined, e.g. Archiver.Shell/CLI)" --> BombSkip2["SkippedFiles += 'suspicious ratio N:1'; return (destDir, false)<br/>— scope disposed, no extraction ever runs"]
    Bomb -- "NotABomb, or UserConfirmed" --> PreDir["Pre-create the directories an entry needs before<br/>its own directory entry (archive order), via Directory.CreateDirectory<br/>at Pakko's OWN (unsandboxed) identity under scope.OutputDirectory —<br/>libarchive's implicit parent-dir creation fails under the AppContainer<br/>(T-F52); a directory with its own entry first is left to tar.exe,<br/>which sets its time (T-F298)"]
    PreDir --> G2{"T-F05: options.SelectedEntryPaths<br/>set and non-empty? (T-F410: a filter<br/>alone takes no, the move leaves out<br/>what did not pass)<br/>(gates D-G above already ran<br/>UNCONDITIONALLY — the pre-scan<br/>never branches on this)"}
    G2 -- no --> H["scope.ExtractAsync(null, declared bytes)<br/>= tar -x -f - -C out (current directory = quarantine root)<br/>T-F561: JobWriteLimit stops the job past the declared bytes + 1 MiB<br/>(its WriteTransferCount less stderr read) - ContentLargerThanDeclared<br/>T-F474: then scope.Seal takes the sandbox's entry off out\ and all below it"]
    G2 -- yes --> G3["tarMembers from S0 - tar.exe gets the selection,<br/>never the filter's names"]
    G3 --> H2["scope.ExtractAsync(&lt;expanded members&gt;)<br/>each name escaped so tar.exe reads it as that name,<br/>not as a wildcard pattern (T-F284), written to list/members.txt<br/>in the quarantine: tar -x -T list/members.txt (T-F410:<br/>stdin is the archive, and no command-line limit).<br/>T-F465: refused unless each name goes out as the very bytes<br/>tar.exe printed for it in the listing<br/>T-F474: then scope.Seal takes the sandbox's entry off out\"]
    H2 -- "exit != 0 (a listed name tar.exe does not match;<br/>a selected path not in the listing<br/>is dropped at S0 and never gets here)" --> RejIO2
    H2 -- "exit 0" --> FC
    H -- "exit != 0 (T-F239: a Job limit hit is named in front of stderr)" --> RejIO2["throw CoreTextIOException(TarExtractionFailed, DescribeFailure(stdErr))<br/>→ finally still runs: scope disposed<br/>→ caught in ExtractAsync as ArchiveError"]
    H -- "exit 0" --> FC{"T-F171: FindDuplicateGroups - file names several<br/>extracted entries share as tar.exe writes them<br/>(EntryDiskName.AsTarExeWrites, T-F420: a?b is a_b, d./ is d/;<br/>case-insensitive, not a folder name)?"}
    FC -- "none" --> I
    FC -- "yes" --> FC2["scope.ExtractFirstOccurrencesAsync(first names, the first copies' sizes)<br/>= tar -x -q -C first -- names (same AppContainer, fresh Job Object, T-F561's write limit)<br/>keep a file only at the exact expected path with the first entry's -tv size.<br/>SkippedFiles += copies not extracted (3rd+ copy, or an unrecovered first copy)<br/>T-F474: then scope.Seal takes the sandbox's entry off first\"]
    FC2 --> I["T-F263: staging = ExtractionStaging.Create(unisolatedDestDir),<br/>T-F298: record folder-entry times from the quarantine before any move,<br/>T-F453: a root dropped on the listing's word is kept when the quarantine's top level holds two names (HoldsOneRoot),<br/>T-F575: claim every folder entry's path (FolderEntryPaths, ClaimFolder) before any file is placed<br/>walk the kept first copies, then QuarantineFiles.EnumerateFiles(scope.OutputDirectory)<br/>- the first copy claims the name, the last meets the conflict rule"]
    I --> J{"subdirectory hit during walk:<br/>IsReparsePoint?"}
    J -- yes --> K["⚠ silently NOT descended into (a folder that cannot be listed is passed over the same way) —<br/>no SkippedFiles entry, no ArchiveError<br/>(see Finding below)"]
    J -- no --> L["yield each file in this directory<br/>(T-F463: a file that is a link fails the walk)"]
    K --> Mloop{More entries?}
    L --> N{"File.Exists at actualDest + relativePath,<br/>or already claimed in this run,<br/>or a folder there under -aot (T-F411)?"}
    N -- no --> O
    N -- yes --> NT{"T-F419/T-F420: MustKeepApart — a path where twins meet,<br/>known from the listing (EntryDiskName.TrimmedTwins),<br/>or a trimmed name over a file this run did not write?"}
    NT -- yes --> O2
    NT -- no --> N0["T-F06: resolvedConflict = await conflictResolver.ResolveAsync(finalFilePath)<br/>same resolver/callback shape as diagram 3's node J0 —<br/>independent ConflictResolver instance, own 'apply to all'<br/>memory scoped to this ExtractAsync call only<br/>(does not cross a mixed zip+tar-family selection)"]
    N0 -- "resolvedConflict==Skip" --> P["SkippedFiles += 'already exists' (T-F415: or 'written earlier in this run')<br/>only for an automatic Skip, never the user's own answer (T-F216), continue"]
    N0 -- "resolvedConflict==Rename" --> O2["finalFilePath = GetUniqueFilePath(finalFilePath, claimed)"]
    N0 -- "resolvedConflict==RenameExisting (T-F411)" --> O4{"already claimed in this run?"}
    O4 -- yes --> O2
    O4 -- "no" --> O5["plan.Staging.RenameExistingOnCommit — the same commit step as diagram 3's J2"]
    O5 --> O
    N0 -- "resolvedConflict==Overwrite" --> O3["NO explicit branch — falls through to O<br/>with the ORIGINAL finalFilePath;<br/>staging.ReplaceOnCommit lets the commit overwrite that file (T-F641)<br/>(same asymmetry as diagram 3's ZIP OnConflict gate)"]
    O2 --> O
    O3 --> O
    O["claim finalFilePath (T-F420: a claimed path marks its archive not wholly on disk);<br/>QuarantineFiles.TakeOut(the quarantined file by its literal name, staging\relative path of finalFilePath):<br/>one handle shared for reading only - no link, one name, one stream, no AppContainer entry,<br/>then a rename by handle (another volume: CopyFile by path, the path checked against the handle before and after), asked again after (T-F470, T-F474)<br/>refused = the whole archive fails<br/>a failed move = one ArchiveError for that file (T-F170)<br/>T-F389: the staged file takes the destination's permissions, or is not delivered<br/>ArchiveEntrySecurity.TryMarkKeepingTime(the mark read once for the archive, T-F655, stagedFile)<br/>in EffectiveMotwMode (T-F360)<br/>— from the archive the user chose; the stream moves with the file;<br/>the file keeps the time tar.exe set (T-F298)"] --> Mloop
    P --> Mloop
    Mloop -- yes --> I
    Mloop -- no --> ACC{"T-F462: files found (filter drops included) + first copies kept<br/>+ copies reported not extracted &lt; FileEntriesInScope?"}
    ACC -- yes --> ACCX["throw CoreTextIOException(TarFilesMissing)<br/>before the commit - the archive fails, nothing written"]
    ACC -- no --> CF["T-F197: the same FolderEntryPaths — every folder entry from the pre-scanned<br/>names (or the expanded selection), same root strip, created under<br/>staging, so empty folders arrive too"] --> CM["T-F655: staging.CommitStarts - a file moved in and no longer there<br/>(an antivirus took it) = CannotExtractEntry<br/>staging.CommitInto(actualDest) — the same commit as ZIP (diagram 3):<br/>rename when actualDest is new and nothing is to be renamed (T-F411), else a merge<br/>(new folders moved whole where permissions match, T-F565, the rest per file)<br/>(only a file decided as an overwrite is replaced, T-F641; it clears a read-only target first, T-F419);<br/>each locked destination file = one ArchiveError, a file left out through a link =<br/>SkippedFiles (EntryThroughReparsePoint),<br/>or AccessDenied under a folder whose attributes cannot be read (T-F522), a folder in a file's place = ArchiveError<br/>(DestinationIsAFolder), then the recorded<br/>folder times (T-F298). A cancel before this point leaves nothing at the destination.<br/>T-F408: OnItemExtracted as in diagram 3"]
    CM --> Q2{"totalFiles &gt; 0 &&<br/>extractedCount == 0?<br/>(T-F87 - every file hit P, nothing moved)"}
    Q2 -- yes --> Q3["SkippedFiles += whole-archive entry (AllEntriesSkipped),<br/>unless every skip was the user's own Skip answer (T-F216)<br/>(Path == archivePath); caller does NOT<br/>add this archive to CreatedFiles"]
    Q2 -- no --> Q
    Q3 --> Q["return destDir<br/>(finally: staging disposed; scope.Dispose() — archive closed,<br/>quarantine root deleted, AppContainer SID handle released;<br/>the AppContainer PROFILE itself is never deleted)"]
    Q --> R{{"ArchiveResult.Success is derived (no errors) and Outcome classifies the call (fix phase 7). T-F260: the outer loop records one SourceResult per archive (same rule as diagram 3's node O); DeleteAfterOperation reads only FullyProcessedSources. ExtractAsync removes a DestinationFolder it created when nothing was produced, as ZIP does (T-F309)"}}
```

**What this catches — the confirmed exploit, and one new finding:**
- **Added 2026-07-18 (doc-only, found during a documentation audit — no code gap):** the
  whole-archive compression-bomb decision (`Bomb` node, `TarSandboxedService.cs:225-256`, T-F94)
  had never been drawn here despite sitting directly inside this diagram's own declared source
  function, between gate G and `PreDir`. It runs unconditionally after the pre-scan passes,
  independent of `SelectedEntryPaths` (node G2) — the same "validate the whole archive regardless
  of what subset gets extracted" principle gates D–G already follow.
- **Not drawn here, by the same precedent diagram 3 already established:** T-F113's proactive
  RAR-encryption rejection (`TarSandboxedService.ExtractAsync`'s outer per-archive loop, not
  `ExtractSingleArchiveAsync`) and its reactive `IsLikelyEncryptionFailure` reclassification sit
  outside this diagram's declared scope, the same way diagram 3 excludes `ZipArchiveService.
  ExtractAsync`'s own outer-loop `IsEncryptedZip`/`IsZipFile` gates. Flagged here per the Ground
  Truth Rule rather than silently added or silently ignored — if a future maintainer decides the
  outer-loop exclusion should end, both diagrams need the same call, not just this one.
- **Gate G is the load-bearing check.** It is the only thing standing between this pipeline and
  the reproduced symlink-escape exploit in `DECISIONS.md`'s T-F49 entry (a `link -> ..` symlink
  entry followed by `link/escaped.txt`, which made raw tar.exe write one directory level above
  the extraction root). Any future change that weakens gate G (e.g. widening the character
  whitelist, or trusting `-tvf`'s columns beyond character 0) reopens that exploit. Gates D and F
  run first but do not by themselves block a symlink entry — an entry named `link` with no `..`
  or rooted path in its name passes D cleanly; only G's type check catches it.
- **Whole-archive-reject, no per-entry fallback.** Unlike diagram 3's ZIP chain (where a bad
  entry is skipped and the rest of the archive still extracts), any rejection here
  (`RejTar1`/`RejTar2`/`RejTar3`) throws before `-xf` ever runs — the entire archive produces one
  `ArchiveError` and nothing is written to the final destination. Since T-F52, the quarantine
  scope (staged archive + ACL'd `in\`/`out\`) *does* already exist by this point — the pre-scan
  itself now runs sandboxed, which needs a staged copy — but that's an ephemeral, Pakko-owned
  `%TEMP%` directory the `finally` always cleans up regardless of which branch threw; nothing
  reaches the user's chosen destination either way. This is deliberate (see `DECISIONS.md`), but
  means a single overly-broad future name/type check would silently reject entire legitimate
  archives rather than just skipping one entry.
- **New finding (node K): a reparse-point subdirectory hit during the post-extraction walk is
  silently dropped** — `QuarantineFiles.EnumerateFiles` simply doesn't push it onto its traversal stack,
  recording neither a `SkippedFiles` entry nor an `ArchiveError`. Currently unreachable in normal
  operation, since gate G already rejects any archive containing a symlink entry before `-xf`
  ever runs — this path only matters if gate G is ever weakened, or in the already-documented
  TOCTOU gap between the scan pass and `-xf` (archive modified between the two). Flagged per this
  file's Ground Truth Rule rather than silently patched; not fixed as part of T-F49 since it's
  currently dead code, not a live gap — worth a one-line `SkippedFiles` addition if gate G's
  guarantees are ever loosened.
- **Same `OnConflict` asymmetry as diagram 3:** `Overwrite` has no explicit branch and falls
  through to the commit, which `ReplaceOnCommit` lets overwrite (T-F641) — identical shape to
  `ZipArchiveService`'s gate, confirmed by reading `TarSandboxedService.cs` directly rather than
  assuming parity with diagram 3.
- **T-F06 (2026-07-14): `Ask` resolved the same way as diagram 3's node J0** (node N0 above) — a
  separate `ConflictResolver` instance from `ZipArchiveService`'s, since `TarSandboxedService` is a
  distinct `ExtractAsync` call routed independently by `ExtractionRouter`. An "apply to all"
  decision made while extracting a batch of tar-family archives does not carry over to a ZIP in
  the same user selection, and vice versa — an accepted, documented scope cut, not a bug. See
  `DECISIONS.md`'s T-F06 entry.
- **New (T-F05, node G2/G3): the archive browser's "Extract selected" narrows what `-xf` extracts,
  but never what the pre-scan validates.** Gates D through G run unconditionally, exactly as
  before `SelectedEntryPaths` existed — the branch at G2 only changes the member-argument list
  passed to `-xf`, never whether the whole-archive scan runs. `ExpandSelection` builds that list
  from `allNames` (the same list gate D already validated), so a selected path that is not in it is dropped (`ExpandSelection` adds only names it finds);
  when none is left, nothing is extracted and the call returns `(destDir, true)` (node S0E), as
  ZIP does. Corrected 2026-10-29 (T-F226): this paragraph used to say such a path fails the whole
  `-xf` call with a tar.exe error. See `DECISIONS.md`'s T-F05 entry for tar.exe's member matching.
- **Same `Success`/`SkippedFiles` asymmetry as diagram 3, fixed downstream the same way (T-F87,
  nodes Q2/Q3):** an extraction where every file was skipped (e.g. `OnConflict=Skip` and every
  entry already exists at the destination) still reports `Success=true` — `Success` itself was
  deliberately left as `errors.Count==0` (see `DECISIONS.md`'s "T-F87" entry for why). What Q2/Q3
  add: a whole-archive `SkippedFiles` entry (`Path == archivePath`) when nothing was actually
  moved, and exclusion of that archive from `CreatedFiles`. Since T-F260 the per-archive
  `SourceResult` (node R) is what `DeleteAfterOperation` reads, for both engines; a cancel
  anywhere in this chain now throws out of `ExtractAsync` instead of being reported as success
  (T-F245).

---

## 6. State — MainWindow UI Mode, Element Visibility and Row Dispatch (T-F05, T-F199, T-F111, T-F112)

Redrawn 2026-10-03 (T-F292) from the current source, read in full this session:
`src/Archiver.App/MainWindow.xaml` (`AppTitleBar` + the four `ContentGrid` rows),
`src/Archiver.App/MainWindow.xaml.cs` (row double-tap and key handlers), `src/Archiver.App/App.xaml.cs`
(file activation), `src/Archiver.App/ViewModels/MainViewModel.cs` (every `*Visibility` property,
`EnterBrowseModeAsync`, `ListArchiveWithProgressAsync`, `NavigateIntoNestedArchiveAsync`,
`OpenPendingRowAsync`/`OpenBrowserRowAsync`, `NavigateIntoFolder`, `NavigateToBreadcrumbSegment`,
`NavigateUp`, `CloseArchive`, `RunExtractAsync`'s `closeBrowser`) and App.Core's
`BrowseLocationState`, `BrowserEntryRouting`, `BrowseNavigation`, `NestedArchivePolicy`.

Per-arrow ritual 2026-10-29 (T-F226) from `EnterBrowseModeAsync`, `CanCloseArchive` and every `*Visibility` property: the state diagram and the three checked tables hold; the element table gained the per-format items (T-F388, T-F342), the 7z method, recovery data, the mark-of-the-web option and the card summary, and Test's PAR2 case.

History, in short (detail in `docs/DECISIONS.md`'s T-F05 follow-ups, T-F106, T-F107, T-F98 and wave 4
entries): the browser started as an inline mode swap of sibling rows (T-F05, 2026-07-13, after Row 0
never hid in browse mode); Up climbs out of the archive into real folders and "This PC" instead of
leaving the browser (T-F107); nested archives drill in up to `NestedArchivePolicy.MaxDepth` (T-F98);
the T-F199 redesign replaced the 8-row grid with a title bar, option cards and a footer, and Close
archive (button and Esc, T-F210) came back as the way out; the row decisions moved from code-behind
into App.Core (T-F242, T-F112).

**Three tables below are a contract checked by a test.** `DiagramSixTests`
(`tests/Archiver.App.Core.Tests`) reads every row between a `check:` marker pair and compares it with
`BrowseLocationState.For`, `BrowserEntryRouting` and `BrowseNavigation.DecideUp`; it also requires
the full domain of `For`, every `RowOpenAction` and every `BrowseUpStep`, and a matching
`From --> To` arrow in the state diagram for each Up row. Edit a table and the code together, or the
test goes red. The rest of this section (entry, exit, breadcrumb, drill-in) lives in the WinUI view
model and is checked by reading, not by the test.

```mermaid
stateDiagram-v2
    [*] --> PendingListMode
    PendingListMode --> ArchiveBrowseMode: EnterBrowseModeAsync — pending row double-tap, DecidePendingRow is OpenArchive<br/>or a pending .par2 row whose set names a file (OpensProtectedArchive, T-F275)<br/>or a File activation of one archive (FileActivationRouter Browse, App.xaml.cs EnterBrowseSafelyAsync)<br/>IsBrowsingArchive=true, BrowseScope=Archive, nested stack reset, DeleteAfterOperation=false
    ArchiveBrowseMode --> PendingListMode: listing fails for an archive with no PAR2 files next to it, opened from the pending list or by a File activation (DecideListFailure PendingList) — ListArchiveWithProgressAsync threw (null, its own error dialog)<br/>or result.Success==false (error dialog) — IsBrowsingArchive=false
    ArchiveBrowseMode --> PendingListMode: CloseArchive — button or Esc, CanCloseArchive is IsBrowsingArchive and not IsBusy and no listing or drill-in in flight
    ArchiveBrowseMode --> PendingListMode: browser Extract with DeleteAfterOperation and allowDeleteAfter (a top-level archive), and after RunCleanupAsync the archive file no longer exists (closeBrowser, CloseArchiveCore)

    state ArchiveBrowseMode {
        [*] --> InsideArchive
        InsideArchive --> InsideArchive: Up — ArchiveParentFolder (breadcrumb one segment up)
        InsideArchive --> InsideArchive: Up — PopNestedLevel (restore the parent level, delete the child NestedArchiveCache scope)
        InsideArchive --> RealFolder: Up — ContainingFolder (BrowseScope=RealFileSystem, BrowsedArchivePath=null)
        InsideArchive --> ThisPcState: Up — ThisPc (archive path has no parent folder, defensive)
        RealFolder --> RealFolder: Up — RealParentFolder
        RealFolder --> ThisPcState: Up — ThisPc (at a drive root)
        ThisPcState --> ThisPcState: Up — None (CanNavigateUp false, button disabled)
        InsideArchive --> InsideArchive: OpenFolder — NavigateIntoFolder, or a breadcrumb segment of this level
        InsideArchive --> InsideArchive: DrillIntoNestedArchive — depth below MaxDepth, extracted entry is a real archive and lists<br/>pushes _browseStack — depth already at MaxDepth: error dialog only<br/>a failed extract, detect or list: the new scope is deleted, error dialog, nothing else changes
        InsideArchive --> InsideArchive: breadcrumb segment of an enclosing nested level — no-op (Up pops one level at a time)
        RealFolder --> RealFolder: OpenFolder or a breadcrumb folder segment
        RealFolder --> ThisPcState: breadcrumb segment 0 (This PC)
        ThisPcState --> RealFolder: OpenFolder on a drive (NavigateIntoFolder sets RealFileSystem)
        ThisPcState --> ThisPcState: breadcrumb — no-op (one segment only)
        RealFolder --> InsideArchive: OpenArchive — a real archive on disk, EnterBrowseModeAsync re-enters fresh<br/>or a .par2 row whose set names a file (OpensProtectedArchive, T-F275)
        InsideArchive --> RealFolder: listing fails for an archive with no PAR2 files next to it, opened from a real folder (DecideListFailure BackToRealFolder, T-F319) — LeaveFailedListing restores the folder, then the error dialog
    }
```

**T-F319 (fixed 2026-10-06):** `EnterBrowseModeAsync` reads where the user was before it changes
anything; `BrowseNavigation.DecideListFailure` (`BrowseNavigationTests`) picks the exit when the listing
fails. The destination folder is set only after the archive lists.

**T-F275 step 3c:** an archive whose listing fails stays in `InsideArchive` when
`IRecoveryService.HasFilesFor` found PAR2 files next to it and the failure is not a Group Policy
refusal (`BrowseNavigation.KeepsOpenUnlisted`): nothing is listed, Scan is off,
`BrowseLocationState.WithoutListing` hides the extract actions, the options and delete-after, the
PAR2 line (`RecoveryInfoBar`) carries the listing error, and Test is shown. No dialog, no exit. The
line shows only at a top-level archive (`RecoveryPanel.IsOpenAt`), and where it shows Test is
visible whatever the Test column below says (a tar-family archive is checked by its set). A
`.par2` row that `DecidePendingRow` or `DecideBrowserRow` leaves at None opens the archive its set
protects (`BrowserEntryRouting.OpensProtectedArchive`, then `IRecoveryService.FindArchive`); a
set that names no file is an error dialog and no transition.

**T-F275 step 4c:** the PAR2 line carries a Repair button while `RecoveryPanel.OffersRepair`.
`RepairBrowsedArchiveCommand` stays in `InsideArchive` while it runs; when a copy was written,
`EnterBrowseModeAsync` re-enters on the copy (`InsideArchive --> InsideArchive`, fresh, as for any
archive opened from disk). A copy that cannot be written leads to an error dialog and a folder
choice, not a transition.

### Where the user is — what the browser offers (`BrowseLocationState.For`)

`insideArchive` is `IsBrowsingArchive && BrowseScope == Archive`; `nested` is `_browseStack.Count > 0`.
Outside an archive the stack is always empty, so that row is unreachable but still pinned. Test
no longer depends on the format (T-F397: the tar engine tests what it reads; it was ZIP only).

<!-- check:browse-location -->
| insideArchive | nested | Extract selected/all | Options cards | Test | Delete-after | Outside-archive info | Where |
|---|---|---|---|---|---|---|---|
| yes | no | yes | yes | yes | yes | no | an archive opened from disk |
| yes | yes | yes | yes | yes | no | no | a nested archive (a temp copy) |
| no | no | no | no | no | no | yes | real folder or This PC |
| no | yes | no | no | no | no | yes | unreachable |
<!-- /check -->

### What a double-click on a row does (`BrowserEntryRouting`, T-F111)

The pending list calls `DecidePendingRow` (double-tap only; its keys are Delete and the menu key),
the browser `DecideBrowserRow`; Enter on a browser row
(`ArchiveBrowserList_PreviewKeyDown`) is the same `OpenBrowserRowAsync`. "Archive on disk" is the
magic-byte probe, run off the UI thread; `-` means the probe must not run. A row name ending in `/`
is a folder. "Browse work in flight" is `BrowseWork.InFlight` read before the row opens its own
scope (T-F611): a listing, preview or drill-in still running, whose end would write over what the
row starts.

<!-- check:row-open -->
| List | isBusy | Browse work in flight | insideArchive | Row | Archive on disk | Action |
|---|---|---|---|---|---|---|
| pending | yes | - | - | report.zip | - | None |
| pending | no | - | - | docs/ | - | None |
| pending | no | - | - | report.dat | no | None |
| pending | no | - | - | report.zip | yes | OpenArchive |
| browser | yes | no | yes | inner.zip | - | None |
| browser | no | no | yes | docs/ | - | OpenFolder |
| browser | no | no | no | docs/ | - | OpenFolder |
| browser | no | no | no | report.dat | yes | OpenArchive |
| browser | no | no | no | report.dat | no | None |
| browser | no | no | yes | inner.zip | - | DrillIntoNestedArchive |
| browser | no | no | yes | photo.jpg | - | Preview |
| browser | no | no | yes | setup.exe | - | ExtractWithWarning |
| browser | no | yes | yes | docs/ | - | OpenFolder |
| browser | no | yes | yes | setup.exe | - | None |
| browser | no | yes | no | report.dat | - | None |
<!-- /check -->

```mermaid
flowchart TD
    DT["double-tap a row, or Enter on a browser row"] --> L{"which list"}
    L -- pending --> PB{"IsBusy or a folder"}
    PB -- yes --> N1["None"]
    PB -- no --> PA{"magic bytes say archive"}
    PA -- yes --> OA1["OpenArchive — EnterBrowseModeAsync"]
    PA -- no --> N1
    L -- browser --> BB{"IsBusy"}
    BB -- yes --> N2["None"]
    BB -- no --> BF{"folder"}
    BF -- yes --> OF["OpenFolder — NavigateIntoFolder"]
    BF -- no --> BW{"browse work in flight"}
    BW -- yes --> N2
    BW -- no --> BI{"inside an archive"}
    BI -- no --> BA{"magic bytes say archive"}
    BA -- yes --> OA2["OpenArchive — EnterBrowseModeAsync"]
    BA -- no --> N2
    BI -- yes --> BE{"recognized archive extension"}
    BE -- yes --> DR["DrillIntoNestedArchive — NavigateIntoNestedArchiveAsync"]
    BE -- no --> BP{"PreviewPolicy.IsPreviewable"}
    BP -- yes --> PV["Preview — PreviewBrowserEntryAsync"]
    BP -- no --> EW["ExtractWithWarning — ExtractSingleBrowserEntryWithWarningAsync"]
```

### Where Up goes (`BrowseNavigation.DecideUp`, T-F112)

The button, Backspace and Alt+Up all run `NavigateUpCommand`. `-` in the archive column means no
archive path (null).

<!-- check:browse-up -->
| Scope | Folder path | Nested depth | Archive path | Step | From | To |
|---|---|---|---|---|---|---|
| Archive | docs/2026 | 0 | C:\a\b.zip | ArchiveParentFolder | InsideArchive | InsideArchive |
| Archive | docs | 2 | C:\Temp\inner.zip | ArchiveParentFolder | InsideArchive | InsideArchive |
| Archive |  | 1 | C:\Temp\inner.zip | PopNestedLevel | InsideArchive | InsideArchive |
| Archive |  | 0 | C:\a\b.zip | ContainingFolder | InsideArchive | RealFolder |
| Archive |  | 0 | C:\b.zip | ContainingFolder | InsideArchive | RealFolder |
| Archive |  | 0 | - | ThisPc | InsideArchive | ThisPcState |
| RealFileSystem | C:\a\b | 0 | - | RealParentFolder | RealFolder | RealFolder |
| RealFileSystem | C:\ | 0 | - | ThisPc | RealFolder | ThisPcState |
| ThisPc |  | 0 | - | None | ThisPcState | ThisPcState |
<!-- /check -->

### Element visibility (keyed by element, not by grid row)

| Element (`MainWindow.xaml`) | Shown when (`MainViewModel`) |
|---|---|
| `AppTitleBar` | always |
| Row 0, create toolbar: Add files, Add folder, Hash, About | `IsPendingListVisibility` = not `IsBrowsingArchive` |
| Row 0, browse toolbar: Scan, Close archive (Esc), About | `IsBrowsingArchiveVisibility`; Scan enabled when not busy and `BrowsedArchivePath` set (inside an archive) |
| Row 0, browse toolbar: Test | `TestArchiveVisibility` = browsing and (`ShowsTest`, table above, or the PAR2 line shows, T-F275) |
| Row 1, `FileListView` with sortable header | `IsPendingListVisibility` |
| Row 1, empty drop zone (own Add buttons) | inside the pending grid, `IsFileListEmptyVisibility` = `FileItems.Count == 0` |
| Row 1, `BrowseBreadcrumbRow` (Up, `BreadcrumbBar`), `BrowseHeader`, `ArchiveBrowserListView` | `IsBrowsingArchiveVisibility`; the list is disabled while busy |
| Encryption badge in `BrowseBreadcrumbRow` | `EncryptionBadgeVisibility` = browsing, scope Archive, `_browseEncryption.IsEncrypted` |
| `BrowseInfoBar` | `IsBrowseInfoOpen` = browsing and (outside-archive info or the encryption badge) |
| Row 2, `OptionsScroll` | `OptionsVisibility` = not browsing, or `ShowsOptions`; `OptionsOpacity` 0.55 on an empty create list |
| `NewArchiveCard` | `NewArchiveCardVisibility` = not browsing; collapsed (summary shown) when the list turns archives-only, reopened when it stops |
| Format items | one `*FormatVisibility` each = `FormatVisibility(format)`: the policy lets Core create it (allowed, not blocked, tar.exe not disabled for the tar family; fixed per run, T-F388); 7z also only once tar.exe's 7z writer answered (T-F342) |
| 7z method | `SevenZipMethodVisibility` = format 7z |
| Recovery data (PAR2) | `RecoveryDataVisibility` = `RecoveryDataOption.IsOffered(policy)` (T-F275) |
| Mark of the web option | `DownloadMarkVisibility` = `DownloadMarkOption.For(...)`: an extraction is the action and an archive is marked; under a policy it shows the policy's choice and cannot be changed (T-F360) |
| New archive card summary | `NewArchiveSummaryVisibility` = the card collapsed |
| Encrypt checkbox / "ZIP only" note | `EncryptCheckVisibility` = Zip, `EncryptZipOnlyVisibility` = not Zip |
| Inline password panel | `EncryptionPanelVisibility` = `InlinePasswordState.Applies` (ticked and Zip) |
| `DestinationCard` (destination, conflict, open folder) | whenever `OptionsScroll` is |
| Delete-after checkbox and Recycle Bin note | `DeleteAfterVisibility` = not browsing, or `OffersDeleteAfter` |
| Footer progress bar and Cancel | `IsOperationRunningVisibility` = `IsBusy` (diagram 2's concern) |
| Footer result/selection/preview line | `FooterTextVisibility` = `FooterLine.Pick` is not None; Show in folder and Details only on an outcome |
| Footer status line | `StatusLineVisibility` = not an outcome line |
| Footer Clear, Extract, Compress | `IsPendingListVisibility`; Extract and Compress swap columns 3 and 4 so the accent action is rightmost |
| Footer Extract selected, Extract all | `BrowseExtractActionsVisibility` = browsing and `ShowsExtractActions` |

Checked against the code with no finding: every element named in the old diagram's 8-row table has a
place above; nothing visible in browse mode calls a create-only command; the browse-mode `ListView`'s
explicit `VirtualizingStackPanel` is the deliberate exception recorded in `docs/DECISIONS.md`'s T-F05
entry (its rows have no late async properties).

---

## 7. Sequence — AMSI threat scan (T-F146)

Sources read for this diagram (re-derived 2026-09-29, T-F258): `src/Archiver.ShellExtension/ExplorerCommands.cpp`
(`ScanCommand::GetState`/`Invoke`), `ShellExtUtils.cpp` (`BuildScanArgs`), `src/Archiver.Shell/ShellCommands.cs`
(`ScanAsync`), `src/Archiver.Core/Services/AntivirusScanService.cs` (`ScanAsync`, `ScanZipArchiveAsync`,
`ScanEncryptedEntryAsync`, `ScanOneEntryAsync`, `ScanTarArchiveAsync`, `ScanExtractedFilesAsync`),
`src/Archiver.Core/Services/Sandbox/TarSandboxScope.cs` (`CreateAsync`, `Dispose`),
`src/Archiver.App/ViewModels/MainViewModel.cs` (`ScanArchiveFromBrowserAsync`). Per-arrow ritual 2026-10-29 (T-F226): `TakeUsablePaths` (T-F406), `ArchiveFormatPolicy.ClassifyAsync` (T-F350), `ScanTarArchiveAsync`'s pre-created folders and its member list (T-F410) drawn now. Two entry points
converge on the same `AntivirusScanService.ScanAsync`; `Archiver.CLI` has no scan command.

```mermaid
sequenceDiagram
    participant Explorer
    participant ScanCommand as ScanCommand (COM)
    participant Shell as Archiver.Shell (ShellCommands.ScanAsync)
    participant Browser as MainViewModel<br/>(ScanArchiveFromBrowserAsync)
    participant Service as AntivirusScanService
    participant Amsi as IAmsiScanner (amsi.dll)
    participant Sandbox as TarSandboxScope<br/>(AppContainer + Job Object)
    participant Dialog as OperationMessages.ForScan /<br/>ShowThreatScanResultAsync

    Explorer->>ScanCommand: GetState → ECS_ENABLED iff AnyPathIsSupportedArchive(paths, menu policy)
    Explorer->>ScanCommand: Invoke
    ScanCommand->>Shell: RunShellCommand(BuildScanArgs()) — "--scan --paths-stdin", paths on stdin (T-F235)
    Shell->>Shell: CreateScanServiceAsync, ui.Begin(title, Percent, endsWithResult: true) - started at once, not deferred (T-F356) — one IOperationUi session (T-F268, diagram 8)
    Shell->>Service: ScanAsync(options with ResolvePasswordAsync = session.AskPasswordAsync, session.Progress, session.Cancellation)
    Browser->>Service: ScanAsync(options with ResolvePasswordAsync = BrowsePasswordResolver)<br/>(same call, different frontend)

    Service->>Service: InputPaths.Problem per path - an empty or unparseable one is Inconclusive (T-F406)<br/>ArchiveFormatPolicy.ClassifyAsync - tar.exe is asked for its capabilities only<br/>when the policy leaves a tar-family format open (T-F350) - then a policy-blocked "zip"<br/>moves every ZIP bucket path to Unsupported (T-F250)
    Note over Service: every Unsupported path becomes an Inconclusive finding, no AMSI call
    alt no ZIP or tar-family path left
        Service-->>Dialog: result from those findings alone
    else no AMSI provider registered (AmsiProviderCheck)
        Service-->>Dialog: every remaining archive Inconclusive (NoAntivirusRegistered)
    else only providers measured to answer Clean for EICAR (AmsiProviderCheck.Classify, T-F448)
        Service-->>Dialog: every remaining archive Inconclusive (ScanProviderDoesNotReport)
    else scanner factory throws InvalidOperationException (AmsiInitialize/OpenSession failed)
        Service-->>Dialog: every remaining archive Inconclusive (ScanSessionFailed)
    else one AMSI session for the whole call
        Service->>Service: new PasswordResolver(options.ResolvePasswordAsync, maxAttempts: 3)<br/>— one for every archive of the call (T-F194)

        loop each ZIP archive (strictly sequential)
            alt ZipCatalog.Open or its first walk throws IOException / UnauthorizedAccess / InvalidData
                Service-->>Service: archive Inconclusive (ScanCannotReadArchive)
            else opened
                opt the archive has an encrypted entry (IsEncryptedZip — each batch locates its entries, T-F529)
                    Service->>Service: ResolveArchivePasswordAsync — the frontend's prompt
                end
                loop each file entry (the selected subset, if any)
                    alt encrypted entry
                        Note over Service: no password → Inconclusive (PasswordProtected)<br/>over 256 MiB by either header → Inconclusive (TooLarge)<br/>wrong password / unsupported method / failed authentication → Inconclusive
                        Service->>Amsi: on success: ScanBuffer(plaintext) — a Clean or policy-blocked result<br/>stands only if the stream then reaches its verified end (else Inconclusive, T-F194)
                    else plain entry
                        Service->>Amsi: ScanBuffer(bytes, name) — size cap first, an empty entry<br/>is Clean without a call (T-F247)
                    end
                    Amsi-->>Service: Clean / ThreatDetected only on S_OK, 0x4000-0x4fff blocked by admin policy is<br/>Inconclusive (ScanEntryBlockedByPolicy, T-F446), any other answer (even a positive one, T-F444)<br/>is InvalidOperationException → this entry Inconclusive
                    Note over Service: IOException / UnauthorizedAccess / InvalidData while reading → this entry Inconclusive
                end
            end
        end

        loop each tar-family archive (strictly sequential)
            Service->>Sandbox: ISandboxedArchiveReader.OpenAsync (the gate chose tar.exe, T-F470) → TarExeReader → CreateAsync(needsOutputDir: true) — tar.exe signature check,<br/>archive opened read-only (tar.exe gets it as stdin, T-F233), quarantine + "out\"
            Service->>Sandbox: ScanForUnsafeEntriesAsync (T-F49 pre-scan, a listing run)
            alt rejected, signature failure, sandbox setup failure or IOException
                Sandbox-->>Service: throws
                Service-->>Service: archive Inconclusive (the exception's own text)
            else accepted
                Note over Service: every folder the names imply is pre-created by its raw name<br/>(a name Windows refuses throws IOException: archive Inconclusive)
                Sandbox->>Sandbox: tar -x into "out\" - a selection is ExpandSelection over the listing, read from list\members.txt (T-F410), each name as the bytes tar.exe printed for it, else refused (T-F465).<br/>A selection that matches no name is an empty list, which tar.exe reads as every entry: the whole archive is scanned
                alt tar.exe exit code not 0
                    Service-->>Service: archive Inconclusive (ScanCannotExtract)
                else extracted
                    loop each file in "out\" (QuarantineFiles.EnumerateFiles)
                        alt file removed or locked before reading (real-time AV race)
                            Service-->>Service: entry Inconclusive (ScanRemovedOrBlocked)
                        else read
                            Service->>Amsi: ScanBuffer — same size cap and empty-entry rule
                            Amsi-->>Service: Clean / ThreatDetected, a policy block or failure → Inconclusive
                        end
                    end
                    opt T-F171: same-named file entries
                        Sandbox->>Sandbox: tar -x -q into quarantine "first\"<br/>(first copies — every file there is scanned the same way)
                    end
                    alt T-F462: fewer files scanned than FileEntriesInScope - a first copy counts only when TarNames.JudgeExtracted finds the listing faithful
                        Service-->>Service: archive Inconclusive (ScanFilesMissing, the count after a colon)
                    end
                end
            end
            Sandbox->>Sandbox: finally Dispose() — archive handle closed, quarantine deleted best-effort<br/>(the user's archive is never inside the quarantine, T-F233)
        end

        Service->>Amsi: Dispose() (CloseSession, Uninitialize)
        Service-->>Dialog: ThreatScanResult — ThreatDetected if any, else Inconclusive if any, else Clean.<br/>Findings keeps the threats and inconclusive entries, CleanEntries counts the rest (T-F544)
    end

    Note over Shell: OperationCanceledException, or the session was cancelled → no message
    Dialog->>Dialog: Clean → "No threats found"<br/>Threat/Inconclusive → grouped per-finding list<br/>(Inconclusive NEVER rendered as Clean)
```

**T-F258 (2026-09-29):** re-derived from the code. Added since the last drawing: Explorer's paths
arrive over stdin and Shell's scan runs in one `IOperationUi` session; the password branch for
encrypted ZIP entries (T-F194); the AMSI session and per-entry failure branches (T-F247); tar
extraction's non-zero exit; the quarantine no longer holds a link to the user's archive (T-F233,
which also removed T-F248's read-only leftover), and its deletion is best-effort.

**Why this is a real defense, not decoration:** every branch that doesn't reach `Amsi.ScanBuffer`
(unsupported format, blocked by policy, no provider, rejected tar archive, oversized entry,
vanished quarantine file) produces an explicit `Inconclusive` finding with a stated reason —
there is no path through `AntivirusScanService.ScanAsync` that silently returns `Clean` for an
archive or entry it never actually examined. The one `Clean` without a `ScanBuffer` call is an
empty entry (T-F247): there are no bytes to examine, and AMSI rejects a zero-length buffer. This was the exact concern `advisor` raised before
implementation started (docs/DECISIONS.md's T-F146 entry) and is what the Phase A test suite
(`AntivirusScanServiceTests.cs`, `AntivirusScanServiceTarTests.cs`) exercises directly, one branch
at a time.

---

## 8. Sequence — Explorer operation window helper (T-F268 steps 4-5)

Sources read for this diagram: `src/Archiver.Shell/Program.cs`, `src/Archiver.Shell/HelperOperationUi.cs`,
`src/Archiver.Shell/HelperProcessLauncher.cs`, `src/Archiver.Shell/OperationWindowText.cs`,
`src/Archiver.Shell/DeferredOperationSession.cs`, `src/Archiver.Shell/HandleListProcess.cs` (T-F356),
`src/Archiver.OperationUi/HelperApp.cs`, `src/Archiver.OperationUi/ShellPipe.cs`,
`src/Archiver.OperationUi/OperationWindow.cs`, `src/Archiver.OperationUi.Core/OperationWindowModel.cs`,
`src/Archiver.OperationUi.Protocol/Messages.cs`; for T-F642 `src/Archiver.Shell/SharedWindowLauncher.cs`,
`src/Archiver.OperationUi.Core/SharedWindowServer.cs`, `SharedWindowAdmission.cs`, `OperationListModel.cs` and
`src/Archiver.OperationUi/SharedWindowApp.cs`.

Per-arrow ritual 2026-10-29 (T-F226): Esc on an open prompt answers that prompt (it cancels only without one), `Complete` after the window closed or the helper failed shows the result through the fallback's `ShowMessage`, no fallback session starts once `Complete` has begun, and the fallback's `Begin` carries the style.

`Program.cs` gives `ShellCommands` a `HelperOperationUi` with `Win32OperationUi` (diagram 1's
windows) as its fallback. Conflict and password prompts are asked inside the helper window
(step 5); step 4's hand-over of the whole operation to Win32 at the first prompt is gone.

T-F432 adds no message and no state: the window's taskbar button is read from the model on every
render (`IndicatorState`, `IndicatorPercent`: Running is green, or yellow while a prompt is queued
or the run is paused; Result is red for `ResultSeverity.Error`, else cleared; Starting and Closed
show nothing).

T-F578 (protocol 3): Shell owns the run's pause (`OperationPause`, in Core, shared with the App).
The window only asks (`PauseRequested`, the state wanted) and shows what Shell sends back
(`PauseState`); a paused run sends no progress, so the state never waits for one. Updated
2026-12-05 from `HelperOperationUi.cs` (`Report`, `OnPauseRequested`, `Fail`, the `WindowClosed`
case, `Dispose`), `DeferredOperationSession.cs`, `OperationWindowModel.cs` and `OperationWindow.cs`.

T-F642 (protocol 4): every Explorer command joins one shared window, a row per command over its own connection to
a named pipe; the operation's own window below is now the fallback for when the shared one is not there. Each row
runs the same `OperationWindowModel` and the same messages as before, so everything after the handshake holds per
row. Esc answers only a prompt; closing the whole window asks once and cancels every running row, each ending on
its own `Complete`. The window process leaves 3 s after its last row. Updated 2026-12-21 from the files above.

```mermaid
sequenceDiagram
    participant Cmd as ShellCommands
    participant HUI as HelperOperationUi (Shell)
    participant H as Archiver.OperationUi.exe
    participant W as Win32OperationUi (fallback)
    actor User

    Cmd->>HUI: Begin(title, style, endsWithResult)
    opt not endsWithResult (Extract, Archive) — T-F356
        Note over HUI: DeferredOperationSession keeps the archive name and the latest progress.<br/>Nothing below starts until 0.5 s have passed, a prompt is asked or a result is to be shown —<br/>a clean operation that ends first never starts the helper
    end
    Note over HUI,H: T-F642 — SharedWindowLauncher first: H is one --serve process for every Explorer command, a row per Shell
    alt the shared window's pipe answers and its program is Archiver.OperationUi.exe from Shell's own folder
        HUI->>H: connect to Pakko.OperationWindow.(protocol).(culture).(integrity).(session).(SID hash), Hello
        H-->>HUI: HelperReady — a row, the rest as below over this one connection
    else no such pipe
        HUI->>H: under a Local mutex, CreateProcessW --serve with no handle inherited, then connect as above —<br/>the session reads its HelperReady, and a Refused fails over to the Win32 windows
    else Refused(Closing), or the connection ended without an answer — the window on its way out
        HUI->>H: one new start, as above
    else Refused(Full), no answer in 5 s, a busy pipe past 0.5 s or another program on it — not a byte sent
        Note over HUI,H: the operation's own window, the rest of this diagram as before
    end
    Note over HUI,H: in the shared window Kill ends only this connection, WindowClosed is this row closed, and the process stays for the other rows
    alt launcher throws — exe missing or CreateProcess failed
        HUI->>W: Begin(title, style) — the whole operation uses the Win32 windows
    else helper started
        HUI->>H: CreateProcessW with a handle list (absolute path, --in handle --out handle)<br/>two anonymous pipes and no other handle inherited, Shell's client copies disposed at once, AllowSetForegroundWindow(pid)
        HUI->>H: Hello(culture, RTL, labels), Begin(title, kind, elapsed ms) — queued, a pump task writes every frame
        H->>H: OperationWindowModel, window built hidden
        H-->>HUI: HelperReady(version)
        opt no ready within 5 s, or another protocol version (no fallback session once Complete has started)
            HUI->>H: Kill
            HUI->>W: Begin(title, style) — a fallback session takes over
        end
        loop while the operation runs
            Cmd->>HUI: BeginItem(name, i, n) / Progress.Report
            HUI->>H: Item, Progress — progress coalesced into one pending slot, at most every 50 ms
        end
        Note over H: shown 1 s after Begin less the elapsed time it carries, or at once for a result —<br/>a clean operation faster than that shows nothing
        opt a report whose CanPause differs from the last (ZIP's byte loops below 100 %, T-F578)
            HUI->>H: PauseState(available, paused) — the Pause button shows or goes
        end
        opt user presses Pause or Resume
            H-->>HUI: PauseRequested(the state wanted) — the window changes nothing itself
            HUI->>HUI: OperationPause.Request — PauseGate.Pause / Resume when the run can pause —<br/>on resume the speed and the time left start again
            HUI->>H: PauseState(available, paused) — always, taken or not — paused: yellow, Resume, the Paused line after the status
        end
        alt user presses Cancel, Esc or the title bar X
            H-->>HUI: CancelRequested - the window stays and says Cancelling (T-F591): the bar indeterminate, Cancel off,<br/>no Pause, the taskbar cleared — Item, Progress, PauseState and prompts that still come are dropped
            HUI->>Cmd: session.Cancellation cancelled → OperationCanceledException → Dispose — no failover
            HUI->>H: Complete(null) once the run has stopped and cleaned up (Dispose)
            H-->>HUI: WindowClosed — waited for up to 3 s, then the helper is killed
            opt a row closed before its Begin (Cancel all, T-F642)
                H-->>HUI: CancelRequested, then WindowClosed at once - WindowClosed alone is a window gone, not a cancel
            end
            opt Esc or the X again while cancelling
                H-->>HUI: WindowClosed at once - a wind-down that never ends leaves no window nobody can close
            end
            opt pipe ends while cancelling
                HUI->>HUI: Fail - no fallback dialog takes over a cancelled run (T-F591)
            end
        else pipe ends without WindowClosed — helper crashed or was killed
            HUI->>HUI: OperationPause.Release — a paused run resumes: the Win32 dialog has no Resume (T-F578)
            HUI->>W: Begin(title, style) + BeginItem(current archive), unless Complete has started<br/>Win32 carries the rest — progress, Cancel, prompts, result
        else Core asks for a password, a conflict decision or a bomb confirmation
            HUI->>H: AskConflict(id, path, both files' details) / AskPassword(id, archive) / AskConfirm(id, texts) — kept by id until answered
            H->>H: the prompt replaces the progress part, the window shows at once
            alt user answers, or presses Esc (Skip with the checkbox as ticked / no password / no, as the Win32 dialogs' IDCANCEL)
                H-->>HUI: ConflictAnswer / PasswordAnswer / ConfirmAnswer(id) — an unknown id or the wrong kind is ignored
            else user presses Cancel or X during the prompt
                H-->>HUI: CancelRequested - the prompt goes, the window says Cancelling as above
                HUI->>Cmd: the operation is cancelled, then the prompt returns Skip / no password / no without asking (T-F638)
            else pipe ends without WindowClosed
                HUI->>W: Begin(title, style) + BeginItem, then the same prompt asked again — never decided for the user
            end
        else operation finishes
            Cmd->>HUI: Complete(message)
            alt the window already closed (the user, as the operation finished) or the helper failed, with no takeover
                HUI->>W: ShowMessage(message) when there is one, nothing sent to the helper —<br/>after a cancel and a closed window only a warning or an error (T-F642)
            else null (a clean Extract/Archive) before HelperReady — nothing can be on screen yet
                HUI->>H: Kill — no Complete is sent and nothing is waited for (T-F351)
            else null
                HUI->>H: Complete(null)
                H-->>HUI: WindowClosed — waited for up to 3 s, then the helper is killed
            else result
                HUI->>H: Complete(result)
                User->>H: Close
                H-->>HUI: WindowClosed — Complete blocks until then, as MessageBoxW did
                opt pipe ended before WindowClosed
                    HUI->>W: ShowMessage(message) — no progress window flashes just for the result
                end
            end
        end
    end
```

**What this catches:** the three ways the helper can end — the user closing it (a cancel), a
clean end (`WindowClosed` after `Complete`), and a crash (EOF with no `WindowClosed`) — are told
apart only by that last frame. A helper that exits without writing it turns every normal close
into a spurious Win32 failover, so `ShellPipe.Send` writes synchronously before the window closes.
A prompt is completed by exactly one of: the helper's answer, the fallback re-asking it after a
crash, or the safe answer after a cancel — whoever removes it from the pending map under the lock.

---

## 9. Activity — Archive creation routing (T-F223)

Sources read for this diagram (2026-09-29): `src/Archiver.Core/Services/ArchiveCreationRouter.cs`;
`ZipArchiveService.cs` — `ArchiveAsync`, `ResolveEncryptionPasswordAsync`, `ArchiveSingleArchiveModeAsync`,
`ArchiveSeparateArchivesModeAsync`, `ResolveSeparateArchivePlansAsync`, `ArchiveSingleSeparatePathAsync`;
`TarSandboxedService.cs` — `CompressAsync`, `ProcessSeparateArchivesAsync`, `CompressToArchiveAsync`,
`AppendSourcesToTarArgs`, `CountRecursiveEntriesAndBytes`, `RunUnsandboxedTarAsync`; the callers
`MainViewModel.ArchiveAsync`, `ShellCommands.ArchiveAsync` and `Archiver.CLI`'s `BuildArchiveOptions`/
`CliArgumentParser` (`-t{type}`). Updated 2026-10-10 for T-F275 step 2 from `ArchiveCreationRouter.cs`,
`Recovery/RecoveryDataWriter.cs` and `Recovery/RecoveryProgressSplit.cs`. Updated 2026-10-12 for
T-F390, T-F391 and T-F342 (Core) from `TarSandboxedService.cs` (`CompressAsync`, `CompressToArchiveAsync`,
`BuildCreationArgs`, `WriteExcludeList`, `ReportVanished`, `ReportCreationFailure`, `LeaveOutLinks`).

Updated 2026-10-17 for T-F406 from `DestinationFolder.TryCreate` and `InputPaths.Problem` at the entry of `ZipArchiveService.ArchiveAsync` and `TarSandboxedService.CompressAsync`.

Updated 2026-10-18 for T-F414 and T-F410 wave C from `SourceEntryNames.cs`, `DirectoryWalker.cs`,
`ZipArchiveService.cs` (`ArchiveAsync`, `AddOneSourcePathToArchiveAsync`, `ArchiveSeparateArchivesModeAsync`),
`Zip/WorkItemEnumerator.cs`, `TarSandboxedService.cs` (`CompressAsync`, `WriterRefusalAsync`,
`AppendSourcesToNameList`, `LeaveOutFiltered`) and `Archiver.CLI`'s `CliArchiveSources`, `Program.cs`
`RunArchiveAsync`; the T-F403 codec refusal (`ArchiveFormatPolicy.GetTarCreationRefusalReason`), missing
here since 2026-10-16, drawn from the same reading.

Updated 2026-10-18 for T-F411 wave E from `ArchiveCreationRouter.cs` (`Engine`, `SetTimeFromNewestSource`),
`NewestSourceTime.cs`, `ZipArchiveService.cs` (`ArchiveSingleArchiveModeAsync`, `ArchiveSingleSeparatePathAsync`,
`AddEntryFromFileAsync`), `Zip/ParallelSingleArchiveWriter.cs` (`CompressionSettings`, `ComputeWindowCapacity`)
and `Archiver.CLI`'s `Program.cs` (`RunArchiveAsync`, `DeleteArchivedSourcesAsync`), `CliSourceDeleter.cs`.

Per-arrow ritual 2026-10-29 (T-F226) from `ArchiveCreationRouter.cs`, `ZipArchiveService.ArchiveAsync`, `DestinationFolder.ReservedArchiveName`, `ArchiveTempFile.RemoveOldArchiveInsideSources`, `RunSourceFiles`, `TarSandboxedService.cs` (`CompressAsync`, `CreationRefusalAsync`, `SingleFileRefusal`, `WriterRefusalAsync`, `ProcessSeparateArchivesAsync`, `CompressToArchiveAsync`, `BuildCreationArgs`, `AppendCompressionFilterArgs`, `ReportCreationFailure`, `ReportVanished`): drawn now are the device-name refusal (ZR/TR, T-F419 D), the one-file formats (TSF, T-F413), a source never replaced by its own archive (T-F421), the old archive deleted first when it lies inside a source folder, and T-F396/T-F429's failure and progress reading.

Updated 2026-12-05 for T-F576 from `TarSandboxedService.cs` (`CompressAsync`, `CreationRefusalAsync`, `CompressToArchiveAsync`), `TarSandboxedService.HelperCreation.cs` (`WriterForAsync`, `CompressWithHelperAsync`, `PlanHelperSources`, `FeedItems`), `Sandbox/HelperWriter.cs` (`CreateAsync`, `Feed`), `Sandbox/ArchiveintGate.cs` (`WriterAsync`) and `Sandbox/QuarantineLocation.cs` (`HelperMayWriteNear`): the route through the archive helper.

Updated 2026-12-06 for T-F579 from `TarSandboxedService.HelperCreation.cs` (`WriterForAsync`, `CompressFromFeedAsync`, `WithDotNet`, `WithHelper`), `TarSandboxedService.cs` (`CreationRefusalAsync`, `TarExeRefusalAsync`, `ChunkChoice`), `DotNetTarWriter.cs`, `ArchiveFormatPolicy.cs` (`TarExeCreationRefusal`) and `CompressionThreads.ForChunks`: the writer in Pakko's own process.

Updated 2026-12-17 for T-F616 from `Sandbox/SevenZipStreamWriter.cs` (`Applies`, `CreateAsync`), `Sandbox/XzLzma2Reader.cs` (`CopyAsync`), `IO/SevenZipHeaderWriter.cs` and `Sandbox/HelperWriter.cs` (`Feed`, the S frame): a 7z on several threads.

Updated 2026-12-18 for T-F624 from `TarSandboxedService.HelperCreation.cs` (`WriterForAsync`, `WithDotNet`), `Sandbox/HelperBzip2Chunks.cs` and `IO/ChunkedCompressionStream.cs` (`CreateBzip2`, the stream's own cancellation): bzip2 in chunks.

Updated 2026-12-18 for T-F629 from `Sandbox/SevenZipStreamWriter.cs` (`HeaderLevel`, `CreateAsync`) and `IO/SevenZipHeaderWriter.cs` (`WriteEncodedHeader`): the 7z header compressed.

```mermaid
flowchart TD
    F1["App: Format combobox, SelectedArchiveMode,<br/>inline password when Encrypt applies (ZIP only),<br/>recovery data 5/10/20 % unless DisableRecoveryData"] --> R
    F2["Shell: Add to X.zip, X.7z or X.tar.gz<br/>SingleArchive, OnConflict=Rename, no password, no recovery data"] --> R
    F3["CLI a: -t zip / tar / tar.gz ... (default zip), -tgzip / -tbzip2 / -txz: one file without tar (T-F413), SingleArchive,<br/>-y → Overwrite else Skip, -p refused by the parser for tar-family,<br/>-rr N → RecoveryPercent, -rr with -so refused by the parser.<br/>CliArchiveSources (T-F414, T-F410): sources by 7-Zip's prefix rule → SourceNameParts,<br/>masks searched once per prefix, -x → EntryFilter; a missing name is a warning (exit 1),<br/>none left → exit 2 and Core is not called.<br/>T-F411: -mmt → MaxThreads, -stl, -ssw, -sse → their options; -sdel: a volume root or a source<br/>holding the current folder → exit 7, else CliSourceSnapshot lists the sources before Core runs"] --> R
    R{"ArchiveCreationRouter: format allowed by<br/>AllowedFormats/BlockedFormats?"} -- no --> RE1["Errors += CreationFormatBlocked"]
    R -- yes --> R2{"DisableTarExtraction and format is not Zip?"}
    R2 -- yes --> RE2["Errors += TarCreationDisabled — tar.exe never starts"]
    R2 -- no --> RR1{"RecoveryPercent outside 0 to 100?"}
    RR1 -- yes --> RRE1["Errors += RecoveryPercentInvalid"]
    RR1 -- no --> RR2{"RecoveryPercent over 0 and DisableRecoveryData?"}
    RR2 -- yes --> RRE2["Errors += RecoveryDataDisabled — nothing written"]
    RR2 -- no --> R3{"Format == Zip?"}

    R3 -- yes --> Z0["ZipArchiveService.ArchiveAsync: trim trailing separators (T-F153)"]
    Z0 --> ZN{"SourceEntryNames.Create: a SourceNameParts count the path cannot give,<br/>or one source's name inside another's? (T-F414)"}
    ZN -- yes --> ZNE["return: Errors += SourceNamePartsInvalid / SourceNamesOverlap, nothing written"]
    ZN -- no --> ZR{"SingleArchive and ExactFileName a device name<br/>(CON, NUL ...)? (T-F419 D, ReservedArchiveName)"}
    ZR -- yes --> ZRE["return: Errors += ArchiveNameReserved, every source NotProcessed"]
    ZR -- no --> ZD{"DestinationFolder.TryCreate fails? (T-F406, before any prompt)"}
    ZD -- yes --> ZDE["return: Errors += CannotCreateArchive with the OS text, nothing written"]
    ZD -- no --> Z1{"ResolvePasswordAsync set?"}
    Z1 -- yes --> Z2["ResolveEncryptionPasswordAsync — one prompt, maxAttempts 1,<br/>BEFORE any conflict step (T-F193)"]
    Z2 --> Z3{"null, empty, non-printable-ASCII or over 99 chars?<br/>(EncryptionPasswordRule)"}
    Z3 -- yes --> ZE["return: one error, nothing written"]
    Z3 -- no --> ZM
    Z1 -- no --> ZM{"Mode"}

    ZM -- SingleArchive --> S1["DestinationConflictResolver on name.zip<br/>a source by that name, by any spelling (file identity), is a same-run clash:<br/>never replaced, numbered under Overwrite and Rename, skipped under Skip (T-F421)<br/>(Ask → the frontend's conflict prompt, T-F158)"]
    S1 -- Skip --> S1S["return: every source SkippedFiles (ArchiveAlreadyExists)"]
    S1 -- "Overwrite / Rename" --> S2["temp = ArchiveTempFile.NewPath(work): a-guid.tmp in the run's hidden WorkRoot (T-F528),<br/>which sweeps dead runs' roots and .pakko-a-* — the file not hidden, the old archive stays (T-F312) unless it lies inside a source folder:<br/>then it is deleted first, so the walk does not pack it (RemoveOldArchiveInsideSources)<br/>one walk: total bytes, file count, largest file (T-F35, T-F352)"]
    S2 --> S3{"password set, OR level Fastest, OR file count over 64,<br/>OR a file over 1 MiB (T-F597, T-F598),<br/>OR level not NoCompression and at least 8 MiB beside the largest file<br/>with source and destination disks known to have no seek penalty?<br/>(UsesParallelWriter, T-F299/T-F352)"}
    S3 -- yes --> S4["ParallelSingleArchiveWriter — hand-rolled writer,<br/>the only one that encrypts (AES-256 AE-2), T-F35/T-F193,<br/>and stores an entry Deflate did not shrink (T-F299).<br/>Window min(MaxThreads, 16), or the core count clamped 2-16 (T-F411).<br/>A file over 1 MiB without a password: read in order in 4 MiB chunks, each deflated<br/>on a worker, or only its CRC taken when stored (T-F598), appended by the merge,<br/>header rewritten at the end; a file that changed is cut out with an error (T-F597).<br/>With a password the merge encrypts the entry as it appends it, one AE-2 stream (T-F599).<br/>Chunks that did not shrink: stored from the handle they were read through (T-F602).<br/>A file of at most 1 MiB is read whole in memory, never more: one that grew past it is its error.<br/>Nothing is written beside the archive (T-F602)"]
    S3 -- no --> S5["sequential ZipArchive writer"]
    S4 & S5 -.- SF["both writers: a source, or an entry below it, that EntryFilter leaves out<br/>is skipped with nothing reported, a folder with all it holds (DirectoryWalker LeftOut, T-F410).<br/>Every source opened FileShare.Read, ReadWrite with ReadFilesOpenForWriting (T-F411, -ssw)"]
    S4 & S5 -.- SP["both writers: a file over 1 MiB whose samples ZipStorePredictor<br/>calls incompressible is stored without Deflate (T-F592); ZipArchive takes it<br/>as a NoCompression entry, a smaller file stays Deflate there"]
    S4 --> S6
    S5 --> S6{"cancelled? then: any entry in the .tmp?"}
    S6 -- "cancelled" --> SX["delete .tmp, rethrow OperationCanceledException"]
    S6 -- "StopOnUnreadableSource and an error while writing (T-F411, -sse)" --> S8
    S6 -- "entries" --> S7["ArchiveTempFile.CommitAsync .tmp → name.zip — retries ~1.5 s<br/>while either file is held (T-F312). Replaces only an archive that existed<br/>at the start (Overwrite); one that appeared during the run is kept and<br/>this one takes name (N).zip (T-F321). CreatedFiles += the path it landed at.<br/>T-F603: with TestBeforeCommit the .tmp is tested first, a failure goes to S9"]
    S6 -- "none" --> S8["delete .tmp — no empty archive (T-F60)"]
    S4 & S5 -. "IOException / UnauthorizedAccessException / any other exception" .-> S9["delete .tmp, Errors += CannotCreateArchive /<br/>AccessDeniedCreatingArchive / UnexpectedError — never thrown"]

    ZM -- SeparateArchives --> P1["sequential plan pass, sorted: a source EntryFilter leaves out gets no archive (T-F410),<br/>a reparse point is skipped (T-F23),<br/>DestinationConflictResolver per source incl. same-run name clashes (T-F12) and a source by that name (T-F421)"]
    P1 --> P2["Parallel.ForEachAsync over the plans — degree = cores,<br/>or cores / writer window for the hand-rolled writer"]
    P2 --> P3{"per source: password set, OR level Fastest, Optimal or SmallestSize?<br/>(only NoCompression without a password stays on ZipArchive, T-F503)"}
    P3 -- yes --> P4["ParallelSingleArchiveWriter with that one source,<br/>the run's shared deflaters (T-F497)"]
    P3 -- "no, folder" --> P5["ZipArchive + AddDirectoryToArchiveAsync"]
    P3 -- "no, file" --> P6["ZipArchive + AddEntryFromFileAsync"]
    P3 -- "neither exists" --> P7["Errors += SourceNotFound"]
    P4 & P5 & P6 -.- P8["commit as S6/S7; with StopOnUnreadableSource an error in this source's<br/>archive means it is not committed (T-F411)"]

    R3 -- no --> T0["TarSandboxedService.CompressAsync — .NET in process (T-F579), tar.exe UNSANDBOXED (T-F105),<br/>the archive helper in its AppContainer (T-F576)"]
    T0 --> TN{"SourceEntryNames.Create fails? (T-F414, as ZN)"}
    TN -- yes --> TNE["return: Errors += SourceNamePartsInvalid / SourceNamesOverlap"]
    TN -- no --> TSF{"gzip / bzip2 / xz / zstd of one file (T-F413, T-F608): a folder, or several<br/>sources in one archive? (SingleFileRefusal)"}
    TSF -- yes --> TSFE["Errors += SingleFileFormatNeedsOneFile"]
    TSF -- no --> T1{"ResolvePasswordAsync set?"}
    T1 -- yes --> TE1["Errors += PasswordOnlyForZip, or SevenZipEncryptionNotSupported for 7z (T-F342) — before any prompt"]
    T1 -- no --> TW{"WriterForAsync, once per call: tar, tar.gz, tar.zst, a bare .gz or .zst? (T-F579, T-F608, T-F625)<br/>Else ArchiveintGate.WriterAsync trusts the helper's writer (T-F576: the helper reads,<br/>a round trip of a name outside every code page passes, batch 4b), its probe's w- lines name<br/>the format, the filter and a 7z method's codec, and for 7z HelperMayWriteNear(destination)?"}
    TW -- "tar, tar.gz, tar.zst, bare .gz or .zst: .NET, tar.exe's checks skipped" --> TR
    TW -- "tar.bz2 or bare .bz2 with the helper trusted: .NET, its bzip2 chunks by the helper (T-F624)" --> TR
    TW -- "the helper, tar.exe's own checks skipped" --> TR
    TW -- "tar.exe" --> T2{"tar.exe Authenticode signature valid?"}
    T2 -- no --> TE2["Errors += TarSignatureInvalid"]
    T2 -- yes --> T2C{"TarExeCreationRefusal: this tar.exe lacks the codec,<br/>or the 7z method? (T-F403 — it would run a program of that name from PATH)"}
    T2C -- yes --> TE2C["Errors += FormatNotSupportedByTar, tar.exe never starts"]
    T2C -- no --> T2Z{"Format == SevenZip and CanCreateSevenZipAsync false?<br/>(tar.exe reads 7z by its version, and its 7z writer ran once:<br/>an empty archive to stdout, exit 0 and the 7z signature, T-F342)"}
    T2Z -- yes --> TE2Z["Errors += SevenZipWriterUnavailable, nothing written"]
    T2Z -- no --> TR{"device name, as ZR? (T-F419 D)"}
    TR -- yes --> TRE["return: Errors += ArchiveNameReserved"]
    TR -- no --> TD{"DestinationFolder.TryCreate fails? (T-F406)"}
    TD -- yes --> TDE["return: Errors += CannotCreateArchive with the OS text, tar.exe never starts"]
    TD -- no --> TM{"Mode"}
    TM -- SingleArchive --> T3["DestinationConflictResolver on name.ext, a source by that name as in S1 (T-F421),<br/>Skip returns every source skipped"]
    TM -- SeparateArchives --> T4["SEQUENTIAL loop, sorted: missing → SourceNotFound,<br/>conflict per source (claimed names and a source by that name, T-F421),<br/>then one tar.exe per source"]
    T3 --> TH{"the call's writer .NET or the helper? (CompressToArchiveAsync, per archive)"}
    T4 --> TH
    TH -- "no, SingleArchive" --> T3T["temp = ArchiveTempFile.Create (T-F312)"]
    T3T --> T5
    TH -- "no, SeparateArchives" --> T5
    TH -- yes --> H1["CompressFromFeedAsync, one feed for both writers: temp = ArchiveTempFile.NewPath(work).<br/>PlanHelperSources, per source: Pakko's own walk - a drive root by DriveRootEntries, the run's own paths left out,<br/>a link skipped as LinkNotArchived, EntryFilter's LeftOut, a name Windows trims or a device name refused (WalkRefusal),<br/>a clashing entry name numbered (GetUniqueEntryName). Any name, any code page. A hard-link pair is two files"]
    H1 --> H2{"no source planned, or one gone right before the launch?<br/>(T-F390, as T6)"}
    H2 -- yes --> H2E["Errors += SourceNotFound for each gone, nothing written"]
    H2 -- no --> HW{"the writer"}
    HW -- ".NET" --> HD["DotNetTarWriter.WriteAsync: TarWriter pax, one entry per item, mode 0644 or 0755, uid and gid 0,<br/>PaxHeaderNameStream takes the process id out of each pax header name.<br/>Each file opened before its header, not opened → one error, the rest goes on (T-F21),<br/>read through FixedLengthSource: a length that changed fails the run.<br/>gzip or zstd: ChunkedCompressionStream, 4 MiB members or 16 MiB frames<br/>on min(cores, -mmt, the memory budget over a chunk's cost) threads (ForChunks), the same bytes on any count.<br/>bzip2 (T-F624): 16 MiB chunks, each one helper run (HelperBzip2Chunks) in one sandbox for the archive, its job 24 MiB,<br/>its output a work-root file read back within bzip2's bound; only where the helper writes raw bzip2 (HelperBzip2Chunks.Applies).<br/>A failed or cancelled write or completion, or disposal: every run in flight cancelled, later writes rethrow it.<br/>The pause gate and progress per 1 MiB. A hard-link pair is two files"]
    HD --> H4
    HW -- "the helper" --> H3["HelperWriter.CreateAsync: helper create in its own AppContainer, Job Object with the memory limit<br/>and no CPU limit, the archive as its stderr handle, frames on stdin. Each file opened before its header:<br/>not opened → one error, the rest goes on (T-F21). A length that changed fails the run.<br/>The pause gate between chunks, progress as the bytes sent. xz and zstd threads: the job less its base and the margin (T-F623).<br/>The old archive inside a source folder is deleted first, as in S2.<br/>7z: SpoolIn - the profile's AC Temp a junction to the work root's 7z folder, removed before the profile.<br/>7z in LZMA2 on two threads or more (T-F616, SevenZipStreamWriter.Applies): the helper writes raw xz on threads from one S frame<br/>into the 7z folder, the entries spooled (SevenZipEntrySpool), XzLzma2Reader checks the xz and copies its LZMA2 blocks,<br/>SevenZipHeaderWriter writes the header to header.bin (T-F629), a second helper run makes it raw xz on two threads<br/>(level 6, or 1 where 6 does not fit the job), its LZMA2 copied after the data, then the encoded header (0x17)<br/>and the start header; the spool files deleted"]
    H3 --> H4{"the writer failed, no item was opened, or -sse and a source not read? (T-F411)"}
    H4 -- yes --> H4E["delete .tmp, Errors += CannotCreateArchive with the writer's reason (none when nothing opened),<br/>the old archive kept"]
    H4 -- no --> T10
    T5["temp = ArchiveTempFile.Create per source (T-F312).<br/>T-F286: first sweep the staging folders a killed creation left (owner process gone, links removed first).<br/>AppendSourcesToNameList, per source: reparse point skipped, missing → error,<br/>a name the ANSI code page cannot hold anywhere in the tree → error (T-F266/T-F204),<br/>a clashing name: file staged as a renamed copy, folder as a junction (T-F168, T-F171),<br/>a clashing folder on a network share → error, a link inside a source folder is reported as skipped and gets an anchored exclude pattern (T-F391),<br/>a source EntryFilter leaves out is not listed, what it leaves out inside gets an anchored exclude pattern, unreported (T-F410),<br/>then one record per source: -C, parent, name (exact -C → ./-C, T-F283) — with SourceNameParts the parent is the folder above the kept parts, the name dir/sub (T-F414)"]
    T5 --> T6{"no source left, also after the re-check right before the launch?<br/>(ReportVanished: a source gone since it was listed is SourceNotFound, T-F390)"}
    T6 -- yes --> T7["no tar.exe run"]
    T6 -- no --> THL{"two names of one file among the files this tar.exe run packs?<br/>(T-F392: PathIdentity.FilesIn per folder, confirmed by Resolve; not for 7z<br/>or the one-file formats; links and filtered names are not packed)"}
    THL -- yes --> THLE["Errors += TarHardLinkPair naming both, no tar.exe run"]
    THL -- no --> T8["tar.exe -v -cf name.tmp -T - — the name list on stdin (T-F273/T-F283), SandboxedProcessLauncher with no AppContainer, in a Job Object<br/>that only bounds its memory (T-F623), only an 'a name' line of stderr drives progress (T-F429).<br/>The old archive inside a source folder is deleted first, as in S2.<br/>gzip / bzip2 / xz of one file: --format raw, gzip with no timestamp (T-F413).<br/>Links: an -X exclude-list file next to the archive (T-F391).<br/>7z: --format=7zip --options 7zip:compression=..., the child's TMP and TEMP set to a .pakko-7z-* folder<br/>next to the archive, excluded by name and removed after the run (T-F342)"]
    T8 --> T9{"exit code 0 and .tmp exists?"}
    T9 -- no --> TE3["delete .tmp. Every listed source now gone: SourceNotFound - asked of the file system<br/>on every failure (T-F396), not of tar.exe's words. None gone and the visit-directory line there:<br/>TarSourceUnreadable. Then TarCreationFailed without that line, and without the missing-file<br/>lines when a source was gone (T-F390)"]
    T9 -- yes --> T10["ArchiveTempFile.CommitAsync .tmp → name.ext — same rule as S7 (T-F321),<br/>CreatedFiles += the path it landed at"]

    S7 & P2 & T10 -.-> STL{"router, Engine: SetArchiveTimeFromNewestEntry, SingleArchive,<br/>one archive created? (T-F411, -stl)"}
    STL -- yes --> STL1["NewestSourceTime over the sources as the engine read them<br/>(DirectoryWalker, EntryFilter, no link) → the archive's time, best-effort"]
    STL -- no --> PR
    STL1 --> PR
    PR{"router, after the engine returns: RecoveryPercent over 0?<br/>(unless DisableRecoveryData, the engine ran with OpenDestinationFolder off;<br/>with a percent, its progress scaled below 100)"}
    PR -- "no, DisableRecoveryData" --> PR0["the engine's result, unchanged"]
    PR -- "no" --> PRS["on the thread pool, for each of CreatedFiles: every set under name.ext or name,<br/>naming the archive, length or first-16-KiB MD5 no longer matching →<br/>delete each file that holds only such sets,<br/>a failed delete → Warnings += RecoveryOldVolumeNotDeleted; then open the folder if asked and no error"]
    PR -- yes --> PR1["on the thread pool, for each of CreatedFiles, even with errors (T-F275):<br/>earlier sets removed as in the no-percent branch, then Par2Creator writes name.par2 and name.vol0+R.par2 via temp files → RecoveryFiles"]
    PR1 -. "empty or beyond the reader limits / any exception but cancel" .-> PR2["Errors += RecoveryDataFileTooLarge / RecoveryDataNotCreated on that archive,<br/>the archive stays, every Completed source → Partial"]
    PR1 --> PR3["delete name.volN+M.par2 the reader parses as another Set ID,<br/>a failed delete → Warnings += RecoveryOldVolumeNotDeleted"]
    PR3 --> PR4["report 100 %, then open the folder if asked and no error"]
    PR0 & PRS & PR4 -.-> CD{"CLI a with -sdel: exit below 2 and an archive created? (T-F411)"}
    CD -- no --> CD0["nothing deleted, a warning"]
    CD -- yes --> CD1["of FullyProcessedSources only: the listed files whose size, modification and<br/>creation time are unchanged, then the listed folders deepest first when empty;<br/>a link never; a changed file kept (exit 1), a failed delete named (exit 2)"]
```

**What this catches:** the two engines are not symmetric, and a change that assumes they are will
be wrong. ZIP resolves the password before any destination is touched; tar refuses a password
outright. ZIP's separate archives run in parallel after a sequential planning pass; tar's run one
after another. ZIP writes entries itself; tar hands every source path to tar.exe as a name list on
its stdin (never as arguments, T-F283/T-F273), which is why the ANSI-name gate exists only on tar.exe's
path. Where the gate trusts the archive helper's writer (T-F576), the tar side feeds the helper itself and
takes any name, as ZIP does; .NET (T-F579) takes the same feed for tar, tar.gz and a bare .gz everywhere.
Encryption forces the hand-rolled writer at any file count — `ZipArchive` has no encrypting API.
Recovery data (T-F275) is the router's step, not an engine's: it runs over each finished archive's
bytes (ciphertext for an encrypted ZIP), and the folder opens only after it, so nobody moves an
archive whose set is still being written.

---

## 10. Activity — how each .NET writer moves a file's bytes (T-F602)

Diagram 9 decides which engine and writer an archive takes; this one follows a file's bytes inside the
writers Pakko runs in its own process, from the walk to the archive. Sources read 2026-12-14:
`Zip/ParallelSingleArchiveWriter.cs` (`WriteAsync`, `RunPipelineAsync`, `ProduceChunksAsync`,
`ProduceFileChunksAsync`, `DeflateChunkAsync`, `StoreChunkAsync`, `WriteChunkAsync`,
`CompressEligibleFileAsync`, `CompressSmallFile`), `Zip/ZipEntryWriter.cs` (`WriteCompressedEntryAsync`,
`WriteStoredEntryFromSourceAsync`, `WriteEncryptedStoredEntryFromSourceAsync`, `BeginStreamedEntry`,
`AppendStreamedAsync`, `FinishStreamedEntry`, `AbandonStreamedEntry`), `Zip/ZipEntryCompressor.cs`,
`ZipArchiveService.cs` (`ArchiveSingleArchiveModeAsync`, `WriteSequentialSingleArchiveAsync`,
`ArchiveSingleSeparatePathAsync`, `AddEntryFromFileAsync`, `UsesParallelWriter`,
`SeparateArchivesTakeHandRolledWriter`), `TarSandboxedService.HelperCreation.cs` (`WriterForAsync`,
`WithDotNet`, `CompressFromFeedAsync`), `TarSandboxedService.ChunkChoice`, `DotNetTarWriter.cs`,
`PaxHeaderNameStream.cs`, `IO/ChunkedCompressionStream.cs`, `IO/FixedLengthSource.cs`,
`IO/PausableCopy.cs`, `Recovery/RecoveryDataWriter.cs` (`AddTo`, `CreateSet`), `Recovery/Par2Creator.cs`
(`Create`, `WriteVolume`), `Recovery/Par2FileHasher.Hash`, `Recovery/Par2SliceCombiner.Combine`.

**Shared by every archive writer, drawn once:** the archive is written to a temporary file in the
operation's work root next to it (`ArchiveTempFile.WorkRootFor`, `NewPath`), an old archive inside a
folder being archived is deleted first (`RemoveOldArchiveInsideSources`), and the temporary file is
renamed into place by `ArchiveTempFile.CommitAsync` only when the writer returned and something was
written; otherwise, and on a cancel, it is deleted. Nothing else is written beside the archive (T-F602).
**T-F603:** when a test is asked for (`ArchiveOptions.TestArchive`, `-stest`, or the policy
`TestCreatedArchives`), `CommitAsync` first runs `ArchiveOptions.TestBeforeCommit` on the temporary file
(`ArchiveTestRun.TestAsync`, `ExtractionRouter.TestAsync` as `pakko t` tests); a failure throws
`ArchiveFailedItsTest` before the rename, so the writer's own IOException path deletes the temporary file
and an archive it would replace stays. A test asks for a file, so `OutputStream` with a test is refused
and `a -so` is staged. PAR2 (10d) runs after that commit, on the committed archive. **T-F606:** with
`ArchiveOptions.OutputStream` (`a -so`) there is no temporary file, commit or PAR2: ZIP (10a only) and
tar, tar.gz, tar.zst (10c) write through `Zip.SequentialOutput` into the stream, which a failed run
leaves without its ending; `ZipArchiveService.ArchiveToStreamAsync` and
`TarSandboxedService.CompressToStreamAsync` stand where the single-archive mode does.

### 10a. `ParallelSingleArchiveWriter` — ZIP, the hand-rolled writer

```mermaid
flowchart TD
    W["WorkItemEnumerator.Enumerate: the walk, lazily, in sorted order"] --> P{"producer, one task per archive"}
    P -- "NameProblem" --> RE["WorkResult Error"]
    P -- "an empty folder" --> RD["WorkResult DirectoryPlaceholder"]
    P -- "chunked set and FileSize over 1 MiB at the walk" --> O["ProduceChunksAsync: FileStream bufferSize 0, SequentialScan,<br/>share Read, ReadWrite with -ssw, FixedLengthSource leaveOpen"]
    P -- "else" --> M
    O -- "open, length or probe: IOException, UnauthorizedAccessException" --> RE
    O -- "length at most 1 MiB at the open: it shrank" --> M
    O -- "over 1 MiB" --> G["method: NoCompression or ZipStorePredictor.ShouldStore gives Stored, else Deflate.<br/>LargeFileGate held while a seek-penalty disk is involved, T-F359"]
    G --> R["per 4 MiB chunk: pause gate, a computeGate slot, a pooled buffer,<br/>ReadExactly, on the last chunk one more byte: FixedLengthSource throws<br/>if the file is shorter or longer than at its open"]
    R -- "read failed: IOException, UnauthorizedAccessException" --> RE
    R -- "Deflate" --> DC["DeflateChunkAsync on the pool: CRC, Deflater.CompressChunk,<br/>sync flush, final block on the last chunk.<br/>The last chunk's result carries the FileStream, T-F602"]
    R -- "Stored" --> SC["StoreChunkAsync on the pool: CRC only, the read buffer is the chunk.<br/>To a stream, T-F606: StoredDeflateBlocks, method Deflate.<br/>The last chunk's result carries the FileStream"]
    M["CompressEligibleFileAsync on the pool, a computeGate slot:<br/>CompressSmallFile, FileStream bufferSize 0, ZipEntryCompressor.Compress<br/>reads at most 1 MiB, more is IOException, the file's error.<br/>Pooled Deflater, Stored when Deflate did not shrink it, T-F299.<br/>AES-256 AE-2 with a password"]
    RE --> CH
    RD --> CH
    DC --> CH
    SC --> CH
    M --> CH
    CH["bounded Channel of tasks, capacity = window, in walk order"] --> MG{"merge, one loop: pause gate, await the next task"}
    MG -- "Compressed" --> WC["WriteCompressedEntryAsync: local header, data"]
    MG -- "DirectoryPlaceholder" --> WD["WriteDirectoryPlaceholderAsync"]
    MG -- "Error" --> WE["a streamed entry open: AbandonStreamedEntry, the archive cut back<br/>to its header. reportError, the rest goes on.<br/>To a stream, T-F606: AbandonStreamedEntry throws, the run fails"]
    MG -- "Chunk" --> WK["index 0: BeginStreamedEntry, header with sizes unknown,<br/>with a password the AES stream starts. Else: order checked, Crc32.Combine.<br/>AppendStreamedAsync, the buffer back to the pool"]
    WK -- "not the last" --> MG
    WK -- "last, Stored or deflated smaller than the file, or to a stream" --> FIN["FinishStreamedEntry: header rewritten with CRC and sizes, the handle closed.<br/>To a stream, T-F606: a data descriptor after the data instead"]
    WK -- "last, deflated not smaller, to a file: T-F299" --> FB["AbandonStreamedEntry, Seek 0 on the handed-over handle"]
    FB -- "password" --> FE["WriteEncryptedStoredEntryFromSourceAsync, header after the data:<br/>a read failure cuts the entry back and is the file's error,<br/>a write failure throws"]
    FB -- "no password" --> FS["WriteStoredEntryFromSourceAsync, header first, PausableCopy 4 MiB blocks:<br/>CRC, length or end that disagree throw, the run fails"]
    MG -- "channel completed" --> END["await the producer. To a stream, T-F606: FinishArchiveAsync,<br/>the central directory only when there is an entry, flushed.<br/>EntryCount, report 100 %.<br/>finally: cancel the producer, await every dispatched task,<br/>close a last chunk's handle the merge never took"]
```

### 10b. `ZipArchive` — ZIP through .NET's writer

```mermaid
flowchart TD
    S{"which ZIP writer"} -- "one archive, UsesParallelWriter false: no password, not Fastest,<br/>64 files or fewer, none over 1 MiB, and NoCompression, or under 8 MiB<br/>beside the largest file, or a disk not known to lack a seek penalty" --> Q["WriteSequentialSingleArchiveAsync: one ZipArchive, sources in sorted order"]
    S -- "one archive per item: no password,<br/>NoCompression, T-F503's one exception" --> SA["ArchiveSingleSeparatePathAsync: one ZipArchive per source"]
    S -- "otherwise, and always to a stream, T-F606" --> X["10a"]
    Q --> A["AddEntryFromFileAsync per file: FileStream opened before the entry, T-F21,<br/>share Read, ReadWrite with -ssw"]
    SA --> A
    A --> B["ZipStorePredictor.ShouldStore on the handle, by offset: Stored or the level, T-F592"]
    B --> C["CreateEntry, LastWriteTime pinned, entry.Open,<br/>PausableCopy.CopyAsync to its end, ProgressStream when reporting"]
    C --> D["ZipArchive writes the header after the data itself:<br/>the file is read to its end, never at a length fixed at its open"]
```

### 10c. `DotNetTarWriter` — tar, tar.gz, tar.zst, a bare .gz and a bare .zst

```mermaid
flowchart TD
    F["FeedItems: Pakko's walk, the entries named as the helper names them"] --> CC{"ChunkChoice of format and level"}
    CC -- "Tar: none" --> A["archive FileStream CreateNew, 64 KiB buffer, synchronous.<br/>To a stream, T-F606: SequentialOutput over it instead, 1 MiB buffer.<br/>PaxHeaderNameStream writes it synchronously, T-F602"]
    CC -- "TarGz, GZip: gzip 0, 2, 4, 9. TarZst, Zstd: zstd 3, 2, 3, 19" --> C["ChunkedCompressionStream over the archive: 4 MiB gzip members<br/>or 16 MiB zstd frames, window from CompressionThreads.ForChunks,<br/>each chunk on the pool, at the codec's cheapest level when its samples<br/>do not compress, T-F600. A write waits for the oldest chunk when the window is full"]
    C -- "GZip, Zstd" --> G["WriteFileAsync: each file's bytes, no name, no time, T-F413, T-F608"]
    C -- "TarGz, TarZst" --> PX["PaxHeaderNameStream, writes awaited"]
    A --> TW["TarWriter pax, one entry per item: pax header renamed to dir/PaxHeader/name,<br/>mode 0644 or 0755, uid and gid 0"]
    PX --> TW
    TW -- "folder" --> TW
    TW -- "file" --> OP["Open before the header, T-F21: FileStream bufferSize 1, SequentialScan,<br/>share Read, ReadWrite with -ssw"]
    G --> OP
    OP -- "IOException, UnauthorizedAccessException" --> UN["OnUnopened: the file's error, it is left out"]
    OP --> FL["FixedLengthSource: the length at the open, read synchronously, the cancel<br/>checked before each read. CopyToAsync is PausableCopy in 1 MiB blocks:<br/>pause gate, progress. Shorter or longer: IOException, the run fails"]
    FL --> TW
    TW -- "items done" --> END["CompleteAsync writes the last chunk, then the archive is flushed:<br/>a full disk surfaces here, before the commit"]
```

### 10d. PAR2 — recovery data beside a committed archive

```mermaid
flowchart TD
    A["RecoveryDataWriter.AddTo after the archive's commit, for each created archive:<br/>earlier sets removed, ChooseParameters, a name another file holds refuses"] --> C["Par2Creator.Create: a work root beside the volume, two temporary paths,<br/>the archive opened once with share Read"]
    C --> H["pass 1, Par2FileHasher.Hash: the archive read in order in 1 MiB blocks, eight at most,<br/>three threads over the same blocks, T-F607: MD5 of the file and the first 16 KiB,<br/>MD5 of each slice, CRC of each slice"]
    H --> V["WriteVolume: critical packets, each recovery packet's header, SetLength"]
    V --> SC["pass 2, Par2SliceCombiner.Combine: ranges of up to 16 MiB of every slice,<br/>inputs read by offset in batches of up to 64 MiB, the next batch read while one is combined,<br/>T-F607, combined in parallel with the AVX2 or SSSE3 kernel,<br/>each range of the outputs written at its offset"]
    SC --> M["pass 3: each recovery packet read back from the volume for its MD5,<br/>written into its header"]
    M --> I["the index file: critical and creator packets"]
    I --> MV["File.Move both over their final names. A failure deletes both temporary files<br/>and is the archive's error, the archive stays"]
```

## Findings summary (surfaced while drafting/redrawing 2026-07-05, all three since resolved)

1. **`ARCHITECTURE.md:259` stale** — said `com:InProcessServer`, actual manifest and
   `DECISIONS.md` say `com:SurrogateServer`. Tracked as **T-F69** — fixed 2026-07-06.
2. **Possible silent-empty-extract bug** — `ArchiveResult.Success` ignores `SkippedFiles`; the
   shell path (`Program.cs:235`) only checks `Errors`, so an all-skipped shell extraction shows
   no dialog at all. Tracked as **T-F68** — fixed 2026-07-06 (see diagram 3's note below and
   `DECISIONS.md`).
3. **`IsBusy` vs. status-text asymmetry** — after a cancelled operation, `IsBusy` was already
   `false` throughout the fixed 2-second `StatusCancelled` display, while after a completed/errored
   operation `IsBusy` stayed `true` for as long as the summary/error dialog was open. Tracked as
   **T-F70** — decided (align, not document) and fixed 2026-07-06; see diagram 2 above and
   `DECISIONS.md`.

## Findings summary (surfaced while drafting diagram 5, 2026-07-07)

4. **Reparse-point subdirectory silently dropped during `TarSandboxedService`'s post-extraction
   walk** — no `SkippedFiles` entry, no `ArchiveError`; see diagram 5's node K and its note above.
   Not tracked as a `T-Fxx` and not fixed — currently dead code (gate G already rejects any
   archive containing a symlink entry before this walk can run), so there is nothing live to fix
   yet. Revisit if gate G's guarantees are ever loosened.

## Findings summary (surfaced updating diagrams 3/5 for T-F06, 2026-07-14)

5. **Diagrams 1, 2, and (pre-fix) 3 had never actually been rendered by a real mermaid
   implementation — all three failed to parse.** This file's own header says diagrams here are
   "a reasoning aid, not an executable test," which was true in a more literal sense than
   intended: nothing in this repo's workflow ever fed these `mermaid` code blocks through an
   actual renderer, so syntax errors survived multiple redraws undetected. Found only because a
   direct question ("are the diagrams updated and run as a test?") prompted actually running them
   through `npx @mermaid-js/mermaid-cli` for the first time. Root cause in all three: a bare `;`
   or an unescaped `"..."` inside unquoted node/message/transition label text — mermaid's
   sequence/state/flowchart grammars all treat these as statement-structure tokens, not literal
   text, unless the whole label is quoted. Fixed by replacing every offending `;`/`"..."` with
   `—`/plain text (diagrams 1 and 2) and quoting a node label containing literal parentheses
   (diagram 3, pre-dating T-F06 — unrelated to this round's actual content change). All six
   diagrams now render cleanly; verified via real `.svg` output, not just visual inspection of
   the source. Not tracked as a `T-Fxx` — punctuation-only fixes, no code or behavior changed.
   **Worth remembering for future diagram edits:** avoid bare `;` and `"quoted phrases"` inside
   any mermaid label text going forward, even though nothing catches this automatically today.
