[CmdletBinding()]
param()

$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$logDir = Join-Path $repoRoot "artifacts\gates"
New-Item -ItemType Directory -Path $logDir -Force | Out-Null
$logPath = Join-Path $logDir "m1-interactive.log"

$sessionInfo = [System.Diagnostics.Process]::GetCurrentProcess().SessionId
Write-Host "Running PhantomWin M1 gate on Session=$sessionInfo..."
Write-Host "Log will be saved to: $logPath"

& powershell -ExecutionPolicy Bypass -File (Join-Path $repoRoot "scripts\gate.ps1") -Milestone M1 2>&1 | Tee-Object -FilePath $logPath
if ($LASTEXITCODE -ne 0) {
    throw "M1 interactive gate failed with exit code $LASTEXITCODE."
}

Write-Host "M1 interactive gate succeeded."
