<#
.SYNOPSIS
    Детерминированный идемпотентный инструмент миграции и санитизации исторических журналов сети ResourcesWidget.

.DESCRIPTION
    Приводит каталог network-log (days.json, events.csv, YYYY-MM-DD.csv) к чистому и консистентному состоянию:
    1. Создаёт полную резервную копию исходных файлов в BackupDir с манифестом SHA-256 (manifest-sha256.json) до первой мутации.
    2. Очищает поминутные YYYY-MM-DD.csv и days.json от аномальных скачков сброса счётчиков драйвера (> linkBps) и клэмпит односекундные превышения джиттера таймера к потолку linkBps / 8 без потери подтверждённого трафика.
    3. Реконструирует в days.json атрибуты адаптеров по схеме журнала версии 1.2.0: peakChannelBps, wiredLinkMinBps, wiredLinkMaxBps, linkMinBps, linkMaxBps, transportKind.
    4. Очищает events.csv от фантомных записей lag на фоне обрывов, схлопывает раздробленные серии однотипных событий с зазором <= 30 с и синхронизирует счётчики в days.json. Только с -ConvertLongDownsToResume: down длительностью >= 1 ч переписываются в resume (сон от отключения по длительности не отличить; по умолчанию не делается).
    5. Гарантирует строгую побайтовую и семантическую идемпотентность при повторном запуске.

.PARAMETER LogDir
    Путь к целевому каталогу журнала сети (например, ...\network-log или ...\sandbox-log).

.PARAMETER BackupDir
    Путь к каталогу резервной копии. Если не указан, создаётся рядом с LogDir с временной меткой.
    При повторном запуске с уже существующим BackupDir/manifest-sha256.json исходный бэкап сохраняется неизменным.

.PARAMETER ConvertLongDownsToResume
    Явное включение: down длительностью от 1 ч переписывается в resume (bad=0), счётчик отключений дня пересчитывается.
    По умолчанию выключено: настоящее отключение сети (кабель, роутер) нельзя отличить от сна по одной длительности.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [string]$LogDir,

    [Parameter(Mandatory = $false, Position = 1)]
    [string]$BackupDir = "",

    [switch]$ConvertLongDownsToResume
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$csPath  = Join-Path $PSScriptRoot "NetworkLogSanitizer.cs"
$dllPath = Join-Path $PSScriptRoot "NetworkLogSanitizer.dll"

if (-not (Test-Path -LiteralPath $csPath)) {
    throw "Не найден исходный файл C#-модуля: $csPath"
}

if (-not ("ResourcesWidgetSanitizer.NetworkLogSanitizer" -as [type])) {
    $needCompile = (-not (Test-Path -LiteralPath $dllPath)) -or
                   ((Get-Item -LiteralPath $csPath).LastWriteTimeUtc -gt (Get-Item -LiteralPath $dllPath).LastWriteTimeUtc)

    if ($needCompile) {
        $cscCandidates = @(
            "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe",
            "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319\csc.exe"
        )
        $cscExe = $cscCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1

        if ($null -ne $cscExe) {
            $out = & $cscExe /nologo /target:library /optimize+ /out:$dllPath $csPath 2>&1
            if ($LASTEXITCODE -ne 0) {
                throw ("Ошибка компиляции NetworkLogSanitizer.cs через csc.exe:`n" + ($out -join "`n"))
            }
        } else {
            Add-Type -Path $csPath -Language CSharp
        }
    }

    if (-not ("ResourcesWidgetSanitizer.NetworkLogSanitizer" -as [type]) -and (Test-Path -LiteralPath $dllPath)) {
        Add-Type -Path $dllPath
    }
}

$resolvedLogDir = [System.IO.Path]::GetFullPath($LogDir)
$resolvedBackupDir = if ([string]::IsNullOrWhiteSpace($BackupDir)) { "" } else { [System.IO.Path]::GetFullPath($BackupDir) }

$jsonResult = [ResourcesWidgetSanitizer.NetworkLogSanitizer]::Run($resolvedLogDir, $resolvedBackupDir, [bool]$ConvertLongDownsToResume)
$resultObj = $jsonResult | ConvertFrom-Json

Write-Host ("=== Sanitize-NetworkLog завершён успешно ===") -ForegroundColor Green
Write-Host ("  Каталог логов               : {0}" -f $resultObj.logDir)
Write-Host ("  Каталог бэкапа              : {0} (создан в этом запуске: {1})" -f $resultObj.backupDir, $resultObj.backupCreatedNow)
Write-Host ("  Обработано дней / CSV       : {0} / {1}" -f $resultObj.daysProcessed, $resultObj.csvFilesProcessed)
Write-Host ("  Сбросов счётчика очищено    : {0}" -f $resultObj.counterResetRowsCleared)
Write-Host ("  Строк джиттера клэмпнуто    : {0}" -f $resultObj.jitterRowsClamped)
Write-Host ("  Событий events.csv (до->после): {0} -> {1}" -f $resultObj.eventsBeforeCount, $resultObj.eventsAfterCount)
Write-Host ("    - удалено lag на обрывах  : {0}" -f $resultObj.lagsRemovedOverlappingOutage)
Write-Host ("    - схлопнуто lag (<=30с)   : {0}" -f $resultObj.lagsCoalescedReduction)
Write-Host ("    - схлопнуто обрывов       : {0}" -f $resultObj.outagesCoalescedReduction)
Write-Host ("    - схлопнуто отключений    : {0}" -f $resultObj.downsCoalescedReduction)
Write-Host ("    - пауз сна в resume       : {0}" -f $resultObj.sleepDownsConvertedToResume)
Write-Host ("  Изменено файлов             : {0}" -f $resultObj.modifiedFilesCount)

return $resultObj
