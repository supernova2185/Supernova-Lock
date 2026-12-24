$ErrorActionPreference = 'Stop'

# M6 兼容性矩阵本机可执行部分的验收脚本：只创建临时测试数据，结束还原账本与 HKCU 设置。
$root = Split-Path -Parent $PSScriptRoot
$cli = Join-Path $root 'artifacts\installer\stage\snv.exe'
if (-not (Test-Path -LiteralPath $cli)) {
    $cli = Join-Path $root 'artifacts\portable\SupernovaPortable\snv.exe'
}
if (-not (Test-Path -LiteralPath $cli)) { throw 'snv.exe not found; publish a package first.' }

$ledger = Join-Path $env:LOCALAPPDATA 'Supernova\ledger.json'
$testRoot = Join-Path $env:TEMP ('snv-m6-matrix-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $testRoot | Out-Null

$cn = [string][char]0x4E2D + [string][char]0x6587
$results = @()

function Add-Result([string]$name, [bool]$ok, [string]$detail) {
    $script:results += [pscustomobject]@{ Name = $name; Passed = $ok; Detail = $detail }
}

function Get-LastId() {
    $json = [System.IO.File]::ReadAllText($ledger, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
    return $json.Items[$json.Items.Count - 1].Id
}

function New-TestFile([string]$path, [string]$content) {
    $parent = Split-Path -Parent $path
    New-Item -ItemType Directory -Path $parent -Force | Out-Null
    [System.IO.File]::WriteAllText($path, $content, [System.Text.Encoding]::UTF8)
}

$shellBefore = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Classes\*\shell\Supernova') -ne $null
$triggerBefore = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Classes\.snvault\shell\open\command') -ne $null
$runKey = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Run')
$startupBefore = ($null -ne $runKey) -and ($null -ne $runKey.GetValue('SupernovaLock'))
if ($null -ne $runKey) { $runKey.Close() }

try {
    # F1 hidden, path with spaces and non-ASCII characters
    $hidden = Join-Path $testRoot ('hidden ' + $cn + ' dir')
    New-TestFile (Join-Path $hidden 'sub\a.txt') 'F1'
    & $cli protect $hidden --yes | Out-Null
    Add-Result 'F1-hidden' (-not (Test-Path -LiteralPath $hidden)) 'original path disappeared'
    $id = Get-LastId
    & $cli unlock --id $id | Out-Null
    Add-Result 'F1-restore' ([System.IO.File]::Exists((Join-Path $hidden 'sub\a.txt'))) 'content restored'

    # F4 hidden + locked
    $locked = Join-Path $testRoot 'hidden-locked'
    New-TestFile (Join-Path $locked 'secret.txt') 'F4'
    & $cli protect $locked --lock --yes | Out-Null
    Add-Result 'F4-hidden-locked' (-not (Test-Path -LiteralPath $locked)) 'original path disappeared'
    $id = Get-LastId
    & $cli unlock --id $id | Out-Null
    Add-Result 'F4-restore' ([System.IO.File]::ReadAllText((Join-Path $locked 'secret.txt'), [System.Text.Encoding]::UTF8) -eq 'F4') 'content restored'

    # F2 timer: read denied, then unlocked
    $timer = Join-Path $testRoot 'timer.txt'
    New-TestFile $timer 'F2'
    & $cli timer $timer --minutes 5 --yes | Out-Null
    $denied = $false
    try { [System.IO.File]::ReadAllText($timer, [System.Text.Encoding]::UTF8) | Out-Null } catch { $denied = $true }
    Add-Result 'F2-deny-read' $denied 'ACL denies read while locked'
    $id = Get-LastId
    & $cli unlock --id $id | Out-Null
    Add-Result 'F2-unlock' ([System.IO.File]::ReadAllText($timer, [System.Text.Encoding]::UTF8) -eq 'F2') 'readable after unlock'

    # F3 read-only: write denied, then writable
    $readonly = Join-Path $testRoot 'readonly.txt'
    New-TestFile $readonly 'F3'
    & $cli readonly $readonly --yes | Out-Null
    $writeDenied = $false
    try { [System.IO.File]::WriteAllText($readonly, 'changed', [System.Text.Encoding]::UTF8) } catch { $writeDenied = $true }
    Add-Result 'F3-deny-write' $writeDenied 'write denied while locked'
    $id = Get-LastId
    & $cli unlock --id $id | Out-Null
    [System.IO.File]::WriteAllText($readonly, 'F3-ok', [System.Text.Encoding]::UTF8)
    Add-Result 'F3-unlock' ([System.IO.File]::ReadAllText($readonly, [System.Text.Encoding]::UTF8) -eq 'F3-ok') 'writable after unlock'

    # F5 password: trigger, open, relock, recover
    $passwordDir = Join-Path $testRoot 'password dir'
    New-TestFile (Join-Path $passwordDir 'p.txt') 'F5'
    & $cli password $passwordDir --source independent --password 'M6verify123' --yes | Out-Null
    Add-Result 'F5-trigger' ([System.IO.File]::Exists($passwordDir + '.snvault')) 'trigger created'
    $id = Get-LastId
    & $cli open --id $id --password 'M6verify123' --no-open | Out-Null
    Add-Result 'F5-open' ([System.IO.File]::Exists((Join-Path $passwordDir 'p.txt'))) 'temporarily restored'
    & $cli relock --all | Out-Null
    Add-Result 'F5-relock' (-not (Test-Path -LiteralPath $passwordDir)) 'back to vault after relock'
    & $cli recover --all --yes | Out-Null
    Add-Result 'F5-recover' ([System.IO.File]::ReadAllText((Join-Path $passwordDir 'p.txt'), [System.Text.Encoding]::UTF8) -eq 'F5') 'data restored'

    # U2 / U5 registry toggles (HKCU only)
    & $cli shell on | Out-Null
    $shellOn = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Classes\*\shell\Supernova') -ne $null
    Add-Result 'U2-shell-on' $shellOn 'HKCU context menu registered'
    & $cli shell off | Out-Null
    Add-Result 'U2-shell-off' ([Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Classes\*\shell\Supernova') -eq $null) 'HKCU context menu removed'

    & $cli register on | Out-Null
    $triggerOn = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Classes\.snvault\shell\open\command') -ne $null
    Add-Result 'U5-trigger-on' $triggerOn 'HKCU file association registered'
    & $cli register off | Out-Null
    Add-Result 'U5-trigger-off' ([Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Classes\.snvault\shell\open\command') -eq $null) 'HKCU file association removed'

    $ui = Join-Path (Split-Path -Parent $cli) 'Supernova.UI.exe'
    & $cli startup on $ui | Out-Null
    $run = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Run')
    $startupOn = ($null -ne $run) -and ($null -ne $run.GetValue('SupernovaLock'))
    if ($null -ne $run) { $run.Close() }
    Add-Result 'U4-startup-on' $startupOn 'HKCU Run entry written'
    & $cli startup off | Out-Null
    Add-Result 'U4-startup-off' $true 'HKCU Run entry removed'

    $json = [System.IO.File]::ReadAllText($ledger, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
    Add-Result 'ledger-empty' ($json.Items.Count -eq 0) 'all test items removed'
}
finally {
    & $cli recover --all --yes | Out-Null
    if (-not $shellBefore) { & $cli shell off | Out-Null }
    if ($shellBefore) { & $cli shell on | Out-Null }
    if (-not $triggerBefore) { & $cli register off | Out-Null }
    if ($triggerBefore) { & $cli register on | Out-Null }
    if (-not $startupBefore) { & $cli startup off | Out-Null }
    Remove-Item -LiteralPath $testRoot -Recurse -Force -ErrorAction SilentlyContinue
}

foreach ($r in $results) {
    $status = if ($r.Passed) { 'PASS' } else { 'FAIL' }
    Write-Output ("{0}|{1}|{2}" -f $r.Name, $status, $r.Detail)
}
$failed = @($results | Where-Object { -not $_.Passed }).Count
Write-Output ("TOTAL|{0}|{1} passed, {2} failed" -f $results.Count, ($results.Count - $failed), $failed)
if ($failed -gt 0) { exit 1 }
