using namespace System.Security.Cryptography
using namespace System.Security.Cryptography.X509Certificates

#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(ParameterSetName='Local')][switch] $IncludeClients,
    [Parameter(ParameterSetName='Live',Mandatory)][ValidateSet('ChatGPT','Codex')][string] $LiveRelay,
    [Parameter(ParameterSetName='Live')][ValidateRange(60,600)][int] $Seconds=480
)
$ErrorActionPreference = 'Stop'
$summary = & (Join-Path $PSScriptRoot '..\New-CoroxyTestRoot.ps1') -CheckOnly
$root = Get-Item -LiteralPath $summary.PersonalStore
$hash = [HashAlgorithmName]::SHA256
$padding = [RSASignaturePadding]::Pkcs1
$serverAuth = [Oid]::new('1.3.6.1.5.5.7.3.1')
$rootFingerprint = $root.GetCertHashString($hash)
$time = [DateTimeOffset]::UtcNow
$validTo = $time.AddMinutes($(if ($LiveRelay) {12} else {5}))
$key = [RSA]::Create()
$worker = [Diagnostics.Process]::new()
$started = $false
$certs = [Collections.Generic.List[X509Certificate2]]::new()

function Test-CoroxyStore([string] $Location) {
    $match = Get-Item -LiteralPath "Cert:\$Location\Root\$($root.Thumbprint)" -ErrorAction SilentlyContinue
    if (!$match) {return $false}
    try {return $match.GetCertHashString($hash) -eq $rootFingerprint} finally {$match.Dispose()}
}

function Read-CoroxyFixture([int]$Timeout = 10) {
    $line = $worker.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds($Timeout)).GetAwaiter().GetResult()
    if (!$line) {throw 'The local HTTPS fixture stopped unexpectedly.'}
    if ($PSVersionTable.PSVersion -ge [version]'7.5') {return $line | ConvertFrom-Json -DateKind String}
    return $line | ConvertFrom-Json
}

function New-CoroxyLocalLeaf([string] $ListUrl) {
    $request = [CertificateRequest]::new('CN=localhost', $key, $hash, $padding)
    $names = [SubjectAlternativeNameBuilder]::new()
    $names.AddDnsName('localhost')
    $request.CertificateExtensions.Add($names.Build())
    $request.CertificateExtensions.Add([X509BasicConstraintsExtension]::new($false,$false,0,$true))
    $request.CertificateExtensions.Add([X509KeyUsageExtension]::new([X509KeyUsageFlags]::DigitalSignature,$true))
    $usages = [OidCollection]::new()
    $null = $usages.Add($serverAuth)
    $request.CertificateExtensions.Add([X509EnhancedKeyUsageExtension]::new($usages,$false))
    if ($ListUrl) {
        $request.CertificateExtensions.Add([CertificateRevocationListBuilder]::BuildCrlDistributionPointExtension([string[]]@($ListUrl),$false))
    }
    $leaf = $request.Create($root,$time.AddSeconds(-20),$validTo,[RandomNumberGenerator]::GetBytes(16))
    $certs.Add($leaf)
    return $leaf
}

function Test-CoroxyServerChain([X509Certificate2] $Certificate) {
    $chain = [X509Chain]::new()
    try {
        $null = $chain.ChainPolicy.ApplicationPolicy.Add($serverAuth)
        $chain.ChainPolicy.UrlRetrievalTimeout = [TimeSpan]::FromSeconds(5)
        if ($chain.ChainPolicy.TrustMode -ne 'System' -or $chain.ChainPolicy.VerificationFlags -ne 'NoFlag' -or
            $chain.ChainPolicy.RevocationMode -ne 'Online') {throw 'Expected Windows default chain policy.'}
        $valid = $chain.Build($Certificate)
        $sameRoot = $chain.ChainElements.Count -eq 2 -and
            $chain.ChainElements[1].Certificate.GetCertHashString($hash) -eq $rootFingerprint
        return [pscustomobject]@{
            Valid = $valid
            ExpectedRoot = $sameRoot
            Status = @($chain.ChainStatus | ForEach-Object { $_.Status.ToString() })
        }
    } finally {$chain.Dispose()}
}

function Test-CoroxyHttps([uri] $Url) {
    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.UseProxy = $false
    $handler.UseCookies = $false
    $handler.AllowAutoRedirect = $false
    $handler.CheckCertificateRevocationList = $true
    $client = [Net.Http.HttpClient]::new($handler)
    $client.Timeout = [TimeSpan]::FromSeconds(7)
    try {
        $response = $client.GetAsync($Url).GetAwaiter().GetResult()
        try {
            $body = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
            if ($body -ne 'coroxy-ok') {throw 'Unexpected HTTPS endpoint.'}
            return [int]$response.StatusCode
        } finally {$response.Dispose()}
    } finally {$client.Dispose()}
}

try {
    $userTrust = Test-CoroxyStore 'CurrentUser'
    $machineTrust = Test-CoroxyStore 'LocalMachine'
    if (!$userTrust) {throw 'This user does not see the expected CA in the Windows trusted root store.'}
    $worker.StartInfo.FileName = (Get-Command node.exe -CommandType Application | Select-Object -First 1).Source
    $worker.StartInfo.ArgumentList.Add((Join-Path $PSScriptRoot 'localhost-trust.mjs'))
    $worker.StartInfo.WorkingDirectory = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
    if ($LiveRelay) {$worker.StartInfo.ArgumentList.Add('--live-relay')}
    $worker.StartInfo.UseShellExecute = $false
    $worker.StartInfo.RedirectStandardInput = $true
    $worker.StartInfo.RedirectStandardOutput = $true
    $worker.StartInfo.CreateNoWindow = $true
    $started = $worker.Start()
    if (!$started) {throw 'Local fixture could not start.'}
    $hello = Read-CoroxyFixture
    if ($hello.port -lt 1024 -or $hello.port -gt 65535 -or $hello.crlPath -notmatch '^/[0-9a-f-]{36}\.crl$') {throw 'Invalid local CRL endpoint.'}
    $listUrl = 'http://127.0.0.1:' + $hello.port + $hello.crlPath
    $rsa = [RSAParameters]::new()
    $rsa.Modulus = [Convert]::FromBase64String($hello.modulus)
    $rsa.Exponent = [Convert]::FromBase64String($hello.exponent)
    $key.ImportParameters($rsa)

    # Only localhost test certificates. No trust store, private key or proxy settings are changed.
    $noCdp = New-CoroxyLocalLeaf ''
    $before = Test-CoroxyServerChain $noCdp
    $leaf = New-CoroxyLocalLeaf $listUrl
    $revokedLeaf = New-CoroxyLocalLeaf $listUrl
    $list = [CertificateRevocationListBuilder]::new()
    $list.AddEntry($revokedLeaf,$time.AddSeconds(-5),[X509RevocationReason]::Superseded)
    $crl = $list.Build($root,[bigint]$time.ToUnixTimeMilliseconds(),$validTo,$hash,$padding,$time.AddSeconds(-2))
    $message = @{crl=[Convert]::ToBase64String($crl);leaf=$leaf.ExportCertificatePem()}
    $worker.StandardInput.WriteLine(($message | ConvertTo-Json -Compress))
    $endpoint = Read-CoroxyFixture
    if ($endpoint.port -lt 1 -or $endpoint.port -gt 65535) {throw 'Invalid local HTTPS endpoint.'}
    $normal = Test-CoroxyServerChain $leaf
    $revoked = Test-CoroxyServerChain $revokedLeaf
    if (!$normal.Valid -or !$normal.ExpectedRoot) {throw "Unexpected server chain: $($normal.Status -join ',')"}
    if ($revoked.Valid -or !$revoked.ExpectedRoot -or $revoked.Status -notcontains 'Revoked') {throw 'Revoked control not rejected correctly.'}

    $url = "https://localhost:$($endpoint.port)/health"
    $httpCode = Test-CoroxyHttps $url
    $wrongNameRejected = $false
    try { $null = Test-CoroxyHttps "https://127.0.0.1:$($endpoint.port)/health" }
    catch {
        if ($_.Exception.GetBaseException().Message -notmatch 'RemoteCertificateNameMismatch') {throw}
        $wrongNameRejected = $true
    }
    $curl = Join-Path $env:SystemRoot 'System32\curl.exe'
    if ((& $curl --disable --version | Select-Object -First 1) -notmatch 'Schannel') {throw 'Expected Windows Schannel curl.'}
    $result = & $curl --disable --noproxy '*' --ipv4 --max-time 8 --silent --show-error --write-out '|%{http_code}' $url
    if ($LASTEXITCODE -ne 0 -or $result -ne 'coroxy-ok|200') {throw 'Schannel HTTPS validation failed.'}
    $worker.StandardInput.WriteLine('stats')
    $stats = Read-CoroxyFixture
    if ($httpCode -ne 200 -or !$wrongNameRejected -or $stats.httpsRequests -ne 2 -or $stats.crlRequests -lt 1) {
        throw 'Unexpected validation result.'
    }
    $clients = $null
    if ($IncludeClients) {
        . (Join-Path $PSScriptRoot 'LocalProxyClients.ps1')
        $clients = Test-CoroxyLocalProxyClients $worker
    }
    if ($LiveRelay) {
        if (Get-ChildItem Env: | Where-Object {$_.Name -match '^(https?|all)_proxy$' -and $_.Value}) {
            throw 'Existing proxy environment detected.'
        }
        foreach ($name in 'chatgpt.com','ws.chatgpt.com','api.openai.com','desktop.chat.openai.com','www.chatgpt.com','chat.openai.com','ab.chatgpt.com','tcr9i.chat.openai.com') {
            $uri = [uri]"https://$name/"
            $via = [Net.Http.HttpClient]::DefaultProxy.GetProxy($uri)
            if ($null -ne $via -and $via -ne $uri) {throw 'Existing proxy setting detected.'}
        }
        $pkg = Get-AppxPackage -Name OpenAI.Codex | Select-Object -First 1
        if (!$pkg) {throw 'Windows desktop app not found.'}
        $binary = if ($LiveRelay -eq 'Codex') {'app\resources\codex.exe'} else {'app\ChatGPT.exe'}
        $exe = Join-Path $pkg.InstallLocation $binary
        if ((Get-AuthenticodeSignature -LiteralPath $exe).Status -ne 'Valid') {throw 'Cannot confirm package signature.'}
        $request = @{
            mode=if ($LiveRelay -eq 'Codex') {'Codex'} else {'ChatGPT'}
            version=$pkg.Version.ToString()
            exe=$exe
            shell=(Join-Path $PSHOME 'pwsh.exe')
            duration=$Seconds
        }
        $worker.StandardInput.WriteLine(($request | ConvertTo-Json -Compress))
        $clients = Read-CoroxyFixture ([Math]::Max($Seconds+35,250))
        if ($clients.failure) {throw "Relay failed - $($clients.failure)"}
    }
    [pscustomobject]@{
        CheckedAt = (Get-Date).ToString('o')
        SHA256 = $rootFingerprint
        LocalMachineRoot = $machineTrust
        CurrentUserEffectiveRoot = $userTrust
        Expires = $root.NotAfter.ToString('o')
        TrustMode = 'System'
        Revocation = 'Online'
        WithoutDistributionPoint = $before
        WithDistributionPoint = $normal
        RevokedControl = $revoked
        MismatchedNameRejected = $wrongNameRejected
        LocalhostDotNet = $httpCode
        LocalhostCurlSchannel = 200
        CrlRequests = $stats.crlRequests
        Clients = $clients
    }
} finally {
    if ($started -and !$worker.HasExited) {
        $worker.StandardInput.Close()
        if (!$worker.WaitForExit(3000)) {$worker.Kill()}
    }
    $worker.Dispose()
    foreach ($cert in $certs) {$cert.Dispose()}
    $key.Dispose()
    $root.Dispose()
}
