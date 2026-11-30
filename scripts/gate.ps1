[CmdletBinding()]
param(
    [ValidateSet('M0', 'M1', 'M2', 'M3', 'V4', 'All')]
    [string]$Milestone = 'M0'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Configure-DotNetPath {
    $dotnetRoot = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet'
    if (Test-Path $dotnetRoot) {
        $env:DOTNET_ROOT = $dotnetRoot
        $entries = @($env:PATH -split ';' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
        $filtered = @($entries | Where-Object { $_.TrimEnd('\') -ne $dotnetRoot.TrimEnd('\') })
        $env:PATH = (@($dotnetRoot) + $filtered) -join ';'
    }
}

Configure-DotNetPath
$repoRoot = Split-Path -Parent $PSScriptRoot

Push-Location $repoRoot
try {
    Write-Host "[Gate] 开始执行里程碑 $Milestone 门禁检查 (RepoRoot: $repoRoot)"

    Write-Host '[Gate] 1/3 构建 PhantomWin.sln (Release, 零警告)...'
    & dotnet build 'PhantomWin.sln' -c Release -warnaserror
    if ($LASTEXITCODE -ne 0) {
        throw "解决方案构建失败，退出码: $LASTEXITCODE"
    }

    Write-Host '[Gate] 1.5/3 快速执行架构防回归测试 ArchitectureTests...'
    & dotnet test 'tests/PhantomWin.Tests.Unit/PhantomWin.Tests.Unit.csproj' -c Release --no-build --filter 'FullyQualifiedName~ArchitectureTests'
    if ($LASTEXITCODE -ne 0) {
        throw "架构防回归门禁失败，退出码: $LASTEXITCODE"
    }

    Write-Host '[Gate] 2/3 运行全量单元测试 tests/PhantomWin.Tests.Unit (Release, --no-build)...'
    & dotnet test 'tests/PhantomWin.Tests.Unit/PhantomWin.Tests.Unit.csproj' -c Release --no-build
    if ($LASTEXITCODE -ne 0) {
        throw "单元测试失败，退出码: $LASTEXITCODE"
    }

    switch ($Milestone) {
        'M0' {
            Write-Host '[Gate] 3/3 使用 .NET 10 原生校验器验证 M0 探针矩阵与准入表产物...'
            & dotnet run --project 'tools/PhantomWin.Probe/PhantomWin.Probe.csproj' -c Release --no-build -- verify-gate --milestone M0
            if ($LASTEXITCODE -ne 0) {
                throw "M0 探针矩阵门禁校验失败，退出码: $LASTEXITCODE"
            }
        }
        'M1' {
            Write-Host '[Gate] 3/3 验证 M1 端到端与性能门禁...'
            $e2eProj = Join-Path $repoRoot 'tests\PhantomWin.Tests.E2E\PhantomWin.Tests.E2E.csproj'
            if (-not (Test-Path $e2eProj)) {
                throw "M1 门禁尚未就绪：未找到 $e2eProj"
            }

            & dotnet test $e2eProj -c Release --no-build --filter 'Category=M1|Category=ZeroIntrusion|Category=Fault'
            if ($LASTEXITCODE -ne 0) {
                throw "M1 E2E 用例失败，退出码: $LASTEXITCODE"
            }

            & dotnet test $e2eProj -c Release --no-build --filter 'Category=Perf'
            if ($LASTEXITCODE -ne 0) {
                throw "M1 性能门禁失败，退出码: $LASTEXITCODE"
            }
        }
        'M2' {
            Write-Host '[Gate] 3/5 运行 PhantomWin.Tests.Capture（排除 RequiresDefaultDesktop）...'
            $captureProj = Join-Path $repoRoot 'tests\PhantomWin.Tests.Capture\PhantomWin.Tests.Capture.csproj'
            if (-not (Test-Path $captureProj)) {
                throw "M2 门禁尚未就绪：未找到 $captureProj"
            }

            & dotnet test $captureProj -c Release --no-build --filter 'Category!=RequiresDefaultDesktop'
            if ($LASTEXITCODE -ne 0) {
                throw "M2 Capture 非桌面单元测试失败，退出码: $LASTEXITCODE"
            }

            Write-Host '[Gate] 4/5 运行 PhantomWin.Tests.Ocr...'
            $ocrProj = Join-Path $repoRoot 'tests\PhantomWin.Tests.Ocr\PhantomWin.Tests.Ocr.csproj'
            if (-not (Test-Path $ocrProj)) {
                throw "M2 门禁尚未就绪：未找到 $ocrProj"
            }

            & dotnet test $ocrProj -c Release --no-build
            if ($LASTEXITCODE -ne 0) {
                throw "M2 OCR 单元测试失败，退出码: $LASTEXITCODE"
            }

            Write-Host '[Gate] 5/5 验证 M2 视觉闭环与 E2E 门禁...'
            $e2eProj = Join-Path $repoRoot 'tests\PhantomWin.Tests.E2E\PhantomWin.Tests.E2E.csproj'
            if (-not (Test-Path $e2eProj)) {
                throw "M2 门禁尚未就绪：未找到 $e2eProj"
            }

            & dotnet test $e2eProj -c Release --no-build --filter '(Category=M2|Category=ZeroIntrusion|Category=Perf)&Category!=RequiresDefaultDesktop'
            if ($LASTEXITCODE -ne 0) {
                throw "M2 门禁失败，退出码: $LASTEXITCODE"
            }
        }
        'M3' {
            Write-Host '[Gate] 3/5 运行 PhantomWin.Tests.Win32Msg...'
            $win32MsgProj = Join-Path $repoRoot 'tests\PhantomWin.Tests.Win32Msg\PhantomWin.Tests.Win32Msg.csproj'
            if (-not (Test-Path $win32MsgProj)) {
                throw "M3 门禁尚未就绪：未找到 $win32MsgProj"
            }

            & dotnet test $win32MsgProj -c Release --no-build
            if ($LASTEXITCODE -ne 0) {
                throw "M3 Win32Msg 测试失败，退出码: $LASTEXITCODE"
            }

            Write-Host '[Gate] 4/5 运行 PhantomWin.Tests.Chromium（排除 MayAffectForeground）...'
            $chromiumProj = Join-Path $repoRoot 'tests\PhantomWin.Tests.Chromium\PhantomWin.Tests.Chromium.csproj'
            if (-not (Test-Path $chromiumProj)) {
                throw "M3 门禁尚未就绪：未找到 $chromiumProj"
            }

            & dotnet test $chromiumProj -c Release --no-build --filter 'Category!=MayAffectForeground'
            if ($LASTEXITCODE -ne 0) {
                throw "M3 Chromium 非交互测试失败，退出码: $LASTEXITCODE"
            }

            Write-Host '[Gate] 5/5 验证 M3 适配器与 E2E 零侵入性能门禁...'
            $e2eProj = Join-Path $repoRoot 'tests\PhantomWin.Tests.E2E\PhantomWin.Tests.E2E.csproj'
            if (-not (Test-Path $e2eProj)) {
                throw "M3 门禁尚未就绪：未找到 $e2eProj"
            }

            & dotnet test $e2eProj -c Release --no-build --filter '(Category=M3|Category=ZeroIntrusion|Category=Perf)&Category!=RequiresDefaultDesktop&Category!=MayAffectForeground'
            if ($LASTEXITCODE -ne 0) {
                throw "M3 E2E 门禁失败，退出码: $LASTEXITCODE"
            }
        }
        'V4' {
            $win32MsgProj = Join-Path $repoRoot 'tests\PhantomWin.Tests.Win32Msg\PhantomWin.Tests.Win32Msg.csproj'
            $chromiumProj = Join-Path $repoRoot 'tests\PhantomWin.Tests.Chromium\PhantomWin.Tests.Chromium.csproj'
            $e2eProj = Join-Path $repoRoot 'tests\PhantomWin.Tests.E2E\PhantomWin.Tests.E2E.csproj'
            foreach ($p in @($win32MsgProj, $chromiumProj, $e2eProj)) {
                if (-not (Test-Path $p)) { throw "V4 门禁缺少测试工程: $p" }
            }

            Write-Host '[Gate] 3/5 运行 PhantomWin.Tests.Win32Msg...'
            & dotnet test $win32MsgProj -c Release --no-build
            if ($LASTEXITCODE -ne 0) {
                throw "V4 Win32Msg 测试失败，退出码: $LASTEXITCODE"
            }

            Write-Host '[Gate] 4/5 运行 PhantomWin.Tests.Chromium（排除 MayAffectForeground）...'
            & dotnet test $chromiumProj -c Release --no-build --filter 'Category!=MayAffectForeground'
            if ($LASTEXITCODE -ne 0) {
                throw "V4 Chromium 测试失败，退出码: $LASTEXITCODE"
            }

            Write-Host '[Gate] 5/5 运行 V4 端到端与零侵入守卫测试...'
            & dotnet test $e2eProj -c Release --no-build --filter 'Category!=RequiresDefaultDesktop&FullyQualifiedName~V4'
            if ($LASTEXITCODE -ne 0) {
                throw "V4 E2E 门禁失败，退出码: $LASTEXITCODE"
            }
        }
        'All' {
            $win32MsgProj = Join-Path $repoRoot 'tests\PhantomWin.Tests.Win32Msg\PhantomWin.Tests.Win32Msg.csproj'
            $captureProj = Join-Path $repoRoot 'tests\PhantomWin.Tests.Capture\PhantomWin.Tests.Capture.csproj'
            $chromiumProj = Join-Path $repoRoot 'tests\PhantomWin.Tests.Chromium\PhantomWin.Tests.Chromium.csproj'
            $e2eProj = Join-Path $repoRoot 'tests\PhantomWin.Tests.E2E\PhantomWin.Tests.E2E.csproj'
            foreach ($p in @($win32MsgProj, $captureProj, $chromiumProj, $e2eProj)) {
                if (-not (Test-Path $p)) { throw "All 门禁缺少测试工程: $p" }
            }

            Write-Host '[Gate] 3/6 运行 PhantomWin.Tests.Win32Msg...'
            & dotnet test $win32MsgProj -c Release --no-build
            if ($LASTEXITCODE -ne 0) {
                throw "All Win32Msg 测试失败，退出码: $LASTEXITCODE"
            }

            Write-Host '[Gate] 4/6 运行 PhantomWin.Tests.Capture（排除 RequiresDefaultDesktop）...'
            & dotnet test $captureProj -c Release --no-build --filter 'Category!=RequiresDefaultDesktop'
            if ($LASTEXITCODE -ne 0) {
                throw "All Capture 测试失败，退出码: $LASTEXITCODE"
            }

            Write-Host '[Gate] 5/6 运行 PhantomWin.Tests.Chromium（排除 MayAffectForeground）...'
            & dotnet test $chromiumProj -c Release --no-build --filter 'Category!=MayAffectForeground'
            if ($LASTEXITCODE -ne 0) {
                throw "All Chromium 测试失败，退出码: $LASTEXITCODE"
            }

            Write-Host '[Gate] 6/6 运行全部非桌面 E2E 门禁（M1/M2/M3/V4）...'
            & dotnet test $e2eProj -c Release --no-build --filter 'Category!=RequiresDefaultDesktop'
            if ($LASTEXITCODE -ne 0) {
                throw "All E2E 门禁失败，退出码: $LASTEXITCODE"
            }
        }
    }

    Write-Host "[Gate] 里程碑 $Milestone 门禁全部通过！" -ForegroundColor Green
}
finally {
    Pop-Location
}
