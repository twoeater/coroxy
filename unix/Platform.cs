using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace Coroxy;

static class Platform {
    public static readonly bool Mac=OperatingSystem.IsMacOS();
    public static readonly string Home=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public static readonly string Root=AppContext.BaseDirectory.TrimEnd('/');
    public static readonly string Resources=Mac?Path.GetFullPath(Path.Combine(Root,"../Resources")):Root;
    public static readonly string Executable=Environment.ProcessPath;
    public static readonly string Mitm=Mac?Path.Combine(Resources,"Proxy/mitmproxy.app/Contents/MacOS/mitmdump"):Path.Combine(Root,"runtime/mitmdump");
    public static readonly string Folder=Path.Combine(Home,Mac?"Library/Application Support/Coroxy":".local/share/coroxy");
    public static readonly string Db=Path.Combine(Folder,"coroxy.sqlite");
    public static readonly string Codex=Path.GetFullPath(Environment.GetEnvironmentVariable("CODEX_HOME")??Path.Combine(Home,".codex"));
    public static readonly string Proxy=Path.Combine(Folder,"Proxy"), Cert=Path.Combine(Proxy,"mitmproxy-ca-cert.pem");
    public const int ProxyPort=18765;
    public static readonly string Forward="http://127.0.0.1:"+ProxyPort;
    static readonly string Service=Path.Combine(Home,Mac?"Library/LaunchAgents/local.coroxy.monitor.plist":".config/systemd/user/coroxy.service");
    public static bool Enabled=>File.Exists(Service)&&File.ReadAllText(Service).Contains("Coroxy managed");
    [DllImport("libc")] internal static extern uint geteuid();
    [DllImport("libc")] internal static extern uint umask(uint mask);
    public static void Init(){
        NativeLibrary.SetDllImportResolver(typeof(Sql).Assembly,(name,a,search)=>name=="winsqlite3.dll"?
            NativeLibrary.Load(Mac?"/usr/lib/libsqlite3.dylib":"libsqlite3.so.0"):IntPtr.Zero);
        if(geteuid()==0)throw new InvalidOperationException("일반 사용자 계정으로 실행하세요.");
        umask(0x3f);
    }
    public static void Private(string path){
        if(new DirectoryInfo(path).LinkTarget!=null)throw new IOException("Unexpected data link.");
        Directory.CreateDirectory(path);
        if(!OperatingSystem.IsWindows())File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
    }
    public static void Write(string path,string value){
        if(new FileInfo(path).LinkTarget!=null)throw new IOException("Unexpected file link.");
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{
            using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                stream.Write(Encoding.UTF8.GetBytes(value));stream.Flush(true);
            }
            File.Move(temp,path,true);
        }finally{if(File.Exists(temp))File.Delete(temp);}
    }
    public static ProcessStartInfo ProcessInfo(string exe,params string[] args){
        var info=new ProcessStartInfo(exe){UseShellExecute=false};
        foreach(string arg in args)info.ArgumentList.Add(arg);
        return info;
    }
    public static int Run(ProcessStartInfo info,int timeout=20000){
        info.RedirectStandardError=info.RedirectStandardOutput=true;
        using var child=Process.Start(info);
        child.BeginErrorReadLine();child.BeginOutputReadLine();
        if(!child.WaitForExit(timeout)){child.Kill(true);return -1;}
        return child.ExitCode;
    }
    public static string Real(string path){
        if(!File.Exists(path))return null;
        return (new FileInfo(path).ResolveLinkTarget(true)?.FullName??Path.GetFullPath(path));
    }
    static IEnumerable<string> AppDirs()=>new[]{"/Applications",Path.Combine(Home,"Applications")};
    public static IEnumerable<string> Bundles()=>AppDirs().SelectMany(d=>new[]{"ChatGPT.app","Codex.app"}.Select(n=>Path.Combine(d,n,"Contents"))).Where(Directory.Exists);
    public static IEnumerable<string> Apps(){
        if(Mac)return Bundles().SelectMany(b=>new[]{"MacOS/ChatGPT","MacOS/Codex"}.Select(n=>Path.Combine(b,n))).Where(File.Exists);
        return new[]{"/opt/ChatGPT/chatgpt","/opt/ChatGPT/ChatGPT","/opt/chatgpt/chatgpt","/opt/codex/codex","/opt/Codex/codex",
          "/usr/lib/chatgpt/ChatGPT","/usr/bin/chatgpt","/usr/lib/chatgpt/chatgpt","/usr/bin/chatgpt-desktop",Path.Combine(Home,".local/bin/chatgpt")}.Where(File.Exists);
    }
    public static IEnumerable<string> Cli(){
        foreach(var path in new[]{Path.Combine(Home,".local/bin/codex"),Path.Combine(Home,".codex/bin/codex"),"/opt/homebrew/bin/codex","/usr/local/bin/codex","/usr/bin/codex","/usr/lib/chatgpt/resources/codex","/opt/ChatGPT/resources/codex","/opt/chatgpt/resources/codex","/opt/Codex/resources/codex"}.Concat(Bundles().Select(b=>Path.Combine(b,"Resources/codex")))){
            if(File.Exists(path))yield return path;
        }
    }
    public static string Clients(){
        var cli=Cli().Select(Real).Where(p=>p!=null).ToHashSet();
        foreach(var file in cli.ToArray()){
            if(!file.EndsWith("/bin/codex.js",StringComparison.Ordinal))continue;
            var modules=Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file),"../.."));
            string arch=RuntimeInformation.ProcessArchitecture==Architecture.Arm64?"arm64":"x64";
            string os=Mac?"darwin":"linux";
            string triple=(arch=="x64"?"x86_64":"aarch64")+(Mac?"-apple-darwin":"-unknown-linux-musl");
            foreach(string sub in new[]{"codex/vendor","codex-"+os+"-"+arch+"/vendor","codex/node_modules/@openai/codex-"+os+"-"+arch+"/vendor"}){
                var native=Real(Path.Combine(modules,sub,triple,"codex/codex"));
                if(native!=null)cli.Add(native);
            }
        }
        return JsonSerializer.Serialize(new{cli,app=Apps().Select(Real).Distinct(),bundles=Bundles()});
    }
    public static Row Health(){
        try{return Row.Parse(File.ReadAllText(Path.Combine(Folder,"health.json")));}catch{return new Row();}
    }
    public static bool Active(Row r){
        int pid=(int)(r.N("pid")??0);
        if(pid<2||Math.Abs(Stats.Time()-(r.N("beat")??0))>15000)return false;
        try{using var p=Process.GetProcessById(pid);return !p.HasExited;}catch{return false;}
    }
    public static bool Ready(){var r=Health();return Active(r)&&r.Yes("regular")&&File.Exists(Cert);}
    public static void Ensure(){
        if(Active(Health()))return;
        if(Enabled&&!Mac&&Run(ProcessInfo("/usr/bin/systemctl","--user","start","coroxy.service"))==0)return;
        if(Enabled&&Mac&&Run(ProcessInfo("/bin/launchctl","kickstart","gui/"+geteuid()+"/local.coroxy.monitor"))==0)return;
        var info=ProcessInfo(Executable,"--agent");
        info.WorkingDirectory=Folder;
        Process.Start(info)?.Dispose();
    }
    public static void ServiceToggle(){
        if(File.Exists(Service)&&!Enabled)throw new IOException("기존 서비스 파일을 보존했습니다.");
        if(Enabled){
            if(!Mac&&Run(ProcessInfo("/usr/bin/systemctl","--user","disable","coroxy.service"))!=0)throw new IOException("systemd 상태를 확인하세요.");
            File.Delete(Service);
            if(!Mac)Run(ProcessInfo("/usr/bin/systemctl","--user","daemon-reload"));
            return;
        }
        if(Mac){
            if(Executable.Contains("/AppTranslocation/")||Executable.StartsWith("/Volumes/"))throw new IOException("Coroxy.app을 응용 프로그램 폴더로 옮긴 뒤 다시 실행하세요.");
            Write(Service,"<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<!-- Coroxy managed -->\n<plist version=\"1.0\"><dict>"+
                "<key>Label</key><string>local.coroxy.monitor</string><key>ProgramArguments</key><array><string>"+
                SecurityElement.Escape(Executable)+"</string><string>--agent</string><string>--service</string></array>"+
                "<key>RunAtLoad</key><true/><key>KeepAlive</key><dict><key>SuccessfulExit</key><false/></dict>"+
                "<key>ThrottleInterval</key><integer>10</integer></dict></plist>\n");
        }else{
            if(!File.Exists("/usr/bin/systemctl")||!Regex.IsMatch(Executable,@"^/[A-Za-z0-9_./-]+$"))throw new IOException("표준 설치 경로와 사용자 systemd가 필요합니다.");
            Write(Service,"# Coroxy managed\n[Unit]\nDescription=Coroxy local monitor\nAfter=network.target\n[Service]\nType=simple\nExecStart="+Executable+" --agent --service\nRestart=on-failure\nRestartSec=5\nUMask=0077\nNoNewPrivileges=true\n[Install]\nWantedBy=default.target\n");
            if(Run(ProcessInfo("/usr/bin/systemctl","--user","daemon-reload"))!=0||
               Run(ProcessInfo("/usr/bin/systemctl","--user","enable","coroxy.service"))!=0){
                File.Delete(Service);throw new IOException("사용자 systemd 서비스를 등록할 수 없습니다.");
            }
        }
    }
    public static void Attach(ProcessStartInfo p,bool desktop){
        if(!Ready())throw new IOException("프록시가 준비되면 다시 시도하세요.");
        if(p.Environment.ContainsKey("CODEX_CA_CERTIFICATE")||p.Environment.ContainsKey("NODE_EXTRA_CA_CERTS"))
            throw new IOException("기존 인증서 설정이 있어 실행을 보류했습니다.");
        foreach(string k in new[]{"HTTPS_PROXY","HTTP_PROXY","ALL_PROXY","https_proxy","http_proxy","all_proxy"})
            if(p.Environment.TryGetValue(k,out string value)&&!String.IsNullOrEmpty(value)&&value!=Forward)
                throw new IOException("기존 프록시가 설정되어 있습니다.");
        p.Environment["CODEX_CA_CERTIFICATE"]=Cert;
        p.Environment["HTTPS_PROXY"]=p.Environment["HTTP_PROXY"]=p.Environment["ALL_PROXY"]=Forward;
        p.Environment["NO_PROXY"]="127.0.0.1,localhost,::1";
        if(desktop){
            p.Environment["NODE_EXTRA_CA_CERTS"]=Cert;
            p.Environment["NODE_USE_ENV_PROXY"]="1";
        }
    }
    public static int LaunchCli(string[] args){
        Ensure();
        for(int n=0;n<100&&!Ready();n++)Thread.Sleep(180);
        string exe=Cli().FirstOrDefault()??throw new IOException("Codex CLI를 찾을 수 없습니다.");
        var p=ProcessInfo(exe,args);
        Attach(p,false);
        using var proc=Process.Start(p);proc.WaitForExit();return proc.ExitCode;
    }
    public static void LaunchDesktop(){
        string exe=Apps().FirstOrDefault()??throw new IOException("설치된 ChatGPT 또는 Codex 앱을 찾을 수 없습니다.");
        var p=ProcessInfo(exe,"--proxy-server="+Forward);
        Attach(p,true);Process.Start(p)?.Dispose();
    }
    public static void OpenCert(){
        if(!File.Exists(Cert))throw new IOException("인증서를 준비하고 있습니다.");
        Process.Start(ProcessInfo(Mac?"/usr/bin/open":"/usr/bin/xdg-open",Cert))?.Dispose();
    }
}
