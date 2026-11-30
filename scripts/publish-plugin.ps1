[CmdletBinding()]
param(
    [switch]$Install,
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"

$dotnetRoot = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet"
if (Test-Path $dotnetRoot) {
    $env:DOTNET_ROOT = $dotnetRoot
    $env:PATH = "$dotnetRoot;$env:PATH"
}

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$distPluginDir = Join-Path $repoRoot "dist\plugin\phantom-win"
$distBinDir = Join-Path $distPluginDir "bin"

Write-Host "Publishing PhantomWin plugin to: $distPluginDir"

if (Test-Path $distPluginDir) {
    Remove-Item -Recurse -Force $distPluginDir
}
New-Item -ItemType Directory -Path $distBinDir -Force | Out-Null

# 先发布 Worker，再发布 Host 到同一 bin 目录（非裁剪、非 AOT、win-x64）
dotnet publish (Join-Path $repoRoot "src\PhantomWin.Worker\PhantomWin.Worker.csproj") `
    -c $Configuration -r win-x64 --self-contained false `
    -p:PublishTrimmed=false -p:PublishAot=false `
    -o $distBinDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish PhantomWin.Worker failed with exit code $LASTEXITCODE."
}

dotnet publish (Join-Path $repoRoot "src\PhantomWin.Host\PhantomWin.Host.csproj") `
    -c $Configuration -r win-x64 --self-contained false `
    -p:PublishTrimmed=false -p:PublishAot=false `
    -o $distBinDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish PhantomWin.Host failed with exit code $LASTEXITCODE."
}

$capSrc = Join-Path $repoRoot "src\PhantomWin.Guard\capabilities.json"
if (Test-Path $capSrc) {
    Copy-Item $capSrc (Join-Path $distBinDir "capabilities.json") -Force
}

$hostExePath = Join-Path $distBinDir "PhantomWin.Host.exe"
if (-not (Test-Path $hostExePath)) {
    throw "Missing published host executable: $hostExePath"
}

$workerExePath = Join-Path $distBinDir "PhantomWin.Worker.exe"
if (-not (Test-Path $workerExePath)) {
    throw "Missing published worker executable: $workerExePath"
}

# 复制清单、头像资源、规则与技能文件
Copy-Item (Join-Path $repoRoot "plugin\plugin.json") (Join-Path $distPluginDir "plugin.json") -Force
$assetsSrcDir = Join-Path $repoRoot "plugin\assets"
if (Test-Path $assetsSrcDir) {
    $distAssetsDir = Join-Path $distPluginDir "assets"
    New-Item -ItemType Directory -Path $distAssetsDir -Force | Out-Null
    Copy-Item -Recurse -Force (Join-Path $assetsSrcDir "*") $distAssetsDir
}
New-Item -ItemType Directory -Path (Join-Path $distPluginDir "rules") -Force | Out-Null
Copy-Item (Join-Path $repoRoot "plugin\rules\AGENTS.md") (Join-Path $distPluginDir "rules\AGENTS.md") -Force
New-Item -ItemType Directory -Path (Join-Path $distPluginDir "skills\phantom-win") -Force | Out-Null
Copy-Item (Join-Path $repoRoot "plugin\skills\phantom-win\SKILL.md") (Join-Path $distPluginDir "skills\phantom-win\SKILL.md") -Force

function Write-PluginMcpConfig([string]$targetDir, [string]$resolvedHostExe, [string]$dotnetRootPath) {
    $serverObj = [ordered]@{
        command = $resolvedHostExe
        args = @()
    }
    if (-not [string]::IsNullOrWhiteSpace($dotnetRootPath) -and (Test-Path $dotnetRootPath)) {
        $serverObj["env"] = [ordered]@{
            DOTNET_ROOT = $dotnetRootPath
        }
    }

    $configObj = [ordered]@{
        mcpServers = [ordered]@{
            "phantom-win" = $serverObj
        }
    }
    $json = $configObj | ConvertTo-Json -Depth 6
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText((Join-Path $targetDir "mcp_config.json"), $json, $utf8NoBom)
}

Write-PluginMcpConfig $distPluginDir $hostExePath $dotnetRoot

if ($Install) {
    $userPluginDir = Join-Path $env:USERPROFILE ".gemini\config\plugins\phantom-win"
    New-Item -ItemType Directory -Path $userPluginDir -Force | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $userPluginDir "rules") -Force | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $userPluginDir "skills\phantom-win") -Force | Out-Null

    Copy-Item (Join-Path $distPluginDir "plugin.json") (Join-Path $userPluginDir "plugin.json") -Force
    $distAssetsDirInstall = Join-Path $distPluginDir "assets"
    if (Test-Path $distAssetsDirInstall) {
        $userAssetsDir = Join-Path $userPluginDir "assets"
        New-Item -ItemType Directory -Path $userAssetsDir -Force | Out-Null
        Copy-Item -Recurse -Force (Join-Path $distAssetsDirInstall "*") $userAssetsDir
    }
    Copy-Item (Join-Path $distPluginDir "rules\AGENTS.md") (Join-Path $userPluginDir "rules\AGENTS.md") -Force
    Copy-Item (Join-Path $distPluginDir "skills\phantom-win\SKILL.md") (Join-Path $userPluginDir "skills\phantom-win\SKILL.md") -Force

    # 优先覆盖标准 bin 目录；若旧版 PhantomWin.Host.exe 正在运行锁定文件，则原子切至版本化 bin 目录，永不半删破坏既有文件
    $targetBinDir = Join-Path $userPluginDir "bin"
    $useVersionedBin = $false
    if (Test-Path $targetBinDir) {
        try {
            Remove-Item -Recurse -Force $targetBinDir -ErrorAction Stop
        } catch {
            $useVersionedBin = $true
        }
    }

    if ($useVersionedBin) {
        $stamp = Get-Date -Format "yyyyMMddHHmmss"
        $targetBinDir = Join-Path $userPluginDir "bin-$stamp"
        Write-Host "Default bin directory is locked by a running host; deploying side-by-side to: $targetBinDir"
    }

    New-Item -ItemType Directory -Path $targetBinDir -Force | Out-Null
    Copy-Item -Recurse -Force (Join-Path $distBinDir "*") $targetBinDir

    # 尝试清理此前遗留且不再被占用的旧版本化 bin-* 目录
    Get-ChildItem -Path $userPluginDir -Directory -Filter "bin-*" -ErrorAction SilentlyContinue | Where-Object {
        $_.FullName -ne $targetBinDir
    } | ForEach-Object {
        try { Remove-Item -Recurse -Force $_.FullName -ErrorAction Stop } catch {}
    }

    $installedHostExe = Join-Path $targetBinDir "PhantomWin.Host.exe"
    Write-PluginMcpConfig $userPluginDir $installedHostExe $dotnetRoot
    Write-Host "Installed PhantomWin plugin to: $userPluginDir (host: $installedHostExe)"
}

Write-Host "Plugin packaging complete."
