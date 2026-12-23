[CmdletBinding()]
param([string]$MitmBin=(Join-Path $env:ProgramFiles 'mitmproxy\bin'),[switch]$Package)
$ErrorActionPreference='Stop'
Push-Location $PSScriptRoot
try{
 $fw=Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319'
 $csc=Join-Path $fw 'csc.exe'
 $out=Join-Path $PSScriptRoot 'release\Coroxy'
 [void](New-Item -Path $out -ItemType Directory -Force)
 $options=@('/nologo','/codepage:65001','/target:winexe','/platform:x64','/optimize+','/nowarn:0618')
 $libs=@('WindowsBase','PresentationCore','PresentationFramework') | ForEach-Object {"/r:$fw\WPF\$_.dll"}
 & $csc @options @libs "/r:$fw\System.Xaml.dll" '/r:System.Web.Extensions.dll' '/r:System.Drawing.dll' '/r:System.Windows.Forms.dll' '/resource:windows\Main.xaml,Main.xaml' "/out:$out\Coroxy.exe" 'windows\Monitor.cs' 'windows\Tray.cs' 'windows\TrayPrompt.cs' 'windows\TrayDialog.cs' 'windows\Trend.cs' 'windows\TrendWindow.cs' 'windows\Data.cs' 'windows\ProbeReview.cs' 'windows\Sql.cs' 'windows\Stats.cs' 'windows\History.cs' 'windows\Collect.cs'
 if ($LASTEXITCODE) {throw 'WPF build failed'}
 & $csc @options "/r:$fw\System.ServiceProcess.dll" '/r:System.Web.Extensions.dll' "/out:$out\Coroxy.Host.exe" 'windows\Host.cs' 'windows\Agent.cs' 'windows\Relay.cs' 'windows\Collect.cs' 'windows\Sql.cs' 'windows\Stats.cs' 'windows\History.cs'
 if ($LASTEXITCODE) {throw 'Service build failed'}
 foreach ($dir in @('probe','monitor')){[void](New-Item -Path (Join-Path $out $dir) -ItemType Directory -Force)}
 $manifest=Get-Content -LiteralPath '.\runtime-files.json' -Raw|ConvertFrom-Json
 $runtime=Join-Path $out 'runtime'
 foreach($entry in $manifest){
    if($entry.name -match '\\|\.\.|:|^/'){throw 'Invalid runtime path'}
    $src=Join-Path $MitmBin $entry.name
    $dst=Join-Path $runtime $entry.name
    if((Get-FileHash -LiteralPath $src).Hash -ne $entry.sha256){throw "Expected mitmproxy 12.3.2 x64. Runtime mismatch at $($entry.name)"}
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dst))
    if(!(Test-Path -LiteralPath $dst) -or (Get-FileHash -LiteralPath $dst).Hash -ne $entry.sha256){Copy-Item -LiteralPath $src -Destination $dst -Force}
 }
 [void][IO.Directory]::CreateDirectory((Join-Path $out 'notices'))
 # A source checkout can fetch the same pinned third-party licenses as an offline build.
 $licenses=Get-Content -LiteralPath '.\build-notices.json' -Raw | ConvertFrom-Json
 foreach($item in $licenses){
   if($item.path -like 'unix/*'){continue}
   if($item.path -notmatch '^notices/[\w-]+\.txt$'){throw 'Invalid notice path'}
   $dest=Join-Path $out $item.path
   $source=Join-Path $PSScriptRoot $item.path
   if (Test-Path -LiteralPath $source -PathType Leaf) {
     $bytes=[IO.File]::ReadAllBytes($source)
   } elseif ((Test-Path -LiteralPath $dest -PathType Leaf) -and (Get-FileHash -LiteralPath $dest).Hash -eq $item.sha256) {
     continue
   } else {
     $url='https://raw.githubusercontent.com/'+$item.upstream
     $bytes=(Invoke-WebRequest -UseBasicParsing -Uri $url -TimeoutSec 45).RawContentStream.ToArray()
   }
   $stream=[IO.MemoryStream]::new($bytes,$false)
   try {
     if((Get-FileHash -InputStream $stream).Hash -ne $item.sha256){throw "License checksum failed for $($item.path)"}
   } finally {$stream.Dispose()}
   [IO.File]::WriteAllBytes($dest,$bytes)
 }
 $copyList=@('probe\forward_owner.py','probe\forward_events.py','monitor\access.py','monitor\relay.py','monitor\verify.ps1','Manage.ps1','Install.ps1','Register-Service.ps1','Remove-Service.ps1','runtime-files.json')
 Copy-Item -LiteralPath '.\LICENSE' -Destination (Join-Path $out 'notices\Coroxy.txt') -Force
 Copy-Item -LiteralPath '.\THIRD_PARTY_NOTICES.md' -Destination (Join-Path $out 'notices\README.txt') -Force
 if(Test-Path -LiteralPath 'GUIDE.md' -PathType Leaf){$copyList+='GUIDE.md'}
 foreach ($file in $copyList){
   if (Test-Path -LiteralPath $file -PathType Leaf){
     $target=Join-Path $out $file
     if($file.EndsWith('.ps1')){[IO.File]::WriteAllText($target,[IO.File]::ReadAllText((Join-Path $PSScriptRoot $file)),[Text.UTF8Encoding]::new($true))}
     else{Copy-Item -LiteralPath $file -Destination $target -Force}
   }else{throw "Missing $file"}
 }
 Write-Output "Built $out"
 if($Package){& (Join-Path $PSScriptRoot 'package.ps1')}
} finally{Pop-Location}
