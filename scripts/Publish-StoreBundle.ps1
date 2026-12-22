#Requires -Version 7.0
<#
.SYNOPSIS
    Puts the bundle the Microsoft Store has published on the repository's "store" release.
.DESCRIPTION
    T-F646. Run by .github/workflows/store-bundle.yml. Changes nothing when the release already has the Store's newest bundle.
    A new one is uploaded beside the old, and the two change places once its digest has been compared. A run that stops
    is ended by the next one from what is on the release: between the two renames the link is dead until then.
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
$asideName = 'Pakko.store.old.msixbundle'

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

function Get-Asset($Release, [string] $Name) {
    if ($Release) { return $Release.assets | Where-Object name -eq $Name }
}

function Rename-Asset($Asset, [string] $Name) {
    [void](Invoke-Gh @('api', '--method', 'PATCH', "repos/$Repository/releases/assets/$($Asset.id)", '-f', "name=$Name"))
}

function Clear-Asset($Asset) {
    if ($Asset) { [void](Invoke-Gh @('api', '--method', 'DELETE', "repos/$Repository/releases/assets/$($Asset.id)")) }
}

$package = Select-StorePackage (Get-StoreCatalogue)
$digest = "sha256:$($package.Sha256.ToLowerInvariant())"
$release = Get-StoreRelease
if ($release -and $release.name -match '^Pakko (\d+\.\d+\.\d+\.\d+),' -and [version]$Matches[1] -gt $package.Version) {
    throw "The Store's catalogue has $($package.Version), older than the $($Matches[1]) on the $Tag release."
}

$folder = Join-Path ([System.IO.Path]::GetTempPath()) "pakko-store-$([guid]::NewGuid())"
[void](New-Item -ItemType Directory -Path $folder)
try {
    $title = "Pakko $($package.Version), signed by Microsoft"
    $notes = Join-Path $folder 'notes.md'
    Set-Content -LiteralPath $notes -Value @"
The bundle the Microsoft Store installs, for x64 and ARM64, version $($package.Version). Microsoft signed it: Windows installs it
without a certificate step.

- Package: ``$($package.FullName)``
- SHA-256: ``$($package.Sha256.ToLowerInvariant())``

A new version comes here some time after Microsoft has certified it. The other files of each version, and its notes, are
on that version's own release. How this file is fetched and checked:
[SECURITY.md](https://github.com/$Repository/blob/main/SECURITY.md).
"@

    if ((Get-Asset $release $assetName)?.digest -ne $digest) {
        # An upload of this very file was checked by the run that made it.
        if ((Get-Asset $release $uploadName)?.digest -ne $digest) {
            $file = Join-Path $folder $uploadName
            Save-StoreBundle $package (Get-StoreFileAddress $package) $file
            if (-not $release) {
                # A draft until its file is there.
                [void](Invoke-Gh @('release', 'create', $Tag, '--repo', $Repository, '--target', 'main', '--draft', '--prerelease', '--latest=false', '--title', $title, '--notes-file', $notes))
            }
            [void](Invoke-Gh @('release', 'upload', $Tag, $file, '--repo', $Repository, '--clobber'))
            $release = Get-StoreRelease
            $new = Get-Asset $release $uploadName
            if (-not $new -or $new.digest -ne $digest) {
                Clear-Asset $new
                throw 'The uploaded bundle is not the one that was checked.'
            }
        }
        $old = Get-Asset $release $assetName
        if ($old) {
            Clear-Asset (Get-Asset $release $asideName)
            Rename-Asset $old $asideName
        }
        try {
            Rename-Asset (Get-Asset $release $uploadName) $assetName
        } catch {
            if ($old) { Rename-Asset $old $assetName }
            throw
        }
        $release = Get-StoreRelease
    }
    foreach ($leftover in $uploadName, $asideName) { Clear-Asset (Get-Asset $release $leftover) }

    $written = ($release.body ?? '').ReplaceLineEndings("`n").Trim()
    $wanted = (Get-Content -LiteralPath $notes -Raw).ReplaceLineEndings("`n").Trim()
    if ($release.name -ne $title -or $written -ne $wanted -or $release.draft -or -not $release.prerelease) {
        # A prerelease: GitHub never makes one the latest, and the site and the version checks read the latest.
        [void](Invoke-Gh @('release', 'edit', $Tag, '--repo', $Repository, '--draft=false', '--prerelease', '--latest=false', '--title', $title, '--notes-file', $notes))
    }
    $latest = Invoke-Gh @('api', "repos/$Repository/releases/latest", '--jq', '.tag_name')
    if ($latest -eq $Tag) { throw "$Tag is the latest release now: every releases/latest link is dead until a version's release is marked latest again." }
    Write-Host "The $Tag release has the Store's $($package.Version)."
} finally {
    Remove-Item -LiteralPath $folder -Recurse -Force
}
