$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
foreach($relative in @('Manage.ps1','release\Coroxy\Manage.ps1')){
    $scriptPath=Join-Path $root $relative
    $command=Get-Command -Name $scriptPath -CommandType ExternalScript
    $actions=$command.Parameters['Action'].Attributes | Where-Object {$_ -is [Management.Automation.ValidateSetAttribute]}
    if(($actions.ValidValues | Sort-Object) -join ',' -ne 'Launch,Start,Status'){throw "Unexpected management actions in $relative"}
    $status=& $scriptPath -Action Status | ConvertFrom-Json
    if(($status.PSObject.Properties.Name | Sort-Object) -join ',' -ne 'agent,mode,proxy,regular,runtime'){throw "Unexpected proxy status in $relative"}
    if($status.proxy -ne 'http://127.0.0.1:18765' -or $status.regular -isnot [bool]){throw "Unexpected forward proxy in $relative"}
}
Write-Output 'PASS | forward proxy address, status fields and supported actions'
