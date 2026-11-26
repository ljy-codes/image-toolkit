param(
    [string]$Root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path,
    [long]$MaximumBytes = 300MB,
    [switch]$IncludeIgnored
)

$ErrorActionPreference = 'Stop'
$resolvedRoot = (Resolve-Path -LiteralPath $Root).Path
$excludedDirectories = @(
    '.git',
    'artifacts',
    'bin',
    'obj',
    'tmp',
    '.nuget',
    '.dotnet-home'
)
if (-not $IncludeIgnored) {
    $excludedDirectories += 'tests\UserAssets'
}

$oversized = @(
    Get-ChildItem -LiteralPath $resolvedRoot -File -Recurse -Force |
        Where-Object {
            $relativePath = [IO.Path]::GetRelativePath(
                $resolvedRoot,
                $_.FullName)
            $parts = $relativePath -split '[\\/]'
            $excluded = $false
            foreach ($directory in $excludedDirectories) {
                if ($parts -contains $directory -or
                    $relativePath.StartsWith(
                        "$directory\",
                        [StringComparison]::OrdinalIgnoreCase)) {
                    $excluded = $true
                    break
                }
            }

            -not $excluded -and $_.Length -gt $MaximumBytes
        }
)

if ($oversized.Count -gt 0) {
    $details = $oversized |
        ForEach-Object {
            $relativePath = [IO.Path]::GetRelativePath(
                $resolvedRoot,
                $_.FullName)
            "$relativePath ($($_.Length) bytes)"
        }
    throw (
        "发现超过 $MaximumBytes 字节的文件，已停止流程：`n" +
        ($details -join "`n"))
}

Write-Host "Large-file check passed: limit=$MaximumBytes bytes"
