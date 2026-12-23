param(
    [Parameter(Mandatory = $true)]
    [string]$ChecksumsFile,
    [string]$PrivateKeyPath = 'f:\src\.ryzentuner-signing\ryzentuner_release_ecdsa_p256.private.json',
    [string]$OutputSigFile = ''
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path $ChecksumsFile)) {
    throw "File checksums.txt non trovato: $ChecksumsFile"
}
if (-not (Test-Path $PrivateKeyPath)) {
    throw "Chiave privata offline non trovata: $PrivateKeyPath (non committarla mai su Git!)"
}
if ([string]::IsNullOrWhiteSpace($OutputSigFile)) {
    $OutputSigFile = "$ChecksumsFile.sig"
}

$keyJson = Get-Content -Path $PrivateKeyPath -Raw -Encoding UTF8 | ConvertFrom-Json
$ecParams = New-Object System.Security.Cryptography.ECParameters
$ecParams.Curve = [System.Security.Cryptography.ECCurve+NamedCurves]::nistP256
$ecParams.D = [Convert]::FromBase64String($keyJson.D)
$q = New-Object System.Security.Cryptography.ECPoint
$q.X = [Convert]::FromBase64String($keyJson.X)
$q.Y = [Convert]::FromBase64String($keyJson.Y)
$ecParams.Q = $q

$ecdsa = [System.Security.Cryptography.ECDsa]::Create($ecParams)
try {
    $manifestBytes = [System.IO.File]::ReadAllBytes((Resolve-Path $ChecksumsFile).Path)
    $sigBytes = $ecdsa.SignData($manifestBytes, [System.Security.Cryptography.HashAlgorithmName]::SHA256)
    $verified = $ecdsa.VerifyData($manifestBytes, $sigBytes, [System.Security.Cryptography.HashAlgorithmName]::SHA256)
    if (-not $verified) {
        throw "Auto-verifica firma ECDSA P-256 fallita!"
    }
    $sigB64 = [Convert]::ToBase64String($sigBytes)
    [System.IO.File]::WriteAllText($OutputSigFile, $sigB64, (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "FIRMA ECDSA P-256 OK: $OutputSigFile ($($sigBytes.Length) bytes, verified=$verified)"
}
finally {
    $ecdsa.Dispose()
}
