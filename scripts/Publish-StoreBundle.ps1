#Requires -Version 7.0
<#
.SYNOPSIS
    Puts the bundle the Microsoft Store has published on the repository's "store" release.
.DESCRIPTION
    T-F646. Run by .github/workflows/store-bundle.yml. Does nothing when the release already has the Store's newest bundle.
    A new one is uploaded beside the old and takes its name only then, so a failure leaves the release as it was.
.PARAMETER Repository
    owner/name of the GitHub repository.
.PARAMETER Tag
    The release to keep current (default: store).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[\w.-]+/[\w.-]+$')]
    [string] $Repository,
    [ValidatePattern('^[\w.-]+$')]
    [string] $Tag = 'store'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'StoreBundle.ps1')

$assetName = 'Pakko.store.msixbundle'
$uploadName = 'Pakko.store.new.msixbundle'

function Invoke-Gh([string[]] $Arguments) {
    $answer = & gh @Arguments
    if ($LASTEXITCODE -ne 0) { throw "gh $($Arguments[0..1] -join ' ') failed with exit code $LASTEXITCODE." }
    return $answer
}

function Get-StoreRelease {
    # The list, not the release by its tag: a missing release is an answer there and not an error like any other.
    $releases = @(Invoke-Gh @('api', "repos/$Repository/releases?per_page=100", '--paginate', '--slurp') | ConvertFrom-Json | ForEach-Object { $_ })
    return $releases | Where-Object tag_name -eq $Tag | Select-Object -First 1
}

$package = Select-StorePackage (Get-StoreCatalogue)
$release = Get-StoreRelease
$current = $release ? ($release.assets | Where-Object name -eq $assetName) : $null
if ($current -and $current.digest -eq "sha256:$($package.Sha256.ToLowerInvariant())") {
    Write-Host "The $Tag release has the Store's $($package.Version) already."
    return
}

$folder = Join-Path ([System.IO.Path]::GetTempPath()) "pakko-store-$([guid]::NewGuid())"
[void](New-Item -ItemType Directory -Path $folder)
try {
    $file = Join-Path $folder $uploadName
    Save-StoreBundle $package (Get-StoreFileAddress $package) $file

    $title = "Pakko $($package.Version), signed by Microsoft"
    $notes = Join-Path $folder 'notes.md'
    Set-Content -LiteralPath $notes -Value @"
The bundle the Microsoft Store installs, for x64 and ARM64, version $($package.Version). Microsoft signed it: Windows installs it
without a certificate step.

- Package: ``$($package.FullName)``
- SHA-256: ``$($package.Sha256.ToLowerInvariant())``

This release always has the version the Store has now; a new tag's version comes here once Microsoft has certified it. The
other files of each version, and its notes, are on that version's own release. How this file is fetched and checked:
[SECURITY.md](https://github.com/$Repository/blob/main/SECURITY.md).
"@

    if (-not $release) {
        # Never the latest release: the site and the version checks read that one.
        [void](Invoke-Gh @('release', 'create', $Tag, '--repo', $Repository, '--target', 'main', '--latest=false', '--title', $title, '--notes-file', $notes))
    }
    [void](Invoke-Gh @('release', 'upload', $Tag, $file, '--repo', $Repository, '--clobber'))
    $assets = (Get-StoreRelease).assets
    $new = $assets | Where-Object name -eq $uploadName
    if (-not $new -or $new.digest -ne "sha256:$($package.Sha256.ToLowerInvariant())") { throw "The uploaded bundle is not the one that was checked." }
    foreach ($old in @($assets | Where-Object name -eq $assetName)) {
        [void](Invoke-Gh @('api', '--method', 'DELETE', "repos/$Repository/releases/assets/$($old.id)"))
    }
    [void](Invoke-Gh @('api', '--method', 'PATCH', "repos/$Repository/releases/assets/$($new.id)", '-f', "name=$assetName"))
    [void](Invoke-Gh @('release', 'edit', $Tag, '--repo', $Repository, '--latest=false', '--title', $title, '--notes-file', $notes))
    $latest = Invoke-Gh @('api', "repos/$Repository/releases/latest", '--jq', '.tag_name')
    if ($latest -eq $Tag) { throw "$Tag is the latest release now: every releases/latest link is dead until a version's release is marked latest again." }
    Write-Host "The $Tag release has the Store's $($package.Version) now."
} finally {
    Remove-Item -LiteralPath $folder -Recurse -Force
}
