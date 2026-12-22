[CmdletBinding()]
param([switch]$Preview)
$ErrorActionPreference='Stop'
Push-Location (Split-Path -Parent $PSScriptRoot)
$file=Join-Path ([IO.Path]::GetTempPath()) ('CoroxyTrend-'+[guid]::NewGuid().ToString('N')+'.exe')
try{
    $fw=Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319'
    $libs=@('WindowsBase','PresentationCore','PresentationFramework') | ForEach-Object {"/r:$fw\WPF\$_.dll"}
    & (Join-Path $fw 'csc.exe') /nologo /codepage:65001 /target:exe /platform:x64 @libs "/r:$fw\System.Xaml.dll" /resource:windows\Main.xaml,Main.xaml "/out:$file" windows\Data.cs windows\Trend.cs windows\TrendWindow.cs test\TrendTests.cs
    if($LASTEXITCODE){throw 'Chart test build failed'}
    $flags=@()
    if($Preview){$flags+=(New-Item -ItemType Directory -Path 'output' -Force).FullName}
    & $file @flags
    if($LASTEXITCODE){throw 'Chart tests failed'}
}finally{
    if(Test-Path -LiteralPath $file -PathType Leaf){Remove-Item -LiteralPath $file}
    Pop-Location
}
