#Requires -Version 7.0
# Steps of docs/SMOKE.md's CLI rows. Dot-sourced by scripts/Invoke-Smoke.ps1.

# The Subprocess layer's filter. T-F617: a release or Store build prints `pakko X.Y.Z`, not the
# `-dev` text two tests expect, so they are left out there (CLI-001 on a Store install, CLI-017).
function Get-SubprocessFilter([bool]$ReleaseBuild) {
    $filter = 'FullyQualifiedName~Subprocess'
    if ($ReleaseBuild) {
        $filter += '&FullyQualifiedName!~DashV_ExitsZeroAndPrintsPakkoPrefixedVersion&FullyQualifiedName!~DashDashVersion_ExitsZeroAndPrintsPakkoPrefixedVersion'
    }
    $filter
}

Add-SmokeStep 'CLI-001' {
    $project = Join-Path $Smoke.Repo 'tests\Archiver.CLI.Tests'
    $version = Invoke-Pakko @('-v')
    Assert-Smoke ($version.ExitCode -eq 0) "-v exit $($version.ExitCode)"
    $releaseBuild = $version.Output -notmatch '^pakko \d+\.\d+\.\d+-dev'
    $before = $env:PAKKO_CLI_EXE
    $env:PAKKO_CLI_EXE = $Smoke.Pakko
    try {
        $run = Invoke-Tool -Exe 'dotnet' -Arguments @('test', $project, '--filter', (Get-SubprocessFilter $releaseBuild), '--nologo') -WorkingDirectory $Smoke.Repo
    }
    finally { $env:PAKKO_CLI_EXE = $before }

    $summary = [regex]::Match($run.Text, 'Failed:\s+(\d+), Passed:\s+(\d+), Skipped:\s+(\d+)')
    Assert-Smoke $summary.Success "dotnet test printed no summary: $($run.Text[-400..-1] -join '')"
    Assert-Smoke ($run.ExitCode -eq 0 -and $summary.Groups[1].Value -eq '0') "subprocess tests failed: $($summary.Value)"
    "passed $($summary.Groups[2].Value), skipped $($summary.Groups[3].Value)$($releaseBuild ? '; a release build: the two -dev version tests left out' : '')"
}

Add-SmokeStep 'CLI-002' {
    foreach ($flag in '-v', '--version') {
        $version = Invoke-Pakko @($flag)
        Assert-Smoke ($version.ExitCode -eq 0) "$flag exit $($version.ExitCode)"
        Assert-Smoke ($version.Output -match '^pakko \d+\.\d+\.\d+') "$flag printed: $($version.Output)"
        if (-not $PakkoExe) {
            Assert-Smoke ($version.Output.Contains("(package $($Smoke.Package.PackageFullName))")) "$flag does not name the installed package: $($version.Output)"
        }
    }
    foreach ($flag in '-h', '--help') {
        $help = Invoke-Pakko @($flag)
        Assert-Smoke ($help.ExitCode -eq 0) "$flag exit $($help.ExitCode)"
        foreach ($command in 'a', 'x', 't', 'l', 'i', 'h', 'r') {
            Assert-Smoke ($help.Output -match "(?m)^\s+$command\s{2,}\S") "$flag does not list the command '$command'"
        }
    }
}

Add-SmokeStep 'CLI-003' {
    $folder = Get-StepFolder 'cli003'
    $zip = Join-Path $folder 'a.zip'
    $made = Invoke-Pakko @('a', $zip, (Get-Fixture Tree))
    Assert-Smoke ($made.ExitCode -eq 0) "a: exit $($made.ExitCode) $($made.Text)"
    $hash = Get-Sha256 $zip

    $refused = @(
        @('u', $zip, (Get-Fixture Tree)), @('d', $zip, 'text.txt'), @('rn', $zip, 'a', 'b'), @('b'), @('e', $zip),
        # T-F410: x, l, t and (wave C) a filter names; a still refuses what picks archives, -stx
        # and -xtd, and h refuses them all.
        @('a', (Join-Path $folder 'b.zip'), (Get-Fixture Tree), '-ai!*.zip'), @('a', (Join-Path $folder 'b.zip'), (Get-Fixture Tree), '-xtd'),
        @('h', $zip, '-ssc'), @('h', $zip, '-stxzip')
    )
    foreach ($arguments in $refused) {
        $run = Invoke-Pakko $arguments -WorkingDirectory $folder
        Assert-Smoke ($run.ExitCode -eq 7) "pakko $($arguments[0]) $($arguments[-1]): exit $($run.ExitCode), expected 7"
        Assert-Smoke ($run.Text -match 'not supported') "pakko $($arguments[0]) $($arguments[-1]) does not say 'not supported': $($run.Text)"
    }

    Assert-Smoke ((Get-Sha256 $zip) -eq $hash) 'a refused command changed the archive'
    Assert-Smoke (@(Get-ChildItem -LiteralPath $folder).Count -eq 1) "a refused command wrote into the folder: $((Get-ChildItem -LiteralPath $folder -Name) -join ', ')"
}

Add-SmokeStep 'CLI-004' {
    $folder = Get-StepFolder 'cli004'
    $tree = Get-Fixture Tree
    $name = Split-Path -Leaf $tree
    $expected = Get-TreeHash $tree
    $password = 'Smoke-' + [System.IO.Path]::GetRandomFileName()

    $cases = @(
        @{ File = 'store.zip'; Create = @('-mx=0'); Password = $null }
        @{ File = 'best.zip'; Create = @('-mx=9'); Password = $null }
        @{ File = 'tree.tar.gz'; Create = @('-ttar.gz'); Password = $null }
        @{ File = 'aes.zip'; Create = @("-p$password", '-mem=AES256'); Password = $password }
    )
    foreach ($case in $cases) {
        $archive = Join-Path $folder $case.File
        $secret = $case.Password ? @("-p$($case.Password)") : @()

        $made = Invoke-Pakko (@('a', $archive) + $case.Create + @($tree))
        Assert-Smoke ($made.ExitCode -eq 0) "a $($case.File): exit $($made.ExitCode) $($made.Text)"

        $listed = Invoke-Pakko @('l', '-sccUTF-8', $archive)
        Assert-Smoke ($listed.ExitCode -eq 0 -and $listed.Output.Contains("$name/sub/$name.txt")) "l $($case.File) does not show the Cyrillic name: $($listed.Text)"
        if ($case.Password) {
            Assert-Smoke ($listed.Output -match '\tf\tAES-256\t') "l $($case.File) does not mark the entries as AES-256"
        }

        if ($case.File -like '*.zip') {
            $tested = Invoke-Pakko (@('t', $archive) + $secret)
            Assert-Smoke ($tested.ExitCode -eq 0) "t $($case.File): exit $($tested.ExitCode) $($tested.Text)"
        }

        $out = Join-Path $folder ($case.File + '.out')
        $extracted = Invoke-Pakko (@('x', $archive, "-o$out") + $secret)
        Assert-Smoke ($extracted.ExitCode -eq 0) "x $($case.File): exit $($extracted.ExitCode) $($extracted.Text)"
        Assert-Smoke ((Get-TreeHash (Join-Path $out $name)) -eq $expected) "x $($case.File): the extracted files differ from the sources"

        if (Test-Path -LiteralPath $Smoke.SevenZip) {
            $reference = Invoke-Tool -Exe $Smoke.SevenZip -Arguments (@('t', $archive) + $secret)
            Assert-Smoke ($reference.ExitCode -eq 0) "7za t $($case.File): exit $($reference.ExitCode)"
        }
    }

    if (Test-Path -LiteralPath $Smoke.SevenZip) {
        $methods = Invoke-Tool -Exe $Smoke.SevenZip -Arguments @('l', '-slt', "-p$password", (Join-Path $folder 'aes.zip'))
        Assert-Smoke ($methods.Output -match 'Method = AES-256') '7za does not report AES-256 for aes.zip'
    }
}

Add-SmokeStep 'CLI-005' {
    $folder = Get-StepFolder 'cli005'

    $missing = Invoke-Pakko @('t', (Join-Path $folder 'none.zip'))
    Assert-Smoke ($missing.ExitCode -eq 2) "a missing archive: exit $($missing.ExitCode), expected 2"

    $source = Join-Path $folder 'payload.bin'
    Write-RandomFile -Path $source -Length 400KB -Seed 7

    $locked = Join-Path $folder 'aes.zip'
    $made = Invoke-Pakko @('a', $locked, '-pRight-1', '-mem=AES256', $source)
    Assert-Smoke ($made.ExitCode -eq 0) "a aes.zip: exit $($made.ExitCode) $($made.Text)"
    $wrong = Invoke-Pakko @('t', $locked, '-pWrong-1')
    Assert-Smoke ($wrong.ExitCode -eq 2) "a wrong password: exit $($wrong.ExitCode), expected 2"
    Assert-Smoke (@($wrong.Text -split '\r?\n' | Where-Object { $_.Trim() }).Count -le 2) "a wrong password takes more than two lines: $($wrong.Text)"

    $damaged = Join-Path $folder 'damaged.zip'
    $made = Invoke-Pakko @('a', '-mx=0', $damaged, $source)
    Assert-Smoke ($made.ExitCode -eq 0) "a damaged.zip: exit $($made.ExitCode) $($made.Text)"
    Set-DamagedRange -Path $damaged -Offset 100KB -Count 16
    $tested = Invoke-Pakko @('t', $damaged)
    Assert-Smoke ($tested.ExitCode -eq 2) "t on a damaged ZIP: exit $($tested.ExitCode), expected 2"
    Assert-Smoke ($tested.Text -match "payload\.bin.*CRC-32.*expected [0-9A-F]{8}, got [0-9A-F]{8}") "t does not name the entry and both CRC values: $($tested.Text)"

    $out = Join-Path $folder 'out'
    $extracted = Invoke-Pakko @('x', $damaged, "-o$out")
    Assert-Smoke ($extracted.ExitCode -eq 2) "x on a damaged ZIP: exit $($extracted.ExitCode), expected 2"
    Assert-Smoke (-not (Test-Path -LiteralPath (Join-Path $out 'payload.bin'))) 'x left the damaged entry on disk'
}

Add-SmokeStep 'CLI-022' {
    $folder = Get-StepFolder 'cli022'
    $archive = Join-Path $folder 'tree.tar.gz'
    $made = Invoke-Pakko @('a', '-ttar.gz', $archive, (Get-Fixture Tree))
    Assert-Smoke ($made.ExitCode -eq 0) "a -ttar.gz: exit $($made.ExitCode) $($made.Text)"

    $icacls = Join-Path $env:SystemRoot 'System32\icacls.exe'
    $out = Join-Path $folder 'shared'
    New-Item -ItemType Directory -Path $out | Out-Null
    $granted = Invoke-Tool -Exe $icacls -Arguments @($out, '/grant', '*S-1-5-11:(OI)(CI)(RX)')
    Assert-Smoke ($granted.ExitCode -eq 0) "icacls /grant: exit $($granted.ExitCode) $($granted.Text)"

    $run = Invoke-Pakko @('x', $archive, "-o$out")
    Assert-Smoke ($run.ExitCode -eq 0) "x: exit $($run.ExitCode) $($run.Text)"
    $files = @(Get-ChildItem -LiteralPath $out -Recurse -File)
    Assert-Smoke ($files.Count -eq 4) "x wrote $($files.Count) files, expected 4"

    # icacls /save writes the SDDL, the integrity label included; names in its plain output are localized.
    $saved = Join-Path $folder 'acl.txt'
    foreach ($file in $files) {
        $save = Invoke-Tool -Exe $icacls -Arguments @($file.FullName, '/save', $saved)
        Assert-Smoke ($save.ExitCode -eq 0) "icacls /save $($file.Name): exit $($save.ExitCode) $($save.Text)"
        $sddl = Get-Content -LiteralPath $saved -Raw -Encoding Unicode
        Assert-Smoke ($sddl -notmatch 'S-1-15-2-') "$($file.Name) keeps the sandbox's entry: $sddl"
        Assert-Smoke ($sddl -notmatch '\(ML;') "$($file.Name) keeps an integrity label: $sddl"
        Assert-Smoke ($sddl -match ';ID;[^)]*;;;AU\)') "$($file.Name) does not inherit from its folder: $sddl"
    }
}

Add-SmokeStep 'CLI-024' {
    $folder = Get-StepFolder 'cli024'
    $present = Join-Path $folder 'present.txt'
    Set-Content -LiteralPath $present -Value 'present'
    $missing = Join-Path $folder 'missing.txt'

    # T-F414: the missing name is a warning (exit 1) and the rest is archived, as in 7-Zip.
    $out = Join-Path $folder 'out.tar.gz'
    $run = Invoke-Pakko @('a', '-ttar.gz', $out, $present, $missing)
    Assert-Smoke ($run.ExitCode -eq 1) "a with a missing name: exit $($run.ExitCode), expected 1: $($run.Text)"
    Assert-Smoke ($run.Text.Contains('pakko: warning:') -and $run.Text.Contains('missing.txt')) "the warning does not name the missing source: $($run.Text)"
    Assert-Smoke ((Invoke-Pakko @('l', '-ba', $out)).Output.Contains('present.txt')) "the archive does not hold present.txt"
    Assert-Smoke ($run.Text -notmatch "Couldn't visit directory|tar\.exe:") "tar.exe's own line is shown: $($run.Text)"
}

Add-SmokeStep 'CLI-025' {
    $folder = Get-StepFolder 'cli025'
    $tree = Join-Path $folder 'tree'
    $outside = Join-Path $folder 'outside'
    New-Item -ItemType Directory -Path (Join-Path $tree 'sub'), $outside | Out-Null
    Set-Content -LiteralPath (Join-Path $tree 'inside.txt') -Value 'inside'
    Set-Content -LiteralPath (Join-Path $outside 'secret.txt') -Value 'outside'
    $link = Join-Path $tree 'sub\link'
    New-Item -ItemType Junction -Path $link -Target $outside | Out-Null

    try {
        $archive = Join-Path $folder 'tree.tar'
        $made = Invoke-Pakko @('a', '-ttar', $archive, $tree)
        Assert-Smoke ($made.ExitCode -eq 1) "a: exit $($made.ExitCode), expected 1 (a skip): $($made.Text)"
        Assert-Smoke ($made.Text -match 'skipped' -and $made.Text.Contains($link)) "a does not name the junction as skipped: $($made.Text)"

        $listed = Invoke-Pakko @('l', $archive)
        Assert-Smoke ($listed.ExitCode -eq 0) "l: exit $($listed.ExitCode) $($listed.Text)"
        Assert-Smoke ($listed.Output -match 'tree/inside\.txt') "the listing lacks tree/inside.txt: $($listed.Output)"
        Assert-Smoke ($listed.Output -notmatch 'secret\.txt|tree/sub/link') "the junction or its target is in the archive: $($listed.Output)"

        $out = Join-Path $folder 'out'
        $extracted = Invoke-Pakko @('x', $archive, "-o$out")
        Assert-Smoke ($extracted.ExitCode -eq 0) "x of Pakko's own archive: exit $($extracted.ExitCode) $($extracted.Text)"
    }
    finally {
        # The link first: a recursive delete of the step folder must not reach its target through it.
        [System.IO.Directory]::Delete($link, $false)
    }
}

# T-F342: the methods 7-Zip names in "7za l -slt" for the entries of a 7z archive (empty files have none).
function Get-SevenZipMethod {
    param([Parameter(Mandatory)][string]$Archive)
    $listed = Invoke-Tool -Exe $Smoke.SevenZip -Arguments @('l', '-slt', $Archive)
    Assert-Smoke ($listed.ExitCode -eq 0) "7za l -slt $(Split-Path -Leaf $Archive): exit $($listed.ExitCode)"
    @($listed.Output -split '\r?\n' | Where-Object { $_ -match '^Method = \S' } | ForEach-Object { ($_ -replace '^Method = ', '') -replace ':.*$', '' } | Sort-Object -Unique)
}

function Test-SevenZipSignature {
    param([Parameter(Mandatory)][string]$Archive)
    $head = [byte[]]::new(6)
    $stream = [System.IO.File]::OpenRead($Archive)
    try { $null = $stream.Read($head, 0, 6) } finally { $stream.Dispose() }
    ($head -join ',') -eq '55,122,188,175,39,28'
}

Add-SmokeStep 'CLI-026' {
    $folder = Get-StepFolder 'cli026'
    if (-not (Test-Path -LiteralPath $Smoke.SevenZip)) { Skip-Smoke 'the vendored 7za.exe is not there' }
    $tree = Get-Fixture Tree
    $name = Split-Path -Leaf $tree
    $expected = Get-TreeHash $tree

    $cases = @(
        @{ File = 'store.7z'; Create = @('-mx=0'); Method = 'Copy' }
        @{ File = 'default.7z'; Create = @(); Method = 'LZMA2' }
        @{ File = 'best.7z'; Create = @('-mx=9'); Method = 'LZMA2' }
    )
    foreach ($case in $cases) {
        $archive = Join-Path $folder $case.File
        $made = Invoke-Pakko (@('a', '-t7z', $archive) + $case.Create + @($tree))
        Assert-Smoke ($made.ExitCode -eq 0) "a -t7z $($case.File): exit $($made.ExitCode) $($made.Text)"
        Assert-Smoke (Test-SevenZipSignature $archive) "$($case.File) does not begin with the 7z signature"

        $reference = Invoke-Tool -Exe $Smoke.SevenZip -Arguments @('t', $archive)
        Assert-Smoke ($reference.ExitCode -eq 0) "7za t $($case.File): exit $($reference.ExitCode)"
        $methods = Get-SevenZipMethod $archive
        Assert-Smoke (($methods -join ',') -eq $case.Method) "$($case.File): 7za names the method(s) '$($methods -join ',')', expected $($case.Method)"

        $listed = Invoke-Pakko @('l', '-sccUTF-8', $archive)
        Assert-Smoke ($listed.ExitCode -eq 0 -and $listed.Output.Contains("$name/sub/$name.txt")) "l $($case.File) does not show the Cyrillic name: $($listed.Text)"

        $out = Join-Path $folder ($case.File + '.out')
        $extracted = Invoke-Pakko @('x', $archive, "-o$out")
        Assert-Smoke ($extracted.ExitCode -eq 0) "x $($case.File): exit $($extracted.ExitCode) $($extracted.Text)"
        Assert-Smoke ((Get-TreeHash (Join-Path $out $name)) -eq $expected) "x $($case.File): the extracted files differ from the sources"
    }
    Assert-Smoke ((Get-Item -LiteralPath (Join-Path $folder 'default.7z')).Length -lt (Get-Item -LiteralPath (Join-Path $folder 'store.7z')).Length) 'the default archive is not smaller than the stored one'
}

Add-SmokeStep 'CLI-027' {
    $folder = Get-StepFolder 'cli027'
    if (-not (Test-Path -LiteralPath $Smoke.SevenZip)) { Skip-Smoke 'the vendored 7za.exe is not there' }
    $tree = Get-Fixture Tree

    $cases = @(
        @{ Switches = @('-m0=lzma'); Method = 'LZMA' }
        @{ Switches = @('-m0=BZip2'); Method = 'BZip2' }
        @{ Switches = @('-m0=deflate'); Method = 'Deflate' }
        @{ Switches = @('-m0=copy'); Method = 'Copy' }
        @{ Switches = @('-m0=bzip2', '-mx=0'); Method = 'Copy' }
    )
    $index = 0
    foreach ($case in $cases) {
        $archive = Join-Path $folder "m$((++$index)).7z"
        $made = Invoke-Pakko (@('a', '-t7z', $archive) + $case.Switches + @($tree))
        Assert-Smoke ($made.ExitCode -eq 0) "a -t7z $($case.Switches -join ' '): exit $($made.ExitCode) $($made.Text)"
        $methods = Get-SevenZipMethod $archive
        Assert-Smoke (($methods -join ',') -eq $case.Method) "$($case.Switches -join ' '): 7za names '$($methods -join ',')', expected $($case.Method)"
        $reference = Invoke-Tool -Exe $Smoke.SevenZip -Arguments @('t', $archive)
        Assert-Smoke ($reference.ExitCode -eq 0) "7za t after $($case.Switches -join ' '): exit $($reference.ExitCode)"
    }

    foreach ($method in 'ppmd', 'zstd') {
        $archive = Join-Path $folder "$method.7z"
        $refused = Invoke-Pakko @('a', '-t7z', "-m0=$method", $archive, $tree)
        Assert-Smoke ($refused.ExitCode -eq 7) "-m0=$method`: exit $($refused.ExitCode), expected 7: $($refused.Text)"
        Assert-Smoke (-not (Test-Path -LiteralPath $archive)) "-m0=$method left a file"
    }
}

Add-SmokeStep 'CLI-028' {
    $folder = Get-StepFolder 'cli028'
    $tree = Get-Fixture Tree

    $cases = @(
        @{ Name = 'locked.7z'; Run = @('-t7z', '-pSmoke-1'); Says = 'encrypt' }
        @{ Name = 'zip.7z'; Run = @('-tzip'); Says = '-tzip' }
        @{ Name = 'seven.zip'; Run = @('-t7z'); Says = '-t7z' }
        @{ Name = 'method.zip'; Run = @('-m0=lzma2'); Says = '-t7z' }
    )
    foreach ($case in $cases) {
        $archive = Join-Path $folder $case.Name
        $refused = Invoke-Pakko (@('a') + $case.Run + @($archive, $tree))
        Assert-Smoke ($refused.ExitCode -eq 7) "a $($case.Run -join ' ') $($case.Name): exit $($refused.ExitCode), expected 7: $($refused.Text)"
        Assert-Smoke ($refused.Text.Contains($case.Says)) "a $($case.Run -join ' ') $($case.Name) does not say '$($case.Says)': $($refused.Text)"
    }
    $left = @(Get-ChildItem -LiteralPath $folder -Force -Name)
    Assert-Smoke ($left.Count -eq 0) "the refused commands left: $($left -join ', ')"
}

Add-SmokeStep 'CLI-029' {
    $info = Invoke-Pakko @('i')
    Assert-Smoke ($info.ExitCode -eq 0) "i: exit $($info.ExitCode) $($info.Text)"
    $line = @($info.Output -split '\r?\n' | Where-Object { $_ -match '^\s+7z\s' })
    Assert-Smoke ($line.Count -eq 1) "i has $($line.Count) lines for 7z: $($info.Output)"
    Assert-Smoke ($line[0] -match 'create, extract, list' -and $line[0] -match '\(supported\)') "the 7z line of i: $($line[0])"
    "7z: $($line[0].Trim())"
}

# T-F397: 'pakko t' on a 7z. tar.exe reads every entry in the sandbox and writes nothing; a 7z
# carries checksums it compares, so a whole one passes with no warning and a changed byte fails.
Add-SmokeStep 'CLI-033' {
    $folder = Get-StepFolder 'cli033'
    $tree = Get-Fixture Tree
    foreach ($method in @('lzma2', 'copy')) {
        $archive = Join-Path $folder "$method.7z"
        $made = Invoke-Pakko @('a', '-t7z', "-m0=$method", $archive, $tree)
        Assert-Smoke ($made.ExitCode -eq 0) "a -t7z -m0=$method`: exit $($made.ExitCode) $($made.Text)"

        $whole = Invoke-Pakko @('t', $archive)
        Assert-Smoke ($whole.ExitCode -eq 0 -and $whole.Error.Trim().Length -eq 0) "t on the whole $method.7z: exit $($whole.ExitCode) $($whole.Text)"

        $flipped = Join-Path $folder "$method-flipped.7z"
        Copy-Item -LiteralPath $archive -Destination $flipped
        Set-DamagedRange -Path $flipped -Offset ([long]((Get-Item -LiteralPath $flipped).Length / 2)) -Count 4
        $damaged = Invoke-Pakko @('t', $flipped)
        Assert-Smoke ($damaged.ExitCode -eq 2 -and $damaged.Error.Contains("$method-flipped.7z")) "t on the damaged $method.7z: exit $($damaged.ExitCode) $($damaged.Text)"

        $cut = Join-Path $folder "$method-cut.7z"
        $bytes = [System.IO.File]::ReadAllBytes($archive)
        [System.IO.File]::WriteAllBytes($cut, $bytes[0..([int]($bytes.Length * 0.6))])
        $truncated = Invoke-Pakko @('t', $cut)
        Assert-Smoke ($truncated.ExitCode -eq 2) "t on the truncated $method.7z: exit $($truncated.ExitCode) $($truncated.Text)"
    }
    Assert-Smoke (@(Get-ChildItem -LiteralPath $folder -Force).Count -eq 6) "t left something behind: $((Get-ChildItem -LiteralPath $folder -Force -Name) -join ', ')"
}

# T-F406: a folder that cannot be made (a file holds its name) is an error with exit code 2, for
# extraction and for a new archive, never the runtime's unhandled-exception crash; the file stays.
Add-SmokeStep 'CLI-036' {
    $folder = Get-StepFolder 'cli036'
    $tree = Get-Fixture Tree
    $blocker = Join-Path $folder 'blocker'
    [System.IO.File]::WriteAllText($blocker, 'keep me')
    $zip = Join-Path $folder 'made.zip'
    $tarGz = Join-Path $folder 'made.tar.gz'
    foreach ($made in @((Invoke-Pakko @('a', $zip, $tree)), (Invoke-Pakko @('a', '-ttar.gz', $tarGz, $tree)))) {
        Assert-Smoke ($made.ExitCode -eq 0) "making the archives: exit $($made.ExitCode) $($made.Text)"
    }

    foreach ($archive in @($zip, $tarGz)) {
        $into = Invoke-Pakko @('x', "-o$blocker", $archive)
        Assert-Smoke ($into.ExitCode -eq 2 -and $into.Error.Contains('pakko: error:') -and -not $into.Error.Contains('Unhandled exception')) "x -o<file> on $(Split-Path -Leaf $archive): exit $($into.ExitCode) $($into.Text)"
    }
    $create = Invoke-Pakko @('a', (Join-Path $blocker 'new.zip'), $tree)
    Assert-Smoke ($create.ExitCode -eq 2 -and -not $create.Error.Contains('Unhandled exception')) "a into a folder that is a file: exit $($create.ExitCode) $($create.Text)"
    Assert-Smoke ([System.IO.File]::ReadAllText($blocker) -eq 'keep me') 'the file holding the folder name changed'
}

# T-F407, T-F408, T-F409, T-F411: the command lines patool and Chocolatey give 7z.exe (docs/CLI.md,
# "Real callers"), on the installed pakko.
Add-SmokeStep 'CLI-037' {
    $folder = Get-StepFolder 'cli037'
    $tree = Get-Fixture Tree
    $zip = Join-Path $folder 'made.zip'
    $made = Invoke-Pakko @('a', $zip, $tree)
    Assert-Smoke ($made.ExitCode -eq 0) "making the ZIP: exit $($made.ExitCode) $($made.Text)"

    $patool = Join-Path $folder 'patool'
    foreach ($line in @(@('x', '-y', '-p-', '-aou', "-o$patool", '--', $zip), @('l', '-y', '-p-', '--', $zip), @('t', '-y', '-p-', '--', $zip))) {
        $run = Invoke-Pakko $line
        Assert-Smoke ($run.ExitCode -eq 0) "patool's $($line[0]): exit $($run.ExitCode) $($run.Text)"
    }
    $sevenZip = Join-Path $folder 'patool.7z'
    $run = Invoke-Pakko @('a', '-y', '-t7z', '-sae', '--', $sevenZip, $tree)
    Assert-Smoke ($run.ExitCode -eq 0 -and (Test-SevenZipSignature $sevenZip)) "patool's a -t7z: exit $($run.ExitCode) $($run.Text)"
    $exact = Join-Path $folder 'no-extension'
    $run = Invoke-Pakko @('a', '-y', '-tzip', '-sae', '--', $exact, $tree)
    Assert-Smoke ($run.ExitCode -eq 0 -and (Test-Path -LiteralPath $exact -PathType Leaf)) "a -sae: exit $($run.ExitCode), the archive is not named exactly as typed"

    $choco = Join-Path $folder 'choco'
    # -sccUTF-8 only so this harness, which reads UTF-8, compares a non-ASCII name exactly. Without it
    # pakko writes the console's code page (T-F238) and 7-Zip the OEM one (docs/CLI.md, Real callers).
    $run = Invoke-Pakko @('x', '-aoa', '-bd', '-bb1', "-o$choco", '-y', '-sccUTF-8', $zip)
    Assert-Smoke ($run.ExitCode -eq 0) "Chocolatey's x: exit $($run.ExitCode) $($run.Text)"
    $named = @($run.Output -split '\r?\n' | Where-Object { $_.StartsWith('- ') } | ForEach-Object { $_.Substring(2) })
    foreach ($name in $named) {
        Assert-Smoke (Test-Path -LiteralPath (Join-Path $choco $name)) "Chocolatey's x names '$name', which is not in the folder"
    }
    foreach ($file in Get-ChildItem -LiteralPath $choco -Recurse -File) {
        $relative = [System.IO.Path]::GetRelativePath($choco, $file.FullName)
        Assert-Smoke ($named -contains $relative) "Chocolatey's x wrote '$relative' without a '- ' line"
    }

    $list = Invoke-Pakko @('l', '-ba', $zip)
    Assert-Smoke ($list.ExitCode -eq 0 -and -not $list.Output.StartsWith('Size')) "l -ba: exit $($list.ExitCode), the header is still there"
    $quiet = Invoke-Pakko @('l', '-bso0', $zip)
    Assert-Smoke ($quiet.ExitCode -eq 0 -and $quiet.Output.Length -eq 0) "l -bso0: exit $($quiet.ExitCode), stdout: $($quiet.Output)"
    $timed = Invoke-Pakko @('t', '-bt', $zip)
    Assert-Smoke ($timed.ExitCode -eq 0 -and $timed.Output.Contains('Global  Time =')) "t -bt: exit $($timed.ExitCode), no time lines"
    $refused = Invoke-Pakko @('x', '-so', '-bse1', $zip)
    Assert-Smoke ($refused.ExitCode -eq 7) "x -so -bse1: exit $($refused.ExitCode), expected 7"
    # T-F411 wave D: -saa is taken now (CLI-040 covers it); two -sa switches are exit 7, as in 7-Zip.
    $refused = Invoke-Pakko @('a', '-sae', '-sas', (Join-Path $folder 'twice'), $tree)
    Assert-Smoke ($refused.ExitCode -eq 7 -and -not (Test-Path -LiteralPath (Join-Path $folder 'twice'))) "a -sae -sas: exit $($refused.ExitCode), expected 7"
}

Add-SmokeStep 'CLI-038' {
    $folder = Get-StepFolder 'cli038'
    $source = Join-Path $folder 'src'
    foreach ($name in @('a.txt', 'b.nsis', 'dir\c.txt', 'dir\sub\d.nsis', 'dir\sub\e.txt', 'Other\f.txt', 'Other\dir\x.nsis')) {
        $path = Join-Path $source $name
        $null = New-Item -ItemType Directory -Force -Path (Split-Path $path)
        Set-Content -LiteralPath $path -Value $name -NoNewline
    }
    # An empty folder is the one folder 'a' writes an entry for (T-F66): -xtd and -xtf see it.
    $null = New-Item -ItemType Directory -Path (Join-Path $source 'empty')
    $zip = Join-Path $folder 'made.zip'
    $made = Invoke-Pakko (@('a', $zip) + @('a.txt', 'b.nsis', 'dir', 'Other', 'empty' | ForEach-Object { Join-Path $source $_ }))
    Assert-Smoke ($made.ExitCode -eq 0) "making the ZIP: exit $($made.ExitCode) $($made.Text)"

    function Get-Relative([string]$Root) {
        @(Get-ChildItem -LiteralPath $Root -Recurse -File | ForEach-Object { [System.IO.Path]::GetRelativePath($Root, $_.FullName) })
    }

    $scoop = Join-Path $folder 'scoop'
    $run = Invoke-Pakko @('x', $zip, "-o$scoop", '-xr!*.nsis', '-y')
    $files = @(Get-Relative $scoop)
    Assert-Smoke ($run.ExitCode -eq 0 -and $files -contains 'dir\c.txt' -and -not ($files -like '*.nsis')) "Scoop's -xr!*.nsis: exit $($run.ExitCode), files: $files"
    $scoopIn = Join-Path $folder 'scoop-in'
    $run = Invoke-Pakko @('x', $zip, "-o$scoopIn", '-ir!dir\*', '-y')
    $files = @(Get-Relative $scoopIn)
    Assert-Smoke ($run.ExitCode -eq 0 -and $files.Count -eq 3 -and -not ($files -notlike 'dir\*')) "Scoop's -ir!dir\*: exit $($run.ExitCode), files: $files"

    $choco = Join-Path $folder 'choco'
    $run = Invoke-Pakko @('x', '-aoa', '-bd', '-bb1', "-o$choco", '-y', $zip, 'dir')
    $files = @(Get-Relative $choco)
    Assert-Smoke ($run.ExitCode -eq 0 -and $files.Count -eq 3 -and -not ($files -notlike 'dir\*')) "Chocolatey's x with a folder: exit $($run.ExitCode), files: $files"
    foreach ($name in @($run.Output -split '\r?\n' | Where-Object { $_.StartsWith('- ') } | ForEach-Object { $_.Substring(2) })) {
        Assert-Smoke (Test-Path -LiteralPath (Join-Path $choco $name)) "Chocolatey's x names '$name', which is not in the folder"
    }

    $list = Join-Path $folder 'names.txt'
    Set-Content -LiteralPath $list -Value "`"a.txt`"`r`n" -NoNewline -Encoding utf8
    foreach ($form in @("@$list", "-i@$list")) {
        $out = Join-Path $folder ('list' + $form.Length)
        $run = Invoke-Pakko @('x', $zip, "-o$out", $form)
        $files = @(Get-Relative $out)
        Assert-Smoke ($run.ExitCode -eq 0 -and $files.Count -eq 1 -and $files[0] -eq 'a.txt') "x $form`: exit $($run.ExitCode), files: $files"
    }

    $none = Join-Path $folder 'none'
    $run = Invoke-Pakko @('x', $zip, "-o$none", 'nothing.zzz')
    Assert-Smoke ($run.ExitCode -eq 0 -and $run.Output.Contains('No files to process') -and -not (Test-Path -LiteralPath $none)) "x nothing.zzz: exit $($run.ExitCode), $($run.Text)"

    $arcs = Join-Path $folder 'arcs'
    $null = New-Item -ItemType Directory -Path $arcs
    Copy-Item -LiteralPath $zip -Destination (Join-Path $arcs 'one.zip')
    Copy-Item -LiteralPath $zip -Destination (Join-Path $arcs 'two.zip')
    $run = Invoke-Pakko @('l', '-ba', (Join-Path $arcs '*.zip'), 'a.txt')
    Assert-Smoke ($run.ExitCode -eq 0 -and @($run.Output -split '\r?\n' | Where-Object { $_ }).Count -eq 2) "l <folder>\*.zip: exit $($run.ExitCode), $($run.Text)"
    $run = Invoke-Pakko @('l', '-ba', '-an', "-ai!$arcs\*.zip", "-ax!$arcs\two.zip", 'a.txt')
    Assert-Smoke ($run.ExitCode -eq 0 -and @($run.Output -split '\r?\n' | Where-Object { $_ }).Count -eq 1) "l -an -ai! -ax!: exit $($run.ExitCode), $($run.Text)"

    $rows = { param($a) @((Invoke-Pakko (@('l', '-ba') + $a + @($zip))).Output -split '\r?\n' | Where-Object { $_ }) }
    $recursive = & $rows @('-r', '-i!*.txt')
    Assert-Smoke ($recursive.Count -eq 4) "l -r -i!*.txt: $($recursive.Count) rows, expected 4"
    Assert-Smoke ((& $rows @('-spd', '-i!*.txt')).Count -eq 0) "l -spd -i!*.txt lists something"
    Assert-Smoke ((& $rows @('-ssc', '-i!A.TXT')).Count -eq 0) "l -ssc -i!A.TXT lists something"
    $utf16 = Join-Path $folder 'utf16.txt'
    [System.IO.File]::WriteAllText($utf16, "b.nsis`r`n", [System.Text.Encoding]::Unicode)
    Assert-Smoke ((& $rows @('-scsUTF-16LE', "-i@$utf16")).Count -eq 1) "l -scsUTF-16LE -i@list: not one row"
    Assert-Smoke (-not ((& $rows @('-xtd')) -match '\tD\t|/$')) "l -xtd lists a folder"
    Assert-Smoke ((& $rows @('-xtf')).Count -ge 1) "l -xtf lists no folder"

    # T-F410 wave B: t filters too, and -stx leaves out a type.
    $tested = Invoke-Pakko @('t', $zip, '-x!*.nsis')
    Assert-Smoke ($tested.ExitCode -eq 0) "t -x!*.nsis: exit $($tested.ExitCode) $($tested.Text)"
    $none = Invoke-Pakko @('t', $zip, 'nothing.zzz')
    Assert-Smoke ($none.ExitCode -eq 0 -and $none.Output.Contains('No files to process')) "t nothing.zzz: exit $($none.ExitCode) $($none.Text)"
    $excluded = Invoke-Pakko @('t', $zip, '-stxzip')
    Assert-Smoke ($excluded.ExitCode -eq 2 -and $excluded.Text.Contains('Cannot open the file as archive')) "t -stxzip: exit $($excluded.ExitCode) $($excluded.Text)"
    $unknown = Invoke-Pakko @('t', $zip, '-stxgz')
    Assert-Smoke ($unknown.ExitCode -eq 2 -and $unknown.Text.Contains('Unsupported archive type')) "t -stxgz: exit $($unknown.ExitCode) $($unknown.Text)"
}

Add-SmokeStep 'CLI-039' {
    # T-F414 and T-F410 wave C: what 'a' archives and under which name, as 7za 26.02 measured.
    $folder = Get-StepFolder 'cli039'
    $tree = Join-Path $folder 'tree'
    foreach ($name in @('t.txt', 'dir\c.txt', 'dir\c.log', 'dir\sub\s.txt')) {
        $path = Join-Path $tree $name
        $null = New-Item -ItemType Directory -Force -Path (Split-Path $path)
        Set-Content -LiteralPath $path -Value $name -NoNewline
    }
    function Get-ZipName([string]$Zip) {
        $archive = [System.IO.Compression.ZipFile]::OpenRead($Zip)
        try { @($archive.Entries | ForEach-Object { $_.FullName } | Sort-Object) } finally { $archive.Dispose() }
    }
    $cases = @(
        @{ Args = @('dir\sub'); Names = @('dir/sub/s.txt') },
        @{ Args = @('.'); Names = @('dir/c.log', 'dir/c.txt', 'dir/sub/s.txt', 't.txt') },
        @{ Args = @('dir', '-xr!*.log'); Names = @('dir/c.txt', 'dir/sub/s.txt') },
        @{ Args = @('*.txt', '-r'); Names = @('dir/c.txt', 'dir/sub/s.txt', 't.txt') },
        @{ Args = @('dir', '*.txt', '-r'); Names = @('dir/c.log', 'dir/c.txt', 'dir/sub/s.txt', 't.txt') },
        @{ Args = @('t.txt', '-i!dir\*.log'); Names = @('dir/c.log', 't.txt') }
    )
    $i = 0
    foreach ($case in $cases) {
        $zip = Join-Path $folder "case$i.zip"
        $i++
        $run = Invoke-Pakko -Arguments (@('a', $zip) + $case.Args) -WorkingDirectory $tree
        $names = if (Test-Path -LiteralPath $zip) { Get-ZipName $zip } else { @() }
        Assert-Smoke ($run.ExitCode -eq 0 -and (($names -join '|') -eq ($case.Names -join '|'))) "a $($case.Args -join ' '): exit $($run.ExitCode), entries: $($names -join ', ') $($run.Text)"
    }

    $zip = Join-Path $folder 'missing.zip'
    $run = Invoke-Pakko -Arguments @('a', $zip, 'missing.txt', 't.txt') -WorkingDirectory $tree
    Assert-Smoke ($run.ExitCode -eq 1 -and $run.Text.Contains('pakko: warning: missing.txt:') -and ((Get-ZipName $zip) -join '|') -eq 't.txt') "a missing.txt t.txt: exit $($run.ExitCode) $($run.Text)"
    $zip = Join-Path $folder 'nothing.zip'
    $run = Invoke-Pakko -Arguments @('a', $zip, 'missing.txt') -WorkingDirectory $tree
    Assert-Smoke ($run.ExitCode -eq 2 -and $run.Text.Contains('nothing to archive') -and -not (Test-Path -LiteralPath $zip)) "a missing.txt: exit $($run.ExitCode) $($run.Text)"

    $tar = Join-Path $folder 'made.tar'
    $run = Invoke-Pakko -Arguments @('a', '-ttar', $tar, 'dir\sub', 'dir', '-xr!*.log') -WorkingDirectory $tree
    $listed = Invoke-Pakko @('l', '-ba', $tar)
    Assert-Smoke ($run.ExitCode -eq 0 -and $listed.Output.Contains('c.txt') -and -not $listed.Output.Contains('c.log')) "a -ttar dir -xr!*.log: exit $($run.ExitCode) $($run.Text) $($listed.Output)"
}

Add-SmokeStep 'CLI-040' {
    # T-F411 wave D: 7-Zip's spellings, as 7za 26.02 measured.
    $folder = Get-StepFolder 'cli040'
    $zip = Join-Path $folder 'in.zip'
    $file = Join-Path $folder 'a.txt'
    Set-Content -LiteralPath $file -Value 'a' -NoNewline
    $made = Invoke-Pakko @('A', '-TZIP', '-MX9', $zip, $file)
    Assert-Smoke ($made.ExitCode -eq 0 -and (Test-Path -LiteralPath $zip)) "A -TZIP -MX9: exit $($made.ExitCode) $($made.Text)"

    $out = Join-Path $folder 'out'
    $run = Invoke-Pakko @('-Y', 'X', $zip, "-O$out")
    Assert-Smoke ($run.ExitCode -eq 0 -and (Test-Path -LiteralPath (Join-Path $out 'a.txt'))) "-Y X -O: exit $($run.ExitCode) $($run.Text)"

    $here = Join-Path $folder 'here'
    $null = New-Item -ItemType Directory -Path $here
    $run = Invoke-Pakko -Arguments @('-y', '--', 'x', $zip) -WorkingDirectory $here
    Assert-Smoke ($run.ExitCode -eq 0 -and (Test-Path -LiteralPath (Join-Path $here 'a.txt'))) "-y -- x: exit $($run.ExitCode) $($run.Text)"

    $run = Invoke-Pakko -Arguments @('a', '-ttar', '-saa', 'n.tar', $file) -WorkingDirectory $folder
    Assert-Smoke ($run.ExitCode -eq 0 -and (Test-Path -LiteralPath (Join-Path $folder 'n.tar.tar'))) "a -saa n.tar: exit $($run.ExitCode) $($run.Text)"

    $first = Join-Path $folder 'first'
    $second = Join-Path $folder 'second'
    $run = Invoke-Pakko @('x', $zip, "-o$first", "-o$second")
    Assert-Smoke ($run.ExitCode -eq 7 -and $run.Text.Contains('Multiple instances for switch') -and -not (Test-Path -LiteralPath $first) -and -not (Test-Path -LiteralPath $second)) "x -o -o: exit $($run.ExitCode) $($run.Text)"
    $run = Invoke-Pakko @('x', $zip, "-o$out", '-AOA')
    Assert-Smoke ($run.ExitCode -eq 7) "x -AOA: exit $($run.ExitCode), expected 7"
}

Add-SmokeStep 'CLI-041' {
    # T-F411 wave E: 7-Zip's switches that Core carries out, as 7za 26.02 measured.
    $folder = Get-StepFolder 'cli041'
    $src = Join-Path $folder 'src'
    $null = New-Item -ItemType Directory -Path (Join-Path $src 'd')
    Set-Content -LiteralPath (Join-Path $src 'a.txt') -Value 'new' -NoNewline
    Set-Content -LiteralPath (Join-Path $src 'd\b.txt') -Value 'b' -NoNewline
    $stamp = [datetime]::new(2020, 1, 1, 10, 0, 0, [DateTimeKind]::Utc)
    foreach ($item in @((Join-Path $src 'a.txt'), (Join-Path $src 'd\b.txt'), (Join-Path $src 'd'), $src)) {
        (Get-Item -LiteralPath $item).LastWriteTimeUtc = $stamp
    }

    $zip = Join-Path $folder 'src.zip'
    $run = Invoke-Pakko -Arguments @('a', '-stl', '-mmt=1', '-ssw', "-w$folder", $zip, 'src') -WorkingDirectory $folder
    Assert-Smoke ($run.ExitCode -eq 0 -and (Get-Item -LiteralPath $zip).LastWriteTimeUtc -eq $stamp) "a -stl -mmt=1 -ssw -w: exit $($run.ExitCode) $($run.Text)"

    $o1 = Join-Path $folder 'o1\src'
    $run = Invoke-Pakko @('x', $zip, "-o$o1", '-spe')
    Assert-Smoke ($run.ExitCode -eq 0 -and (Test-Path -LiteralPath (Join-Path $o1 'a.txt')) -and -not (Test-Path -LiteralPath (Join-Path $o1 'src'))) "x -spe: exit $($run.ExitCode) $($run.Text)"

    $o2 = Join-Path $folder 'o2'
    $null = New-Item -ItemType Directory -Path (Join-Path $o2 'src')
    Set-Content -LiteralPath (Join-Path $o2 'src\a.txt') -Value 'old' -NoNewline
    $run = Invoke-Pakko @('x', $zip, "-o$o2", '-aot')
    $new = Get-Content -LiteralPath (Join-Path $o2 'src\a.txt') -Raw
    $old = Get-Content -LiteralPath (Join-Path $o2 'src\a (1).txt') -Raw -ErrorAction SilentlyContinue
    Assert-Smoke ($run.ExitCode -eq 0 -and $new -eq 'new' -and $old -eq 'old') "x -aot: exit $($run.ExitCode), a.txt '$new', a (1).txt '$old' $($run.Text)"

    $copy = Join-Path $folder 'copy'
    Copy-Item -LiteralPath $src -Destination $copy -Recurse
    $run = Invoke-Pakko @('a', '-sdel', (Join-Path $folder 'copy.zip'), $copy)
    Assert-Smoke ($run.ExitCode -eq 0 -and -not (Test-Path -LiteralPath $copy) -and (Test-Path -LiteralPath (Join-Path $folder 'copy.zip'))) "a -sdel: exit $($run.ExitCode) $($run.Text)"

    $stopped = Join-Path $folder 'stopped.zip'
    $lock = [System.IO.File]::Open((Join-Path $src 'a.txt'), 'Open', 'ReadWrite', 'None')
    try { $run = Invoke-Pakko @('a', '-sse', $stopped, $src) } finally { $lock.Dispose() }
    Assert-Smoke ($run.ExitCode -eq 2 -and $run.Text.Contains('-sse stops at a file') -and -not (Test-Path -LiteralPath $stopped)) "a -sse with a locked file: exit $($run.ExitCode) $($run.Text)"

    $run = Invoke-Pakko @('a', '-ssp', (Join-Path $folder 'ssp.zip'), $src)
    Assert-Smoke ($run.ExitCode -eq 7) "a -ssp: exit $($run.ExitCode), expected 7"
}

Add-SmokeStep 'CLI-044' {
    # T-F441/T-F424: tar.exe lists a name outside the user's ANSI page by best fit, so an archive with
    # an accented name and its plain twin lists one line twice. Built from char codes, never typed
    # glyphs (.claude/rules/text-encoding.md): e-acute collapses on 1251 and 932, a-macron on 1252.
    $folder = Get-StepFolder 'cli044'
    $tarExe = Get-TarExePakko $folder
    $candidates = @(@{ Accent = [char]0xE9; Plain = 'e' }, @{ Accent = [char]0x101; Plain = 'a' })
    $chosen = $null
    foreach ($candidate in $candidates) {
        $accented = "caf$($candidate.Accent).txt"
        $plain = "caf$($candidate.Plain).txt"
        $tar = Join-Path $folder "pair-$([int]$candidate.Accent).tar"
        New-TarFile -Path $tar -Entries @((Get-DotNetDecline), @{ Name = $accented; Content = 'ACCENT' }, @{ Name = $plain; Content = 'PLAIN' })
        $listed = Invoke-Pakko -Exe $tarExe @('l', $tar, '-ba')
        if ($listed.ExitCode -eq 0 -and ([regex]::Matches($listed.Output, [regex]::Escape($plain))).Count -eq 2) {
            $chosen = @{ Tar = $tar; Accented = $accented; Plain = $plain }
            break
        }
    }
    if (-not $chosen) { Skip-Smoke 'this machine''s code page carries both candidate names' }

    $o1 = Join-Path $folder 'o1'
    $run = Invoke-Pakko -Exe $tarExe @('x', $chosen.Tar, "-o$o1", $chosen.Plain)
    $written = @(Get-ChildItem -LiteralPath $o1 -Recurse -File -ErrorAction SilentlyContinue)
    Assert-Smoke ($run.ExitCode -ne 0 -and $run.Text.Contains('tar.exe') -and -not $run.Text.Contains('ZIP') -and $written.Count -eq 0) "x <the collapsed name>: exit $($run.ExitCode), $($written.Count) files $($run.Text)"

    $o2 = Join-Path $folder 'o2'
    $run = Invoke-Pakko -Exe $tarExe @('x', $chosen.Tar, "-o$o2", "-x!$($chosen.Plain)")
    $written = @(Get-ChildItem -LiteralPath $o2 -Recurse -File -ErrorAction SilentlyContinue)
    Assert-Smoke ($run.ExitCode -ne 0 -and $run.Text.Contains('tar.exe') -and -not $run.Text.Contains('ZIP') -and $written.Count -eq 0) "x -x!<the collapsed name>: exit $($run.ExitCode), $($written.Count) files $($run.Text)"

    $o3 = Join-Path $folder 'o3'
    $run = Invoke-Pakko -Exe $tarExe @('x', $chosen.Tar, "-o$o3")
    $accentText = Get-Content -LiteralPath (Join-Path $o3 $chosen.Accented) -Raw -ErrorAction SilentlyContinue
    $plainText = Get-Content -LiteralPath (Join-Path $o3 $chosen.Plain) -Raw -ErrorAction SilentlyContinue
    Assert-Smoke ($run.ExitCode -eq 0 -and $accentText -eq 'ACCENT' -and $plainText -eq 'PLAIN') "x everything: exit $($run.ExitCode), '$accentText' '$plainText' $($run.Text)"

    # T-F443: a folder listed by best fit, with an empty subfolder - only the true folder arrives.
    $trueFolder = $chosen.Accented.Substring(0, $chosen.Accented.Length - 4)
    $folderTar = Join-Path $folder 'folder.tar'
    New-TarFile -Path $folderTar -Entries @(
        (Get-DotNetDecline), @{ Name = "$trueFolder/"; Folder = $true }, @{ Name = "$trueFolder/x.txt"; Content = 'X' }, @{ Name = "$trueFolder/empty/"; Folder = $true })
    $o4 = Join-Path $folder 'o4'
    $run = Invoke-Pakko -Exe $tarExe @('x', $folderTar, "-o$o4")
    $folders = @(Get-ChildItem -LiteralPath $o4 -Recurse -Directory -ErrorAction SilentlyContinue | ForEach-Object { [System.IO.Path]::GetRelativePath($o4, $_.FullName) }) | Sort-Object
    $expected = @($trueFolder, (Join-Path $trueFolder 'empty')) | Sort-Object
    Assert-Smoke ($run.ExitCode -eq 0 -and ($folders -join '|') -ceq ($expected -join '|')) "x a best-fit folder: exit $($run.ExitCode), folders '$($folders -join '|')' $($run.Text)"
    "$($chosen.Plain) twice in the listing; selection and filter refused, everything extracted, no folder twin"
}

Add-SmokeStep 'CLI-045' {
    # T-F442: read-only formats tar.exe opens, each expected by what this tar.exe reads (pakko i).
    $folder = Get-StepFolder 'cli045'
    $tarExe = Join-Path $env:SystemRoot 'System32\tar.exe'
    $src = Join-Path $folder 'src'
    New-Item -ItemType Directory -Path $src -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $src 'a.txt') -Value 'alpha' -NoNewline -Encoding ascii

    $info = Invoke-Pakko @('i')
    $lines = @{}
    foreach ($name in 'iso', 'cab', 'cpio', 'ar (.deb)', 'tar.Z', 'tar.lz') {
        $line = ($info.Output -split "`r?`n") | Where-Object { $_.TrimStart().StartsWith($name + ' ') } | Select-Object -First 1
        Assert-Smoke ($null -ne $line) "i has no '$name' line: $($info.Output)"
        $lines[$name] = $line
    }
    $reads = { param($name) $lines[$name] -match '\bsupported' -and $lines[$name] -notmatch 'not supported' }

    $samples = @(
        @{ Line = 'iso'; File = 'a.iso'; Args = @('--format=iso9660', '-cf') },
        @{ Line = 'cpio'; File = 'a.cpio'; Args = @('--format=newc', '-cf') },
        @{ Line = 'ar (.deb)'; File = 'a.ar'; Args = @('--format=ar', '-cf') },
        @{ Line = 'tar.Z'; File = 'a.tar.Z'; Args = @('-cZf') },
        @{ Line = 'tar.lz'; File = 'a.tar.lz'; Args = @('--lzip', '-cf') })
    foreach ($sample in $samples) {
        $archive = Join-Path $folder $sample.File
        Push-Location $src
        try { & $tarExe @($sample.Args + @($archive, 'a.txt')) 2>$null | Out-Null } finally { Pop-Location }
        if (-not (Test-Path -LiteralPath $archive)) {
            Assert-Smoke (-not (& $reads $sample.Line)) "$($sample.File): this tar.exe reads it but could not write it"
            continue
        }
        $out = Join-Path $folder ('o-' + $sample.File)
        $x = Invoke-Pakko @('x', $archive, "-o$out")
        $text = Get-Content -LiteralPath (Join-Path $out 'a.txt') -Raw -ErrorAction SilentlyContinue
        if (& $reads $sample.Line) {
            $l = Invoke-Pakko @('l', $archive, '-ba')
            $t = Invoke-Pakko @('t', $archive)
            Assert-Smoke ($x.ExitCode -eq 0 -and $text -eq 'alpha' -and $l.ExitCode -eq 0 -and $l.Output.Contains('a.txt') -and $t.ExitCode -le 1) "$($sample.File): x $($x.ExitCode) '$text', l $($l.ExitCode), t $($t.ExitCode) $($x.Text) $($t.Text)"
        } else {
            Assert-Smoke ($x.ExitCode -ne 0 -and -not (Test-Path -LiteralPath (Join-Path $out 'a.txt'))) "$($sample.File) on a tar.exe that does not read it: exit $($x.ExitCode) $($x.Text)"
        }
    }

    $cab = Join-Path $folder 'a.cab'
    $ddf = Join-Path $folder 'a.ddf'
    Set-Content -LiteralPath $ddf -Encoding ascii -Value @(
        '.Set CabinetNameTemplate=a.cab', ".Set DiskDirectoryTemplate=$folder", '.Set InfFileName=NUL', '.Set RptFileName=NUL', "`"$(Join-Path $src 'a.txt')`" a.txt")
    & (Join-Path $env:SystemRoot 'System32\makecab.exe') /F $ddf | Out-Null
    $out = Join-Path $folder 'o-cab'
    $x = Invoke-Pakko @('x', $cab, "-o$out")
    $text = Get-Content -LiteralPath (Join-Path $out 'a.txt') -Raw -ErrorAction SilentlyContinue
    if (& $reads 'cab') {
        Assert-Smoke ($x.ExitCode -eq 0 -and $text -eq 'alpha') "a.cab: exit $($x.ExitCode) '$text' $($x.Text)"
    } else {
        Assert-Smoke ($x.ExitCode -ne 0 -and $null -eq $text) "a.cab on a tar.exe that does not read it: exit $($x.ExitCode)"
    }
    $out = Join-Path $folder 'o-stx'
    $x = Invoke-Pakko @('x', $cab, "-o$out", '-stxcab')
    Assert-Smoke ($x.ExitCode -ne 0 -and -not (Test-Path -LiteralPath (Join-Path $out 'a.txt'))) "x -stxcab: exit $($x.ExitCode) $($x.Text)"

    # A UDF descriptor patched in after the ISO 9660 ones: libarchive would read only the stub.
    $iso = Join-Path $folder 'a.iso'
    if (Test-Path -LiteralPath $iso) {
        $bytes = [System.IO.File]::ReadAllBytes($iso)
        $sector = 16
        while ([System.Text.Encoding]::ASCII.GetString($bytes, $sector * 2048 + 1, 5) -eq 'CD001') { $sector++ }
        foreach ($id in 'BEA01', 'NSR02', 'TEA01') {
            [Array]::Clear($bytes, $sector * 2048, 2048)
            [System.Text.Encoding]::ASCII.GetBytes($id).CopyTo($bytes, $sector * 2048 + 1)
            $bytes[$sector * 2048 + 6] = 1
            $sector++
        }
        $udf = Join-Path $folder 'udf.iso'
        [System.IO.File]::WriteAllBytes($udf, $bytes)
        $out = Join-Path $folder 'o-udf'
        $x = Invoke-Pakko @('x', $udf, "-o$out")
        Assert-Smoke ($x.ExitCode -ne 0 -and $x.Text.Contains('UDF') -and -not (Test-Path -LiteralPath (Join-Path $out 'a.txt'))) "x udf.iso: exit $($x.ExitCode) $($x.Text)"
        # T-F457: -stxudf is a type 7-Zip knows; the image is left out, not refused as unknown.
        $x = Invoke-Pakko @('x', $udf, "-o$out", '-stxudf')
        Assert-Smoke ($x.ExitCode -eq 2 -and $x.Text.Contains('Cannot open the file as archive')) "x -stxudf: exit $($x.ExitCode) $($x.Text)"

        # T-F457: an ISO inside gzip comes out as the image, which then takes the bare image's checks.
        $isoGz = Join-Path $folder 'a.iso.gz'
        $output = [System.IO.File]::Create($isoGz)
        try {
            $gzip = [System.IO.Compression.GZipStream]::new($output, [System.IO.Compression.CompressionLevel]::Optimal)
            try { $gzip.Write([System.IO.File]::ReadAllBytes($iso)) } finally { $gzip.Dispose() }
        } finally { $output.Dispose() }
        $out = Join-Path $folder 'o-isogz'
        $x = Invoke-Pakko @('x', $isoGz, "-o$out")
        $image = Join-Path $out 'a.iso'
        $same = (Test-Path -LiteralPath $image) -and ((Get-FileHash -LiteralPath $image).Hash -eq (Get-FileHash -LiteralPath $iso).Hash)
        Assert-Smoke ($x.ExitCode -eq 0 -and $same) "x a.iso.gz: exit $($x.ExitCode) image same: $same $($x.Text)"
    }

    # T-F457: Slackware's .tlz is tar.lzma.
    $tlz = Join-Path $folder 's.tlz'
    Push-Location $src
    try { & $tarExe --lzma -cf $tlz a.txt 2>$null | Out-Null } finally { Pop-Location }
    if (Test-Path -LiteralPath $tlz) {
        $out = Join-Path $folder 'o-tlz'
        $x = Invoke-Pakko @('x', $tlz, "-o$out")
        $text = Get-Content -LiteralPath (Join-Path $out 'a.txt') -Raw -ErrorAction SilentlyContinue
        Assert-Smoke ($x.ExitCode -eq 0 -and $text -eq 'alpha') "s.tlz (tar.lzma): exit $($x.ExitCode) '$text' $($x.Text)"
    }
}

Add-SmokeStep 'CLI-046' {
    # T-F455: folder entries stored without a trailing '/' (type-5 headers "emptydir" and "full").
    $folder = Get-StepFolder 'cli046'
    $tar = Join-Path $folder 'noslash.tar'
    New-TarFile -Path $tar -Entries @(
        @{ Name = 'emptydir'; Folder = $true }, @{ Name = 'full'; Folder = $true }, @{ Name = 'full/x.txt'; Content = 'X' })
    $o1 = Join-Path $folder 'o1'
    $run = Invoke-Pakko @('x', $tar, "-o$o1")
    $items = @(Get-ChildItem -LiteralPath $o1 -Recurse -ErrorAction SilentlyContinue | ForEach-Object { [System.IO.Path]::GetRelativePath($o1, $_.FullName) }) | Sort-Object
    Assert-Smoke ($run.ExitCode -eq 0 -and ($items -join '|') -ceq 'emptydir|full|full\x.txt') "x everything: exit $($run.ExitCode), '$($items -join '|')' $($run.Text)"
    $o2 = Join-Path $folder 'o2'
    $run = Invoke-Pakko @('x', $tar, "-o$o2", 'emptydir')
    $items = @(Get-ChildItem -LiteralPath $o2 -Recurse -ErrorAction SilentlyContinue | ForEach-Object { $_.Name })
    Assert-Smoke ($run.ExitCode -eq 0 -and ($items -join '|') -ceq 'emptydir') "x emptydir: exit $($run.ExitCode), '$($items -join '|')' $($run.Text)"
    'both folders arrive; the empty one also alone'
}

Add-SmokeStep 'CLI-047' {
    # T-F460/T-F454: folders whose names end in a space or a dot - implicit, explicit, and both.
    $folder = Get-StepFolder 'cli047'
    $cases = @(
        @{ Name = 'implicit-space'; Entries = @(@{ Name = 'd /x.txt'; Content = 'X' }) },
        @{ Name = 'explicit-space'; Entries = @(@{ Name = 'd /'; Folder = $true }, @{ Name = 'd /x.txt'; Content = 'X' }) },
        @{ Name = 'implicit-dot-space'; Entries = @(@{ Name = 'd. /x.txt'; Content = 'X' }) },
        @{ Name = 'explicit-dot'; Entries = @(@{ Name = 'd./'; Folder = $true }, @{ Name = 'd./x.txt'; Content = 'X' }) })
    foreach ($case in $cases) {
        $tar = Join-Path $folder "$($case.Name).tar"
        New-TarFile -Path $tar -Entries $case.Entries
        $out = Join-Path $folder "o-$($case.Name)"
        $run = Invoke-Pakko @('x', $tar, "-o$out")
        $text = Get-Content -LiteralPath (Join-Path $out 'd\x.txt') -Raw -ErrorAction SilentlyContinue
        Assert-Smoke ($run.ExitCode -eq 0 -and $text -eq 'X') "x $($case.Name): exit $($run.ExitCode), d\x.txt '$text' $($run.Text)"
    }
    'every case delivers d\x.txt'
}
Add-SmokeStep 'CLI-048' {
    # T-F462: every listed file is accounted for - extracted, kept apart, or reported; never lost silently.
    $folder = Get-StepFolder 'cli048'
    $tarExe = Get-TarExePakko $folder
    $tar = Join-Path $folder 'three.tar'
    New-TarFile -Path $tar -Entries @((Get-DotNetDecline), @{ Name = 'x.txt'; Content = 'one' }, @{ Name = 'x.txt'; Content = 'two' }, @{ Name = 'x.txt'; Content = 'three' })
    $o1 = Join-Path $folder 'o1'
    $run = Invoke-Pakko -Exe $tarExe @('x', $tar, "-o$o1", '-aou')
    $texts = @(Get-ChildItem -LiteralPath $o1 -File -ErrorAction SilentlyContinue | ForEach-Object { Get-Content -LiteralPath $_.FullName -Raw }) | Sort-Object
    Assert-Smoke ($run.ExitCode -le 1 -and ($texts -join '|') -ceq 'one|three' -and $run.Text.Contains('not extracted (1)')) "three copies through tar.exe: exit $($run.ExitCode), '$($texts -join '|')' $($run.Text)"

    # T-F470: the helper writes each copy apart, so every copy meets the conflict rule.
    $o5 = Join-Path $folder 'o5'
    $run = Invoke-Pakko @('x', $tar, "-o$o5", '-aou')
    $texts = @(Get-ChildItem -LiteralPath $o5 -File -ErrorAction SilentlyContinue | ForEach-Object { Get-Content -LiteralPath $_.FullName -Raw }) | Sort-Object
    Assert-Smoke ($run.ExitCode -eq 0 -and ($texts -join '|') -ceq 'one|three|two') "three copies through the helper: exit $($run.ExitCode), '$($texts -join '|')' $($run.Text)"

    # tar.exe replaces the file "x" with the folder "x/" after it and exits 0: the file is lost.
    $shadow = Join-Path $folder 'shadow.tar'
    New-TarFile -Path $shadow -Entries @((Get-DotNetDecline), @{ Name = 'x'; Content = 'file' }, @{ Name = 'x/'; Folder = $true }, @{ Name = 'y.txt'; Content = 'y' })
    $o3 = Join-Path $folder 'o3'
    $run = Invoke-Pakko -Exe $tarExe @('x', $shadow, "-o$o3")
    $written = @(Get-ChildItem -LiteralPath $o3 -Recurse -File -ErrorAction SilentlyContinue)
    Assert-Smoke ($run.ExitCode -eq 2 -and $run.Text.Contains('1 of 2') -and $written.Count -eq 0) "file under a folder of its name: exit $($run.ExitCode), $($written.Count) written $($run.Text)"

    # Built from char codes, as CLI-044 does: e-acute collapses on 1251 and 932, a-macron on 1252.
    $chosen = $null
    foreach ($candidate in @(@{ Accent = [char]0xE9; Plain = 'e' }, @{ Accent = [char]0x101; Plain = 'a' })) {
        $accented = "caf$($candidate.Accent).txt"
        $twice = Join-Path $folder "twice-$([int]$candidate.Accent).tar"
        New-TarFile -Path $twice -Entries @((Get-DotNetDecline), @{ Name = $accented; Content = 'first' }, @{ Name = $accented; Content = 'last' })
        $listed = Invoke-Pakko -Exe $tarExe @('l', $twice, '-ba')
        if ($listed.ExitCode -eq 0 -and ([regex]::Matches($listed.Output, [regex]::Escape("caf$($candidate.Plain).txt"))).Count -eq 2) { $chosen = $twice; break }
    }
    if (-not $chosen) { 'three copies and a shadowed file accounted for; this code page carries both accented candidates'; return }
    $o2 = Join-Path $folder 'o2'
    $run = Invoke-Pakko -Exe $tarExe @('x', $chosen, "-o$o2")
    $written = @(Get-ChildItem -LiteralPath $o2 -Recurse -File -ErrorAction SilentlyContinue)
    Assert-Smoke ($run.ExitCode -eq 2 -and $run.Text.Contains('1 of 2') -and $written.Count -eq 0) "accented twice: exit $($run.ExitCode), $($written.Count) written $($run.Text)"
    'three copies and a shadowed file accounted for; the accented name stored twice fails naming 1 of 2, nothing written'
}

Add-SmokeStep 'CLI-049' {
    # T-F463: tar.exe writes "a.txt." and "a.txt " as they are; both reach the destination, the trimmed one numbered.
    $folder = Get-StepFolder 'cli049'
    foreach ($name in 'a.txt.', 'a.txt ') {
        $code = [int][char]$name[-1]
        $tar = Join-Path $folder "trim$code.tar"
        New-TarFile -Path $tar -Entries @(@{ Name = 'a.txt'; Content = 'fine' }, @{ Name = $name; Content = 'other' })
        $o = Join-Path $folder "o$code"
        $run = Invoke-Pakko @('x', $tar, "-o$o")
        $texts = @(Get-ChildItem -LiteralPath $o -File -ErrorAction SilentlyContinue | Sort-Object Name | ForEach-Object { "$($_.Name)=$(Get-Content -LiteralPath $_.FullName -Raw)" })
        Assert-Smoke ($run.ExitCode -eq 0 -and ($texts -join '|') -ceq 'a (1).txt=other|a.txt=fine') "'$name': exit $($run.ExitCode), '$($texts -join '|')' $($run.Text)"
    }
    'a.txt. and a.txt beside a.txt both extracted, the trimmed one numbered'
}

# T-F470: on a native x64 or ARM64 Windows (T-F562) with a measured libarchive the tar-family reader is the archive
# helper over archiveint.dll, and names outside the ANSI page arrive exactly (tar.exe lists them
# by best fit, CLI-044). Pakko's own 'a -ttar' refuses such names, so the archive is written here,
# each name in a pax 'path' record (UTF-8).
Add-SmokeStep 'CLI-050' {
    $info = Invoke-Pakko @('i')
    $line = @($info.Output -split '\r?\n' | Where-Object { $_ -match '^tar-family reader:' })
    Assert-Smoke ($info.ExitCode -eq 0 -and $line.Count -eq 1) "i: exit $($info.ExitCode), $($line.Count) reader lines: $($info.Text)"
    Assert-Smoke ($line[0] -match '^tar-family reader: archive helper; archiveint\.dll: libarchive 3\.[5-8]\.\d+.*; the probe passed$') "the reader line of i: $($line[0])"

    $folder = Get-StepFolder 'cli050'
    # Japanese, Greek, Hebrew and an emoji (a surrogate pair): none is on a Western or Cyrillic page.
    $names = @(
        ([string][char]0x65E5 + [char]0x672C + [char]0x8A9E + '.txt')
        ([string][char]0x0395 + [char]0x03BB + [char]0x03BB + [char]0x03B7 + [char]0x03BD + '.txt')
        ([string][char]0x05E2 + [char]0x05D1 + [char]0x05E8 + '.txt')
        ('emoji-' + [char]::ConvertFromUtf32(0x1F600) + '.txt')
    )
    $entries = @()
    for ($i = 0; $i -lt $names.Count; $i++) {
        $body = " path=$($names[$i])`n"
        $length = [System.Text.Encoding]::UTF8.GetByteCount($body)
        $digits = "$length".Length
        while ("$($length + $digits)".Length -ne $digits) { $digits++ }
        $entries += @{ Name = "PaxHeaders/$i"; Type = 'x'; Content = "$($length + $digits)$body" }
        $entries += @{ Name = "plain$i.txt"; Content = "content of $($names[$i])" }
    }
    $tar = Join-Path $folder 'names.tar'
    New-TarFile -Path $tar -Entries $entries

    $list = Invoke-Pakko @('l', '-sccUTF-8', $tar)
    Assert-Smoke ($list.ExitCode -eq 0) "l: exit $($list.ExitCode) $($list.Text)"
    foreach ($name in $names) { Assert-Smoke ($list.Output.Contains($name)) "l does not show $name exactly: $($list.Output)" }

    $o = Join-Path $folder 'o'
    $run = Invoke-Pakko @('x', $tar, "-o$o")
    $texts = @(Get-ChildItem -LiteralPath $o -File -ErrorAction SilentlyContinue | Sort-Object Name | ForEach-Object { "$($_.Name)=$([System.IO.File]::ReadAllText($_.FullName))" })
    $expected = @($names | Sort-Object | ForEach-Object { "$_=content of $_" })
    Assert-Smoke ($run.ExitCode -eq 0 -and ($texts -join '|') -ceq ($expected -join '|')) "x: exit $($run.ExitCode), '$($texts -join '|')' $($run.Text)"
    "$($line[0]); $($names.Count) names outside the ANSI page listed and extracted exactly"
}

# T-F470: without the helper beside it Pakko reads tar-family archives through tar.exe, quietly.
# A copy of pakko.exe alone in a folder stands in for a build with no helper (an x64 pakko emulated on
# ARM64 takes the same path through its own check, covered by ArchiveintGateTests).
Add-SmokeStep 'CLI-051' {
    $folder = Get-StepFolder 'cli051'
    $alone = Join-Path $folder 'bin\pakko.exe'
    $null = [System.IO.Directory]::CreateDirectory((Split-Path $alone))
    Copy-Item -LiteralPath $Smoke.Pakko -Destination $alone
    $info = Invoke-Tool -Exe $alone -Arguments @('i')
    $line = @($info.Output -split '\r?\n' | Where-Object { $_ -match '^tar-family reader:' })
    Assert-Smoke ($info.ExitCode -eq 0 -and $line.Count -eq 1) "i: exit $($info.ExitCode), $($line.Count) reader lines: $($info.Text)"
    Assert-Smoke ($line[0] -ceq 'tar-family reader: tar.exe; archiveint.dll: not probed; no archive helper beside Pakko') "the reader line of i: $($line[0])"

    $tar = Join-Path $folder 'plain.tar'
    New-TarFile -Path $tar -Entries @(@{ Name = 'd/a.txt'; Content = 'A' }, @{ Name = 'b.txt'; Content = 'B' })
    $o = Join-Path $folder 'o'
    $run = Invoke-Tool -Exe $alone -Arguments @('x', $tar, "-o$o")
    $texts = @(Get-ChildItem -LiteralPath $o -File -Recurse -ErrorAction SilentlyContinue | Sort-Object FullName | ForEach-Object { "$($_.FullName.Substring($o.Length + 1))=$([System.IO.File]::ReadAllText($_.FullName))" })
    Assert-Smoke ($run.ExitCode -eq 0 -and ($texts -join '|') -ceq 'b.txt=B|d\a.txt=A') "x through tar.exe: exit $($run.ExitCode), '$($texts -join '|')' $($run.Text)"
    $test = Invoke-Tool -Exe $alone -Arguments @('t', $tar)
    Assert-Smoke ($test.ExitCode -le 1) "t through tar.exe: exit $($test.ExitCode) $($test.Text)"
    "$($line[0]); a tar extracted and tested through tar.exe"
}

Add-SmokeStep 'CLI-052' {
    $folder = Get-StepFolder 'cli052'
    $many = Get-Fixture Many
    $hashes = foreach ($run in @('a1', 'a2', 'f1', 'f2')) {
        $zip = Join-Path $folder "$run.zip"
        $switches = if ($run -like 'f*') { @('-mx1') } else { @() }
        $null = Assert-Exit (Invoke-Pakko (@('a') + $switches + @($zip, $many))) "pakko a $run"
        Get-Sha256 $zip
    }
    Assert-Smoke ($hashes[0] -eq $hashes[1]) "two pakko a of the same folder differ: $($hashes[0]) $($hashes[1])"
    Assert-Smoke ($hashes[2] -eq $hashes[3]) "two pakko a -mx1 of the same folder differ: $($hashes[2]) $($hashes[3])"
    'both pairs byte-identical'
}

# T-F475: a device name as the archive. On Windows 10 and Server 2022 "CON.zip" in any folder is
# the console, and a folder "x\CON" is too; on Windows 11 both are ordinary names.
Add-SmokeStep 'CLI-053' {
    $results = foreach ($case in @(@('a', 'CON.zip', 'b.txt'), @('a', '-sae', 'x\CON\o.zip', 'b.txt'))) {
        $folder = Get-StepFolder ('cli053-' + [guid]::NewGuid().ToString('N').Substring(0, 6))
        [System.IO.File]::WriteAllText((Join-Path $folder 'b.txt'), 'B')
        $run = Invoke-Pakko $case -WorkingDirectory $folder
        $archive = Join-Path $folder $case[-2]
        $device = [System.IO.Path]::GetFullPath($archive).StartsWith('\\.\') -or
            [System.IO.Path]::GetFullPath([System.IO.Path]::GetDirectoryName($archive)).StartsWith('\\.\')
        Assert-Smoke ($run.Text -notmatch 'Exception|Unexpected error') "pakko $($case -join ' '): $($run.Text)"
        $names = @([System.IO.Directory]::EnumerateFileSystemEntries('\\?\' + $folder, '*', 'AllDirectories') | ForEach-Object { [System.IO.Path]::GetFileName($_) })
        if ($device) {
            Assert-Smoke ($run.ExitCode -eq 2) "pakko $($case -join ' '): a device here, exit $($run.ExitCode) $($run.Text)"
            Assert-Smoke (($names -join ',') -eq 'b.txt') "pakko $($case -join ' '): left $($names -join ',')"
            "$($case[-2]): a device here, refused"
        }
        else {
            Assert-Smoke ($run.ExitCode -eq 0) "pakko $($case -join ' '): exit $($run.ExitCode) $($run.Text)"
            Assert-Smoke ([System.IO.File]::Exists('\\?\' + $archive)) "pakko $($case -join ' '): no archive"
            "$($case[-2]): an ordinary file here, written"
        }
    }
    $results -join '; '
}

# T-F509: a folder holding "a.txt " (made through \\?\) beside "a.txt". Its plain path is the twin's.
# T-F531: ZIP reads it by its \\?\ path, so the archive holds both, each with its own bytes; -sdel keeps
# the folder (extracting cannot give the name back) and says why.
Add-SmokeStep 'CLI-054' {
    $folder = Get-StepFolder 'cli054'
    $source = Join-Path $folder 'tw'
    $null = [System.IO.Directory]::CreateDirectory($source)
    [System.IO.File]::WriteAllText('\\?\' + (Join-Path $source 'a.txt '), 'SPACED')
    [System.IO.File]::WriteAllText((Join-Path $source 'a.txt'), 'TWIN')
    $zip = Join-Path $folder 'tw.zip'
    $run = Invoke-Pakko @('a', '-sdel', $zip, $source)
    Assert-Smoke ($run.ExitCode -eq 1) "pakko a -sdel: exit $($run.ExitCode) $($run.Text)"
    Assert-Smoke ($run.Text -match '-sdel kept' -and $run.Text -match 'ends in a space or a dot') "no reason for the kept folder: $($run.Text)"
    Assert-Smoke ([System.IO.File]::ReadAllText('\\?\' + (Join-Path $source 'a.txt ')) -eq 'SPACED') 'the spaced file changed or went'
    Assert-Smoke ([System.IO.File]::ReadAllText((Join-Path $source 'a.txt')) -eq 'TWIN') 'the twin changed or went'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($zip)
    try {
        $entries = @($archive.Entries | Sort-Object FullName | ForEach-Object {
            $reader = [System.IO.StreamReader]::new($_.Open())
            try { "$($_.FullName)=$($reader.ReadToEnd())" } finally { $reader.Dispose() }
        })
    } finally { $archive.Dispose() }
    Assert-Smoke (($entries -join ',') -ceq 'tw/a.txt=TWIN,tw/a.txt =SPACED') "archive entries: $($entries -join ',')"
    [System.IO.File]::Delete('\\?\' + (Join-Path $source 'a.txt '))
    'exit 1, -sdel kept the folder with why; both files kept; the archive holds each under its own name with its own bytes'
}

# T-F531: the source typed as \\?\ names the file itself. ZIP archives its own bytes; -sdel keeps it;
# tar.gz refuses it (tar.exe cannot read such a name). The twin is never touched.
Add-SmokeStep 'CLI-070' {
    $folder = Get-StepFolder 'cli070'
    $named = '\\?\' + (Join-Path $folder 'a.txt ')
    [System.IO.File]::WriteAllText($named, 'SPACED')
    [System.IO.File]::WriteAllText((Join-Path $folder 'a.txt'), 'TWIN')
    $zip = Join-Path $folder 'lt.zip'
    $run = Invoke-Pakko @('a', '-sdel', $zip, $named)
    Assert-Smoke ($run.ExitCode -eq 1) "pakko a -sdel zip: exit $($run.ExitCode) $($run.Text)"
    Assert-Smoke ($run.Text -match '-sdel kept') "no reason for the kept source: $($run.Text)"
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($zip)
    try {
        $entries = @($archive.Entries | ForEach-Object {
            $reader = [System.IO.StreamReader]::new($_.Open())
            try { "$($_.FullName)=$($reader.ReadToEnd())" } finally { $reader.Dispose() }
        })
    } finally { $archive.Dispose() }
    Assert-Smoke (($entries -join ',') -ceq 'a.txt =SPACED') "archive entries: $($entries -join ',')"
    $tgz = Join-Path $folder 'lt.tar.gz'
    $tar = Invoke-Pakko @('a', '-ttar.gz', '-sdel', $tgz, $named)
    Assert-Smoke ($tar.ExitCode -eq 2) "pakko a -sdel tar.gz: exit $($tar.ExitCode) $($tar.Text)"
    Assert-Smoke ($tar.Text -match 'ends in a space or a dot') "no refusal for tar.gz: $($tar.Text)"
    Assert-Smoke ([System.IO.File]::ReadAllText($named) -eq 'SPACED') 'the spaced file changed or went'
    Assert-Smoke ([System.IO.File]::ReadAllText((Join-Path $folder 'a.txt')) -eq 'TWIN') 'the twin changed or went'
    [System.IO.File]::Delete($named)
    'zip: exit 1, its own bytes, kept with why; tar.gz refused, exit 2; the twin untouched'
}

# T-F558: an archive Windows opens as a device is refused as not found, not read. A zip named "NUL"
# (made through \\?\) is the null device by its plain path everywhere; "CON.zip" is the console on
# Windows 10 and Server 2022 (reading it blocked) and a file on Windows 11; a pipe is never read.
Add-SmokeStep 'CLI-071' {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $folder = Get-StepFolder 'cli071'
    $results = foreach ($name in @('NUL', 'CON.zip')) {
        $zip = [System.IO.Compression.ZipFile]::Open('\\?\' + (Join-Path $folder $name), 'Create')
        try {
            $writer = [System.IO.StreamWriter]::new($zip.CreateEntry('b.txt').Open())
            try { $writer.Write('B') } finally { $writer.Dispose() }
        } finally { $zip.Dispose() }
        $out = Join-Path $folder ('out-' + $name.Replace('.', '-'))
        $run = Invoke-Pakko @('x', "-o$out", $name) -WorkingDirectory $folder -TimeoutSeconds 120
        Assert-Smoke ($run.Text -notmatch 'Exception|Unexpected error') "pakko x ${name}: $($run.Text)"
        if ([System.IO.Path]::GetFullPath((Join-Path $folder $name)).StartsWith('\\.\')) {
            Assert-Smoke ($run.ExitCode -eq 2 -and $run.Text -match 'does not exist') "pakko x ${name}: a device here, exit $($run.ExitCode) $($run.Text)"
            Assert-Smoke (-not [System.IO.Directory]::Exists($out)) "pakko x ${name}: wrote $out"
            "${name}: a device here, refused"
        }
        else {
            Assert-Smoke ($run.ExitCode -eq 0) "pakko x ${name}: exit $($run.ExitCode) $($run.Text)"
            Assert-Smoke ([System.IO.File]::ReadAllText((Join-Path $out 'b.txt')) -eq 'B') "pakko x ${name}: no b.txt"
            "${name}: a file here, extracted"
        }
        [System.IO.File]::Delete('\\?\' + (Join-Path $folder $name))
    }
    $pipe = Invoke-Pakko @('t', '\\.\pipe\pakko-smoke-cli071') -TimeoutSeconds 120
    Assert-Smoke ($pipe.ExitCode -eq 2 -and $pipe.Text -match 'does not exist') "pakko t on a pipe: exit $($pipe.ExitCode) $($pipe.Text)"
    ($results + 'a pipe: refused') -join '; '
}

# T-F561: a ZIP written to a stream it cannot seek puts each entry's sizes after the data; inside a
# gzip it reaches tar.exe, which lists such an entry as 0 bytes. The run is stopped past what it declares.
Add-SmokeStep 'CLI-073' {
    Add-Type -AssemblyName System.IO.Compression
    $folder = Get-StepFolder 'cli073'
    $archive = Join-Path $folder 'streamed.zip.gz'
    $file = [System.IO.File]::Create($archive)
    try {
        $gzip = [System.IO.Compression.GZipStream]::new($file, [System.IO.Compression.CompressionLevel]::Optimal)
        try {
            $zip = [System.IO.Compression.ZipArchive]::new($gzip, [System.IO.Compression.ZipArchiveMode]::Create)
            try {
                $entry = $zip.CreateEntry('big.bin').Open()
                try {
                    $zeros = [byte[]]::new(1MB)
                    foreach ($i in 1..64) { $entry.Write($zeros, 0, $zeros.Length) }
                } finally { $entry.Dispose() }
            } finally { $zip.Dispose() }
        } finally { $gzip.Dispose() }
    } finally { $file.Dispose() }
    $out = Join-Path $folder 'out'
    $x = Invoke-Pakko @('x', "-o$out", $archive) -TimeoutSeconds 120
    Assert-Smoke ($x.ExitCode -ne 0 -and $x.Text -match 'larger than its declared size') "pakko x: exit $($x.ExitCode) $($x.Text)"
    Assert-Smoke (-not [System.IO.Directory]::Exists($out) -or @([System.IO.Directory]::GetFiles($out, '*', 'AllDirectories')).Count -eq 0) "pakko x wrote into $out"
    $t = Invoke-Pakko @('t', $archive) -TimeoutSeconds 120
    Assert-Smoke ($t.ExitCode -ne 0 -and $t.Text -match 'larger than its declared size') "pakko t: exit $($t.ExitCode) $($t.Text)"
    "x and t: refused, exit $($x.ExitCode)/$($t.ExitCode), nothing written"
}

# T-F559: a file inside a source whose plain path opens a device ("nul" everywhere, "CON.txt" on Windows 10
# and Server 2022, both made through \\?\). ZIP held an empty entry under a mangled name, exit 0, and -sdel
# deleted the rest of the folder. The entry is refused where the walk meets it: exit 2, nothing deleted.
Add-SmokeStep 'CLI-074' {
    $folder = Get-StepFolder 'cli074'
    $results = foreach ($archive in @('dv.zip', 'dv.tar')) {
        $source = Join-Path $folder ('src-' + $archive.Replace('.', '-'))
        $null = [System.IO.Directory]::CreateDirectory($source)
        [System.IO.File]::WriteAllText('\\?\' + (Join-Path $source 'nul'), 'DEVICE-NAMED')
        [System.IO.File]::WriteAllText('\\?\' + (Join-Path $source 'CON.txt'), 'CONSOLE-NAMED')
        [System.IO.File]::WriteAllText((Join-Path $source 'ok.txt'), 'OK')
        $switches = if ($archive -like '*.tar') { @('a', '-ttar', '-sdel') } else { @('a', '-sdel') }
        $run = Invoke-Pakko ($switches + @((Join-Path $folder $archive), $source)) -TimeoutSeconds 120
        Assert-Smoke ($run.ExitCode -eq 2 -and $run.Text -match 'does not exist') "pakko a -sdel ${archive}: exit $($run.ExitCode) $($run.Text)"
        foreach ($name in 'nul', 'CON.txt', 'ok.txt') {
            Assert-Smoke ([System.IO.File]::Exists('\\?\' + (Join-Path $source $name))) "pakko a -sdel ${archive}: $name went"
        }
        Remove-Item -LiteralPath ('\\?\' + $source) -Recurse -Force
        "${archive}: refused, exit 2, all kept"
    }
    $results -join '; '
}

# T-F496: -kb keeps a damaged ZIP entry's bytes as name.damaged, with the archive's mark; without
# it nothing of the entry is left; on a tar.gz it is a warning and keeps nothing.
Add-SmokeStep 'CLI-075' {
    $folder = Get-StepFolder 'cli075'
    $zip = Join-Path $folder 'damaged.zip'
    $length = Write-DamagedStoredZip -Path $zip
    Set-Content -LiteralPath $zip -Stream 'Zone.Identifier' -Value "[ZoneTransfer]`r`nZoneId=3"

    $kept = Join-Path $folder 'kept'
    $run = Invoke-Pakko @('x', '-kb', "-o$kept", $zip)
    $damaged = Join-Path $kept 'doc.txt.damaged'
    Assert-Smoke ($run.ExitCode -eq 2 -and $run.Text.Contains('doc.txt.damaged')) "x -kb: exit $($run.ExitCode) $($run.Text)"
    Assert-Smoke ((Test-Path -LiteralPath $damaged) -and -not (Test-Path -LiteralPath (Join-Path $kept 'doc.txt'))) 'x -kb: doc.txt.damaged missing, or doc.txt written'
    Assert-Smoke ([System.IO.File]::ReadAllBytes($damaged).Length -eq $length) 'x -kb: the kept file is not the entry''s length'
    Assert-Smoke ($null -ne (Get-Item -LiteralPath $damaged -Stream 'Zone.Identifier' -ErrorAction SilentlyContinue)) 'x -kb: the kept file has no download mark'

    $plain = Join-Path $folder 'plain'
    $run = Invoke-Pakko @('x', "-o$plain", $zip)
    $left = @(Get-ChildItem -LiteralPath $plain -File -Recurse -Force -ErrorAction SilentlyContinue)
    Assert-Smoke ($run.ExitCode -eq 2 -and $left.Count -eq 0) "x without -kb: exit $($run.ExitCode), $($left.Count) files left"

    $tarGz = Join-Path $folder 'ok.tar.gz'
    $tarExe = Join-Path $env:SystemRoot 'System32\tar.exe'
    & $tarExe -czf $tarGz -C $folder 'damaged.zip'
    Assert-Smoke ($LASTEXITCODE -eq 0) 'tar.exe could not write the tar.gz'
    $run = Invoke-Pakko @('x', '-kb', "-o$(Join-Path $folder 'tgz')", $tarGz)
    Assert-Smoke ($run.ExitCode -eq 1 -and $run.Text.Contains('only from ZIP')) "x -kb on a tar.gz: exit $($run.ExitCode) $($run.Text)"
    'zip: kept as doc.txt.damaged with its mark, exit 2; without -kb nothing left; tar.gz: warning, exit 1'
}

Add-SmokeStep 'CLI-076' {
    $folder = Get-StepFolder 'cli076'
    $zip = Join-Path $folder 'damaged.zip'
    $length = Write-DamagedStoredZip -Path $zip
    $gz = Join-Path $folder 'doc.txt.damaged.gz'
    $gzipBytes = [System.Text.Encoding]::UTF8.GetBytes('from the gzip')
    $output = [System.IO.File]::Create($gz)
    try {
        $gzip = [System.IO.Compression.GZipStream]::new($output, [System.IO.Compression.CompressionLevel]::Optimal)
        try { $gzip.Write($gzipBytes) } finally { $gzip.Dispose() }
    } finally { $output.Dispose() }

    $out = Join-Path $folder 'out'
    # One run, by a mask: a second archive named on its own would be a name filter, as in 7-Zip.
    $run = Invoke-Pakko @('x', '-kb', '-y', "-o$out", (Join-Path $folder 'd*'))
    $kept = Join-Path $out 'doc.txt.damaged'
    $own = Join-Path $out 'doc.txt (1).damaged'
    Assert-Smoke ($run.ExitCode -eq 2) "x -kb -y: exit $($run.ExitCode) $($run.Text)"
    Assert-Smoke ((Test-Path -LiteralPath $own) -and [System.IO.File]::ReadAllText($own) -eq 'from the gzip') 'the gzip''s output is missing or not its bytes'
    Assert-Smoke ((Test-Path -LiteralPath $kept) -and [System.IO.File]::ReadAllBytes($kept).Length -eq $length) 'the kept file is missing or not the entry''s length'
    'the kept file stayed whole, the gzip''s output was numbered, exit 2'
}

# T-F575: a folder entry is claimed before a file is numbered, through either reader.
Add-SmokeStep 'CLI-077' {
    $folder = Get-StepFolder 'cli077'
    $tar = Join-Path $folder 'fe.tar'
    New-TarFile -Path $tar -Entries @(@{ Name = 'x (1)/'; Folder = $true }, @{ Name = 'x'; Content = 'new' })
    $results = foreach ($reader in 'helper', 'tar.exe') {
        $out = Join-Path $folder "out-$reader"
        $null = [System.IO.Directory]::CreateDirectory($out)
        [System.IO.File]::WriteAllText((Join-Path $out 'x'), 'mine')
        $exe = if ($reader -eq 'tar.exe') { Get-TarExePakko -Folder $folder } else { $Smoke.Pakko }
        $run = Invoke-Pakko @('x', '-aou', "-o$out", $tar) -Exe $exe
        Assert-Smoke ($run.ExitCode -eq 0) "${reader}: exit $($run.ExitCode) $($run.Text)"
        Assert-Smoke ([System.IO.File]::ReadAllText((Join-Path $out 'x')) -eq 'mine') "${reader}: the old x changed"
        Assert-Smoke ([System.IO.File]::ReadAllText((Join-Path $out 'x (2)')) -eq 'new') "${reader}: x (2) missing or not the new bytes"
        Assert-Smoke ([System.IO.Directory]::Exists((Join-Path $out 'x (1)'))) "${reader}: the folder x (1) is missing"
        "${reader}: x (2), folder x (1)"
    }
    $results -join '; '
}

# T-F576: names outside every code page go into tar and 7z through the archive helper; tar.exe refuses them.
Add-SmokeStep 'CLI-078' {
    $folder = Get-StepFolder 'cli078'
    $src = Join-Path $folder 'src'
    $inner = Join-Path $src ('d' + [char]0x00E9 + 'j' + [char]0x00E0)
    $null = [System.IO.Directory]::CreateDirectory($inner)
    $names = @(
        ([char]0x00DC + 'ber.txt'),
        ([string][char]0x0397 + [char]0x03BB + '.txt'),
        ([char]0x10E6 + '.txt'),
        ('se' + [char]0x0301 + 'lo.txt'),
        ([char]::ConvertFromUtf32(0x1F600) + '.txt'))
    foreach ($name in $names) { [System.IO.File]::WriteAllText((Join-Path $inner $name), "bytes of $name") }
    $composed = { param($hash) ($hash -split "`n" | ForEach-Object { $_.Normalize([Text.NormalizationForm]::FormC) }) -join "`n" }
    $expected = & $composed (Get-TreeHash $src)
    $tempBefore = @(Get-ChildItem -LiteralPath ([System.IO.Path]::GetTempPath()) -Filter 'libarchive_*' -Name -ErrorAction SilentlyContinue)
    $packages = Join-Path $env:LOCALAPPDATA 'Packages'
    $profilesBefore = @(Get-ChildItem -LiteralPath $packages -Directory -Filter 'Pakko.Tar.*' -Name)

    # T-F576 batch 4b: what this system creates, from `pakko i`; Windows 10's libarchive has zlib only,
    # so tar.xz and tar.zst are refused there and a 7z is made with Deflate.
    $info = (Invoke-Pakko @('i')).Text
    $lzma2 = $info -match '(?m)^\s*methods for 7z:.*LZMA2'
    $results = foreach ($type in 'tar', 'tar.xz', 'tar.zst', '7z') {
        $archive = Join-Path $folder "names.$type"
        if ($info -notmatch "(?m)^\s*$([regex]::Escape($type))\s+create.*\(supported\)") {
            $refused = Invoke-Pakko @('a', "-t$type", $archive, $src)
            Assert-Smoke ($refused.ExitCode -ne 0 -and -not (Test-Path -LiteralPath $archive)) "a -t${type} on a system without it: exit $($refused.ExitCode) $($refused.Text)"
            "$type refused"
            continue
        }
        $method = if ($type -eq '7z' -and -not $lzma2) { @('-m0=deflate') } else { @() }
        $made = Invoke-Pakko (@('a', "-t$type") + $method + @($archive, $src))
        Assert-Smoke ($made.ExitCode -eq 0) "a -t${type}: exit $($made.ExitCode) $($made.Text)"
        if ($type -ne 'tar.zst' -and (Test-Path -LiteralPath $Smoke.SevenZip)) {
            $reference = Invoke-Tool -Exe $Smoke.SevenZip -Arguments @('t', $archive)
            Assert-Smoke ($reference.ExitCode -eq 0) "7za t names.${type}: exit $($reference.ExitCode)"
        }
        $out = Join-Path $folder "out-$type"
        $extracted = Invoke-Pakko @('x', $archive, "-o$out")
        Assert-Smoke ($extracted.ExitCode -eq 0) "x names.${type}: exit $($extracted.ExitCode) $($extracted.Text)"
        Assert-Smoke ((& $composed (Get-TreeHash (Join-Path $out 'src'))) -eq $expected) "x names.${type}: the files or their names differ"
        "$type ok"
    }
    $tempAfter = @(Get-ChildItem -LiteralPath ([System.IO.Path]::GetTempPath()) -Filter 'libarchive_*' -Name -ErrorAction SilentlyContinue)
    Assert-Smoke (@($tempAfter | Where-Object { $_ -notin $tempBefore }).Count -eq 0) 'the 7z left a libarchive_* spool in %TEMP%'
    Assert-Smoke (@(Get-ChildItem -LiteralPath $packages -Directory -Filter 'Pakko.Tar.*' -Name | Where-Object { $_ -notin $profilesBefore }).Count -eq 0) 'a sandbox profile was left behind'

    # T-F579: .NET writes tar and tar.gz even without the helper, so tar.exe is asked for a tar.xz. A
    # zlib-only tar.exe (Windows 10's 3.5.2) makes no tar.xz: it would refuse for the format, not the
    # names, and creates nothing .NET does not, so there the leg has nothing to check.
    $tarExePakko = Get-TarExePakko -Folder $folder
    if ((Invoke-Pakko @('i') -Exe $tarExePakko).Text -notmatch '(?m)^\s*tar\.xz\s+create.*\(supported\)') {
        return ($results -join '; ') + '; tar.exe makes no tar.xz here, nothing to refuse'
    }
    $byTarExe = Join-Path $folder 'tarexe.tar.xz'
    $refused = Invoke-Pakko @('a', '-ttar.xz', $byTarExe, $src) -Exe $tarExePakko
    Assert-Smoke ($refused.ExitCode -ne 0 -and -not (Test-Path -LiteralPath $byTarExe) -and $refused.Text -match 'code page') "tar.exe: exit $($refused.ExitCode), an archive is there or another reason: $($refused.Text)"
    ($results -join '; ') + '; tar.exe refuses'
}


# T-F579: tar, tar.gz and a single .gz are written by .NET: the same bytes in every run and on any
# thread count, read by 7za and tar.exe, and Test catches a changed byte.
Add-SmokeStep 'CLI-079' {
    $folder = Get-StepFolder 'cli079'
    $src = Join-Path $folder 'src'
    $inner = Join-Path $src ([string][char]0x0414 + [char]0x0430 + [char]0x043D + [char]0x0456)
    $null = [System.IO.Directory]::CreateDirectory($inner)
    $random = [byte[]]::new(9MB)
    [System.Random]::new(79).NextBytes($random)
    $big = Join-Path $inner 'big.bin'
    [System.IO.File]::WriteAllBytes($big, $random)
    [System.IO.File]::WriteAllText((Join-Path $inner ([string][char]0x0444 + [char]0x0430 + [char]0x0439 + [char]0x043B + '.txt')), 'small')
    $expected = Get-TreeHash $src
    $tarExe = Join-Path $env:SystemRoot 'System32\tar.exe'

    $made = @{}
    foreach ($case in @(
            @{ Name = 'a.tar'; Args = @('-ttar') }, @{ Name = 'b.tar'; Args = @('-ttar') },
            @{ Name = 'a.tar.gz'; Args = @('-ttgz') }, @{ Name = 'b.tar.gz'; Args = @('-ttgz') },
            @{ Name = 'one.tar.gz'; Args = @('-ttgz', '-mmt=1') }, @{ Name = 'eight.tar.gz'; Args = @('-ttgz', '-mmt=8') })) {
        $archive = Join-Path $folder $case.Name
        $result = Invoke-Pakko (@('a') + $case.Args + @($archive, $src))
        Assert-Smoke ($result.ExitCode -eq 0) "a $($case.Args -join ' ') $($case.Name): exit $($result.ExitCode) $($result.Text)"
        $made[$case.Name] = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
    }
    Assert-Smoke ($made['a.tar'] -eq $made['b.tar']) 'two runs of a -ttar made different bytes'
    Assert-Smoke ($made['a.tar.gz'] -eq $made['b.tar.gz']) 'two runs of a -ttgz made different bytes'
    Assert-Smoke ($made['one.tar.gz'] -eq $made['eight.tar.gz']) '-mmt=1 and -mmt=8 made different tar.gz bytes'

    foreach ($name in 'a.tar', 'a.tar.gz') {
        $archive = Join-Path $folder $name
        if (Test-Path -LiteralPath $Smoke.SevenZip) {
            $reference = Invoke-Tool -Exe $Smoke.SevenZip -Arguments @('t', $archive)
            Assert-Smoke ($reference.ExitCode -eq 0) "7za t ${name}: exit $($reference.ExitCode)"
        }
        $listed = Invoke-Tool -Exe $tarExe -Arguments @('-tf', $archive)
        Assert-Smoke ($listed.ExitCode -eq 0 -and $listed.Text -match 'big\.bin') "tar.exe -tf ${name}: exit $($listed.ExitCode)"
        $out = Join-Path $folder "out-$name"
        $extracted = Invoke-Pakko @('x', $archive, "-o$out")
        Assert-Smoke ($extracted.ExitCode -eq 0) "x ${name}: exit $($extracted.ExitCode) $($extracted.Text)"
        Assert-Smoke ((Get-TreeHash (Join-Path $out 'src')) -eq $expected) "x ${name}: the files or their names differ"
        "$name ok"
    }

    $gz = Join-Path $folder 'big.bin.gz'
    $single = Invoke-Pakko @('a', '-tgzip', $gz, $big)
    Assert-Smoke ($single.ExitCode -eq 0) "a -tgzip: exit $($single.ExitCode) $($single.Text)"
    $gzOut = Join-Path $folder 'out-gz'
    $back = Invoke-Pakko @('x', $gz, "-o$gzOut")
    Assert-Smoke ($back.ExitCode -eq 0) "x big.bin.gz: exit $($back.ExitCode) $($back.Text)"
    Assert-Smoke ((Get-FileHash -LiteralPath (Join-Path $gzOut 'big.bin')).Hash -eq (Get-FileHash -LiteralPath $big).Hash) 'x big.bin.gz: the bytes differ'
    'big.bin.gz ok'

    $damaged = Join-Path $folder 'damaged.tar.gz'
    $bytes = [System.IO.File]::ReadAllBytes((Join-Path $folder 'a.tar.gz'))
    $bytes[[int]($bytes.Length / 2)] = $bytes[[int]($bytes.Length / 2)] -bxor 0x10
    [System.IO.File]::WriteAllBytes($damaged, $bytes)
    $tested = Invoke-Pakko @('t', $damaged)
    Assert-Smoke ($tested.ExitCode -ne 0) "t of a tar.gz with a flipped byte: exit $($tested.ExitCode)"
    'damaged tar.gz refused'
}

# T-F584: a name with half a surrogate pair (NTFS keeps it, UTF-8 cannot) went into every archive as U+FFFD,
# exit 0. Now each engine refuses it by name, exit 2, and the rest goes in under its own names.
Add-SmokeStep 'CLI-080' {
    $folder = Get-StepFolder 'cli080'
    $source = Join-Path $folder 'src'
    $null = [System.IO.Directory]::CreateDirectory($source)
    [System.IO.File]::WriteAllText((Join-Path $source ('a' + [char]0xD800 + '.txt')), 'HALF')
    [System.IO.File]::WriteAllText((Join-Path $source 'ok.txt'), 'OK')
    # As CLI-078: a system whose tar.exe and helper make no 7z refuses it whatever the names; Windows 10's
    # libarchive has zlib only, so its 7z is made with Deflate.
    $info = (Invoke-Pakko @('i')).Text
    $sevenZip = if ($info -match '(?m)^\s*methods for 7z:.*LZMA2') { @('a', '-t7z') } else { @('a', '-t7z', '-m0=deflate') }
    $results = foreach ($case in @(@{ Name = 'h.zip'; Args = @('a') }, @{ Name = 'h.tar.gz'; Args = @('a', '-ttgz') }, @{ Name = 'h.7z'; Args = $sevenZip })) {
        $archive = Join-Path $folder $case.Name
        if ($case.Name -eq 'h.7z' -and $info -notmatch '(?m)^\s*7z\s+create.*\(supported\)') {
            "h.7z: not made on this system"
            continue
        }
        $run = Invoke-Pakko ($case.Args + @($archive, $source))
        Assert-Smoke ($run.ExitCode -eq 2 -and $run.Text -match 'surrogate') "pakko $($case.Args -join ' ') $($case.Name): exit $($run.ExitCode) $($run.Text)"
        # 7za lists a tar.gz as the gzip around it; tar.exe lists its entries.
        $listed = if ($case.Name -like '*.tar.gz') {
            Invoke-Tool -Exe (Join-Path $env:SystemRoot 'System32\tar.exe') -Arguments @('-tf', $archive)
        } elseif (Test-Path -LiteralPath $Smoke.SevenZip) {
            Invoke-Tool -Exe $Smoke.SevenZip -Arguments @('l', '-slt', $archive)
        }
        if ($listed) {
            Assert-Smoke ($listed.Text -match 'src[\\/]ok\.txt') "$($case.Name): ok.txt not listed: $($listed.Text)"
            Assert-Smoke (-not $listed.Text.Contains([string][char]0xFFFD) -and $listed.Text -notmatch 'src[\\/]a') "$($case.Name): the half name went in: $($listed.Text)"
        }
        "$($case.Name): refused by name, exit 2"
    }
    $results -join '; '
}

Add-SmokeStep 'CLI-081' {
    $folder = Get-StepFolder 'cli081'
    $fixtures = Join-Path $Smoke.Repo 'tests\Archiver.Core.IntegrationTests\Fixtures'
    $lines = @(& (Join-Path $Smoke.Repo 'scripts\smoke\tools\FormatMatrix.ps1') -Pakko $Smoke.Pakko -Work (Join-Path $folder 'm') -Fixtures $fixtures)
    $failed = @($lines | Where-Object { $_ -match '^\s+FAIL ' })
    Assert-Smoke ($lines[-1] -eq '--- 0 failed') "last line '$($lines[-1])'; $($failed -join '; ')"
    "$(@($lines | Where-Object { $_ -match '^\s+ok ' }).Count) rows ok"
}

Add-SmokeStep 'CLI-082' {
    $folder = Get-StepFolder 'cli082'
    $source = Join-Path $folder 'src'
    $null = [System.IO.Directory]::CreateDirectory($source)
    # T-F576 stage C: a Rock Ridge or ar name in the ANSI page, which tar.exe writes as it is stored on
    # disk in that page: Cyrillic under 1251, else Latin.
    $name = if ([System.Globalization.CultureInfo]::CurrentCulture.TextInfo.ANSICodePage -eq 1251) {
        ([string][char]0x0416) + [char]0x0443 + [char]0x043A + '.txt'
    } else { 'caf' + [char]0x00E9 + '.txt' }
    [System.IO.File]::WriteAllText((Join-Path $source $name), 'NAMED')
    [System.IO.File]::WriteAllText((Join-Path $source 'plain.txt'), 'PLAIN')
    $tar = Join-Path $env:SystemRoot 'System32\tar.exe'
    foreach ($case in @(@{ File = 'n.iso'; Format = '--format=iso9660' }, @{ File = 'n.a'; Format = '--format=ar' })) {
        $archive = Join-Path $folder $case.File
        $made = Invoke-Tool -Exe $tar -Arguments @($case.Format, '-cf', $archive, '-C', $source, $name, 'plain.txt')
        Assert-Smoke ($made.ExitCode -eq 0) "tar $($case.Format): exit $($made.ExitCode) $($made.Text)"
        $listed = Invoke-Pakko @('l', '-sccUTF-8', $archive)
        Assert-Smoke ($listed.ExitCode -eq 0 -and $listed.Text.Contains($name)) "pakko l $($case.File): exit $($listed.ExitCode) $($listed.Text)"
        $out = Join-Path $folder ($case.File + '-out')
        $x = Invoke-Pakko @('x', $archive, "-o$out")
        Assert-Smoke ($x.ExitCode -eq 0) "pakko x $($case.File): exit $($x.ExitCode) $($x.Text)"
        $landed = Join-Path $out $name
        Assert-Smoke ((Test-Path -LiteralPath $landed) -and [System.IO.File]::ReadAllText($landed) -eq 'NAMED') "$($case.File): $name did not land: $(@(Get-ChildItem -LiteralPath $out -Recurse -Name) -join ', ')"
        "$($case.File): $name listed and extracted"
    }
    $single = Join-Path $folder 'one.bin.Z'
    $made = Invoke-Tool -Exe $tar -Arguments @('--format=raw', '-Z', '-cf', $single, '-C', $source, 'plain.txt')
    Assert-Smoke ($made.ExitCode -eq 0) "tar raw -Z: exit $($made.ExitCode) $($made.Text)"
    $t = Invoke-Pakko @('t', $single)
    Assert-Smoke ($t.ExitCode -ne 0 -and $t.Text -match 'checksum') "pakko t one.bin.Z: exit $($t.ExitCode) $($t.Text)"
    "one.bin.Z: refused, exit $($t.ExitCode)"
}

Add-SmokeStep 'CLI-057' {
    $folder = Get-StepFolder 'cli057'
    $source = Join-Path $folder 'cs'
    $null = [System.IO.Directory]::CreateDirectory($source)
    $fsutil = Join-Path ([System.Environment]::SystemDirectory) 'fsutil.exe'
    $null = & $fsutil file setCaseSensitiveInfo $source enable
    if ($LASTEXITCODE -ne 0) { return 'skipped: fsutil cannot make a case-sensitive folder here' }
    [System.IO.File]::WriteAllText((Join-Path $source 'A.TXT'), 'UPPER')
    [System.IO.File]::WriteAllText((Join-Path $source 'a.txt'), 'lower')
    $zip = Join-Path $folder 'cs.zip'
    $run = Invoke-Pakko @('a', '-sdel', $zip, (Join-Path $source 'a.txt'))
    Assert-Smoke ($run.ExitCode -eq 0) "pakko a -sdel: exit $($run.ExitCode) $($run.Text)"
    Assert-Smoke (-not [System.IO.File]::Exists((Join-Path $source 'a.txt'))) 'a.txt was archived but not deleted'
    Assert-Smoke ([System.IO.File]::ReadAllText((Join-Path $source 'A.TXT')) -eq 'UPPER') 'A.TXT changed or went'
    'a.txt archived and deleted; A.TXT kept'
}

Add-SmokeStep 'CLI-058' {
    $folder = Get-StepFolder 'cli058'
    $source = Join-Path $folder 'a.txt'
    [System.IO.File]::WriteAllText($source, 'listed')
    $zip = Join-Path $folder 'a.zip'
    $made = Invoke-Pakko @('a', $zip, $source)
    Assert-Smoke ($made.ExitCode -eq 0) "pakko a: exit $($made.ExitCode) $($made.Text)"
    $stdinRoot = Join-Path ([System.IO.Path]::GetTempPath()) 'Archiver.CLI.Stdin'
    $info = New-Object System.Diagnostics.ProcessStartInfo
    $info.FileName = $Smoke.Pakko
    $info.Arguments = 't -si'
    $info.UseShellExecute = $false
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $killed = [System.Diagnostics.Process]::Start($info)
    try {
        $killed.StandardInput.BaseStream.Write([byte[]]::new(4096), 0, 4096)
        $killed.StandardInput.BaseStream.Flush()
        $marker = "-$($killed.Id)-"
        $left = $null
        for ($i = 0; $i -lt 100 -and -not $left; $i++) {
            if ([System.IO.Directory]::Exists($stdinRoot)) {
                $left = [System.IO.Directory]::GetDirectories($stdinRoot) | Where-Object { (Split-Path $_ -Leaf).Contains($marker) } | Select-Object -First 1
            }
            if (-not $left) { [System.Threading.Thread]::Sleep(100) }
        }
        Assert-Smoke ($null -ne $left) "no -si staging folder for pid $($killed.Id) under $stdinRoot"
        $killed.Kill()
        $null = $killed.WaitForExit(10000)
    }
    finally {
        if (-not $killed.HasExited) { $killed.Kill() }
        $killed.Dispose()
    }
    Assert-Smoke ([System.IO.Directory]::Exists($left)) 'the killed run left no folder to sweep'
    $listed = Invoke-Pakko @('l', $zip)
    Assert-Smoke ($listed.ExitCode -eq 0) "pakko l: exit $($listed.ExitCode) $($listed.Text)"
    Assert-Smoke (-not [System.IO.Directory]::Exists($left)) "the next pakko left the killed run's folder: $left"
    'the killed -si run left its folder; the next pakko swept it'
}

# T-F525/T-F528: x -si stages stdin in the work root next to -o (in its nearest folder that exists),
# not under %TEMP%; nothing of Pakko's is left after.
Add-SmokeStep 'CLI-064' {
    $folder = Get-StepFolder 'cli064'
    $source = Join-Path $folder 'a.txt'
    [System.IO.File]::WriteAllText($source, 'near')
    $zip = Join-Path $folder 'a.zip'
    $made = Invoke-Pakko @('a', $zip, $source)
    Assert-Smoke ($made.ExitCode -eq 0) "pakko a: exit $($made.ExitCode) $($made.Text)"
    $out = Join-Path $folder 'out'
    $stdinRoot = Join-Path ([System.IO.Path]::GetTempPath()) 'Archiver.CLI.Stdin'
    $info = New-Object System.Diagnostics.ProcessStartInfo
    $info.FileName = $Smoke.Pakko
    $info.Arguments = "x -si `"-o$out`""
    $info.UseShellExecute = $false
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $run = [System.Diagnostics.Process]::Start($info)
    try {
        $bytes = [System.IO.File]::ReadAllBytes($zip)
        $run.StandardInput.BaseStream.Write($bytes, 0, $bytes.Length)
        $run.StandardInput.BaseStream.Flush()
        $staged = $null
        for ($i = 0; $i -lt 100 -and -not $staged; $i++) {
            $staged = Get-ChildItem -LiteralPath $folder -Force -Directory -Filter '.pakko-w-*' |
                ForEach-Object { Get-ChildItem -LiteralPath $_.FullName -Recurse -File -Filter 'stdin.bin' } | Select-Object -First 1
            if (-not $staged) { [System.Threading.Thread]::Sleep(100) }
        }
        Assert-Smoke ($null -ne $staged) "no -si staging in a .pakko-w-* folder of $folder"
        $marker = "-$($run.Id)-"
        $inTemp = @(if ([System.IO.Directory]::Exists($stdinRoot)) { [System.IO.Directory]::GetDirectories($stdinRoot) | Where-Object { (Split-Path $_ -Leaf).Contains($marker) } })
        Assert-Smoke ($inTemp.Count -eq 0) "-si was staged in %TEMP% too: $($inTemp -join ', ')"
        $run.StandardInput.Close()
        Assert-Smoke ($run.WaitForExit(30000)) 'pakko x -si did not end within 30 s'
        Assert-Smoke ($run.ExitCode -eq 0) "pakko x -si: exit $($run.ExitCode) $($run.StandardError.ReadToEnd())"
    }
    finally {
        if (-not $run.HasExited) { $run.Kill() }
        $run.Dispose()
    }
    Assert-Smoke ((Get-Content -LiteralPath (Join-Path $out 'a.txt') -Raw) -ceq 'near') 'a.txt was not extracted'
    $left = @(Get-ChildItem -LiteralPath $folder, $out -Force -Name | Where-Object { $_ -like '.pakko-*' })
    Assert-Smoke ($left.Count -eq 0) "left behind: $($left -join ', ')"
    'stdin staged next to -o, extracted, nothing left'
}

Add-SmokeStep 'CLI-060' {
    $fixtures = Join-Path $PSScriptRoot '..\..\tests\Archiver.Core.IntegrationTests\Fixtures'
    $damaged = Join-Path $fixtures 'damaged_data.7z'
    $out = Join-Path (Get-StepFolder 'cli060') 'out'
    $extract = Invoke-Pakko @('x', $damaged, "-o$out")
    $test = Invoke-Pakko @('t', $damaged)
    $encrypted = Invoke-Pakko @('t', (Join-Path $fixtures 'encrypted.7z'))
    foreach ($run in $extract, $test) {
        Assert-Smoke ($run.ExitCode -eq 2) "damaged_data.7z: exit $($run.ExitCode) $($run.Text)"
        Assert-Smoke (-not $run.Text.Contains('password-protected')) "a damaged plain 7z reads as password-protected: $($run.Text)"
    }
    Assert-Smoke ($encrypted.ExitCode -eq 2 -and $encrypted.Text.Contains('password-protected')) "encrypted.7z: exit $($encrypted.ExitCode) $($encrypted.Text)"
    'the damaged plain 7z fails with its own error; encrypted.7z still reads as password-protected'
}

# T-F521: an encrypted ZIP whose local header lies past the end reads as damaged, not as password-protected.
Add-SmokeStep 'CLI-067' {
    $folder = Get-StepFolder 'cli067'
    $zip = Join-Path $folder 'damaged_encrypted.zip'
    Write-DamagedEncryptedZip -Path $zip
    $extract = Invoke-Pakko @('x', $zip, '-ptestpassword', "-o$(Join-Path $folder 'out')")
    $test = Invoke-Pakko @('t', $zip, '-ptestpassword')
    foreach ($run in $extract, $test) {
        Assert-Smoke ($run.ExitCode -eq 2) "damaged_encrypted.zip: exit $($run.ExitCode) $($run.Text)"
        Assert-Smoke (-not $run.Text.Contains('password-protected')) "a damaged encrypted ZIP reads as password-protected: $($run.Text)"
        Assert-Smoke ($run.Text.Contains('corrupted')) "a damaged encrypted ZIP is not reported as damaged: $($run.Text)"
    }
    'the damaged encrypted ZIP fails as damaged, never as password-protected'
}

# T-F545: an owner's newline, which tar.exe prints as it is, split one entry's -tv line in two; every
# later row took the line before its own. Batch 5j: "-tv --numeric-owner" prints no owner name at all.
Add-SmokeStep 'CLI-068' {
    $folder = Get-StepFolder 'cli068'
    $tar = Join-Path $folder 'owner.tar'
    $ascii = [System.Text.Encoding]::ASCII
    $stream = [System.IO.File]::Create($tar)
    try {
        foreach ($entry in @(@('zero.txt', 'root', 5), @('first.txt', "own`nx", 1), @('second.txt', 'root', 22))) {
            $header = [byte[]]::new(512)
            $put = { param($text, $at) $bytes = $ascii.GetBytes($text); [Array]::Copy($bytes, 0, $header, $at, $bytes.Length) }
            & $put $entry[0] 0
            & $put '0000644' 100; & $put '0000000' 108; & $put '0000000' 116
            & $put ([Convert]::ToString($entry[2], 8).PadLeft(11, '0')) 124
            & $put '14000000000' 136
            & $put '        ' 148
            $header[156] = [byte][char]'0'
            & $put 'ustar' 257; & $put '00' 263
            & $put $entry[1] 265; & $put 'root' 297
            $sum = 0; foreach ($b in $header) { $sum += $b }
            & $put ([Convert]::ToString($sum, 8).PadLeft(6, '0')) 148
            $header[154] = 0; $header[155] = [byte][char]' '
            $stream.Write($header, 0, 512)
            $data = [byte[]]::new([Math]::Ceiling($entry[2] / 512) * 512)
            $stream.Write($data, 0, $data.Length)
        }
        $end = [byte[]]::new(1024)
        $stream.Write($end, 0, 1024)
    }
    finally { $stream.Dispose() }
    # The archive helper and tar.exe's route (no helper) both list each entry with its own size.
    $run = Invoke-Pakko @('l', $tar)
    Assert-Smoke ($run.ExitCode -eq 0) "owner.tar: exit $($run.ExitCode) $($run.Text)"
    foreach ($name in @(@('zero', 5), @('first', 1), @('second', 22))) {
        Assert-Smoke ($run.Text -match "(?m)^$($name[1])\t.*\t$($name[0])\.txt\r?$") "$($name[0]).txt is missing or not $($name[1]) bytes: $($run.Text)"
    }
    "exit 0; every entry listed with its own size"
}

# Batch 5j: an owner and a group with spaces moved tar.exe's size column, so a bomb declared 0 bytes and
# was extracted without a word. Now it is declined (no -y) on both routes.
Add-SmokeStep 'CLI-069' {
    $folder = Get-StepFolder 'cli069'
    $archive = Join-Path $folder 'bomb.tar.gz'
    $file = [System.IO.File]::Create($archive)
    try {
        $gzip = [System.IO.Compression.GZipStream]::new($file, [System.IO.Compression.CompressionLevel]::SmallestSize)
        $writer = [System.Formats.Tar.TarWriter]::new($gzip, [System.Formats.Tar.TarEntryFormat]::Pax)
        $entry = [System.Formats.Tar.PaxTarEntry]::new([System.Formats.Tar.TarEntryType]::RegularFile, 'bomb.txt')
        $entry.UserName = 'a b c'
        $entry.GroupName = 'd e f'
        $entry.DataStream = [System.IO.MemoryStream]::new([byte[]]::new(20000000))
        $writer.WriteEntry($entry)
        $writer.Dispose()
        $gzip.Dispose()
    }
    finally { $file.Dispose() }
    $out = Join-Path $folder 'out'
    $run = Invoke-Pakko @('x', $archive, "-o$out")
    Assert-Smoke ($run.ExitCode -ne 0) "the bomb was extracted: exit $($run.ExitCode) $($run.Text)"
    $written = @(if (Test-Path $out) { Get-ChildItem -LiteralPath $out -Recurse -File })
    Assert-Smoke ($written.Count -eq 0) "the bomb wrote files: $($written.FullName -join ', ')"
    "exit $($run.ExitCode); the bomb is declined"
}

# T-F513: an archive declaring a billion entries is refused before its catalog is read.
Add-SmokeStep 'CLI-062' {
    $folder = Get-StepFolder 'cli062'
    $zip = Join-Path $folder 'billion.zip'
    $stream = [System.IO.File]::Create($zip)
    try {
        $w = [System.IO.BinaryWriter]::new($stream)
        $w.Write([uint32]0x04034b50); $w.Write([byte[]]::new(26))
        $w.Write([uint32]0x06064b50); $w.Write([uint64]44); $w.Write([uint16]45); $w.Write([uint16]45)
        $w.Write([uint32]0); $w.Write([uint32]0); $w.Write([uint64]1000000000); $w.Write([uint64]1000000000); $w.Write([uint64]0); $w.Write([uint64]0)
        $w.Write([uint32]0x07064b50); $w.Write([uint32]0); $w.Write([uint64]30); $w.Write([uint32]1)
        $w.Write([uint32]0x06054b50); $w.Write([uint16]0); $w.Write([uint16]0); $w.Write([uint16]65535); $w.Write([uint16]65535)
        $w.Write([uint32]::MaxValue); $w.Write([uint32]::MaxValue); $w.Write([uint16]0)
        $w.Flush()
    }
    finally { $stream.Dispose() }
    $out = Join-Path $folder 'out'
    foreach ($arguments in @(@('l', $zip), @('t', $zip), @('x', $zip, "-o$out"))) {
        $run = Invoke-Pakko $arguments
        Assert-Smoke ($run.ExitCode -eq 2) "$($arguments[0]): exit $($run.ExitCode) $($run.Text)"
        Assert-Smoke ($run.Text.Contains('too many entries') -and $run.Text -match '4.000.000') "$($arguments[0]): $($run.Text)"
    }
    Assert-Smoke (-not (Test-Path -LiteralPath $out) -or @(Get-ChildItem -LiteralPath $out -Recurse -File).Count -eq 0) 'files were extracted'
    'l, t and x refuse the archive, naming the limit'
}

# T-F529: an archive whose names together pass the name limit (134,217,728 characters) is refused
# before its catalog is held: 2,049 central directory records of 65,535-byte names, one local header.
Add-SmokeStep 'CLI-065' {
    $folder = Get-StepFolder 'cli065'
    $zip = Join-Path $folder 'names.zip'
    $count = 2049
    $name = [byte[]]::new(65535)
    [System.Array]::Fill($name, [byte][char]'n')
    $stream = [System.IO.File]::Create($zip)
    try {
        $w = [System.IO.BinaryWriter]::new($stream)
        $w.Write([uint32]0x04034b50); $w.Write([uint16]20); $w.Write([byte[]]::new(20)); $w.Write([uint16]1); $w.Write([uint16]0); $w.Write([byte][char]'n')
        $directoryStart = $stream.Position
        for ($i = 0; $i -lt $count; $i++) {
            $w.Write([uint32]0x02014b50); $w.Write([uint16]20); $w.Write([uint16]20); $w.Write([byte[]]::new(20))
            $w.Write([uint16]65535); $w.Write([byte[]]::new(12)); $w.Write([uint32]0)
            $w.Write($name)
        }
        $directorySize = $stream.Position - $directoryStart
        $w.Write([uint32]0x06054b50); $w.Write([uint16]0); $w.Write([uint16]0); $w.Write([uint16]$count); $w.Write([uint16]$count)
        $w.Write([uint32]$directorySize); $w.Write([uint32]$directoryStart); $w.Write([uint16]0)
        $w.Flush()
    }
    finally { $stream.Dispose() }
    $out = Join-Path $folder 'out'
    foreach ($arguments in @(@('l', $zip), @('t', $zip), @('x', $zip, "-o$out"))) {
        $run = Invoke-Pakko $arguments
        Assert-Smoke ($run.ExitCode -eq 2) "$($arguments[0]): exit $($run.ExitCode) $($run.Text)"
        Assert-Smoke ($run.Text.Contains('too long in total') -and $run.Text -match '134.217.728') "$($arguments[0]): $($run.Text)"
    }
    Assert-Smoke (-not (Test-Path -LiteralPath $out) -or @(Get-ChildItem -LiteralPath $out -Recurse -File).Count -eq 0) 'files were extracted'
    'l, t and x refuse the archive, naming the limit'
}

# T-F540: pakko l prints each row as it is read; a list of 1,000,000 entries is never held.
Add-SmokeStep 'CLI-066' {
    $folder = Get-StepFolder 'cli066'
    $zip = Join-Path $folder 'many.zip'
    $count = 1000000
    $stream = [System.IO.File]::Create($zip)
    try {
        $archive = [System.IO.Compression.ZipArchive]::new($stream, [System.IO.Compression.ZipArchiveMode]::Create)
        try {
            for ($i = 0; $i -lt $count; $i++) {
                $null = $archive.CreateEntry(('d{0:D5}/f{1:D8}.txt' -f [int][Math]::Floor($i / 1000), $i), [System.IO.Compression.CompressionLevel]::NoCompression)
            }
        }
        finally { $archive.Dispose() }
    }
    finally { $stream.Dispose() }
    $out = Join-Path $folder 'rows.txt'
    $process = Start-Process -FilePath $Smoke.Pakko -ArgumentList @('l', "`"$zip`"") -RedirectStandardOutput $out -PassThru -NoNewWindow
    $peak = 0
    $rowsBeforeEnd = $false
    while (-not $process.HasExited) {
        try { $process.Refresh(); $peak = [Math]::Max($peak, $process.PrivateMemorySize64) } catch [System.InvalidOperationException] { break <# exited between the check and the read #> }
        if (-not $rowsBeforeEnd -and (Test-Path -LiteralPath $out) -and (Get-Item -LiteralPath $out).Length -gt 65536 -and -not $process.HasExited) { $rowsBeforeEnd = $true }
        Start-Sleep -Milliseconds 100
    }
    $process.WaitForExit()
    Assert-Smoke ($process.ExitCode -eq 0) "exit $($process.ExitCode)"
    $rows = @(Select-String -LiteralPath $out -Pattern '	f	.*f\d{8}\.txt$').Count
    Assert-Smoke ($rows -eq $count) "$rows rows of $count"
    Assert-Smoke $rowsBeforeEnd 'no row was printed before the listing ended'
    Assert-Smoke ($peak -lt 120MB) "peak private bytes $([int]($peak / 1MB)) MiB"
    "$rows rows, printed as read; peak private $([int]($peak / 1MB)) MiB"
}

# T-F510: a recursive archive search stops at a folder Windows trims, as at one it cannot list.
Add-SmokeStep 'CLI-063' {
    $folder = Get-StepFolder 'cli063'
    $src = Join-Path $folder 'src.txt'
    Set-Content -LiteralPath $src -Value 'A'
    $zip = Join-Path $folder 'one.zip'
    $made = Invoke-Pakko @('a', $zip, $src)
    Assert-Smoke ($made.ExitCode -eq 0) "one.zip: exit $($made.ExitCode) $($made.Text)"
    $dotted = Join-Path $folder 'd.'
    [System.IO.Directory]::CreateDirectory('\\?\' + $dotted) | Out-Null
    [System.IO.File]::Copy($zip, '\\?\' + (Join-Path $dotted 'inside.zip'))
    try {
        $out = Join-Path $folder 'out'
        $run = Invoke-Pakko @('x', '-an', "-air!$(Join-Path $folder '*.zip')", "-o$out")
        Assert-Smoke ($run.ExitCode -eq 2) "exit $($run.ExitCode) $($run.Text)"
        Assert-Smoke ($run.Text.Contains("$($dotted): Windows reads this folder's name as another one")) $run.Text
        Assert-Smoke (-not (Test-Path -LiteralPath $out)) 'an archive was extracted'
    }
    finally {
        [System.IO.File]::Delete('\\?\' + (Join-Path $dotted 'inside.zip'))
        [System.IO.Directory]::Delete('\\?\' + $dotted)
    }
    'the search stops at d. with its reason, exit 2'
}

# T-F474: the quarantine is under %TEMP%; a destination on another volume takes the copy branch of
# QuarantineFiles.TakeOut (a rename by handle cannot cross volumes). Never under D:\Projects, which
# Controlled Folder Access guards on the dev machine.
Add-SmokeStep 'CLI-061' {
    $tempRoot = [System.IO.Path]::GetPathRoot([System.IO.Path]::GetTempPath())
    $other = @([System.IO.DriveInfo]::GetDrives() | Where-Object { $_.DriveType -eq 'Fixed' -and $_.IsReady -and $_.RootDirectory.FullName -ne $tempRoot })
    if ($other.Count -eq 0) { Skip-Smoke 'one fixed drive only: nothing to cross' }
    $tar = Join-Path (Get-StepFolder 'cli061') 'across.tar'
    $modified = [datetime]::new(2020, 1, 2, 3, 4, 6, [DateTimeKind]::Utc)
    New-TarFile -Path $tar -Entries @(@{ Name = 'a.txt'; Content = 'across'; Modified = $modified })
    $o = Join-Path $other[0].RootDirectory.FullName ('pakko-smoke-' + [guid]::NewGuid().ToString('N'))
    try {
        $run = Invoke-Pakko @('x', $tar, "-o$o")
        $file = Join-Path $o 'a.txt'
        Assert-Smoke ($run.ExitCode -eq 0 -and (Test-Path -LiteralPath $file)) "exit $($run.ExitCode) $($run.Text)"
        Assert-Smoke ((Get-Content -LiteralPath $file -Raw) -ceq 'across') "a.txt holds '$(Get-Content -LiteralPath $file -Raw)'"
        Assert-Smoke ((Get-Item -LiteralPath $file).LastWriteTimeUtc -eq $modified) "a.txt's time: $((Get-Item -LiteralPath $file).LastWriteTimeUtc.ToString('o'))"
        $left = @(Get-ChildItem -LiteralPath $o -Force -Directory -Filter '.pakko-sandbox-*')
        Assert-Smoke ($left.Count -eq 0) "a quarantine was left next to the destination: $($left.Name -join ', ')"
    }
    finally {
        if (Test-Path -LiteralPath $o) { Remove-Item -LiteralPath $o -Recurse -Force }
    }
    "a.txt extracted onto $($other[0].Name) with its content and time"
}

Add-SmokeStep 'CLI-059' {
    $folder = Get-StepFolder 'cli059'
    $arcs = Join-Path $folder 'arcs'
    $deep = Join-Path $arcs 'deep'
    $null = [System.IO.Directory]::CreateDirectory($deep)
    $source = Join-Path $folder 'a.txt'
    [System.IO.File]::WriteAllText($source, 'archived')
    $made = Invoke-Pakko @('a', (Join-Path $arcs 'one.zip'), $source)
    Assert-Smoke ($made.ExitCode -eq 0) "pakko a: exit $($made.ExitCode) $($made.Text)"
    $out = Join-Path $folder 'out'
    $security = Get-Acl -LiteralPath $deep
    $rule = New-Object System.Security.AccessControl.FileSystemAccessRule(
        [System.Security.Principal.WindowsIdentity]::GetCurrent().User, 'ListDirectory', 'Deny')
    $security.AddAccessRule($rule)
    Set-Acl -LiteralPath $deep -AclObject $security
    try {
        $run = Invoke-Pakko @('x', '-an', "-air!$arcs\*.zip", "-o$out") -WorkingDirectory $folder
        Assert-Smoke ($run.ExitCode -eq 2) "an unreadable folder: exit $($run.ExitCode) $($run.Text)"
        Assert-Smoke ($run.Text.Contains($deep)) "stderr does not name the folder: $($run.Text)"
        Assert-Smoke (-not [System.IO.Directory]::Exists($out)) 'something was extracted'
    }
    finally {
        $null = $security.RemoveAccessRule($rule)
        Set-Acl -LiteralPath $deep -AclObject $security
    }
    $again = Invoke-Pakko @('x', '-an', "-air!$arcs\*.zip", "-o$out") -WorkingDirectory $folder
    Assert-Smoke ($again.ExitCode -eq 0) "readable again: exit $($again.ExitCode) $($again.Text)"
    'an unreadable folder stops the search with exit 2 and its name; readable, exit 0'
}

Add-SmokeStep 'CLI-055' {
    $folder = Get-StepFolder 'cli055'
    $content = Join-Path $folder 'content'
    $null = [System.IO.Directory]::CreateDirectory($content)
    [System.IO.File]::WriteAllText((Join-Path $content 'a.txt'), ('recoverable line' + "`n") * 4000)
    $zip = Join-Path $folder 'x.zip'
    $made = Invoke-Pakko @('a', '-rr10', $zip, $content)
    Assert-Smoke ($made.ExitCode -eq 0) "pakko a -rr10: exit $($made.ExitCode) $($made.Text)"
    $stream = [System.IO.File]::Open($zip, 'Open', 'ReadWrite')
    try {
        $stream.Position = [long]($stream.Length / 3)
        $value = $stream.ReadByte()
        $stream.Position--
        $stream.WriteByte([byte]($value -bxor 0xFF))
    } finally { $stream.Dispose() }
    $twin = Join-Path $folder 'out'
    $null = [System.IO.Directory]::CreateDirectory($twin)
    $refused = Invoke-Pakko @('r', $zip, "-o$twin.")
    Assert-Smoke ($refused.ExitCode -eq 2) "pakko r -o out.: exit $($refused.ExitCode) $($refused.Text)"
    Assert-Smoke ($refused.Text -match 'ends in a space or a dot') "no refusal for the trimmed folder: $($refused.Text)"
    Assert-Smoke (@(Get-ChildItem -LiteralPath $twin -Force).Count -eq 0) 'something was written into the twin out'
    $fixed = Join-Path $folder 'fixed'
    $repaired = Invoke-Pakko @('r', $zip, "-o$fixed")
    Assert-Smoke ($repaired.ExitCode -eq 0) "pakko r -o fixed: exit $($repaired.ExitCode) $($repaired.Text)"
    Assert-Smoke (@(Get-ChildItem -LiteralPath $fixed -File).Count -eq 1) 'no repaired copy in fixed'
    'out. refused, exit 2, out empty; the repair into fixed writes its copy'
}

# T-F512 (c): the path matrix through the installed pakko. The cases are the generator's own
# (scripts/smoke/PathMatrixCases.json, kept current by PathMatrixDiskTests): a name shape in a
# spelling, as a source (with and without -sdel), an archive or a destination, ZIP or tar.gz, with or
# without a twin Windows would open in its place. Per case: no crash, the twin untouched, no twin
# bytes written, nothing outside the case's folder, exit 0 holds the named place's bytes (and -sdel
# then removed it, and only it), the plain name works.
Add-SmokeStep 'CLI-056' {
    $root = Get-StepFolder 'cli056'
    $cases = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'PathMatrixCases.json') -Raw -Encoding utf8 | ConvertFrom-Json
    $share = 'localhost\' + $root[0] + '$' + $root.Substring(2)
    $tar = Join-Path $env:SystemRoot 'System32\tar.exe'
    $long = '\\?\'
    # By the string: .NET Framework (Windows PowerShell on the VM) refuses a path over 260 here.
    function Get-Parent([string]$path) { $path.Substring(0, $path.LastIndexOf([char]92)) }
    function Resolve-CasePath([string]$path) {
        if ($null -eq $path) { return $null }
        $path.Replace('localhost\Z$\R', $share).Replace('Z:\R', $root).Replace('Z:/R', $root.Replace('\', '/'))
    }
    function Write-MarkedArchive([string]$At, [string]$Ext, [string]$Mark, [string]$Scratch) {
        $null = [System.IO.Directory]::CreateDirectory($long + (Get-Parent $at))
        if ($ext -eq 'zip') {
            $bytes = [System.IO.MemoryStream]::new()
            $zip = [System.IO.Compression.ZipArchive]::new($bytes, [System.IO.Compression.ZipArchiveMode]::Create, $true)
            $writer = [System.IO.StreamWriter]::new($zip.CreateEntry('m.txt').Open())
            $writer.Write($mark); $writer.Dispose(); $zip.Dispose()
            [System.IO.File]::WriteAllBytes($long + $at, $bytes.ToArray())
            return
        }
        $null = [System.IO.Directory]::CreateDirectory($scratch)
        [System.IO.File]::WriteAllText((Join-Path $scratch 'm.txt'), $mark)
        $made = Invoke-Tool -Exe $tar -Arguments @('-czf', (Join-Path $scratch 'm.tar.gz'), '-C', $scratch, 'm.txt')
        Assert-Smoke ($made.ExitCode -eq 0) "tar.exe could not make the case's archive: $($made.Text)"
        [System.IO.File]::Copy((Join-Path $scratch 'm.tar.gz'), $long + $at)
    }
    function Get-State([string]$path) {
        $at = $long + $path
        if ([System.IO.File]::Exists($at)) {
            return [System.BitConverter]::ToString([System.IO.File]::ReadAllBytes($at)) + '@' + [System.IO.File]::GetLastWriteTimeUtc($at).Ticks
        }
        if (-not [System.IO.Directory]::Exists($at)) { return 'gone' }
        (@([System.IO.Directory]::GetFileSystemEntries($at, '*', 'AllDirectories') | Sort-Object -CaseSensitive | ForEach-Object {
            $_ + '=' + $(if ([System.IO.File]::Exists($_)) { [System.BitConverter]::ToString([System.IO.File]::ReadAllBytes($_)) } else { 'dir' })
        })) -join '|'
    }
    function Get-ArchiveText([string]$file) {
        $stream = [System.IO.File]::OpenRead($file)
        try {
            if ($file.EndsWith('.zip')) {
                $zip = [System.IO.Compression.ZipArchive]::new($stream)
                (@($zip.Entries | Where-Object { -not $_.FullName.EndsWith('/') } | ForEach-Object {
                    $reader = [System.IO.StreamReader]::new($_.Open()); $reader.ReadToEnd(); $reader.Dispose()
                })) -join ''
                $zip.Dispose()
                return
            }
            $gzip = [System.IO.Compression.GZipStream]::new($stream, [System.IO.Compression.CompressionMode]::Decompress)
            $bytes = [System.IO.MemoryStream]::new()
            $gzip.CopyTo($bytes); $gzip.Dispose()
            [System.Text.Encoding]::GetEncoding(28591).GetString($bytes.ToArray())
        } finally { $stream.Dispose() }
    }
    function Get-FilesText([string]$folder) {
        if (-not [System.IO.Directory]::Exists($long + $folder)) { return '' }
        (@([System.IO.Directory]::GetFiles($long + $folder, '*', 'AllDirectories') | ForEach-Object { [System.IO.File]::ReadAllText($_) })) -join ''
    }

    $failures = [System.Collections.Generic.List[string]]::new()
    $seen = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
    for ($i = 0; $i -lt $cases.Count; $i++) {
        $case = $cases[$i]
        $folder = Join-Path $root "c$i"
        $null = [System.IO.Directory]::CreateDirectory($folder)
        $null = $seen.Add("c$i")
        $path = Resolve-CasePath $case.path
        $place = Resolve-CasePath $case.place
        $twin = Resolve-CasePath $case.twin
        $lit = "LITERAL-$i"
        $mark = "TWIN-$i"
        $ext = $case.ext
        $isSource = $case.role -in 'a-source', 'a-sdel'
        if ($case.onDisk) {
            if ($isSource) {
                $null = [System.IO.Directory]::CreateDirectory($long + (Get-Parent $place))
                [System.IO.File]::WriteAllText($long + $place, $lit)
            } elseif ($case.role -eq 'x-archive') {
                Write-MarkedArchive -At $place -Ext $ext -Mark $lit -Scratch (Join-Path $root "s$i-l")
            }
            if ($twin) {
                if ($isSource) {
                    $null = [System.IO.Directory]::CreateDirectory($long + (Get-Parent $twin))
                    [System.IO.File]::WriteAllText($long + $twin, $mark)
                } elseif ($case.role -eq 'x-archive') {
                    Write-MarkedArchive -At $twin -Ext $ext -Mark $mark -Scratch (Join-Path $root "s$i-t")
                } else {
                    $null = [System.IO.Directory]::CreateDirectory($long + $twin)
                    [System.IO.File]::WriteAllText($long + (Join-Path $twin 't.txt'), $mark)
                }
            }
        }
        foreach ($scratch in "s$i-l", "s$i-t") {
            if ([System.IO.Directory]::Exists((Join-Path $root $scratch))) { [System.IO.Directory]::Delete((Join-Path $root $scratch), $true) }
        }
        $twinBefore = if ($twin) { Get-State $twin } else { '' }
        $out = Join-Path $folder 'out'
        $made = Join-Path $folder "out.$ext"
        $type = if ($ext -eq 'zip') { '-tzip' } else { '-ttar.gz' }
        $arguments = switch ($case.role) {
            'a-source' { @('a', $type, $made, $path) }
            'a-sdel' { @('a', $type, '-sdel', $made, $path) }
            'x-archive' { @('x', $path, "-o$out") }
            'x-destination' {
                Write-MarkedArchive -At (Join-Path $folder "in.$ext") -Ext $ext -Mark $lit -Scratch (Join-Path $folder 'seed')
                if ([System.IO.Directory]::Exists((Join-Path $folder 'seed'))) { [System.IO.Directory]::Delete((Join-Path $folder 'seed'), $true) }
                @('x', (Join-Path $folder "in.$ext"), "-o$path")
            }
        }
        $run = Invoke-Pakko $arguments -WorkingDirectory $root -TimeoutSeconds 120
        $id = "$($case.id) ($path)"
        if ($run.ExitCode -notin 0, 1, 2, 7 -or $run.Text -match 'Unhandled exception') {
            $failures.Add("${id}: exit $($run.ExitCode) $($run.Text)")
            continue
        }
        if ($twin -and (Get-State $twin) -ne $twinBefore) { $failures.Add("${id}: the twin changed") }
        $written = ''
        if ([System.IO.File]::Exists($made)) { $written += Get-ArchiveText $made }
        $written += Get-FilesText $out
        if ($case.role -eq 'x-destination') { $written += Get-FilesText $place }
        if ($written.Contains('TWIN-')) { $failures.Add("${id}: the twin's bytes were written") }
        if ($run.ExitCode -eq 0 -and $case.onDisk -and -not $written.Contains($lit)) { $failures.Add("${id}: exit 0 without the named place's bytes") }
        if ($case.role -eq 'a-sdel' -and $case.onDisk) {
            $gone = -not [System.IO.File]::Exists($long + $place)
            if ($run.ExitCode -eq 0 -and -not $gone) { $failures.Add("${id}: -sdel kept the source after exit 0") }
            if ($run.ExitCode -ne 0 -and $gone) { $failures.Add("${id}: -sdel deleted the source of a failed run") }
        }
        # "ok.txt\" names a folder: a file under that spelling is refused, as 7-Zip refuses it.
        $folderOnly = $case.id.Contains(':trailing-separator:') -and $case.role -ne 'x-destination'
        if ($case.plain -and -not $folderOnly -and $run.ExitCode -ne 0) { $failures.Add("${id}: the plain name failed, exit $($run.ExitCode) $($run.Text)") }
        foreach ($name in @([System.IO.Directory]::GetFileSystemEntries($long + $root) | ForEach-Object { [System.IO.Path]::GetFileName($_) })) {
            if ($seen.Add($name)) { $failures.Add("${id}: written outside the case's folder: $name") }
        }
    }
    Assert-Smoke ($failures.Count -eq 0) ("$($failures.Count) of $($cases.Count) cases:`n" + ($failures -join "`n"))
    # Names made through \\?\ go only through \\?\; a failed run keeps them to look at.
    [System.IO.Directory]::Delete($long + $root, $true)
    "$($cases.Count) cases, every one safe; the plain name works in each role"
}

Add-SmokeStep 'CLI-085' {
    # T-F596: in an NTFS-compressed folder the archive and Pakko's work files are written without the
    # attribute (Windows would compress them again for 0.04 %); an extraction there keeps the folder's.
    $folder = Get-StepFolder 'cli085'
    $source = Join-Path $folder 'src'
    $null = [System.IO.Directory]::CreateDirectory($source)
    [System.IO.File]::WriteAllText((Join-Path $source 'a.txt'), ('compressible text ' * 300000))
    $target = Join-Path $folder 'compressed'
    $null = [System.IO.Directory]::CreateDirectory($target)
    $compact = Invoke-Tool -Exe (Join-Path $env:SystemRoot 'System32\compact.exe') -Arguments @('/c', $target)
    Assert-Smoke ($compact.ExitCode -eq 0 -and (Get-Item -LiteralPath $target).Attributes.HasFlag([System.IO.FileAttributes]::Compressed)) "compact /c: exit $($compact.ExitCode) $($compact.Output)"
    foreach ($case in @(@{ Name = 'c1.zip'; Args = @('a', '-mx=1') }, @{ Name = 'c5.zip'; Args = @('a', '-mx=5') }, @{ Name = 'c.tar.gz'; Args = @('a', '-ttgz') })) {
        $archive = Join-Path $target $case.Name
        $run = Invoke-Pakko ($case.Args + @($archive, $source))
        Assert-Smoke ($run.ExitCode -eq 0) "pakko $($case.Args -join ' ') $($case.Name): exit $($run.ExitCode) $($run.Text)"
        Assert-Smoke (-not (Get-Item -LiteralPath $archive).Attributes.HasFlag([System.IO.FileAttributes]::Compressed)) "$($case.Name) is NTFS-compressed"
    }
    $out = Join-Path $target 'out'
    $run = Invoke-Pakko @('x', (Join-Path $target 'c5.zip'), "-o$out")
    Assert-Smoke ($run.ExitCode -eq 0) "x: exit $($run.ExitCode) $($run.Text)"
    $extracted = Get-ChildItem -LiteralPath $out -Recurse -File -Filter 'a.txt' | Select-Object -First 1
    Assert-Smoke ($extracted -and $extracted.Attributes.HasFlag([System.IO.FileAttributes]::Compressed)) "the extracted a.txt does not keep the folder's compression"
    $left = @(Get-ChildItem -LiteralPath $target -Force -Filter '.pakko-*')
    Assert-Smoke ($left.Count -eq 0) "work folders left: $($left.Name -join ', ')"
    'three archives written uncompressed, the extracted file compressed'
}

Add-SmokeStep 'CLI-087' {
    # T-F604: with no -t the name gives the type, as 7za takes it; a bare .gz of a folder is refused, as in 7za.
    # T-F608: a bare .zst is written too, as a bare .gz is.
    $folder = Get-StepFolder 'cli087'
    $source = Join-Path $folder 'src'
    $null = [System.IO.Directory]::CreateDirectory($source)
    $file = Join-Path $source 'a.txt'
    [System.IO.File]::WriteAllText($file, ('named type ' * 1000))
    foreach ($case in @(@{ Name = 'n.tar'; Kind = 'tar' }, @{ Name = 'n.tar.gz'; Kind = 'gz' }, @{ Name = 'n.tgz'; Kind = 'gz' }, @{ Name = 'n.gz'; Kind = 'gz' }, @{ Name = 'n.zst'; Kind = 'zst' }, @{ Name = 'n.7z'; Kind = '7z' })) {
        $archive = Join-Path $folder $case.Name
        $run = Invoke-Pakko @('a', $archive, $file)
        Assert-Smoke ($run.ExitCode -eq 0) "a $($case.Name): exit $($run.ExitCode) $($run.Text)"
        $bytes = [System.IO.File]::ReadAllBytes($archive)
        $ok = switch ($case.Kind) {
            'tar' { [System.Text.Encoding]::ASCII.GetString($bytes, 257, 5) -eq 'ustar' }
            'gz' { $bytes[0] -eq 0x1F -and $bytes[1] -eq 0x8B }
            'zst' { $bytes[0] -eq 0x28 -and $bytes[1] -eq 0xB5 -and $bytes[2] -eq 0x2F -and $bytes[3] -eq 0xFD }
            '7z' { $bytes[0] -eq 0x37 -and $bytes[1] -eq 0x7A -and $bytes[2] -eq 0xBC -and $bytes[3] -eq 0xAF }
        }
        Assert-Smoke $ok "$($case.Name) is not the type its name says"
    }
    $back = Join-Path $folder 'zst-out'
    $run = Invoke-Pakko @('x', "-o$back", (Join-Path $folder 'n.zst'))
    Assert-Smoke ($run.ExitCode -eq 0) "x n.zst: exit $($run.ExitCode) $($run.Text)"
    Assert-Smoke ((Get-FileHash -LiteralPath (Join-Path $back 'n')).Hash -eq (Get-FileHash -LiteralPath $file).Hash) 'n.zst does not give a.txt back'
    foreach ($name in @('dir.gz', 'dir.zst')) {
        $run = Invoke-Pakko @('a', (Join-Path $folder $name), $source)
        Assert-Smoke ($run.ExitCode -eq 2 -and -not (Test-Path -LiteralPath (Join-Path $folder $name))) "a $name of a folder: exit $($run.ExitCode) $($run.Text)"
    }
    $run = Invoke-Pakko @('a', (Join-Path $folder 'n.lzma'), $file)
    Assert-Smoke ($run.ExitCode -eq 7 -and -not (Test-Path -LiteralPath (Join-Path $folder 'n.lzma'))) "a n.lzma: exit $($run.ExitCode) $($run.Text)"
    'six names written in their own type, n.zst read back; a .gz or .zst of a folder and a .lzma refused'
}

Add-SmokeStep 'CLI-088' {
    # T-F600: a gzip chunk that does not compress is written at level 0; the tar.gz still opens
    # in Windows' tar.exe and in 7za, byte for byte.
    $folder = Get-StepFolder 'cli088'
    $source = Join-Path $folder 'src'
    $null = [System.IO.Directory]::CreateDirectory($source)
    Write-RandomFile -Path (Join-Path $source 'random.bin') -Length 12MB -Seed 600
    [System.IO.File]::WriteAllText((Join-Path $source 'text.txt'), ('stored and deflated chunks side by side ' * 200000))
    $archive = Join-Path $folder 'mixed.tar.gz'
    $run = Invoke-Pakko @('a', '-ttgz', '-mx=5', $archive, $source)
    Assert-Smoke ($run.ExitCode -eq 0) "a: exit $($run.ExitCode) $($run.Text)"
    $length = (Get-Item -LiteralPath $archive).Length
    Assert-Smoke ($length -ge 12MB -and $length -lt 12MB + 1MB) "mixed.tar.gz is $length bytes: the random file should be kept whole and the text shrunk"
    $out = Join-Path $folder 'out'
    $null = [System.IO.Directory]::CreateDirectory($out)
    $tar = Invoke-Tool -Exe (Join-Path $env:SystemRoot 'System32\tar.exe') -Arguments @('-xf', $archive, '-C', $out)
    Assert-Smoke ($tar.ExitCode -eq 0) "tar.exe -xf: exit $($tar.ExitCode) $($tar.Output)"
    foreach ($name in @('random.bin', 'text.txt')) {
        Assert-Smoke ((Get-FileHash -LiteralPath (Join-Path $out "src\$name")).Hash -eq (Get-FileHash -LiteralPath (Join-Path $source $name)).Hash) "tar.exe: $name differs from its source"
    }
    if (Test-Path -LiteralPath $Smoke.SevenZip) {
        $test = Invoke-Tool -Exe $Smoke.SevenZip -Arguments @('t', $archive)
        Assert-Smoke ($test.ExitCode -eq 0) "7za t: exit $($test.ExitCode) $($test.Output)"
    }
    "mixed.tar.gz $length bytes; tar.exe extracts both files byte for byte"
}

Add-SmokeStep 'CLI-089' {
    # T-F598: a stored file over 1 MiB goes through the chunks, read once; its header is written after
    # the data. 7za must read the method, sizes and CRC back, at -mx=5 (the probe stores it) and -mx=0.
    $folder = Get-StepFolder 'cli089'
    $source = Join-Path $folder 'photo.jpg'
    Write-RandomFile -Path $source -Length 9MB -Seed 598
    $hash = (Get-FileHash -LiteralPath $source).Hash
    foreach ($level in @('5', '0')) {
        $archive = Join-Path $folder "stored$level.zip"
        $run = Invoke-Pakko @('a', "-mx=$level", $archive, $source)
        Assert-Smoke ($run.ExitCode -eq 0) "a -mx=$($level): exit $($run.ExitCode) $($run.Text)"
        if (Test-Path -LiteralPath $Smoke.SevenZip) {
            $list = Invoke-Tool -Exe $Smoke.SevenZip -Arguments @('l', '-slt', $archive)
            Assert-Smoke ($list.Output -match 'Method = Store') "-mx=$($level): 7za does not list the entry as stored: $($list.Output)"
            $test = Invoke-Tool -Exe $Smoke.SevenZip -Arguments @('t', $archive)
            Assert-Smoke ($test.ExitCode -eq 0) "-mx=$($level): 7za t exit $($test.ExitCode) $($test.Output)"
        }
        $out = Join-Path $folder "out$level"
        $x = Invoke-Pakko @('x', $archive, "-o$out")
        Assert-Smoke ($x.ExitCode -eq 0) "x -mx=$($level): exit $($x.ExitCode) $($x.Text)"
        Assert-Smoke ((Get-FileHash -LiteralPath (Join-Path $out 'photo.jpg')).Hash -eq $hash) "-mx=$($level): photo.jpg differs after extraction"
    }
    'a stored 9 MiB file at -mx=5 and -mx=0: 7za lists Store and tests it; extracted byte for byte'
}

Add-SmokeStep 'CLI-090' {
    # T-F599: an encrypted file over 1 MiB goes through the chunks, the merge encrypting the entry as
    # one AE-2 stream; one that deflates, one the probe stores. 7za must test and extract both.
    $folder = Get-StepFolder 'cli090'
    $text = Join-Path $folder 'text.txt'
    $line = 'An encrypted entry deflated in chunks and encrypted by the merge. '
    [IO.File]::WriteAllText($text, ($line * 150000))
    $photo = Join-Path $folder 'photo.jpg'
    Write-RandomFile -Path $photo -Length 9MB -Seed 599
    $archive = Join-Path $folder 'enc.zip'
    $run = Invoke-Pakko @('a', '-mx=5', '-pCorr3ct', $archive, $text, $photo)
    Assert-Smoke ($run.ExitCode -eq 0) "a -p: exit $($run.ExitCode) $($run.Text)"
    if (Test-Path -LiteralPath $Smoke.SevenZip) {
        $list = Invoke-Tool -Exe $Smoke.SevenZip -Arguments @('l', '-slt', '-pCorr3ct', $archive)
        Assert-Smoke ($list.Output -match 'AES-256 Deflate' -and $list.Output -match 'AES-256 Store') "7za lists: $($list.Output)"
        $test = Invoke-Tool -Exe $Smoke.SevenZip -Arguments @('t', '-pCorr3ct', $archive)
        Assert-Smoke ($test.ExitCode -eq 0) "7za t exit $($test.ExitCode) $($test.Output)"
        $out7 = Join-Path $folder 'out7'
        $x7 = Invoke-Tool -Exe $Smoke.SevenZip -Arguments @('x', '-pCorr3ct', "-o$out7", $archive)
        Assert-Smoke ($x7.ExitCode -eq 0) "7za x exit $($x7.ExitCode) $($x7.Output)"
        foreach ($name in @('text.txt', 'photo.jpg')) {
            Assert-Smoke ((Get-FileHash -LiteralPath (Join-Path $out7 $name)).Hash -eq (Get-FileHash -LiteralPath (Join-Path $folder $name)).Hash) "7za: $name differs"
        }
    }
    $out = Join-Path $folder 'out'
    $x = Invoke-Pakko @('x', '-pCorr3ct', $archive, "-o$out")
    Assert-Smoke ($x.ExitCode -eq 0) "x: exit $($x.ExitCode) $($x.Text)"
    foreach ($name in @('text.txt', 'photo.jpg')) {
        Assert-Smoke ((Get-FileHash -LiteralPath (Join-Path $out $name)).Hash -eq (Get-FileHash -LiteralPath (Join-Path $folder $name)).Hash) "pakko: $name differs"
    }
    'an encrypted 10 MB text file and a 9 MiB random one: 7za lists AES-256 Deflate and Store, tests and extracts both byte for byte, as pakko x does'
}

Add-SmokeStep 'CLI-091' {
    # T-F606: a -so ZIP or tar goes straight to stdout, written as it is made: a file over 1 MiB has
    # its sizes in a descriptor after its data and is never Stored (-mx0 too); a tar has the bytes of
    # the file. Through cmd, which passes the bytes untouched.
    $folder = Get-StepFolder 'cli091'
    $source = Join-Path $folder 'src'
    $null = [System.IO.Directory]::CreateDirectory($source)
    Write-RandomFile -Path (Join-Path $source 'photo.jpg') -Length 9MB -Seed 606
    [System.IO.File]::WriteAllText((Join-Path $source 'text.txt'), ('sent as it is written ' * 100000))
    $pakko = $Smoke.Pakko
    foreach ($level in @('5', '0')) {
        $zip = Join-Path $folder "sent$level.zip"
        $run = Invoke-CmdLine "`"$pakko`" a -so -mx=$level x.zip `"$source`" > `"$zip`""
        Assert-Smoke ($run.ExitCode -eq 0) "a -so -mx=$($level): exit $($run.ExitCode) $($run.Text)"
        if (Test-Path -LiteralPath $Smoke.SevenZip) {
            $list = Invoke-Tool -Exe $Smoke.SevenZip -Arguments @('l', '-slt', $zip)
            Assert-Smoke ($list.Output -match 'Descriptor') "-mx=$($level): 7za lists no descriptor, so it was staged: $($list.Output)"
            Assert-Smoke ($list.Output -notmatch 'Method = Store\s+Characteristics = [^\r\n]*Descriptor') "-mx=$($level): a Stored entry with a descriptor: $($list.Output)"
            $test = Invoke-Tool -Exe $Smoke.SevenZip -Arguments @('t', $zip)
            Assert-Smoke ($test.ExitCode -eq 0) "-mx=$($level): 7za t: exit $($test.ExitCode) $($test.Output)"
        }
        $out = Join-Path $folder "out$level"
        $back = Invoke-Pakko @('x', $zip, "-o$out")
        Assert-Smoke ($back.ExitCode -eq 0) "x sent$level.zip: exit $($back.ExitCode) $($back.Text)"
        foreach ($name in @('photo.jpg', 'text.txt')) {
            Assert-Smoke ((Get-FileHash -LiteralPath (Join-Path $out "src\$name")).Hash -eq (Get-FileHash -LiteralPath (Join-Path $source $name)).Hash) "-mx=$($level): $name differs"
        }
    }
    $file = Join-Path $folder 'file.tar.gz'
    $made = Invoke-Pakko @('a', '-ttgz', $file, $source)
    Assert-Smoke ($made.ExitCode -eq 0) "a -ttgz: exit $($made.ExitCode) $($made.Text)"
    $sent = Join-Path $folder 'sent.tar.gz'
    $run = Invoke-CmdLine "`"$pakko`" a -so -ttgz x.tar.gz `"$source`" > `"$sent`""
    Assert-Smoke ($run.ExitCode -eq 0) "a -so -ttgz: exit $($run.ExitCode) $($run.Text)"
    Assert-Smoke ((Get-FileHash -LiteralPath $sent).Hash -eq (Get-FileHash -LiteralPath $file).Hash) 'the tar.gz sent to stdout differs from the one written to a file'
    $tar = Invoke-Tool -Exe (Join-Path $env:SystemRoot 'System32\tar.exe') -Arguments @('-tzf', $sent)
    Assert-Smoke ($tar.ExitCode -eq 0) "tar.exe -tzf: exit $($tar.ExitCode) $($tar.Output)"
    'a -so ZIP at -mx=5 and -mx=0: descriptors, no Stored entry, 7za tests it, pakko x gives both files back; a -so tar.gz is the file''s bytes and tar.exe lists it'
}

Add-SmokeStep 'CLI-092' {
    # T-F603: -stest tests each archive before it is kept; a tar has no checksum of its data, so its
    # test warns (exit 1); -so is staged, tested, then sent, so its large file has no descriptor.
    $folder = Get-StepFolder 'cli092'
    $source = Join-Path $folder 'src'
    $null = [System.IO.Directory]::CreateDirectory($source)
    Write-RandomFile -Path (Join-Path $source 'photo.jpg') -Length 3MB -Seed 603
    [System.IO.File]::WriteAllText((Join-Path $source 'text.txt'), ('tested before it is kept ' * 100000))
    # As CLI-078: Windows 10's libarchive has zlib only, so its 7z is made with Deflate.
    $info = (Invoke-Pakko @('i')).Text
    $sevenZip = if ($info -match '(?m)^\s*methods for 7z:.*LZMA2') { @('-t7z') } else { @('-t7z', '-m0=deflate') }
    $cases = @(
        @{ Switches = @('-mx=5'); File = 'o.zip' }
        @{ Switches = @('-pRight-1'); File = 'enc.zip' }
        @{ Switches = @('-ttgz'); File = 'o.tar.gz' }
        @{ Switches = @('-ttzst'); File = 'o.tar.zst' }
        @{ Switches = $sevenZip; File = 'o.7z' }
    )
    foreach ($case in $cases) {
        $archive = Join-Path $folder $case.File
        $made = Invoke-Pakko (@('a', '-stest') + $case.Switches + @($archive, $source))
        Assert-Smoke ($made.ExitCode -eq 0) "a -stest $($case.Switches -join ' ') $($case.File): exit $($made.ExitCode) $($made.Text)"
        if ((Test-Path -LiteralPath $Smoke.SevenZip) -and $archive -notlike '*.zst') {
            $test = Invoke-Tool -Exe $Smoke.SevenZip -Arguments @('t', '-pRight-1', $archive)
            Assert-Smoke ($test.ExitCode -eq 0) "7za t $($case.File): exit $($test.ExitCode) $($test.Output)"
        }
    }
    $tar = Join-Path $folder 'o.tar'
    $made = Invoke-Pakko @('a', '-stest', '-ttar', $tar, $source)
    Assert-Smoke ($made.ExitCode -eq 1 -and $made.Text.Contains("Only the archive's structure was checked") -and (Test-Path -LiteralPath $tar)) "a -stest -ttar: exit $($made.ExitCode) $($made.Text)"
    $sent = Join-Path $folder 'sent.zip'
    $pakko = $Smoke.Pakko
    $run = Invoke-CmdLine "`"$pakko`" a -stest -so x.zip `"$source`" > `"$sent`""
    Assert-Smoke ($run.ExitCode -eq 0) "a -stest -so: exit $($run.ExitCode) $($run.Text)"
    if (Test-Path -LiteralPath $Smoke.SevenZip) {
        $list = Invoke-Tool -Exe $Smoke.SevenZip -Arguments @('l', '-slt', $sent)
        Assert-Smoke ($list.Output -notmatch 'Descriptor') "a -stest -so: a descriptor, so it was not staged: $($list.Output)"
        $test = Invoke-Tool -Exe $Smoke.SevenZip -Arguments @('t', $sent)
        Assert-Smoke ($test.ExitCode -eq 0) "7za t of what -so sent: exit $($test.ExitCode) $($test.Output)"
    }
    'a -stest: ZIP, AES ZIP, tar.gz, tar.zst and 7z kept and pass 7za t; the tar warns (exit 1) and is kept; -so is staged, tested and sent whole'
}

Add-SmokeStep 'CLI-093' {
    # T-F609: a ZIP's entries are tested on every core where the disk has no seek penalty; the damaged
    # ones are still reported in the archive's order.
    $folder = Get-StepFolder 'cli093'
    $source = Join-Path $folder 'src'
    $null = [System.IO.Directory]::CreateDirectory($source)
    # Each file over the 16 MiB a reader is given at once, so the two damaged ones go to two readers.
    for ($i = 0; $i -lt 8; $i++) {
        [System.IO.File]::WriteAllText((Join-Path $source ('t{0:D2}.txt' -f $i)), ("marker-$i;" + ('tested side by side ' * 900000)))
    }
    $archive = Join-Path $folder 'o.zip'
    $made = Invoke-Pakko @('a', '-mx=0', $archive, $source)
    Assert-Smoke ($made.ExitCode -eq 0) "a -mx=0: exit $($made.ExitCode) $($made.Text)"
    $bytes = [System.IO.File]::ReadAllBytes($archive)
    $text = [System.Text.Encoding]::ASCII.GetString($bytes)
    foreach ($damaged in @('marker-2;', 'marker-6;')) {
        $at = $text.IndexOf($damaged, [System.StringComparison]::Ordinal)
        Assert-Smoke ($at -ge 0) "no $damaged in the stored archive"
        $bytes[$at] = $bytes[$at] -bxor 0xFF
    }
    [System.IO.File]::WriteAllBytes($archive, $bytes)
    $test = Invoke-Pakko @('t', $archive)
    $first = $test.Text.IndexOf('t02.txt', [System.StringComparison]::Ordinal)
    $second = $test.Text.IndexOf('t06.txt', [System.StringComparison]::Ordinal)
    Assert-Smoke ($test.ExitCode -eq 2 -and $first -ge 0 -and $second -gt $first) "t of two damaged entries: exit $($test.ExitCode) $($test.Text)"
    'pakko t: two damaged entries of 8 reported, exit 2, in the archive''s order'
}

Add-SmokeStep 'CLI-094' {
    # T-F610: Pakko's tar.gz is a gzip member per 4 MiB; a wrong trailer in a middle member is found by
    # .NET's zlib and is final, never left to tar.exe, whose libarchive checks no gzip CRC.
    $folder = Get-StepFolder 'cli094'
    $source = Join-Path $folder 'src'
    $null = [System.IO.Directory]::CreateDirectory($source)
    [System.IO.File]::WriteAllText((Join-Path $source 'big.txt'), ('a middle member of many ' * 600000))
    $archive = Join-Path $folder 'o.tar.gz'
    $made = Invoke-Pakko @('a', '-ttar.gz', $archive, $source)
    Assert-Smoke ($made.ExitCode -eq 0) "a -ttar.gz: exit $($made.ExitCode) $($made.Text)"
    $bytes = [System.IO.File]::ReadAllBytes($archive)
    $next = -1
    for ($i = 10; $i -lt $bytes.Length - 3; $i++) {
        if ($bytes[$i] -eq 0x1F -and $bytes[$i + 1] -eq 0x8B -and $bytes[$i + 2] -eq 0x08) { $next = $i; break }
    }
    Assert-Smoke ($next -gt 0) 'one gzip member only: the source is not over 4 MiB'
    $bytes[$next - 8] = $bytes[$next - 8] -bxor 0xFF
    [System.IO.File]::WriteAllBytes($archive, $bytes)
    $test = Invoke-Pakko @('t', $archive)
    Assert-Smoke ($test.ExitCode -eq 2) "t: exit $($test.ExitCode) $($test.Text)"
    $list = Invoke-Pakko @('l', $archive)
    Assert-Smoke ($list.ExitCode -ne 0) "l: exit $($list.ExitCode) $($list.Text)"
    $extract = Invoke-Pakko @('x', $archive, ('-o' + (Join-Path $folder 'out')))
    Assert-Smoke ($extract.ExitCode -ne 0) "x: exit $($extract.ExitCode) $($extract.Text)"
    'a first member''s CRC damaged: t exit 2, l and x fail'
}

# T-F614: a List keeps its first pass's rows up to 65,536 and lists from them; past that it reads the
# archive again. Both ways list what tar.exe lists, an unsafe name included, on the published build.
Add-SmokeStep 'CLI-095' {
    $folder = Get-StepFolder 'cli095'
    $tarExe = Join-Path $env:SystemRoot 'System32\tar.exe'
    foreach ($case in @(@('within', 0), @('past', 70000))) {
        $archive = Join-Path $folder "$($case[0]).tar.gz"
        $file = [System.IO.File]::Create($archive)
        try {
            $gzip = [System.IO.Compression.GZipStream]::new($file, [System.IO.Compression.CompressionLevel]::Fastest)
            $writer = [System.Formats.Tar.TarWriter]::new($gzip, [System.Formats.Tar.TarEntryFormat]::Pax)
            $writer.WriteEntry([System.Formats.Tar.PaxTarEntry]::new([System.Formats.Tar.TarEntryType]::Directory, 'd/'))
            foreach ($name in @('d/a.txt', '../evil.txt', 'b.txt')) {
                $writer.WriteEntry([System.Formats.Tar.PaxTarEntry]::new([System.Formats.Tar.TarEntryType]::RegularFile, $name))
            }
            for ($i = 0; $i -lt $case[1]; $i++) {
                $writer.WriteEntry([System.Formats.Tar.PaxTarEntry]::new([System.Formats.Tar.TarEntryType]::RegularFile, ('m/f{0:D6}' -f $i)))
            }
            $writer.Dispose()
            $gzip.Dispose()
        }
        finally { $file.Dispose() }
        $list = Invoke-Pakko @('l', '-ba', $archive)
        Assert-Smoke ($list.ExitCode -eq 0) "l of $($case[0]): exit $($list.ExitCode) $($list.Text)"
        $listed = @($list.Output -split "`r?`n" | Where-Object { $_ } | ForEach-Object { ($_ -split "`t")[-1] })
        $expected = @(& $tarExe -tzf $archive | ForEach-Object { $_.TrimEnd('/') })
        Assert-Smoke ($LASTEXITCODE -eq 0) "tar.exe -tzf of $($case[0]) failed"
        Assert-Smoke (($listed -join '|') -ceq ($expected -join '|')) "l of $($case[0]): $($listed.Count) names against tar.exe's $($expected.Count)"
    }
    'within and past the budget of rows: pakko l lists what tar.exe lists, ../evil.txt included'
}

# The first byte of a 7z's header: 0x17 is an encoded one, as libarchive and (T-F629) Pakko write it.
function Get-SevenZipHeaderKind([string]$Archive) {
    $stream = [System.IO.File]::OpenRead($Archive)
    try {
        $start = [byte[]]::new(32)
        $stream.ReadExactly($start)
        $stream.Position = 32 + [System.BitConverter]::ToInt64($start, 12)
        $stream.ReadByte()
    }
    finally { $stream.Dispose() }
}

Add-SmokeStep 'CLI-096' {
    $folder = Get-StepFolder 'cli096'
    $src = Join-Path $folder 'src'
    $inner = Join-Path $src ([string][char]0x0414 + [char]0x0430 + [char]0x043D + [char]0x0456)
    $null = [System.IO.Directory]::CreateDirectory((Join-Path $inner 'empty-folder'))
    $bytes = [byte[]]::new(12MB)
    [System.Random]::new(96).NextBytes($bytes)
    for ($i = 0; $i -lt $bytes.Length; $i += 4) { $bytes[$i] = 0x41 }
    [System.IO.File]::WriteAllBytes((Join-Path $inner 'big.bin'), $bytes)
    [System.IO.File]::WriteAllBytes((Join-Path $inner 'empty.txt'), [byte[]]::new(0))
    $expected = Get-TreeHash $src
    $tarExe = Join-Path $env:SystemRoot 'System32\tar.exe'

    foreach ($case in @(@{ Name = 'mt.7z'; Args = @(); Kind = 0x17 }, @{ Name = 'one.7z'; Args = @('-mmt=off'); Kind = 0x17 })) {
        $archive = Join-Path $folder $case.Name
        $made = Invoke-Pakko (@('a', '-t7z', '-mx=1') + $case.Args + @($archive, $src))
        Assert-Smoke ($made.ExitCode -eq 0) "a $($case.Name): exit $($made.ExitCode) $($made.Text)"
        $kind = Get-SevenZipHeaderKind $archive
        Assert-Smoke ($kind -eq $case.Kind) ("{0}: header byte 0x{1:X2}, expected 0x{2:X2}" -f $case.Name, $kind, $case.Kind)

        $readers = [ordered]@{}
        $out = Join-Path $folder "pakko-$($case.Name)"
        $extracted = Invoke-Pakko @('x', $archive, "-o$out")
        Assert-Smoke ($extracted.ExitCode -eq 0) "x $($case.Name): exit $($extracted.ExitCode) $($extracted.Text)"
        $readers['pakko'] = $out
        $tarOut = Join-Path $folder "tar-$($case.Name)"
        $null = [System.IO.Directory]::CreateDirectory($tarOut)
        $tar = Invoke-Tool -Exe $tarExe -Arguments @('-xf', $archive, '-C', $tarOut)
        Assert-Smoke ($tar.ExitCode -eq 0) "tar.exe -xf $($case.Name): exit $($tar.ExitCode) $($tar.Text)"
        $readers['tar.exe'] = $tarOut
        if (Test-Path -LiteralPath $Smoke.SevenZip) {
            $tested = Invoke-Tool -Exe $Smoke.SevenZip -Arguments @('t', $archive)
            Assert-Smoke ($tested.ExitCode -eq 0) "7za t $($case.Name): exit $($tested.ExitCode)"
            $zaOut = Join-Path $folder "7za-$($case.Name)"
            $za = Invoke-Tool -Exe $Smoke.SevenZip -Arguments @('x', $archive, "-o$zaOut")
            Assert-Smoke ($za.ExitCode -eq 0) "7za x $($case.Name): exit $($za.ExitCode)"
            $readers['7za'] = $zaOut
        }
        foreach ($reader in $readers.Keys) {
            $root = Join-Path $readers[$reader] 'src'
            Assert-Smoke ((Get-TreeHash $root) -eq $expected) "$reader of $($case.Name): the files or their names differ"
            Assert-Smoke (Test-Path -LiteralPath (Join-Path $root "$(Split-Path -Leaf $inner)\empty-folder") -PathType Container) "$reader of $($case.Name): no empty folder"
        }
        "$($case.Name): header 0x{0:X2}, read by {1}" -f $kind, ($readers.Keys -join ', ')
    }
    # T-F629: both headers are encoded; the multithreaded 7z's data is xz blocks of 3 MiB at -mx=1, each
    # starting a dictionary of its own, libarchive's one stream, so the two archives differ.
    $mt = Get-FileHash -LiteralPath (Join-Path $folder 'mt.7z')
    $one = Get-FileHash -LiteralPath (Join-Path $folder 'one.7z')
    Assert-Smoke ($mt.Hash -ne $one.Hash) 'mt.7z is the same as one.7z: Pakko''s multithreaded writer did not run'
    'the two writers'' archives differ'
}

# T-F618: -mmemuse, 7-Zip's memory limit. Above Pakko's 1 GB it is said on stderr before the work; within
# it nothing is said; what is not a size is exit 7 and writes nothing. The archive is whole either way.
Add-SmokeStep 'CLI-097' {
    $folder = Get-StepFolder 'cli097'
    $src = Join-Path $folder 'src'
    $null = [System.IO.Directory]::CreateDirectory($src)
    [System.IO.File]::WriteAllText((Join-Path $src 'a.txt'), ('memory ' * 10000))
    $lifted = Invoke-Pakko @('a', '-ttar.zst', '-mx=9', '-mmemuse=p80', (Join-Path $folder 'lifted.tar.zst'), $src)
    Assert-Smoke ($lifted.ExitCode -eq 0) "-mmemuse=p80: exit $($lifted.ExitCode) $($lifted.Text)"
    $machineMiB = [long]((Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory / 1MB)
    if ($machineMiB -gt 2048) {
        Assert-Smoke ($lifted.Error -match 'warning: -mmemuse lets this archive take up to (\d+) MB') "-mmemuse=p80 said no warning: $($lifted.Error)"
        Assert-Smoke ([long]$Matches[1] -le 4096) "-mmemuse=p80 lifted it past the machine's budget: $($Matches[1]) MB"
    }
    $within = Invoke-Pakko @('a', '-ttar.zst', '-mmemuse=512m', (Join-Path $folder 'within.tar.zst'), $src)
    Assert-Smoke ($within.ExitCode -eq 0 -and $within.Error -notmatch 'mmemuse') "-mmemuse=512m: exit $($within.ExitCode) $($within.Error)"
    $bad = Invoke-Pakko @('a', '-mmemuse=lots', (Join-Path $folder 'bad.zip'), $src)
    Assert-Smoke ($bad.ExitCode -eq 7 -and -not (Test-Path -LiteralPath (Join-Path $folder 'bad.zip'))) "-mmemuse=lots: exit $($bad.ExitCode)"
    foreach ($name in 'lifted.tar.zst', 'within.tar.zst') {
        $tested = Invoke-Pakko @('t', (Join-Path $folder $name))
        Assert-Smoke ($tested.ExitCode -eq 0) "t ${name}: exit $($tested.ExitCode) $($tested.Text)"
    }
    "warned above the default, silent within it, exit 7 on 'lots'"
}

# T-F620: Windows' archive library reads both names as the composed one; with -y neither file may
# replace the other. Through tar.exe (Windows 10) the archive is refused whole, nothing written. The
# names are built from code points: no glyph in this file.
Add-SmokeStep 'CLI-099' {
    $folder = Get-StepFolder 'cli099'
    $src = Join-Path $folder 'src'
    $null = [System.IO.Directory]::CreateDirectory($src)
    [System.IO.File]::WriteAllText((Join-Path $src ('e' + [char]0x0301 + '.txt')), 'decomposed')
    [System.IO.File]::WriteAllText((Join-Path $src ([string][char]0x00E9 + '.txt')), 'composed')
    $info = (Invoke-Pakko @('i')).Text
    $byHelper = $info -match '(?m)^tar-family reader: archive helper'
    $lzma2 = $info -match '(?m)^\s*methods for 7z:.*LZMA2'
    # T-F622: tar.exe takes the first of the two by its name in the system's ANSI page.
    $acp = [int](Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Nls\CodePage').ACP
    $page = [System.Text.Encoding]::GetEncoding($acp, [System.Text.EncoderFallback]::ExceptionFallback, [System.Text.DecoderFallback]::ExceptionFallback)
    $inPage = try { $null = $page.GetBytes([string][char]0x00E9); $true } catch [System.Text.EncoderFallbackException] { $false }
    $results = foreach ($type in '7z', 'tar.xz') {
        if ($info -notmatch "(?m)^\s*$([regex]::Escape($type))\s+create.*\(supported\)") {
            "$type not made here"
            continue
        }
        $archive = Join-Path $folder "forms.$type"
        $method = if ($type -eq '7z' -and -not $lzma2) { @('-m0=deflate') } else { @() }
        $made = Invoke-Pakko (@('a', "-t$type") + $method + @($archive, $src))
        Assert-Smoke ($made.ExitCode -eq 0) "a -t${type}: exit $($made.ExitCode) $($made.Text)"
        $out = Join-Path $folder "x-$type"
        $back = Invoke-Pakko @('x', '-y', "-o$out", $archive)
        $contents = @(if (Test-Path -LiteralPath $out) { Get-ChildItem -LiteralPath $out -Recurse -File | ForEach-Object { [System.IO.File]::ReadAllText($_.FullName) } | Sort-Object })
        if ($byHelper -or $inPage) {
            Assert-Smoke ($back.ExitCode -eq 0) "x -y of ${type}: exit $($back.ExitCode) $($back.Text)"
            Assert-Smoke (($contents -join ',') -eq 'composed,decomposed') "${type}: came out $($contents -join ', ')"
            "$type both files"
        }
        else {
            Assert-Smoke ($back.ExitCode -ne 0 -and $contents.Count -eq 0) "tar.exe, ${type}: exit $($back.ExitCode), came out $($contents -join ', ')"
            "$type refused by tar.exe (page $acp has no e-acute)"
        }
    }
    $results -join '; '
}

# T-F622: a tar from macOS keeps its decomposed names inside tar.xz and tar.bz2: the helper only
# decompresses, .NET reads the tar. The tar is Pakko's own (.NET writes names as given), then
# compressed as one file, as a tar.xz made elsewhere is.
Add-SmokeStep 'CLI-101' {
    $folder = Get-StepFolder 'cli101'
    $src = Join-Path $folder 'data.txt'
    $info = (Invoke-Pakko @('i')).Text
    if ($info -notmatch '(?m)^tar-family writer: .*its bzip2 in helper chunks') { return 'skipped: the helper writes no bzip2 chunks here' }
    $text = [System.Text.StringBuilder]::new()
    for ($i = 0; $text.Length -lt 1MB; $i++) { $null = $text.Append("$i ").Append('0123456789abcdefghijklmnopqrstuvwxyz' * 2).Append("`n") }
    $block = [System.Text.Encoding]::ASCII.GetBytes($text.ToString())
    $stream = [System.IO.File]::Create($src)
    try {
        for ($i = 0; $i -lt 40; $i++) { $stream.Write($block, 0, $block.Length) }
    } finally { $stream.Dispose() }
    $archive = Join-Path $folder 'data.tar.bz2'
    $made = Invoke-Pakko @('a', '-ttar.bz2', $archive, $src)
    Assert-Smoke ($made.ExitCode -eq 0) "a -ttar.bz2: exit $($made.ExitCode) $($made.Text)"
    # A stream starts 'BZh9' and a block's magic, '1AY&SY' in ASCII; Latin-1 keeps every byte as it is.
    $raw = [System.Text.Encoding]::Latin1.GetString([System.IO.File]::ReadAllBytes($archive))
    $streams = [regex]::Matches($raw, [regex]::Escape('BZh91AY&SY')).Count
    Assert-Smoke ($streams -eq 3) "tar.bz2 holds $streams bzip2 streams, not 3"
    $tested = Invoke-Pakko @('t', $archive)
    Assert-Smoke ($tested.ExitCode -eq 0) "t: exit $($tested.ExitCode) $($tested.Text)"
    $out = Join-Path $folder 'x'
    $back = Invoke-Pakko @('x', '-y', "-o$out", $archive)
    Assert-Smoke ($back.ExitCode -eq 0) "x: exit $($back.ExitCode) $($back.Text)"
    Assert-Smoke ((Get-FileHash (Join-Path $out 'data.txt')).Hash -eq (Get-FileHash $src).Hash) 'x: the file differs'
    "$streams streams, read back whole"
}

Add-SmokeStep 'CLI-100' {
    $folder = Get-StepFolder 'cli100'
    $src = Join-Path $folder 'src'
    $null = [System.IO.Directory]::CreateDirectory($src)
    $decomposed = 'cafe' + [char]0x0301 + '.txt'
    [System.IO.File]::WriteAllText((Join-Path $src $decomposed), 'decomposed')
    [System.IO.File]::WriteAllText((Join-Path $src 'plain.txt'), 'plain')
    $info = (Invoke-Pakko @('i')).Text
    if ($info -notmatch '(?m)^tar-family reader: archive helper') { return 'skipped: tar.exe reads here, and composes every name' }
    $tar = Join-Path $folder 'forms.tar'
    $made = Invoke-Pakko @('a', '-ttar', $tar, (Join-Path $src '*'))
    Assert-Smoke ($made.ExitCode -eq 0) "a -ttar: exit $($made.ExitCode) $($made.Text)"
    $results = foreach ($case in @(@{ Type = 'xz'; Ext = 'tar.xz' }, @{ Type = 'bzip2'; Ext = 'tar.bz2' })) {
        $archive = Join-Path $folder "forms.$($case.Ext)"
        $packed = Invoke-Pakko @('a', "-t$($case.Type)", $archive, $tar)
        if ($packed.ExitCode -ne 0) {
            "$($case.Ext) not made here ($($packed.ExitCode))"
            continue
        }
        $listed = Invoke-Pakko @('l', '-sccUTF-8', $archive)
        Assert-Smoke ($listed.ExitCode -eq 0 -and $listed.Output.Contains($decomposed)) "l $($case.Ext) does not show the name as stored: $($listed.Text)"
        $out = Join-Path $folder "x-$($case.Ext)"
        $back = Invoke-Pakko @('x', '-y', "-o$out", $archive)
        Assert-Smoke ($back.ExitCode -eq 0) "x $($case.Ext): exit $($back.ExitCode) $($back.Text)"
        $names = @(Get-ChildItem -LiteralPath $out -File | ForEach-Object Name | Sort-Object)
        Assert-Smoke ([string]::CompareOrdinal(($names -join '|'), "$decomposed|plain.txt") -eq 0) "x $($case.Ext) gave $($names -join ', ')"
        Assert-Smoke ([System.IO.File]::ReadAllText((Join-Path $out $decomposed)) -eq 'decomposed') "x $($case.Ext): wrong content"
        "$($case.Ext) exact"
    }
    $results -join '; '
}

# T-F655: what .NET reads is written straight into the staging folder: content, time and mark of every file.
Add-SmokeStep 'CLI-102' {
    $folder = Get-StepFolder 'cli102'
    $source = Join-Path $folder 'src'
    $time = [datetime]::new(2001, 2, 3, 4, 5, 6, [System.DateTimeKind]::Utc)
    foreach ($i in 0..39) {
        $file = Join-Path $source "d$($i % 2)\f$i.txt"
        $null = [System.IO.Directory]::CreateDirectory((Split-Path $file))
        [System.IO.File]::WriteAllText($file, "content $i")
        [System.IO.File]::SetLastWriteTimeUtc($file, $time)
    }
    $tarExe = Join-Path $env:SystemRoot 'System32\tar.exe'
    $results = foreach ($case in @(@('tar', '-cf'), @('tar.gz', '-czf'), @('tar.xz', '-cJf'), @('tar.bz2', '-cjf'),
            @('7z', '--format=7zip', '-cf'), @('cpio', '--format=cpio', '-cf'), @('iso', '--format=iso9660', '-cf'))) {
        $archive = Join-Path $folder "a.$($case[0])"
        & $tarExe @($case[1..($case.Count - 1)]) $archive -C $source d0 d1 2>$null
        if ($LASTEXITCODE -ne 0) { "$($case[0]) skipped: tar.exe does not write it"; continue }
        Set-Content -LiteralPath $archive -Stream 'Zone.Identifier' -Value "[ZoneTransfer]`r`nZoneId=3"
        $out = Join-Path $folder "out-$($case[0])"
        $run = Invoke-Pakko @('x', '-y', "-o$out", $archive)
        Assert-Smoke ($run.ExitCode -eq 0) "$($case[0]): exit $($run.ExitCode) $($run.Text)"
        foreach ($i in 0..39) {
            $file = Join-Path $out "d$($i % 2)\f$i.txt"
            Assert-Smoke ([System.IO.File]::ReadAllText($file) -eq "content $i") "$($case[0]): f$i has other content"
            Assert-Smoke ([System.IO.File]::GetLastWriteTimeUtc($file) -eq $time) "$($case[0]): f$i has another time"
            Assert-Smoke ($null -ne (Get-Item -LiteralPath $file -Stream 'Zone.Identifier' -ErrorAction SilentlyContinue)) "$($case[0]): f$i has no mark"
        }
        "$($case[0]) 40 files"
    }
    $left = @(Get-ChildItem -LiteralPath $folder -Recurse -Force -Filter '.pakko-*')
    Assert-Smoke ($left.Count -eq 0) "left behind: $($left.Name -join ', ')"
    $results -join '; '
}

# T-F655: a file that was never written does not keep its name from the next archive.
Add-SmokeStep 'CLI-103' {
    $folder = Get-StepFolder 'cli103'
    $damaged = Join-Path $folder 'damaged.zip'
    $null = Write-DamagedStoredZip -Path $damaged
    $good = Join-Path $folder 'doc-good.tar'
    New-TarFile -Path $good -Entries @(@{ Name = 'doc.txt'; Content = 'from the good archive' })
    $out = Join-Path $folder 'out'
    $run = Invoke-Pakko @('x', '-aos', '-y', "-o$out", (Join-Path $folder 'd*'))
    Assert-Smoke ($run.ExitCode -eq 2) "x -aos: exit $($run.ExitCode) $($run.Text)"
    $file = Join-Path $out 'doc.txt'
    Assert-Smoke (Test-Path -LiteralPath $file) "doc.txt of the good archive is missing: $($run.Text)"
    Assert-Smoke ([System.IO.File]::ReadAllText($file) -eq 'from the good archive') 'doc.txt is not the good archive''s'
    'doc.txt from the good archive'
}
