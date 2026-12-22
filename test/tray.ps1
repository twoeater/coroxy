[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
Push-Location (Split-Path -Parent $PSScriptRoot)
$base=Join-Path ([IO.Path]::GetTempPath()) ('CoroxyTrayTest-'+[guid]::NewGuid().ToString('N'))
try{
    $fw=Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319'
    $libs=@('WindowsBase','PresentationCore','PresentationFramework') | ForEach-Object {"/r:$fw\WPF\$_.dll"}
    & (Join-Path $fw 'csc.exe') /nologo /codepage:65001 /target:exe /platform:x64 /define:COROXY_TEST @libs "/r:$fw\System.Xaml.dll" /r:System.Drawing.dll /r:System.Windows.Forms.dll /resource:windows\Main.xaml,Main.xaml "/out:$base.exe" windows\Tray.cs windows\TrayPrompt.cs test\TrayTests.cs
    if($LASTEXITCODE){throw 'Tray test build failed'}
    $child=Start-Process -FilePath "$base.exe" -WindowStyle Hidden -PassThru -RedirectStandardOutput "$base.out" -RedirectStandardError "$base.err"
    if(!$child.WaitForExit(30000)){$child.Kill();$child.WaitForExit();throw 'Tray test timeout'}
    $child.WaitForExit()
    Get-Content -Encoding UTF8 -LiteralPath "$base.out","$base.err"
    if($child.ExitCode){throw 'Tray tests failed'}
}finally{
    foreach($file in "$base.exe","$base.out","$base.err"){
        if(Test-Path -LiteralPath $file -PathType Leaf){Remove-Item -LiteralPath $file}
    }
    Pop-Location
}
