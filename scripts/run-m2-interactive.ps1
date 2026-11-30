$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$logDir = Join-Path $repoRoot 'artifacts\gates'
New-Item -ItemType Directory -Path $logDir -Force | Out-Null
$logPath = Join-Path $logDir 'm2-interactive.log'

$dotnetRoot = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet'
if (Test-Path $dotnetRoot) {
    $env:DOTNET_ROOT = $dotnetRoot
    $env:PATH = "$dotnetRoot;$env:PATH"
}

$sessionInfo = & quser 2>$null | Out-String
Write-Host "[Interactive-M2] 当前会话：`n$sessionInfo"
Write-Host "[Interactive-M2] 开始执行完整 M2（含 RequiresDefaultDesktop 真实桌面 WGC/OCR）门禁，日志写入：$logPath"

@(
    Write-Output "[Interactive-M2] Step 1/5: Release 全解决方案编译 (-warnaserror)..."
    & dotnet build (Join-Path $repoRoot 'PhantomWin.sln') -c Release -warnaserror
    if ($LASTEXITCODE -ne 0) { throw "Release 编译失败，退出码: $LASTEXITCODE" }

    Write-Output "[Interactive-M2] Step 2/5: 运行 PhantomWin.Tests.Unit..."
    & dotnet test (Join-Path $repoRoot 'tests\PhantomWin.Tests.Unit\PhantomWin.Tests.Unit.csproj') -c Release --no-build
    if ($LASTEXITCODE -ne 0) { throw "Unit 测试失败，退出码: $LASTEXITCODE" }

    Write-Output "[Interactive-M2] Step 3/5: 全量运行 PhantomWin.Tests.Capture（含 RequiresDefaultDesktop）..."
    & dotnet test (Join-Path $repoRoot 'tests\PhantomWin.Tests.Capture\PhantomWin.Tests.Capture.csproj') -c Release --no-build
    if ($LASTEXITCODE -ne 0) { throw "Capture 全量测试失败，退出码: $LASTEXITCODE" }

    Write-Output "[Interactive-M2] Step 4/5: 全量运行 PhantomWin.Tests.Ocr..."
    & dotnet test (Join-Path $repoRoot 'tests\PhantomWin.Tests.Ocr\PhantomWin.Tests.Ocr.csproj') -c Release --no-build
    if ($LASTEXITCODE -ne 0) { throw "OCR 全量测试失败，退出码: $LASTEXITCODE" }

    Write-Output "[Interactive-M2] Step 5/5: 全量运行 M2 / ZeroIntrusion / Perf / M1 / Fault E2E（含 RequiresDefaultDesktop）..."
    & dotnet test (Join-Path $repoRoot 'tests\PhantomWin.Tests.E2E\PhantomWin.Tests.E2E.csproj') -c Release --no-build --filter 'Category=M2|Category=ZeroIntrusion|Category=Perf|Category=M1|Category=Fault'
    if ($LASTEXITCODE -ne 0) { throw "E2E 全量交互桌面门禁失败，退出码: $LASTEXITCODE" }

    Write-Output "[Interactive-M2] 所有交互桌面 M2 门禁全部通过。"
) 2>&1 | Tee-Object -FilePath $logPath

if ($LASTEXITCODE -ne 0) {
    throw "M2 交互桌面门禁失败，退出码: $LASTEXITCODE"
}
