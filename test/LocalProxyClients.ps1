# Invoked by Test-CoroxySystemTrust.ps1 only. Test just the TLS session to the
# local proxy. The fixture declines CONNECT and never forwards app traffic.
function Test-CoroxyLocalProxyClients([Diagnostics.Process] $Worker) {
    $pkg = Get-AppxPackage -Name OpenAI.Codex | Select-Object -First 1
    if (!$pkg) {throw 'Desktop package not available.'}
    $app = Join-Path $pkg.InstallLocation 'app\ChatGPT.exe'
    $cli = Join-Path $pkg.InstallLocation 'app\resources\codex.exe'
    foreach ($file in @($app,$cli)) {
        if ((Get-AuthenticodeSignature -LiteralPath $file).Status -ne 'Valid') {throw 'Invalid installation signature.'}
    }
    if (Get-ChildItem Env: | Where-Object {$_.Name -match '^(https?|all)_proxy$' -and $_.Value}) {
        throw 'Existing proxy environment detected.'
    }
    foreach ($name in 'chatgpt.com','ws.chatgpt.com','api.openai.com') {
        $uri = [uri]"https://$name/"
        $via = [Net.Http.HttpClient]::DefaultProxy.GetProxy($uri)
        if ($null -ne $via -and $via -ne $uri) {throw 'Existing proxy setting detected.'}
    }
    $Worker.StandardInput.WriteLine('clients')
    $ports = Read-CoroxyFixture
    foreach ($port in $ports.desktop,$ports.runtime) {
        if (($port -isnot [int] -and $port -isnot [long]) -or $port -lt 1024 -or $port -gt 65535) {throw 'Invalid test port.'}
    }
    $owner = Join-Path $PSScriptRoot '..\probe\owner.ps1'
    $parent = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\.probe-tmp'))
    $null = [IO.Directory]::CreateDirectory($parent)
    if ((Get-Item -LiteralPath $parent).LinkType) {throw 'Unexpected scratch link.'}
    $session = 'tls-check-' + [Guid]::NewGuid().ToString('N')
    $dir = Join-Path $parent $session
    $null = New-Item -Path $dir -ItemType Directory -ErrorAction Stop
    $profile = Join-Path $dir 'profile'
    $homeDir = Join-Path $dir 'home'
    $client = [Diagnostics.Process]::new()
    $catalog = [Diagnostics.Process]::new()
    $startedCatalog = $false
    $running = $false
    $results = @{}
    $fails = $null
    try {
        $null = [IO.Directory]::CreateDirectory($profile)
        $null = [IO.Directory]::CreateDirectory($homeDir)
        $start = $client.StartInfo
        $start.FileName = $app
        $start.WorkingDirectory = $dir
        $start.UseShellExecute = $false
        $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
        $start.CreateNoWindow = $true
        $start.RedirectStandardError = $true
        $start.RedirectStandardOutput = $true
        $start.ArgumentList.Add("--user-data-dir=$profile")
        $start.ArgumentList.Add("--proxy-server=https://localhost:$($ports.desktop)")
        $start.Environment.Clear()
        foreach ($k in 'SystemRoot','windir','COMSPEC','PATH','PATHEXT','ProgramData','ProgramFiles','ProgramFiles(x86)','USERPROFILE','HOMEDRIVE','HOMEPATH','USERNAME','LOCALAPPDATA','APPDATA','TEMP','TMP','OS','PROCESSOR_ARCHITECTURE') {
            $v = [Environment]::GetEnvironmentVariable($k)
            if ($v) {$start.Environment[$k]=$v}
        }
        $start.Environment['CODEX_ELECTRON_USER_DATA_PATH']=$profile
        $start.Environment['CODEX_HOME']=$homeDir
        $start.Environment['HTTPS_PROXY']="https://localhost:$($ports.runtime)"
        $start.Environment['HTTP_PROXY']=$start.Environment['HTTPS_PROXY']
        $start.Environment['NO_PROXY']='localhost,127.0.0.1,::1'
        $running = $client.Start()
        if (!$running) {throw 'Test process did not start.'}
        $null=$client.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
        $null=$client.StandardOutput.BaseStream.CopyToAsync([IO.Stream]::Null)
        # The bundled app-server is also tested independently of desktop sign-in.
        # Request only its model catalog. The reserved .invalid name cannot route
        # to a real provider and no turn is created, even on proxy failure.
        $catalogHome = Join-Path $dir 'catalog'
        $null = [IO.Directory]::CreateDirectory($catalogHome)
        $cs = $catalog.StartInfo
        $cs.FileName = $cli
        $cs.WorkingDirectory = $catalogHome
        $cs.UseShellExecute = $false
        $cs.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
        $cs.CreateNoWindow = $true
        $cs.RedirectStandardOutput = $true
        $cs.RedirectStandardInput = $true
        $cs.RedirectStandardError = $true
        $cs.Environment.Clear()
        foreach ($pair in $start.Environment.GetEnumerator()) { $cs.Environment[$pair.Key] = $pair.Value }
        $null = $cs.Environment.Remove('CODEX_ELECTRON_USER_DATA_PATH')
        $cs.Environment['CODEX_HOME'] = $catalogHome
        foreach ($arg in @('app-server','--stdio','-c','model_provider="coroxycheck"','-c',
            'model_providers.coroxycheck={name="Coroxy validation",base_url="https://coroxy-check.invalid/v1",model_catalog_url="https://coroxy-check.invalid/v1/models",wire_api="responses",request_max_retries=0,requires_openai_auth=false}')) {
            $cs.ArgumentList.Add($arg)
        }
        $startedCatalog = $catalog.Start()
        if (!$startedCatalog) {throw 'Could not start bundled test client.'}
        $null = $catalog.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
        $null = $catalog.StandardOutput.BaseStream.CopyToAsync([IO.Stream]::Null)
        $catalog.StandardInput.WriteLine('{"id":1,"method":"initialize","params":{"clientInfo":{"name":"coroxy_tls_check","title":"Local trust test","version":"1.0"}}}')
        $catalog.StandardInput.WriteLine('{"method":"initialized"}')
        $catalog.StandardInput.WriteLine('{"id":2,"method":"model/list","params":{"limit":1}}')
        $timer=[Diagnostics.Stopwatch]::StartNew()
        while (!$client.HasExited -and $timer.Elapsed.TotalSeconds -lt 14) {
            Start-Sleep -Milliseconds 350
            $Worker.StandardInput.WriteLine('owners')
            $snapshot = Read-CoroxyFixture
            $fails = $snapshot.tlsFailures
            if (!$snapshot.active) {continue}
            $nativeSockets = @(Get-NetTCPConnection -OwningProcess $catalog.Id -RemotePort $ports.runtime -State Established -ErrorAction SilentlyContinue |
                Where-Object { $_.RemoteAddress -eq '127.0.0.1' } | ForEach-Object { "$($_.RemotePort)-$($_.LocalPort)" })
            $owners = & $owner -MainProcess $client.Id -BrowserPort $ports.desktop -RuntimePort $ports.runtime | ConvertFrom-Json
            foreach ($s in $snapshot.active) {
                if (!$catalog.HasExited -and $s.key -in $nativeSockets -and $s.protocol -in 'TLSv1.2','TLSv1.3') {
                    if (!$results.ContainsKey('bundledServer') -or $s.testCatalog) {
                        $results.bundledServer = [pscustomobject]@{Listener=$s.kind; Protocol=$s.protocol; ConnectReceived=$true; TestCatalog=$s.testCatalog}
                    }
                }
                $peer = $owners.matches | Where-Object { $_.key -eq $s.key } | Select-Object -First 1
                if ($peer -and $s.protocol -in 'TLSv1.2','TLSv1.3') {
                    $results[$peer.role]=[pscustomobject]@{Listener=$s.kind; Protocol=$s.protocol; ConnectReceived=$true}
                }
            }
            if ($results.ContainsKey('net') -and $results.bundledServer.TestCatalog) {break}
        }
        [pscustomobject]@{
            PackageVersion=$pkg.Version.ToString()
            ConfirmedPeers=$results
            TlsClientErrors=$fails
            TunneledRequests=0
        }
    } finally {
        # This is the newly created process handle only. No existing app is targeted.
        if ($startedCatalog -and !$catalog.HasExited) {
            $catalog.StandardInput.Close()
            if (!$catalog.WaitForExit(2000)) { $catalog.Kill($true); $null = $catalog.WaitForExit(3000) }
        }
        $catalog.Dispose()
        if ($running -and !$client.HasExited) {
            $client.Kill($true)
            $null = $client.WaitForExit(4000)
        }
        $client.Dispose()
        $resolved = (Resolve-Path -LiteralPath $dir).ProviderPath
        if ($resolved -ne $dir -or [IO.Path]::GetDirectoryName($resolved) -ne $parent -or
            [IO.Path]::GetFileName($resolved) -ne $session -or (Get-Item -LiteralPath $dir).LinkType) {
            throw 'Unexpected scratch location.'
        }
        # Let the packaged application's background workers release profile locks.
        Start-Sleep -Seconds 3
        $items = Get-ChildItem -LiteralPath $resolved -Force -Recurse
        if ($items | Where-Object { $_.LinkType -or !$_.FullName.StartsWith($resolved+'\',[StringComparison]::OrdinalIgnoreCase) }) {
            throw 'Unexpected scratch entry.'
        }
        [Microsoft.VisualBasic.FileIO.FileSystem]::DeleteDirectory(
            $resolved, [Microsoft.VisualBasic.FileIO.UIOption]::OnlyErrorDialogs,
            [Microsoft.VisualBasic.FileIO.RecycleOption]::SendToRecycleBin,
            [Microsoft.VisualBasic.FileIO.UICancelOption]::ThrowException)
    }
}
