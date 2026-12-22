using namespace System.Security.Cryptography
using namespace System.Security.Cryptography.X509Certificates

#Requires -Version 7.2
$ErrorActionPreference = 'Stop'
$summary = & (Join-Path $PSScriptRoot '..\New-CoroxyTestRoot.ps1') -CheckOnly
$root = Get-Item -LiteralPath $summary.PersonalStore
$publicRoot = [X509Certificate2]::new($summary.DER)
$key = [RSA]::Create(2048)
$chain = [X509Chain]::new()
$leaf = $null
try {
    $request = [CertificateRequest]::new('CN=localhost', $key, [HashAlgorithmName]::SHA256, [RSASignaturePadding]::Pkcs1)
    $names = [SubjectAlternativeNameBuilder]::new()
    $names.AddDnsName('localhost')
    $request.CertificateExtensions.Add($names.Build())
    $request.CertificateExtensions.Add([X509BasicConstraintsExtension]::new($false, $false, 0, $true))
    $request.CertificateExtensions.Add([X509KeyUsageExtension]::new([X509KeyUsageFlags]::DigitalSignature, $true))
    $purposes = [OidCollection]::new()
    $null = $purposes.Add([Oid]::new('1.3.6.1.5.5.7.3.1'))
    $request.CertificateExtensions.Add([X509EnhancedKeyUsageExtension]::new($purposes, $false))
    $now = [DateTimeOffset]::UtcNow
    $leaf = $request.Create($root, $now.AddSeconds(-10), $now.AddMinutes(5), [RandomNumberGenerator]::GetBytes(16))

    # Offline in-memory test only. The private test PKI has no revocation service.
    $chain.ChainPolicy.TrustMode = [X509ChainTrustMode]::CustomRootTrust
    $null = $chain.ChainPolicy.CustomTrustStore.Add($publicRoot)
    $null = $chain.ChainPolicy.ApplicationPolicy.Add($purposes[0])
    $chain.ChainPolicy.RevocationMode = [X509RevocationMode]::NoCheck
    $chain.ChainPolicy.DisableCertificateDownloads = $true
    if (!$chain.Build($leaf) -or $chain.ChainElements.Count -ne 2 -or
        $chain.ChainElements[1].Certificate.Thumbprint -ne $root.Thumbprint) {
        throw 'Local test chain validation failed.'
    }
    [pscustomobject]@{
        Subject = $leaf.Subject
        Issuer = $leaf.Issuer
        ChainValid = $true
        Scope = $chain.ChainPolicy.TrustMode
        LeafPersisted = Test-Path -LiteralPath "Cert:\CurrentUser\My\$($leaf.Thumbprint)"
        InUserRoot = Test-Path -LiteralPath "Cert:\CurrentUser\Root\$($root.Thumbprint)"
        InMachineRoot = Test-Path -LiteralPath "Cert:\LocalMachine\Root\$($root.Thumbprint)"
    }
} finally {
    if ($leaf) { $leaf.Dispose() }
    $chain.Dispose()
    $key.Dispose()
    $publicRoot.Dispose()
    $root.Dispose()
}
