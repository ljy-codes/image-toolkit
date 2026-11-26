param(
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$solution = Join-Path $root 'ImageToolkit.sln'
$largeFileGuard = Join-Path $PSScriptRoot 'check-large-files.ps1'
& $largeFileGuard -Root $root
if ($LASTEXITCODE -ne 0) {
    throw "Large-file check failed with exit code $LASTEXITCODE."
}
$dotnetCommand = Get-Command dotnet -ErrorAction SilentlyContinue
$dotnet = if ($dotnetCommand) {
    $dotnetCommand.Source
}
else {
    Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
}
if (-not (Test-Path -LiteralPath $dotnet)) {
    throw '.NET SDK was not found. Install the .NET 10 SDK.'
}

& $dotnet restore $solution `
    -m:1 `
    -p:UseSharedCompilation=false `
    -p:NuGetAudit=false `
    -p:RestoreIgnoreFailedSources=false
if ($LASTEXITCODE -ne 0) {
    throw "dotnet restore failed with exit code $LASTEXITCODE."
}

& $dotnet build $solution `
    -c $Configuration `
    --no-restore `
    -m:1 `
    -p:UseSharedCompilation=false `
    -p:NuGetAudit=false
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed with exit code $LASTEXITCODE."
}
