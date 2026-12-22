using namespace System.Security.Cryptography
using namespace System.Security.Cryptography.X509Certificates

#Requires -Version 7.2
[CmdletBinding()]
param([switch] $CheckOnly)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Windows is required.' }
$subject = 'CN=Coroxy Local Test Root CA'
$store = 'Cert:\CurrentUser\My'
$directory = Join-Path $PSScriptRoot 'certs'
$derPath = Join-Path $directory 'Coroxy-Local-Test-Root-CA.cer'
$pemPath = Join-Path $directory 'Coroxy-Local-Test-Root-CA.pem'
$serverAuth = '1.3.6.1.5.5.7.3.1'
$created = $false

# Reuse this user's existing CA. Never overwrite a public certificate from a different key.
$found = @(Get-ChildItem -LiteralPath $store | Where-Object { $_.Subject -eq $subject })
if ($found.Count -gt 1) { throw 'Ambiguous local test CA. No changes made.' }
if ($found.Count -eq 0) {
    if ($CheckOnly) { throw 'Test CA not found in CurrentUser\My.' }
    if ((Test-Path -LiteralPath $derPath) -or (Test-Path -LiteralPath $pemPath)) {
        throw 'Public files already exist, but the original CA is not available.'
    }
    $eku = [OidCollection]::new()
    $null = $eku.Add([Oid]::new($serverAuth))
    $now = Get-Date
    $settings = @{
        Type = 'Custom'
        Subject = $subject
        FriendlyName = 'Coroxy Local Test Root CA'
        CertStoreLocation = $store
        Provider = 'Microsoft Software Key Storage Provider'
        KeyAlgorithm = 'RSA'
        KeyLength = 3072
        HashAlgorithm = 'SHA256'
        KeyUsage = @('CertSign','CRLSign')
        KeyUsageProperty = 'Sign'
        KeyExportPolicy = 'NonExportable'
        NotBefore = $now.AddMinutes(-5)
        NotAfter = $now.AddDays(90)
        Extension = @(
            [X509BasicConstraintsExtension]::new($true, $true, 0, $true)
            [X509EnhancedKeyUsageExtension]::new($eku, $false)
        )
    }
    $cert = New-SelfSignedCertificate @settings
    $created = $true
} else {
    $cert = $found[0]
}

$bc = $cert.Extensions['2.5.29.19']
$ku = $cert.Extensions['2.5.29.15']
$purposes = @($cert.Extensions['2.5.29.37'].EnhancedKeyUsages | ForEach-Object { $_.Value })
$expectedUsage = [X509KeyUsageFlags]::KeyCertSign -bor [X509KeyUsageFlags]::CrlSign
if (!$cert.HasPrivateKey -or $cert.Issuer -ne $subject -or $cert.NotAfter -le (Get-Date) -or
    $cert.NotBefore -gt (Get-Date) -or $cert.SignatureAlgorithm.Value -ne '1.2.840.113549.1.1.11' -or
    !$bc.Critical -or !$bc.CertificateAuthority -or !$bc.HasPathLengthConstraint -or
    $bc.PathLengthConstraint -ne 0 -or $ku.KeyUsages -ne $expectedUsage -or
    $purposes.Count -ne 1 -or $purposes[0] -ne $serverAuth) {
    throw 'The existing certificate does not meet the Coroxy test CA profile.'
}
$key = [RSACertificateExtensions]::GetRSAPrivateKey($cert)
try {
    if ($key -isnot [RSACng] -or $key.KeySize -ne 3072 -or $key.Key.IsMachineKey -or
        $key.Key.ExportPolicy -ne [CngExportPolicies]::None) {
        throw 'Expected a non-exportable, current-user RSA 3072 key.'
    }
} finally {
    if ($key) { $key.Dispose() }
}

if (!$CheckOnly) { $null = [IO.Directory]::CreateDirectory($directory) }
$fingerprint = $cert.GetCertHashString([HashAlgorithmName]::SHA256)
function Confirm-CoroxyPublicFile([string] $Path, [byte[]] $Data) {
    if (!(Test-Path -LiteralPath $Path)) {
        if ($CheckOnly) { throw "Missing public certificate: $Path" }
        $file = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
        try { $file.Write($Data, 0, $Data.Length) } finally { $file.Dispose() }
    }
    $actual = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
    if ($actual -ne [Convert]::ToHexString([SHA256]::HashData($Data))) {
        throw "The existing public file does not match the local CA: $Path"
    }
}
Confirm-CoroxyPublicFile $derPath $cert.RawData
Confirm-CoroxyPublicFile $pemPath ([Text.Encoding]::ASCII.GetBytes($cert.ExportCertificatePem() + [char]10))

[pscustomobject]@{
    Created = $created
    Subject = $cert.Subject
    Expires = $cert.NotAfter.ToString('o')
    PersonalStore = "$store\$($cert.Thumbprint)"
    SHA256 = $fingerprint
    InUserRoot = Test-Path -LiteralPath "Cert:\CurrentUser\Root\$($cert.Thumbprint)"
    InMachineRoot = Test-Path -LiteralPath "Cert:\LocalMachine\Root\$($cert.Thumbprint)"
    DER = $derPath
    PEM = $pemPath
}
