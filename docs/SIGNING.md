# Pakko — Code Signing Policy

> **Status (2026-12-22): releases are signed with the project's own self-signed certificate; the Store
> re-signs the package it delivers.** Pakko is applying to SignPath Foundation for a free certificate. Once
> it is granted, this page and the site will carry: "Free code signing provided by SignPath.io,
> certificate by SignPath Foundation".

Pakko's release binaries — the WinUI 3 desktop app's MSIX package (`Archiver.App`, bundling the
satellite `Archiver.Shell.exe` and the `Archiver.ShellExtension.dll` COM shell extension) and the
standalone command-line tool `pakko.exe` (published separately via `scripts/Publish-Cli.ps1`) —
are covered by this policy. The MSIX package is signed with the project's certificate; `pakko.exe` is
not signed yet, and its checksum is in the release's `SHA256SUMS`.

## Artifacts covered

| Artifact | Produced by |
|---|---|
| `Archiver.App` MSIX package | `dotnet publish` via `Deploy.ps1` / `.github/workflows/build.yml` |
| `pakko.exe` (standalone CLI) | `scripts/Publish-Cli.ps1` |

## Build process

Every signed artifact is built from this repository's own source — no third-party or
pre-compiled binaries are ever signed. Builds run through the project's public, auditable GitHub
Actions workflow (`.github/workflows/build.yml`), triggered on tagged releases. Only the repository's
administrator can create a `v*` tag (ruleset `release-tags-create`), nobody can move or delete one
(ruleset `release-tags`), and a release is signed, and then published, only after an explicit, manual approval by the
Approver (see "Team & roles" below; the `release` environment, which also holds the release key). Every push to `main` is built and
signed with a development certificate as a check of the build; those packages are not published.

See `SECURITY.md`'s "CI Signing Secret" section for the current interim signing model (a
self-signed `CN=Pakko Dev` dev certificate, pending this SignPath Foundation application) and
`TASKS.md`'s T-F10 entry for the full migration plan once SignPath access is granted.

## Team & roles

Pakko is currently maintained by a single person. Per SignPath Foundation's requirement that
every project define Author/Reviewer/Approver roles — including solo-maintained projects, where
one person holds all three — those roles are:

- **Author** (trusted to modify source code in this repository without additional review):
  Paul R ([@pakkoapp-oss](https://github.com/pakkoapp-oss))
- **Reviewer** (reviews every change proposed by anyone other than the author — e.g. pull
  requests — before it is merged): Paul R ([@pakkoapp-oss](https://github.com/pakkoapp-oss))
- **Approver** (must give explicit approval before any signing request for a release is
  submitted): Paul R ([@pakkoapp-oss](https://github.com/pakkoapp-oss))

GitHub account access for the above uses multi-factor authentication, and SignPath access will.

## Privacy

Pakko collects no data, makes no network requests, and has no telemetry, analytics, crash
reporting, or update checks of its own. See the full
[Privacy Policy](https://pakkoapp-oss.github.io/pakko/privacy.html) for details.

## Reporting a concern

Report a signing- or security-related concern via a
[GitHub Security Advisory](https://github.com/pakkoapp-oss/pakko/security/advisories/new) — the
same private-disclosure channel documented in `SECURITY.md`.
