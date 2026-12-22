[CmdletBinding()]
param([ValidateSet('Launch','Start','Status')][string]$Action='Status')
$ErrorActionPreference='Stop'
[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)
$base=Join-Path $env:LOCALAPPDATA 'Coroxy'
$install=Join-Path $base 'App'
$data=Join-Path $base 'Data'
$state=Join-Path $data 'health.json'
$port=18765
$proxy='http://127.0.0.1:'+$port
$script:problem='연결 관리 명령을 완료하지 못했습니다.'
function Stop-CoroxyAction([string]$Message){
  $script:problem=$Message
  throw 'coroxy-action'
}
function Get-CoroxyAgent{
  if(!(Test-Path -LiteralPath $state)){return $null}
  try{
    $s=Get-Content -LiteralPath $state -Raw | ConvertFrom-Json
    if([Math]::Abs([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()-[long]$s.beat) -gt 12000){return $null}
    $p=Get-CimInstance Win32_Process -Filter "ProcessId=$([int]$s.pid) AND Name='Coroxy.Host.exe'" -Property ProcessId,CommandLine,ExecutablePath
    $expected=if($s.mode -eq 'service'){Join-Path $env:ProgramFiles 'Coroxy\Coroxy.Host.exe'}else{Join-Path $install 'Coroxy.Host.exe'}
    if(!$p -or $s.runtime -ne 'C#' -or $p.ExecutablePath -ne $expected){return $null}
    return $s
  }catch{return $null}
}
function Assert-CoroxyRelay {
  $s=Get-CoroxyAgent
  if(!$s -or !$s.regular){Stop-CoroxyAction '프록시가 준비되지 않았습니다. 사용자 수집기를 시작한 뒤 잠시 기다려 주세요.'}
  $listeners=@(Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue)
  if($listeners.Count -ne 1 -or $listeners[0].LocalAddress -ne '127.0.0.1'){Stop-CoroxyAction '로컬 프록시 포트를 확인하지 못했습니다.'}
  $worker=Get-CimInstance Win32_Process -Filter "ProcessId=$([int]$listeners[0].OwningProcess) AND Name='mitmdump.exe'"
  if(!$worker -or $worker.ExecutablePath -ne (Join-Path $install 'runtime\mitmdump.exe')){Stop-CoroxyAction '프록시 실행 파일이 다릅니다.'}
  if($worker.ProcessId -ne $s.regular -and $worker.ParentProcessId -ne $s.regular){Stop-CoroxyAction '프록시 프로세스가 다릅니다.'}
  $original=Get-CimInstance Win32_Process -Filter "ProcessId=$([int]$s.regular) AND Name='mitmdump.exe'"
  if(!$original -or $original.ParentProcessId -ne $s.pid -or !$original.CommandLine.Contains((Join-Path $install 'monitor\relay.py'))){Stop-CoroxyAction '수집기와 중계기 관계를 확인하지 못했습니다.'}
}
try {
  $live=Get-CoroxyAgent
  if($Action -eq 'Start'){
    if(!$live){Start-Process -FilePath (Join-Path $install 'Coroxy.Host.exe') -ArgumentList '--user' -WindowStyle Hidden -WorkingDirectory $install}
    Write-Output '수집기 시작을 요청했습니다.';return
  }
  if($Action -eq 'Status'){
    [pscustomobject]@{agent=[bool]$live;regular=[bool]$live.regular;proxy=$proxy;mode=$live.mode;runtime=$live.runtime}|ConvertTo-Json -Compress
    return
  }
  if($env:HTTPS_PROXY -or $env:HTTP_PROXY -or $env:ALL_PROXY -or $env:OPENAI_BASE_URL -or $env:SSLKEYLOGFILE -or $env:MITMPROXY_SSLKEYLOGFILE -or $env:NODE_TLS_REJECT_UNAUTHORIZED -eq '0'){Stop-CoroxyAction '외부 프록시나 다른 네트워크 설정이 있어 변경하지 않았습니다.'}
  $uri=[uri]'https://chatgpt.com/'
  $via=[Net.WebRequest]::GetSystemWebProxy().GetProxy($uri)
  if($via -and $via -ne $uri){Stop-CoroxyAction '이미 사용 중인 시스템 프록시가 있습니다.'}
  $cfg=(& (Join-Path $install 'monitor\verify.ps1') | ConvertFrom-Json)
  Assert-CoroxyRelay
  if(Get-Process -Name ChatGPT -ErrorAction SilentlyContinue){Stop-CoroxyAction '기존 창에서 작업 중일 수 있습니다. 작업을 마치고 ChatGPT를 트레이에서도 종료한 후 다시 실행해 주세요.'}
  $psi=[Diagnostics.ProcessStartInfo]::new($cfg.exe,('--proxy-server='+$proxy))
  $psi.UseShellExecute=$false
  $psi.WorkingDirectory=Split-Path -Parent $cfg.exe
  foreach($k in 'HTTPS_PROXY','HTTP_PROXY','ALL_PROXY'){$psi.EnvironmentVariables[$k]=$proxy}
  $psi.EnvironmentVariables['NO_PROXY']='localhost,127.0.0.1,::1'
  $psi.EnvironmentVariables['NODE_USE_ENV_PROXY']='1'
  $psi.EnvironmentVariables['NODE_USE_SYSTEM_CA']='1'
  [void][Diagnostics.Process]::Start($psi)
  Write-Output '기존 프로필로 ChatGPT를 시작했습니다.'
} catch {Write-Output $script:problem;exit 1}
