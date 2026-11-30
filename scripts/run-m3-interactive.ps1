$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$logDir = Join-Path $repoRoot 'artifacts\gates'
New-Item -ItemType Directory -Path $logDir -Force | Out-Null
$logPath = Join-Path $logDir 'm3-interactive.log'
if (Test-Path $logPath) {
    Remove-Item -Path $logPath -Force
}

$dotnetRoot = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet'
if (Test-Path $dotnetRoot) {
    $env:DOTNET_ROOT = $dotnetRoot
    $env:PATH = "$dotnetRoot;$env:PATH"
}

function Write-GateLine {
    param([string]$Message)
    $Message | Tee-Object -FilePath $logPath -Append
}

function Invoke-GateCommand {
    param(
        [string]$StepTitle,
        [string[]]$CommandArgs
    )

    Write-GateLine $StepTitle
    & dotnet @CommandArgs 2>&1 | Tee-Object -FilePath $logPath -Append
    if ($LASTEXITCODE -ne 0) {
        throw "$StepTitle 失败，退出码: $LASTEXITCODE"
    }
}

$sessionInfo = & quser 2>$null | Out-String
Write-GateLine "[Interactive-M3] 当前会话：`n$sessionInfo"
Write-GateLine "[Interactive-M3] 开始执行完整 M3（含 Capture、Unit、Win32Msg、Chromium 及 RequiresDefaultDesktop/MayAffectForeground E2E）门禁，日志写入：$logPath"

Invoke-GateCommand -StepTitle "[Interactive-M3] Step 1/6: Release 全解决方案编译 (-warnaserror)..." -CommandArgs @('build', (Join-Path $repoRoot 'PhantomWin.sln'), '-c', 'Release', '-warnaserror')
Invoke-GateCommand -StepTitle "[Interactive-M3] Step 2/6: 运行 PhantomWin.Tests.Unit..." -CommandArgs @('test', (Join-Path $repoRoot 'tests\PhantomWin.Tests.Unit\PhantomWin.Tests.Unit.csproj'), '-c', 'Release', '--no-build')
Invoke-GateCommand -StepTitle "[Interactive-M3] Step 3/6: 全量运行 PhantomWin.Tests.Capture..." -CommandArgs @('test', (Join-Path $repoRoot 'tests\PhantomWin.Tests.Capture\PhantomWin.Tests.Capture.csproj'), '-c', 'Release', '--no-build')
Invoke-GateCommand -StepTitle "[Interactive-M3] Step 4/6: 全量运行 PhantomWin.Tests.Win32Msg..." -CommandArgs @('test', (Join-Path $repoRoot 'tests\PhantomWin.Tests.Win32Msg\PhantomWin.Tests.Win32Msg.csproj'), '-c', 'Release', '--no-build')
Invoke-GateCommand -StepTitle "[Interactive-M3] Step 5/6: 全量运行 PhantomWin.Tests.Chromium（含 MayAffectForeground）..." -CommandArgs @('test', (Join-Path $repoRoot 'tests\PhantomWin.Tests.Chromium\PhantomWin.Tests.Chromium.csproj'), '-c', 'Release', '--no-build')
Invoke-GateCommand -StepTitle "[Interactive-M3] Step 6/6: 全量运行 M3 / M2 / M1 / ZeroIntrusion / Fault / Perf E2E（含 RequiresDefaultDesktop 与 MayAffectForeground）..." -CommandArgs @('test', (Join-Path $repoRoot 'tests\PhantomWin.Tests.E2E\PhantomWin.Tests.E2E.csproj'), '-c', 'Release', '--no-build', '--filter', 'Category=M3|Category=M2|Category=M1|Category=ZeroIntrusion|Category=Fault|Category=Perf')

Write-GateLine "[Interactive-M3] 所有交互桌面 M3 门禁全部通过。"
