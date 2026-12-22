$ErrorActionPreference='Stop'
Push-Location -LiteralPath (Split-Path -Parent $PSScriptRoot)
try {
    [void][IO.Directory]::CreateDirectory((Join-Path $PWD '.probe-tmp'))
    $compiler=Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    & $compiler /nologo /codepage:65001 /target:exe /platform:x64 /main:ProxyProbeTests /out:.probe-tmp\proxy-probe-check.exe windows\ConnectMiddleware.cs windows\ProxyProbe.cs windows\BodyRelay.cs test\ProxyProbeTests.cs
    if($LASTEXITCODE){throw 'Test build failed'}
    & .\.probe-tmp\proxy-probe-check.exe
    if($LASTEXITCODE){throw 'Proxy probe tests failed'}
    & node.exe .\test\proxy-pac.mjs .\.probe-tmp\proxy-check.pac
    if($LASTEXITCODE){throw 'Desktop PAC tests failed'}
} finally {Pop-Location}
