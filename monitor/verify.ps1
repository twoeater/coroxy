param([switch]$Prepare)
$ErrorActionPreference='Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$pkg=Get-AppxPackage -Name OpenAI.Codex | Select-Object -First 1
if (!$pkg) { throw 'No desktop package' }
$app=Join-Path $pkg.InstallLocation 'app\ChatGPT.exe'
$cli=Join-Path $pkg.InstallLocation 'app\resources\codex.exe'
$appRoot=Split-Path -Parent $PSScriptRoot
$mitm=Join-Path $appRoot 'runtime\mitmdump.exe'
foreach ($path in @($app,$cli)) {
    if ((Get-AuthenticodeSignature -LiteralPath $path).Status -ne 'Valid') {throw 'Invalid app signature'}
}
if (!(Test-Path -LiteralPath $mitm -PathType Leaf)) {throw 'No mitmdump'}
$data=Join-Path $env:LOCALAPPDATA 'Coroxy\Data'
$private=Join-Path $data 'Proxy'
$legacy=Join-Path $env:USERPROFILE '.mitmproxy'
function Test-CoroxyCA([string]$Folder){
    $file=Join-Path $Folder 'mitmproxy-ca-cert.cer'
    if(!(Test-Path -LiteralPath $file -PathType Leaf) -or !(Test-Path -LiteralPath (Join-Path $Folder 'mitmproxy-ca.pem') -PathType Leaf)){return $false}
    try{
        $ca=[System.Security.Cryptography.X509Certificates.X509Certificate2]::new($file)
        return (Test-Path -LiteralPath "Cert:\CurrentUser\Root\$($ca.Thumbprint)") -and $ca.NotAfter -gt (Get-Date)
    }catch{return $false}finally{if($ca){$ca.Dispose()}}
}
$confdir=$private
if(!(Test-Path -LiteralPath $private) -and (Test-Path -LiteralPath (Join-Path $data 'identity.bin')) -and (Test-CoroxyCA $legacy)){
    $confdir=$legacy
}
if(Test-Path -LiteralPath $confdir){
    if((Get-Item -LiteralPath $confdir -Force).Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Unexpected proxy link'}
    foreach($name in @('config.yaml','config.yml')){if(Test-Path -LiteralPath (Join-Path $confdir $name)){throw 'External proxy configuration found'}}
}
if($Prepare -and $confdir -eq $private -and !(Test-CoroxyCA $private)){
    Add-Type -AssemblyName PresentationFramework
    $message="이 PC에서 Coroxy 전용 인증서를 만들고 현재 Windows 계정의 신뢰할 수 있는 루트에 등록합니다.$([Environment]::NewLine)$([Environment]::NewLine)HTTPS 통계 분석에 필요합니다. 이 계정의 다른 앱도 이 인증서를 신뢰하므로 개인 키를 공유하지 마세요. 시스템 프록시 설정은 바꾸지 않습니다.$([Environment]::NewLine)$([Environment]::NewLine)계속하시겠습니까?"
    if([Windows.MessageBox]::Show($message,'Coroxy · 인증서 등록','YesNo','Warning','No') -ne 'Yes'){throw 'Certificate registration cancelled'}
    if(!(Test-Path -LiteralPath $private)){[void][IO.Directory]::CreateDirectory($private)}
    foreach($file in Get-ChildItem -LiteralPath $private -Force){
        if($file.Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Unexpected certificate link'}
    }
    $psi=[Diagnostics.ProcessStartInfo]::new($mitm,('--set "confdir='+$private+'" --options'))
    $psi.WorkingDirectory=$appRoot
    $psi.UseShellExecute=$false
    $psi.CreateNoWindow=$true
    $psi.RedirectStandardOutput=$true
    $p=[Diagnostics.Process]::Start($psi)
    try{[void]$p.StandardOutput.ReadToEnd();$p.WaitForExit();if($p.ExitCode){throw 'Certificate initialization failed'}}finally{$p.Dispose()}
    $issued=[System.Security.Cryptography.X509Certificates.X509Certificate2]::new((Join-Path $private 'mitmproxy-ca-cert.cer'))
    $trust=[System.Security.Cryptography.X509Certificates.X509Store]::new('Root','CurrentUser')
    try{
        $trust.Open([System.Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
        $trust.Add($issued)
        [IO.File]::WriteAllText((Join-Path $data 'proxy-thumbprint'),$issued.Thumbprint)
    }finally{$trust.Close();$issued.Dispose()}
}
if(!(Test-CoroxyCA $confdir)){throw 'Coroxy CA is missing or not trusted by this user'}
$public=Join-Path $confdir 'mitmproxy-ca-cert.cer'
$cert=[System.Security.Cryptography.X509Certificates.X509Certificate2]::new($public)
try {
    $root=Get-Item -LiteralPath "Cert:\CurrentUser\Root\$($cert.Thumbprint)" -ErrorAction Stop
    if (!$root -or $cert.NotAfter -le (Get-Date) -or $cert.NotBefore -gt (Get-Date) -or
        [Convert]::ToBase64String($root.RawData) -ne [Convert]::ToBase64String($cert.RawData)) {throw 'Untrusted or expired local proxy'}
} finally {if($root){$root.Dispose()};$cert.Dispose()}
[pscustomobject]@{sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value;exe=$app;cli=$cli;mitm=$mitm;confdir=$confdir} | ConvertTo-Json -Compress
