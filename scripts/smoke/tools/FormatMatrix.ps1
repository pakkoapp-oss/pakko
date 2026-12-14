#Requires -Version 5.1
param([Parameter(Mandatory)][string]$Pakko, [Parameter(Mandatory)][string]$Work, [Parameter(Mandatory)][string]$Fixtures)
# T-F588, smoke row CLI-081: SupportedFormatsTests' rows through pakko itself, for a machine without
# dotnet too (PakkoW10: copy pakko.exe, with and without Archiver.ArchiveHelper.exe beside it, and the
# IntegrationTests fixtures valid.7z and valid.rar). Every format `pakko i` lists: what it claims must come
# back byte for byte (x), test (t) and list (l); what it does not claim must be refused with nothing
# written. The last line is "--- <n> failed". PowerShell 5.1 and 7 alike; $Work must not exist yet.
$ErrorActionPreference = 'Stop'
$null = New-Item -ItemType Directory -Path $Work
$tar = Join-Path $env:SystemRoot 'System32\tar.exe'
$makecab = Join-Path $env:SystemRoot 'System32\makecab.exe'
$fails = New-Object System.Collections.Generic.List[string]
function Fail([string]$m) { $fails.Add($m); "  FAIL $m" }

function Run([string]$exe, [string[]]$arguments, [string]$cwd) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exe
    $psi.Arguments = ($arguments | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } }) -join ' '
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    if ($cwd) { $psi.WorkingDirectory = $cwd }
    $p = [System.Diagnostics.Process]::Start($psi)
    $out = $p.StandardOutput.ReadToEndAsync()
    $err = $p.StandardError.ReadToEnd()
    $p.WaitForExit()
    [pscustomobject]@{ Exit = $p.ExitCode; Text = ($out.Result + $err).Trim() }
}

$src = Join-Path $Work 'src'
$null = New-Item -ItemType Directory -Path (Join-Path $src 'sub')
[System.IO.File]::WriteAllText((Join-Path $src 'a.txt'), 'alpha')
$bin = New-Object byte[] 40000
(New-Object System.Random 442).NextBytes($bin)
[System.IO.File]::WriteAllBytes((Join-Path $src 'b.bin'), $bin)
[System.IO.File]::WriteAllText((Join-Path $src 'sub\c.txt'), 'gamma')

$info = (Run -exe $Pakko -arguments @('i') -cwd $Work).Text
"--- pakko i"
$info
function Claimed([string]$label) {
    $line = ($info -split "`n") | Where-Object { $_ -match ('^\s+' + [regex]::Escape($label) + '\s') } | Select-Object -First 1
    return [bool]($line -and $line -match '\(supported\)')
}
$sevenZipCreates = [bool](($info -split "`n") | Where-Object { $_ -match '^\s+7z\s+create.*\(supported\)' })
# T-F576 stage C: one file in bzip2 or xz reads through the helper's raw only; tar.exe has no reader for it.
$helperReads = [bool](($info -split "`n") | Where-Object { $_ -match '^tar-family reader: archive helper' })

function Hashes([string]$root) {
    $h = @{}
    Get-ChildItem -LiteralPath $root -Recurse -File | ForEach-Object {
        $h[$_.FullName.Substring($root.Length + 1).Replace('\', '/')] = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
    }
    return $h
}

# A format without a content checksum tests its structure only and says so, exit 1 (docs/CLI.md).
function TestPassed($t) {
    return $t.Exit -eq 0 -or ($t.Exit -eq 1 -and $t.Text -match 'Only the archive.s structure was checked' -and $t.Text -notmatch 'error')
}

function ReadsAsExpected([string]$archive, [hashtable]$expected, [string]$label) {
    $x = Join-Path $Work ('x-' + [System.IO.Path]::GetRandomFileName())
    $r = Run -exe $Pakko -arguments @('x', $archive, ('-o' + $x), '-y') -cwd $Work
    if ($r.Exit -ne 0) { Fail "$label x: exit $($r.Exit) $($r.Text)"; return }
    $got = Hashes $x
    $missing = @($expected.Keys | Where-Object { $got[$_] -ne $expected[$_] })
    $extra = @($got.Keys | Where-Object { -not $expected.ContainsKey($_) })
    if ($missing.Count -or $extra.Count) { Fail "$label x: differs (wrong/missing: $($missing -join ','); extra: $($extra -join ','))"; return }
    $t = Run -exe $Pakko -arguments @('t', $archive) -cwd $Work
    if (-not (TestPassed $t)) { Fail "$label t: exit $($t.Exit) $($t.Text)"; return }
    $l = Run -exe $Pakko -arguments @('l', $archive) -cwd $Work
    if ($l.Exit -ne 0) { Fail "$label l: exit $($l.Exit) $($l.Text)"; return }
    foreach ($k in $expected.Keys) {
        $leaf = ($k -split '/')[-1]
        if ($l.Text -notmatch [regex]::Escape($leaf)) { Fail "$label l: $leaf not listed"; return }
    }
    "  ok $label (x, t, l)"
}

$tree = Hashes $src
$treeAsSrc = @{}
foreach ($k in $tree.Keys) { $treeAsSrc['src/' + $k] = $tree[$k] }
$plain = @{ 'a.txt' = $tree['a.txt']; 'b.bin' = $tree['b.bin'] }

"--- writes"
$sevenZipArgs = @('-t7z')
if ($info -notmatch '(?m)^\s*methods for 7z:.*LZMA2') { $sevenZipArgs = @('-t7z', '-m0=deflate') }
$writes = @(
    @{ T = @('-tzip'); File = 'w.zip'; Label = 'zip'; Single = $false },
    @{ T = @('-ttar'); File = 'w.tar'; Label = 'tar'; Single = $false },
    @{ T = @('-ttgz'); File = 'w.tar.gz'; Label = 'tar.gz'; Single = $false },
    @{ T = @('-ttbz2'); File = 'w.tar.bz2'; Label = 'tar.bz2'; Single = $false },
    @{ T = @('-ttxz'); File = 'w.tar.xz'; Label = 'tar.xz'; Single = $false },
    @{ T = @('-ttzst'); File = 'w.tar.zst'; Label = 'tar.zst'; Single = $false },
    @{ T = @('-ttar.lzma'); File = 'w.tar.lzma'; Label = 'tar.lzma'; Single = $false },
    @{ T = $sevenZipArgs; File = 'w.7z'; Label = '7z'; Single = $false },
    @{ T = @('-tgzip'); File = 'b.bin.gz'; Label = 'tar.gz'; Single = $true; ReadsBack = $true },
    @{ T = @('-tbzip2'); File = 'b.bin.bz2'; Label = 'tar.bz2'; Single = $true; ReadsBack = $helperReads },
    @{ T = @('-txz'); File = 'b.bin.xz'; Label = 'tar.xz'; Single = $true; ReadsBack = $helperReads },
    @{ T = @('-tzstd'); File = 'b.bin.zst'; Label = 'tar.zst'; Single = $true; ReadsBack = $true }
)
foreach ($w in $writes) {
    $out = Join-Path $Work ('w-' + [System.IO.Path]::GetRandomFileName())
    $null = New-Item -ItemType Directory -Path $out
    $archive = Join-Path $out $w.File
    $claimed = if ($w.Label -eq '7z') { $sevenZipCreates } elseif ($w.Label -eq 'zip') { $true } else { Claimed $w.Label }
    # .NET writes one file of gzip (T-F579) or zstd (T-F608) on every Windows.
    if ($w.Single -and $w.Label -in @('tar.gz', 'tar.zst')) { $claimed = $true }
    $what = if ($w.Single) { Join-Path $src 'b.bin' } else { $src }
    $r = Run -exe $Pakko -arguments (@('a') + $w.T + @($archive, $what)) -cwd $Work
    if (-not $claimed) {
        if ($r.Exit -eq 0 -or (Test-Path -LiteralPath $archive)) { Fail "$($w.File): not claimed, yet exit $($r.Exit), written: $(Test-Path -LiteralPath $archive)" }
        else { "  ok $($w.File) refused as not claimed (exit $($r.Exit))" }
        continue
    }
    if ($r.Exit -ne 0) { Fail "$($w.File) a: exit $($r.Exit) $($r.Text)"; continue }
    if ($w.Single -and -not $w.ReadsBack) {
        $t = Run -exe $Pakko -arguments @('t', $archive) -cwd $Work
        if ($t.Exit -eq 0) { Fail "$($w.File): tar.exe reads it back now - flip this row" }
        else { "  ok $($w.File) written; tar.exe does not read one file back (T-F576 stage C): exit $($t.Exit)" }
        continue
    }
    if ($w.Single) { ReadsAsExpected -archive $archive -expected @{ 'b.bin' = $tree['b.bin'] } -label $w.File } else { ReadsAsExpected -archive $archive -expected $treeAsSrc -label $w.File }
}

"--- reads"
$samples = @(
    @{ Label = 'tar'; File = 'r.tar'; Make = { Run -exe $tar -arguments @('-cf', $args[0], 'a.txt', 'b.bin') -cwd $src } },
    @{ Label = 'tar.gz'; File = 'r.tar.gz'; Make = { Run -exe $tar -arguments @('-czf', $args[0], 'a.txt', 'b.bin') -cwd $src } },
    @{ Label = 'tar.bz2'; File = 'r.tar.bz2'; Make = { Run -exe $tar -arguments @('-cjf', $args[0], 'a.txt', 'b.bin') -cwd $src } },
    @{ Label = 'tar.xz'; File = 'r.tar.xz'; Make = { Run -exe $tar -arguments @('-cJf', $args[0], 'a.txt', 'b.bin') -cwd $src } },
    @{ Label = 'tar.zst'; File = 'r.tar.zst'; Make = { Run -exe $tar -arguments @('--zstd', '-cf', $args[0], 'a.txt', 'b.bin') -cwd $src } },
    @{ Label = 'tar.lzma'; File = 'r.tar.lzma'; Make = { Run -exe $tar -arguments @('--lzma', '-cf', $args[0], 'a.txt', 'b.bin') -cwd $src } },
    @{ Label = 'iso'; File = 'r.iso'; Make = { Run -exe $tar -arguments @('--format=iso9660', '-cf', $args[0], 'a.txt', 'b.bin') -cwd $src } },
    @{ Label = 'cpio'; File = 'r.cpio'; Make = { Run -exe $tar -arguments @('--format=newc', '-cf', $args[0], 'a.txt', 'b.bin') -cwd $src } },
    @{ Label = 'ar (.deb)'; File = 'r.deb'; Make = { Run -exe $tar -arguments @('--format=ar', '-cf', $args[0], 'a.txt', 'b.bin') -cwd $src } },
    @{ Label = 'tar.Z'; File = 'r.tar.Z'; Make = { Run -exe $tar -arguments @('-cZf', $args[0], 'a.txt', 'b.bin') -cwd $src } },
    @{ Label = 'tar.lz'; File = 'r.tar.lz'; Make = { Run -exe $tar -arguments @('--lzip', '-cf', $args[0], 'a.txt', 'b.bin') -cwd $src } },
    @{ Label = 'cab'; File = 'r.cab'; Make = {
        $ddf = Join-Path $src 'cab.ddf'
        [System.IO.File]::WriteAllLines($ddf, @(('.Set CabinetNameTemplate=' + (Split-Path -Leaf $args[0])), ('.Set DiskDirectoryTemplate=' + (Split-Path $args[0])), '.Set InfFileName=NUL', '.Set RptFileName=NUL', '"a.txt" "a.txt"', '"b.bin" "b.bin"'))
        $r = Run -exe $makecab -arguments @('/F', $ddf) -cwd $src
        Remove-Item -LiteralPath $ddf
        $r } }
)
foreach ($s in $samples) {
    $archive = Join-Path $Work $s.File
    $made = & $s.Make $archive
    $claimed = Claimed $s.Label
    if ($made.Exit -ne 0 -and $s.Label -eq 'tar.zst' -and $claimed) {
        "  ok $($s.File): this tar.exe writes no zstd; .NET reads and writes tar.zst, the w.tar.zst row"
        continue
    }
    if ($made.Exit -ne 0) {
        if ($claimed) { Fail "$($s.File): claimed but this system writes no sample ($($made.Text))" } else { "  ok $($s.File): no sample here, not claimed" }
        continue
    }
    if (-not $claimed) {
        $x = Join-Path $Work ('x-' + [System.IO.Path]::GetRandomFileName())
        $r = Run -exe $Pakko -arguments @('x', $archive, ('-o' + $x), '-y') -cwd $Work
        if ($r.Exit -eq 0 -or (Test-Path -LiteralPath $x)) { Fail "$($s.File): not claimed, yet exit $($r.Exit), written: $(Test-Path -LiteralPath $x)" }
        else { "  ok $($s.File) refused as not claimed (exit $($r.Exit))" }
        continue
    }
    ReadsAsExpected -archive $archive -expected $plain -label $s.File
}
# UDF: tar.exe's ISO with UDF's recognition sequence after its descriptors; always refused.
$udf = Join-Path $Work 'r-udf.iso'
Copy-Item -LiteralPath (Join-Path $Work 'r.iso') -Destination $udf
$bytes = [System.IO.File]::ReadAllBytes($udf)
$sector = 16
while ([System.Text.Encoding]::ASCII.GetString($bytes, $sector * 2048 + 1, 5) -eq 'CD001') { $sector++ }
foreach ($id in 'BEA01', 'NSR02', 'TEA01') {
    [Array]::Clear($bytes, $sector * 2048, 2048)
    [System.Text.Encoding]::ASCII.GetBytes($id).CopyTo($bytes, $sector * 2048 + 1)
    $bytes[$sector * 2048 + 6] = 1
    $sector++
}
[System.IO.File]::WriteAllBytes($udf, $bytes)
$xu = Join-Path $Work 'x-udf'
$r = Run -exe $Pakko -arguments @('x', $udf, ('-o' + $xu), '-y') -cwd $Work
if ($r.Exit -eq 0 -or (Test-Path -LiteralPath $xu) -or $r.Text -notmatch 'UDF') { Fail "udf: exit $($r.Exit), written: $(Test-Path -LiteralPath $xu), $($r.Text)" } else { "  ok udf refused naming UDF (exit $($r.Exit))" }
foreach ($f in @(@{ File = 'valid.7z'; Label = '7z'; Expected = @{ 'seven.txt' = $null } }, @{ File = 'valid.rar'; Label = 'rar'; Expected = @{ 'rar.txt' = $null } })) {
    $archive = Join-Path $Fixtures $f.File
    $claimed = Claimed $f.Label
    $x = Join-Path $Work ('x-' + $f.File)
    $r = Run -exe $Pakko -arguments @('x', $archive, ('-o' + $x), '-y') -cwd $Work
    if (-not $claimed) {
        if ($r.Exit -eq 0) { Fail "$($f.File): not claimed, yet extracted" } else { "  ok $($f.File) refused as not claimed" }
        continue
    }
    if ($f.Label -eq '7z' -and $info -notmatch '(?m)^\s*methods for 7z:.*LZMA2') {
        # The fixture is LZMA; this libarchive has zlib only: refused with the codec named, nothing written.
        if ($r.Exit -eq 0 -or $r.Text -notmatch 'LZMA codec' -or (Test-Path -LiteralPath $x)) { Fail "$($f.File): LZMA 7z on a zlib-only libarchive: exit $($r.Exit) $($r.Text)" }
        else { "  ok $($f.File) (LZMA) refused naming the codec, nothing written" }
        continue
    }
    $content = Join-Path $x ($f.Expected.Keys | Select-Object -First 1)
    if ($r.Exit -ne 0 -or -not (Test-Path -LiteralPath $content) -or (Get-Content -LiteralPath $content -Raw) -notmatch '^hello from a real') { Fail "$($f.File) x: exit $($r.Exit) $($r.Text)"; continue }
    $t = Run -exe $Pakko -arguments @('t', $archive) -cwd $Work
    $l = Run -exe $Pakko -arguments @('l', $archive) -cwd $Work
    if (-not (TestPassed $t) -or $l.Exit -ne 0) { Fail "$($f.File) t/l: exit $($t.Exit)/$($l.Exit) $($t.Text)"; continue }
    "  ok $($f.File) (x, t, l)"
}
"--- $($fails.Count) failed"
