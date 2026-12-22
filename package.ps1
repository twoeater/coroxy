[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.IO.Compression,System.IO.Compression.FileSystem
$root=Join-Path $PSScriptRoot 'release\Coroxy'
$archive=Join-Path $PSScriptRoot 'release\Coroxy.zip'
$out=Join-Path $PSScriptRoot 'release\Coroxy-Setup-2.2.1-x64.exe'
$entries=Get-Content -LiteralPath (Join-Path $root 'runtime-files.json') -Raw |ConvertFrom-Json
$names=@('Coroxy.exe','Coroxy.Host.exe','Install.ps1','Manage.ps1','Register-Service.ps1','Remove-Service.ps1','runtime-files.json',
    'monitor/verify.ps1','monitor/relay.py','monitor/access.py','probe/forward_owner.py','probe/forward_events.py')
if(Test-Path -LiteralPath (Join-Path $root 'GUIDE.md') -PathType Leaf){$names+='GUIDE.md'}
$names+=@(Get-ChildItem -LiteralPath (Join-Path $root 'notices') -File -Filter '*.txt'|ForEach-Object {'notices/'+$_.Name})
foreach($entry in $entries){$names+='runtime/'+$entry.name}
$stream=[IO.File]::Open($archive,[IO.FileMode]::Create,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
try{
  $z=[IO.Compression.ZipArchive]::new($stream,[IO.Compression.ZipArchiveMode]::Create,$true)
  try{
    foreach($n in $names){
      if($n -match '[\\:]|^/|\.\.|\.mjs$|\.sqlite|\.pfx$|\.key$|\.cer$|\.sys$|\.p12$|\.jsonl$|\.toml$|node\.exe|__pycache__' -or ($n -like '*.pem' -and $n -ne 'runtime/_internal/certifi/cacert.pem')){throw 'Disallowed archive path.'}
      $f=Join-Path $root $n
      if((Get-Item -LiteralPath $f -Force).Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Unexpected link.'}
      [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($z,$f,$n,[IO.Compression.CompressionLevel]::Optimal)
    }
  }finally{$z.Dispose()}
}finally{$stream.Dispose()}
$fw=Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319'
$refs=@('WindowsBase','PresentationCore','PresentationFramework')|ForEach-Object {"/r:$fw\WPF\$_.dll"}
& (Join-Path $fw 'csc.exe') /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 @refs "/r:$fw\System.Xaml.dll" /r:System.IO.Compression.dll "/resource:$archive,Coroxy.zip" "/out:$out" (Join-Path $PSScriptRoot 'windows\Setup.cs')
if($LASTEXITCODE){throw 'Installer build failed.'}
$verify=Start-Process -FilePath $out -ArgumentList '--verify' -WindowStyle Hidden -PassThru -Wait
if($verify.ExitCode -ne 0){throw "Offline installer verification failed ($($verify.ExitCode))."}
[pscustomobject]@{File=$out;Entries=$names.Count;MiB=[math]::Round((Get-Item -LiteralPath $out).Length/1MB,2);Verified=$true}
