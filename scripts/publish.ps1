param(
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $root 'src\ImageToolkit.App\ImageToolkit.App.csproj'
$output = Join-Path $root 'artifacts\publish\win-x64'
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

if (Test-Path -LiteralPath $output) {
    $resolvedOutput = (Resolve-Path -LiteralPath $output).Path
    $artifactsRoot = [IO.Path]::GetFullPath((Join-Path $root 'artifacts'))
    if (-not $resolvedOutput.StartsWith($artifactsRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to clean a path outside the repository artifacts directory: $resolvedOutput"
    }

    Remove-Item -LiteralPath $resolvedOutput -Recurse -Force
}

& $dotnet publish $project `
    -c $Configuration `
    -r win-x64 `
    --self-contained true `
    -p:NuGetAudit=false `
    -m:1 `
    -p:PublishSingleFile=false `
    -p:UseSharedCompilation=false `
    -o $output
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

$workerProject = Join-Path $root 'src\ImageToolkit.Assistant.Worker\ImageToolkit.Assistant.Worker.csproj'
$workerOutput = Join-Path $output 'assistant-worker'
& $dotnet publish $workerProject `
    -c $Configuration `
    -r win-x64 `
    --self-contained true `
    -p:NuGetAudit=false `
    -m:1 `
    -p:PublishSingleFile=false `
    -p:UseSharedCompilation=false `
    -o $workerOutput
if ($LASTEXITCODE -ne 0) {
    throw "Offline assistant worker publish failed with exit code $LASTEXITCODE."
}
if (-not (Test-Path -LiteralPath (Join-Path $workerOutput 'ImageToolkit.Assistant.Worker.exe'))) {
    throw 'Published output does not contain the offline assistant worker.'
}
if (Get-ChildItem -LiteralPath $output -Recurse -File |
    Where-Object { $_.Extension -in '.gguf', '.onnx' }) {
    throw 'Model weights must not be included in the published application.'
}

$executable = Join-Path $output 'ImageToolkit.App.exe'
if (-not (Test-Path -LiteralPath $executable)) {
    throw "Published output does not contain the application executable: $executable"
}

Write-Host "Publish completed: $output"
