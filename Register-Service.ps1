[CmdletBinding()]
param([switch]$Elevated,[string]$OwnerSid,[string]$ExpectedHash,[int]$PausePid=0)
$ErrorActionPreference='Stop'
$sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$dir=Join-Path $env:LOCALAPPDATA 'Coroxy\App'
$source=Join-Path $dir 'Coroxy.Host.exe'
$dest=Join-Path $env:ProgramFiles 'Coroxy'
$binary=Join-Path $dest 'Coroxy.Host.exe'
$reg='HKLM:\SYSTEM\CurrentControlSet\Services\CoroxyMonitor'
$command='"'+$binary+'" --service '+$sid
$admin=([Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
function Assert-CoroxyTemplate {
    $r=Get-ItemProperty -LiteralPath $reg
    if($r.Type -ne 80 -or $r.Start -ne 2 -or $r.ImagePath -ne $command){throw 'Unexpected service configuration or account.'}
}
if(Test-Path -LiteralPath $reg){Assert-CoroxyTemplate}
foreach($path in @($dir,$source,$dest,$binary)){
    if((Test-Path -LiteralPath $path) -and ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'Unexpected service path link.'}
}
$hash=(Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
if(!$PausePid -and (Test-Path -LiteralPath $reg) -and (Test-Path -LiteralPath $binary) -and (Get-FileHash -LiteralPath $binary).Hash -eq $hash){
    Write-Output 'Service already up to date.'
    return
}
if(!$Elevated){
    $ps=Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $argsText='-NoLogo -NoProfile -NonInteractive -File "'+$PSCommandPath+'" -Elevated -OwnerSid '+$sid+' -ExpectedHash '+$hash+' -PausePid '+$PausePid
    $p=Start-Process -FilePath $ps -ArgumentList $argsText -Verb RunAs -WindowStyle Hidden -Wait -PassThru -WorkingDirectory $env:SystemRoot
    if($p.ExitCode -ne 0){throw "Service installation failed ($($p.ExitCode))."}
    if(!$PausePid){
        Assert-CoroxyTemplate
        if((Get-FileHash -LiteralPath $binary).Hash -ne $hash){throw 'Service host verification failed.'}
    }
    return
}
if(!$admin -or $sid -ne $OwnerSid -or $hash -ne $ExpectedHash){throw 'Service upgrade requires confirmation by the same user.'}
if($PausePid){
    Assert-CoroxyTemplate
    $instance=Get-CimInstance -ClassName Win32_Service -Filter "ProcessId=$PausePid" | Where-Object {$_.Name -match '^CoroxyMonitor_[a-f0-9]+$'}
    if(!$instance -or (Get-Process -Id $PausePid).Path -ne $binary){throw 'Unexpected service instance.'}
    Stop-Service -Name $instance.Name -ErrorAction Stop
    return
}
if(!(Test-Path -LiteralPath $dest)){[void][IO.Directory]::CreateDirectory($dest)}
if((Test-Path -LiteralPath $binary) -and !(Test-Path -LiteralPath $reg)){throw 'Unmanaged service file already exists.'}
$temp=Join-Path $dest ('Coroxy-'+[guid]::NewGuid().ToString('N')+'.new')
Copy-Item -LiteralPath $source -Destination $temp
if((Get-FileHash -LiteralPath $temp).Hash -ne $hash){throw 'Service payload mismatch.'}
if(Test-Path -LiteralPath $binary){[IO.File]::Replace($temp,$binary,[System.Management.Automation.Language.NullString]::Value)}
else{[IO.File]::Move($temp,$binary)}
if(!(Test-Path -LiteralPath $reg)){
    $sc=Join-Path $env:SystemRoot 'System32\sc.exe'
    $params='create CoroxyMonitor type= userown start= auto binPath= "\"'+$binary+'\" --service '+$sid+'" DisplayName= "Coroxy Monitor"'
    $created=Start-Process -FilePath $sc -WindowStyle Hidden -Wait -PassThru -ArgumentList $params
    if($created.ExitCode -ne 0){throw 'Service registration failed.'}
}
Assert-CoroxyTemplate
Write-Output 'CoroxyMonitor per-user template ready.'
