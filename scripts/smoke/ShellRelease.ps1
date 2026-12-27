#Requires -Version 7.0
# Steps of docs/SMOKE.md's SHL and OPW rows of the release tier. Dot-sourced by
# scripts/Invoke-Smoke.ps1. The Shell's texts are in the user's language: the steps look at file
# names, hashes, numbers and the kinds of control in a window.

Add-SmokeStep 'SHL-008' {
    $folder = Get-StepFolder 'shl008'
    $tree = Get-Fixture Tree

    # The antivirus test string, in two halves so that this file does not hold it; in the ZIP it
    # is compressed, and the plain file never exists.
    $testString = 'X5O!P%@AP[4\PZX54(P^)7CC)7}$' + 'EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*'
    $bad = Join-Path $folder 'bad.zip'
    New-ZipFile -Path $bad -Entries @(@{ Name = 'clean.txt'; Content = 'clean' }, @{ Name = 'eicar.txt'; Content = $testString })
    if (-not (Test-Path -LiteralPath $bad)) { Skip-Smoke 'the antivirus removed the ZIP with its test file before Pakko could scan it' }

    $run = Invoke-Shell -Arguments @('--scan', $bad) -Until 'bad\.zip/eicar\.txt' -TimeoutSeconds 60
    Assert-Smoke $run.Matched "--scan did not name the entry with the test string: $($run.Text)"
    Assert-Smoke ($run.Text -notmatch 'bad\.zip/clean\.txt') "--scan names the clean entry as well: $($run.Text)"

    # The two clean archives must get one and the same verdict, which names no entry.
    $verdicts = foreach ($case in @{ File = 'good.zip'; Switch = @() }, @{ File = 'good.tar.gz'; Switch = @('-ttar.gz') }) {
        $archive = Join-Path $folder $case.File
        $made = Invoke-Pakko (@('a') + $case.Switch + @($archive, $tree))
        Assert-Smoke ($made.ExitCode -eq 0) "a $($case.File): exit $($made.ExitCode) $($made.Text)"
        $process = Start-ShellProcess -Arguments @('--scan', $archive)
        try {
            $text = (Wait-ShellResult).Text
            Assert-Smoke ($text -notmatch 'random\.bin|text\.txt|/') "--scan of the clean $($case.File) names an entry: $text"
            $text.Replace($case.File, '*')
        }
        finally {
            Stop-ShellProcess
            $process.Dispose()
        }
    }
    Assert-Smoke ($verdicts[0] -eq $verdicts[1]) "the clean ZIP and the clean tar.gz got different verdicts: $($verdicts -join ' <> ')"
    Assert-Smoke ($run.Text.Replace('bad.zip', '*') -ne $verdicts[0]) 'the ZIP with the test string got the verdict of a clean one'
}

Add-SmokeStep 'SHL-009' {
    $folder = Get-StepFolder 'shl009'
    $archive = Join-Path $folder 'locked.zip'
    $made = Invoke-Pakko @('a', $archive, '-pRight-1', '-mem=AES256', (Join-Path (Get-Fixture Tree) 'text.txt'))
    Assert-Smoke ($made.ExitCode -eq 0) "a: exit $($made.ExitCode) $($made.Text)"

    $prompt = { Get-ShellPasswordPrompt }

    Stop-ShellProcess
    $process = Start-ShellProcess -Arguments @('--test', $archive)
    try {
        Wait-Smoke { & $prompt } 'the password prompt'
        $first = & $prompt
        Assert-Smoke ($first -match 'locked\.zip') "the password prompt does not name the archive: $first"

        Send-ShellPassword 'Wrong-1'
        Wait-Smoke { $now = & $prompt; $now -and $now -ne $first } 'a second prompt that says more than the first'

        Send-ShellPassword 'Right-1'
        $result = (Wait-ShellResult).Text
        Assert-Smoke ($result -match 'locked\.zip' -and $result -notmatch '\b[0-9A-F]{8}\b') "after the right password the test does not end clean: $result"
    }
    finally {
        Stop-ShellProcess
        $process.Dispose()
    }
}

Add-SmokeStep 'SHL-010' {
    $folder = Get-StepFolder 'shl010'
    $zip = Join-Path $folder 'a.zip'
    $made = Invoke-Pakko @('a', $zip, (Get-Fixture Tree))
    Assert-Smoke ($made.ExitCode -eq 0) "a: exit $($made.ExitCode) $($made.Text)"

    foreach ($arguments in @('--extract-here'), @('--frobnicate', $zip)) {
        $run = Invoke-Shell -Arguments $arguments -TimeoutSeconds 15
        Assert-Smoke ($run.Exited -and $run.ExitCode -ne 0 -and -not $run.Text) "Archiver.Shell $($arguments[0]): exited=$($run.Exited) code=$($run.ExitCode) $($run.Text)"
    }
    Assert-Smoke (@(Get-ChildItem -LiteralPath $folder).Count -eq 1) 'a refused Archiver.Shell call wrote into the folder'

    $missing = Join-Path $folder 'none.zip'
    $process = Start-ShellProcess -Arguments @('--extract-here', $missing)
    try {
        $text = (Wait-ShellResult -TimeoutSeconds 20).Text
        Assert-Smoke ($text -match 'none\.zip: ') "--extract-here on a missing archive does not say which: $text"
    }
    finally {
        Stop-ShellProcess
        $process.Dispose()
    }
    Assert-Smoke (@(Get-ChildItem -LiteralPath $folder).Count -eq 1) '--extract-here on a missing archive wrote into the folder'
}

Add-SmokeStep 'SHL-011' {
    $folder = Get-StepFolder 'shl011'
    $hostile = Join-Path $folder 'hostile'
    $closed = Join-Path $hostile 'closed'
    $null = [System.IO.Directory]::CreateDirectory($closed)
    [System.IO.File]::WriteAllText((Join-Path $hostile 'open.txt'), 'open')
    [System.IO.File]::WriteAllText((Join-Path $closed 'secret.txt'), 'closed')
    $null = New-Item -ItemType Junction -Path (Join-Path $hostile 'loop') -Target $hostile
    $icacls = Join-Path $env:SystemRoot 'System32\icacls.exe'
    $user = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
    $null = Invoke-Tool -Exe $icacls -Arguments @($closed, '/deny', "${user}:(OI)(CI)(RX)")
    $process = Start-ShellProcess -Arguments @('--hash', '--algorithm', 'sha256', $hostile)
    try {
        $text = (Wait-ShellResult).Text
        # One file was read: its hash is the sum of the data.
        Assert-Smoke ($text -match "(?i)\b$(Get-Sha256 (Join-Path $hostile 'open.txt'))\b") "--hash does not show the hash of the readable file: $text"
        Assert-Smoke ($text -match 'hostile\\closed: ' -and $text -match 'hostile\\loop: ') "--hash does not name what it skipped: $text"
        Assert-Smoke ($text -notmatch 'loop\\') "--hash went through the junction: $text"
    }
    finally {
        Stop-ShellProcess
        $process.Dispose()
        $null = Invoke-Tool -Exe $icacls -Arguments @($closed, '/remove:d', $user)
        # The junction first: removing the tree through it would start on the tree itself.
        [System.IO.Directory]::Delete((Join-Path $hostile 'loop'))
    }
}

Add-SmokeStep 'OPW-004' {
    # As OPW-001: one 200 MB file deflates in about 2 s since T-F597, so once the fixtures are cached the
    # run ended before the Shell's own dialog came up (T-F615); eight hard links to it keep it running.
    $many = Get-Fixture Many
    $big = Get-Fixture BigDeflatable
    $links = Join-Path (Get-StepFolder 'opw004') 'big'
    New-Item -ItemType Directory -Path $links -Force | Out-Null
    foreach ($i in 1..8) { New-Item -ItemType HardLink -Path (Join-Path $links "big-$i.txt") -Target $big | Out-Null }
    $zip = Join-Path (Split-Path -Parent $many) ((Split-Path -Leaf (Split-Path -Parent $many)) + '.zip')
    Remove-Item -LiteralPath $zip -ErrorAction SilentlyContinue
    $percent = '\d+\s?%'

    Stop-ShellProcess
    $process = Start-ShellProcess -Arguments @('--archive', $many, $links)
    try {
        Wait-Smoke { (Get-ShellWindowText).Text -match $percent } 'a percentage in the operation window'
        Get-Process -Name 'Archiver.OperationUi' | Stop-Process -Force

        # The Shell's own progress dialog is a Win32 dialog box.
        Wait-Smoke { Get-ShellWindowText | Where-Object { $_.Element.Current.ClassName -eq '#32770' -and $_.Text -match $percent } } 'the Win32 progress dialog with a percentage' 20
        Assert-Smoke ($process.WaitForExit(120000)) 'the operation did not finish within two minutes of the window being killed'
        Assert-Smoke ($process.ExitCode -eq 0) "Archiver.Shell after its window was killed: exit $($process.ExitCode)"

        $listed = Invoke-Tool -Exe $Smoke.SevenZip -Arguments @('l', $zip)
        Assert-Smoke ($listed.Output -match '(?m)\s6008 files') "7za does not count 6008 files: $(($listed.Output -split '\r?\n')[-2])"
    }
    finally {
        Stop-ShellProcess
        $process.Dispose()
        Remove-Item -LiteralPath $zip -ErrorAction SilentlyContinue
    }
}

# T-F639: five Explorer commands at once, two of them on one archive into one folder, their windows' Pause, Resume
# and Cancel pressed in a mixed order. Each window is found by its Shell's process id, its buttons by AutomationId.
Add-SmokeStep 'OPW-010' {
    $folder = Get-StepFolder 'opw010'
    $source = Join-Path $folder 'content'
    $null = [System.IO.Directory]::CreateDirectory($source)
    # 4.8 GB to read, no room on the disk: a Test of 1.6 GB ended before its first press on an idle PC.
    foreach ($i in 1..24) { New-Item -ItemType HardLink -Path (Join-Path $source "big-$i.txt") -Target (Get-Fixture BigDeflatable) | Out-Null }
    $hashes = @{}
    foreach ($file in Get-ChildItem -LiteralPath $source -File) { $hashes[$file.Name] = Get-Sha256 $file.FullName }
    $inbox = Join-Path $folder 'inbox'
    $null = [System.IO.Directory]::CreateDirectory($inbox)
    $zip = Join-Path $inbox 'packed.zip'
    $made = Invoke-Pakko @('a', '-mx=1', $zip, $source)
    Assert-Smoke ($made.ExitCode -eq 0) "the fixture ZIP: exit $($made.ExitCode) $($made.Text)"

    # What each one is, and the presses, each a few hundred milliseconds after the one before.
    $runs = @(
        @{ Name = 'zip, cancelled while paused'; Arguments = @('--archive', $source); Presses = 'Pause', 'Pause', 'Pause', 'Cancel' }
        @{ Name = 'tar.gz to the end'; Arguments = @('--archive', '--format', 'tar.gz', $source); Presses = 'Pause', 'Pause' }
        @{ Name = 'extract to the end'; Arguments = @('--extract-folder', $zip); Presses = 'Pause', 'Pause' }
        @{ Name = 'extract, cancelled'; Arguments = @('--extract-folder', $zip); Presses = @('Cancel') }
        @{ Name = 'test to the end'; Arguments = @('--test', $zip); Presses = 'Pause', 'Pause', 'Pause', 'Pause' }
    )
    Stop-ShellProcess
    $automationId = [System.Windows.Automation.AutomationElement]::AutomationIdProperty
    # T-F642: every operation is a row of one shared window, its buttons named "Pause-<n>", "Cancel-<n>", "Close-<n>"
    # for row n (a row's Border is not in the UI Automation tree; every row shows Cancel or Close).
    function Find-ById([string]$Id) {
        foreach ($window in Get-ShellWindowText | Where-Object { $_.Element.Current.ProcessId -in @(Get-Process -Name 'Archiver.OperationUi' -ErrorAction SilentlyContinue).Id }) {
            $found = $window.Element.FindFirst([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.PropertyCondition]::new($automationId, $Id))
            if ($found) { return $found }
        }
    }
    function Get-RowNumber {
        foreach ($window in Get-ShellWindowText | Where-Object { $_.Element.Current.ProcessId -in @(Get-Process -Name 'Archiver.OperationUi' -ErrorAction SilentlyContinue).Id }) {
            foreach ($row in $window.Element.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
                if ($row.Current.AutomationId -match '^(Cancel|Close)-(\d+)$') { $Matches[2] }
            }
        }
    }
    # Five at once with no window running: the four that do not start it wait for the same one (T-F642). A checksum
    # keeps its result, so the rows stay to be counted.
    $burst = @(foreach ($i in 1..5) { Start-ShellProcess -Arguments @('--hash', '--algorithm', 'crc32', (Join-Path $source "big-$i.txt")) })
    $rows = [ref]$null
    Wait-Smoke { $rows.Value = @(Get-RowNumber); $rows.Value.Count -eq 5 } 'a row for each of five checksums started at once' 60
    $windows = @(Get-Process -Name 'Archiver.OperationUi' -ErrorAction SilentlyContinue)
    Assert-Smoke ($windows.Count -eq 1) "expected one operation window for the five started at once, found $($windows.Count)"
    foreach ($row in $rows.Value) {
        $close = [ref]$null
        Wait-Smoke { $close.Value = Find-ById "Close-$row"; $close.Value } "the result of row $row" 60
        $close.Value.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    }
    foreach ($process in $burst) { Assert-Smoke ($process.WaitForExit(15000)) 'a checksum started at once did not end after its result was closed' }

    # One at a time, so each run knows its row: the row that came with it.
    foreach ($run in $runs) {
        $before = @(Get-RowNumber)
        $run.Process = Start-ShellProcess -Arguments $run.Arguments
        $new = [ref]$null
        Wait-Smoke { $new.Value = @(Get-RowNumber | Where-Object { $before -notcontains $_ }); $new.Value.Count -gt 0 } "the row of '$($run.Name)'" 30
        $run.Row = $new.Value[0]
    }
    $windows = @(Get-Process -Name 'Archiver.OperationUi' -ErrorAction SilentlyContinue)
    Assert-Smoke ($windows.Count -eq 1) "expected one operation window for the five, found $($windows.Count)"
    try {
        function Find-RunButton($Run, [string]$Id) {
            $button = Find-ById "$Id-$($Run.Row)"
            if ($button -and $button.Current.IsEnabled -and -not $button.Current.IsOffscreen) { return $button }
        }
        function Get-RunText($Run) {
            $shown = foreach ($id in 'Pause', 'Cancel', 'Close') { if ($button = Find-ById "$id-$($Run.Row)") { "$id '$($button.Current.Name)'" } }
            if ($shown) { $shown -join ', ' } else { '(row gone)' }
        }
        $log = [System.Collections.Generic.List[string]]::new()
        # Round by round over the windows, so the presses of one fall between those of the others.
        $pressed = 0
        for ($step = 0; $step -lt 4; $step++) {
            foreach ($run in $runs | Where-Object { $_.Presses.Count -gt $step -and -not $_.Process.HasExited }) {
                $id = $run.Presses[$step]
                $found = [ref]$null
                # A window that shows its result has ended its work, as one whose process exited.
                Wait-Smoke { $found.Value = Find-RunButton $run $id; $found.Value -or $run.Process.HasExited -or (Find-RunButton $run 'Close') } "the $id button of '$($run.Name)'" 30
                if ($found.Value -and -not $run.Process.HasExited) {
                    # The button's name while it runs, in any language: a paused one shows another.
                    if ($id -eq 'Pause' -and -not $run.RunningName) { $run.RunningName = $found.Value.Current.Name }
                    $found.Value.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                    $pressed++
                    Start-Sleep -Milliseconds 150
                    $log.Add("$($run.Name): $id -> $(Get-RunText $run)")
                }
                else {
                    $log.Add("$($run.Name): $id not pressed, exited $($run.Process.HasExited) -> $(Get-RunText $run)")
                }
                Start-Sleep -Milliseconds 300
            }
        }
        # A press lost on the way leaves a run paused that was to end: it is resumed, and said in the log.
        foreach ($run in $runs | Where-Object { $_.Presses -notcontains 'Cancel' -and $_.RunningName -and -not $_.Process.HasExited }) {
            $button = Find-RunButton $run 'Pause'
            if ($button -and $button.Current.Name -ne $run.RunningName) {
                $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                $log.Add("$($run.Name): resumed after the presses")
            }
        }
        Assert-Smoke ($pressed -ge 8) "only $pressed presses reached a window: the operations ended too soon to check anything: $($log -join ' || ')"

        # A Test ends with its result, which stays until it is closed.
        $tester = $runs[4]
        Wait-Smoke { (Find-RunButton $tester 'Close') -or $tester.Process.HasExited } 'the result of the Test' 180
        if (-not $tester.Process.HasExited) { (Find-RunButton $tester 'Close').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
        foreach ($run in $runs) {
            Assert-Smoke ($run.Process.WaitForExit(180000)) "'$($run.Name)' did not end within three minutes; it shows: $(Get-RunText $run); the presses: $($log -join ' || ')"
            Assert-Smoke ($run.Process.ExitCode -eq 0) "'$($run.Name)': exit $($run.Process.ExitCode)"
        }
        # A window closes a moment after its Shell has ended.
        Wait-Smoke { -not (Get-Process -Name 'Archiver.OperationUi', 'Archiver.Shell', 'Archiver.ArchiveHelper' -ErrorAction SilentlyContinue) } 'the end of every process of the operations' 10

        Assert-Smoke (-not (Test-Path -LiteralPath (Join-Path $folder 'content.zip'))) 'the cancelled ZIP was kept'
        $tar = Join-Path $folder 'content.tar.gz'
        $listed = Invoke-Tool -Exe $Smoke.Tar -Arguments @('-tf', $tar)
        Assert-Smoke ($listed.ExitCode -eq 0 -and @($listed.Output -split '\r?\n' | Where-Object { $_ -match 'big-\d+\.txt$' }).Count -eq 24) "the tar.gz is not whole: $($listed.Text)"
        $extracted = @(Get-ChildItem -LiteralPath $inbox -Directory)
        Assert-Smoke ($extracted.Count -eq 1) "expected the one extraction that went on to its end, found $($extracted.Name -join ', ')"
        foreach ($name in $hashes.Keys) {
            $copy = @(Get-ChildItem -LiteralPath $extracted[0].FullName -Recurse -File -Filter $name)
            Assert-Smoke ($copy.Count -eq 1 -and (Get-Sha256 $copy[0].FullName) -eq $hashes[$name]) "$name is not extracted whole"
        }
        foreach ($name in $hashes.Keys) {
            $path = Join-Path $source $name
            $exclusive = [System.IO.File]::Open($path, 'Open', 'Read', 'None')
            $exclusive.Dispose()
            Assert-Smoke ((Get-Sha256 $path) -eq $hashes[$name]) "the source $name changed"
        }
        $left = @(Get-ChildItem -LiteralPath $folder -Recurse -Force -Filter '.pakko*')
        Assert-Smoke ($left.Count -eq 0) "left behind: $($left.FullName -join ', ')"
        "$pressed presses over five operations"
    }
    finally {
        Stop-ShellProcess
        foreach ($run in $runs) { $run.Process.Dispose() }
    }
}
