#Requires -Version 7.0
<#
.SYNOPSIS
    Times pakko against NanaZip's console and 7-Zip on the same data (T-F565).
.DESCRIPTION
    For each data set, format and level: create, extract and test with each tool, the tools taking
    turns within a run so that heat and background load fall on all of them alike. Writes one CSV
    line per step (seconds with a dot, whatever the system's culture) and prints a line per run.
    There is no pass/fail: compare two runs taken on the same machine, and compare tools at the
    same archive size, not at the same -mx (Pakko's ZIP levels are zlib's 1/6/9, 7-Zip's Deflate
    searches far longer at mx5 and mx9; docs/DECISIONS.md, "Pakko against NanaZip and 7-Zip").

    -Prepare builds the data under -Root first: src\many (a copy of an installed .NET SDK),
    src\one.tar (the same as one tar file) and src\media (30 files of 10 MB of random bytes).
    Measure with Defender's real-time protection on, as users run, and once on a Dev Drive and
    once on a plain NTFS folder: they differ in how Defender scans and where the quarantine goes.
.PARAMETER Root
    The folder that holds src\ and gets work\ (deleted and made again before each step).
.PARAMETER Csv
    The CSV file the results are appended to; created with a header if it does not exist.
.PARAMETER Prepare
    Build src\ under -Root from the newest installed .NET SDK before measuring.
.PARAMETER Pakko
    pakko.exe to measure; by default the one in the installed package's folder, started directly
    (T-F617: a packaged pakko.exe started through cmd.exe or the alias runs outside the measuring Job
    Object, so its CPU time and memory would not be counted).
.PARAMETER Source
    T-F617: folders or files to measure instead of the data sets, as the data set "custom": a user's
    own mix (documents, photos, code) is closer to a real archive than -Prepare's data. Read only.
.PARAMETER Tools
    The tools to measure; 7za has no tar.zst (7-Zip-zstd has) and is not measured on tar.xz, and its tar.gz is `7za a -ttar -so |
    7za a -tgzip -si`, one thread, as a 7-Zip user would make one.
.PARAMETER SingleFile
    The one file the single-file formats (gz, bz2, xz, zst) compress, as a tar of -Source. Read only.
.PARAMETER PakkoSwitches
    T-F618: switches added to each pakko creation, as -PakkoSwitches '-mmemuse=p80' to measure the
    memory bound lifted. The other tools get none.
.PARAMETER CreateOnly
    Measure creation only, not extraction and test.
.PARAMETER Budget
    T-F623: the memory a Pakko creation may take, as 1GB or 1536MB (by default none is checked). A
    Pakko creation whose peak is above it is printed as FAIL and the script ends with exit 1 once
    every step has run; pass the same bound pakko is given (-mmemuse, or 1GB by default).

    T-F617: every step's CPU time (user and kernel) and peak committed memory come from a Job Object
    the tool starts in, with every process it starts. Pakko's sandboxed archive helper and tar.exe do
    not stay in it (an AppContainer child of a packaged process), so a helper or tar.exe whose parent
    is the measured process is followed by handle: its CPU time is exact, its memory is sampled every
    100 ms, so the peak column is the job's peak plus the helper's sampled peak, not an exact peak.
#>
param(
    [Parameter(Mandatory)][string]$Root,
    [Parameter(Mandatory)][string]$Csv,
    [switch]$Prepare,
    [int]$Runs = 3,
    [ValidateSet('many', 'one', 'media')][string[]]$Datasets = @('many', 'one', 'media'),
    [string[]]$Source = @(),
    [ValidateSet('zip', 'tar', 'tar.gz', 'tar.bz2', 'tar.xz', 'tar.zst', 'tar.lzma', '7z', 'gz', 'bz2', 'xz', 'zst')][string[]]$Formats = @('zip', 'tar', '7z'),
    [ValidateRange(0, 9)][int[]]$Levels = @(1, 5, 9),
    [ValidateSet('pakko', 'nanazip', '7za')][string[]]$Tools = @('pakko', 'nanazip', '7za'),
    [switch]$CreateOnly,
    [string[]]$PakkoSwitches = @(),
    [long]$Budget = 0,
    [string]$SingleFile,
    [string]$Pakko,
    [string]$NanaZip = (Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\NanaZipC.exe'),
    [string]$SevenZip = (Join-Path $PSScriptRoot '..\tests\Archiver.Core.PerformanceTests\Tools\7-Zip\x64\7za.exe')
)
$ErrorActionPreference = 'Stop'
$invariant = [Globalization.CultureInfo]::InvariantCulture
$overBudget = 0
if (-not $Pakko) {
    $package = Get-AppxPackage -Name 'PavloRybchenko.Pakko' | Select-Object -First 1
    if (-not $package) { throw 'Pakko is not installed: pass -Pakko' }
    $Pakko = Join-Path $package.InstallLocation 'pakko.exe'
}
$pakkoExtra = @($PakkoSwitches)
$pakkoTypes = @{
    zip = '-tzip'; tar = '-ttar'; 'tar.gz' = '-ttgz'; 'tar.bz2' = '-ttbz2'; 'tar.xz' = '-ttxz'; 'tar.zst' = '-ttzst'
    'tar.lzma' = '-ttar.lzma'; '7z' = '-t7z'; gz = '-tgzip'; bz2 = '-tbzip2'; xz = '-txz'; zst = '-tzstd'
}
$sevenZipStreams = @{ gz = 'gzip'; bz2 = 'bzip2'; xz = 'xz' }
$singleFormats = @('gz', 'bz2', 'xz', 'zst')
if (@($Formats | Where-Object { $_ -in $singleFormats }) -and -not ($SingleFile -and (Test-Path -LiteralPath $SingleFile -PathType Leaf))) {
    throw 'gz, bz2, xz and zst need -SingleFile, an existing file.'
}
$all = [ordered]@{ pakko = $Pakko; nanazip = $NanaZip; '7za' = $SevenZip }
$toolPaths = [ordered]@{}
foreach ($name in $all.Keys) {
    if ($name -notin $Tools) { continue }
    if (-not (Test-Path -LiteralPath $all[$name])) { throw "$name not found: $($all[$name])" }
    $toolPaths[$name] = (Resolve-Path -LiteralPath $all[$name]).Path
}
$sources = @{
    many  = @(Join-Path $Root 'src\many')
    one   = @(Join-Path $Root 'src\one.tar')
    media = @(Join-Path $Root 'src\media')
}
if ($Source) {
    foreach ($s in $Source) { if (-not (Test-Path -LiteralPath $s)) { throw "No source: $s" } }
    $sources = @{ custom = $Source }
}
$sets = $Source ? @('custom') : $Datasets
Add-Type -Path (Join-Path $PSScriptRoot 'MeasuredRun.cs')
$work = Join-Path $Root 'work'

function Build-DataSet {
    $sdk = Get-ChildItem -LiteralPath 'C:\Program Files\dotnet\sdk' -Directory |
        Sort-Object { [version]($_.Name -replace '-.*$', '') } | Select-Object -Last 1
    if (-not $sdk) { throw 'No .NET SDK under C:\Program Files\dotnet\sdk' }
    New-Item -ItemType Directory -Force -Path (Join-Path $Root 'src') | Out-Null
    if (-not (Test-Path -LiteralPath $sources.many)) { Copy-Item -LiteralPath $sdk.FullName -Destination $sources.many -Recurse }
    if (-not (Test-Path -LiteralPath $sources.one)) {
        & C:\Windows\System32\tar.exe -cf $sources.one -C (Join-Path $Root 'src') many
        if ($LASTEXITCODE -ne 0) { throw "tar.exe -cf: exit $LASTEXITCODE" }
    }
    if (-not (Test-Path -LiteralPath $sources.media)) {
        New-Item -ItemType Directory -Path $sources.media | Out-Null
        $buffer = [byte[]]::new(10MB)
        foreach ($i in 1..30) {
            [Security.Cryptography.RandomNumberGenerator]::Fill($buffer)
            [IO.File]::WriteAllBytes((Join-Path $sources.media "clip$i.bin"), $buffer)
        }
    }
    "data from $($sdk.FullName)"
}

function ConvertTo-CommandLine([string[]]$Parts) {
    ($Parts | ForEach-Object { $_ -match '[\s"]' ? '"' + ($_ -replace '"', '\"') + '"' : $_ }) -join ' '
}

# Exit 1 is a warning in both pakko and 7-Zip (a tar test says only the structure was checked).
# -Producer: its stdout is the command's stdin, for 7-Zip's `a -ttar -so | a -tgzip -si`.
function Invoke-Measured([string]$CommandLine, [string]$Producer) {
    $r = [MeasuredRun]::Run($CommandLine, $Producer)
    if ($r.ExitCode -gt 1) { throw "$CommandLine`: exit $($r.ExitCode)" }
    $r
}

# The create command of one tool, or $null where the tool does not write the format.
function Get-CreateLine([string]$Name, [string]$Format, [int]$Level, [string]$Archive, [string[]]$From) {
    $exe = $toolPaths[$Name]
    $levelSwitch = $Format -eq 'tar' ? @() : @("-mx=$Level")
    if ($Name -eq 'pakko') {
        $type = $pakkoTypes[$Format]
        return @{ Line = ConvertTo-CommandLine (@($exe, 'a', $type) + $levelSwitch + $pakkoExtra + @('-y', $Archive) + $From) }
    }
    if ($Format -in 'tar.zst', 'tar.lzma', 'zst') { return $null }
    if ($Format -in 'gz', 'bz2', 'xz') {
        return @{ Line = ConvertTo-CommandLine (@($exe, 'a', "-t$($sevenZipStreams[$Format])") + $levelSwitch + @('-bso0', '-bsp0', '-y', $Archive) + $From) }
    }
    if ($Format -in 'tar.gz', 'tar.bz2', 'tar.xz') {
        # -an: without it 7-Zip takes the first source as the archive's name, even with -so.
        $tar = ConvertTo-CommandLine (@($exe, 'a', '-ttar', '-so', '-an', '-bso0', '-bsp0') + $From)
        $stream = $sevenZipStreams[$Format.Substring(4)]
        $compressed = ConvertTo-CommandLine (@($exe, 'a', "-t$stream", '-si') + $levelSwitch + @('-bso0', '-bsp0', '-y', $Archive))
        return @{ Line = $compressed; Producer = $tar }
    }
    @{ Line = ConvertTo-CommandLine (@($exe, 'a', "-t$Format") + $levelSwitch + @('-bso0', '-bsp0', '-y', $Archive) + $From) }
}

function Clear-WorkFolder {
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
    New-Item -ItemType Directory -Path $work | Out-Null
}

if ($Prepare -and -not $Source) { Build-DataSet }
foreach ($ds in $sets) {
    foreach ($s in $sources[$ds]) { if (-not (Test-Path -LiteralPath $s)) { throw "No data set $ds under $Root\src: run with -Prepare" } }
}
if (-not (Test-Path -LiteralPath $Csv)) { 'dataset,format,level,op,tool,run,seconds,cpu_seconds,peak_bytes,bytes' | Set-Content -LiteralPath $Csv }

foreach ($ds in $sets) {
    foreach ($format in $Formats) {
        $formatLevels = if ($format -eq 'tar') { @(0) } else { $Levels }
        foreach ($level in $formatLevels) {
            for ($run = 1; $run -le $Runs; $run++) {
                foreach ($name in $toolPaths.Keys) {
                    Clear-WorkFolder
                    $archive = Join-Path $work "a.$format"
                    $from = $format -in $singleFormats ? @($SingleFile) : $sources[$ds]
                    $create = Get-CreateLine -Name $name -Format $format -Level $level -Archive $archive -From $from
                    if (-not $create) { continue }
                    $quiet = $name -eq 'pakko' ? @() : @('-bso0', '-bsp0')
                    $steps = [ordered]@{ a = Invoke-Measured -CommandLine $create.Line -Producer $create.Producer }
                    $size = (Get-Item -LiteralPath $archive).Length
                    if (-not $CreateOnly) {
                        $steps.x = Invoke-Measured (ConvertTo-CommandLine (@($toolPaths[$name], 'x', '-y') + $quiet + @("-o$(Join-Path $work 'x')", $archive)))
                        $steps.t = Invoke-Measured (ConvertTo-CommandLine (@($toolPaths[$name], 't') + $quiet + @($archive)))
                    }
                    foreach ($op in $steps.Keys) {
                        $s = $steps[$op]
                        [string]::Format($invariant, '{0},{1},{2},{3},{4},{5},{6:0.000},{7:0.000},{8},{9}',
                            $ds, $format, $level, $op, $name, $run, $s.Seconds, $s.CpuSeconds, $s.PeakBytes, $size) | Add-Content -LiteralPath $Csv
                    }
                    $a = $steps.a
                    $over = $Budget -gt 0 -and $name -eq 'pakko' -and $a.PeakBytes -gt $Budget
                    if ($over) { $overBudget++ }
                    [string]::Format($invariant, '{0} {1} mx{2} run{3} {4}: a {5:0.0} s, cpu {6:0.0} s, peak {7:0} MB, {8:0.0} MB{9}{10}',
                        $ds, $format, $level, $run, $name, $a.Seconds, $a.CpuSeconds, $a.PeakBytes / 1MB, $size / 1MB,
                        ($CreateOnly ? '' : [string]::Format($invariant, '; x {0:0.0} s, t {1:0.0} s', $steps.x.Seconds, $steps.t.Seconds)),
                        ($over ? [string]::Format($invariant, ' FAIL: above the budget of {0:0} MB', $Budget / 1MB) : ''))
                }
            }
        }
    }
}
Clear-WorkFolder
if ($overBudget -gt 0) {
    Write-Error "$overBudget Pakko creation(s) took more than the budget" -ErrorAction Continue
    exit 1
}
