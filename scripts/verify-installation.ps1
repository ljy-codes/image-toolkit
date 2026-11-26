param(
    [string]$InstallerPath = (Join-Path $PSScriptRoot '..\artifacts\installer\ImageToolkitSetup.exe'),
    [string]$InstallRoot,
    [switch]$KeepUserData
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$verificationRoot = Join-Path $repositoryRoot "artifacts\installation-check-$([Guid]::NewGuid().ToString('N'))"
$null = New-Item -ItemType Directory -Path $verificationRoot
$applicationRoot = if ($InstallRoot) { [IO.Path]::GetFullPath($InstallRoot) } else { Join-Path $verificationRoot 'app' }
$installer = (Resolve-Path -LiteralPath $InstallerPath).Path
$dataRoot = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'ImageToolkit'
$shortcutPaths = @(
    (Join-Path ([Environment]::GetFolderPath('Programs')) '苏影枢.lnk'),
    (Join-Path ([Environment]::GetFolderPath('Desktop')) '苏影枢.lnk')
)
$registryPaths = @(
    'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{8A3B086E-61AF-4EAC-B3F8-E7CB35A0F11D}_is1',
    'HKCU:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\{8A3B086E-61AF-4EAC-B3F8-E7CB35A0F11D}_is1',
    'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{8A3B086E-61AF-4EAC-B3F8-E7CB35A0F11D}_is1'
)

function Assert-NewPath([string]$Path) {
    if (Test-Path -LiteralPath $Path) {
        throw "验收需要干净环境，已保留现有路径并停止：$Path"
    }
    $ancestor = [IO.Path]::GetDirectoryName($Path)
    while ($ancestor -and (Test-Path -LiteralPath $ancestor)) {
        if ((Get-Item -LiteralPath $ancestor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "验收路径上级含目录链接，已停止：$ancestor"
        }
        $ancestor = [IO.Path]::GetDirectoryName($ancestor)
    }
}

function Invoke-InstallerProcess([string]$Path, [string[]]$Arguments) {
    $process = Start-Process -FilePath $Path -ArgumentList $Arguments -WindowStyle Hidden -PassThru
    if (-not $process.WaitForExit(60000)) {
        throw "安装/卸载超过 60 秒：$Path（PID $($process.Id)）"
    }
    if ($process.ExitCode -ne 0) { throw "安装/卸载失败：$Path，退出码 $($process.ExitCode)" }
}

Assert-NewPath $applicationRoot
Assert-NewPath $dataRoot
foreach ($path in $shortcutPaths + $registryPaths) { Assert-NewPath $path }
if (Get-Process -Name 'ImageToolkit.App', 'ImageToolkit.Assistant.Worker' -ErrorAction SilentlyContinue) {
    throw '已有苏影枢进程，请先退出；本脚本不会结束已有用户进程。'
}

$application = $null
$uninstalled = $false
$report = [ordered]@{ Installed = $false; Started = $false; Processed = $false; Uninstalled = $false }
try {
    Invoke-InstallerProcess $installer @(
        '/SP-', '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/TASKS=desktopicon',
        "/DIR=`"$applicationRoot`"", "/LOG=`"$(Join-Path $verificationRoot 'install.log')`"")
    $executable = Join-Path $applicationRoot 'ImageToolkit.App.exe'
    if (-not (Test-Path -LiteralPath $executable)) { throw '安装后缺少 ImageToolkit.App.exe。' }
    foreach ($path in $shortcutPaths) {
        if (-not (Test-Path -LiteralPath $path)) { throw "安装后缺少快捷方式：$path" }
    }
    if (-not ($registryPaths | Where-Object { Test-Path -LiteralPath $_ })) { throw '安装后缺少卸载注册表项。' }
    $report.Installed = $true

    $application = Start-Process -FilePath $executable -WindowStyle Hidden -PassThru
    $deadline = [DateTime]::UtcNow.AddSeconds(25)
    do {
        Start-Sleep -Milliseconds 250
        $application.Refresh()
        if ($application.HasExited) { throw "应用启动后意外退出：$($application.ExitCode)" }
    } until ($application.MainWindowHandle -ne 0 -or [DateTime]::UtcNow -gt $deadline)
    if ($application.MainWindowHandle -eq 0) { throw '应用未显示主窗口。' }
    Start-Sleep -Seconds 2
    $application.Refresh()
    $report.Started = $true
    $report.InitialWorkingSetBytes = $application.WorkingSet64
    $report.InitialPrivateBytes = $application.PrivateMemorySize64
    Start-Sleep -Seconds 8
    $application.Refresh()
    $report.IdleWorkingSetBytes = $application.WorkingSet64
    $report.IdlePrivateBytes = $application.PrivateMemorySize64
    $report.StartupPeakWorkingSetBytes = $application.PeakWorkingSet64
    $report.ThreadCount = $application.Threads.Count
    $report.LargestModules = @($application.Modules |
        Sort-Object ModuleMemorySize -Descending | Select-Object -First 15 |
        ForEach-Object { @{ Name = $_.ModuleName; MappedBytes = $_.ModuleMemorySize } })
    if (-not $application.CloseMainWindow() -or -not $application.WaitForExit(30000)) {
        throw '应用无法正常退出。'
    }
    if ($application.ExitCode -ne 0) { throw "应用退出码异常：$($application.ExitCode)" }

    $smokeDirectory = Join-Path $verificationRoot 'processing'
    $smoke = Start-Process -FilePath $executable -ArgumentList @(
        '--verify-installation', "`"$smokeDirectory`"") -WindowStyle Hidden -PassThru
    if (-not $smoke.WaitForExit(60000)) {
        $smoke.Kill()
        throw '已安装应用的图片处理验收超时。'
    }
    if ($smoke.ExitCode -ne 0 -or -not (Test-Path -LiteralPath (Join-Path $smokeDirectory 'smoke.json'))) {
        throw '已安装应用的五种图片格式处理验收失败。'
    }
    $report.Processed = $true
    $report.Processing = Get-Content -LiteralPath (Join-Path $smokeDirectory 'smoke.json') -Raw | ConvertFrom-Json

    # Small application-owned sentinels prove cleanup covers cache, logs and model directories.
    foreach ($relative in @('Cache\verify.txt', 'Logs\verify.txt', 'models\verify.txt',
        'assistant-models\verify.txt', 'assistant\knowledge\verify.txt')) {
        $sentinel = Join-Path $dataRoot $relative
        $null = New-Item -ItemType Directory -Path (Split-Path -Parent $sentinel) -Force
        Set-Content -LiteralPath $sentinel -Value 'installation verification' -Encoding utf8
    }
    $externalSentinel = Join-Path $verificationRoot 'external-source-keep.txt'
    Set-Content -LiteralPath $externalSentinel -Value 'must survive uninstall' -Encoding utf8

    $arguments = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART',
        "/LOG=`"$(Join-Path $verificationRoot 'uninstall.log')`"")
    if (-not $KeepUserData) { $arguments += '/PURGEUSERDATA' }
    Invoke-InstallerProcess (Join-Path $applicationRoot 'unins000.exe') $arguments
    $uninstalled = $true
    # The uninstaller removes its own executable after the child process exits.
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while ((Test-Path -LiteralPath $applicationRoot) -and [DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 250
    }
    foreach ($path in @($applicationRoot) + $shortcutPaths + $registryPaths) {
        if (Test-Path -LiteralPath $path) { throw "卸载残留：$path" }
    }
    if (-not $KeepUserData -and (Test-Path -LiteralPath $dataRoot)) { throw "卸载数据残留：$dataRoot" }
    if ($KeepUserData -and -not (Test-Path -LiteralPath $dataRoot)) { throw '保留数据选项未生效。' }
    if (-not (Test-Path -LiteralPath $externalSentinel)) { throw '卸载误删了外部测试源文件。' }
    if (Get-Process -Name 'ImageToolkit.App', 'ImageToolkit.Assistant.Worker' -ErrorAction SilentlyContinue) {
        throw '卸载后仍有苏影枢进程。'
    }
    $report.Uninstalled = $true
    $report.KeptUserData = [bool]$KeepUserData
    Write-Host "安装、启动、五种格式处理与卸载验收通过：$verificationRoot"
}
finally {
    if ($application -and -not $application.HasExited) {
        $application.Kill()
        $application.WaitForExit()
    }
    $uninstaller = Join-Path $applicationRoot 'unins000.exe'
    if (-not $uninstalled -and (Test-Path -LiteralPath $uninstaller)) {
        # Preconditions guaranteed this installation and data root did not exist before the test.
        Invoke-InstallerProcess $uninstaller @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/PURGEUSERDATA')
    }
    $report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (
        Join-Path $verificationRoot 'result.json') -Encoding utf8
}
