# TASKS.md — Active and Future Tasks

> Open work only: the wave after v1.12.0 first, then the v1.12.0 wave's open rest, then the future tasks. Finished tasks live in
> [`TASKS_DONE.md`](TASKS_DONE.md); each graduation below names its section there.
>
> **Graduated 2026-11-20 (after v1.11.0):** section "Graduated 2026-11-20 (after v1.11.0)" of
> [`TASKS_DONE.md`](TASKS_DONE.md): the v1.11.0 wave plan; the tasks graduated that day are appended
> after it with their own "Graduated 2026-11-20" line.
>
> **Graduated 2026-11-11 (after v1.10.0):** section "Graduated 2026-11-11 (after v1.10.0)" of
> [`TASKS_DONE.md`](TASKS_DONE.md): the v1.10.0 wave plan, T-F460, T-F462, T-F479, T-F470.
>
> **Graduated 2026-11-06 (after v1.9.0, docs audit):** section "Graduated 2026-11-06 (after v1.9.0)" of
> [`TASKS_DONE.md`](TASKS_DONE.md): the v1.9.0 wave plan, the old v1.1 state, the v1.2 OS note, the
> NanaZip menu review, the intros of the test-coverage audit (T-F174-T-F186) and of ZIP password
> support (T-F188-T-F194), the pre-2026-07-12 T-F05 and T-F09 entries, T-F114, T-F430, T-F431, T-F433, T-F436, T-F438, T-F399.
>
> **Graduated 2026-09-30 (after v1.6.0):** these completed tasks now live in [`TASKS_DONE.md`](TASKS_DONE.md), section "Graduated 2026-09-30": T-F05, T-F116, T-F124, T-F125, T-F126, T-F129, T-F35, T-F51, T-F131, T-F133, T-F134, T-F136, T-F137, T-F138, T-F142, T-F143, T-F147, T-F148, T-F149, T-F159, T-F160, T-F164, T-F171, T-F172, T-F195, T-F196, T-F197, T-F198, T-F199, T-F200, T-F201, T-F203, T-F204, T-F205, T-F207, T-F208, T-F209, T-F210, T-F212, T-F213, T-F214, T-F215, T-F216, T-F217, T-F218, T-F219, T-F222, T-F224, T-F227, T-F228, T-F229, T-F230, T-F232, T-F233, T-F234, T-F237, T-F238, T-F239, T-F240, T-F242, T-F248, T-F249, T-F250, T-F252, T-F253, T-F255, T-F256, T-F257, T-F258, T-F259, T-F262, T-F264, T-F265, T-F267, T-F269, T-F270, T-F271, T-F272, T-F283, T-F287, T-F289, T-F273, T-F274, T-F276, T-F277, T-F278, T-F279, T-F223, T-F305, T-F174, T-F175, T-F176, T-F177, T-F178, T-F179, T-F180, T-F181, T-F182, T-F183, T-F184, T-F185, T-F186, T-F187, T-F188, T-F189, T-F190, T-F191, T-F193.
>
> **Graduated 2026-10-05 (after v1.7.0):** section "Graduated 2026-10-05" of [`TASKS_DONE.md`](TASKS_DONE.md): T-F09, T-F128, T-F48, T-F89, T-F111, T-F112, T-F115, T-F146, T-F206, T-F211, T-F220, T-F221, T-F225, T-F235, T-F236, T-F243, T-F244, T-F245, T-F246, T-F247, T-F251, T-F260, T-F263, T-F266, T-F268, T-F284, T-F288, T-F286, T-F281, T-F282, T-F291, T-F292, T-F293, T-F294, T-F295, T-F296, T-F297, T-F298, T-F299, T-F300, T-F301, T-F302, T-F303, T-F304, T-F306, T-F307, T-F308, T-F309, T-F312, T-F310, T-F192, T-F194, T-F321, T-F323, T-F330.
>
> **Graduated 2026-10-06 (after v1.7.1):** section "Graduated 2026-10-06" of [`TASKS_DONE.md`](TASKS_DONE.md): T-F231, T-F241, T-F280, T-F313, T-F316, T-F322, T-F325, T-F333, T-F335, T-F337, T-F338
>
> **Graduated 2026-10-06 (T-F336: cancelled, superseded or shipped long ago):** section "Graduated 2026-10-06 (T-F336)" of [`TASKS_DONE.md`](TASKS_DONE.md): T-F01, T-F04, T-F07, T-F08, T-F13, T-F15, T-F33, T-F34, T-F36, T-F41, T-F42, T-F43, T-F96

---

## ⚠ Agent Rules — Read Before Every Task

These rules apply to ALL tasks. Violating them = task is NOT complete.

**Completion rules:**
- NEVER mark `[x]` unless every single acceptance criterion is checked `[x]`
- `[~]` means partially complete — UI done but logic missing, or logic done but untested
- A task with ANY `[ ]` criterion must stay `[ ]` or `[~]` — never `[x]`

**Testing rules:**
- Test-run commands and when to run the Slow filter are `CLAUDE.md`'s Hard Constraints — the
  canonical copy; don't restate them here.
- If tests fail → fix before marking anything complete
- Every new behavior in `ZipArchiveService` needs at least one test

**UI vs Logic rules:**
- UI-only implementation = `[~]` not `[x]`
- If a task touches both XAML and a service, BOTH must be done before `[x]`
- Options passed from ViewModel to service must actually be READ and ACTED ON in the service

**Scope rules — which options apply to which action:**
- Archive-only options (Name, Mode, Compression, DeleteSourceFiles) → `ArchiveOptions` only
- Extract-only options (DeleteArchiveAfterExtraction) → `ExtractOptions` only
- Shared options (Destination, OnConflict, OpenDestinationFolder) → both

---

## Wave after v1.12.0 - progress that follows the work, and creation through `archiveint.dll` (planned 2026-12-04)

The user, 2026-12-04, from a 409 GB folder zipped from E: to E:: the bar must follow the work
(T-F577), and tar/7z must take every name ZIP takes (T-F576: research first, then a plan for the
user's OK), and a running operation can pause (T-F578). One branch and one PR for the wave, one commit per batch; Sonar's rules checked before the
push; a speed change measured before and after with `scripts/Measure-Comparison.ps1` on the same data.

| # | Batch | Tasks | Checked once per batch |
|---|---|---|---|
| 1 | Progress that moves | T-F577 part 1 (done 2026-12-04: bytes reported every ~100 ms, not per whole percent, in the ZIP writer, the folder hash, `ProgressStream` and tar.exe's Test; the time left from the bytes' fraction in the App and the operation window; a stored file counted as the writer copies it; create, extract, Test, list and scan started on the thread pool, not the App's UI thread, which a 88,647-file walk froze for 10-15 s) | `Category=Slow`; on the device: the bar, bytes, file name and time left move on a 400 GB ZIP, "No compression" and "Optimal" |
| 2 | One read per stored file (measured 2026-12-05, no win, not kept) | T-F577 part 2: the CRC computed while the writer copies, written back into the local header (measure first, E: to E: and on NTFS; keep it only if it wins) | Measured before and after; every archive read by 7-Zip and .NET; T-F357's "changed while archived" cases kept or replaced by a test of the same promise |
| 3 | Research: creation through the helper | T-F576 research: what `archiveint.dll` writes on Win11 x64 and ARM64 and whether PakkoW10 has it; every Win11 read path of tar and 7z (list, extract, Test, scan) through the helper, none through tar.exe; the `create` protocol; the helper in the AppContainer or not; the same archive size and time as tar.exe | A `docs/DECISIONS.md` entry quoting libarchive's source; a plan the user approves before batch 4 |
| 5 | Pause and resume | T-F578: the gate in Core, the App's busy button as Pause/Resume, the time left without paused time; Explorer's window and child processes as its research decides | Pause, resume and Cancel while paused on ZIP create and extract at every test level; a paused run's handles and work root on the device; the taskbar's paused state |
| 4 | Creation through the helper (code in, 2026-12-05; the device check, Windows 10 and the review open) | T-F576, as batch 3's plan says, with batch 5's gate | Names outside the code page in every format, read back by Pakko and 7-Zip; both tar builds for the fallback; an opus reviewer of the sandbox boundary with the user's OK |

Order: 1, 2, 3, 5, then 4 after the user's OK.
After batch 4b (the user's OK, 2026-12-05):
1. The rest of T-F578: Explorer's operation window, Test, and the archive browser's extract buttons (code in a3a04441; its device checks wait for the release).
2. T-F580 (done 2026-12-05, `docs/TASKS_DONE.md`).
3. T-F579's research and plan.
4. T-F583 (pause for Test of an archive .NET reads; the user, 2026-12-06: in this wave), after T-F579's
   steps, as it builds on its reader.
5. T-F584 (a name with half a surrogate pair refused by every writer, not stored as U+FFFD; the user,
   2026-12-06: in this wave), after T-F583: it needs T-F579's .NET writer in place.
6. T-F576's stage C, as a batch of its own (in code 2026-12-07).

The device checks passed in the release run, 2026-12-08 (`docs/DECISIONS.md`, "v1.13.0 - the
release record"); T-F576 stays open for ARM64, T-F590 past the wave; T-F587 done for 1.13.1.

---

## v1.12.0 wave - tar.exe in its sandbox made fast, and the open tasks (planned 2026-11-20)

The user, 2026-11-20: the next release works on the speed of what goes through the sandbox (tar,
7z and the other formats tar.exe handles), multi-threading and tar.exe's options, plus every open
task. The first measure (`docs/DECISIONS.md`, "Pakko against NanaZip and 7-Zip") put tar and 7z
2 to 12 times behind 7-Zip; the bare tar.exe extracts the same 3,619-file tar in 1.6 s where Pakko
takes 16.5 s, so most of it is Pakko's own. Creating tar, tar.gz and tar.zst through .NET (T-F514)
was a real candidate (spiked, rejected 2026-11-21); reading stays in the sandbox. Plan and inventory: `docs/DECISIONS.md`,
"v1.12.0 wave plan".

Same rules as the v1.11.0 wave, but from batch 10 on one branch and one PR for the rest of the wave
(the user, 2026-11-23); one commit per task, Sonar's rules
checked before the push; a speed change is measured before and after with
`scripts/Measure-Comparison.ps1` on the same data, real-time protection on, on a Dev Drive and on
plain NTFS, and against 7-Zip at the same archive size, never the same `-mx`; every change to the tar
path runs on both tar builds (3.8.x here, 3.5.2 on PakkoW10); the sandbox boundary gets an opus
reviewer at the batch's close, with the user's OK.

| # | Batch | Tasks | Checked once per batch |
|---|---|---|---|
| 1 | Where the time goes | T-F565 step 1: bare tar.exe and the helper against Pakko on the same archives; Pakko's phases (scope, profile, scans, listings, the move out of the quarantine, the commit) | A table in DECISIONS, both volumes, both tar builds; it decides what batches 2 and 3 hold |
| 2 | Extraction through the sandbox | T-F565 (extraction), T-F561 (reproduced as P2 and fixed 2026-11-21), T-F567 (closed by measurement 2026-11-21), T-F560 (closed, owner found 2026-11-21); T-F464 if batch 1 shows the second listing or the name prediction costs | Measured before and after, the quiet suite, both tar builds, an opus reviewer |
| 3 | Creation | T-F565 (creation: libarchive's options, threads where a filter has them); T-F514 (`TarWriter` with `GZipStream`/`ZstandardStream` for tar, tar.gz, tar.zst; spiked and rejected 2026-11-21, tar.exe stays; `TarReader` read again at the SDK's 11.0.x tag for the three faults that rejected it on 10.0.14) | Same archive size against 7-Zip; every archive read by 7-Zip and both tar builds; `HardLinkMode` against T-F392; `SECURITY.md` only with the user's OK |
| 4 | ARM64 helper | T-F562 | `canary-arm64` native; one AppContainer run on an ARM64 machine if there is one |
| 5 | Names | T-F556, T-F563, T-F559 | One deploy, `SHL-019`, PakkoW10 for T-F559 |
| 6 | Taskbar, the file list | T-F564, T-F566 | `APP-031`, `OPW-006` and T-F566's new APP row on the device |
| 7 | A damaged entry kept | T-F496 | The failure matrix (CRC, length, deflate) at every test level, one deploy |
| 9 | Owners where fixes were patches (the defect review, 2026-11-23) | T-F570 (with T-F569), T-F571, T-F572, T-F573, T-F574 | Each owner with its Single Owners row and guard test; every fix it absorbs keeps its test green; an opus reviewer for T-F570 and T-F571 (they decide what is written from untrusted input) |
| 10 | The tar.exe fallback and the engine backlog | T-F453 (not a placement defect, batch 9), T-F575, T-F445, T-F461, T-F464, T-F469, T-F568, T-F121, T-F132 (T-F359 moved to batch 8, then out of the release with the other older tasks, 2026-11-23) (each: done, or closed by a measurement or a decision recorded in DECISIONS) | Both tar builds; measured before and after where it is a speed task |
| 11 | App, localization, UI | T-F02, T-F91, T-F202, T-F328, T-F329, T-F393 (done 2026-11-23: T-F91, T-F328 on the device; T-F202 to the smoke catalogue; T-F393 closed by measurement; T-F02 closed by decision; T-F329's screenshots moved to batch 8) | One deploy; the APP rows each one names |
| 12 | Distribution and the user's own steps | T-F10, T-F119, T-F127, T-F144, T-F152 (close or rescope), T-F331, T-F332 (done 2026-11-23, the user left each to the agent: T-F119, T-F127, T-F152, T-F332 closed; T-F10 and T-F144 open past the wave; T-F331 to batch 8) | Only with the user's OK, item by item: T-F127 and T-F144 are the user's own posts, T-F10 waits on a signing provider |
| 8 | Release | Only this wave's own checks: `POL-011` (T-F496's policy, elevated; passed 2026-11-23), T-F561's error in the App and in Explorer (done 2026-11-23), T-F562's `STO-008` if an ARM64 machine is at hand, the release tier of `docs/SMOKE.md`, `Category=Slow` (green 2026-11-23 on `wave-v1.12-rest`); `CHANGELOG.md` and the Store listing's "What's new" for 1.12.0; the tag after the user's OK. Older tasks are not part of this release (the user, 2026-11-23) and stay open in this file: T-F254, T-F317, T-F329 part 5, T-F331's sv-SE fields, T-F359, T-F432, T-F444, T-F446, T-F447, T-F494, T-F508, and 1.11.0's `STO-005`, `STO-006` and `STO-008` | As batch 8 of v1.11.0 |

Order: this plan, then batch 1, then 2 and 3; 4 to 7 between them while no long series runs; then
9, 10 and 11; 12 alongside, as the user decides; 8 last.

Every open task is in this wave (the user, 2026-11-23): the former "not in this wave" list is now
batches 10 to 12. T-F10 and T-F144 stay open past it (batch 12: a signing provider, the user's own post), and the older tasks batch 8 held are not part of the release (the user, 2026-11-23). Why batch 9 exists: `docs/DECISIONS.md`, "Defect sources (2026-11-23)".
---

## Future Tasks

### T-F10 — Code Signing
- **Batch 12 (2026-11-23):** stays open past the v1.12.0 wave: it waits on a signing provider (SignPath rejected 2026-07-23), the user's choice (`docs/DECISIONS.md`, "Batch 12 (v1.12.0)")
- [ ] **Status:** future. **SignPath Foundation eligibility resolved 2026-07-23: rejected** (see
      T-F124's Status and `DECISIONS.md`'s T-F124 rejection entry) — insufficient public-visibility
      signals, not a quality judgment; reapplication invited once Pakko has broader external
      recognition (stars/forks/contributors/articles). **Phase 1 below as originally written
      (SignPath Foundation as "the chosen path") is no longer the active plan** — next real
      decision needed is which fallback from the cert-options table to pursue now (paid SignPath
      subscription, an OV cert, or staying self-signed for internal Ukrainian-gov distribution
      while continuing to grow public visibility toward a future SignPath Foundation reapplication)
      **Decided 2026-07-23 (user):** stay self-signed for internal/Ukrainian-gov distribution for
      now — no paid SignPath subscription or OV cert purchase yet. Revisit once T-F129 (Microsoft
      Store submission) actually resolves: a live Store listing is itself a real public-visibility/
      institutional-backing signal, and is the intended trigger to reapply to SignPath Foundation
      rather than paying immediately. T-F10 stays blocked/dormant on that outcome, not actively
      worked until then. **Trigger condition met 2026-08-04** — T-F129 is now `[x]` done and the
      Store listing is live (see its entry above); the SignPath Foundation reapplication decision
      itself is still open and needs the user's call, not auto-started here.
      Scope explicitly includes `Archiver.CLI`'s `pakko.exe`/`pakko-win-*.zip`
      (T-F09/T-F116, added 2026-07-18) — not just the MSIX. `pakko.exe` is downloaded and run
      standalone, outside any package-manager trust chain, so it hits the exact SmartScreen/
      AppLocker friction described below on its own, independent of whether the MSIX is signed.
      Don't scope this task down to "just the MSIX" without an explicit decision to split it.

**Why critical for target audience:** government/defense environments often block unsigned executables via AppLocker/WDAC. Unsigned MSIX triggers SmartScreen.

**Two levels, two different signing mechanisms — don't conflate them:**
- MSIX package signature — required for sideload installs, covers `Archiver.App`'s package as a
  whole (and everything bundled inside it, including the satellite EXEs `Archiver.Shell.exe`/
  `Archiver.ShellExtension.dll`)
- Authenticode on standalone binaries — visible in file Properties → Digital Signatures; this is
  the mechanism that matters for `pakko.exe`, since it's downloaded and run **outside** the MSIX/
  package trust boundary entirely (T-F09/T-F116)

**Certificate options — researched 2026-07-18 (Microsoft Learn's "Code signing options for Windows
app developers," updated 2026-04-20 — verified current, not from memory) after the user asked
whether free Microsoft Store signing could also cover `pakko.exe`. It cannot: Store re-signing is
free but applies **only to an MSIX package actually submitted through the Store** — a standalone
loose `.exe` distributed via GitHub Releases (never submitted as a package) is never touched by
it. Submitting `pakko.exe` to the Store via the MSI/EXE-installer path (a separate path from MSIX)
doesn't help either — Microsoft explicitly does not re-sign Win32 MSI/EXE installer submissions;
you're required to already hold your own Authenticode cert before submitting.**

| Option | Cost | Availability | SmartScreen | Notes |
|--------|------|------|------|------|
| **Microsoft Store (MSIX)** | Free | Worldwide | No warnings | Already covers `Archiver.App`'s MSIX if/when submitted — doesn't touch `pakko.exe` |
| **SignPath Foundation** | **Free**, for qualifying open-source projects | No geographic restriction found | Reputation builds over time like a paid cert, but the cert itself is free | **Applied 2026-07-23, rejected** (T-F124) — real eligibility bar is public-visibility signals (stars/forks/contributors/external articles/institutional backing), not just license+CI+privacy-policy checkboxes as the pre-application gap analysis assumed. Reapply once those signals grow. |
| SignPath (paid subscription) | Paid, tier per `docs.signpath.io/change-subscription` | Same infra as the Foundation program | Same reputation-building model | Offered directly in SignPath's rejection email as the immediate alternative to waiting for Foundation eligibility — pricing not yet checked against this project's budget |
| Azure Artifact Signing (formerly "Trusted Signing") | ~$9.99/mo | Individuals: **USA/Canada only**. Organizations: also EU/UK | Reputation builds over time | Blocks an individual developer submitting from Ukraine — would need to register as an org in an eligible region, or use a different option |
| OV certificate (DigiCert, Sectigo, etc.) | $150–300/yr | Worldwide | Reputation builds over time | Fallback if SignPath Foundation eligibility doesn't pan out in practice |
| EV certificate | $400+/yr | Worldwide | **No longer instant** — Microsoft removed EV's SmartScreen-bypass-on-first-download behavior in 2024; EV now builds reputation the same way OV does | Not worth the premium anymore, purely for SmartScreen purposes (older docs/advice claiming "immediate trust" are stale) |
| Self-signed | Free | — | Blocks install for public users; fine for enterprise-managed trust | For Ukrainian government deployment specifically: self-signed with the root cert distributed via Group Policy remains viable for *internal* rollout, independent of whatever's chosen for public GitHub distribution |
| Sigstore / Cosign | Free | Worldwide | **None — does not apply** | **Not a substitute for the above, added 2026-07-19 per user request for comparison.** Confirmed via research (not assumed): Sigstore's Fulcio CA is not in the Microsoft Trusted Root Program, so a Sigstore/Cosign signature is not an Authenticode signature — Windows SmartScreen/AppLocker/WDAC never see it and a `pakko.exe` signed only this way still shows "Unknown Publisher." `cosign sign-blob` also produces a detached signature bundle, not a PKCS#7 signature embedded in the PE file the way `signtool`/SignPath do. Solves a genuinely different problem (supply-chain provenance/attestation — proving a given binary was really built by this repo's own CI, verifiable via `cosign verify-blob`/`gh attestation verify`) than the one T-F10 exists to solve (SmartScreen warnings blocking install for a government/defense audience). **Worth adding anyway, as a free complement, not a replacement:** GitHub Actions' built-in `actions/attest-build-provenance` (public repos, free, Sigstore-backed, near-zero setup on top of the existing `build.yml`) gives SLSA Build Level 2 provenance attestations for the MSIX and `pakko.exe` — fits Pakko's whole auditability/transparency positioning (`SECURITY.md`) as a nice-to-have, independent of and in addition to whichever Authenticode option above is chosen. Tracked as T-F125, not a candidate for T-F10's actual cert decision. |

**Working plan — two phases, researched 2026-07-18 after the user asked whether one SignPath
certificate could cover both the MSIX and `pakko.exe`, and how that combines with an eventual
Store submission:**

**Phase 1 (now — MSIX and CLI both ship via direct GitHub download, no Store submission yet):**
SignPath Foundation explicitly supports EXE/DLL **and MSIX/AppX** ("deep signing") through the
same account/pipeline, per their own changelog — one application covers both `pakko.exe` and the
MSIX for as long as the MSIX keeps shipping outside the Store. **Real gotcha, confirmed via
research, not assumed:** an MSIX's `Package.appxmanifest`'s `<Identity Publisher="CN=...">` must
match the signing certificate's Subject exactly — SignPath's own error messages specifically flag
a mismatch here. Today that field holds the local self-signed dev cert's CN (`Setup-DevCert.ps1`);
switching to SignPath means updating `Identity Publisher` to SignPath's issued cert's Subject, and
re-pointing `Deploy.ps1`'s signing step from local `SignTool` + dev cert to SignPath's CI
integration (their PowerShell module, called from GitHub Actions or wherever the release build
runs) instead of a locally-installed cert.

**Phase 2 (later — if/when the MSIX is actually submitted to the Store, per the roadmap's "planned
once T-F51/GPO is done"):** confirmed via Microsoft's own "Publish your first Windows app" guide —
an MSIX submitted to the Store needs **no CA-trusted signature at all** to be accepted; Microsoft
re-signs it with its own certificate after certification, regardless of what it was built/signed
with beforehand (even the existing self-signed dev cert is fine for the submission itself). What
Store submission *does* require is a **separate, later** manifest change: Partner Center assigns
its own Publisher ID (a different GUID-format CN) that `Identity Publisher` must match *at
submission time* — unrelated to whatever cert SignPath issued in Phase 1. Once certification
passes, SignPath is no longer needed for the MSIX specifically (Store re-signs every future
release automatically) — but `pakko.exe` keeps needing its own binary signing indefinitely, since
a portable CLI exe isn't something that goes through Store certification the way an MSIX does.

**Acceptance criteria (when implemented):**
- [x] SignPath Foundation eligibility confirmed by actually applying (not just reading their public
      criteria) — **rejected 2026-07-23** (T-F124). Real outcome, not a stale "not yet applied"
      state — Phase 1 below assumed this would be approved and needs re-deciding against the
      fallback options in the cert-options table above before any of the checkboxes below proceed.
- [ ] Phase 1: `Identity Publisher` in `Package.appxmanifest` updated to match the SignPath-issued
      certificate's Subject; `Deploy.ps1`'s signing step re-pointed from local `SignTool` + dev
      cert to SignPath's CI-integrated signing
- [ ] Phase 1: all `.exe`/`.dll` binaries signed via SignPath, including standalone `pakko.exe`
      (`Archiver.CLI`/T-F09) published via `scripts/Publish-Cli.ps1` — not just binaries inside
      the MSIX
- [ ] Phase 1: MSIX signed via SignPath — installs without SmartScreen warning for direct/GitHub
      downloads (current distribution model)
- [ ] Timestamp applied to every signature
- [ ] Signing wired into the actual release process, not a manual one-off step, for both
      `scripts/Publish-Cli.ps1` (CLI) and `Deploy.ps1` (MSIX)
- [ ] Certificate/signing credentials not in the repository
- [ ] `Get-AuthenticodeSignature` returns `Valid` on all binaries, including `pakko.exe`
- [ ] Phase 2 (deferred, tracked here for when it becomes relevant): when the MSIX is actually
      submitted to the Store, `Identity Publisher` updated again to the Partner-Center-assigned
      Publisher ID before that specific submission, and SignPath signing dropped for the MSIX
      going forward (kept for `pakko.exe` regardless)

---

### T-F144 — Community: r/dotnet post about Pakko (post-Store-release)

- **Batch 12 (2026-11-23):** stays open past the v1.12.0 wave: the user's own post, after the release; the agent may review the draft (`docs/DECISIONS.md`, "Batch 12 (v1.12.0)")
- [ ] **Status:** not started — community/marketing task, not a code change. Tracked here (not a
      GitHub Issue) per this project's existing convention of using this file as the single
      backlog, engineering or not.
- **Context:** an earlier r/foss post ("I built a Windows archiver with zero 7-Zip/WinRAR code in
  it, because I stopped trusting their supply chain for gov work") got real engagement — both
  supportive and skeptical (solo-dev trust, AI-generated-code concerns, "why reinvent the wheel").
  Pakko now has a live, certified Microsoft Store release
  (https://apps.microsoft.com/detail/9p5mw010d8pr), which directly answers the "why trust your
  .exe" objection from that thread — worth a follow-up post in r/dotnet specifically.
- **r/dotnet's actual self-promotion rules (confirmed via the subreddit's own rules panel,
  screenshotted 2026-08-06 — not assumed from a third-party summary):**
  - Self-promo posts only allowed on **weekends**.
  - Must be flaired **"Promotion"**.
  - **Must not be written or generated by AI** — "Put some effort into it." (Rule 2 separately
    reinforces this for the whole subreddit, not just self-promo posts.) This means the agent
    should not draft the final post text — only help structure talking points; the user writes
    the actual post in their own words.
  - Restricted to **major/minor release versions** (not patch releases) — current version is
    `v1.4.7`, which qualifies.
- **Planned content (agreed in conversation, 2026-08-06):**
  - Title: technical/informational framing (e.g. "I built an open-source Windows archiver with
    WinUI 3 and .NET 8 — here's the source"), not a bare "check out my app" pitch.
  - Link order: GitHub repo first (https://github.com/pakkoapp-oss/pakko), Microsoft Store link
    second, as a convenience for people who don't want to build from source.
  - Central technical topic: the sandbox-escape exploit found during T-F49/T-F52 design review —
    a naive "extract-to-quarantine-then-validate" model was vulnerable to a symlink entry writing
    outside the quarantine directory before any validation code ran; fixed by pre-scanning and
    rejecting the whole archive before extraction ever starts, plus running extraction itself
    inside an AppContainer sandbox. This is a concrete, verifiable architecture story, not a
    generic feature list.
  - Secondary talking point (if there's room): the zero-byte-file `DeflateStream`/Zip64
    field-offset bugs from T-F35 — both were invisible to Pakko's own test suite and only caught
    by cross-validating output against an independent reader (real 7-Zip), a methodology point
    likely to land well with an engineering audience.
  - Deliberately avoid the "Russian developers" framing used in the r/foss post — it drew sharp
    pushback there even from a sympathetic audience, and r/dotnet is broader/less primed for it.
    Keep the trust argument on supply-chain/reproducible-builds grounds only.
- **Acceptance criteria:**
  - [ ] User picks and confirms a target Saturday (or other weekend day) to post.
  - [ ] User writes the actual post text themselves (per the no-AI rule above); agent may review
        structure/technical accuracy on request, not author it.
  - [ ] Post published with the "Promotion" flair.
  - [ ] Result (received well / removed / notable feedback) recorded back into this entry after
        the fact, since it may inform whether a similar r/Windows post is worth attempting later.
- **Reported by:** user, 2026-08-06 — "Створи під це таску... таску не забудь під публікацію на
  дотнеті сабредіті для мене" (open a task for this — don't forget the task for the r/dotnet
  subreddit post).

---

### Fix batch (next, after the current batch closes) — index

User decision 2026-09-24: the current batch is discovery (T-F202, T-F226);
**every fix below is a separate, next batch** (T-F197 was the one planned exception — folded in
here with T-F227/T-F228 by user decision 2026-09-25). This index is the batch's scope and order; the
task entries themselves hold the detail. Rules for every item: tests first (write the reproducing
test, confirm it fails, then fix — `CLAUDE.md`'s revert-and-confirm rule), the four test
categories, deploy and verify on device before marking done.

**0. Decisions — taken 2026-09-25** (the user delegated them: "your choice, based on our niche
and best practice for similar apps like NanaZip"). Criteria: the government/defense audience
(trust, auditability, no silent data loss), then 7-Zip/NanaZip parity where users carry habits.
- T-F233 — **P0.** Permanent, silent, affects other people's access on shared folders. No
  automatic remediation (rewriting users' ACLs is itself risky): a release note/security advisory
  with a read-only detection script (files carrying a Pakko sandbox SID ACE) and a manual fix that
  removes **only** those ACEs and re-propagates inheritance (not `icacls /reset`, which would also
  wipe explicit ACEs the user set on purpose), with `icacls /save` first. Validate both on the one
  real affected file in Downloads. The advisory touches `SECURITY.md` — separate explicit user
  permission. Fix: never touch the original's security descriptor (stage by copy).
- T-F234 — **P0.** Silent loss of files inside one archive. Fix direction: 7-Zip's actual rule
  (read in NanaZip's vendored `Archive/Zip/ZipItem.cpp:405-461` and `ZipItem.h:338-351`): bit 11
  -> UTF-8; else a valid Info-ZIP Unicode Path extra field (0x7075); else by the central header's
  host OS — Unix -> UTF-8, FAT/NTFS -> OEM code page, other -> ANSI code page. Plus a collision
  check so two entries never collapse into one without an error. One decoder shared by extract,
  list/browse, test and scan. Tests use explicit code pages (866/437/1252), never the machine's;
  `CodePagesEncodingProvider` is registered once at a documented startup point, not in a
  service's static state.
- T-F201 — **keep T-F88's multi-instance design** (7-Zip File Manager and NanaZip open one window
  per archive too); fix only the stacking: offset the new window and bring it to the foreground.
- T-F205 — **keep the archive's root folder** in SingleFolder mode ("extract with full paths",
  7-Zip/NanaZip "Extract here" and `7z x`). Update `docs/DECISIONS.md` (T-F156's note) and the
  tests that encode the strip.
- T-F206 — **`pakko x` without `-o` extracts into the current directory**, like `7z x` (the CLI
  is 7z-familiar by design). User-visible change: CHANGELOG + `--help` + `docs/CLI.md`.
- T-F210 — **keep T-F107's "Up" navigation, add an explicit way back** to create mode (a "Close
  archive" command, also on Esc), as 7-Zip/NanaZip's file manager lets you leave an archive
  without closing the window.
- T-F241 — **add "Test archive" to the App** (7-Zip/NanaZip file managers have it on the
  toolbar); **no threat scan in the CLI for now** — `7z` has no such command. Stated limitation:
  `MpCmdRun` scans ordinary archives but cannot see inside password-protected ZIPs (T-F194's
  point), so a scripted scan of those needs the App or Explorer; record this in `docs/CLI.md`/
  `docs/DECISIONS.md`, revisit on request.
- T-F207 — deletion after an operation goes to the **Recycle Bin**, and only after the T-F260
  classifier says the source was fully processed. Where the OS cannot recycle (network or
  removable drive, item too large for the bin) an explicit "this deletes permanently" confirmation
  naming the items is shown first; declining keeps the source.
- T-F199 — direction: options before the action, primary action last, password inline; the
  mockup is still shown to the user before any XAML changes (visual design is not delegable blind).
- T-F260 — **reverse DECISIONS T-F68/T-F87**: `ArchiveResult` gets an explicit outcome and a
  per-source result. **Cancellation rule: both engines throw `OperationCanceledException`** after
  cleanup (ZIP already does; tar changes) — the .NET idiom, and every frontend already catches it;
  documented in `IArchiveService`/`ITarService` as the one exception to "never throws".
- T-F261 — **gate listing by Group Policy** (T-F250 as filed): an administrator's "never spawns
  tar.exe" must hold; correct `docs/ARCHITECTURE.md:1485`.
- T-F263 — **per-process preview/nested cache roots** plus a startup sweep of folders owned by
  dead processes (the App is multi-process by design, T-F88).

**Roots (architecture review 2026-09-25):** T-F260 (leaves T-F229, T-F245, T-F242, T-F207),
T-F261 (T-F250, T-F216, T-F241, T-F262), T-F263 (T-F227, T-F228, T-F197, T-F248, T-F252, T-F244;
related T-F233), T-F264 (T-F213, T-F159). Only the slice of a root its early leaves need goes
with them (T-F263: a unique staging name + the shared committer for the P0 trio; T-F260: the
outcome + the "may this source be deleted" classifier); the rest is placed by the phase plan. Grouping
roots with no number: Core message codes (T-F209, T-F208, T-F215, T-F221, T-F254), one directory
walker (T-F236, T-F237, T-F251), boundary encoding (T-F204, T-F234, T-F238).

**Phase 4b (added 2026-09-26, user; in progress, after the v1.5.0 release):** T-F268 (Explorer
windows through one `IOperationUi`, then a modern window — step 1 done, step 2 spike next),
T-F269 (Cancel stops the whole multi-archive selection — decide with T-F268 step 3), T-F216
(first half done via T-F268). Runs before phase 5.

**Phase 4c (added 2026-09-26, user):** T-F271 (many-small-files ZIP archiving ~50% slower on
.NET 10 — investigate, then fix or record), T-F272 (VeryLarge `ExtractAsync_OneLargeFile` fails in
its own suite run, pre-existing on .NET 8 too). After T-F270 lands; runs before phase 5.

**Plan update (2026-09-28, user requests; grouped by shared code and shared check, one commit
and one test-first cycle per task):** G0 CI/Sonar for the last pushes. G1 App: T-F276 first
(wording in the operation window, Core texts and CLI stderr — CHANGELOG line), T-F278, T-F277,
T-F219, T-F198 item 5, new keys in 37 locales; one Deploy and one full App pass that also closes
wave 4 (T-F199), the stale statuses (T-F210, T-F212, T-F224, T-F267), T-F213's check and a re-check
of T-F268 (f) with the display confirmed on. G2 tar/sandbox: T-F273 (first, P1), T-F214, T-F171
(short design approved by the user first), T-F148 sandbox/tar only, then T-F287 (every other
P/Invoke, added 2026-09-29 by the user — `SHFileOperationW` guards the Recycle Bin); one
integration + Slow run and one packaged-identity device check. G3 only if T-F268 (f) reproduces. G4 on main between groups:
T-F240, T-F259, T-F203 (after G2). T-F289 (ZIP extraction keeps entry dates; now T-F298) goes after v1.6.0 (user, 2026-09-29). G5 docs: T-F257 (SECURITY.md needs permission), T-F258, T-F223,
T-F165. G6 one device campaign on CI artifacts: T-F202 (coverage table rebuilt from current
source), every `[~]` check (delegated), T-F221 terminal, T-F260 mapping, light theme, keyboard,
narrow window; Windows display language last (sign-out ends the agent session; restore after).
G7 release v1.6.0 (watch the tag run's `release` job: its `download-artifact@v8` `pattern`/`merge-multiple` step runs only on a tag, since Dependabot #4-#8, 2026-09-29) — **user decision 2026-09-28: T-F202's P0/P1 findings are fixed before the
release, P2/P3 go to the next batch.** User: real drag done (T-F242 closed, T-F278 filed),
permission to switch theme and language given. After the release, separate batches: T-F275,
T-F132, T-F121, T-F111, T-F112, remaining P/Invoke conversion, distribution tasks (T-F119, T-F10,
T-F127, T-F144, T-F152).

**1. P0 — data loss or a broken core flow:** T-F227, T-F228, T-F229, T-F204, T-F233,
T-F234 (both P0, decision 2026-09-25), T-F245 (with T-F229), T-F246 — both P0 by user decision 2026-09-25. Suggested order: T-F227 + T-F228 + T-F197 together (same staging/commit code), then
T-F229 with T-F207, then T-F233, T-F234, T-F204.

**2. P1 — broken or misleading feature:** T-F230, T-F231, T-F232, T-F235, T-F236, T-F237,
T-F200, T-F205, T-F206, T-F207, T-F208, T-F210, T-F211, T-F212, T-F213, T-F224, T-F225, T-F247,
T-F248 (with T-F233), T-F250 (P1 kept, user decision 2026-09-25), T-F251 (with T-F236), T-F260,
T-F261, T-F263 (roots — with their leaves).

**3. P2 — polish, consistency, hardening, debt:** T-F198, T-F199, T-F201, T-F203 (SonarCloud),
T-F209, T-F214, T-F215, T-F216, T-F217, T-F218, T-F219, T-F220, T-F221, T-F222, T-F223 (+ T-F165,
diagrams — redo the per-arrow ground-truth ritual T-F226 deferred, after the P0 fixes land),
T-F238, T-F239, T-F240, T-F241, T-F242, T-F243, T-F244, T-F249, T-F252, T-F253, T-F254, T-F255,
T-F256, T-F257, T-F258 (with T-F223/T-F165), T-F259, T-F262, T-F264.

**Not in this batch:** T-F202's user-only checks (light theme, en-US, keyboard-only, tray, CLI in a
real console) and T-F226's deferred per-arrow diagram ritual — carried as open items on those tasks.

### T-F202 findings (T-F204 onward) — discovery pass 2026-09-24

All found against the CI build of commit 8952c12 (MSIX 1.4.12.9 x64, CI run 36020977383, and that
run's `pakko.exe` win-x64), agent-driven via the `windows` MCP plus direct `Archiver.Shell.exe`
launches with the exact arguments each `IExplorerCommand::Invoke` builds. Paths are shown relative
(`<scratch>\...`). Priority: **P0** = data loss/corruption or a broken core flow, **P1** = broken
or misleading feature, **P2** = polish/consistency. Fixes belong to the follow-up fix batch, tests
first (user decision 2026-09-24). Items marked **decision** reverse or touch an earlier documented
choice — ask the user before implementing, like T-F118/T-F156 were.

### T-F254 — Explorer menu stays English for Chinese and regional-variant Windows languages (P2)

- **Deferred past 1.9.0 (2026-10-24):** needs a regional display language pack and a sign-out.
- [~] **Status:** partial — fixed in code (see Progress). App device-checked 2026-10-04 (v1.7.0 wave 9, CI build of 039955a): with de-AT first in the user language list (no German display pack), the App window comes up in German ("Dateien hinzufügen", "Komprimieren als ZIP"). Left: the Explorer menu and Shell on a machine whose display language is regional (needs the language pack and a sign-out; user chose not to do it for v1.7.0) — covered by `LocalizationTests`/`UiCulture` tests only.
- [~] **Progress (2026-09-28, fix phase 7):** fixed in 4795bfb (C++ menu) and eb5876e (Shell `.resx`): exact tag (case-insensitive), zh-CN/zh-SG/zh-Hans-* -> zh-Hans, Traditional stays English, else the same language's row. Same rule in `Archiver.Messages.UiCulture`; the App picks the first of `ApplicationLanguages` Pakko translates. Needs a device with a regional language (e.g. de-AT) to confirm.

- **Earlier status:** open — code-confirmed 2026-09-25. `Localization.cpp` looks the UI language up by
  exact tag (`GetLocalizedString`, `:112-121`) from `GetThreadPreferredUILanguages` (`:94-110`).
  Windows reports Simplified Chinese as `zh-CN` (Microsoft's language-pack table, fetched
  2026-09-25), but the table's key is `zh-Hans` — it can never match, so Chinese users always get
  the English menu. Regional variants with their own Windows language pack (`pt-BR`, `es-MX`,
  `fr-CA`) and any user whose tag differs from the table's one region (`de-AT`, `de-CH`, ...) also
  fall to English. The other frontends resolve differently: `Archiver.Shell`'s `.resx` use .NET's
  parent chain (`zh-CN` -> `zh-Hans` works, `de-AT` -> `de` -> invariant does not), the App uses
  MRT language matching (its `de-AT` behavior not verified) — so the menu, Shell dialogs and window
  can disagree, localized in one and English in another.
  `LocalizationTests.cpp:62` feeds only the table's own keys, so it cannot catch this.
  `docs/DECISIONS.md`'s T-F115 entry (`:4816`) already noted `zh-Hans` does not map to a
  classic tag, but not the lookup consequence.
- **Tests first:** `GetLocalizedString(id, L"zh-CN")` returns the Chinese row; `pt-BR`/`de-AT`
  fall back to their language, not en-US.
- **Reported by:** T-F226 batch 3, 2026-09-25.
- **Root (grouping, architecture review 2026-09-25):** Core reports errors and skips as English text with no code (`ArchiveError`/`SkippedFile` hold only strings), and the frontends localize through four separate mechanisms (App `.resw`, Shell `.resx`, `Localization.cpp`, none in the CLI). Fix T-F209/T-F208/T-F215/T-F221/T-F254 together: a code in the Core model, rendered per frontend.

### Architecture review findings (T-F260 onward) — 2026-09-25

One level above T-F226's rule-per-component pass: layer boundaries, duplicated decisions, data and
state flow, extensibility. Done by the main session plus one independent reviewer agent that was
not given the defect list (it reached 7 of the same 10 roots on its own). **Rule for these
entries:** a root gets its own task only when the root fix is work no leaf task covers (a public
Core contract change, or reversing a recorded decision). Each covered leaf carries a
`**Root:**` line; the slice of the root a leaf needs goes with that leaf, the rest is placed
by the phase plan. Roots that are only a grouping
(Core message codes, directory walking, text encoding across process boundaries) have no number
here — see the `**Root:**` notes on T-F209, T-F236/T-F237/T-F251 and T-F204/T-F234/T-F238.

### T-F317 — `pakko` in the terminal for Store and winget users (P2, user-requested)

- **Deferred past 1.9.0 (2026-10-24):** the winget-pkgs PR #446296 was closed unmerged; a new one needs the user's CLA and Microsoft's review.
- **2026-10-31:** in the v1.10.0 wave (stream F, the user). #446296 was closed by us as superseded
  by #449503 (1.7.2), open, validated, CLA signed, waiting for a moderator.
- **2026-11-11 (v1.11.0 stream F, decided by the agent on the user's "your call"):** #449503 is
  still open and validated, untouched by a moderator since 2026-10-09. No second outward PR while
  it waits; at the v1.11.0 release (stream E) its manifest moves to 1.11.0 (the .NET 11 build), or,
  if it has merged by then, a version-update PR for 1.11.0 follows.
- [~] **Status:** done in v1.7.0 wave 8 (2026-10-03) except the outward steps. The first
  `microsoft/winget-pkgs` PR is open (user's go and identifier `PavloRybchenko.PakkoCLI`,
  2026-10-03; from `pakkoapp-oss`, manifest schema 1.12.0):
  https://github.com/microsoft/winget-pkgs/pull/446296 — the Microsoft CLA is for the user to sign
  through the bot's comment. Left: that PR merged and `winget install pakko-cli` checked from the
  community source, the headless-app check at the next Store
  upload (wave 9), an ARM64 device run of the packaged alias, and both `index.html` install lines
  (they describe the released v1.6.0, so they change with the v1.7.0 release and the merged winget
  PR, not before). **CHANGELOG v1.7.0:** a Store or
  MSIX install now gives the `pakko` command in any terminal; the CLI zip can be installed with
  winget (`winget install pakko-cli`).
  - **Part B evidence** (Deploy 1.6.0.9 x64, 2026-10-03): `where pakko` →
    `%LOCALAPPDATA%\Microsoft\WindowsApps\pakko.exe` from cmd, Windows PowerShell and pwsh 7;
    `pakko -v` → `pakko 0.0.0-dev+ce95850 (package PavloRybchenko.Pakko_1.6.0.9_x64__9hkd8feqeqbr4)`;
    the whole Subprocess layer (68 tests) green against the alias (`PAKKO_CLI_EXE`); by hand: `a`
    zip and `-ttar.gz`, `t`, `l` and `x` of a `.tar.gz`, `x` of a `.7z` (tar through the
    AppContainer sandbox from the package identity), `-si` and `-so` through cmd pipes, Ctrl+C in a
    real Windows Terminal during a 1.5 GB `a` → exit 255, "operation stopped by user", no partial
    archive or temp folder left. Size cost: four files, ~300 KB (shares the App's runtime).
    Found: MSIX write virtualization of a new top-level `%LOCALAPPDATA%`/`%APPDATA%` folder — T-F320.
  - **Part A evidence:** `scripts/New-WingetManifest.ps1` for v1.6.0 → `winget validate` OK →
    `winget install --manifest` → `pakko 1.6.0`, `a`/`t`/`l`/`x` OK → `winget uninstall`. The
    symlink mode failed (the .NET apphost looks for `pakko.dll` next to `WinGet\Links\pakko.exe`:
    "The application to execute does not exist"), so the manifest uses
    `ArchiveBinariesDependOnPath: true` (install folder on PATH; the symlink mode is not used).
    `winget uninstall` removed the folder but left its PATH entry (winget's behavior; documented).
- **Earlier status:** open. Requested by the user 2026-10-03; folds in T-F119's winget part. Today a
  Store install gives no `pakko` command, and the CLI zip from GitHub Releases needs a manual `PATH`
  edit (`docs/CLI.md`, Distribution).
- **Part A — winget (CLI zip).** A manifest in `microsoft/winget-pkgs` for the existing per-arch
  zips (`win-x64`, `win-arm64`): `InstallerType: zip`, `NestedInstallerType: portable`,
  `pakko.exe`, `PortableCommandAlias: pakko`, SHA256 from the release's `SHA256SUMS`. Id to be
  checked for availability (e.g. `PakkoApp.Pakko.CLI`); the GUI is already in winget through the
  `msstore` source (9P5MW010D8PR). First version with `wingetcreate new`, validated with
  `winget validate` and a real `winget install --manifest`; later versions from `build.yml` after
  each release (`wingetcreate update` or a pinned action, SHA-pinned per CLAUDE.md). Opening the PR
  to `microsoft/winget-pkgs` publishes under the project's name — only on the user's go. Risk: the
  binaries are not code-signed yet (T-F10); winget accepts that, but its antivirus check may delay a
  submission.
- **Part B — Store package alias.** `pakko.exe` inside the MSIX as its own `<Application>`
  (`EntryPoint="Windows.FullTrustApplication"`) with a `uap3:AppExecutionAlias` `pakko.exe`
  (corrected 2026-10-03: no `desktop4:Subsystem` — NanaZip's real manifest declares its console exe
  without it; the exe's own console PE subsystem attaches it to the terminal), as `Archiver.Shell.exe` is packaged today (`Content
  Include`, self-contained — check first whether it can use the package's own .NET instead of a
  second runtime copy, and measure the size cost). Check before the Store upload that a second hidden
  application does not trip the headless-app check again (T-F129's waiver). Verify inside the
  package identity: `x`/`t`/`l`/`a`, tar through the AppContainer sandbox, `-si`/`-so` staging,
  Ctrl+C, exit codes, from pwsh 7, Windows PowerShell and cmd.
- **Both installed:** a bare `pakko` runs whichever folder comes first in `PATH`
  (`%LOCALAPPDATA%\Microsoft\WindowsApps` vs winget's `Links`). Document it in `docs/CLI.md`; `pakko
  -v` shows which one ran.
- **Naming:** the winget package is named "Pakko CLI" with moniker `pakko-cli`, so `winget install
  pakko` keeps finding only the GUI (msstore) and never asks which one; the command is still `pakko`.
  Unverified until the package is listed: winget's name matching might still offer both — check
  `winget install pakko` once the PR is merged, and soften `docs/CLI.md` if it asks.
- **Docs:** `docs/CLI.md` Distribution (replace "not added to PATH"), `scripts/README.md` (the
  per-release winget step), `README.md` + both `index.html` install lines, DECISIONS entry.
- **Tests first:** a manifest check that the packaged `pakko.exe` has an alias and console subsystem
  (the compiled `AppxManifest.xml`, not the source file), and the CLI Subprocess layer run against the
  packaged exe where it can be.
- **Reported by:** the user, 2026-10-03.

### T-F329 — Localization process: glossary, one home for shared strings, counts, translator context (P2)

- [~] **Status:** done except the screenshots (Part 5), which wait for the next retake (not part of the v1.12.0 release, the user, 2026-11-23);
  the five "{0} bytes" messages were done 2026-10-06.
  T-F328 fixed about 600 translated values; nearly all came from four gaps around the loading
  mechanisms, not from the mechanisms themselves. The three mechanisms stay as they are (`.resw`
  for WinUI, `.resx` for Shell and `Archiver.Messages`, the compiled table in `Localization.cpp`).
  Decisions: `docs/DECISIONS.md`'s T-F329 entry.
- **Part 1 — glossary with a test:**
  - [x] `tests/Archiver.Messages.Tests/Glossary.tsv`: 10 concepts x 37 locales (extract, compress,
    archive, password, test, scan, hash, skip, entry, folder), each with the key that shows the
    word and the words T-F328 replaced
  - [x] `GlossaryTests` reads every source through `LocalizedSources` (App `.resw`, `CoreMessages`,
    the six Shell `.resx` families, `Localization.cpp`) and fails on a replaced word. Mutation-
    checked on one `.resw`, one `.resx` and the C++ table. Its first run found 8 leftovers in six
    locales (`LocalHeaderMismatch`, which T-F328 had skipped, and cs/sk `InsufficientDiskSpace`); fixed
- **Part 2 — shared strings:**
  - [x] kept the copies; `SharedStringTests` fails when one English string has two translations
    in one locale. About 40 groups, all already equal. Mutation-checked on all three kinds of source
- **Part 3 — counts before nouns:**
  - [x] English and locales: `OutcomeWillExtract`, `OutcomeWillArchive` (21 locales rewritten; the
    rest had the colon form or do not inflect after a number), the four `Title...Many` titles of
    the operation window (locales already had the colon form)
  - [x] translations only: `TarDuplicateCopiesNotExtracted` (27 locales) and `LocalHeaderMismatch`
    (30 locales) now put the count after the noun phrase
  - [x] the English of those two Core messages, which is `pakko.exe`'s output: changed on the
    user's word (2026-10-05), T-F323 closed
  - [x] `CountTemplateTests` for all English text; a line in `docs/CONVENTIONS.md`
  - [x] the five Core messages with "{0} bytes" (`EntryNameTooLong`,
    `NotEnoughSpaceToCompress`, `InsufficientDiskSpace`, `ZipBombDeclined`, `TarBombDeclined`),
    2026-10-06: in pl, hr, sr-Latn, sl, lt, lv and ro the size is written "{0} B", the unit those
    locales' size columns use (35 values, by script with the old value asserted;
    `CountTemplateTests.ByteCounts_UseTheUnitWhereTheNounInflects` failed for all seven first).
    Why these seven: the noun there changes with the number's last digits (pl "22 bajty", lt
    "21 baitas", ro "20 de octeți"). Left as they are: cs and sk (the genitive plural is right
    from 5 up, and these are sizes), bg (count form), uk ("байт" as a unit), et and fi
    (partitive), ar (the unit word is the usual form), and the locales where only "1" disagrees.
    English is unchanged, so `pakko.exe`'s output is too
  - Not changed: "up to {0} characters" and "longer than {0} characters": `{0}` is always 99, the
    `<comment>` now says so
- **Part 4 — context for whoever translates:**
  - [x] `<comment>` on 42 English strings (App, `OperationText`, `ScanMessages`) and on the two
    menu templates in `Localization.h`: where the string shows and what each `{n}` is
- **Part 5 — what the manifest showed in English only:**
  - [x] `Package.appxmanifest` takes the two file-type names and the app description from
    `ms-resource:` keys (`FileTypeZipName`, `FileTypeArchiveName`, `AppDescription`), translated
    in 37 locales; `AppResourceKeysTests` checks it and counts a manifest reference as a use
  - [x] bundle path (T-F139's failure class): dispatch run 37265510577 on `503eacd` built
    `build-store-msix` (x64, ARM64) and `bundle-store-msix` green; each `.msix` inside the Store
    bundle lists 37 languages, keeps the three `ms-resource:` references and has `resources.pri`
  - [ ] `docs/assets/store/02-main-window-light.png` and its dark and Ukrainian twins show the old
    English footer line ("Will compress 7 item(s) to the folder above"). One line differs, so
    the user decided (2026-10-05) not to retake them now; not a release gate. When they are next
    retaken: since T-F330 the English shots (`01`, `07`, `08` and the main window) need English
    first in the Windows language list, or Pakko's items come out in the listed language
- **Out of scope:** merging the three mechanisms; converting the two escaped fields of
  `Localization.cpp` to literal characters; the style points T-F328 left out.
- **Device check (2026-10-05, dev package 1.6.0.10, agent-driven):** the installed
  `AppxManifest.xml` keeps the three `ms-resource:` references and lists 37 languages; Explorer's
  Type column shows "Архів Pakko" for `.tar` (the display language is English, Ukrainian is first
  in the preferred-language list; the packaged App and the manifest strings follow that list, and
  at the time of this check the Shell helper still followed the display language, fixed since in
  T-F330); Test on three archives, Extract here on two, Compress, Scan on two and Hash on two files
  ran through the installed `Archiver.Shell.exe` with the new titles ("Testing archives: 3",
  "Scanning archives: 2", "SHA-256 (files: 2)") and a Core error line; the main window (fresh
  build time in the title) queued an archive, showed the footer line and extracted it. Not
  checked on device: a non-English display language, or any locale other than Ukrainian
  (T-F328's deferred look).
- **Acceptance:**
  - [x] the glossary test and the shared-string test are in the default `dotnet test` run and green
  - [x] no UI template has a count directly before the thing counted
  - [x] the same for the English Core text ("{0} bytes" stays in English, see Part 3)
  - [x] a file type registered by Pakko shows a localized name in Explorer
- **Reported by:** localization audit follow-up, 2026-10-05.

### T-F331 — Store listing text: errors in the published text, v1.7.0 features, a copy in the repo (P2)

- **Batch 12 (2026-11-23):** the public catalog (market SE, sv-SE) has the file's description and short description, but 9 of its 13 features (the four format lines are missing) and the older search terms; en-US and cs-CZ equal their files. Next, with a Store submission but not as part of the v1.12.0 release (the user, 2026-11-23): the user enters sv-SE's features and search terms by hand in Partner Center's form, which names a refused field (`docs/DECISIONS.md`, "Batch 12 (v1.12.0)")
- [~] **Status:** text done 2026-10-05 and imported into Partner Center submission 6 from the
  listing CSV the same day: 36 of 37 languages equal the files, the five missing languages were
  added. Swedish was refused with no reason given; the user imported it later, with the v1.7.1
  submission (the user's word, 2026-10-06; to be compared with the public catalog once that
  submission is live).
- **Found:** the published listing (read from the public Store catalog, equal to the user's
  export of 32 languages) had Arabic and Hebrew stored back to front, a sentence cut in the
  middle in nine languages (cs, da, el, lt, nb, pl, ro, sv, th), words that differ from the app's
  own in thirteen, a stray search term in Spanish, and no mention of anything added since v1.4.
  Five app languages (hr, sl, sr-Latn, ur, vi) have no listing. Full table:
  `docs/store-listing/README.md`.
- **Done:**
  - [x] `docs/store-listing/<locale>.txt` for all 37 locales: description, short description, 12
    features, 7 search terms, "What's new" for v1.7.0
  - [x] `StoreListingTests` (field limits, menu items named as the menu shows them, no word the
    glossary replaced); mutation-checked on all three
  - [x] imported from the exported listing CSV (a script fills the text rows from these files and
    leaves the image rows alone); hr, sl, sr-Latn, ur, vi added as new columns, with the English
    screenshots
  - [x] sv-SE: imported by the user with the v1.7.1 submission (the user's word, 2026-10-06). Before that: refused a second time (third CSV, export of 2026-10-05), the whole language, even
    the copyright line, so the full stop in the search term "tar.gz" was not the cause. The fourth
    CSV gives sv-se only the description, short description, "What's new" and copyright line and
    leaves its features and search terms as published: the next export shows which half is
    refused. Partner Center's own form names the field if the text is entered there by hand
  - [x] screenshot captions (`docs/assets/store/CAPTIONS.md`): not added, see T-F332
- [x] `README.md`, `README.uk.md`, `SECURITY.md` and `docs/SPEC.md` said that Explorer does not
  propagate the Mark-of-the-Web. A test on this machine (Windows 11 build 26300, Explorer's ZIP
  folder) showed that it does for ZIP; corrected with the user's permission, 2026-10-05. To be settled with the feature-text refresh before
  the release commit.
- **Reported by:** user, 2026-10-05.

## Performance wave (T-F346–T-F359)

Opened 2026-10-06 from a measured study of start-up and resource use (installed dev 1.7.1.1 x64,
warm starts, 12 cores, Defender on; EventPipe profiles, A/B through environment variables, 7za on
the same data). Baseline: App process start to visible window ~600 ms (CPU ~1000 ms, 138 MB
working set, 60 MB private, 38 threads); Explorer "Open" ~860 ms; Explorer "Extract here" of 200
small files: files written at ~550 ms, Shell exits at ~780 ms. Runtime switches (TieredPGO,
gcConcurrent, gen0size, ConserveMemory) change neither time nor memory and are not tasks. Rule
for every task here: behaviour does not change, only when the work happens; the numbers above are
re-measured with T-F346's script before and after.

### T-F359 — The parallel ZIP writer on a disk with a seek penalty: large files take turns (P2)

- **Deferred past 1.9.0 (2026-10-24):** no spinning disk to measure on; the code is on `main` and acts only where a disk reports a seek penalty.
- [~] **Status:** code done 2026-10-06, **not measured** - the dev machine has no spinning disk.
  When the destination or a source is on a disk that reports a seek penalty
  (`DiskSeekPenalty.IsKnownPresent`), `ParallelSingleArchiveWriter` compresses the files that go
  through a chunk file (over 1 MiB) one at a time (`CompressionSettings.OneLargeFileAtATime`);
  files compressed in memory stay parallel. Applies wherever that writer runs (more than 64
  files, a password, Fastest; both archive modes). The archive's bytes are the same on any disk.
  A share or a disk that does not answer changes nothing - only an explicit "has a penalty" does.
  The disk is asked once per folder the sources sit in, not once per path (T-F352's own
  question still asks per source: it is reached only with 64 files or fewer). Not covered:
  `SeparateArchives` still writes several archives side by side on such a disk, as before. Tests
  first (`ZipArchiveServiceWriterChoiceTests`, `ParallelSingleArchiveWriterTests.OneAtATime_*`,
  `DiskSeekPenaltyTests`); eight mutants, all caught. Stays `[~]` until measured on a spinning
  disk (before/after on a few large files beside many small ones).
- **Reported by:** the user's decision, 2026-10-06.

### T-F595 - Stored entries and chunk files go into the archive 80 KB at a time, one after another (P2, user, 2026-12-12)

- [x] **Status:** done 2026-12-14 (small files on a spinning disk: below, not measured, no such disk here);
  decisions in `docs/DECISIONS.md`'s T-F595 entry. Seen on the user's run of 2026-12-12: Explorer's default ZIP of
  `E:\Disk D` (409 GB, ~84,000 files, mostly photos and video) into a file on the same USB 3 SSD
  went at 14-21 MB/s, ETA 5-8 h, with 1.35 of 12 cores busy and no thread at 100 %.
  - The disk was not the limit: an unbuffered read on the same disk during the run gave 307 MB/s in
    1 MiB blocks and 123 MB/s in 64 KB blocks.
  - The process counters: ~190 reads and ~190 writes a second, 76 KB each on average. Since T-F592
    such files are Stored, and `ZipEntryWriter.WriteStoredEntryFromSourceAsync` copies them on the
    one merge thread with an 81,920-byte buffer (`CopyBufferSize`), read then write, never both at
    once. At ~2.5 ms an operation on USB that caps the run near 15 MB/s. Chunk files
    (`WriteTempFileResultAsync`) take the same loop, so this predates T-F592; it now carries the
    whole run.
- [x] Copy in fixed blocks of 4 MiB (the user: bigger within reason, nothing dynamic), read then
  write (both the Stored-from-source copy and the chunk-file merge). The archive's bytes stay the
  same. A first version also read the next block during the write; measured no faster, removed.
- [x] Measured 2026-12-13 against 6293bafc, CLI builds side by side, archive into an uncompressed
  folder on the same disk: photos and video 24.4 to 13.7 s on the USB SSD, 7.7 to 7.2 s on NVMe;
  Books (Optimal) 119 to 100 s; every archive byte-identical (`docs/DECISIONS.md`, T-F595).
- [x] Tests first (`ZipEntryWriterBlockCopyTests`): the copy is byte-identical for sizes around the
  block (1, block-1, block, block+1, several blocks); no read starts while a block is written; a
  grown file still fails; a cancel stops between blocks; progress adds up; the buffer is allocated
  once.
- [x] On a spinning disk, small files (up to 1 MiB) are still read by several workers at once
  (T-F359 serializes only files that go through a chunk file). The user, 2026-12-12: several threads
  must not load a spinning disk. Read them one at a time there, compress side by side. Done
  2026-12-14: where T-F359's gate is on, the producer reads each small file under it and a worker
  compresses it from memory (`SmallFileOneReaderTests`, seen red). Not measured: this machine has no
  spinning disk (`docs/DECISIONS.md`, "T-F595 - small files on a disk with a seek penalty").
- **2026-12-13, the user's second run (build 1.13.1.5), cancelled after ~9 GB:** ~27 MB/s on the bar
  against 14-21 before; copies went in 2.5-4 MB operations, reads and writes side by side. But the
  disk-level counters (`typeperf`, `PhysicalDisk(2 E:)`) showed E: idle 55-90 % of the time, queue
  0.1-0.6: the disk was not the limit either. The larger causes are T-F596 and T-F597.

### T-F596 - work files in an NTFS-compressed folder are compressed again by Windows (P1, user, 2026-12-13)

- [x] **Status:** done 2026-12-13. Device check 2026-12-13, dev package 1.13.1.6: an archive made by
  the installed Shell in an NTFS-compressed folder on E: has no Compressed attribute (CLI-085 passed
  on the CLI too). The root of
  the user's E: has the NTFS "Compressed" attribute, so the work root (`WorkRoot`, `.pakko-w-...`)
  and every chunk file and the archive written in it inherited it, and the kernel compressed with
  LZNT1 whatever was written there. Measured 2026-12-13, one 208 MB PDF read from the cache,
  `pakko a -mx=1`, Pakko 1.13.1.5, archive on E:, two runs each, alternated: into an uncompressed
  folder 10.1 and 9.7 s (2.1 s kernel), into a compressed one 25.9 and 26.7 s (17.2 and 17.5 s
  kernel). Source on E: and archive on NVMe D: 7.1 s, so only the write side costs. LZNT1 saved
  2.4 MB on 6 GB of finished ZIP archives (0.04 %).
- [x] The user, 2026-12-13: the archive itself is always written without NTFS compression, whatever
  the format. The work root of a creation (`ArchiveTempFile.WorkRootFor` -> `WorkRoot.ForArchiveNear`)
  turns the attribute off on itself (`NtfsCompression.TurnOffFor`, `FSCTL_SET_COMPRESSION`,
  best-effort: a folder without the attribute is not touched, a volume without it changes nothing),
  so the archive, the chunk folder, the 7z writer's folder, the exclusion list and PAR2's files made
  in it are not compressed; the rename keeps that.
- [x] Extraction's roots (`WorkRoot.Near`: staging, quarantine, `-si`) are untouched: extracted files
  keep the destination folder's compression, as the user chose.
- [x] Tests first (`NtfsCompressionTests`, four seen red): the archive root's file and folder in a
  compressed folder are not compressed; a ZIP through `ZipArchive` and through the parallel writer and
  a tar.gz written into one are not; an extraction root and an extracted file keep it; a plain folder
  changes nothing. Smoke CLI-085 (FAIL on 6293bafc's CLI, OK on this one).
- [x] Measured: 2.1 GB of photos and video, `-mx=1`, into a compressed folder on E:: 80.6 s before,
  13.3 s after (median of runs 2-3), the same bytes.
- [x] The ZIP chunk folder was still made by `ParallelSingleArchiveWriter` itself: gone with the
  chunk-file path (T-F602, 2026-12-14), nothing is made beside the temporary archive now.

### T-F597 - the ZIP writer keeps 2-3 of 12 cores busy on large files; 7-Zip keeps 6 (P1, user, 2026-12-13)

- [x] **Status:** done 2026-12-13, device-checked. A file over 1 MiB that Deflate is to
  compress (no password) is read once, in order, in 4 MiB chunks, each deflated on a worker and
  appended by the merge; no chunk file (`docs/DECISIONS.md`, "T-F597"). Books on E:, median of runs
  2-3: Optimal 111 s to 45 s, Fastest 55.5 s to 24 s; `7za -mx=5` 71 s at the same size (3,609 MB
  against 3,611). One 300 MB text file: 11.6 s to 1.5 s (Optimal), 24 s to 3.2 s (SmallestSize),
  +0.1 % in size. Photos on NVMe: 7.7 s to 6.9 s. `7za t` passes on each. Smoke CLI-086.
- [x] Device check 2026-12-13, dev package 1.13.1.6: the installed `Archiver.Shell.exe --archive`
  (Explorer's verb, launched directly) of 23 books, 2.3 GB, at the default level into an
  NTFS-compressed folder on E:: 26.8 s, 7.1 cores busy on average (2.87 before), 8.9 at most;
  `7za t` clean; no `.pakko-` folder left. The progress window was not seen (the screen was locked).
- [x] **Before (2026-12-13):** Books (3.9 GB, 113 files over 1 MB, Optimal), archive in an uncompressed
  folder on E:, measured 2026-12-13: Pakko 113 s, 3.53 GB, 2.87 cores on average; 7-Zip's command
  line (`7za a -tzip -mx=5`, the vendored copy) 79 s, 3.52 GB, 6.3 cores. Fastest: Pakko 60 s,
  3.68 GB, 2.0 cores; `7za -mx=1` 63 s, 3.53 GB, 5.2 cores (not equal size: compare at equal size).
  Find where the workers wait before changing anything: a large file at the head of the ordered
  window (`WindowCapacity` = cores, the channel and `computeGate`) holds the finished entries behind
  it; a 208 MB PDF takes ~7 s alone at Fastest on one thread.
- [x] **Measured 2026-12-13** (a scratch build tracing each entry: queued, started, done, merged;
  Books, Optimal, 112 s): the producer waited 101 s on a full window and the merge 92 s on the head
  entry; one or two files compressed at once for 46 % of the run, all twelve for 10 %. The longest
  head waits were the large PDFs and DjVu files, 10-18 s each on one thread. A model fed the measured
  times reproduces the run (window 12: 113 s); a window of 48 items gives 78 s, a window bounded by
  source bytes needs 1-2 GiB pending for 45-60 s; large files deflated in 4 MiB chunks across the
  workers, window unchanged, give about 37-45 s. Chunks cost nothing measurable in size: +0.00 % on
  PDF and DjVu, +0.07 % on 11 MiB of text at level 6 (+0.00 % with the previous 32 KiB as a
  dictionary). Next: a plan for chunked deflate of large files (the advisor at both ends). Candidates, decided by that measurement: a window counted in bytes as
  well as entries; compressing one large file in parallel in fixed chunks (as tar.gz does since
  T-F579: deflate blocks with a full flush at fixed offsets, CRC combined), so the bytes never depend
  on the machine.
- [x] Compared with 7-Zip's command line at the same level and at equal size, on NVMe and on the USB
  disk, before and after (above). No slowdown on many small files: the perf suite's
  `Archive/ManySmallFiles` passes unchanged (small files take the in-memory path as before).

### T-F598 - a Stored file is read twice: once for its CRC, once to copy it (P2, 2026-12-13)

- [x] **Status:** done 2026-12-13 (`docs/DECISIONS.md`, "T-F598"): a stored file over 1 MiB goes
  through T-F597's chunks, read once; 40 GiB with the cache cold 290-299 s to 129-230 s (`7za` 147 s),
  photos `-mx=5` 4.1 to 2.5 s, the same bytes. Since T-F357 a worker read a Stored file for its CRC
  (the local header carries the CRC before the data), and the merge reads it again to copy it.
  The process counters show reads at ~2x writes on such files. On the user's machine (30 GB RAM)
  the second read is mostly served from the cache. On a file larger than the cache, or under memory
  pressure, it reaches the disk again.
- [x] Measure with the cache cold (a file larger than free memory) whether the second read costs.
  Only if it does: compute the CRC while copying and write it into the local header afterwards (the
  archive is a seekable file, as `ZipArchive` itself does), same bytes as now, a file that changed
  still fails.

### T-F599 - a compressible file over 1 MiB crosses the disk four times (P3, 2026-12-13)

- [x] **Status:** done 2026-12-14 (`docs/DECISIONS.md`, "T-F599"): an encrypted file over 1 MiB
  goes through T-F597's chunks, encrypted by the merge as one AE-2 stream; 2 GiB of text at
  `-mx=5 -p` from 119 s to 13.0 s with the keystream vectorized (unencrypted 12.2 s, `7za -mem=AES256` 313-320 s). **Was:** Read, deflated into a chunk file, the chunk file
  read back, written into the archive. T-F597 removed it for every unencrypted entry (chunks deflated
  in memory, appended in order); an encrypted entry still takes the chunk file, where its AES salt
  and authentication code are made. Option: encrypt each deflated chunk in the merge as it is
  appended (one AES-CTR stream and HMAC across the entry).

### T-F600 - the .NET tar, tar.gz, tar.zst and .gz writer gets the same copy rules as ZIP (P2, user, 2026-12-13)

- [x] **Status:** done 2026-12-13 (`docs/DECISIONS.md`, "T-F600"): a gzip chunk that does not
  compress is written at level 0 by T-F592's rule (photos tar.gz 11.6 s to 4.6 s, +0.26 %), a
  Zstandard one at level 1 (random bytes at level 19: 38 s to 0.31 s for 512 MiB); one block-copy
  loop, `PausableCopy.CopyBlocksAsync`; smoke CLI-088. The cost an entry is left to T-F602. Block size and read ahead were not
  the cause. The user: whatever Pakko compresses through .NET gets the same optimizations.
  `DotNetTarWriter` reads each file through `FixedLengthSource` in 1 MiB chunks, serially, into a
  `FileStream` with a 64 KiB buffer; tar.gz and tar.zst then compress 4/16 MiB chunks in parallel
  (`ChunkedCompressionStream`). Compared with T-F595: no 4 MiB blocks, no read ahead.
- [x] One owner of "copy existing bytes into the archive" (block size, read ahead only where every
  disk answers no seek penalty, never past the length, the pause between blocks) used by both
  writers, not two loops with different rules.
- [x] Measured on the same folders as T-F597 for tar, tar.gz and tar.zst, before and after, against
  7-Zip's command line where it writes the format (`-ttar`, `-tgzip` of a tar) at the same level.
  The bytes stay the same for any thread count.
- [x] **Measured before (2026-12-13,** `pakko` 1.13.1 + T-F597; medians of runs 2-n, archive beside
  its source): the stated cause is not it. Block size and read ahead do not matter for tar: 4 MiB
  source chunks in place of 1 MiB gave nothing (photos on NVMe, min 3.82 s against 3.35 s); Books
  (3.9 GB, E:, a SATA SSD on USB) tar 31.3 s, `7za -ttar` 32.3 s; one 300 MB file 0.45 s each; one 2.1 GB file 4.9
  s against 4.6 s (noise: all three tools had 8-15 s runs from the NVMe write cache). Photos (2.1 GB,
  273 files, NVMe): tar min 3.35 s, `7za` 3.04 s.
  - **tar.gz on bytes that do not compress:** photos 12.7 s at `-mx=1`, 16.1 s at `-mx=5`, 2,133 MB
    (157 CPU-seconds to save 0.3 %); the ZIP of them 6.9 s (T-F592 stores them). `7za a -ttar -so |
    7za a -tgzip -si`: 116 s at `-mx=1`, 140 s at `-mx=5` (one thread), 2,133 MB. Books tar.gz 45 s
    (`7za` 416 s); one 300 MB text file 1.4 s (`7za` 86.8 s).
  - **Per entry:** 3,000 files of 64 KiB, output to a file, repeated: tar 0.64 s, `pakko a -mx=0` ZIP
    0.43 s, `7za -ttar` 0.41 s: about 0.07 ms an entry in the tar writer itself (a first run, 1.09 s,
    came right after 2 GB archives were written).
  - tar.zst of the photos: 9.3 s, written by the archive helper here, not .NET (T-F579); `7za` writes
    no zstd.
- [x] **Plan from the numbers:** (1) a gzip chunk that does not compress is written at zlib level 0
  (stored blocks, still one gzip member), decided by T-F592's rule on the chunk's own bytes
  (`ZipStorePredictor`, one owner of the 49/50 rule), so the bytes stay the same for any window;
  (2) find the tar writer's cost an entry; (3) the one owner of the copy loop above, as structure
  (A/B shows no slowdown). (2) is not found: moved to T-F602.

### T-F601 - "~315:21 remaining" reads as 315 hours (P3, user, 2026-12-13)

- [~] **Status:** done, awaiting the device check. `ProgressText` (Shell and App.Core) wrote minutes
  and seconds, so a 5-hour ETA showed `315:21`, and the App's result line "Compressed in 18921 s".
- [x] The user chose (2026-12-13), after a designer's review: rounded, no live elapsed time. One
  owner, `Core/Services/RoughDuration` (`Estimate`: 5-second steps under a minute, then minutes,
  then hours and minutes; `Elapsed`: whole seconds under a minute, at least 1), written in each
  window's `DurationWords`: "~5 h 15 min remaining", "Compressed in 1 h 2 min". The Shell window,
  the App's footer and its result line call it.
- [x] 37 locales, App and Shell alike: four `Duration*` keys, `RemainingMinutes` renamed
  `RemainingTime`, `RemainingSeconds` removed, the result lines take the duration in place of
  "{0} s". Tests first (both `ProgressTextTests`, `OutcomeAndEncryptionSummaryTests`, seen red),
  `RoughDurationTests`. `CliTimeStats` (`-bt`) is 7-Zip's own format and stays.
- [ ] On the device: the operation window and the App's footer on a long run, in uk and en. uk seen
  2026-12-15 (1.13.1.9): "Залишилось ~10 с", "~5 с", "Стиснуто за 28 с", the window's "Залишилось ~10 с";
  en left. Seen there, older than this task: on a run of photos then one text file the estimate read
  "~5 с" for 14 s and then went blank while 7 s were left, as the speed fell from 390 to 100 MB/s (the
  estimate follows the run's average rate).

### T-F610 - Test of a tar.gz decompresses it three times; Pakko's own tar.gz always the slow way (P2, agent, 2026-12-16)

- [ ] **Status:** open.
- **Seen** (1.13.1.9, 3.4 GB tar.gz of photos and text, D: to D:): `pakko t` 121-129 s, `pakko l`
  52 s, `pakko x` 57 s; .NET's `GZipStream` alone reads it in 16.5 s, `TarReader` over it with every
  entry's data in 22 s. `main` (c5bf7188) takes 142 s, so nothing in the T-F602 wave caused it. The
  App's bar shows where the time goes: 0-42 s the open's first pass (`DotNetTarReader.First`, the
  whole stream decompressed for the headers and the gzip CRC) and `CatalogAsync`'s own walk (Test
  opens without `keepCatalog`); 42-68 s the content pass; 68-116 s
  `BareGzip.EveryTrailerHolds`. That check reads 8 bytes only for a one-member gzip, "what every
  writer makes", but `ChunkedCompressionStream` (T-F579) writes a member per chunk, so the last
  trailer holds only the last chunk (ISIZE 484,864 here) and every Test of Pakko's own tar.gz falls
  to `Inflate`, one more single-threaded pass.
- **Cost:** T-F603's test before the commit of a tar.gz costs about 5 times a plain read, not the
  +80 % measured for ZIP.
- **Direction:** Test in one pass: headers, data, every member's CRC and trailer checked as the
  stream is read (`Inflate`'s member walk is the place that sees each trailer); the digest that every
  later pass must match is not needed when there is no later pass. List and extract: the catalog kept
  from the first pass. Measured against .NET's own read (22 s), with the bar moving through every pass
  that is left (T-F590).
- **Reported by:** the agent, 2026-12-16, T-F590's device check.

### T-F611 - A listing that ends during a Test sets "Ready" over it (P3, agent, 2026-12-16)

- [ ] **Status:** open.
- **Seen** (1.13.1.9): the App opens a 3.4 GB tar.gz; its listing takes about 43 s with
  "Завершення..." and an indeterminate bar, and Test can be started meanwhile (`CanTestBrowsedArchive`
  asks only `IsBusy`, which the listing does not set). When the listing ends,
  `ListArchiveWithProgressAsync`'s `finally` sets `StatusReady` and turns the indeterminate bar off,
  so the footer read "Готово" from 43 s to 118 s while the Test ran with Cancel on. Extract all, Scan
  and Repair have the same gate. Nothing is lost; the run looks finished when it is not, and two passes
  read the archive at once.
- **Direction:** one owner for "an operation may start in the browser": no operation starts while
  `BrowseWork.InFlight` (as Close archive already waits), or the listing leaves the status alone
  while a run owns it; a test in `Archiver.App.Core` for the rule.
- **Reported by:** the agent, 2026-12-16, T-F590's device check.

### T-F609 - Test of a ZIP on every core: T-F603's test is as slow as one core inflates (P2, user, 2026-12-15)

- [~] **Status:** done in code 2026-12-15 (`docs/DECISIONS.md`, "T-F609"): where the disk has no seek
  penalty, the Test's walk decides each entry and readers with catalogs of their own read the entries
  on every core, in runs within one catalog batch; the errors and their order unchanged. Books as one
  ZIP (3,387 entries, 4.2 GB) 13.5-14 s to 4 s, `a -stest` of it 37.5 s to 27.3 s (about 25 s
  without the test); 120,000 small entries no slower; one large entry the same. Left: the time under Native AOT on the deployed build (step 6). The first measurements below
  came from another Books archive; the DECISIONS entry names the one measured.
- Opened as: in this release (the user, 2026-12-15: in the wave). T-F603's test before the
  commit, like `pakko t`, inflates a ZIP's entries one after another: Books (2.25 GB ZIP) 18 s on one
  core (about 125 MB/s) against 22.9 s to write it on all cores; a 100 GB archive would take over 13
  minutes to test, though the disk reads faster. ZIP entries are independent, so they can be inflated
  and checked against their CRCs on every core, the run then bound by the disk (a fresh archive is
  often still in the cache). One entry stays on one core: a deflate stream is inflated from its start
  (7-Zip and Info-ZIP do the same), so a 40 GB archive of one file gains nothing; Books (23 files of
  64-208 MB, 2.3 GB) should.
- [x] Measure `pakko t` and `a -stest` on Books before and after; a disk with a seek penalty: none
  here, the one-reader rule is held by a test (T-F595's rule); the outcome, errors and their order
  stay as they were (tests), and memory follows the readers' batches, not the entry count.
- [ ] The user (2026-12-15) keeps T-F603's outcome: an archive that fails its test is not kept, as
  Info-ZIP's `zip -T` does, even after a long run.
- [x] Decided: `a -mmt=1 -stest` limits the writing to one thread, and its test still reads on every
  core. `-mmt` is a compression switch, `a` only (T-F411), and the Test contract
  (`ExtractionRouter.TestAsync`, every engine) has no thread count; adding one is bigger than this task.

### T-F608 - create a single `.zst` file, as a single `.gz` is (P2, user, 2026-12-14)

- [~] **Status:** done 2026-12-14 but for the smoke run on the deployed build (`docs/DECISIONS.md`,
  "T-F608"). In this release (the user, 2026-12-14: "add creation, by analogy with the
  other .NET ones, like ZIP"). A single `.zst` is read (T-F579) but `pakko a n.zst` is refused (exit
  7, as `7za` refuses it; CLI-087). Write it through .NET, as `BareGzipEngine` writes a single `.gz`:
  `ChunkedCompressionStream`'s Zstandard frames on every core, the work root and the commit of every
  other writer, the store rule of T-F600 (level 1 for a frame that does not compress), the levels of
  tar.zst (`ChunkChoice`, Optimal 3 since T-F605). One file only; a folder or several files refused
  as a `.gz` of them is (exit 2).
- [x] Every front end that offers a single `.gz`: `-t` spelling and the name rule (T-F604). The App's
  list and the Explorer menu offer no single-file format (T-F413), so neither offers `.zst`; Group
  Policy's name is `zstd`, as tar.zst's; no new text, so no locale changes.
- [x] Tests: an empty file, 40 MiB across three frames (one random) byte-identical over two runs and
  extracted by Pakko's own reader, a folder and two files refused, cancel rows, the CLI's type and
  name rules. A read failure goes through the writer's shared source path (`DotNetTarWriter`), no
  zstd row of its own. `7za t` reads one (by hand). Docs: README format table, CLI.md, SMOKE
  (CLI-087's `n.zst` becomes a success row), DIAGRAMS 10c. PakkoW10 (2026-12-15, bsdtar 3.5.2, the
  published CLI): `a n.zst` and `t n.zst` exit 0, as do `a -ttzst` and `t` of it.

### T-F607 - PAR2 reads the archive twice (P3, from T-F602, 2026-12-14)

- [~] **Status:** done in code 2026-12-14 (`docs/DECISIONS.md`, "T-F607"): the hash pass on three
  threads, the combine reads ahead, an AVX2 kernel; 40 GB PAR2 phase ~900 s -> 503-550 s, the `.par2` bytes
  unchanged. Under Native AOT on the deployed build (1.13.1.8, 2026-12-15, the same 40 GB `-mx0 -rr5`
  run on E:): about 1,007 s in all against 1,267 s before, by the files' times (the run's exit code
  was lost with the session; the `.par2` files were whole); the hash pass ended near 600 s at ~2.4
  cores, 175-230 MB/s. Left: the combine's strided reads
  through the cache (~150 MB/s against 370 MB/s unbuffered on E:, DECISIONS) - its own measurement; on ARM64 the 128-bit kernel
  is unchanged (no AVX2 there), two NEON blocks a step left until an ARM64 machine can measure it. Was: open. `Par2FileHasher.Hash`, then `Par2SliceCombiner.Combine`, each read the whole
  archive, and each recovery packet is read back for its MD5. **Measured 2026-12-14** (40 GB, `-mx0
  -rr5`, USB SSD E:, quiet machine; an earlier 3,883 s ran beside a test run and is void): run 1,267 s,
  the archive 370 s at ~110-167 MB/s; the hash pass ~420 s on one core at 100 MB/s, the same rate as
  from the cache (97 MB/s on 4 GB), so CPU-bound, not the disk; the combine ~470 s at ~95 MB/s on ~7
  cores (about 13.5 MB/s a core both off and on the cache: reads do not overlap the compute). Levers:
  the hash pass's slice MD5/CRC on every core with the file MD5 on its own; reading the next batch
  while one is computed; a Vector256 kernel (par2cmdline-turbo 1.4 s against Pakko's 4.3 s on 512 MiB). When a slice fits one range (16 MiB),
  `Combine` reads the slices in file order and could take the hashes in the same pass. Measure on a
  file larger than the cache first; a gain only off the cache is still one.

### T-F606 - `pakko a -so` writes the archive whole into %TEMP% before stdout (P2, user, 2026-12-14)

- [~] **Status:** written 2026-12-14 (`docs/DECISIONS.md`, "T-F606"): ZIP, tar, tar.gz and tar.zst by .NET
  go straight to stdout; a bare .gz/.zst and what the helper or tar.exe writes stay staged (the
  AppContainer boundary or T-F579 would have to change: the user's call). PakkoW10 (2026-12-15,
  bsdtar 3.5.2): `a -so` of tar, tar.gz, tar.zst and ZIP through cmd, each tested by `pakko t` (the tar
  with its structure-only warning) and, but tar.zst, extracted by tar.exe byte for byte. Left: the
  SMOKE row on the device. Was: open, in this release (the user, 2026-12-14: the wave's stage 2). The user: write nothing on another disk and
  nothing whole in memory; stream what can be streamed. Now `a -so` stages the whole archive in
  `%TEMP%\Archiver.CLI.Stdout` (`CliStreamStaging.StdoutRoot`, `Program.cs`), usually C:, then copies
  it to stdout: the room of the whole archive on the system drive, and the bytes written twice.
  T-F528 left it there because stdout has no folder beside it.
- [ ] tar, tar.gz, tar.zst and a bare .gz written by .NET: `DotNetTarWriter` already writes in order
  with a bounded window; write straight into stdout, no staging. Decide what a failure mid-stream
  leaves (the reader sees a cut stream; the exit code says so). Where the helper or tar.exe writes the
  format, check whether its output can be the pipe.
- [ ] ZIP: a streamed ZIP needs no seek if each entry's CRC and sizes follow its data (general purpose
  bit 3, a data descriptor). Fetch and quote how 7-Zip's `a -so` and Info-ZIP's `zip -` do it before
  choosing (CLAUDE.md research rule). The store probe (T-F592) still decides Stored or Deflate before the
  data, from the source's samples, so an incompressible file is stored from its start in a stream too.
  Only T-F299's rare case (samples that compress, a file that does not) cannot be rewritten as Stored
  there; instead a chunk Deflate did not shrink can be written as a stored block inside the deflate
  stream (about 5 bytes per 64 KiB), which also helps the seekable path. Also: Zip64 decided before the
  data (as T-F597 does), readers that refuse descriptors.
- [ ] Tests: the four categories, a stdout that closes early, memory bounded by the window on a file
  larger than it; `docs/CLI.md`, `docs/SMOKE.md`.

### T-F605 - tar.zst of 2 GiB of text in 42 s, ZIP in 12 s: the level, not the threads (P3, 2026-12-14)

- [x] **Status:** done. Optimal is zstd 3 in both writers (the user, 2026-12-14). The final build
  (1.13.1.8, Native AOT, 2026-12-15, the same 2 GiB text, D: to D:): `a -ttzst -mx=3` 17.2-19.4 s for
  875 MB, `a -mx=5` ZIP 14.5-16.4 s for 1.2 GB; was 42-44 s at zstd 9. Measured 2026-12-14 (`docs/DECISIONS.md`, "T-F605"): the helper and tar.exe both
  get `zstd:threads=12` and keep about ten logical cores busy; .NET's zstd on 12 threads is as fast
  at the same level (44 against 47 MiB/s). Optimal maps to zstd 9, which on this text packs no
  smaller than 6 at 1.75 times the time; at ZIP's size (level 1) tar.zst takes about 4.5 s. No
  defect found.
- [x] The user's choice (2026-12-14): Optimal is zstd's own default, 3
  (`TarSandboxedService.ZstdOptimalLevel`, both writers); tests first (`ChunkWindowAndLevelTests`,
  `SingleFileStreamCreationTests`, seen red).
- [ ] `pakko a -ttar.zst -mx=5` of the 2 GiB text on the wave's final build, helper beside it: about
  14 s expected (150 MiB/s on 12 threads at level 3).

### T-F604 - `pakko a` without `-t` takes the type from the archive name, as 7-Zip does (P2, user, 2026-12-13)

- [x] **Status:** done 2026-12-13 (`docs/DECISIONS.md`, "T-F604"); the user left the choice to the
  agent. With no `-t` the name gives the type; a format Pakko only reads is exit 7; smoke CLI-087. The user (2026-12-13), after a bench
  script failed on it: `pakko` should be as close to `7za` as it can be. Found running both on a folder of two files and on one file, no `-t`
  (vendored `7za` against `pakko` 1.13.1 + T-F597):

  | Name | `7za a <name> <src>` | `pakko a <name> <src>` |
  |---|---|---|
  | `o.tar` | tar | exit 7, "add -ttar" |
  | `o.7z` | 7z | exit 7, "add -t7z" |
  | `o.tar.gz`, `o.tgz` | exit 2, "The parameter is incorrect" | exit 7, "add -ttar.gz" |
  | `o.gz`, a folder | exit 2, "The parameter is incorrect" | exit 0, **a ZIP named `o.gz`** |
  | `o.gz`, one file | gzip | exit 0, **a ZIP named `o.gz`** |
  | `o.zst`, `o.lzma`, `o.cab` | exit 2, "Not implemented" | exit 0, **a ZIP under that name** |
  | `o.rar`, `o.iso`, `o.lz`, `o.Z` | 7z (its default) | exit 0, a ZIP under that name |
  | `o.xyz` | 7z | ZIP (Declined in `docs/CLI.md`: ZIP is Pakko's default) |

- [x] The ZIP named `.gz` is T-F294's defect again (a file whose name says one format and whose
  bytes are another): `CliCommandValidator.TypeAgainstName` checks a single-file extension (`.gz`,
  `.bz2`, `.xz`, `.zst`) only when `-t` already names a single-file format. Fix it whatever is
  decided below; tests first in `Archiver.CLI.Tests`.
- [x] Decided (yes, as recommended), against T-F296's rule (user decision 2026-10-03: a name whose extension is a type
  Pakko writes must agree with `-t`): with no `-t`, take the type from the name for every type Pakko
  writes (`.tar`, `.7z`, `.zip`, `.gz` of one file, and `.tar.gz`/`.tgz`, `.tar.zst`, where `7za`
  fails but the name leaves no doubt). Recommended: yes; exit 7 stays for a contradiction between
  `-t` and the name, and for `.gz` of a folder (7-Zip refuses it too). `docs/CLI.md` (the `a` name
  rule, the 7-Zip comparison table), `--help`, smoke rows.

### T-F603 - verify an archive's bytes as it is created, an option of advanced creation (P3, user, 2026-12-13)

- [x] **Status:** done 2026-12-14 (`docs/DECISIONS.md`, "T-F603"); on-device rows CLI-092, APP-044,
  POL-012 run at the wave's close. PakkoW10 (2026-12-15, bsdtar 3.5.2): CLI-092's ZIP, AES ZIP, tar.gz
  and tar.zst kept and `7za t` passes, the tar warns (exit 1) and is kept, `-so` staged and tested; 7z
  is refused there as without `-stest` (tar.exe 3.5.2 writes no LZMA2, T-F342). CLI-093 passes too.
  APP-044 on the device (2026-12-15, 2 GiB of text as ZIP): the note shows, the footer reads
  "Testing..." after the writing (10 s writing, 22 s test), the archive is kept. It found Pause gone for
  the whole test: `ArchiveTestRun`'s relay rebuilt the test's reports without their `CanPause`, so the
  App and Explorer's window hid Pause though ZIP's and .NET tar's tests await the gate. Fixed: the relay
  carries it, and a change of it is sent at the same percent (`ArchiveTestRunTests`,
  `TestArchive_WithAPauseGate_TheTestOffersPause`, both seen red). The user (2026-12-13), asking what guards T-F597's chunked deflate:
  a failed read or a failed worker is caught (the entry is cut out, or the run fails and nothing is
  committed), but the deflated bytes are not inflated again to check them against the CRC taken from
  the source; a reader does that on extraction or Test. Wanted later, "when the need comes": an
  option in advanced creation (App's dialog, the CLI's switch, Group Policy if it fits) that checks
  each entry after it is written, and its cost measured (one more pass over the compressed bytes).
- [x] Decided 2026-12-14: Test the finished archive before the commit (`ArchiveTempFile.CommitAsync`),
  every format, not only ZIP's deflate; Books (2.25 GB ZIP) 22.9 s to write, +18 s to test; a check on
  the workers would cover only ZIP's deflated data. App: "Test the archive before keeping it"; CLI:
  `-stest` (7-Zip has none); policy `TestCreatedArchives`; `a -so` with a test is staged, tested, sent.

### T-F602 - every archive Pakko writes through .NET: its pipeline from start to end, with nothing temporary in it (P2, user, 2026-12-13)

- [x] **Status:** done 2026-12-14 (`docs/DECISIONS.md`, "T-F602"); PAR2's reads went to T-F607, the
  tar.zst time to T-F605. The user: the pipeline must be clear end to end, no workarounds, and this
  holds for every format Pakko creates through .NET, not only ZIP (2026-12-13): ZIP (both writers,
  `ZipArchive` and `ParallelSingleArchiveWriter`), tar, tar.gz, tar.zst and a bare .gz
  (`DotNetTarWriter`, `ChunkedCompressionStream`, `BareGzipEngine`), and the PAR2 files written beside
  an archive.
- [x] Drawn 2026-12-14: `docs/DIAGRAMS.md` diagram 10, one per writer (the parallel ZIP writer,
  `ZipArchive`, the .NET tar writer, PAR2), the work root and the commit drawn once.
- [x] Listed 2026-12-14 (`docs/DECISIONS.md`, "T-F602", the table): each special case, its task and
  verdict; the chunk-file path removed, the rest holds, the shared rules have one owner each
  ("Single Owners"), PAR2's reads left to T-F607.
- [x] Found 2026-12-14 (`docs/DECISIONS.md`, "T-F602"): `TarWriter`'s async reads and writes ran on
  the thread pool over synchronous handles; read and written synchronously now, 3,000 files 0.865 s
  to 0.722 s (ZIP 0.53 s); the rest is .NET's pax writer and the end-of-file probe.
- [x] Done 2026-12-14 (`docs/DECISIONS.md`, "T-F602"): the chunk-file path, `SourceStored`, the
  chunk folder and the free-space check with its message are gone; a file that shrank to 1 MiB or
  less before its open takes the in-memory path, which now reads at most 1 MiB (a file that grew past
  it is its error; before, read whole into memory).
- [x] Done 2026-12-14: T-F299's fallback for chunked files is reachable (deflatable bytes exactly where
  the probe samples; its two tests missed it until then) and stays; the review's two regressions are
  fixed by handing the producer's handle to the merge with the last chunk, and an encrypted source
  that fails to read is that file's error again.
- [x] Decided 2026-12-14 (`docs/DECISIONS.md`, "T-F602"): SeparateArchives at NoCompression stays on
  `ZipArchive` (T-F503): the hand-rolled writer measured no faster per archive (2 GiB, 307 MB, photos,
  3,000 small files) and used more CPU.

## After v1.7.2

### T-F432 — Pakko's taskbar button shows no progress, as Explorer's copy does (P3)

- [ ] **Status:** fixed 2026-11-03, merged in #142 (`feat/tf432-taskbar-progress`), awaiting the device check (stream E) (`docs/DECISIONS.md`, "T-F432"):
  the App's button and tray icon and the operation window's button follow the whole batch; yellow
  while a prompt waits, red while a failed run's summary shows, cleared otherwise. `APP-031`,
  `APP-032` (with the tray redraw's cost) and `OPW-006` on the device in stream E.
- **Before:** open. While an operation runs, Explorer fills its taskbar button with a small
  progress bar under the icon; Pakko's does not. Wanted: the same under Pakko's icon
  (`ITaskbarList3::SetProgressValue`/`SetProgressState`; under Native AOT a `[GeneratedComInterface]`,
  never `[ComImport]`), cleared when the operation ends, and paused or error while a prompt or a
  failure waits for the user. Decide first: which windows (the Explorer operation window, the App,
  or both), and whether in a batch the button follows the current archive (as T-F431's speed does)
  or the whole batch (as Explorer's copy does).
- **2026-10-31, the user:** the App's tray icon (`H.NotifyIcon`, `MainWindow.xaml`'s `TrayIcon`) shows
  the progress too. Decided in the v1.10.0 wave: the App's button and tray icon and the operation
  window's button, all following the whole batch. Tray: an icon redrawn at a coarse step (e.g. every
  5 %) and the percent in its tooltip; measure the redraw cost first.
- **Reported by:** the user, 2026-10-29.

### T-F444 — "Scan for threats" with another antivirus instead of Defender, and with no antivirus at all (P2, user-requested, stream B, on the PakkoW10 VM)

- [ ] **Status:** fixed 2026-11-01, merged in #140 (`fix/tf444-amsi-non-s-ok`), awaiting the device check (stream E) (`docs/DECISIONS.md`,
  "T-F444"): Avira with real-time protection off answered `AmsiScanBuffer` with 0x00000426, a
  positive bare Win32 code, and NOT_DETECTED for EICAR; `AmsiScanner` checked `hr < 0`, so Pakko
  showed an archive holding EICAR as Clean. `AmsiScanner.InterpretScanResult` now takes only S_OK;
  anything else is `ScanEntryFailed`, Inconclusive. The new `InterpretScanResult_AnythingButSOk_Throws`
  cases for 0x426 and S_FALSE were red before; on the VM the same probe gives Inconclusive. Every
  other measured state (Avast, Avira, no subkey, a stale subkey, Defender's subkey without its
  engine, Avast's File Shield off) already gave the right verdict. SMOKE SHL-015, `SECURITY.md`
  ("Provider dependency", the user's OK). Not measured: Windows Server, `DisableAntiSpyware`, limited
  periodic scanning, Avast uninstalled again.
- **The problem as opened:** Pakko scans through AMSI (`AmsiScanner`, `AmsiScanBuffer`) and knows
  whether anything scans only from `HKLM\SOFTWARE\Microsoft\AMSI\Providers` having a subkey
  (`AmsiProviderCheck`, T-F146): no subkey means Inconclusive, never Clean. That was measured only with
  Defender active. Unknown: what a third-party antivirus does to that key and to the result. The risk
  is a Defender subkey that stays while Defender is passive or off. Then Pakko would count a provider
  that no longer scans, and a missed threat would read Clean instead of Inconclusive.
- **Questions to answer by measurement, not from memory:** (1) Does a free third-party antivirus
  (Avast Free, Avira Free; AVG if one of them registers no AMSI provider) register an AMSI provider,
  and under which GUID? (2) What happens to Defender's subkey and its state (`Get-MpComputerStatus`:
  `AMServiceEnabled`, `AMRunningMode` = Normal/Passive/EDR Block/disabled) once the other product is
  the registered antivirus in Windows Security? (3) What does Pakko show for EICAR (the T-F427 tests,
  plus `APP`/`EXP` scan rows) and for a clean archive in each state: Defender only, the other product
  only, both, the other product uninstalled again? (4) With no provider at all, is the verdict
  Inconclusive with its message (not Clean, not a crash)? (5) Can Defender be removed at all? Measure
  and record per edition: Windows 10/11 client (expected: it cannot be uninstalled, only turned off or
  passive under another product; N and LTSC editions still ship it), Windows Server (expected: a
  removable feature, `Uninstall-WindowsFeature Windows-Defender`); and whether turning it off by
  policy (`DisableAntiSpyware`, ignored on current client builds under Tamper Protection) removes its
  AMSI subkey.
- **Next:** a checkpoint of PakkoW10 first; nothing installed on the user's machine. Install through
  winget's `msstore` source (the user, 2026-10-31), checked 2026-10-31 with `winget show`: Avast One
  Free Antivirus `XPDNZJFNCR1B07` (publisher AVAST Software), Avira Security `XPFD23M0L795KD`
  (publisher Avira); `winget install --id <id> --source msstore --accept-package-agreements`, one
  product at a time, rolling back to the checkpoint between them. The `winget` source itself has
  neither (only ESET, Malwarebytes, Webroot, ClamAV and others). If PakkoW10 has no winget (App
  Installer), install App Installer from the Store first, or take the vendor's own installer and check
  its signature. Use the
  Native AOT `pakko` (`scripts\Publish-Cli.ps1 -Architecture x64`) and, where the App is needed,
  the MSIX. Record the measurements in `docs/DECISIONS.md` ("T-F444"). Then decide: if a stale
  subkey can give Clean, `AmsiProviderCheck` must check that the provider really scans (e.g. EICAR
  through `AmsiScanBuffer` gives DETECTED) before trusting a clean verdict (done instead: the strict
  S_OK check; the EICAR self-test was measured and rejected, `docs/DECISIONS.md` "T-F444"); `SECURITY.md` (with the
  user's OK), `docs/SMOKE.md` rows for the third-party case, and a Windows Server row if one is
  measured. Roll the VM back to the checkpoint afterwards.
- **Reported by:** the user, 2026-10-31.

### T-F446 — An AMSI "blocked by admin" result reads as Clean (P3, from T-F444's fresh review)

- [ ] **Status:** fixed, merged in #144 (`fix/tf446-amsi-blocked-by-admin`), awaiting the device check (stream E) (2026-11-03): the range is
  Inconclusive with `ScanEntryBlockedByPolicy` (37 locales), red-first tests on its bounds and in the
  scan service; `docs/DECISIONS.md` "T-F446". No device row: no provider met so far (T-F444's
  three) answers in that range. Fresh `opus` reviewer (the user left it to the agent, 2026-11-03): no
  defects; the tar path has no blocked-entry test of its own, it shares `ScanOneEntryAsync` with ZIP.
  `SECURITY.md` names the cause (the user's OK, 2026-11-03).
- **Before:** open, not measured. `AmsiScanner` counts every `AMSI_RESULT` below 32768 as
  Clean, including `AMSI_RESULT_BLOCKED_BY_ADMIN_START..END` (16384-20479), which says an admin
  policy blocked the content, not that a scan found it clean (the code comment chose this on
  purpose, T-F146). Next: find out from the SDK's `amsi.h` and Microsoft's docs what a provider
  means by that range and whether any product returns it; if it is not a clean verdict, report it
  Inconclusive with its own reason (a new message code, 37 locales). Security boundary: plan mode,
  advisor at both ends, `SECURITY.md` only with the user's OK.
- **Reported by:** T-F444's fresh reviewer, 2026-11-01.

### T-F494 - The device checks the v1.10.0 release did not walk (P3, v1.11.0 stream D)

- [ ] **Status:** open (`docs/DECISIONS.md`, "v1.10.0 - the release record"): the Explorer menu on
  PakkoW10 for `CLI-032`/`CLI-035` (a background task cannot open it and the Hyper-V console runs
  elevated, out of the `windows` MCP server's reach: find a non-elevated way in, such as an
  enhanced session as `tester`); `PKG-010`'s "Show more options" menu; the archive helper on ARM64
  (measured 2026-11-20 and taken there by T-F562; left: `STO-008` on a real ARM64 machine); `REL-001`
  run as written (an elevated `testhost` held `Archiver.App.Core.Tests`' bin, so the release ran it
  project by project). 2026-12-08: the console session is reachable (the logon typed through
  `Msvm_Keyboard`, the GUI driven by a one-shot interactive scheduled task), and there the classic
  menu shows no Pakko item on a file or a folder, with 1.13.0.1 and with 1.12.0 alike, both installed
  through PowerShell Direct; the DLL loads. Next: install from the console session itself, then look
  at the package's COM and context-menu registration (`docs/DECISIONS.md`, "v1.13.0 - the release
  record").
- **Reported by:** the agent, 2026-11-11.

### T-F508 - The litmus paper that stays, and the device-side candidates (P3, from T-F498)

- [~] **Status:** step 1 done 2026-11-12 (`LitmusPaperTests`, Slow, in the canary; `docs/DECISIONS.md`, "T-F508 step 1"). Left: five canary nights, then a gate; the two device checks, batched with stream E's on-device checks (one Deploy.ps1 for both, the agent's decision 2026-11-12).
  1. A Slow-tagged check that runs the litmus tool for zip-optimal and zip-fastest over 2,000 files
     and fails when faults per entry exceed, say, 15x the floor (today 3-4x, 68x before T-F318).
     Gate it only after five canary runs show it stable on the runners.
  2. On a device:
     - the App's sort over 2,000 rows (`ApplySort`, `IndexOf` plus `Move` per row, O(N^2));
     - Explorer's right-click with 2,000 files selected (the shell extension resolves the selection
       in each of about 18 `GetState`/`GetTitle` calls).

     Measure both, and fix only what is felt.
- **Reported by:** the agent (T-F498), 2026-11-11. **Scheduled:** v1.11.0, stream N (the user, 2026-11-11: every task found in T-F497/T-F498 goes in this wave).

### T-F565 - tar and 7z through tar.exe take 2 to 12 times 7-Zip's time (P3, next release)

- [~] **Status:** partly done in the v1.12.0 wave (2026-11-20 to 11-21); open past it for the per-file move out of the quarantine. Done: the commit moves new folders whole (3,619 files on C:, medians: tar 15.4 s to 9.9 s, 7z 22.6 s to 16.4 s, ZIP 11.4 s to 7.1 s; `docs/DECISIONS.md`, "v1.12.0 batch 2, step 1"); xz and zstd in tar written on libarchive's threads ("batch 3, steps 1-3"). Measured and rejected: the move out of the quarantine on threads, the helper writing a tree, Zstandard in 7z, `TarWriter` (T-F514). Left: that move, 3.3-5.2 s of 8.4-11.3 s on PakkoW10 ("batch 2, closing").
  Before: open. Measured 2026-11-20 (`docs/DECISIONS.md`, "Pakko against NanaZip and
  7-Zip"): extracting a tar of the 3,619-file .NET SDK took Pakko 14.8 s against NanaZip's 2.0 s
  and 7za's 7.7 s, a 7z of it 17 s against 2.6-4.5 s, one large file in a 7z 7 s against 1-2 s;
  a ZIP of the same files extracts in NanaZip's time. Creating a 7z is slower still (3 to 12
  times), but that is tar.exe's one-thread LZMA, not ours. Next: split the time of one extraction
  into the sandbox's start, the unsafe-entry scan, tar.exe or the helper, and placing the files,
  then decide what can go. Not a regression: v1.10.0 was not measured this way.
- **2026-11-20, the user:** no figures in the Store listing for now; the next release works on the
  sandbox around tar.exe, multi-threading and tar.exe's other options, creation included (libarchive's
  per-format `--options`, e.g. threads for xz and zstd, where its 7z writer has none). Measure with
  the same data and script as the record, comparing at the same archive size, not the same `-mx`.
- **2026-11-21, the user (batch 3):** zstd becomes a 7z method the user picks, with a note that
  7-Zip does not open it (7za 26.02: "Unsupported Method"; Windows 11's tar.exe reads it), offered
  only where a probe of tar.exe shows it writes zstd in 7z (libarchive 3.8.0+), LZMA2 otherwise;
  it is not the default of Explorer's "Add to name.7z". xz and zstd in tar get libarchive's threads
  by default (measured 6 times faster for xz, the same size for zstd), bounded by memory. No
  "Add to name.tar.zst" item in the submenu.
- **2026-11-21, the user, later:** Zstandard in 7z dropped after it was built ("not worth it");
  threads for xz and zstd in tar stay. Why: `docs/DECISIONS.md`, "v1.12.0 batch 3, steps 1-3".
- **Reported by:** the agent, from the user's request for Store figures, 2026-11-20.
### T-F562 - The archive helper on ARM64 (P3, batch 8)

- [~] **Status:** fixed on `batch-4-arm64-helper` (2026-11-21): `ArchiveintGate` admits a native
  ARM64 process with an ARM64 helper (and only a helper built for the process's machine);
  `canary-arm64` builds the ARM64 helper and runs the helper tests in an AppContainer there
  (`docs/DECISIONS.md`, "T-F562"). Left: `STO-008` on a real ARM64 machine. Before: Measured 2026-11-20 on the `windows-11-arm` runner: Windows on ARM64 ships
  its own `C:\Windows\System32\archiveint.dll` (libarchive 3.8.9, the same codecs as x64; the
  "no ARM64 build" in `docs/DECISIONS.md`, "T-F470", was a gap in Winbindex). A native ARM64
  `Archiver.ArchiveHelper.exe` outside an AppContainer: `probe` exit 0, every format, and a tar.gz
  listed. v1.11.0 ships unchanged: `ArchiveintGate` sends ARM64 to tar.exe. Next: the gate admits
  native ARM64, the MSIX carries the ARM64 helper, the helper tests run native on `canary-arm64`
  (`NativeFact`), and one run in an AppContainer on a real ARM64 machine.
- **Reported by:** the agent (batch 8), 2026-11-20.

### T-F576 - Creating tar and the other tar.exe formats through the archive helper, names as ZIP takes them (P2, user, 2026-12-04)

- [ ] **Status:** batch 4 in code 2026-12-05 (the user's OK the same day): where the gate trusts the
  helper's writer (Windows 11 x64, libarchive 3.8), the helper creates all ten non-ZIP formats; what was
  built and measured is in `docs/DECISIONS.md`, "T-F576 ... what batch 4 built and measured". Open: the
  device check (CLI-078, tar.zst and 7z on NTFS and ReFS from the App, pause and cancel), `scripts/Measure-Comparison.ps1` against
  tar.exe, the opus review of the sandbox boundary on the user's OK, `SECURITY.md` on the user's OK;
  ARM64's writer stays open (PakkoW10 checked 2026-12-05: Windows 10 keeps tar.exe, every refusal as
  before). **Batch 4b, 2026-12-05 (the user: "everything through the helper, tar.exe only as the very last resort"):**
  - The helper creates wherever it reads and its round trip passes. On Windows 10 (3.5.2) that needed
    the CRT's `_o_setlocale`.
  - What `pakko i`, the App and the menu offer comes from the helper's probe.
  - A 7z opens wherever its container reads.
  - Recorded in `docs/DECISIONS.md`, "T-F576 batch 4b".
  - Stage C in code 2026-12-07 (the plan approved the same day): ISO 9660 and ar through the helper,
    names UTF-8 first, then the ANSI page; one file in bzip2, xz or lzip read through raw after a
    `head` run; a single `.Z` or `.lzma` refused naming why; zip and LHA in a stream stay with tar.exe
    (`docs/DECISIONS.md`, "T-F576 stage C"); `SECURITY.md` with the user's OK; the opus review of the
    sandbox boundary done 2026-12-07 (no P1/P2, its five P3 handled, `docs/DECISIONS.md`). The site's format note
    and README's "next release" lines brought to v1.13.0 in the release record, 2026-12-08.
  - ARM64: creation through the helper is now enabled (the AMD64 condition is gone) but unmeasured.
    Measure the 7z spool junction, the job's memory split and `_o_setlocale` on ARM64's ucrtbase.
    This replaces the "ARM64's writer stays open" above.
  - The App's default 7z method (`MainViewModel` uses `DefaultSevenZipMethod`) has no automated test.
    It is checked on the device by CLI-032 on Windows 10 at release.

  Before: research done 2026-12-05 (the wave's batch 3):
  findings and the plan in `docs/DECISIONS.md`, "T-F576 - creating tar and 7z through the archive
  helper"; tar.exe itself imports `archiveint.dll`, so the codecs and the 7z writer are the same code. The user (2026-12-04): tar and the other formats should be supported as ZIP
  is; tar.exe's refusal of names outside the ANSI code page limits what Pakko can do. This is the
  condition T-F514 was closed with ("names outside the code page become a reported need").
  The user's case: a 409 GB home folder (88,647 items, ANSI code page 1251) cannot go to tar or 7z
  because of 60 names: German umlauts and eszett (U+00DC x41, U+00E4, U+00F6, U+00FC, U+00DF),
  U+00E9, Greek letters, a Georgian letter, and combining stress and breve marks (U+0301, U+0306,
  U+0308) in Ukrainian names - ordinary names, not crafted ones.
- **Direction (the agent's, to check before a plan):** not `TarWriter` (T-F514's findings stand:
  tar.zst loses libarchive's threads, no 7z), but the writer of the libarchive Pakko already loads in
  `Archiver.ArchiveHelper.exe`: `C:\Windows\System32\archiveint.dll` exports `archive_write_*`
  (`new`, `set_format_*`, `add_filter_gzip/bzip2/xz/zstd/lzma`, `set_options`, `header`, `data`,
  `open_filename_w`) and `archive_entry_copy_pathname_w` (read from its export table 2026-12-04).
  A name goes in as UTF-16 and is stored as UTF-8 (pax), so the command line's code page is out of
  the path; the codecs, threads and 7z writer are tar.exe's own. Pakko opens and walks the sources
  (its own walk, hard-link and reparse rules), the helper only writes. tar.exe stays where
  `ArchiveintGate` refuses the helper (Windows 10, tar.exe 3.5.2: probe its writer on PakkoW10 first).
- **To settle first:** which formats `archiveint.dll` writes on 3.8.x (7z, zstd in tar); how data
  crosses into the helper's AppContainer (a pipe, the output handle given to it); the same archive
  size and time as tar.exe (`scripts/Measure-Comparison.ps1`); every archive read by 7-Zip and both
  tar builds; `SECURITY.md` and the hard constraints only with the user's OK.
- **Research so far (2026-12-04):** a probe through ctypes wrote pax tar (none, gzip, bzip2, xz and
  zstd with `threads=0`, lzma) and 7z with names U+00DC, U+0397, U+10E6, U+0301, U+2713 and U+1F600;
  7za lists and tests every one. tar.exe reads none of them back ("Archive entry has empty or
  unreadable filename"), so every read of such an archive must go through the helper (check list,
  extract, Test, scan). libarchive v3.8.1: `archive_write_pax_finish_entry` pads the bytes an entry
  did not get with zeros, so Pakko counts the bytes it sends against the declared size and fails a
  short or grown file itself; the 7z writer spools to `__archive_mktemp(NULL)` (TMP), so TMP stays a
  folder in the work root, as `WriterEnvironment` does now. Creation runs tar.exe outside the
  AppContainer today (`RunUnsandboxedTarAsync`); `ProcessLaunchOptions` has no streamed stdin yet.
  Draft: helper mode `create`, framed records on stdin (UTF-16 name, type, size, mtime, data), the
  output a file in the work root, `hdrcharset=UTF-8`; open: the helper in the AppContainer or not.
- **Order:** after T-F577 (the user, 2026-12-04).
- **Reported by:** the user, 2026-12-04.

### T-F590 - A silent stretch keeps a stale status (P3, agent, 2026-12-08)

- [~] **Status:** fixed 2026-12-14, awaiting the device check (`docs/DECISIONS.md`, "T-F590"): the
  first PAR2 report goes out at the percent already shown, so the phase shows when the sets start;
  extraction and Test report the checking phase before the open, whose .NET first pass reads the
  whole archive. Tests seen red (`RecoveryProgressSplitTests`, `ArchiveCreationRouterRecoveryTests`,
  `TarSandboxedServiceExtractTests`). Left: the App's footer and the operation window on a 4 GiB run
  with `-rr`, and a Test of a large tar.gz.
- On the device 2026-12-16 (1.13.1.9): PAR2 holds: a 2 GiB ZIP with recovery data, the footer turns
  to "Створення даних для відновлення..." 0.3 s after the archive's last speed. The Test of a 3.4 GB
  tar.gz (made by `pakko a -ttgz -mx=1`) half holds: "Тестування..." shows at once, but the bar
  stays at 0 for 42 s (the open's first pass and the catalog's own pass) and at 99 for 48 s (the
  gzip trailers walked again), 112 s in all. Both stretches are passes T-F610 removes; the bar
  through what is left goes with it.
- Seen in the v1.13.0 release run (1.13.0.1, 4 GiB): (1) a ZIP with recovery
  data: after the archive is written the PAR2 work reports only when the bar's percent changes, so
  for about 10 s the status keeps the archive's last speed before it says "Creating recovery data";
  (2) Test of a tar.gz through .NET: `DotNetTarReader.TryOpenAsync` reads the whole stream once (the
  gzip CRC) with no report, about 5 s with "Testing" alone, and the first report's speed reads
  "1 KB/s". Neither loses data; both look stuck. Direction: the phase change reported when the PAR2
  step starts (`RecoveryProgressSplit`), and the open pass reported, or the speed sampled from the
  first content report.
- **Reported by:** the agent, 2026-12-08 (`docs/DECISIONS.md`, "v1.13.0 - the release record").

### T-F582 - A throwing `OnProcessStarted` leaves the suspended child (P3, review, 2026-12-05)

- [ ] **Status:** open.
- **Seen:** `SandboxedProcessLauncher.RunAsync` calls `options.OnProcessStarted` after `CreateProcessW`
  and before the `try` whose `catch` calls `TerminateAndWait`. A callback that throws leaves the child
  suspended, not yet in its Job, never ended. Only tests pass a callback today.
- **Direction:** move the call inside the `try`; a test with a throwing callback sees no child left.
- **Reported by:** T-F580's opus reviewer, 2026-12-05.

### T-F581 - An unsandboxed tar.exe outlives a parent that died (P3, agent, 2026-12-05)

- [ ] **Status:** open, not investigated.
- **Seen:** two `tar.exe --format=7zip -cf - -T NUL` (the 7z writer probe, `ProbeSevenZipWriterAsync`)
  started 17:53 were still running at 20:50 with no parent, long past the probe's timeout. The
  launcher ends a child on a timeout or a cancel (`TerminateAndWait`), but only while Pakko's process
  lives. The unsandboxed launches (the 7z probe, `--version`, the creation) have no Job, so nothing ends
  the child when the parent dies. Why the probe itself did not finish is unknown.
- **Direction:** a kill-on-close Job for every launch, measured first; then why the probe waits.
- **Reported by:** the agent, 2026-12-05, during T-F580's test runs.

### T-F447 — More AMSI providers on the PakkoW10 VM, through winget, no Russian products (P2, user-requested, stream B)

- [ ] **Status:** measured 2026-11-03, no code change (`docs/DECISIONS.md`, "T-F447"): AVG replaces
  Defender and detects; ESET (not activated) and Trend Micro (setup unfinished) add a provider beside
  Defender's, which still detects; on its own each answers NOT_DETECTED or CLEAN for EICAR, a state
  Windows did not produce. Huorong registers no provider: Inconclusive. Malwarebytes, Webroot and
  360 register none and leave Defender on. EICAR self-test re-measured and still rejected (Defender's
  severe 1116/1117 per scan). Bitdefender (setup clicked through by the user, 2026-11-04): its
  provider appears only after a user logon, Inconclusive until then, then detects. Next, if the
  screen is free: TotalAV (download unreachable). Trend Micro installed in full (2026-11-04): its
  provider answers Clean for EICAR, T-F448. ESET activated (trial, 2026-11-04): replaces Defender
  and detects.
- **Reported by:** the user, 2026-11-03.
