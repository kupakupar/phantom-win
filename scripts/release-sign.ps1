[CmdletBinding(DefaultParameterSetName = "Verify")]
param(
    [Parameter(ParameterSetName = "GenerateKey", Mandatory = $true)]
    [switch]$GenerateKey,

    [Parameter(ParameterSetName = "Sign", Mandatory = $true)]
    [switch]$Sign,

    [Parameter(ParameterSetName = "Verify", Mandatory = $true)]
    [switch]$Verify,

    [string]$KeyId = "release-2026",
    [string]$PrivateKeyPath = "",
    [string]$KeysPath = "",
    [string]$ManifestPath = "",
    [string]$SignaturePath = "",
    [switch]$Force
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "lib\common.ps1")

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
if ([string]::IsNullOrWhiteSpace($KeysPath)) {
    $KeysPath = Join-Path $repoRoot "plugin\release-keys.json"
}
if ([string]::IsNullOrWhiteSpace($PrivateKeyPath)) {
    $PrivateKeyPath = Join-Path $env:USERPROFILE ".phantom-win-keys\$KeyId.key.pem"
}

function ConvertTo-Base64Url([byte[]]$bytes) {
    $b64 = [Convert]::ToBase64String($bytes)
    return $b64.TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

function ConvertFrom-Base64Url([string]$value) {
    $s = $value.Replace('-', '+').Replace('_', '/')
    switch ($s.Length % 4) {
        2 { $s += "==" }
        3 { $s += "=" }
        0 { }
        default { throw "Invalid Base64Url length." }
    }
    return [Convert]::FromBase64String($s)
}

function Get-Sha256Hex([byte[]]$bytes) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $hash = $sha.ComputeHash($bytes)
        return ([BitConverter]::ToString($hash)).Replace('-', '').ToLowerInvariant()
    } finally {
        $sha.Dispose()
    }
}

function Assert-PathOutsideRepo([string]$candidatePath, [string]$repoDir) {
    $fullCandidate = [System.IO.Path]::GetFullPath($candidatePath)
    $fullRepo = [System.IO.Path]::GetFullPath($repoDir).TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
    if ($fullCandidate.StartsWith($fullRepo, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to store release signing private key inside the Git repository: $fullCandidate"
    }
}

function New-EcdsaFromJwk($jwk) {
    if ($jwk.kty -ne "EC" -or $jwk.crv -ne "P-256") {
        throw "Unsupported JWK key type: kty=$($jwk.kty), crv=$($jwk.crv)"
    }
    $xBytes = ConvertFrom-Base64Url $jwk.x
    $yBytes = ConvertFrom-Base64Url $jwk.y
    if ($xBytes.Length -ne 32 -or $yBytes.Length -ne 32) {
        throw "Invalid P-256 public coordinate lengths (x=$($xBytes.Length), y=$($yBytes.Length))."
    }

    $ecParams = New-Object System.Security.Cryptography.ECParameters
    $ecParams.Curve = [System.Security.Cryptography.ECCurve+NamedCurves]::nistP256
    $point = New-Object System.Security.Cryptography.ECPoint
    $point.X = $xBytes
    $point.Y = $yBytes
    $ecParams.Q = $point
    return [System.Security.Cryptography.ECDsa]::Create($ecParams)
}

function Invoke-VerifySignature([string]$manifestFile, [string]$sigFile, [string]$keysFile) {
    if (-not (Test-Path $manifestFile)) { throw "Manifest not found: $manifestFile" }
    if (-not (Test-Path $sigFile)) { throw "Signature file not found: $sigFile" }
    if (-not (Test-Path $keysFile)) { throw "Release public keys file not found: $keysFile" }

    $manifestBytes = [System.IO.File]::ReadAllBytes($manifestFile)
    $manifestSha = Get-Sha256Hex $manifestBytes
    $manifestObj = [System.Text.Encoding]::UTF8.GetString($manifestBytes) | ConvertFrom-Json
    $sigObj = Get-Content -Path $sigFile -Raw -Encoding UTF8 | ConvertFrom-Json
    $keysObj = Get-Content -Path $keysFile -Raw -Encoding UTF8 | ConvertFrom-Json

    if ($sigObj.algorithm -ne "ES256-P1363") {
        throw "Unsupported signature algorithm: $($sigObj.algorithm)"
    }
    if ($sigObj.manifestSha256 -ne $manifestSha) {
        throw "Manifest SHA-256 mismatch (sig=$($sigObj.manifestSha256), actual=$manifestSha)."
    }
    if (-not [string]::IsNullOrWhiteSpace($manifestObj.keyId) -and $manifestObj.keyId -ne $sigObj.keyId) {
        throw "Manifest keyId '$($manifestObj.keyId)' does not match signature keyId '$($sigObj.keyId)'."
    }

    $matchedKey = $null
    foreach ($k in $keysObj.keys) {
        if ($k.keyId -eq $sigObj.keyId -and $k.status -ne "revoked") {
            $matchedKey = $k
            break
        }
    }
    if ($null -eq $matchedKey) {
        throw "Pinned public key not found or revoked for keyId '$($sigObj.keyId)' in '$keysFile'."
    }

    $sigBytes = [Convert]::FromBase64String($sigObj.signatureBase64)
    $ecdsa = New-EcdsaFromJwk $matchedKey.jwk
    try {
        $valid = $ecdsa.VerifyData($manifestBytes, $sigBytes, [System.Security.Cryptography.HashAlgorithmName]::SHA256)
        if (-not $valid) {
            throw "ECDSA P-256 signature verification FAILED for keyId '$($sigObj.keyId)'."
        }
    } finally {
        $ecdsa.Dispose()
    }

    Write-Host "Signature VERIFIED OK: keyId=$($sigObj.keyId), manifestSha256=$manifestSha, version=$($manifestObj.version)"
}

if ($GenerateKey) {
    Assert-PathOutsideRepo -candidatePath $PrivateKeyPath -repoDir $repoRoot

    if ((Test-Path $PrivateKeyPath) -and (-not $Force)) {
        throw "Private key already exists at '$PrivateKeyPath'. Pass -Force to overwrite."
    }

    $ecdsa = [System.Security.Cryptography.ECDsa]::Create([System.Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    try {
        $pubParams = $ecdsa.ExportParameters($false)
        $privPem = $ecdsa.ExportPkcs8PrivateKeyPem()
        $pubPem = $ecdsa.ExportSubjectPublicKeyInfoPem()

        Write-Utf8FileAtomic -TargetPath $PrivateKeyPath -Content $privPem

        # 尽量收紧私钥文件 NTFS 权限仅限当前用户
        try {
            $currentUser = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
            & icacls.exe $PrivateKeyPath /inheritance:r /grant:r "${currentUser}:(R,W)" | Out-Null
            if ($LASTEXITCODE -ne 0) {
                Write-Warning "icacls exited with code $LASTEXITCODE while tightening ACLs on '$PrivateKeyPath'. Please verify file permissions manually."
            }
        } catch {
            Write-Warning "Failed to tighten NTFS ACLs on '$PrivateKeyPath': $($_.Exception.Message)"
        }

        $keysList = New-Object System.Collections.ArrayList
        if (Test-Path $KeysPath) {
            $existingDoc = Get-Content -Path $KeysPath -Raw -Encoding UTF8 | ConvertFrom-Json
            foreach ($k in $existingDoc.keys) {
                if ($k.keyId -ne $KeyId) {
                    [void]$keysList.Add($k)
                }
            }
        }

        $newKeyEntry = [ordered]@{
            keyId        = $KeyId
            status       = "active"
            createdAtUtc = [DateTimeOffset]::UtcNow.ToString("O")
            jwk          = [ordered]@{
                kty = "EC"
                crv = "P-256"
                x   = ConvertTo-Base64Url $pubParams.Q.X
                y   = ConvertTo-Base64Url $pubParams.Q.Y
            }
            spkiPem      = $pubPem
        }
        [void]$keysList.Add($newKeyEntry)

        $keysDoc = [ordered]@{
            schemaVersion = 1
            algorithm     = "ES256-P1363"
            activeKeyId   = $KeyId
            keys          = @($keysList)
        }
        Write-Utf8FileAtomic -TargetPath $KeysPath -Content ($keysDoc | ConvertTo-Json -Depth 8)

        Write-Host "Generated offline ECDSA P-256 keypair:"
        Write-Host "  Private key (KEEP OFFLINE): $PrivateKeyPath"
        Write-Host "  Pinned public keys file:    $KeysPath (activeKeyId=$KeyId)"
    } finally {
        $ecdsa.Dispose()
    }
    return
}

if ($Sign) {
    if ([string]::IsNullOrWhiteSpace($ManifestPath) -or -not (Test-Path $ManifestPath)) {
        throw "ManifestPath is required and must exist: $ManifestPath"
    }
    if (-not (Test-Path $PrivateKeyPath)) {
        throw "Private key not found at '$PrivateKeyPath'. Generate one first with -GenerateKey."
    }
    if ([string]::IsNullOrWhiteSpace($SignaturePath)) {
        $SignaturePath = Join-Path (Split-Path -Path $ManifestPath -Parent) "manifest.sig"
    }

    $manifestBytes = [System.IO.File]::ReadAllBytes($ManifestPath)
    $manifestSha = Get-Sha256Hex $manifestBytes
    $privPem = Get-Content -Path $PrivateKeyPath -Raw -Encoding UTF8

    $ecdsa = [System.Security.Cryptography.ECDsa]::Create()
    try {
        $ecdsa.ImportFromPem($privPem)
        $sigBytes = $ecdsa.SignData(
            $manifestBytes,
            [System.Security.Cryptography.HashAlgorithmName]::SHA256,
            [System.Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)

        $sigDoc = [ordered]@{
            schemaVersion   = 1
            keyId           = $KeyId
            algorithm       = "ES256-P1363"
            signedAtUtc     = [DateTimeOffset]::UtcNow.ToString("O")
            manifestSha256  = $manifestSha
            signatureBase64 = [Convert]::ToBase64String($sigBytes)
        }
        Write-Utf8FileAtomic -TargetPath $SignaturePath -Content ($sigDoc | ConvertTo-Json -Depth 5)
    } finally {
        $ecdsa.Dispose()
    }

    # 签完立即使用仓库内固定公钥做零依赖自验
    Invoke-VerifySignature -manifestFile $ManifestPath -sigFile $SignaturePath -keysFile $KeysPath
    Write-Host "Wrote verified signature: $SignaturePath"
    return
}

if ($Verify) {
    if ([string]::IsNullOrWhiteSpace($ManifestPath)) {
        throw "ManifestPath is required for -Verify."
    }
    if ([string]::IsNullOrWhiteSpace($SignaturePath)) {
        $SignaturePath = Join-Path (Split-Path -Path $ManifestPath -Parent) "manifest.sig"
    }
    Invoke-VerifySignature -manifestFile $ManifestPath -sigFile $SignaturePath -keysFile $KeysPath
}
