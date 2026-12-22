#Requires -Version 7.0
<#
.SYNOPSIS
    Downloads Pakko's Microsoft-signed bundle, the one the Microsoft Store installs.
.DESCRIPTION
    T-F646. The version, SHA-256 and size come from the Store's public catalogue, the file from Microsoft's own delivery
    service, anonymously. The file is kept only when its SHA-256 is the catalogue's, its signature is valid and the
    Store's, and its Identity is Pakko's at that version; otherwise nothing is written and the script fails.
.PARAMETER Version
    The version to fetch, e.g. 1.14.1.0 (default: the newest the Store has published).
.PARAMETER OutputPath
    Where the bundle goes (default: artifacts/store/Pakko.store.msixbundle).
.OUTPUTS
    The package: FullName, Version, Sha256, Size, Path.
.EXAMPLE
    .\Get-StoreBundle.ps1
#>
[CmdletBinding()]
param(
    [ValidatePattern('^(\d+\.\d+\.\d+\.\d+)?$')]
    [string] $Version,
    [string] $OutputPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'StoreBundle.ps1')

if (-not $OutputPath) { $OutputPath = Join-Path (Split-Path $PSScriptRoot -Parent) 'artifacts\store\Pakko.store.msixbundle' }
$OutputPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
[void](New-Item -ItemType Directory -Force -Path (Split-Path $OutputPath -Parent))

$package = Select-StorePackage (Get-StoreCatalogue) $Version
Save-StoreBundle $package (Get-StoreFileAddress $package) $OutputPath
$package | Select-Object FullName, Version, Sha256, Size, @{ Name = 'Path'; Expression = { $OutputPath } }
