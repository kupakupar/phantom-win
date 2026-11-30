[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$dotnetRoot = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet'
if (Test-Path $dotnetRoot) {
    $env:DOTNET_ROOT = $dotnetRoot
    $entries = @($env:PATH -split ';' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    $filtered = @($entries | Where-Object { $_.TrimEnd('\') -ne $dotnetRoot.TrimEnd('\') })
    $env:PATH = (@($dotnetRoot) + $filtered) -join ';'
}

$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    Write-Host '================================================================' -ForegroundColor Cyan
    Write-Host ' PhantomWin M0 本机交互桌面全矩阵一键实测与门禁验证' -ForegroundColor Cyan
    Write-Host ' 提示：接下来约 25-35 秒测试期间，请勿移动鼠标或按键盘！' -ForegroundColor Yellow
    Write-Host '================================================================' -ForegroundColor Cyan
    Start-Sleep -Seconds 3

    & dotnet build 'PhantomWin.sln' -c Release -warnaserror
    if ($LASTEXITCODE -ne 0) {
        throw "构建失败，退出码: $LASTEXITCODE"
    }

    & dotnet run --project 'tools\PhantomWin.Probe\PhantomWin.Probe.csproj' -c Release --no-build -- matrix --out 'artifacts\probes'
    if ($LASTEXITCODE -ne 0) {
        throw "Probe matrix 执行失败，退出码: $LASTEXITCODE"
    }

    & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'gate.ps1') -Milestone M0
    if ($LASTEXITCODE -ne 0) {
        throw "M0 门禁脚本未通过，退出码: $LASTEXITCODE"
    }

    Write-Host ''
    Write-Host '[完成] M0 交互桌面实测与门禁已全部通过！请回到对话告诉我已完成。' -ForegroundColor Green
}
finally {
    Pop-Location
}
