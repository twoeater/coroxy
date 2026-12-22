using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Coroxy.Probe {
  // The child receives connections only from the PID of this launcher.
  sealed class BodyRelay : IDisposable {
    readonly ConcurrentQueue<string> pending=new ConcurrentQueue<string>();
    readonly BlockingCollection<string> fullPending;
    readonly ManualResetEvent ready=new ManualResetEvent(false);
    readonly Process child=new Process();
    int chars, dropped;
    volatile bool enabled=true, stopping;
    bool started;
    public bool Full { get {return fullPending!=null;} }
    public BodyRelay(bool full=false) {
        // The full viewer splits long bodies into 8K lines. Keep a bounded
        // memory-only backlog and apply backpressure instead of dropping lines.
        if(full) fullPending=new BlockingCollection<string>(4096);
    }
    public int Port {get; private set;}
    public bool Alive {get{return started && !child.HasExited;}}
    public bool Enabled {get{return enabled;}}

    static bool Trusted(string dir) {
        string path=Path.Combine(dir,"mitmproxy-ca-cert.cer");
        if(!File.Exists(path) || !File.Exists(Path.Combine(dir,"mitmproxy-ca.pem")) ||
           File.Exists(Path.Combine(dir,"config.yaml")) || File.Exists(Path.Combine(dir,"config.yml")) ||
           (File.GetAttributes(dir)&FileAttributes.ReparsePoint)!=0) return false;
        using(var ca=new X509Certificate2(path)) {
            if(ca.NotBefore>DateTime.Now || ca.NotAfter<=DateTime.Now) return false;
            foreach(var scope in new[]{StoreLocation.CurrentUser,StoreLocation.LocalMachine}) {
                using(var store=new X509Store(StoreName.Root,scope)) {
                    store.Open(OpenFlags.ReadOnly|OpenFlags.OpenExistingOnly);
                    foreach(var installed in store.Certificates.Find(X509FindType.FindByThumbprint,ca.Thumbprint,false))
                        if(Convert.ToBase64String(installed.RawData)==Convert.ToBase64String(ca.RawData)) return true;
                }
            }
        }
        return false;
    }
    static string Mitm(string root) {
        // mitmdump 12.3.2 x64, same binary pinned by runtime-files.json.
        const string expected="3DBD3C56FAF63E4150F71EC1F42436BD03CBE132DD2CDA59DCF99F4CF297F60E";
        foreach(var file in new[]{
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),@"mitmproxy\bin\mitmdump.exe"),
            Path.GetFullPath(Path.Combine(root,@"..\Coroxy\runtime\mitmdump.exe")),
            Path.Combine(root,@"runtime\mitmdump.exe")}) {
            if(!File.Exists(file)) continue;
            using(var input=File.OpenRead(file))
            using(var sha=SHA256.Create())
                if(BitConverter.ToString(sha.ComputeHash(input)).Replace("-","")==expected)return file;
        }
        throw new FileNotFoundException();
    }

    public void Start() {
        string root=AppDomain.CurrentDomain.BaseDirectory;
        string folder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".mitmproxy");
        if(!Trusted(folder)) {
            folder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),@"Coroxy\Data\Proxy");
            if(!Trusted(folder)) throw new InvalidOperationException("untrusted-ca");
        }
        string addon=Path.Combine(root,Full?"body-full":"body","console_body.py");
        if(!File.Exists(addon))throw new FileNotFoundException();
        string[] hosts=ConnectMiddleware.InspectionHosts(Full);
        string pattern=String.Join("|",Array.ConvertAll(hosts,Regex.Escape));
        string args=@"-q --mode regular@127.0.0.1:0 --set connection_strategy=lazy --set ssl_insecure=false "+
            @"--set flow_detail=0 --set store_streamed_bodies=false --set termlog_verbosity=error "+
            "--allow-hosts \"^(?i:"+pattern+"):443$\" "+
            "--set \"confdir="+folder+"\" -s \""+addon+"\"";
        var info=new ProcessStartInfo(Mitm(root),args){
            UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=root,RedirectStandardError=true,
            RedirectStandardOutput=true,StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8
        };
        info.EnvironmentVariables.Clear();
        foreach(var name in new[]{"SystemRoot","windir","SystemDrive","COMSPEC","ProgramFiles","ProgramData",
            "USERPROFILE","HOMEDRIVE","HOMEPATH","LOCALAPPDATA","APPDATA","TEMP","TMP","OS","PROCESSOR_ARCHITECTURE"}) {
            var value=Environment.GetEnvironmentVariable(name);
            if(value!=null)info.EnvironmentVariables[name]=value;
        }
        info.EnvironmentVariables["PATH"]=Environment.SystemDirectory;
        info.EnvironmentVariables["PYTHONDONTWRITEBYTECODE"]="1";
        info.EnvironmentVariables["PYTHONIOENCODING"]="utf-8";
        if(Full) info.EnvironmentVariables["COROXY_FULL_HOSTS"]=String.Join(",",hosts);
        using(var me=Process.GetCurrentProcess())info.EnvironmentVariables["COROXY_RUNNER"]=me.Id.ToString();
        child.StartInfo=info;
        child.OutputDataReceived+=Read;
        child.Start();
        started=true;
        child.BeginErrorReadLine(); // discard diagnostics, which may include upstream data
        child.BeginOutputReadLine();
        for(int i=0;i<150 && Alive;i++) {
            if(ready.WaitOne(100) && Port>0)return;
        }
        throw new IOException("body-child-start");
    }

    void Read(object sender,DataReceivedEventArgs e) {
        string line=e.Data;
        if(String.IsNullOrEmpty(line))return;
        int port;
        if(line.StartsWith("READY ",StringComparison.Ordinal) && Int32.TryParse(line.Substring(6),out port) &&
           port>=1024 && port<=65535) {
            Port=port;
            ready.Set();
            return;
        }
        if(line=="FAULT client-tls") line="클라이언트 TLS 연결 실패. 인증서 신뢰 상태를 확인하세요.";
        else if(line=="FAULT server-tls") line="서버 TLS 검증 실패. 인증서 검증은 유지됩니다.";
        else if(line=="FAULT event-log") line="일부 Codex 이벤트를 기록하지 못했습니다. 연결과 본문 표시는 계속됩니다.";
        else if(!enabled || !line.StartsWith("BODY ",StringComparison.Ordinal))return;
        if(Full) {
            while(!stopping && enabled && !fullPending.TryAdd(line,50)) {}
            return;
        }
        if(Interlocked.Add(ref chars,line.Length)>1048576) {
            Interlocked.Add(ref chars,-line.Length);
            Interlocked.Increment(ref dropped);
            return;
        }
        pending.Enqueue(line);
    }
    public void Toggle() {
        enabled=!enabled;
        string line;
        if(Full) {
            while(fullPending.TryTake(out line)) {}
            return;
        }
        while(pending.TryDequeue(out line))Interlocked.Add(ref chars,-line.Length);
    }
    // This output must never pass through the metadata log delegate.
    public void Display(Action<string> console) {
        string line;
        if(Full) {
            for(int i=0;i<256 && fullPending.TryTake(out line);i++)
                if(enabled) console(line);
            return;
        }
        int n=Interlocked.Exchange(ref dropped,0);
        if(n!=0)console("콘솔 지연으로 "+n+"개 항목 생략");
        for(int i=0;i<128 && pending.TryDequeue(out line);i++) {
            Interlocked.Add(ref chars,-line.Length);
            console(line);
        }
    }
    public void Dispose() {
        stopping=true;
        if(started) {
            try { if(!child.HasExited)child.Kill(); } catch(InvalidOperationException) {}
            child.WaitForExit();
        }
        child.Dispose();
        if(Full)fullPending.Dispose();
        ready.Dispose();
    }
  }
}
