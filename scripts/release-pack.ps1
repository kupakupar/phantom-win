[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$Tag,
    [string]$Configuration = "Release",
    [string]$OutputDir = "",
    [string]$Repository = "kupakupar/phantom-win",
    [string]$KeyId = "",
    [switch]$SkipProbe
)

$ErrorActionPreference = "Stop"

$dotnetRoot = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet"
if (Test-Path $dotnetRoot) {
    $env:DOTNET_ROOT = $dotnetRoot
    $env:PATH = "$dotnetRoot;$env:PATH"
}

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot "dist\release-stage"
}

if ($Tag -notmatch '^v(?<ver>[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?)$') {
    throw "Invalid SemVer tag '$Tag'. Expected format like 'v1.0.0' or 'v1.2.0-rc.1'."
}
$version = $Matches['ver']
$channel = if ($version.Contains('-')) { "prerelease" } else { "stable" }

$pluginJsonPath = Join-Path $repoRoot "plugin\plugin.json"
$pluginJson = Get-Content -Path $pluginJsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
if ($pluginJson.version -ne $version) {
    throw "Tag version '$version' does not match plugin/plugin.json version '$($pluginJson.version)'."
}

$keysPath = Join-Path $repoRoot "plugin\release-keys.json"
if ([string]::IsNullOrWhiteSpace($KeyId)) {
    if (Test-Path $keysPath) {
        $keysDoc = Get-Content -Path $keysPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $KeyId = $keysDoc.activeKeyId
    } else {
        $KeyId = "release-2026"
    }
}

$commit = (& git -C $repoRoot rev-parse HEAD).Trim()
if ($LASTEXITCODE -ne 0 -or $commit -notmatch '^[0-9a-f]{40}$') {
    throw "Failed to resolve 40-char git commit SHA."
}
$shortSha = $commit.Substring(0, 8)
$infoVersion = "$version+$shortSha"

Write-Host "Packing PhantomWin release tag=$Tag version=$infoVersion channel=$channel keyId=$KeyId"

# 1. 发布与打包基础插件产物（复用 publish-plugin.ps1，确保产物布局完全一致）
$publishArgs = @{
    Configuration        = $Configuration
    Version              = $version
    InformationalVersion = $infoVersion
}
& (Join-Path $PSScriptRoot "publish-plugin.ps1") @publishArgs
if ($LASTEXITCODE -ne 0) {
    throw "publish-plugin.ps1 failed."
}

$distPluginDir = Join-Path $repoRoot "dist\plugin\phantom-win"
$distBinDir = Join-Path $distPluginDir "bin"
$distHostExe = Join-Path $distBinDir "PhantomWin.Host.exe"

# 2. 在打包前对候选二进制执行激活门禁探针（清空 PHANTOMWIN_WORKER_PATH、严格绑定同目录 Worker）
if (-not $SkipProbe) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $distHostExe
    $psi.Arguments = "--probe-worker"
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.WorkingDirectory = $distBinDir
    [void]$psi.Environment.Remove("PHANTOMWIN_WORKER_PATH")
    $psi.Environment["PHANTOMWIN_STRICT_SIBLING_WORKER"] = "1"

    $proc = [System.Diagnostics.Process]::Start($psi)
    try {
        $outTask = $proc.StandardOutput.ReadToEndAsync()
        $errTask = $proc.StandardError.ReadToEndAsync()
        if (-not $proc.WaitForExit(15000)) {
            try { $proc.Kill($true) } catch {}
            throw "Release candidate --probe-worker timed out."
        }
        $stdout = $outTask.GetAwaiter().GetResult().Trim()
        $stderr = $errTask.GetAwaiter().GetResult().Trim()
        if ($proc.ExitCode -ne 0) {
            throw "Release candidate --probe-worker failed (exit=$($proc.ExitCode)): $stderr"
        }
        $probe = $stdout | ConvertFrom-Json
        if (-not $probe.ok -or $probe.hostVersion -ne $infoVersion -or $probe.workerVersion -ne $infoVersion) {
            throw "Release candidate probe identity mismatch: $stdout"
        }
        Write-Host "Release candidate activation probe PASSED: v$($probe.hostVersion), ipc=$($probe.ipcProtocolVersion)"
    } finally {
        $proc.Dispose()
    }
}

# 3. 构造干净无本机路径的发布暂存目录（移除本机 mcp_config.json，改由更新器/安装脚本按目标机器生成）
if (Test-Path $OutputDir) {
    Remove-Item -Recurse -Force $OutputDir
}
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

$payloadRoot = Join-Path $OutputDir "_payload"
New-Item -ItemType Directory -Path $payloadRoot -Force | Out-Null
Copy-Item -Recurse -Force (Join-Path $distPluginDir "*") $payloadRoot
$localMcpCfg = Join-Path $payloadRoot "mcp_config.json"
if (Test-Path $localMcpCfg) {
    Remove-Item -Force $localMcpCfg
}

# 4. 生成逐文件 SHA-256 索引 files.sha256.json 与无 ZipSlip 的 zip 包
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$zipName = "phantom-win-$version-win-x64-fdd.zip"
$zipPath = Join-Path $OutputDir $zipName
$fileEntries = New-Object System.Collections.ArrayList

$allFiles = Get-ChildItem -Path $payloadRoot -File -Recurse | Sort-Object FullName
$zipStream = [System.IO.File]::Open($zipPath, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
try {
    $archive = New-Object System.IO.Compression.ZipArchive($zipStream, [System.IO.Compression.ZipArchiveMode]::Create, $false)
    try {
        foreach ($f in $allFiles) {
            $rel = [System.IO.Path]::GetRelativePath($payloadRoot, $f.FullName).Replace('\', '/')
            if ($rel.StartsWith("/") -or $rel.Contains("..")) {
                throw "Invalid relative path in payload: $rel"
            }
            $hash = (Get-FileHash -Path $f.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            [void]$fileEntries.Add([ordered]@{
                path   = $rel
                bytes  = [long]$f.Length
                sha256 = $hash
            })
            [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $f.FullName, $rel, [System.IO.Compression.CompressionLevel]::Optimal)
        }
    } finally {
        $archive.Dispose()
    }
} finally {
    $zipStream.Dispose()
}

Remove-Item -Recurse -Force $payloadRoot

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

$fileIndexName = "files.sha256.json"
$fileIndexPath = Join-Path $OutputDir $fileIndexName
$fileIndexDoc = [ordered]@{
    schemaVersion = 1
    version       = $version
    tag           = $Tag
    files         = @($fileEntries)
}
[System.IO.File]::WriteAllText($fileIndexPath, ($fileIndexDoc | ConvertTo-Json -Depth 6), $utf8NoBom)

$zipBytes = (Get-Item $zipPath).Length
$zipSha256 = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$fileIndexSha256 = (Get-FileHash -Path $fileIndexPath -Algorithm SHA256).Hash.ToLowerInvariant()

$manifestPath = Join-Path $OutputDir "manifest.json"
$manifestDoc = [ordered]@{
    schemaVersion        = 1
    repository           = $Repository
    channel              = $channel
    version              = $version
    informationalVersion = $infoVersion
    tag                  = $Tag
    commit               = $commit
    minUpdaterVersion    = "1.0.0"
    ipcProtocol          = 1
    keyId                = $KeyId
    builtAtUtc           = [DateTimeOffset]::UtcNow.ToString("O")
    assets               = @(
        [ordered]@{
            rid             = "win-x64"
            deployment      = "framework-dependent"
            runtimeMajor    = 10
            file            = $zipName
            bytes           = [long]$zipBytes
            sha256          = $zipSha256
            fileIndex       = $fileIndexName
            fileIndexSha256 = $fileIndexSha256
        }
    )
}
[System.IO.File]::WriteAllText($manifestPath, ($manifestDoc | ConvertTo-Json -Depth 8), $utf8NoBom)

$manifestSha256 = (Get-FileHash -Path $manifestPath -Algorithm SHA256).Hash.ToLowerInvariant()
$sumsContent = @(
    "$zipSha256  $zipName"
    "$fileIndexSha256  $fileIndexName"
    "$manifestSha256  manifest.json"
) -join "`n"
[System.IO.File]::WriteAllText((Join-Path $OutputDir "SHA256SUMS.txt"), ($sumsContent + "`n"), $utf8NoBom)

Write-Host "Release stage ready in: $OutputDir"
Write-Host "  ZIP:      $zipName ($zipBytes bytes, sha256=$zipSha256)"
Write-Host "  Index:    $fileIndexName ($($fileEntries.Count) files)"
Write-Host "  Manifest: manifest.json (sha256=$manifestSha256)"
