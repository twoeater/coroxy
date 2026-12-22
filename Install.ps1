[CmdletBinding()]
param([switch]$Service,[switch]$NoWindow,[switch]$Preflight)
$ErrorActionPreference='Stop'
[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)
$root=Join-Path $env:LOCALAPPDATA 'Coroxy'
$target=Join-Path $root 'App'
$dataPath=Join-Path $root 'Data'
$sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
if(([Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)){throw 'Start setup as a normal Windows user.'}
if(![Environment]::Is64BitProcess -or !(Test-Path -LiteralPath (Join-Path $env:SystemRoot 'System32\winsqlite3.dll'))){throw 'Windows x64 with Windows SQLite is required.'}
if($PSScriptRoot -eq $target){throw 'Run the Coroxy installer from outside the installed application.'}
$files=@('Coroxy.exe','Coroxy.Host.exe','probe\forward_owner.py','probe\forward_events.py','monitor\access.py','monitor\relay.py','monitor\verify.ps1','Manage.ps1','Install.ps1','Register-Service.ps1','Remove-Service.ps1','runtime-files.json')
if(Test-Path -LiteralPath (Join-Path $PSScriptRoot 'GUIDE.md') -PathType Leaf){$files+='GUIDE.md'}
$files+=@(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'notices') -File -Filter '*.txt'|ForEach-Object {Join-Path 'notices' $_.Name})
$entries=Get-Content -LiteralPath (Join-Path $PSScriptRoot 'runtime-files.json') -Raw | ConvertFrom-Json
foreach($e in $entries){
    if($e.name -match '[:\\]|\.\.|^/'){throw 'Invalid runtime filename.'}
    $rel=Join-Path 'runtime' $e.name
    if((Get-FileHash -LiteralPath (Join-Path $PSScriptRoot $rel)).Hash -ne $e.sha256){throw 'Bundled runtime checksum failed.'}
    $files+=$rel
}
foreach($f in $files){
    $source=Get-Item -LiteralPath (Join-Path $PSScriptRoot $f)
    if($source.PSIsContainer -or ($source.Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'Invalid setup file.'}
}
if($Preflight){
    $test=Start-Process -FilePath (Join-Path $PSScriptRoot 'runtime\mitmdump.exe') -ArgumentList '--version' -WindowStyle Hidden -PassThru -Wait
    if($test.ExitCode){throw 'Bundled mitmproxy check failed.'}
    Write-Output 'Verified offline package.'
    return
}
foreach($folder in @($root,$dataPath)){
    if(!(Test-Path -LiteralPath $folder)){[void][IO.Directory]::CreateDirectory($folder)}
    if((Get-Item -LiteralPath $folder -Force).Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Unexpected installation link.'}
}
if(Test-Path -LiteralPath $target){
    if(((Get-Item -LiteralPath $target -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -or !(Test-Path -LiteralPath (Join-Path $target 'Coroxy.Host.exe'))){throw 'Unrecognized application directory.'}
}
$acl=[Security.AccessControl.DirectorySecurity]::new()
$acl.SetAccessRuleProtection($true,$false)
foreach($account in @($sid,'S-1-5-18')){
    $trustee=[Security.Principal.SecurityIdentifier]::new($account)
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($trustee,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
}
$dataPath=Join-Path $root 'Data'
function Test-CoroxyDataAccess {
    $current=Get-Acl -LiteralPath $dataPath
    $rules=@($current.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier]))
    if(!$current.AreAccessRulesProtected -or $rules.Count -ne 2){return $false}
    foreach($account in @($sid,'S-1-5-18')){
        $match=@($rules | Where-Object {$_.IdentityReference.Value -eq $account -and $_.AccessControlType -eq 'Allow' -and
            $_.FileSystemRights -eq 'FullControl' -and $_.InheritanceFlags -eq 'ContainerInherit,ObjectInherit' -and
            $_.PropagationFlags -eq 'None' -and !$_.IsInherited})
        if($match.Count -ne 1){return $false}
    }
    return $true
}
if(!(Test-CoroxyDataAccess)){
    $dir=Get-Item -LiteralPath $dataPath
    if($PSVersionTable.PSEdition -eq 'Core'){[IO.FileSystemAclExtensions]::SetAccessControl($dir,$acl)}
    else{$dir.SetAccessControl($acl)}
    if(!(Test-CoroxyDataAccess)){throw 'Unable to protect the statistics directory.'}
}

$settings=& (Join-Path $PSScriptRoot 'monitor\verify.ps1') -Prepare | ConvertFrom-Json
if(!$settings.cli -or !$settings.sid){throw 'Desktop app or certificate unavailable.'}
$health=Join-Path $dataPath 'health.json'
$flag=Join-Path $dataPath 'stop-agent'
$servicePath=Join-Path $env:ProgramFiles 'Coroxy\Coroxy.Host.exe'
$reg='HKLM:\SYSTEM\CurrentControlSet\Services\CoroxyMonitor'
if(Test-Path -LiteralPath $reg){$Service=$true}
$identifier=[guid]::NewGuid().ToString('N')
$stage=Join-Path $root ('Staging-'+$identifier)
$previous=Join-Path $root ('Previous-'+$identifier)
function Assert-CoroxyIdle {
    $check=Start-Process -FilePath (Join-Path $PSScriptRoot 'Coroxy.Host.exe') -ArgumentList '--idle' -WindowStyle Hidden -PassThru -Wait
    if($check.ExitCode){throw 'COROXY_BUSY'}
}
function Stop-CoroxyCollector {
    if(!(Test-Path -LiteralPath $health)){return}
    $h=Get-Content -LiteralPath $health -Raw|ConvertFrom-Json
    $proc=Get-Process -Id ([int]$h.pid) -ErrorAction SilentlyContinue
    if(!$proc){return}
    if($h.mode -eq 'service'){
        if($proc.Path -eq $servicePath){$instance=$proc}
        else{
            $info=Get-CimInstance Win32_Process -Filter "ProcessId=$([int]$h.pid)"
            $instance=Get-Process -Id $info.ParentProcessId
        }
        if(!$Service -or $instance.Path -ne $servicePath){throw 'Unexpected service owner.'}
        & (Join-Path $PSScriptRoot 'Register-Service.ps1') -PausePid $instance.Id
        if(!$instance.WaitForExit(10000)){throw 'Service is busy.'}
        return
    }
    $runner=Join-Path $target 'Coroxy.Host.exe'
    if($proc.Path -eq $runner){$parent=$proc}
    else{
        # Migrate a running 1.x user collector only if it belongs to this installation.
        $info=Get-CimInstance Win32_Process -Filter "ProcessId=$([int]$h.pid)"
        if(!$info.CommandLine.Contains((Join-Path $target 'monitor\agent.mjs'))){throw 'Unexpected legacy process.'}
        $parent=Get-Process -Id $info.ParentProcessId
        if($parent.Path -ne $runner){throw 'Unexpected legacy host.'}
    }
    if((Test-Path -LiteralPath $flag) -and ((Get-Item -LiteralPath $flag -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'Unexpected control link.'}
    [IO.File]::WriteAllText($flag,[string]$proc.Id,[Text.UTF8Encoding]::new($false))
    try{if(!$parent.WaitForExit(12000)){throw 'Collector is busy.'}}
    finally{if([IO.File]::ReadAllText($flag) -eq [string]$proc.Id){[IO.File]::WriteAllText($flag,'completed')}}
}
function Start-CoroxyCollector {
    Start-Process -FilePath (Join-Path $target 'Coroxy.Host.exe') -ArgumentList '--user' -WindowStyle Hidden -WorkingDirectory $target
}
function Test-CoroxyReady {
    for($i=0;$i -lt 100;$i++){
        Start-Sleep -Milliseconds 250
        try{
            $s=Get-Content -LiteralPath $health -Raw | ConvertFrom-Json
            if($s.runtime -eq 'C#' -and $s.regular -and (Get-Process -Id $s.pid).Path -eq (Join-Path $target 'Coroxy.Host.exe')){return $true}
        }catch{}
    }
    return $false
}
Assert-CoroxyIdle
foreach($file in $files){
    $dst=Join-Path $stage $file
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dst))
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $dst
}
Assert-CoroxyIdle
$windows=@(Get-Process -Name Coroxy -ErrorAction SilentlyContinue|Where-Object {$_.Path -eq (Join-Path $target 'Coroxy.exe')})
foreach($ui in $windows){
    # A tray window has no MainWindowHandle. Only signal the installed UI selected above.
    $signal=$null
    if([Threading.EventWaitHandle]::TryOpenExisting(('Local\Coroxy.Monitor.Update.'+$ui.Id),[ref]$signal)){
        try{[void]$signal.Set()}finally{$signal.Dispose()}
    }elseif(!$ui.HasExited){
        [void]$ui.CloseMainWindow()
    }
    if(!$ui.WaitForExit(5000)){throw 'Close the Coroxy dashboard before updating.'}
}
# Move only direct children of the validated per-user install directory.
function Switch-CoroxyFolder([string]$From,[string]$To){
    $sourcePath=(Resolve-Path -LiteralPath $From).ProviderPath
    $destinationPath=[IO.Path]::GetFullPath($To)
    if($sourcePath -ne [IO.Path]::GetFullPath($From) -or
        (Split-Path -Parent $sourcePath) -ne $root -or (Split-Path -Parent $destinationPath) -ne $root -or
        $sourcePath -notin @($stage,$target,$previous) -or $destinationPath -notin @($stage,$target,$previous) -or
        ((Get-Item -LiteralPath $sourcePath).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        (Test-Path -LiteralPath $destinationPath)){throw 'Unexpected upgrade directory.'}
    Move-Item -LiteralPath $sourcePath -Destination $destinationPath
}
$stopped=$false
$swapped=$false
try{
    Stop-CoroxyCollector
    $stopped=$true
    if(Test-Path -LiteralPath $target){Switch-CoroxyFolder $target $previous}
    Switch-CoroxyFolder $stage $target
    $swapped=$true
    Start-CoroxyCollector
    if(!(Test-CoroxyReady)){throw 'COROXY_START_FAILED'}
}catch{
    if($stopped -and (Test-Path -LiteralPath $previous)){
        if($swapped){Stop-CoroxyCollector;Switch-CoroxyFolder $target $stage}
        Switch-CoroxyFolder $previous $target
        Start-CoroxyCollector
    }
    if($windows.Count -and (Test-Path -LiteralPath (Join-Path $target 'Coroxy.exe'))){Start-Process -FilePath (Join-Path $target 'Coroxy.exe') -WorkingDirectory $target}
    throw
}
$shell=New-Object -ComObject WScript.Shell
function New-CoroxyShortcut([string]$Name,[string]$Arguments){
    $dest=Join-Path ([Environment]::GetFolderPath('DesktopDirectory')) ($Name+'.lnk')
    $shortcut=$shell.CreateShortcut($dest)
    if((Test-Path -LiteralPath $dest) -and $shortcut.TargetPath -ne (Join-Path $target 'Coroxy.exe')){return}
    $shortcut.TargetPath=Join-Path $target 'Coroxy.exe'
    $shortcut.WorkingDirectory=$target
    $shortcut.Arguments=$Arguments
    $shortcut.Save()
}
New-CoroxyShortcut 'Coroxy' ''
New-CoroxyShortcut 'ChatGPT via Coroxy' '--launch'
if(!$NoWindow){Start-Process -FilePath (Join-Path $target 'Coroxy.exe') -WorkingDirectory $target}
if($Service){
    try{& (Join-Path $target 'Register-Service.ps1')}
    catch{Write-Output 'COROXY_SERVICE_PENDING';exit 12}
}
Write-Output 'Coroxy 2.2.3 installation ready.'
