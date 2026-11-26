param(
    [string]$Root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path,
    [long]$MaximumBytes = 300MB,
    [switch]$IncludeIgnored,
    [switch]$Staged,
    [switch]$Push
)

$ErrorActionPreference = 'Stop'
$resolvedRoot = (Resolve-Path -LiteralPath $Root).Path
$oversized = [Collections.Generic.List[string]]::new()
if ($Push) {
    # Inspect reachable object metadata only, including files removed in later commits.
    # Git supplies ref updates on stdin; deletions have an all-zero local object ID.
    $seen = [Collections.Generic.HashSet[string]]::new()
    foreach ($update in ([Console]::In.ReadToEnd() -split '\r?\n')) {
        if ([string]::IsNullOrWhiteSpace($update)) { continue }
        $fields = $update -split '\s+'
        if ($fields.Count -ne 4 -or $fields[1] -notmatch '^[0-9a-fA-F]{40,64}$') {
            throw 'Cannot inspect push ref metadata.'
        }
        $localObject = $fields[1]
        if ($localObject -match '^0+$') { continue }
        $objects = @(& git -C $resolvedRoot rev-list --objects --no-object-names $localObject)
        if ($LASTEXITCODE -ne 0) { throw 'Cannot enumerate pushed object metadata.' }
        $newObjects = @($objects | Where-Object { $seen.Add($_) })
        if ($newObjects.Count -eq 0) { continue }
        $metadata = $newObjects | & git -C $resolvedRoot cat-file '--batch-check=%(objectname) %(objecttype) %(objectsize)'
        if ($LASTEXITCODE -ne 0) { throw 'Cannot inspect pushed object sizes.' }
        foreach ($entry in $metadata) {
            $parts = $entry -split ' '
            if ($parts.Count -ne 3) { throw 'Invalid Git object metadata.' }
            if ($parts[1] -eq 'blob' -and [long]$parts[2] -gt $MaximumBytes) {
                $oversized.Add("Git blob $($parts[0]) ($($parts[2]) bytes)")
            }
        }
    }
}
elseif ($Staged) {
    # cat-file -s reads only the staged blob size, never its contents.
    $paths = & git -C $resolvedRoot -c core.quotepath=false diff --cached --name-only --diff-filter=ACMR
    if ($LASTEXITCODE -ne 0) { throw 'Cannot inspect the Git index.' }
    foreach ($relativePath in $paths) {
        $length = & git -C $resolvedRoot cat-file -s ":$relativePath"
        if ($LASTEXITCODE -ne 0) { throw "Cannot inspect staged file size: $relativePath" }
        if ([long]$length -gt $MaximumBytes) {
            $oversized.Add("$relativePath ($length bytes)")
        }
    }
}
else {
    $excludedNames = @('.git')
    if (-not $IncludeIgnored) {
        $excludedNames += @('artifacts', 'bin', 'obj', 'tmp', '.nuget', '.dotnet-home', 'downloaded')
    }
    $directories = [Collections.Generic.Stack[string]]::new()
    $directories.Push($resolvedRoot)
    while ($directories.Count -gt 0) {
        foreach ($item in Get-ChildItem -LiteralPath $directories.Pop() -Force) {
            if ($item.PSIsContainer) {
                if ($item.Name -notin $excludedNames -and
                    -not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                    $directories.Push($item.FullName)
                }
            }
            elseif ($item.Length -gt $MaximumBytes) {
                $relativePath = [IO.Path]::GetRelativePath($resolvedRoot, $item.FullName)
                $oversized.Add("$relativePath ($($item.Length) bytes)")
            }
        }
    }
}

if ($oversized.Count -gt 0) {
    throw (
        "发现超过 $MaximumBytes 字节的文件，已停止流程：`n" +
        ($oversized -join "`n"))
}

Write-Host "Large-file check passed: limit=$MaximumBytes bytes"
