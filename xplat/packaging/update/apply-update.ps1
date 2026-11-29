param([switch]$Recover)
$ErrorActionPreference = 'Stop'
$stage = $PSScriptRoot
$planText = [IO.File]::ReadAllText((Join-Path $stage 'plan.json'))
$plan = $planText | ConvertFrom-Json
$transaction = [IO.File]::ReadAllText((Join-Path $stage 'replace-files.ps1'))
$exe = Join-Path $plan.install 'LimitsXplat.exe'
$backup = Join-Path $plan.install '.limits-update-backup'
$utf8 = [Text.UTF8Encoding]::new($false)
function Log($text) { [IO.File]::AppendAllText($plan.log, "$(Get-Date -Format o) $text$([Environment]::NewLine)", $utf8) }
function Phase($phase) {
    if (!$elevate) { & ([ScriptBlock]::Create($transaction)); return }
    # Pass the already captured transaction and inputs. Never elevate the restarted application.
    $data = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($planText))
    $code = '$ErrorActionPreference="Stop";try {' + '$plan=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String("' +
        $data + '")) | ConvertFrom-Json; $phase="' + $phase + '"; & {' + $transaction + '}; exit 0 } catch {exit 1}'
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($code))
    $ps = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
    $proc = Start-Process -FilePath $ps -Verb RunAs -ArgumentList @('-NoProfile','-NonInteractive','-EncodedCommand',$encoded) -WindowStyle Hidden -PassThru -Wait
    if ($proc.ExitCode -ne 0) { throw "File transaction failed: $phase" }
}
function Launch($health) {
    $argsList = @($plan.restart)
    if ($health) { $argsList += @('--update-health', $plan.marker) }
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $exe
    $start.WorkingDirectory = $plan.install
    $start.UseShellExecute = $false
    # CommandLineToArgvW quoting, including embedded quotes and trailing backslashes.
    $start.Arguments = ($argsList | ForEach-Object { '"' + (($_ -replace '(\\*)"', '$1$1\"') -replace '(\\+)$','$1$1') + '"' }) -join ' '
    return [Diagnostics.Process]::Start($start)
}
$recovery = if ($Recover) { [IO.File]::ReadAllText((Join-Path $stage 'recovery.json')) | ConvertFrom-Json }
if ($Recover) {
    $plan.parent = $recovery.parent
    $plan.restart = $recovery.restart
}
$applied = $false
$healthy = $false
$algorithm = [Security.Cryptography.SHA256]::Create()
try { $key = [BitConverter]::ToString($algorithm.ComputeHash($utf8.GetBytes($plan.install.ToUpperInvariant()))).Replace('-','') }
finally { $algorithm.Dispose() }
$mutex = [Threading.Mutex]::new($false, "Global\DesktopWidgets.LimitsUpdate.$key")
try { $ownsInstall = $mutex.WaitOne(0) }
catch [Threading.AbandonedMutexException] { $ownsInstall = $true }
if (!$ownsInstall) { Log 'Другая копия уже обновляет эту установку.'; $mutex.Dispose(); exit 1 }
try {
    $parentProcess = Get-Process -Id $plan.parent -ErrorAction SilentlyContinue
    [IO.File]::WriteAllText((Join-Path $stage 'waiting'), '')
    if ($parentProcess -and !$parentProcess.WaitForExit(30000)) { throw 'Parent did not exit within 30 seconds.' }
    $resume = $Recover
    $elevate = $false
    $probe = Join-Path $plan.install ('.limits-write-' + [guid]::NewGuid())
    try { [IO.File]::Open($probe, 'CreateNew', 'Write', 'None').Dispose(); [IO.File]::Delete($probe) }
    catch [UnauthorizedAccessException] { $elevate = $true }
    if (!$elevate) { Log 'Каталог установки доступен на запись текущему пользователю.' }
    if ($Recover) {
        $childFile = Join-Path $stage 'child.pid'
        $confirmed = [IO.File]::Exists($childFile) -and [IO.File]::Exists($plan.marker) -and
            [IO.File]::ReadAllText($plan.marker) -ceq "$([IO.File]::ReadAllText($childFile)) $($plan.version)"
        if ($confirmed) { Phase 'recover-confirmed' } else { Phase 'rollback' }
        Log 'Восстановление прерванного обновления завершено.'
        if ($recovery.retry) { $plan.restart = @($plan.restart) + @($recovery.retry) }
        return
    }
    Phase 'install'
    $applied = $true
    $child = Launch $true
    [IO.File]::WriteAllText((Join-Path $stage 'child.pid'), [string]$child.Id)
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while (!$child.HasExited -and $watch.Elapsed.TotalSeconds -lt 120) {
        if ([IO.File]::Exists($plan.marker)) {
            $receipt = [IO.File]::ReadAllText($plan.marker)
            if ($receipt -eq "$($child.Id) $($plan.version)") { $healthy = $true; break }
        }
        Start-Sleep -Milliseconds 200
    }
    if (!$healthy) { throw 'Новая версия не прошла проверку запуска.' }
    Phase 'commit'
    Log "Установлена версия $($plan.version). PID=$($child.Id)"
} catch {
    $reason = $_.Exception.Message
    if ($Recover) {
        [IO.File]::WriteAllText((Join-Path $stage 'recovery-attempt'), $reason, $utf8)
    }
    Log "Ошибка обновления: $reason"
    if ($healthy -or $Recover) { exit 1 }
    if ($applied) {
        if ($child -and !$child.HasExited) { $child.Kill(); if (!$child.WaitForExit(15000)) { throw 'New process is still running' } }
        Phase 'rollback'
    }
    # Keep the backup for recovery if restoration itself failed.
    if (!(Test-Path -LiteralPath $backup)) {
        $restartPrevious = $true
    }
} finally {
    if (!($Recover -and $reason) -and !(Test-Path -LiteralPath $backup) -and [IO.Directory]::GetParent($stage).Name -eq 'staging') {
        try { [IO.Directory]::Delete($stage, $true) }
        catch {
            if (!$resume) { throw }
            Write-Warning "Не удалось удалить каталог подготовки: $($_.Exception.Message)"
        }
    }
    $mutex.ReleaseMutex()
    $mutex.Dispose()
    if ($restartPrevious) {
        $previous = Launch $false
        Log "Запущена прежняя версия: $reason PID=$($previous.Id)"
    }
    if ($resume) {
        if ($reason -and ![IO.File]::Exists($exe)) { $exe = Join-Path $backup 'original/LimitsXplat.exe' }
        $restored = Launch $false
        if ($reason) { Log "Восстановление не удалось: $reason PID=$($restored.Id)" }
        else { Log "Продолжена работа после восстановления. PID=$($restored.Id)" }
    }
}
