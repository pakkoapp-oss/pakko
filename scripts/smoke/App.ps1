#Requires -Version 7.0
# Steps of docs/SMOKE.md's APP rows that a script can run. Dot-sourced by scripts/Invoke-Smoke.ps1.

Add-SmokeStep 'APP-018' -AtEnd {
    $folder = Get-StepFolder 'app018'

    # A password of this run only, typed into the Shell's prompt: the Shell hands the work to its
    # window process, and neither command line may carry it.
    $secret = 'Pw-' + [guid]::NewGuid().ToString('N')
    $archive = Join-Path $folder 'locked.zip'
    $made = Invoke-Pakko @('a', $archive, "-p$secret", '-mem=AES256', (Join-Path (Get-Fixture Tree) 'text.txt'))
    Assert-Smoke ($made.ExitCode -eq 0) "a: exit $($made.ExitCode) $($made.Text)"
    Stop-ShellProcess
    $process = Start-ShellProcess -Arguments @('--test', $archive)
    try {
        Wait-Smoke { Get-ShellPasswordPrompt } 'the password prompt'
        Send-ShellPassword $secret
        $null = Wait-ShellResult
        $commandLines = @(Get-CimInstance -ClassName Win32_Process -Filter "Name LIKE 'Archiver.%'" | ForEach-Object CommandLine | Where-Object { $_ })
        Assert-Smoke ($commandLines.Count -ge 2) "only $($commandLines.Count) command lines of Archiver processes could be read, so the next check would prove little"
        Assert-Smoke (-not ($commandLines | Where-Object { $_.Contains($secret) })) 'the password typed into the prompt is on a command line of an Archiver process'
    }
    finally {
        Stop-ShellProcess
        $process.Dispose()
    }

    # The App's own rows (APP-002, APP-007) are run by hand with these two.
    $passwords = @($Smoke.Passwords) + 'Right-1', 'Wrong-1' | Select-Object -Unique

    # The App's log, as the package sees it and as an unpackaged build would.
    $logFolders = @(
        Join-Path $env:LOCALAPPDATA "Packages\$($Smoke.Package.PackageFamilyName)\LocalCache\Local\Pakko\logs"
        Join-Path $env:LOCALAPPDATA 'Pakko\logs'
    )
    $logs = @($logFolders | Where-Object { Test-Path -LiteralPath $_ } | ForEach-Object { Get-ChildItem -LiteralPath $_ -File -Filter 'pakko*' })
    $lines = 0
    $fresh = 0
    foreach ($log in $logs) {
        foreach ($line in [System.IO.File]::ReadLines($log.FullName)) {
            $lines++
            $stamp = [datetime]::MinValue
            if ($line.Length -ge 19 -and [datetime]::TryParse($line.Substring(0, 19), [ref]$stamp) -and $stamp -ge $Smoke.Started) { $fresh++ }
            foreach ($password in $passwords) {
                Assert-Smoke (-not $line.Contains($password)) "$($log.Name) holds a password of the smoke run in the line of $($line.Substring(0, [System.Math]::Min(19, $line.Length)))"
            }
        }
    }

    $events = @(Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = $Smoke.Started } -ErrorAction SilentlyContinue)
    foreach ($entry in $events) {
        foreach ($password in $passwords) {
            Assert-Smoke (-not ([string]$entry.Message).Contains($password)) "the Application event log holds a password of the smoke run: $($entry.ProviderName) at $($entry.TimeCreated)"
        }
    }

    "$($passwords.Count) passwords; $($commandLines.Count) command lines; pakko.log: $lines lines, $fresh since the run began; $($events.Count) events"
}

# T-F470: the App writes which tar-family reader it took once at start; on the dev package that is
# the archive helper. The line comes from the packaged process, so it proves the helper runs with
# the package's identity. Skipped when the App is already open: its line is from an earlier start.
Add-SmokeStep 'APP-037' {
    if (Get-Process -Name 'Archiver.App' -ErrorAction SilentlyContinue) { Skip-Smoke 'the App is already open: close it and run the row again' }
    $log = Join-Path (Get-PakkoDataFolder) 'LocalCache\Local\Pakko\logs\pakko.log'
    $started = [datetime]::Now.AddSeconds(-1)
    Start-PakkoApp
    $found = [ref]$null
    try {
        Wait-Smoke -What 'the reader line in pakko.log' -TimeoutSeconds 60 -Condition {
            if (-not (Test-Path -LiteralPath $log)) { return $false }
            # The App holds the log open for writing.
            $stream = [System.IO.FileStream]::new($log, 'Open', 'Read', 'ReadWrite')
            try { $lines = [System.IO.StreamReader]::new($stream).ReadToEnd() -split '\r?\n' }
            finally { $stream.Dispose() }
            foreach ($text in $lines) {
                $stamp = [datetime]::MinValue
                if ($text.Contains('tar-family reader:') -and $text.Length -ge 19 -and [datetime]::TryParse($text.Substring(0, 19), [ref]$stamp) -and $stamp -ge $started) {
                    $found.Value = $text
                }
            }
            $null -ne $found.Value
        }
        # The App's startup probes run side by side and may open a sandbox folder (named with its process
        # id) after the line: killed then, the folder stays until the next day's sweep and PKG-004 counts
        # it. Closed only after five quiet seconds.
        $sandbox = Join-Path ([System.IO.Path]::GetTempPath()) 'PakkoTarSandbox'
        foreach ($app in @(Get-Process -Name 'Archiver.App' -ErrorAction SilentlyContinue)) {
            $quiet = 0
            $deadline = [datetime]::Now.AddSeconds(60)
            while ($quiet -lt 5 -and [datetime]::Now -lt $deadline) {
                $open = @(Get-ChildItem -LiteralPath $sandbox -Directory -Filter "m*-$($app.Id)-*" -ErrorAction SilentlyContinue).Count
                $quiet = $open -eq 0 ? $quiet + 1 : 0
                Start-Sleep -Seconds 1
            }
            Assert-Smoke ($quiet -ge 5) "the App kept a sandbox folder open for 60 seconds after its start"
        }
    }
    finally {
        Get-Process -Name 'Archiver.App' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    }
    Assert-Smoke ($found.Value -match 'tar-family reader: archive helper; archiveint\.dll: libarchive 3\.[5-8]\.\d+.*; the probe passed$') "the App's reader line: $($found.Value)"
    $found.Value.Substring(20)
}

# T-F637: WinUI refuses a second dialog. With About open, a compression that ends with a problem must
# still show its summary once About is closed, and give the buttons back.
Add-SmokeStep 'APP-048' {
    if (Get-Process -Name 'Archiver.App' -ErrorAction SilentlyContinue) { Skip-Smoke 'the App is already open: close it and run the row again' }
    $strings = Join-Path $PSScriptRoot "..\..\src\Archiver.App\Strings\$PSUICulture\Resources.resw"
    if (-not (Test-Path -LiteralPath $strings)) { Skip-Smoke "no strings of the App for $PSUICulture to find its buttons by" }
    $label = { param($key) (Select-Xml -LiteralPath $strings -XPath "//data[@name='$key']/value").Node.InnerText }
    $aboutName = & $label 'AboutButton.Content'
    $compressName = (& $label 'ArchiveButtonLabel').Replace('{0}', '*')

    $folder = Join-Path (Get-StepFolder 'app048') 'set'
    $null = New-Item -ItemType Directory -Path $folder
    1..2 | ForEach-Object { Write-RandomFile (Join-Path $folder "big$_.bin") 1GB -Seed $_ }
    $locked = Join-Path $folder 'locked.txt'
    Set-Content -LiteralPath $locked -Value 'held by another program'

    $automation = [System.Windows.Automation.AutomationElement]
    $window = [ref]$null
    $find = { param($property, $value)
        @($window.Value.FindAll('Descendants', [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)) |
            Where-Object { $_.Current.$property -like $value }) | Select-Object -First 1 }
    $press = { param($button) $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
    $shows = { param($text) $null -ne $window.Value.FindFirst('Descendants', [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, $text)) }

    $hold = [System.IO.File]::Open($locked, 'Open', 'ReadWrite', 'None')
    try {
        (Start-ShellProcess -Arguments @('--open-ui', '--archive', $folder)).Dispose()
        Wait-Smoke -What 'the window of the App' -TimeoutSeconds 60 -Condition {
            $app = Get-Process -Name 'Archiver.App' -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
            if ($app) { $window.Value = $automation::FromHandle($app.MainWindowHandle) }
            $null -ne $window.Value
        }
        Wait-Smoke { (& $find Name $compressName)?.Current.IsEnabled } 'the Compress button'
        & $press (& $find Name $compressName)
        Start-Sleep -Milliseconds 300
        & $press (& $find Name $aboutName)
        Wait-Smoke { & $find AutomationId 'CloseButton' } 'About'
        Assert-Smoke (-not (Test-Path -LiteralPath "$folder.zip")) 'the compression ended before About was open: the row needs larger files'

        Wait-Smoke -What 'the archive' -TimeoutSeconds 120 -Condition { Test-Path -LiteralPath "$folder.zip" }
        Start-Sleep -Seconds 2
        Assert-Smoke (-not (& $shows 'locked.txt')) 'the summary is open beside About'
        & $press (& $find AutomationId 'CloseButton')
        Wait-Smoke { & $shows 'locked.txt' } 'the summary that names the locked file'
        & $press (& $find AutomationId 'CloseButton')
        Wait-Smoke { (& $find Name $compressName)?.Current.IsEnabled } 'the Compress button after the summary'
        Assert-Smoke (& $find Name $aboutName).Current.IsEnabled 'About is off after the summary'
    }
    finally {
        $hold.Dispose()
        Get-Process -Name 'Archiver.App' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    }
    'the summary opened after About, and the buttons came back'
}
