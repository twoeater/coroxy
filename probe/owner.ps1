[CmdletBinding()]
param(
    [Parameter(Mandatory)][int]$MainProcess,
    [Parameter(Mandatory)][int]$BrowserPort,
    [Parameter(Mandatory)][int]$RuntimePort,
    [switch]$NativeOnly,
    [switch]$CheckAll
)
$ErrorActionPreference = 'Stop'
# Restrict process ownership checks to the test tree. No command line or PID leaves the helper.
if ($NativeOnly) {
    $proc = Get-Process -Id $MainProcess -ErrorAction Stop
    if ($proc.ProcessName -ne 'codex') {throw 'Test server not found'}
    $sockets = @(Get-NetTCPConnection -OwningProcess $MainProcess -State Established -ErrorAction SilentlyContinue)
    $peers = foreach ($conn in $sockets) {
        if ($conn.RemoteAddress -eq '127.0.0.1' -and $conn.RemotePort -eq $RuntimePort) {
            [pscustomobject]@{key="$($conn.RemotePort)-$($conn.LocalPort)";role='native'}
        }
    }
    [pscustomobject]@{
        matches=@($peers)
        direct443=@($sockets | Where-Object {$_.RemotePort -eq 443 -and $_.RemoteAddress -notin '::1','127.0.0.1'}).Count
    } | ConvertTo-Json -Depth 4 -Compress
    return
}
$apps = @(Get-CimInstance Win32_Process -Filter "Name='ChatGPT.exe' OR Name='codex.exe'" -Property ProcessId,ParentProcessId,CommandLine,Name,ExecutablePath)
$root = $apps | Where-Object { $_.ProcessId -eq $MainProcess -and $_.Name -eq 'ChatGPT.exe' } | Select-Object -First 1
if (!$root) {throw 'Test instance not found'}
$base = [System.IO.Path]::GetDirectoryName($root.ExecutablePath) + '\'
$tree = @{}
$nodes = @{}
$tree[$MainProcess] = 'app'
do {
    $count = $tree.Count
    foreach ($app in $apps) {
        $key = [int]$app.ProcessId
        if ($tree.ContainsKey($key) -or !$tree.ContainsKey([int]$app.ParentProcessId)) {continue}
        if (!$app.ExecutablePath -or !$app.ExecutablePath.StartsWith($base, [StringComparison]::OrdinalIgnoreCase)) {continue}
        if ($app.CommandLine -match 'node\.mojom\.NodeService') {$nodes[$key]=$true}
        $tree[$key] = if ($app.Name -eq 'codex.exe') {'native'}
            elseif ($app.CommandLine -match 'NetworkService') {'net'}
            elseif ($app.CommandLine -match '--type=renderer') {'renderer'}
            else {'utility'}
    }
} while ($tree.Count -gt $count)
$connections = @(Get-NetTCPConnection -State Established -ErrorAction Stop | Where-Object { $tree.ContainsKey([int]$_.OwningProcess) })
$sampleAt = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
$udpCount = $null
if ($CheckAll) {
    $udpCount = @(Get-NetUDPEndpoint -ErrorAction Stop | Where-Object { $tree.ContainsKey([int]$_.OwningProcess) }).Count
}
$matchesFound = foreach ($conn in $connections) {
    if ($conn.RemoteAddress -eq '127.0.0.1' -and $conn.RemotePort -in @($BrowserPort,$RuntimePort)) {
        [pscustomobject]@{key="$($conn.RemotePort)-$($conn.LocalPort)";role=$tree[[int]$conn.OwningProcess]}
    }
}
$direct = @($connections | Where-Object { $_.RemotePort -eq 443 -and $_.RemoteAddress -notin '::1','127.0.0.1' })
[pscustomobject]@{
    at=$sampleAt
    udp=$udpCount
    direct=@($connections | Where-Object { ![System.Net.IPAddress]::IsLoopback([System.Net.IPAddress]$_.RemoteAddress) }).Count
    directNode=@($connections | Where-Object { $nodes.ContainsKey([int]$_.OwningProcess) -and ![System.Net.IPAddress]::IsLoopback([System.Net.IPAddress]$_.RemoteAddress) }).Count
    matches=@($matchesFound)
    processCount=$tree.Count
    direct443=$direct.Count
    hasNetworkProcess=[bool]($tree.Values -contains 'net')
} | ConvertTo-Json -Depth 4 -Compress
