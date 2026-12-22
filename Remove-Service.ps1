[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
$hostFile=Join-Path $env:ProgramFiles 'Coroxy\Coroxy.Host.exe'
$regPath='HKLM:\SYSTEM\CurrentControlSet\Services\CoroxyMonitor'
$service=Get-ItemProperty -LiteralPath $regPath -ErrorAction SilentlyContinue
$sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
if(!$service){Write-Output 'Coroxy service is not installed.';return}
if($service.Type -ne 80 -or $service.ImagePath -ne ('"'+$hostFile+'" --service '+$sid)){throw 'Unknown service configuration.'}
if(!([Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)){throw 'Administrator approval is required.'}
$sc=Join-Path $env:SystemRoot 'System32\sc.exe'
foreach($instance in Get-Service -Name 'CoroxyMonitor_*' -ErrorAction SilentlyContinue){
    if($instance.Name -match '^CoroxyMonitor_[a-f0-9]+$' -and $instance.Status -eq 'Running'){Stop-Service -InputObject $instance}
}
& $sc delete CoroxyMonitor
if($LASTEXITCODE -ne 0){throw 'Service removal failed.'}
if(Test-Path -LiteralPath $hostFile){Remove-Item -LiteralPath $hostFile}
Write-Output 'Coroxy service removed. Statistics and user app preserved.'
