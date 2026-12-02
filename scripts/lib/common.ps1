# PhantomWin 脚本公共基础设施（SSOT，兼容 Windows PowerShell 5.1 与 PowerShell 7+）

function Initialize-PhantomWinDotNetPath {
    $dotnetRoot = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet"
    if (Test-Path $dotnetRoot) {
        $env:DOTNET_ROOT = $dotnetRoot
        $entries = @($env:PATH -split ';' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
        $trimmedRoot = $dotnetRoot.TrimEnd('\')
        $filtered = @($entries | Where-Object { $_.TrimEnd('\') -ne $trimmedRoot })
        $env:PATH = (@($dotnetRoot) + $filtered) -join ';'
    }
    return $dotnetRoot
}

function Write-Utf8FileAtomic {
    param(
        [Parameter(Mandatory = $true)]
        [string]$TargetPath,

        [Parameter(Mandatory = $true)]
        [string]$Content,

        [bool]$KeepBackup = $false
    )

    $parentDir = Split-Path -Path $TargetPath -Parent
    if (-not [string]::IsNullOrWhiteSpace($parentDir)) {
        New-Item -ItemType Directory -Path $parentDir -Force | Out-Null
    }

    $tmpPath = "$TargetPath.$PID.$([Guid]::NewGuid().ToString('N').Substring(0, 8)).tmp"
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    $bytes = $utf8NoBom.GetBytes($Content)
    try {
        $fs = [System.IO.File]::Open($tmpPath, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
        try {
            $fs.Write($bytes, 0, $bytes.Length)
            $fs.Flush($true)
        } finally {
            $fs.Dispose()
        }

        if (Test-Path -LiteralPath $TargetPath) {
            # PowerShell 会将 $null 转为 "" 传给 .NET string 形参，必须使用 [NullString]::Value 传入真正的 null
            $bakPath = if ($KeepBackup) { "$TargetPath.bak" } else { [NullString]::Value }
            [System.IO.File]::Replace($tmpPath, $TargetPath, $bakPath, $true)
        } else {
            [System.IO.File]::Move($tmpPath, $TargetPath)
        }
    } catch {
        if (Test-Path -LiteralPath $tmpPath) {
            Remove-Item -Force -LiteralPath $tmpPath -ErrorAction SilentlyContinue
        }
        throw
    }
}

function Invoke-PhantomWinWorkerProbe {
    param(
        [Parameter(Mandatory = $true)]
        [string]$CandidateHostExe,

        [Parameter(Mandatory = $true)]
        [string]$ExpectedVersion,

        [int]$TimeoutMs = 15000
    )

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $CandidateHostExe
    $psi.Arguments = "--probe-worker"
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.WorkingDirectory = Split-Path -Path $CandidateHostExe -Parent
    [void]$psi.Environment.Remove("PHANTOMWIN_WORKER_PATH")
    $psi.Environment["PHANTOMWIN_STRICT_SIBLING_WORKER"] = "1"

    $proc = [System.Diagnostics.Process]::Start($psi)
    if ($null -eq $proc) {
        throw "Failed to launch candidate host probe: $CandidateHostExe"
    }
    try {
        $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
        $stderrTask = $proc.StandardError.ReadToEndAsync()
        if (-not $proc.WaitForExit($TimeoutMs)) {
            try {
                $proc.Kill($true)
            } catch {
                try { & taskkill.exe /PID $proc.Id /T /F 2>$null | Out-Null } catch {}
                try { $proc.Kill() } catch {}
            }
            try { [void]$proc.WaitForExit(3000) } catch {}
            throw "Candidate host --probe-worker timed out after ${TimeoutMs}ms."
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
        if ($probe.hostVersion -ne $ExpectedVersion -or $probe.workerVersion -ne $ExpectedVersion) {
            throw "Probe version mismatch: expected=$ExpectedVersion, host=$($probe.hostVersion), worker=$($probe.workerVersion)"
        }
        $expectedWorker = Join-Path (Split-Path -Path $CandidateHostExe -Parent) "PhantomWin.Worker.exe"
        if (-not [string]::Equals([System.IO.Path]::GetFullPath($probe.workerPath), [System.IO.Path]::GetFullPath($expectedWorker), [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "Probe loaded unexpected worker path: $($probe.workerPath) (expected: $expectedWorker)"
        }
        Write-Host "Activation probe OK: host/worker v$($probe.hostVersion), ipc v$($probe.ipcProtocolVersion), pid=$($probe.workerPid)"
        return $probe
    } finally {
        $proc.Dispose()
    }
}
