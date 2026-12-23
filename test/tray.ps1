[CmdletBinding()]
param([switch]$Preview)
$ErrorActionPreference='Stop'
Push-Location (Split-Path -Parent $PSScriptRoot)
$base=Join-Path ([IO.Path]::GetTempPath()) ('CoroxyTrayTest-'+[guid]::NewGuid().ToString('N'))
try{
    $fw=Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319'
    $libs=@('WindowsBase','PresentationCore','PresentationFramework') | ForEach-Object {"/r:$fw\WPF\$_.dll"}
    & (Join-Path $fw 'csc.exe') /nologo /codepage:65001 /target:exe /platform:x64 /define:COROXY_TEST @libs "/r:$fw\System.Xaml.dll" /r:System.Drawing.dll /r:System.Windows.Forms.dll /resource:windows\Main.xaml,Main.xaml "/out:$base.exe" windows\Tray.cs windows\TrayPrompt.cs windows\TrayDialog.cs test\TrayTests.cs
    if($LASTEXITCODE){throw 'Tray test build failed'}
    if($Preview){[void](New-Item -ItemType Directory -Path 'output' -Force)}
    foreach($phase in 'initial','restart'){
        $flags=@($phase)
        if($Preview){$flags+='preview'}
        $child=Start-Process -FilePath "$base.exe" -ArgumentList $flags -WorkingDirectory $PWD.Path -WindowStyle Hidden -PassThru -RedirectStandardOutput "$base.out" -RedirectStandardError "$base.err"
        if(!$child.WaitForExit(30000)){$child.Kill();$child.WaitForExit();throw 'Tray test timeout'}
        $child.WaitForExit()
        Get-Content -Encoding UTF8 -LiteralPath "$base.out","$base.err"
        if($child.ExitCode){throw "Tray tests failed at $phase"}
    }
}finally{
    foreach($file in "$base.exe","$base.out","$base.err","$base\window.ini","$base\probe-window.ini"){
        if(Test-Path -LiteralPath $file -PathType Leaf){Remove-Item -LiteralPath $file}
    }
    if((Test-Path -LiteralPath $base -PathType Container) -and !(Get-ChildItem -LiteralPath $base -Force)){[IO.Directory]::Delete($base,$false)}
    Pop-Location
}
