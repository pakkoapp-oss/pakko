## pakko.exe — standalone CLI

Download the zip for your architecture below (`pakko-win-x64.zip` or `pakko-win-arm64.zip`), then
verify it against `SHA256SUMS` before running it:

```powershell
Get-FileHash .\pakko-win-x64.zip -Algorithm SHA256
```

Compare the printed hash against the matching line in `SHA256SUMS`.

Each zip and MSIX has a CycloneDX SBOM next to it (`pakko-win-<arch>.cdx.json`,
`pakko-msix-<arch>.cdx.json`) listing the components it ships, attested by this repository's CI:
`gh attestation verify pakko-win-x64.zip -R pakkoapp-oss/pakko --predicate-type https://cyclonedx.org/bom`.

`pakko.exe` runs standalone — no installation, no GUI/MSIX required. See `docs/CLI.md` for the full
command reference.

---

## Pakko — MSIX (GUI app)

**Prefer the Microsoft Store** if you just want to install Pakko without warnings:
https://apps.microsoft.com/detail/9p5mw010d8pr — Microsoft's own signature, no SmartScreen/
AppLocker friction, auto-updates.

The `.msix`/`.msixbundle` below is instead signed with a **self-signed development certificate**,
not a publicly trusted one — installing it will trigger SmartScreen/AppLocker warnings, and it
will not sideload at all unless the signing certificate is explicitly trusted on the target
machine first (see `scripts/README.md`). It exists for testing a specific pre-release build, or
for environments that can't use the Store. Public code-signing for this direct-download path is
still being worked (see `docs/TASKS.md`'s T-F10).

`Pakko-x64.msixbundle` and `Pakko-arm64.msixbundle` are the same two bundles under names that stay the
same in every release, so `releases/latest/download/<name>` always gives the newest; `Pakko-signing.cer`
is the public certificate they are signed with, taken from their signature. The steps to trust it are
on the project site: https://pakkoapp-oss.github.io/pakko/#without-store

The certificate is a new one since v1.14.2 (`C017D2086430F3B498F8B4DFDC986C731EF9D1D1`, valid until December 2031). If you
trusted the one before it (`D2EC5F2C451ED0EBE94B8168A68E5B813954CC75`), trust the new one once; the old one signs no more
releases and can be deleted.

`Pakko-x64.appinstaller` and `Pakko-arm64.appinstaller` install the same bundles, and Windows then looks for
a newer release when Pakko starts, at most once a day, and may install it without asking. They need the
certificate trusted first too. What that means for trust: `SECURITY.md`, "Self-Updating Installs".

The package needs the Windows App SDK 2.5 runtime (framework package
`Microsoft.WindowsAppRuntime.2`, 2.5.1 or later). A Store install brings it along; if a sideloaded
install reports a missing dependency, install that runtime from
https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads first. Since v1.7.2 this
replaces the 1.8 runtime earlier versions used.
