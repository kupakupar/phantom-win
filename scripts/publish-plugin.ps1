[CmdletBinding()]
param(
    [switch]$Install,
    [string]$Configuration = "Release",
    [string]$Version = "",
    [string]$InformationalVersion = "",
    [switch]$SkipProbe
)

$ErrorActionPreference = "Stop"

$dotnetRoot = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet"
if (Test-Path $dotnetRoot) {
    $env:DOTNET_ROOT = $dotnetRoot
    $env:PATH = "$dotnetRoot;$env:PATH"
}

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$pluginManifestPath = Join-Path $repoRoot "plugin\plugin.json"
$pluginManifest = Get-Content -Path $pluginManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json

$resolvedVersion = if (-not [string]::IsNullOrWhiteSpace($Version)) {
    $Version.Trim()
} elseif (-not [string]::IsNullOrWhiteSpace($pluginManifest.version)) {
    $pluginManifest.version.Trim()
} else {
    "1.0.0"
}

$resolvedInfoVersion = if (-not [string]::IsNullOrWhiteSpace($InformationalVersion)) {
    $InformationalVersion.Trim()
} else {
    $resolvedVersion
}

$distPluginDir = Join-Path $repoRoot "dist\plugin\phantom-win"
$distBinDir = Join-Path $distPluginDir "bin"

Write-Host "Publishing PhantomWin plugin v$resolvedInfoVersion to: $distPluginDir"

if (Test-Path $distPluginDir) {
    Remove-Item -Recurse -Force $distPluginDir
}
New-Item -ItemType Directory -Path $distBinDir -Force | Out-Null

# 先发布 Worker，再发布 Host 到同一 bin 目录（非裁剪、非 AOT、win-x64，统一版本号）
dotnet publish (Join-Path $repoRoot "src\PhantomWin.Worker\PhantomWin.Worker.csproj") `
    -c $Configuration -r win-x64 --self-contained false `
    -p:PublishTrimmed=false -p:PublishAot=false `
    "-p:Version=$resolvedVersion" "-p:InformationalVersion=$resolvedInfoVersion" `
    -o $distBinDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish PhantomWin.Worker failed with exit code $LASTEXITCODE."
}

dotnet publish (Join-Path $repoRoot "src\PhantomWin.Host\PhantomWin.Host.csproj") `
    -c $Configuration -r win-x64 --self-contained false `
    -p:PublishTrimmed=false -p:PublishAot=false `
    "-p:Version=$resolvedVersion" "-p:InformationalVersion=$resolvedInfoVersion" `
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

# 复制清单、公钥、头像资源、规则与技能文件
Copy-Item $pluginManifestPath (Join-Path $distPluginDir "plugin.json") -Force
$releaseKeysSrc = Join-Path $repoRoot "plugin\release-keys.json"
if (Test-Path $releaseKeysSrc) {
    Copy-Item $releaseKeysSrc (Join-Path $distPluginDir "release-keys.json") -Force
}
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

function Write-Utf8FileAtomic([string]$targetPath, [string]$content, [bool]$keepBackup = $false) {
    $parentDir = Split-Path -Path $targetPath -Parent
    if (-not [string]::IsNullOrWhiteSpace($parentDir)) {
        New-Item -ItemType Directory -Path $parentDir -Force | Out-Null
    }

    $tmpPath = "$targetPath.$PID.$([Guid]::NewGuid().ToString('N').Substring(0, 8)).tmp"
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    $bytes = $utf8NoBom.GetBytes($content)
    try {
        $fs = [System.IO.File]::Open($tmpPath, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
        try {
            $fs.Write($bytes, 0, $bytes.Length)
            $fs.Flush($true)
        } finally {
            $fs.Dispose()
        }

        if ($keepBackup -and (Test-Path $targetPath)) {
            $bakPath = "$targetPath.bak"
            [System.IO.File]::Replace($tmpPath, $targetPath, $bakPath, $true)
        } else {
            [System.IO.File]::Move($tmpPath, $targetPath, $true)
        }
    } catch {
        if (Test-Path $tmpPath) {
            Remove-Item -Force $tmpPath -ErrorAction SilentlyContinue
        }
        throw
    }
}

function Write-PluginMcpConfigAtomic([string]$targetDir, [string]$resolvedHostExe, [string]$dotnetRootPath, [bool]$keepBackup = $false) {
    $configPath = Join-Path $targetDir "mcp_config.json"
    $rootMap = [ordered]@{}
    $serversMap = [ordered]@{}
    $existingServerMap = [ordered]@{}
    $existingEnvMap = [ordered]@{}

    if (Test-Path $configPath) {
        try {
            $rawExisting = Get-Content -Path $configPath -Raw -Encoding UTF8
            $parsed = $rawExisting | ConvertFrom-Json -AsHashtable
            if ($parsed -is [System.Collections.IDictionary]) {
                foreach ($k in $parsed.Keys) {
                    $rootMap[$k] = $parsed[$k]
                }
                if ($parsed.ContainsKey("mcpServers") -and $parsed["mcpServers"] -is [System.Collections.IDictionary]) {
                    foreach ($sk in $parsed["mcpServers"].Keys) {
                        $serversMap[$sk] = $parsed["mcpServers"][$sk]
                    }
                    if ($serversMap.Contains("phantom-win") -and $serversMap["phantom-win"] -is [System.Collections.IDictionary]) {
                        foreach ($pk in $serversMap["phantom-win"].Keys) {
                            $existingServerMap[$pk] = $serversMap["phantom-win"][$pk]
                        }
                        if ($existingServerMap.Contains("env") -and $existingServerMap["env"] -is [System.Collections.IDictionary]) {
                            foreach ($ek in $existingServerMap["env"].Keys) {
                                $existingEnvMap[$ek] = $existingServerMap["env"][$ek]
                            }
                        }
                    }
                }
            }
        } catch {
            throw "Refusing to overwrite malformed existing mcp_config.json at '$configPath': $($_.Exception.Message)"
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($dotnetRootPath) -and (Test-Path $dotnetRootPath)) {
        $existingEnvMap["DOTNET_ROOT"] = $dotnetRootPath
    }
    $existingEnvMap["PHANTOMWIN_STRICT_SIBLING_WORKER"] = "1"

    $existingServerMap["command"] = $resolvedHostExe
    if (-not $existingServerMap.Contains("args")) {
        $existingServerMap["args"] = @()
    }
    $existingServerMap["env"] = $existingEnvMap

    $serversMap["phantom-win"] = $existingServerMap
    $rootMap["mcpServers"] = $serversMap

    $json = $rootMap | ConvertTo-Json -Depth 10
    Write-Utf8FileAtomic -targetPath $configPath -content $json -keepBackup $keepBackup
}

function Invoke-CandidateWorkerProbe([string]$candidateHostExe, [string]$expectedVersion) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $candidateHostExe
    $psi.Arguments = "--probe-worker"
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.WorkingDirectory = Split-Path -Path $candidateHostExe -Parent
    [void]$psi.Environment.Remove("PHANTOMWIN_WORKER_PATH")
    $psi.Environment["PHANTOMWIN_STRICT_SIBLING_WORKER"] = "1"

    $proc = [System.Diagnostics.Process]::Start($psi)
    if ($null -eq $proc) {
        throw "Failed to launch candidate host probe: $candidateHostExe"
    }
    try {
        $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
        $stderrTask = $proc.StandardError.ReadToEndAsync()
        if (-not $proc.WaitForExit(12000)) {
            try { $proc.Kill($true) } catch {}
            throw "Candidate host --probe-worker timed out after 12s."
        }
        $stdout = $stdoutTask.GetAwaiter().GetResult().Trim()
        $stderr = $stderrTask.GetAwaiter().GetResult().Trim()
        if ($proc.ExitCode -ne 0) {
            throw "Candidate host --probe-worker failed (exit=$($proc.ExitCode)): $stderr"
        }
        $probe = $stdout | ConvertFrom-Json
        if (-not $probe.ok) {
            throw "Candidate host probe returned ok=false: $stdout"
        }
        if ($probe.hostVersion -ne $expectedVersion -or $probe.workerVersion -ne $expectedVersion) {
            throw "Probe version mismatch: expected=$expectedVersion, host=$($probe.hostVersion), worker=$($probe.workerVersion)"
        }
        $expectedWorker = Join-Path (Split-Path -Path $candidateHostExe -Parent) "PhantomWin.Worker.exe"
        if (-not [string]::Equals([System.IO.Path]::GetFullPath($probe.workerPath), [System.IO.Path]::GetFullPath($expectedWorker), [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "Probe loaded unexpected worker path: $($probe.workerPath) (expected: $expectedWorker)"
        }
        Write-Host "Activation probe OK: host/worker v$($probe.hostVersion), ipc v$($probe.ipcProtocolVersion), pid=$($probe.workerPid)"
    } finally {
        $proc.Dispose()
    }
}

Write-PluginMcpConfigAtomic -targetDir $distPluginDir -resolvedHostExe $hostExePath -dotnetRootPath $dotnetRoot -keepBackup $false

if ($Install) {
    $userPluginDir = Join-Path $env:USERPROFILE ".gemini\config\plugins\phantom-win"
    New-Item -ItemType Directory -Path $userPluginDir -Force | Out-Null

    # 记录切换前的活动二进制目录，用于失败保护与保留至少一个可回滚版本
    $previousBinDir = $null
    $existingConfigPath = Join-Path $userPluginDir "mcp_config.json"
    if (Test-Path $existingConfigPath) {
        try {
            $oldCfg = Get-Content -Path $existingConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
            $oldCmd = $oldCfg.mcpServers.'phantom-win'.command
            if (-not [string]::IsNullOrWhiteSpace($oldCmd)) {
                $previousBinDir = Split-Path -Path $oldCmd -Parent
            }
        } catch {}
    }

    # 始终先部署至全新的不可变版本化目录，绝不原地递归删除可能正被旧 Host 锁定的 bin 目录
    $hostHash = (Get-FileHash -Path $hostExePath -Algorithm SHA256).Hash.ToLowerInvariant()
    $workerHash = (Get-FileHash -Path $workerExePath -Algorithm SHA256).Hash.ToLowerInvariant()
    $sha8 = $hostHash.Substring(0, 8)
    $safeVer = ($resolvedVersion -replace '[^0-9A-Za-z._-]', '_')
    $stamp = Get-Date -Format "yyyyMMddHHmmss"
    $stagingBinDir = Join-Path $userPluginDir ".staging-bin-$safeVer-$stamp-$sha8"
    $targetBinDir = Join-Path $userPluginDir "bin-$safeVer-$stamp-$sha8"

    if (Test-Path $stagingBinDir) {
        Remove-Item -Recurse -Force $stagingBinDir
    }
    New-Item -ItemType Directory -Path $stagingBinDir -Force | Out-Null
    try {
        Copy-Item -Recurse -Force (Join-Path $distBinDir "*") $stagingBinDir

        $stagedHostExe = Join-Path $stagingBinDir "PhantomWin.Host.exe"
        $stagedWorkerExe = Join-Path $stagingBinDir "PhantomWin.Worker.exe"
        if ((Get-FileHash -Path $stagedHostExe -Algorithm SHA256).Hash.ToLowerInvariant() -ne $hostHash) {
            throw "Staged PhantomWin.Host.exe SHA-256 verification failed."
        }
        if ((Get-FileHash -Path $stagedWorkerExe -Algorithm SHA256).Hash.ToLowerInvariant() -ne $workerHash) {
            throw "Staged PhantomWin.Worker.exe SHA-256 verification failed."
        }

        [System.IO.Directory]::Move($stagingBinDir, $targetBinDir)
    } catch {
        if (Test-Path $stagingBinDir) {
            Remove-Item -Recurse -Force $stagingBinDir -ErrorAction SilentlyContinue
        }
        throw
    }

    $installedHostExe = Join-Path $targetBinDir "PhantomWin.Host.exe"
    if (-not $SkipProbe) {
        try {
            Invoke-CandidateWorkerProbe -candidateHostExe $installedHostExe -expectedVersion $resolvedInfoVersion
        } catch {
            Remove-Item -Recurse -Force $targetBinDir -ErrorAction SilentlyContinue
            throw
        }
    }

    # 同步清单、公钥、头像、规则与技能（同样避免非原子截断）
    New-Item -ItemType Directory -Path (Join-Path $userPluginDir "rules") -Force | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $userPluginDir "skills\phantom-win") -Force | Out-Null
    Write-Utf8FileAtomic -targetPath (Join-Path $userPluginDir "plugin.json") -content (Get-Content -Path (Join-Path $distPluginDir "plugin.json") -Raw -Encoding UTF8)
    if (Test-Path (Join-Path $distPluginDir "release-keys.json")) {
        Write-Utf8FileAtomic -targetPath (Join-Path $userPluginDir "release-keys.json") -content (Get-Content -Path (Join-Path $distPluginDir "release-keys.json") -Raw -Encoding UTF8)
    }
    $distAssetsDirInstall = Join-Path $distPluginDir "assets"
    if (Test-Path $distAssetsDirInstall) {
        $userAssetsDir = Join-Path $userPluginDir "assets"
        New-Item -ItemType Directory -Path $userAssetsDir -Force | Out-Null
        Copy-Item -Recurse -Force (Join-Path $distAssetsDirInstall "*") $userAssetsDir
    }
    Write-Utf8FileAtomic -targetPath (Join-Path $userPluginDir "rules\AGENTS.md") -content (Get-Content -Path (Join-Path $distPluginDir "rules\AGENTS.md") -Raw -Encoding UTF8)
    Write-Utf8FileAtomic -targetPath (Join-Path $userPluginDir "skills\phantom-win\SKILL.md") -content (Get-Content -Path (Join-Path $distPluginDir "skills\phantom-win\SKILL.md") -Raw -Encoding UTF8)

    # 原子切换 mcp_config.json（保留其他服务与用户自定义 env，生成 .bak 备份）
    Write-PluginMcpConfigAtomic -targetDir $userPluginDir -resolvedHostExe $installedHostExe -dotnetRootPath $dotnetRoot -keepBackup $true

    # 仅在切换成功后，独立清理更早且未被进程占用的历史 bin-* 目录（始终保留当前 + 上一个活动版本）
    $keepSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    [void]$keepSet.Add([System.IO.Path]::GetFullPath($targetBinDir))
    if (-not [string]::IsNullOrWhiteSpace($previousBinDir) -and (Test-Path $previousBinDir)) {
        [void]$keepSet.Add([System.IO.Path]::GetFullPath($previousBinDir))
    }

    Get-ChildItem -Path $userPluginDir -Directory -Filter "bin-*" -ErrorAction SilentlyContinue | ForEach-Object {
        $full = [System.IO.Path]::GetFullPath($_.FullName)
        if (-not $keepSet.Contains($full)) {
            try { Remove-Item -Recurse -Force $full -ErrorAction Stop } catch {}
        }
    }

    Write-Host "Installed PhantomWin plugin v$resolvedInfoVersion to: $userPluginDir (host: $installedHostExe)"
}

Write-Host "Plugin packaging complete."
