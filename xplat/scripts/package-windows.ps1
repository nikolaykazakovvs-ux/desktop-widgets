# Publish a portable x64 Windows app. Works with PowerShell 7 and the .NET 10 SDK on either host.
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [string] $Destination = (Join-Path $PSScriptRoot '../dist/Limits-win-x64.zip'),
    [string] $Version = ''
)
$ErrorActionPreference = 'Stop'
$xplat = Split-Path $PSScriptRoot -Parent
$target = [IO.Path]::GetFullPath($Destination)
if ([IO.Path]::GetExtension($target) -ine '.zip') { throw 'Destination must end in .zip' }
if (Test-Path -LiteralPath $target) { throw "Destination already exists: $target" }
$parent = [IO.Path]::GetDirectoryName($target)
[void][IO.Directory]::CreateDirectory($parent)
$stage = Join-Path $parent ('.limits-windows-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($stage)
try {
    $payload = Join-Path $stage 'app'
    $dotnet = if ($env:DOTNET) { $env:DOTNET } else { (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source }
    if (!$Version) { $Version = & python (Join-Path $PSScriptRoot 'release.py') version }
    & $dotnet publish (Join-Path $xplat 'Limits.App/Limits.App.csproj') -c Release -r win-x64 --self-contained true `
        "-p:Version=$Version" --disable-build-servers -m:1 -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false `
        --artifacts-path (Join-Path $stage 'build') -o $payload
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }
    if (-not (Test-Path -LiteralPath (Join-Path $payload 'LimitsXplat.exe') -PathType Leaf)) { throw 'Published executable not found' }
    Get-ChildItem -LiteralPath $payload -Filter '*.pdb' -File -Recurse | Remove-Item
    Copy-Item -LiteralPath (Join-Path (Split-Path $xplat -Parent) 'LICENSE') -Destination (Join-Path $payload 'LICENSE.txt')
    & python (Join-Path $PSScriptRoot 'release.py') inventory $payload (Join-Path $payload 'app-files.json') win-x64 --version $Version
    if ($LASTEXITCODE -ne 0) { throw 'Could not generate app-files.json' }
    $archive = Join-Path $stage 'package.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($payload, $archive, [IO.Compression.CompressionLevel]::Optimal, $false)
    [IO.File]::Move($archive, $target)
    Write-Output $target
}
finally {
    Remove-Item -LiteralPath $stage -Recurse -Force
}
