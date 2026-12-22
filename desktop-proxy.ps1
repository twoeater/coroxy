[CmdletBinding()]
param(
    [ValidateRange(60,1200)][int]$Seconds = 600,
    [switch]$Finish,
    [switch]$FinishForward
)
$ErrorActionPreference = 'Stop'
Push-Location -LiteralPath $PSScriptRoot
try {
    if ($Finish -or $FinishForward) {
        $path = if ($FinishForward) {'.\.probe-tmp\forward-live.local.json'} else {'.\.probe-tmp\desktop-live.local.json'}
        $current = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
        if (!$current.end) { Set-Content -LiteralPath '.\.probe-tmp\finish.local.json' -Value $current.begin -Encoding ascii }
        return
    }
    if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'Please run this check from PowerShell 7.' }
    $pkg = Get-AppxPackage -Name 'OpenAI.Codex' | Select-Object -First 1
    if (!$pkg) {throw 'OpenAI.Codex required'}
    $app = Join-Path $pkg.InstallLocation 'app\ChatGPT.exe'
    if ((Get-AuthenticodeSignature -LiteralPath $app).Status -ne 'Valid') {throw 'Cannot confirm installed app signature'}
    $profilePath = Join-Path $env:LOCALAPPDATA 'Coroxy\DesktopProbe\ChatGPT'
    if (Get-CimInstance Win32_Process -Filter "Name='ChatGPT.exe'" | Where-Object { $_.CommandLine -and $_.CommandLine.Contains($profilePath) }) {
        throw 'The test instance is already open. Close only the test instance first.'
    }
    $proxy = [System.Net.Http.HttpClient]::DefaultProxy
    foreach ($name in 'chatgpt.com','ws.chatgpt.com','api.openai.com','desktop.chat.openai.com','www.chatgpt.com','chat.openai.com','ab.chatgpt.com','tcr9i.chat.openai.com') {
        $uri = [Uri]"https://$name/"
        $via = $proxy.GetProxy($uri)
        if ($null -ne $via -and $via -ne $uri) {throw 'A proxy is already in use. Stopping without making changes.'}
    }
    $node = (Get-Command -Name 'node.exe' -CommandType Application | Select-Object -First 1).Source
    if ([int](& $node -p 'process.versions.node.split(".")[0]') -lt 24) {throw 'Node.js 24 or later is required.'}
    & $node .\probe\desktop-run.mjs $app (Join-Path $PSHOME 'pwsh.exe') $pkg.Version $Seconds
    $code=$LASTEXITCODE
} finally {
    Pop-Location
}
exit $code
