# Runs in a separate PowerShell only for a protected installation. $plan, $phase are supplied in memory.
$ErrorActionPreference = 'Stop'
$backup = Join-Path $plan.install '.limits-update-backup'
$old = @{}
$new = @{}
foreach ($p in $plan.oldFiles.psobject.Properties) { $old[$p.Name] = $p.Value }
foreach ($p in $plan.newFiles.psobject.Properties) { $new[$p.Name] = $p.Value }
$old['app-files.json'] = $plan.oldIndex
$new['app-files.json'] = $plan.newIndex

function FilePath($root, $name) {
    if ($name -notmatch '^(LimitsXplat\.exe|LICENSE\.txt|app-files\.json|Notices/[^:<>|*?"\\]+)$' -or
        ($name.Split('/') | Where-Object { !$_ -or $_ -eq '.' -or $_ -eq '..' -or $_.EndsWith('.') -or $_.EndsWith(' ') })) {
        throw 'Invalid application file path'
    }
    $path = [IO.Path]::GetFullPath((Join-Path $root $name))
    for ($item = $path; $item; $item = [IO.Path]::GetDirectoryName($item)) {
        if ((Test-Path -LiteralPath $item) -and ((Get-Item -Force -LiteralPath $item).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Linked path: $item"
        }
    }
    return $path
}
function Verify($path, $hash) {
    $stream = [IO.File]::OpenRead($path)
    $algorithm = [Security.Cryptography.SHA256]::Create()
    try { $actual = [BitConverter]::ToString($algorithm.ComputeHash($stream)).Replace('-','') }
    finally { $stream.Dispose(); $algorithm.Dispose() }
    if ($actual -ine $hash) { throw [IO.InvalidDataException]::new("SHA-256 mismatch: $path") }
}
function MoveFile($source, $target) {
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        try { [IO.File]::Move($source, $target); return }
        catch [IO.IOException] {
            if (($_.Exception.GetBaseException().HResult -band 65535) -notin @(32,33) -or $timer.Elapsed.TotalSeconds -ge 5) { throw }
            Start-Sleep -Milliseconds 100
        }
    }
}
function CleanBackup {
    foreach ($pair in @(@('original', $old), @('next', $new))) {
        $root = Join-Path $backup $pair[0]
        foreach ($name in $pair[1].Keys) {
            $p = FilePath $root $name
            if ([IO.File]::Exists($p)) { [IO.File]::Delete($p) }
            $d = [IO.Path]::GetDirectoryName($p)
            while ($d.StartsWith($root, [StringComparison]::OrdinalIgnoreCase) -and [IO.Directory]::Exists($d)) {
                if ([IO.Directory]::GetFileSystemEntries($d).Length) { break }
                [IO.Directory]::Delete($d)
                $d = [IO.Path]::GetDirectoryName($d)
            }
        }
    }
    [IO.File]::Delete((Join-Path $backup 'transaction'))
    [IO.Directory]::Delete($backup)
}
# Check every source before removing anything. Replay also accepts a file already restored
# by an earlier interrupted rollback. A file with an unknown hash is never overwritten.
function Restore {
    $restore = @()
    $remove = @()
    foreach ($name in $old.Keys) {
        $live = FilePath $plan.install $name
        $saved = FilePath (Join-Path $backup 'original') $name
        if ([IO.File]::Exists($live)) {
            try { Verify $live $old[$name]; continue } catch [IO.InvalidDataException] { }
            if (!$new.ContainsKey($name)) { throw "Unknown installed file: $name" }
            Verify $live $new[$name]
        }
        Verify $saved $old[$name]
        $restore += $name
    }
    foreach ($name in $new.Keys) {
        $live = FilePath $plan.install $name
        if (!$old.ContainsKey($name) -and (Test-Path -LiteralPath $live)) {
            Verify $live $new[$name]
            $remove += $live
        }
    }
    foreach ($name in $restore) {
        $live = FilePath $plan.install $name
        $saved = FilePath (Join-Path $backup 'original') $name
        if ([IO.File]::Exists($live)) { [IO.File]::Replace($saved, $live, [NullString]::Value) }
        else { MoveFile $saved $live }
    }
    foreach ($live in $remove) { [IO.File]::Delete($live) }
    CleanBackup
}
$identity = Join-Path $backup 'transaction'
if ($phase -ne 'install') {
    if ([IO.File]::Exists($identity) -and [IO.File]::ReadAllText($identity) -cne [IO.Path]::GetFileName($plan.marker)) {
        throw 'Backup belongs to another update'
    }
    if ($phase -in @('commit', 'recover-confirmed')) {
        try {
            foreach ($name in $new.Keys) { Verify (FilePath $plan.install $name) $new[$name] }
            foreach ($name in $old.Keys) {
                if (!$new.ContainsKey($name) -and (Test-Path -LiteralPath (FilePath $plan.install $name))) { throw "Unexpected installed file: $name" }
            }
        } catch {
            if ($phase -ne 'recover-confirmed') { throw }
            Restore
            return
        }
        CleanBackup
    } elseif ($phase -eq 'rollback') { Restore } else { throw 'Unknown replacement phase' }
    return
}
foreach ($name in $old.Keys) { Verify (FilePath $plan.install $name) $old[$name] }
foreach ($name in $new.Keys) {
    $target = FilePath $plan.install $name
    if (!$old.ContainsKey($name) -and (Test-Path -LiteralPath $target)) { throw "Foreign file: $target" }
}
$null = New-Item -ItemType Directory -Path $backup -ErrorAction Stop
try {
    [IO.File]::WriteAllText($identity, [IO.Path]::GetFileName($plan.marker))
    foreach ($name in $new.Keys) {
        $candidate = FilePath (Join-Path $backup 'next') $name
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($candidate))
        [IO.File]::Copy((FilePath $plan.payload $name), $candidate)
        Verify $candidate $new[$name]
    }
    foreach ($name in $old.Keys) {
        $live = FilePath $plan.install $name
        $saved = FilePath (Join-Path $backup 'original') $name
        if ($new.ContainsKey($name)) {
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($saved))
            [IO.File]::Replace((FilePath (Join-Path $backup 'next') $name), $live, $saved)
        } else { MoveFile $live $saved }
    }
    foreach ($name in $new.Keys) {
        if (!$old.ContainsKey($name)) { MoveFile (FilePath (Join-Path $backup 'next') $name) (FilePath $plan.install $name) }
    }
} catch { Restore; throw }
