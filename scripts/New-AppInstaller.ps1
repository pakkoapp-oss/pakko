#Requires -Version 7.0
<#
.SYNOPSIS
    Writes the .appinstaller file through which the self-signed Pakko package updates itself.
.DESCRIPTION
    T-F646. Windows remembers the address in the file it installed from and asks there again when Pakko starts, at most once
    a day. That address is the latest release's, so it must never change; the bundle's address is this version's own.
.PARAMETER BundlePath
    The release's bundle for that architecture; its name, publisher and version go into the file.
.PARAMETER Tag
    The release's tag, e.g. v1.14.2.
.PARAMETER Architecture
    x64 or arm64.
.PARAMETER OutputPath
    Where the file goes.
.EXAMPLE
    .\New-AppInstaller.ps1 -BundlePath .\Pakko-x64.msixbundle -Tag v1.14.2 -Architecture x64 -OutputPath .\Pakko-x64.appinstaller
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $BundlePath,
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^v\d+\.\d+\.\d+$')]
    [string] $Tag,
    [Parameter(Mandatory = $true)]
    [ValidateSet('x64', 'arm64')]
    [string] $Architecture,
    [Parameter(Mandatory = $true)]
    [string] $OutputPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.IO.Compression.FileSystem
$bundle = [System.IO.Compression.ZipFile]::OpenRead((Convert-Path -LiteralPath $BundlePath))
try {
    $reader = [System.IO.StreamReader]::new($bundle.GetEntry('AppxMetadata/AppxBundleManifest.xml').Open())
    try { $identity = ([xml]$reader.ReadToEnd()).Bundle.Identity } finally { $reader.Dispose() }
} finally { $bundle.Dispose() }
if ($identity.Version -ne "$($Tag.TrimStart('v')).0") { throw "The bundle is version $($identity.Version), the tag is $Tag." }

$releases = 'https://github.com/pakkoapp-oss/pakko/releases'
$publisher = [System.Security.SecurityElement]::Escape($identity.Publisher)
Set-Content -LiteralPath $OutputPath -Encoding utf8NoBOM -Value @"
<?xml version="1.0" encoding="utf-8"?>
<AppInstaller xmlns="http://schemas.microsoft.com/appx/appinstaller/2018" Version="$($identity.Version)" Uri="$releases/latest/download/Pakko-$Architecture.appinstaller">
  <MainBundle Name="$($identity.Name)" Publisher="$publisher" Version="$($identity.Version)" Uri="$releases/download/$Tag/Pakko-$Architecture.msixbundle" />
  <UpdateSettings>
    <OnLaunch HoursBetweenUpdateChecks="24" ShowPrompt="true" UpdateBlocksActivation="false" />
  </UpdateSettings>
</AppInstaller>
"@
