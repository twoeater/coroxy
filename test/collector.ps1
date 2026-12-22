[CmdletBinding()]
param([switch]$Compare,[switch]$Listeners,[switch]$Replay)
$ErrorActionPreference='Stop'
Push-Location (Split-Path -Parent $PSScriptRoot)
try{
  [void][IO.Directory]::CreateDirectory((Join-Path $PWD '.probe-tmp'))
  $compiler=Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
  & $compiler /nologo /codepage:65001 /platform:x64 /target:exe /define:COROXY_TEST /r:System.Web.Extensions.dll /out:.probe-tmp\cs-check.exe windows\Sql.cs windows\Stats.cs windows\History.cs windows\Collect.cs windows\Relay.cs windows\Data.cs windows\Trend.cs windows\ProbeReview.cs test\CollectorTests.cs
  if($LASTEXITCODE){throw 'Test build failed'}
  $flags=@()
  if($Compare){$flags+='--compare'}
  if($Listeners){$flags+='--listeners'}
  if($Replay){$flags+='--replay'}
  & .\.probe-tmp\cs-check.exe @flags
  if ($LASTEXITCODE){throw 'Collector checks failed'}
}finally{Pop-Location}
