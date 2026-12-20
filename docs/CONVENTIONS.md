# CONVENTIONS.md — Coding Conventions

AI agents must follow these rules in all generated code.

---

## C# Language Rules

| Rule | Value |
|------|-------|
| Language version | C# 15 (set once in `Directory.Build.props`, never per project; .NET 11 SDK; T-F363, T-F492) |
| Locks | `System.Threading.Lock` (`private readonly Lock _lock = new();`), never a bare `object` (a test reads `src/`) |
| Properties | Auto property or `field` keyword instead of a hand-written backing field (IDE0032/IDE0360 are errors) |
| Nullable reference types | `enable` (all projects) |
| Implicit usings | `enable` |
| File-scoped namespaces | Required |
| `var` | Only where the type is apparent and not built-in: `new SomeClass(...)`, a cast, or a static factory of the type itself (`var state = BrowseLocationState.For(...)`) - IDE0007 wants `var` there. Everything else gets its explicit type: built-in types and their arrays even with `new` (`byte[][] files = new byte[n][];`), tuples, other method results, `await`, LINQ (IDE0008). SonarCloud reports both on every PR; they kept costing fix-up commits (T-F463, T-F466, T-F467, T-F499) |
| String interpolation | Prefer over `string.Format` |
| `record` vs `class` | Use `record` for data-only types (models, options) |
| `sealed` | Apply to all classes not designed for inheritance |

---

## Naming

| Element | Convention | Example |
|---------|-----------|---------|
| Namespace | `PascalCase` | `Archiver.Core.Models` |
| Class / Record | `PascalCase` | `ZipArchiveService` |
| Interface | `IPascalCase` | `IArchiveService` |
| Public property | `PascalCase` | `SourcePaths` |
| Private field | `_camelCase` | `_archiveService` |
| Method | `PascalCase` | `ArchiveAsync` |
| Local variable | `camelCase` | `archivePath` |
| Async method | Suffix `Async` | `ExtractAsync` |
| Enum | `PascalCase` | `ArchiveMode.SingleArchive` |

---

## Method Complexity & Parameter Count

- Keep cognitive complexity ≤ 15 (SonarCloud's `S3776` threshold) and parameter count ≤ 7
  (`S107`) for new/touched methods. When a method drifts past either, extract before it grows
  further — see T-F147's actual before/after examples across `ZipArchiveService.cs`/
  `TarSandboxedService.cs`/`Archiver.CLI`'s `CliArgumentParser.cs` for the real patterns used:
  - **A linear sequence of independent checks** (magic-byte signatures, per-switch-token
    validation) → one small predicate/`TryParseXxx` method per check, or a table-driven dispatch
    (`ArchiveFormatDetector.Detect`, `CliArgumentParser.UnsupportedSwitchReason`).
  - **A per-item loop body with several skip-gates** → extract the loop body into its own
    `TryXxxAsync` helper returning what the caller needs to keep accumulating (extracted/bytes
    consumed/etc.), not a `ref`/`out` parameter on an `async` method (C# disallows those) —
    return a tuple instead (`ZipArchiveService.TryExtractSingleEntryAsync`).
  - **Too many parameters that cluster by purpose** → bundle into small, purpose-specific
    `sealed record`s (a report-sink record, a progress-context record), not one large catch-all
    options bag — matches `Zip/ParallelSingleArchiveWriter.cs`'s own existing style of several
    small typed pieces (`FileWorkItem`, `WorkResult`) over a single mega-type.
  - **Two call sites with the identical block** (a conflict-resolution `switch`, a temp-file
    delete-on-error `try/catch`) → extract once, reuse — this alone often resolves the complexity
    finding as a side effect of removing the duplication.
- **When a method's complexity is provably load-bearing, don't force a risky split for the
  metric.** If every branch exists because of a specific, already-debugged race or OS-lifecycle
  requirement (documented inline — see `SandboxedProcessLauncher.RunAsync`'s `CreateProcessW`→
  `AssignProcessToJobObject`→`ResumeThread` sequence, or `ParallelSingleArchiveWriter.
  RunPipelineAsync`'s producer/consumer/ordered-cleanup `finally`), extract only the genuinely
  boundary-safe pieces and leave the core sequence as one unit. Add
  `// NOSONAR: S3776 — <specific reason, pointing at the inline race/lifecycle comment>` on the
  residual finding rather than restructuring code whose current shape is the fix for a real,
  previously-found bug. This is the same "provable from the line itself" standard this file
  already holds bounds/security checks to (see `CLAUDE.md`'s Hard Constraints).

---

## Async Rules

- Public `Archiver.Core` operations are `async`, accept a `CancellationToken` named
  `cancellationToken` (not `ct` or `token`), and run their work on the thread pool, never on the caller's
  UI thread
- Never use `.Result` or `.Wait()` on tasks
- Use `ConfigureAwait(false)` in `Archiver.Core` (no UI context needed)
- **The files the data goes through (sources, the archive, extracted files) are opened synchronously**
  (`useAsync: false`, no `FileOptions.Asynchronous`) **and read and written with synchronous calls**,
  on a pool thread: overlapped I/O was slower on local disks (T-F600). `ReadAsync`/`WriteAsync` on such
  a handle is the worst of both: .NET runs each call on the thread pool, a hop per call, and the read
  still blocks a thread (T-F602: a tar of 3,000 small files 0.865 s against 0.722 s). Check the cancellation before
  each block instead.
- `await` only where something really waits: a worker, a bounded channel's room, the pause gate, a
  pipe to another process, the network.
- A stream of ours that a library calls asynchronously (`TarWriter` into `PaxHeaderNameStream`, its
  sources through `FixedLengthSource`) serves a synchronous handle synchronously.
- Measure how much a change gains before keeping it (T-F602: the same change in `ZipEntryWriter` gained
  nothing, its merge overlaps the workers, and was not kept); the direction above needs no new measurement.

```csharp
// Correct: a synchronous handle, synchronous reads, the cancellation checked per block
using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0, FileOptions.SequentialScan);
cancellationToken.ThrowIfCancellationRequested();
int read = source.Read(block);

// Wrong: an async call on a synchronous handle, a thread-pool hop per block
int read = await source.ReadAsync(block, cancellationToken).ConfigureAwait(false);
```

---

## Error Handling Rules

- `Archiver.Core` services must **never throw** to callers
- Catch `Exception` only at service boundaries, not inside helpers
- All exceptions → `ArchiveError` with `SourcePath`, `Message`, `Exception`
- Log-friendly: `ArchiveError.Message` must be human-readable (not exception type name)
- **T-F209: every user-visible Core message goes through `CoreMessages` with a `MessageCode`** — never
  `new ArchiveError { Message = ... }` or `Reason = ...` directly (`CoreMessageSourceGuardTests`
  fails the build's tests on it). A new message = a new `MessageCode` + its English template in
  `MessageTemplates` + all 36 translations in `Archiver.Messages/Resources/CoreMessages.*.resx`
  (`MessageTextTests` checks the placeholders). Text Core did not write (an OS or tar.exe message)
  goes in as an argument or `MessageCode.None`, never translated.
- **T-F329: a count never stands before the thing counted** ("archives: {0}", not "{0} archives"):
  no template can inflect a noun after a number, and there is no plural engine. A word used for
  an action must be the one in `tests/Archiver.Messages.Tests/Glossary.tsv`; a string kept in two
  sources has one translation (`GlossaryTests`, `SharedStringTests`, `CountTemplateTests`). A
  size in bytes inside a sentence is written with the unit ("{0} B") in the locales where the
  noun changes with the number beyond the one-byte case (pl, hr, sr-Latn, sl, lt, lv, ro). A
  string whose meaning depends on where it shows gets a `<comment>` in the English file.

```csharp
// Correct pattern in ZipArchiveService
try
{
    // ... operation
}
catch (IOException ex)
{
    errors.Add(CoreMessages.Error(sourcePath, CoreMessages.Text(MessageCode.CannotAccessFile, ex.Message), ex));
}
```

### Errors at the boundary (T-F406)

"Never throws" is checked, not trusted. Two layers:

1. **Core.** A public operation checks the paths it is given before it uses them:
   `InputPaths.Problem(path)` for an archive or source path (empty, or one `Path.GetFullPath`
   refuses), and `DestinationFolder.TryCreate(folder)` for the folder it writes into
   (`ExtractionRefused`/`CreationRefused` build the result). Per-item `catch` blocks take the
   I/O failures they expect (`IOException`, `UnauthorizedAccessException`, ...), **never
   `ArgumentException` as a family**: an `ArgumentNullException` or `ArgumentOutOfRangeException`
   from our own code is a defect, and catching it would print it as "Cannot extract archive".
   `CoreNeverThrowsContractTests` (IntegrationTests) runs every public operation with the real
   engines against hostile paths (a file where a folder goes and the reverse, missing, a missing
   drive, bad characters, empty, locked, not an archive, an empty file). Its completeness test
   compares a written table with the public methods found by reflection: **a new public method on
   a Core interface fails the build until it has rows there**, or a reason in `NotPathOperations`.
2. **Each program.** One last-resort handler, for what is a defect by definition:
   `pakko` — `CliLastResort` (stderr, exit 2, as 7-Zip's `MainAr.cpp`); `Archiver.Shell` —
   `ShellLastResort` (a native error dialog, exit 2); the App — `Application.UnhandledException`
   and `TaskScheduler.UnobservedTaskException` go to `App.ReportUnexpected` (log, a best-effort
   dialog, keep running). **Every `async void` in the App and OperationUi catches inside its own
   body** and calls `App.ReportUnexpected` (`AsyncVoidHandlersTests` reads the source).
   `Archiver.OperationUi` has no handler of its own: when it dies, Shell's helper connection
   carries the operation on with the native dialogs (T-F268).
   Cancellation (`OperationCanceledException`) is never turned into an error by these handlers.

### Text encodings (T-F467)

A new text boundary (another program's output or command line, a file format's names, a console)
gets a named handler in `Archiver.Core.Text.TextBoundaries`, with its measured source in the doc
comment; the consumer takes its page or encoding from it and never from `SystemCodePages` or
`Encoding.GetEncoding` (`TextBoundaryOwnersTests`). A name that decides something goes back to
another program only as the bytes that program printed for it, and a deciding read is strict or
guarded. The handler gets a row in `TextBoundariesTests`' matrix (equal pages, format != system,
65001, 932).

---

## MVVM Rules

- ViewModels do **not** reference WinUI controls directly
- ViewModels do **not** use `Dispatcher` — use `ObservableCollection` thread-safe updates
- Code-behind (`.xaml.cs`) contains only:
  - Constructor with `InitializeComponent()`
  - Event handlers that immediately delegate to ViewModel
  - Drag-and-drop wiring
- Services injected via constructor (no service locator, no static access)

```csharp
// Correct ViewModel constructor — real current shape, not a simplified example. MainViewModel
// depends on the routers (IArchiveCreationRouter/IExtractionRouter/IArchiveListingRouter), never
// IArchiveService/ITarService directly — routing by detected/requested format is the router's job.
public MainViewModel(
    IArchiveCreationRouter archiveCreationRouter,
    IExtractionRouter extractionRouter,
    IArchiveListingRouter archiveListingRouter,
    IDialogService dialogService,
    ILogService logService)
{
    _archiveCreationRouter = archiveCreationRouter;
    _extractionRouter = extractionRouter;
    _archiveListingRouter = archiveListingRouter;
    _dialogService = dialogService;
    _logService = logService;
}

// Wrong
public MainViewModel()
{
    _extractionRouter = new ExtractionRouter(...); // hard dependency
}
```

---

## File Organization

- One type per file
- File name matches type name exactly: `ZipArchiveService.cs` contains `ZipArchiveService`
- No partial classes unless required by WinUI XAML code-behind
- `using` directives: system namespaces first, then project namespaces, no blank lines between

---

## XML Documentation

`GenerateDocumentationFile` + CS1591 (missing XML comment) is a real enforced gate on
`Archiver.Core` and `Archiver.App.Core` (T-F173, 2026-08-13) under this repo's
`TreatWarningsAsErrors=true` — a public type/member with no `///` fails the build, same standing
as any other warning. Backs the generated API site (`docfx.json`, T-F172), live at
`https://pakkoapp-oss.github.io/pakko/dev/api/`.

Required on:
- All `public` interfaces and their members — plain `<summary>` only, no `<param>`/`<returns>`
  (matches every real interface in `Archiver.Core/Interfaces/` — see the example below). Adding
  `<param>` tags for *some but not all* parameters trips CS1573; the rule is all params or none.
- All `public` service classes — `/// <inheritdoc/>` on members that implement an interface
  (see `ZipArchiveService.cs`), a real `<summary>` on anything that doesn't (constructors,
  standalone public static helpers like `ArchiveNaming`/`ArchiveFormatDetector`).
- Non-trivial public logic classes in `Archiver.App.Core` (routers, policies, caches) — same
  bar as Core service classes, not the Models exemption below.

Not required on (CS1591 suppressed per-file via `.editorconfig`, not left as unaddressed
warnings — see the root `.editorconfig`'s `Models/*.cs`/`{ArchiveEntryViewModel,FileItem}.cs` sections):
- `private`/`internal` members
- ViewModels (UI layer) — e.g. `ArchiveEntryViewModel` and `FileItem`, pure display-property bags
- Models — property/enum-value names that are genuinely self-documenting (`ArchiveResult.Success`,
  `ArchiveError.Message`). A model member that carries real information a name can't convey
  (a default, null-semantics, a GPO field's meaning, an enum value's non-obvious behavior — see
  `ArchiveOptions.ArchiveName`, `ConflictBehavior.Rename`, `ExtractOptions.SeparateFolderName` for
  real examples) still gets a real `<summary>` despite the suppression; most Models members don't
  need one and shouldn't get a paraphrase-of-the-name filler comment just to satisfy CS1591.

```csharp
/// <summary>
/// Creates ZIP archives from the provided options.
/// </summary>
Task<ArchiveResult> ArchiveAsync(
    ArchiveOptions options,
    IProgress<ProgressReport>? progress = null,
    CancellationToken cancellationToken = default);
```

A positional record's constructor parameters (and their synthesized properties) are documented
via `<param>` on the record declaration itself — Roslyn propagates it to both:

```csharp
/// <summary>Result of a routing decision.</summary>
/// <param name="Mode">What the activation should do.</param>
/// <param name="BrowsePath">Set only when <paramref name="Mode"/> is Browse.</param>
public sealed record FileActivationDecision(FileActivationMode Mode, string? BrowsePath);
```

---

## .editorconfig

Place this file at the repository root:

```ini
root = true

[*]
charset = utf-8
end_of_line = crlf
indent_style = space
indent_size = 4
trim_trailing_whitespace = true
insert_final_newline = true

[*.cs]
# Namespace style
csharp_style_namespace_declarations = file_scoped:error

# var preferences
csharp_style_var_for_built_in_types = false:warning
csharp_style_var_when_type_is_apparent = true:warning
csharp_style_var_elsewhere = false:warning

# Expression-bodied members
csharp_style_expression_bodied_methods = false:silent
csharp_style_expression_bodied_properties = true:suggestion

# Null checking
dotnet_style_null_propagation = true:suggestion
dotnet_style_coalesce_expression = true:suggestion

# Using directives
csharp_using_directive_placement = outside_namespace:error

# Modifier order
csharp_preferred_modifier_order = public,private,protected,internal,static,extern,new,virtual,abstract,sealed,override,readonly,unsafe,volatile,async:suggestion

# Naming rules
dotnet_naming_rule.private_fields_should_be_camel_case.severity = warning
dotnet_naming_rule.private_fields_should_be_camel_case.symbols = private_fields
dotnet_naming_rule.private_fields_should_be_camel_case.style = camel_case_underscore_prefix

dotnet_naming_symbols.private_fields.applicable_kinds = field
dotnet_naming_symbols.private_fields.applicable_accessibilities = private

dotnet_naming_style.camel_case_underscore_prefix.capitalization = camel_case
dotnet_naming_style.camel_case_underscore_prefix.required_prefix = _

[*.xaml]
indent_size = 4

[*.md]
trim_trailing_whitespace = false

[*.json]
indent_size = 2

[*.{csproj,props,targets}]
indent_size = 2
```

---

## Native AOT (T-F355)

All four exes are published Native AOT and the five libraries carry `IsAotCompatible=true`, so
the trim and AOT analyzers run on every build and `TreatWarningsAsErrors` turns a finding into a
build error. `dotnet test` runs under JIT and never sees an AOT-only failure: check a change to
App, OperationUi or Shell on the deployed package. The rule itself is in `CLAUDE.md`.

```csharp
// A resource-dictionary value is a WinRT object: a C# cast throws InvalidCastException under AOT
// and `as` gives null. WinUiAotSourceGuardTests reads App and OperationUi for this.
_close.Style = WinRT.CastExtensions.As<Style>(Application.Current.Resources["AccentButtonStyle"]);   // yes
_close.Style = (Style)Application.Current.Resources["AccentButtonStyle"];                            // no

// A class that implements a WinRT interface (IValueConverter) or a mapped .NET one
// (IDisposable on a type handed to WinRT) is partial: CsWinRT generates its vtable (CsWinRT1028).
public sealed partial class BoolToVisibilityConverter : IValueConverter { ... }
```

- Bindings are `x:Bind` only. `{Binding}` or `DisplayMemberPath` needs the source class `partial`
  with `[WinRT.GeneratedBindableCustomProperty]`.
- `[ObservableProperty]` goes on a partial property (T-F363), never a field: the CsWinRT generator
  sees a partial property, not one generated from a field, and MVVMTK0045 fails the build.
  `[ObservableProperty] public partial bool IsBusy { get; set; } = false;`
  A new collection bound to `ItemsSource` still gets a device check; if it throws under AOT,
  declare its instantiation:
  `[assembly: WinRT.GeneratedWinRTExposedExternalType(typeof(ObservableCollection<Foo>))]`.
- No collection expression (`[]`) passed straight to a WinRT API: its compiler-made type has no
  WinRT vtable. Since the CsWinRT of the .NET 11 SDK (CsWinRT1032, T-F492) App also names the type
  of any collection expression whose target is an interface: `(string[])[path]`.
- C# 15 collection arguments (`[with(StringComparer.Ordinal)]`, `[with(capacity)]`) where IDE0028
  asks for them in code a change touches; untouched code is not converted for its own sake (T-F492).
- JSON goes through a `JsonSerializerContext` (`ProtocolJsonContext`, `LaunchArgumentsJsonContext`);
  COM through `[GeneratedComInterface]` (`Archiver.Shell/ShellCom.cs`); P/Invoke through
  `[LibraryImport]`.

---

## Archiver.Shell Conventions

### ShellArgumentParser — validation boundary

`ShellArgumentParser` validates only command structure (command name and minimum
argument count). It never validates file path content, existence, or format.
Path validation is the responsibility of dispatch logic in `Program.cs` and
downstream service calls. Do not add path content checks to `ShellArgumentParser`.

---

## C++ Language Rules (Archiver.ShellExtension)

- C++17 (`stdcpp17`), MSVC only, Visual Studio's default toolset (`$(DefaultPlatformToolset)`) — no portability requirement, this DLL is
  Windows-only COM.
- RAII everywhere. No manual `new`/`delete`, no owning raw pointers. COM objects are created
  via `Microsoft::WRL::Make<T>()` and held in `ComPtr<T>` — never a raw `IUnknown*` with manual
  `AddRef`/`Release`.
- Every COM interface method implementation is `noexcept override` (see `ExplorerCommands.h`).
  COM methods must never throw across the ABI boundary — catch internally, return an `HRESULT`.
- Naming: members `m_camelCase`, free functions `PascalCase` (matches `ShellExtUtils.h`), classes
  `PascalCase` with `final` when not designed for inheritance (matches `SubCommandEnum`,
  `ExtractHereCommand`, etc.).
- COM interface parameter names follow the Windows SDK signature exactly (`psia`, `ppszName`,
  `pCmdState`, ...) even though they read like Hungarian notation — do not rename them; they are
  copy-pasted from `shobjidl_core.h` and renaming makes cross-referencing MSDN/Explorer-sample
  code harder.
- No template metaprogramming, SFINAE, or concepts — the DLL is small and fixed-shape; none of
  that machinery is needed here.
- Prefer `std::vector` + linear scan for the small collections this DLL deals with (path lists,
  sub-command lists — always a handful of items). Don't reach for `unordered_map`/`set` at this
  scale.
- Keep COM-free logic (path/arg building, `.zip` classification) as free functions in
  `ShellExtUtils.cpp`/`.h`, testable without loading the DLL or touching COM — this split already
  exists and must be preserved so `ShellExtUtilsTests.cpp` keeps running without a COM apartment.
- Comment WHY, not WHAT (same rule as C#) — e.g. the comment in `LaunchWithPathList` explaining
  why the pipe's read end is closed before the path list is written (T-F235).
- **Never write a literal non-ASCII character (`…`, `—`, Cyrillic, etc.) directly in a string
  literal.** Always use the `\uXXXX` escape (e.g. `L"…"` for the ellipsis). Reason: a `.cpp`
  file saved as UTF-8 **without a BOM** gets decoded by MSVC using the *active system code page*
  (e.g. Windows-1251 on a Ukrainian-locale machine), not UTF-8 — the multi-byte UTF-8 sequence
  then gets split into garbage individual characters at compile time (a real bug found in
  `ShellExtUtils.cpp`: `L"…"` compiled into `вЂ¦`; see T-F64 in `TASKS.md`). `\uXXXX` escapes are
  pure ASCII in the source file, so they're immune to this regardless of BOM/locale. This applies
  to comments too, though there it's cosmetic rather than a functional bug.
  **One exception (T-F115, T-F257):** `Localization.cpp`'s per-locale table holds its translations
  as literal text. That is safe only because both `Archiver.ShellExtension.vcxproj` and
  `Archiver.ShellExtension.Tests.vcxproj` compile with `/utf-8`; don't drop that flag, and don't
  "fix" the table into escapes. Outside that table the escape rule still holds.

---

## PowerShell Scripts (`scripts/`)

- **Never write a literal non-ASCII character (`…`, `—`, Cyrillic, etc.) inside a string literal.**
  Same root cause as the C++ rule above: a `.ps1` file saved as UTF-8 **without a BOM** gets
  decoded by Windows PowerShell 5.1 (`powershell.exe`) using the *active system code page*, not
  UTF-8, corrupting the glyph and — if it lands inside a quoted string — breaking the string's
  terminator and cascading into parser errors elsewhere in the file (real bug: `Deploy.ps1`'s
  em-dash broke `Write-Warning`'s string, reported as `Missing closing '}'` several lines away;
  see T-F84 in `TASKS_DONE.md`). Unlike the C++ case, there is **no `\uXXXX`-equivalent escape available**
  in Windows PowerShell 5.1. The developer scripts require pwsh 7 since T-F371, but the rule
  stays: the two end-user T-F233 scripts still run on 5.1, and a pwsh-7 script started by mistake
  under `powershell.exe` must still parse far enough to fail with the clear `#Requires` message. Use a plain ASCII
  substitute instead (e.g. `-` for an em-dash). Non-ASCII characters in comments are safe (comments are skipped
  verbatim regardless of how their bytes decode) — this rule applies only to string literals.

---

## Static-Analysis Won't-Fix Conventions (SonarCloud, MSVC `/analyze`)

These rule categories are **intentionally left unaddressed** in this codebase — not oversights.
Which suppression mechanism to use depends on **which engine reports the rule** — get this wrong
and the marker silently does nothing (found T-F147: a `// NOSONAR` sat on a real finding across
two full analysis cycles before the mismatch was caught):

- **`csharpsquid:SXXXX` rules** (SonarCloud's own native C# analyzer — cognitive complexity,
  naming, commented-out code, etc.): mark the exact flagged line with
  `// NOSONAR: SXXXX — <one-line reason>` (see any existing `Sandbox/*.cs` file for the style).
  This suppresses the finding on the SonarCloud dashboard itself (confirmed working, T-F138 and
  re-confirmed T-F147 — the S101/S1075/S3871 markers below all disappeared from the very next
  scan). The local Roslyn analyzer still emits its own build-time warning regardless (it doesn't
  honor `NOSONAR`, a SonarCloud-server-side convention, not a compiler one) — that's expected
  noise, not a bug.
- **`external_roslyn:CAXXXX`/`IDEXXXX`/`SYSLIB1054` rules** (imported from the real `dotnet build`
  warning log, not SonarCloud's own engine): `NOSONAR` has **no effect** — confirmed empirically
  T-F147, where an already-`NOSONAR`'d `CA1835` finding was still open on the very next scan while
  a same-round `csharpsquid:S101` NOSONAR next to it was gone. Use
  `#pragma warning disable CAXXXX // <reason>` / `#pragma warning restore CAXXXX` (or
  `[SuppressMessage]`) instead — this stops the warning from being emitted into the build log at
  all, so it can never be imported. This has the added benefit of also silencing the local build
  warning, unlike the `csharpsquid` case above. **Verify locally before pushing** — every
  `external_roslyn` finding already appears verbatim in a plain `dotnet build`, so a clean build
  (0 warnings) is a reliable pre-push proxy for this whole rule family; no CI/SonarCloud round
  trip needed to confirm.

Won't-fix categories recorded so far:

- **S101 (naming convention) on P/Invoke struct names** (`SECURITY_ATTRIBUTES`, `STARTUPINFO`,
  `TRUSTEE_W`, etc., in `Archiver.Core/Services/Sandbox/`): these deliberately mirror the real
  Win32 SDK struct names for MSDN/sample-code cross-referencing — the same reasoning this file's
  C++ section already applies to COM parameter names. Renaming to PascalCase would break that.
- **S1075 (hardcoded absolute path/URI) on `TarExecutablePath`** (`TarSandboxScope.cs`,
  `TarSandboxedService.cs`): `CLAUDE.md`'s Hard Constraints mandate this exact hardcoded absolute
  path (`C:\Windows\System32\tar.exe`), specifically to resist PATH-hijacking. Moving it to
  configuration would reopen that exact risk — this is a security-motivated hardcode, not laziness.
- **S3871 (exception should be `public`) on `TarSignatureVerificationException`,
  `SandboxSetupException`, `TarArchiveRejectedException`** (and `ListingCallback`'s private
  `CallbackFailureException`, T-F540, unwrapped before it leaves that class, and the private
  `StoppedAtUnreadableSourceException` of `ZipArchiveService` and `TarSandboxedService`, T-F606): all are deliberately `internal` or `private`,
  never escape `Archiver.Core`'s public surface (always caught and converted to `ArchiveError`,
  per this file's own "`Archiver.Core` services must never throw to callers" rule). Making them
  `public` would be pure API-surface bloat against that rule, not a fix — a genuinely public
  exception type implies external callers should catch it specifically, which none ever do here.
- **CA1711 (type name ends in "Collection") on `TarSandboxTestCollection`**
  (`tests/Archiver.Core.IntegrationTests/`): xUnit's own `[CollectionDefinition]` marker-class
  convention names these classes `XCollection` (xUnit's own docs use `DatabaseCollection` as the
  canonical example) — no name avoiding the suffix stays idiomatic, so renaming further (as an
  earlier T-F147 pass tried, `TarSandboxCollection` → `TarSandboxTestCollection`) cannot actually
  satisfy this rule; only `#pragma warning disable CA1711` (per the mechanism note above, since
  this is an `external_roslyn` rule) stops it.
- **CA5379/CA5350 (weak PBKDF2/HMAC hash algorithm) on `WinZipAesReader.cs`'s `Rfc2898DeriveBytes`/
  `HMACSHA1` use** (T-F188): the WinZip AE-1/AE-2 file format specification itself hardcodes
  PBKDF2-HMAC-SHA1 (1000 iterations) and HMAC-SHA1 for its authentication tag — this is real-world
  ZIP-password compatibility, not an algorithm choice this code is free to make. Switching to
  SHA-256/384/512 would derive a different key/tag from the same password and simply fail to
  decrypt any real WinZip-AES-encrypted archive. Suppressed via `#pragma warning disable
  CA5379, CA5350` at the exact two call sites (both `external_roslyn` rules — see this section's
  mechanism note above). SonarCloud's own `csharpsquid:S5344` (PBKDF2 iterations) and `S4790`
  (weak hash) flag the same two lines for the same spec-mandated reason and carry `// NOSONAR`
  markers instead, per the same mechanism note — T-F193's AES writer follows both conventions.
- **CA5351/S4790 (broken/weak hash) on `Archiver.Core/Recovery/Par2Md5.cs`'s MD5** (T-F275): PAR 2.0
  fixes MD5 for its packet, slice and file checksums; a set hashed any other way is not PAR2 and no
  other tool reads it. MD5 there guards against accidental damage, not an attacker (whoever writes a
  PAR2 set chooses both the data and its hashes, `SECURITY.md`). Every MD5 call goes through that one
  helper, suppressed there with `#pragma warning disable CA5351` and `// NOSONAR: S4790`; the tests'
  own independent MD5 (`Par2PacketForge`) carries the same pragma.
- **`secrets:S2068` (hard-coded credential) on `scripts/Measure-SevenZipCompat.ps1`'s `$Password`**: the
  password of the AES ZIPs the script builds in a temporary folder to compare `pakko` with 7-Zip;
  it protects nothing and has to be known to both tools, and it is part of a probe's name in the
  script's TSV, so a random one would make two runs differ. `# NOSONAR` does **not** reach the
  `secrets:*` engine (measured 2026-11-05: the finding stayed open on the analysis of `712a642a`,
  the commit that added the marker), so this finding is closed as False positive on SonarCloud
  itself, by an account with the right to administer issues.
- **`pythonsecurity:S8707` (path taken from a command-line argument) on `scripts/Fill-StoreListing.py`**:
  a local tool whose whole input is the files its operator names; nothing else supplies the
  arguments. Marked `# NOSONAR S8707` on each `open`.
- **S6966 ("await OpenAsync instead") on `ZipArchiveService.cs`'s `ZipFile.Open`/`entry.Open`**:
  those calls already run on a pool thread (`Task.Run` or a `Parallel.ForEachAsync` worker), and the ZIP streams are synchronous
  on purpose (`useAsync: false`, faster on local disks; see "Current State" in `CLAUDE.md`).
  Marked `// NOSONAR: S6966` on each call.
- **S1135 (complete this TODO) on `ArchiveEntrySecurity.cs`'s OneDrive cloud-stub TODO and
  `.github/workflows/build.yml`'s `TODO(T-F10)`** (re-checked T-F440):
  both TODOs are legitimate, already-tracked future work (not abandoned placeholders) — left as
  plain TODOs, not suppressed. Don't "fix" these by deleting the comment or completing the task
  out of scope of whatever triage pass finds them.
- **S3267 ("use Where") on `TarNames.JudgeByRepeats`'s loop** (T-F440): the loop's condition adds
  each name to the set it checks; a `Where` would hide that side effect in a lambda. Marked
  `// NOSONAR: S3267` on the `foreach`.
- **S8949 (pass a token to `GetConsumingEnumerable`) on `ZipArchiveService.ReadQueuedEntries`** (T-F609):
  past a failure a reader still tests the entries queued before it, as a Test of one entry at a time
  would have, so it drains the queue; the producer's `CompleteAdding` ends the loop. With a token, a
  reader waiting there when another fails records the cancel at its own, lower index, and the Test
  then throws a cancel the user never asked for. Marked `// NOSONAR: S8949`. No test pins it (a
  mutant with the token survived the T-F609 tests, 2026-12-16): a failure that ends the Test cannot
  be placed at a chosen entry from outside, as a progress report names no entry.
- **S2589 ("always false") on `errors.Count > 0` after `ArchiveToStreamAsync`** (T-F606): the method
  fills `errors` through the tuple it takes, which Sonar's flow analysis does not follow. Marked
  `// NOSONAR: S2589`, as are the counts after `BareGzipEngine.ExtractOneAsync` (T-F633).
- **S6640 ("avoid this unsafe code block") on `IO/NativeBuffer`** (T-F630): memory an operation frees
  itself is a pointer, and this is the one class of `Archiver.Core` that holds one; everything else takes
  its `Memory<byte>` or its `OpenWrite` stream, both checked. Marked `// NOSONAR: S6640` on the class;
  `NativeBufferTests.UnsafeCode_IsOnlyTheOwners` fails on a second place.
- **S2245 (weak random) and S1215 (`GC.Collect`) in `tests/Archiver.Core.Litmus`** (T-F553): the
  fixtures' `Random` is seeded so every run writes the same bytes, nothing secret; the child collects
  before the measured run so T-F498's allocation and fault counters start from a collected heap.
  Marked `// NOSONAR` on each line.
- **CodeQL `cs/ecb-encryption` ("Encryption using ECB") on `AesCtrKeystream.cs`'s
  `_aes.Mode = CipherMode.ECB`** (T-F188; moved from `WinZipAesReader.cs` into the shared
  `Services/Zip/Decryption/AesCtrKeystream.cs` by T-F193, which re-raised it as a new alert): this
  `Aes` instance only ever encrypts AES-CTR counter blocks — the standard NIST SP 800-38A
  construction built by hand (encrypt the counter, XOR the result with the data), not a custom
  cipher, and never the file data itself. Each call encrypts a batch of consecutive counter values
  (4096 blocks = 64 KiB of keystream, for speed); every block in it is a distinct value, since
  `IncrementCounter` advances the 128-bit counter once per block and a fresh key/salt is derived
  per entry. CodeQL's rule flags any ECB mode as "same plaintext -> same ciphertext -> replay
  risk," which is the real risk for ECB over data but doesn't apply here: the "plaintext" ECB sees
  never repeats, so no keystream block is reused. Switching to a "real" `CipherMode.CTR` isn't an
  option — .NET's `Aes` class has no built-in CTR mode. Dismissed on GitHub as a false positive
  (alerts #2 and #3) with a link to this entry; don't "fix" by rewriting the construction.

**`SYSLIB1054` (`DllImport` → `LibraryImportAttribute`):** every P/Invoke in `src/` and
`tests/` is `[LibraryImport]` (T-F148, T-F287), and a new one is too:
- `StringMarshalling.Utf16` and an explicit `W` entry point (`EntryPoint = "GetWindowTextW"` when
  the C# name has no suffix) — `LibraryImport` never probes for an A/W suffix;
- `bool` parameters and returns carry `[MarshalAs(UnmanagedType.Bool)]`; OS-written arrays `[Out]`;
- a struct passed `ref` must be blittable (an `int` for a BOOL field); one with string fields goes
  out by pointer (`Marshal.StructureToPtr` + `DestroyStructure`, or `StringToHGlobalUni`);
- a callback goes in as `Marshal.GetFunctionPointerForDelegate(d)` with `GC.KeepAlive(d)` after
  the call;
- never `[assembly: DisableRuntimeMarshalling]`: the `StructureToPtr` structs and the callback
  delegates above rely on runtime marshalling.

`[ComImport]` interfaces (`SYSLIB1096`, info) are still classic RCWs — tracked as T-F288. See
`docs/DECISIONS.md`'s T-F148 and T-F287 entries.

### C++ (`Archiver.ShellExtension`): MSVC `/analyze`, T-F150

Enabled repo-wide (both `.vcxproj` files) via `/analyze` in `AdditionalOptions` — see each
project's own comment block for the exact flags. Unlike SonarCloud's per-line
`NOSONAR`/`#pragma warning disable`, MSVC static-analysis suppressions here are project-scoped
compiler flags, since native `/analyze` findings don't support a source-level per-finding
suppression comment the way C#'s two mechanisms above do (`#pragma warning(disable: NNNN)`
exists but scoping it around every macro-expanded assertion individually isn't practical — see
below).

- **C6326 ("comparison of a constant with another constant") suppressed via `/wd6326`, scoped to
  `Archiver.ShellExtension.Tests.vcxproj` only, never the main `Archiver.ShellExtension.vcxproj`
  DLL project:** every `EXPECT_TRUE`/`EXPECT_FALSE`/`EXPECT_EQ`/`ASSERT_EQ` call against a literal
  expands into exactly this shape (270 hits across every `*Tests.cpp` file on first run) — the
  C++/GoogleTest equivalent of C#'s `CA1707`-in-tests precedent above (test-framework-inherent
  noise, not a defect), inspected and confirmed not a real bug before suppressing.
- **The vendored GoogleTest NuGet package's own headers** (`gtest-internal.h`,
  `gtest-param-util.h`, `gtest-port.h` under `packages/Microsoft.googletest...`) are excluded from
  analysis entirely via `/external:I "$(SolutionDir)packages" /analyze:external-`, rather than
  suppressed by warning code — this is third-party vendored code we don't own and can't fix, the
  same reasoning `SECURITY.md` already applies to the vendored `7za.exe` test dependency (T-F114).
- Real findings **were** fixed, not suppressed: `dllmain.cpp`'s `DllGetClassObject`/
  `DllCanUnloadNow` were missing the SAL annotations (`_Check_return_`/`_In_`/`_Outptr_`/
  `__control_entrypoint`) that `combaseapi.h` declares for them (C28251) — added to match the SDK
  exactly. `TestMain.cpp`'s `CoInitializeEx` return value was silently ignored (C6031) — now
  asserted via `ASSERT_TRUE(SUCCEEDED(hr))`, a real (if low-probability) correctness gap in the
  test fixture itself, not framework noise.

A rule not in this list that gets flagged and reasoned through as a genuine won't-fix should be
added here at the same time its suppression marker is added — that's the whole point (see
T-F147): prose reasoning in a task-history doc alone doesn't stop the finding from resurfacing
next triage.

---

## SonarCloud Coverage Exclusions

`.github/workflows/build.yml`'s `sonar.coverage.exclusions` (added T-F149) removes the files
below from the `new_coverage` gate's denominator — they stay fully analyzed for every other rule
(bugs, vulnerabilities, code smells); this is `sonar.coverage.exclusions`, not `sonar.exclusions`,
which would drop a file from analysis entirely and lose its findings too. All four are genuinely
unreachable by `coverlet` (the coverage collector `dotnet test --collect:"XPlat Code Coverage"`
uses), not merely untested (the first four since T-F149, the last two since T-F268):

- **`Archiver.Shell/Program.cs`, `Archiver.Shell/NativeProgressDialog.cs`**: drive a real COM
  `IProgressDialog` — `CLAUDE.md`'s "Known test gaps" section already names
  `NativeProgressDialog` explicitly as a COM UI object that isn't unit-testable.
- **`Archiver.Core/Services/ExplorerLauncher.cs`**: opens a real Explorer window as its only
  meaningful behavior — already accepted as deliberately uncovered by design in T-F143's
  coverage triage.
- **`Archiver.CLI/Program.cs`**: the one different case — this file **is** exercised, by
  `Archiver.CLI.Tests`' `Subprocess/` layer, which `Process.Start`s the real built `pakko.exe`
  against real fixtures (this project's console-frontend testing convention, above, requires
  exactly this for a directly-user-invoked frontend). `coverlet` cannot instrument a spawned
  child process, so these lines read as 0% covered despite being under real test coverage — the
  exclusion here is about a collector limitation, not an untestable-by-design admission.
- **`Archiver.OperationUi/**`**: the WinUI 3 operation window — no test host can create a WinUI
  window. Its logic lives in `Archiver.OperationUi.Core` (`OperationWindowModel`), which is
  tested; the exe only renders it.
- **`Archiver.Shell/HelperProcessLauncher.cs`**: starts that real exe over anonymous pipes.
  `HelperOperationUi` is tested through `IHelperLauncher` with a fake helper on real pipes.
- **`scripts/**`** (T-F370 for `scripts/hooks/**`, widened by T-F275): PowerShell and Python,
  which coverlet cannot measure at all, so every new script failed the `new_coverage` gate at 0 %
  (`Get-Par2Oracles.ps1`, PR #33). `AgentBashHookTests` runs the agent hook through pwsh on every
  case, the same child-process shape as `Archiver.CLI/Program.cs`; the other scripts are checked by
  `DevOpsHygieneTests` and the `lint-ps1` job.
- **`tests/Archiver.Core.Litmus/**`** (T-F553): the page-fault litmus console tool (T-F498), not a
  test project; `LitmusPaperTests` (`Category=Slow`) runs it as a child process. Sonar reads it as
  main code, so batch 6's fixes of its own findings read as 160 uncovered lines (PR #259's gate at
  45.9 %, 91 % without it).
- **`src/Archiver.ArchiveHelper/**`** (T-F470): the C helper over `archiveint.dll`. It is under real
  test, by `ArchiveHelperProtocolTests` running the built exe in the sandbox and
  `ArchiveHelperBinaryTests` reading its PE, but coverlet measures neither C nor a child process, so
  PR #184 failed the gate at 0 %.

Adding another exclusion needs the same bar as adding a new won't-fix rule above: a specific,
verified reason the collector (or a unit test) genuinely cannot reach the code — not "coverage is
inconvenient to write."

---

## Packages Allowed per Project

| Package | Project | Purpose |
|---------|---------|---------|
| `CommunityToolkit.Mvvm` | `Archiver.App` only | `ObservableObject`, `RelayCommand` |
| None | `Archiver.Core` | Pure .NET, no NuGet dependencies |
| `Microsoft.WindowsAppSDK`, `Microsoft.Windows.SDK.BuildTools` | `Archiver.OperationUi` | WinUI 3 operation window (T-F268); same versions as `Archiver.App` |
| `Microsoft.Windows.SDK.BuildTools.MSIX` | `Archiver.App` only | Newer than WinAppSDK's own: the one that packages a .NET 11 Native AOT exe without the JIT runtime (T-F492) |
| `Microsoft.Windows.AI.MachineLearning` with `ExcludeAssets="native"` | `Archiver.App`, `Archiver.OperationUi` | Not used: keeps Windows ML's onnxruntime/DirectML DLLs out of the package (T-F363) |
| None | `Archiver.OperationUi.Protocol`, `Archiver.OperationUi.Core` | Pure .NET |

**Vendored native binaries (test-only, not a package reference) — `Archiver.Core.PerformanceTests`
only:** `tests/Archiver.Core.PerformanceTests/Tools/7-Zip/{x64,arm64}/7za.exe` (T-F114) is a
pinned, hash-verified, LGPL-attributed reference binary used purely to time-compare against
Pakko's own ZIP path in performance-regression tests. This is **not** a violation of
`CLAUDE.md`'s "No 7-Zip"/"zero third-party dependencies" hard constraint — that constraint governs
the *shipped product* (`Archiver.Core`/`Archiver.App`/`Archiver.Shell`) only. If you see a 7-Zip
binary checked into this repo and wonder why, this is why — see that folder's `NOTICE.md`.
