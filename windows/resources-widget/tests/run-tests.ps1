param(
    [string]$OutDir = ''
)

# Компилирует виджет вместе с проверками сетевого блока, журнала и замера скорости
# (C# 5, встроенный csc.exe .NET Framework 4.8) и запускает их. .NET SDK не нужен.
# Запуск: powershell -NoProfile -ExecutionPolicy Bypass -File .\windows\resources-widget\tests\run-tests.ps1 [-OutDir <каталог>]

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path ([IO.Path]::GetTempPath()) ('resources-widget-tests-' + [DateTime]::UtcNow.ToString('yyyyMMddHHmmss'))
}
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$wpf = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF'
$exe = Join-Path $OutDir 'ResourcesWidgetTests.exe'

$sources = @(Get-ChildItem -Path (Join-Path $root 'src') -Recurse -Filter *.cs | ForEach-Object { $_.FullName })
$sources += Join-Path $root 'installer\shared\SensorSecurity.cs'
$sources += Join-Path $root '..\..\telemetry\publisher-shared\TelemetrySnapshotWriter.cs'
$sources += Join-Path $root 'tools\NetworkLogSanitizer.cs'
$sources += Join-Path $PSScriptRoot 'NetworkOverhaulTests.cs'

& $csc /nologo /target:exe /optimize+ /out:$exe `
    /main:NetworkOverhaulTests `
    /lib:$wpf `
    /r:PresentationCore.dll `
    /r:PresentationFramework.dll `
    /r:WindowsBase.dll `
    /r:System.Xaml.dll `
    /r:System.Drawing.dll `
    /r:System.Windows.Forms.dll `
    /r:System.Management.dll `
    $sources

if ($LASTEXITCODE -ne 0) {
    throw "Compilation of ResourcesWidgetTests.exe failed with exit code $LASTEXITCODE"
}

$runOut = Join-Path $OutDir 'run-output'
& $exe $runOut
if ($LASTEXITCODE -ne 0) {
    throw "ResourcesWidgetTests.exe failed with exit code $LASTEXITCODE"
}
Write-Host "Resources widget tests passed. Output: $OutDir"
