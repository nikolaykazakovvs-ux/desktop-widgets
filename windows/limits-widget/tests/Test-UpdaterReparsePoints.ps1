param(
    [Parameter(Mandatory)][string]$OutDir,
    [string]$UpdaterPath
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Load the updater's actual preflight functions without running its installation entry point.
if (-not $UpdaterPath) { $UpdaterPath = Join-Path $PSScriptRoot '../../../scripts/update-limits-widget.ps1' }
$parseErrors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile(
    (Resolve-Path -LiteralPath $UpdaterPath).Path, [ref]$null, [ref]$parseErrors)
if ($parseErrors.Count) { throw $parseErrors[0] }
foreach ($definition in $ast.EndBlock.Statements) {
    if ($definition -is [Management.Automation.Language.FunctionDefinitionAst]) {
        . ([scriptblock]::Create($definition.Extent.Text))
    }
}

$scratch = New-Item -ItemType Directory -Path (Join-Path $OutDir ('reparse-' + [guid]::NewGuid().ToString('N')))
$state = Join-Path $scratch.FullName 'state.json'
[IO.File]::WriteAllText($state, '0')
$progress = [hashtable]::Synchronized(@{ Writes = 0; Stop = $false })
$writer = [powershell]::Create()
try {
    [void]$writer.AddScript({
        param($path, $progress)
        $ErrorActionPreference = 'Stop'
        $timer = [Diagnostics.Stopwatch]::StartNew()
        while (-not $progress.Stop -and $timer.Elapsed.TotalSeconds -lt 30) {
            $next = $progress.Writes + 1
            [IO.File]::WriteAllText("$path.tmp", [string]$next)
            [IO.File]::Replace("$path.tmp", $path, [NullString]::Value)
            $progress.Writes = $next
        }
    }).AddArgument($state).AddArgument($progress)
    $running = $writer.BeginInvoke()
    try {
        while ($progress.Writes -eq 0 -and -not $running.IsCompleted) { Start-Sleep -Milliseconds 5 }
        $before = $progress.Writes
        for ($i = 0; $i -lt 2048; $i++) {
            Assert-NoReparsePoint -Path $state
            Assert-NoReparsePointsInTree -RootPath $state
        }
        $during = $progress.Writes - $before
    } finally {
        $progress.Stop = $true
        $writer.EndInvoke($running)
    }
    if ($during -lt 2) { throw "No concurrent replacement observed ($during writes during checks)." }
    Write-Output "PASS: 2048 preflight iterations, $during concurrent state.json replacements."
} finally {
    $writer.Dispose()
}

function Assert-Rejected([scriptblock]$Check, [string]$Expected) {
    try { & $Check } catch {
        if ($_.Exception.Message -ceq $Expected) { return }
        throw
    }
    throw "Preflight accepted a real link. Expected '$Expected'."
}

$target = New-Item -ItemType Directory -Path (Join-Path $scratch.FullName 'target')
foreach ($type in 'Junction', 'SymbolicLink') {
    $link = Join-Path $scratch.FullName $type
    try {
        New-Item -ItemType $type -Path $link -Target $target.FullName -ErrorAction Stop | Out-Null
    } catch {
        # A directory symlink needs elevation or Developer Mode. GitHub Actions runners have it, so the
        # case stays mandatory there; on a developer machine without the privilege it is skipped openly.
        $denied = $_.FullyQualifiedErrorId -like 'NewItemSymbolicLinkElevationRequired*'
        if ($type -eq 'SymbolicLink' -and $denied -and $env:GITHUB_ACTIONS -ne 'true') {
            Write-Output 'SKIP: SymbolicLink case needs elevation or Developer Mode on this machine; it is mandatory in CI.'
            continue
        }
        throw
    }
    try {
        Assert-Rejected { Assert-NoReparsePoint -Path $link } "Reparse point (symlink/junction) rejected at path: $link"
        Assert-Rejected { Assert-NoReparsePointsInAncestors -FullPath (Join-Path $link 'child') } "Reparse point rejected in ancestor path: $link"
        Assert-Rejected { Assert-NoReparsePointsInTree -RootPath $scratch.FullName } "Reparse point rejected inside directory tree: $link"
        Write-Output "PASS: $type rejected directly, in an ancestor and inside the tree."
    } finally {
        [IO.Directory]::Delete($link)
    }
}
