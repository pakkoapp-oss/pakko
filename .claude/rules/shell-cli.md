---
paths:
  - "src/Archiver.Shell/**"
  - "src/Archiver.CLI/**"
  - "tests/Archiver.Shell.Tests/**"
  - "tests/Archiver.CLI.Tests/**"
---

# Archiver.Shell / Archiver.CLI rules

Moved out of the root `CLAUDE.md` (T-F369); loads when a file matching the paths above is read or edited.

- **.NET COM interop (`[GeneratedComInterface]` interfaces consuming external COM objects; `[ComImport]` is banned under AOT):** check the real
  SDK header before declaring the interface — if a method returns a plain type (e.g. `BOOL`)
  instead of `HRESULT`, mark it `[PreserveSig]`. Without it, the marshaller assumes the
  HRESULT + hidden-`[out]`-param convention and silently misreads the return value. Real bug:
  `IProgressDialog.HasUserCancelled` always read back `false` (Cancel appeared to do nothing)
  until `[PreserveSig]` was added — see `Archiver.Shell/NativeProgressDialog.cs`.
- **Console-frontend testing (`Archiver.Shell`, `Archiver.CLI`):** extract argument parsing into its
  own testable class (e.g. `ShellArgumentParser`) and unit-test it in-process — never parse inline
  in `Main`. A frontend a user or script invokes directly (`Archiver.CLI`) also needs tests that run
  the built `.exe`, since its exit code and stdout are the public contract: those live in
  `tests/Archiver.CLI.Tests/Subprocess/`. `Archiver.Shell`'s args are always generated
  programmatically, so parser tests are enough there.
- **NativeProgressDialog (Archiver.Shell)**, the `IProgressDialog` COM wrapper of the Win32 fallback
  UI: `ShellComTests` covers creating it and `HasUserCancelled` without showing a window. The visible
  part needs manual verification: progress bar and status line update during Extract/Archive, Cancel
  button stops the operation.
