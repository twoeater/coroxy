[CmdletBinding()]
param(
    [ValidateSet('Replay', 'Test', 'Desktop', 'Check', 'Trial', 'Compact','EventReview','Tunnel', 'Control', 'ProxyReplay','RelayReplay','MitmCheck','MitmCodex','MitmDesktop','MitmReplay','ForwardCheck','MitmForward','ForwardReplay')]
    [string] $Mode = 'Replay',
    [ValidateRange(0,120)]
    [int] $WatchSeconds = 0
)
$ErrorActionPreference = 'Stop'
Push-Location -LiteralPath $PSScriptRoot
try {
    if ($Mode -eq 'EventReview') {
        & python.exe -B .\probe\event_review.py
        if($LASTEXITCODE){throw 'Codex event review failed'}
        return
    }
    if ($Mode -like '*Replay' -and !(Test-Path -LiteralPath '.\evidence' -PathType Container)) {
        if ($PSBoundParameters.ContainsKey('Mode')) {
            throw 'Replay requires local evidence files. Use -Mode Test for a source-only checkout.'
        }
        $Mode = 'Test'
    }
    $node = (Get-Command -Name 'node.exe' -CommandType Application | Select-Object -First 1).Source
    if ([int](& $node -p 'process.versions.node.split(".")[0]') -lt 24) {
        throw 'Node.js 24 or later is required.'
    }
    if ($Mode -in 'MitmCheck','MitmCodex','MitmDesktop','ForwardCheck','MitmForward') {
        $mitm = (Get-Command -Name mitmdump.exe -CommandType Application | Select-Object -First 1).Source
        $version = (& $mitm --version | Select-Object -First 1)
        if ($version -notmatch '^Mitmproxy: (\d+\.\d+\.\d+)') { throw 'Could not verify mitmdump version.' }
        [Console]::Error.WriteLine("mitmproxy $($Matches[1])")
        $public = Join-Path $env:USERPROFILE '.mitmproxy\mitmproxy-ca-cert.pem'
        if (!(Test-Path -LiteralPath $public -PathType Leaf)) { throw 'No public mitmproxy localhost trust certificate.' }
        $cert = [System.Security.Cryptography.X509Certificates.X509Certificate2]::CreateFromPem((Get-Content -LiteralPath $public -Raw))
        try {
            $root = Get-Item -LiteralPath "Cert:\CurrentUser\Root\$($cert.Thumbprint)" -ErrorAction SilentlyContinue
            if (!$root -or $root.GetCertHashString('SHA256') -ne $cert.GetCertHashString('SHA256') -or $cert.NotAfter -le (Get-Date)) {
                throw 'Local CA is missing, mismatched or expired. No Windows settings were changed.'
            }
        } finally {if ($root) {$root.Dispose()}; $cert.Dispose()}
    }
    if ($Mode -eq 'ForwardCheck') {
        & $node .\test\forward-loopback.mjs $mitm
    } elseif ($Mode -eq 'ForwardReplay') {
        & $node .\probe\forward-replay.mjs
    } elseif ($Mode -eq 'MitmCheck') {
        & $node .\test\mitm-loopback.mjs $mitm
    } elseif ($Mode -eq 'MitmReplay') {
        & $node .\probe\mitm-replay.mjs
    } elseif ($Mode -eq 'Replay') {
        & $node .\probe\replay.mjs
    } elseif ($Mode -eq 'ProxyReplay') {
        & $node .\probe\proxy-replay.mjs
    } elseif ($Mode -eq 'RelayReplay') {
        & $node .\probe\relay-replay.mjs
    } elseif ($Mode -eq 'Test') {
        & $node --disable-warning=ExperimentalWarning --test .\test\probe.test.mjs .\test\desktop-proxy.test.mjs .\test\secure-relay.test.mjs .\test\mitm.test.mjs .\test\forward.test.mjs .\test\monitor.test.mjs
    } elseif ($Mode -eq 'Desktop') {
        & $node --disable-warning=ExperimentalWarning .\probe\desktop.mjs $WatchSeconds
    } else {
        $pkg = Get-AppxPackage -Name OpenAI.Codex | Select-Object -First 1
        if (!$pkg) {throw 'OpenAI.Codex is not installed for the current user.'}
        $cli = Join-Path $pkg.InstallLocation 'app\resources\codex.exe'
        if (!(Test-Path -LiteralPath $cli -PathType Leaf)) {throw 'Bundled Codex CLI not found.'}
        [Console]::Error.WriteLine("OpenAI.Codex $($pkg.Version)")
        $version = & $cli --version
        [Console]::Error.WriteLine($version)
        $options = @()
        if ($Mode -ne 'Check') {$options += '--trial'}
        if ($Mode -eq 'Control') {$options += '--dynamic-only'}
        if ($Mode -in 'MitmCodex','MitmDesktop','MitmForward') {
            if ($env:NODE_TLS_REJECT_UNAUTHORIZED -eq '0') {throw 'Client TLS verification is disabled. Stopping.'}
            if ((Get-AuthenticodeSignature -LiteralPath $cli).Status -ne 'Valid') {throw 'Cannot confirm package signature.'}
            if (Get-ChildItem Env: | Where-Object { $_.Name -match '^(?:(?:https?|all)_proxy|openai_base_url|SSLKEYLOGFILE|MITMPROXY_SSLKEYLOGFILE)$' -and $_.Value }) {
                throw 'An existing provider override, proxy or TLS key logger is configured. No changes made.'
            }
            $upstream = [uri]'https://chatgpt.com/'
            $via = [Net.Http.HttpClient]::DefaultProxy.GetProxy($upstream)
            if ($null -ne $via -and $via -ne $upstream) { throw 'Existing system proxy detected.' }
            $options += @('--mitmdump',$mitm)
        }
        if ($Mode -eq 'Tunnel') {
            $proxy = [System.Net.WebRequest]::GetSystemWebProxy()
            foreach ($site in 'https://chatgpt.com/','https://api.openai.com/','https://ws.chatgpt.com/') {
                $uri = [Uri]$site
                $current = $proxy.GetProxy($uri)
                if ($null -ne $current -and $current -ne $uri) {
                    throw 'Existing proxy detected. Use Trial mode without the CONNECT test.'
                }
            }
            if ((Get-AuthenticodeSignature -LiteralPath $cli).Status -ne 'Valid') {throw 'Cannot confirm package signature.'}
            $options += @('--tunnel','--owner-check',(Join-Path $PSHOME 'pwsh.exe'))
        }
        if ($Mode -eq 'Compact') {
            if ((Get-AuthenticodeSignature -LiteralPath $cli).Status -ne 'Valid') {throw 'Cannot confirm CLI signature.'}
            $logs=Join-Path $PSScriptRoot 'release\Coroxy-ProxyProbe\logs'
            if(!(Test-Path -LiteralPath $logs -PathType Container) -or (Get-Item -LiteralPath $logs).LinkType){throw 'Start the local body probe first.'}
            $app=Get-Process -Name 'Coroxy-ProxyBody*' -ErrorAction SilentlyContinue |
                Where-Object { $_.Path -and (Split-Path -Parent $_.Path) -eq (Split-Path -Parent $logs) }
            if(!$app){throw 'Start the local body probe first.'}
            $file=Join-Path $logs ("events-trial-"+(Get-Date -Format 'yyyyMMdd-HHmmss-fff')+'.jsonl')
            $output=[IO.StreamWriter]::new([IO.File]::Open($file,'CreateNew','Write','Read'),[Text.UTF8Encoding]::new($false))
            try {
                $output.AutoFlush=$true
                & $node .\probe\compact.mjs $cli | ForEach-Object {
                    $record=$_ | ConvertFrom-Json
                    if($record.at -and $record.event){ $output.WriteLine(($record | ConvertTo-Json -Compress)); $_ }
                }
            } finally { $output.Dispose() }
        } elseif ($Mode -in 'MitmDesktop','MitmForward') {
            $app=Join-Path $pkg.InstallLocation 'app\ChatGPT.exe'
            if ((Get-AuthenticodeSignature -LiteralPath $app).Status -ne 'Valid') {throw 'Cannot confirm desktop app signature.'}
            $dir=Join-Path $env:LOCALAPPDATA 'Coroxy\DesktopProbe'
            if ((Test-Path -LiteralPath $dir) -and (Get-Item -LiteralPath $dir).LinkType) {throw 'Unexpected link.'}
            if (Test-Path -LiteralPath (Join-Path $dir 'ChatGPT')) {throw 'Existing test profile.'}
            if ($Mode -eq 'MitmForward') {
                $provided = $env:COROXY_TRIAL_MATCH
                try {
                    if (!$provided) {
                        $scopeId = Read-Host -MaskInput 'Trial ChatGPT conversation UUID (input hidden)'
                        if ($scopeId -notmatch '^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$') {
                            throw 'Expected the UUID of the designated test chat.'
                        }
                        $n = [System.Numerics.BigInteger]::Parse(('0' + $scopeId.Replace('-','')), [Globalization.NumberStyles]::HexNumber)
                        $env:COROXY_TRIAL_MATCH = [string]($n % 9007199254740881L)
                        $n = $scopeId = $null
                    }
                    & $node .\probe\forward-desktop.mjs $mitm $app (Join-Path $PSHOME 'pwsh.exe') $pkg.Version
                } finally {
                    $env:COROXY_TRIAL_MATCH = $provided
                }
            } else {
                & $node .\probe\mitm-desktop.mjs $mitm $app $cli (Join-Path $PSHOME 'pwsh.exe') $pkg.Version
            }
        } else {
            & $node .\probe\live.mjs $cli @options
        }
    }
    $code = $LASTEXITCODE
} finally {
    Pop-Location
}
exit $code
