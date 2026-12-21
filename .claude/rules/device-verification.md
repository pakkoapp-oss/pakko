---
paths:
  - "scripts/Deploy.ps1"
  - "src/Archiver.App/Package.appxmanifest"
---

# On-device verification

Moved out of the root `CLAUDE.md` (T-F369); loads when a file matching the paths above is read or edited.

- **Before any on-device verification of `Archiver.App`, run the full
  `.\scripts\Deploy.ps1 -Thumbprint ...`, never a bare `dotnet build`.** The `DeployMsix` post-build
  target reports success even when MSBuild's incremental packaging skipped a changed DLL, so the
  installed package can run stale code (three false "still broken" cycles in T-F123).
- **Then check the title bar:** `Pakko — build <yyyy-MM-dd HH:mm:ss>` is the running assembly's
  compile time (`PakkoBuildTimeUtc` metadata, T-F218; hidden in a Store build, T-F198 item 4). It
  must be within the last few minutes; if it is older, redo the deploy and the check. A fresh time
  is necessary, not sufficient: after a bare `dotnet build` it was fresh over stale code. If the
  title bar is not readable in a screenshot, add a similar visible, runtime-computed marker to the
  page instead of trusting logs.
- **Windows MCP (`mcp__windows__*`) synthesizing a WinUI `DoubleTapped` gesture is coordinate-
  space sensitive, not fundamentally unreliable.** `mouse_control`'s `double_click` failed across
  ~6 attempts in one session (T-F98/T-F109) when driven by `windowHandle`-relative coordinates or
  a coordinate guess. The combination that works reliably (confirmed T-F110, a full 4-level
  Archive Browser drill-down entirely via automation): call `ui_find` for the row to get its
  `click` coordinates, then pass those coordinates straight to `mouse_control`'s `double_click`
  with `target: "primary_screen"` and no `windowHandle` at all; plain single clicks need the same
  (T-F107). If a double-click still
  doesn't register after trying the `ui_find` + `primary_screen` combination once, then fall back
  to asking the user to reproduce manually rather than burning further attempts.
- **`winget install`/`uninstall` needing elevation fails non-interactively** with
  `0x800704c7` ("canceled by the user") — the UAC prompt has nothing to click it. Retry once
  and ask the user to approve the UAC prompt that appears; the retry succeeds.
- **Explorer's context menu is automatable via `windows` MCP (confirmed 2026-09-28, T-F235):**
  `mouse_control` `right_click` on a selected item with `target: "primary_screen"`, then `ui_click`
  the `MenuItem` "Pakko" and the leaf by `nameContains` in the Explorer window's handle (one call
  per step — a batched sequence lost the menu). Explorer always sends `--paths-stdin`; the
  installed `Archiver.Shell.exe` still accepts plain path args as a shortcut (e.g. `--open-ui
  --browse "<path>"`, T-F03), which skips the COM click and the stdin transport.
- **Distinguishing an installed dev build from a Store build (or confirming only one is present):**
  `Get-AppxPackage *Pakko* | Select-Object Name, PackageFullName, Publisher, SignatureKind,
  InstallLocation` — `Publisher: CN=Pakko Dev` + `SignatureKind: Developer` is the local sideload;
  a Store install shows a different Publisher and `SignatureKind: Store`. Combine with `Get-Item
  <InstallLocation>\Archiver.App.exe | LastWriteTime` vs. current time to confirm freshness,
  complementing (not replacing) the title-bar build-timestamp trick above.
- **Debugging via Pakko's log file:** when running as an installed MSIX, the log is NOT at the
  plain `%LOCALAPPDATA%\Pakko\logs` `LogService.cs` constructs — MSIX virtualizes
  `LocalApplicationData` per-package. Find it at
  `%LOCALAPPDATA%\Packages\<PackageFamilyName>\LocalCache\Local\Pakko\logs\pakko.log`
  (get `<PackageFamilyName>` via `Get-AppxPackage *Pakko*`).
- **To verify a shell-triggered EXE actually runs** (without going through the Explorer menu):
  launch it directly the same way the COM caller would (`Start-Process <path> -ArgumentList ...`)
  and check `Get-WinEvent -FilterHashtable @{LogName='Application'; ProviderName='.NET Runtime'}`
  for silent apphost failures — these never produce console output or a visible error otherwise.
  For a *native* crash (WinUI/WindowsAppRuntime init failure, access violation, etc.) instead
  check `ProviderName='Application Error'` — these show as event ID 1000 with the faulting
  module/offset/exception code and never appear under the `.NET Runtime` provider at all.
- **`Archiver.Shell.exe`'s CLI commands (`--archive`, `--extract-here`, `--extract-folder`,
  `--test`, `--hash`) take only source/archive paths — never an explicit destination.** The
  destination is always auto-computed (folder-of-source for extract, `<name>.zip` next to the
  source for archive — same naming Explorer's "Add to X.zip" verb produces). Passing an extra path
  as a destination gets silently treated as another source/archive path instead (T-F142).
- **Any Pakko command that shows a window (`--archive`, `--extract-*`, `--test`, `--scan`, `--hash`)
  blocks forever if invoked directly (`& $exe args`) from the PowerShell tool** — it waits for a click.
  Launch it detached: `Start-Process -FilePath $exe -ArgumentList @(...)`. The window belongs to
  `Archiver.OperationUi.exe`, not to the Shell process: find its buttons through UI Automation by
  AutomationId (`Cancel-<n>`, `Close-<n>` in the shared window; `Cancel`, `Close` in an operation's own
  window). Only the Win32 fallback shows native dialogs: find them by the child PID with `EnumWindows`,
  dismiss with `SendMessage(hWnd, 0x00F5, ...)` on OK. If a call hangs anyway, `taskkill /F /IM
  Archiver.Shell.exe` clears the stuck modal before retrying (T-F151/T-F153 smoke tests).
- **PowerShell tool's `Add-Type` classes do NOT persist across separate calls** (only cwd does) —
  a `Win32`-style helper class defined in one call is gone in the next ("Unable to find type"). If
  you need it again (e.g. for a follow-up screenshot), redefine the whole `Add-Type` block in the
  same call that uses it, not just once at the start of a multi-call sequence. Also: `Get-Item` on
  a registry path containing `{...}` (a GUID/CLSID) silently returns nothing unless you pass
  `-LiteralPath` instead of the default `-Path` — curly braces are wildcard syntax otherwise.
- **Pass `& $exe` arguments as separate array elements, never manually quoted inside a string** —
  `& $exe $path1 $path2`, not `` & $exe "`"$path1`"" ``. The latter embeds literal `"` characters
  into the argument itself once PowerShell's own tokenizer is done, corrupting the path (confirmed:
  `IOException` with a visibly quote-mangled path, T-F142 on-device check). Let PowerShell's own
  array-argument passing handle spaces — don't hand-roll quoting.
