[CmdletBinding()]
param([switch]$FullOnly)
$ErrorActionPreference='Stop'
Push-Location -LiteralPath $PSScriptRoot
try {
    $compiler=Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    $out=Join-Path $PSScriptRoot 'release\Coroxy-ProxyProbe'
    [void][IO.Directory]::CreateDirectory($out)
    $src=@('windows\ConnectMiddleware.cs','windows\ProxyProbe.cs','windows\BodyRelay.cs')
    function Build-CoroxyProbe($name,$mode,$folder,$scripts) {
        $exe=Join-Path $out $name
        & $compiler /nologo /codepage:65001 /target:exe /platform:x64 /optimize+ "/define:$mode" "/out:$exe" @src
        if($LASTEXITCODE){throw "$name build failed"}
        if($folder){
            $addon=Join-Path $out $folder
            [void][IO.Directory]::CreateDirectory($addon)
            foreach($scriptName in $scripts){
                Copy-Item -LiteralPath (Join-Path 'probe' $scriptName) -Destination (Join-Path $addon $scriptName) -Force
            }
        }
        Get-Item -LiteralPath $exe |Select-Object FullName,Length
    }
    $common=@('codex_events.py','body_view.py','forward_events.py','forward_owner.py','console_body.py')
    if(!$FullOnly) {
        Build-CoroxyProbe 'Coroxy-ProxyProbe.exe' 'CONNECT_ONLY'
        Build-CoroxyProbe 'Coroxy-ProxyBody.exe' 'BODY_CONSOLE' 'body' $common
        $lines=@('HTTP_PROXY=http://127.0.0.1:18767','HTTPS_PROXY=http://127.0.0.1:18767','NO_PROXY=localhost,127.0.0.1,::1')
        [IO.File]::WriteAllLines((Join-Path $out 'codex.env.example'),$lines,[Text.UTF8Encoding]::new($false))
    }
    Build-CoroxyProbe 'Coroxy-ProxyBody-Full.exe' 'FULL_BODY' 'body-full' ($common+'full_body.py')
} finally {Pop-Location}
